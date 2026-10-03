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
function installRelay(bytes, { truncateFirst = false, afterFirst } = {}) {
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
      const response = new Response(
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
