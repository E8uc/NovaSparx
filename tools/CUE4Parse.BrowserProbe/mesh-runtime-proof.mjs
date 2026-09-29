import assert from 'node:assert/strict';
import fs from 'node:fs';

function textureRoleScore(parameter) {
  const name = String(parameter?.name || '').toLowerCase();

  if (!name) return -1000;
  if (name.includes('lut') || name.includes('lookup')) return -1000;
  if (name.includes('basecolor') || name.includes('base color')) return 120;
  if (name.includes('diffuse') || name.includes('albedo')) return 115;
  if (name.includes('decorator')) return 95;
  if (name.includes('color')) return 85;
  if (name.includes('normal')) return 35;
  if (name.includes('emissive')) return 30;
  if (name.includes('opacity') || name.includes('mask')) return 25;
  if (name.includes('rough') || name.includes('metal') || name.includes('spec')) return 15;
  return 60;
}

export async function proveMesh(page, manifestUrl, chunkBase) {
  const reference = JSON.parse(fs.readFileSync('mesh-reference.json', 'utf8'));

  await page.addScriptTag({ url: '/mesh-renderer.js' });

  const actual = await page.evaluate(async ({ reference, manifestUrl, chunkBase }) => {
    return await new Promise((resolve, reject) => {
      const url = new URL('/worker.js', location.href);
      for (const [key, value] of Object.entries({
        test: 'resolve-mesh-relay',
        path: reference.path.toLowerCase(),
        toc: reference.containerToc,
        packageId: reference.packageId,
        manifest: manifestUrl,
        chunkBase,
        relay: new URL('/edge/range', location.href).href
      })) {
        url.searchParams.set(key, value);
      }

      const worker = new Worker(url, { type: 'module' });
      let geometry = null;

      const finish = (error, value) => {
        clearTimeout(timer);
        worker.terminate();
        error ? reject(error) : resolve(value);
      };

      const timer = setTimeout(
        () => finish(new Error('Mesh Worker timed out')),
        180000
      );

      worker.onerror = event => finish(new Error(event.message));

      worker.onmessage = async ({ data: message }) => {
        if (message.type === 'error') {
          finish(new Error(message.error));
          return;
        }

        if (message.type === 'mesh') {
          if (geometry) {
            finish(new Error('Duplicate Mesh frame'));
            return;
          }

          geometry = message;
          globalThis.meshProofGeometry = message;
          return;
        }

        if (message.type !== 'done') return;

        try {
          if (message.exitCode !== 0 || !geometry) {
            throw new Error('Mesh Worker completed without geometry');
          }

          const hash = async bytes =>
            Array.from(
              new Uint8Array(await crypto.subtle.digest('SHA-256', bytes)),
              value => value.toString(16).padStart(2, '0')
            ).join('').toUpperCase();

          finish(null, {
            path: geometry.path,
            lodIndex: geometry.lodIndex,
            vertexCount: geometry.positions.byteLength / 12,
            indexCount: geometry.indices.byteLength / 4,
            positionsSha256: await hash(geometry.positions),
            indicesSha256: await hash(geometry.indices),
            uv0Sha256: await hash(geometry.uv0),
            materialSlots: geometry.materialSlotCount,
            materialPaths: geometry.materialPaths,
            materialMetadata: geometry.materialMetadata
          });
        } catch (error) {
          finish(error);
        }
      };
    });
  }, { reference, manifestUrl, chunkBase });

  for (const key of [
    'path',
    'lodIndex',
    'vertexCount',
    'indexCount',
    'positionsSha256',
    'indicesSha256',
    'uv0Sha256',
    'materialSlots'
  ]) {
    assert.equal(actual[key], reference[key], key);
  }

  assert.equal(actual.materialPaths.length, actual.materialSlots, 'material path count');
  assert.equal(actual.materialMetadata.length, actual.materialSlots, 'material metadata count');

  return {
    ...actual,
    miniTocGeometryProven: true
  };
}
