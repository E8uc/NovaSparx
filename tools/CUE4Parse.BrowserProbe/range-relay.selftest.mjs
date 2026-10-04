import assert from 'node:assert/strict';
import fs from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

const worker = fs.readFileSync(new URL('./worker.js', import.meta.url), 'utf8');
const start = worker.indexOf('const relayAllowedHosts =');
const end = worker.indexOf('\nfunction fail(error)', start);
assert.ok(start >= 0 && end > start, 'Worker range relay must be available');
const relaySource = worker.slice(start, end);
const chunkUrl = 'https://egdownload.fastly-edge.com/Builds/Fortnite/CloudDir/test.chunk';
const windowBytes = 4 * 1024 * 1024;

function fixture(size) {
  const bytes = new Uint8Array(size);
  for (let index = 0; index < size; index++) bytes[index] = (index * 17 + (index >>> 8)) & 255;
  return bytes;
}

// Exercise the production fetch wrapper while replacing only the external relay.
function installRelay(bytes, { truncateFirst = false, afterFirst, reply } = {}) {
  const calls = [];
  const context = {
    URL, Uint8Array, Response, Request, Number, String, Error, DOMException,
    location: { href: 'https://example.org/worker.js' },
    async fetch(input, options) {
      if (options.signal?.aborted) throw options.signal.reason;
      const url = new URL(input);
      assert.equal(url.origin, 'https://example.org');
      assert.equal(url.pathname, '/nova-edge/range');
      assert.equal(url.searchParams.get('url'), chunkUrl);
      const first = Number(url.searchParams.get('start'));
      const last = Number(url.searchParams.get('end'));
      assert.ok(Number.isSafeInteger(first) && first >= 0);
      assert.ok(Number.isSafeInteger(last) && last >= first);
      assert.ok(last - first + 1 <= windowBytes, 'Relay request exceeds its 4 MiB cap');
      assert.equal(options.cache, 'no-store');
      assert.equal(options.headers.accept, 'application/octet-stream,*/*;q=0.8');
      calls.push({ first, last, signal: options.signal });
      const actualLast = Math.min(last, bytes.length - 1);
      const payload = bytes.slice(first, actualLast + 1);
      const response = reply?.({ first, last, actualLast, payload, index: calls.length }) || new Response(
        truncateFirst && calls.length === 1 ? payload.slice(0, -1) : payload,
        { status: 206, headers: {
          'content-range': `bytes ${first}-${actualLast}/${bytes.length}`,
          'content-type': 'application/octet-stream'
        } }
      );
      if (calls.length === 1) afterFirst?.();
      return response;
    }
  };
  vm.runInNewContext(`${relaySource}\nglobalThis.installRelay = installRangeRelayFetch;`, context);
  context.installRelay('/nova-edge/range');
  return { calls, fetch: context.fetch };
}

for (const [sizeMiB, expectedCalls] of [[1, 1], [6, 2]]) {
  test(`${sizeMiB} MiB chunk preserves every byte in ${expectedCalls} relay requests`, async () => {
    const bytes = fixture(sizeMiB * 1024 * 1024);
    const relay = installRelay(bytes);
    const response = await relay.fetch(chunkUrl);
    assert.deepEqual(new Uint8Array(await response.arrayBuffer()), bytes);
    assert.equal(response.status, 200);
    assert.equal(response.headers.get('content-length'), String(bytes.length));
    assert.equal(response.headers.get('content-type'), 'application/octet-stream');
    assert.equal(response.headers.get('x-novasparx-fetch-source'), 'range-relay');
    assert.equal(relay.calls.length, expectedCalls);
    assert.equal(relay.calls[0].first, 0);
    assert.equal(relay.calls[0].last, windowBytes - 1);
    if (expectedCalls === 2) assert.equal(relay.calls[1].first, windowBytes);
  });
}

for (const sizeMiB of [1, 6]) {
  test(`cancellation after the first window rejects a ${sizeMiB} MiB chunk`, async () => {
    const controller = new AbortController();
    const reason = new DOMException('Stopped', 'AbortError');
    const relay = installRelay(fixture(sizeMiB * 1024 * 1024), {
      afterFirst: () => controller.abort(reason)
    });
    await assert.rejects(relay.fetch(chunkUrl, { signal: controller.signal }), error => error === reason);
    assert.equal(relay.calls.length, 1);
    assert.equal(relay.calls[0].signal, controller.signal);
  });
}

test('an already cancelled request does not reach the relay', async () => {
  const controller = new AbortController();
  const reason = new DOMException('Stopped', 'AbortError');
  controller.abort(reason);
  const relay = installRelay(fixture(1024));
  await assert.rejects(relay.fetch(chunkUrl, { signal: controller.signal }), error => error === reason);
  assert.equal(relay.calls.length, 0);
});

test('a truncated first window is rejected before fetching more bytes', async () => {
  const relay = installRelay(fixture(6 * 1024 * 1024), { truncateFirst: true });
  await assert.rejects(relay.fetch(chunkUrl), /Relay returned an incomplete file segment/);
  assert.equal(relay.calls.length, 1);
});

for (const [name, range] of [
  ['wrong start', 'bytes 1-1023/1024'],
  ['reversed interval', 'bytes 1-0/1024'],
  ['short interval before EOF', 'bytes 0-1022/1024'],
  ['end outside total', 'bytes 0-1023/1023'],
  ['unsafe total', 'bytes 0-1023/9007199254740993'],
  ['unknown total', 'bytes 0-1023/*']
]) {
  test(`rejects a first window with ${name}`, async () => {
    const relay = installRelay(fixture(1024), { reply: ({ payload }) =>
      new Response(payload, { status: 206, headers: { 'content-range': range } })
    });
    await assert.rejects(relay.fetch(chunkUrl));
    assert.equal(relay.calls.length, 1);
  });
}

for (const problem of ['wrong start', 'changing total', 'changing etag', 'changing last-modified', 'nonzero 200']) {
  test(`rejects a later window with ${problem}`, async () => {
    const bytes = fixture(6 * 1024 * 1024);
    const relay = installRelay(bytes, { reply: ({ first, actualLast, payload, index }) => {
      const changed = index > 1;
      return new Response(payload, { status: changed && problem === 'nonzero 200' ? 200 : 206, headers: {
        'content-range': `bytes ${changed && problem === 'wrong start' ? 0 : first}-${actualLast}/${bytes.length + (changed && problem === 'changing total' ? 1 : 0)}`,
        etag: changed && problem === 'changing etag' ? '"second"' : '"first"',
        'last-modified': changed && problem === 'changing last-modified' ? 'Sat, 03 Oct 2026 12:01:00 GMT' : 'Sat, 03 Oct 2026 12:00:00 GMT'
      } });
    } });
    await assert.rejects(relay.fetch(chunkUrl));
    assert.equal(relay.calls.length, 2);
  });
}

test('accepts a bounded start-zero 200 whole response', async () => {
  const bytes = fixture(1024);
  const relay = installRelay(bytes, { reply: ({ payload }) =>
    new Response(payload, { headers: { 'content-length': String(payload.length) } })
  });
  const response = await relay.fetch(chunkUrl);
  assert.deepEqual(new Uint8Array(await response.arrayBuffer()), bytes);
  assert.equal(relay.calls.length, 1);
});

test('reads range bodies through the bounded stream', async () => {
  const bytes = fixture(1024);
  const relay = installRelay(bytes, { reply: ({ payload }) => {
    const response = new Response(payload, { status: 206, headers: { 'content-range': 'bytes 0-1023/1024' } });
    response.arrayBuffer = () => { throw new Error('Unbounded body read'); };
    return response;
  } });
  const response = await relay.fetch(chunkUrl);
  assert.deepEqual(new Uint8Array(await response.arrayBuffer()), bytes);
});

test('cancels a chunked range as soon as it exceeds its exact interval', async () => {
  let pulls = 0;
  let cancelled = false;
  const relay = installRelay(fixture(1024), { reply: () => new Response(new ReadableStream({
    pull(controller) {
      pulls++;
      controller.enqueue(new Uint8Array(pulls === 1 ? 1024 : 1));
      if (pulls === 3) controller.close();
    },
    cancel() { cancelled = true; }
  }, { highWaterMark: 0 }), { status: 206, headers: { 'content-range': 'bytes 0-1023/1024' } }) });
  await assert.rejects(relay.fetch(chunkUrl));
  assert.equal(cancelled, true);
  assert.equal(pulls, 2);
  assert.equal(relay.calls.length, 1);
});

test('cancels a chunked manifest at the byte cap without arrayBuffer', async () => {
  let pulls = 0;
  let cancelled = false;
  const chunk = new Uint8Array(8 * 1024 * 1024);
  const context = {
    URL, Uint8Array, Response, Request, Number, String, Error, DOMException,
    location: { href: 'https://example.org/worker.js' },
    async fetch() {
      const response = new Response(new ReadableStream({
        pull(controller) { pulls++; controller.enqueue(chunk); if (pulls === 10) controller.close(); },
        cancel() { cancelled = true; }
      }, { highWaterMark: 0 }));
      response.arrayBuffer = () => { throw new Error('Unbounded body read'); };
      return response;
    }
  };
  vm.runInNewContext(`${relaySource}\nglobalThis.installRelay = installRangeRelayFetch;`, context);
  context.installRelay('/nova-edge/range');
  await assert.rejects(context.fetch('https://example.org/nova-edge/manifest'));
  assert.equal(cancelled, true);
  assert.equal(pulls, 9);
});

test('aborting a pending range body read cancels before another fetch', { timeout: 1000 }, async () => {
  const controller = new AbortController();
  const reason = new DOMException('Stopped', 'AbortError');
  let cancelled = false;
  const relay = installRelay(fixture(1024), { reply: () => new Response(new ReadableStream({
    pull() { controller.abort(reason); },
    cancel() { cancelled = true; }
  }, { highWaterMark: 0 }), { status: 206, headers: { 'content-range': 'bytes 0-1023/1024' } }) });
  await assert.rejects(relay.fetch(chunkUrl, { signal: controller.signal }), error => error === reason);
  assert.equal(cancelled, true);
  assert.equal(relay.calls.length, 1);
});

test('abort while reading the manifest cache rejects the cached response', async () => {
  const controller = new AbortController();
  const reason = new DOMException('Stopped', 'AbortError');
  let fetches = 0;
  const context = {
    URL, Uint8Array, Response, Request, Number, String, Error, DOMException,
    location: { href: 'https://example.org/worker.js' },
    caches: { async open() { return {
      async match() {
        controller.abort(reason);
        return new Response(new Uint8Array(32), { headers: { 'content-length': '32' } });
      }
    }; } },
    async fetch() { fetches++; throw new Error('Aborted manifest must not be fetched'); }
  };
  vm.runInNewContext(`${relaySource}\nglobalThis.installRelay = installRangeRelayFetch;`, context);
  context.installRelay('/nova-edge/range');
  await assert.rejects(context.fetch('https://example.org/nova-edge/manifest', { signal: controller.signal }), error => error === reason);
  assert.equal(fetches, 0);
});

test('asset manifest broker keeps the exact URL and validates transferred bytes', async () => {
  const listeners = new Set(), messages = [];
  const bytes = new Uint8Array(64); bytes[0] = 42;
  const context = { URL, Uint8Array, ArrayBuffer, Response, Request, Number, String, Error, DOMException,
    location:{href:'https://example.org/worker.js'},
    fetch(){ throw new Error('Asset manifest must use the parent cache on CacheStorage miss'); },
    addEventListener(type, callback){ if(type==='message') listeners.add(callback); },
    removeEventListener(type, callback){ if(type==='message') listeners.delete(callback); },
    postMessage(message){
      messages.push(message);
      queueMicrotask(()=>{ for(const callback of listeners) callback({data:{type:'manifest-bytes',requestId:message.requestId,bytes:bytes.slice().buffer}}); });
    }
  };
  vm.runInNewContext(`${relaySource}\nglobalThis.installRelay=installRangeRelayFetch;`,context);
  context.installRelay('/nova-edge/range', true);
  const url='https://example.org/nova-edge/manifest?url=https%3A%2F%2Ffortnite-direct.dillycdn.com%2Fmanifests%2Fpinned.manifest';
  const response=await context.fetch(url);
  assert.equal(new Uint8Array(await response.arrayBuffer())[0],42);
  assert.equal(messages.length,1);assert.equal(messages[0].url,url);
  assert.equal(listeners.size,0,'Response listener is released after a result');
});

test('asset manifest broker removes pending listeners when cancelled', async () => {
  const listeners=new Set(), controller=new AbortController();
  const context={URL,Uint8Array,ArrayBuffer,Response,Request,Number,String,Error,DOMException,
    location:{href:'https://example.org/worker.js'},fetch(){throw new Error('Unexpected native fetch');},
    addEventListener(type,callback){listeners.add(callback);},removeEventListener(type,callback){listeners.delete(callback);},postMessage(){controller.abort();}};
  vm.runInNewContext(`${relaySource}\nglobalThis.installRelay=installRangeRelayFetch;`,context);
  context.installRelay('/nova-edge/range',true);
  await assert.rejects(context.fetch('https://example.org/nova-edge/manifest?url=https%3A%2F%2Ffortnite-direct.dillycdn.com%2Fmanifests%2Fpinned.manifest',{signal:controller.signal}),{name:'AbortError'});
  assert.equal(listeners.size,0);
});
