import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { gunzipSync } from 'node:zlib';

const LAZY_LAKE_MESH =
  'FortniteGame/Content/Environments/Apollo/Props/LazyLakeSign/Mesh/SM_LazyLakeLodge_Sign.uasset';

function findPackageLocationByPath(expectedPath) {
  const root = path.resolve('web/package-id-index');
  const expected = String(expectedPath || '').toLowerCase();

  for (const file of fs.readdirSync(root).filter(name => name.endsWith('.json.gz')).sort()) {
    const payload = JSON.parse(
      gunzipSync(
        fs.readFileSync(
          path.join(root, file)
        )
      ).toString('utf8')
    );

    for (const [packageId, value] of Object.entries(payload.items || {})) {
      if (typeof value !== 'string') continue;

      const separator = value.indexOf('\t');
      if (separator <= 0) continue;

      const assetPath = value.slice(0, separator);
      const toc = value.slice(separator + 1);

      if (assetPath.toLowerCase() !== expected) continue;

      if (
        !/^[0-9a-f]{16}$/i.test(packageId) ||
        !/\.uasset$/i.test(assetPath) ||
        !/\.utoc$/i.test(toc)
      ) {
        throw new Error('Lazy Lake package index entry is invalid');
      }

      return {
        packageId: packageId.toLowerCase(),
        path: assetPath,
        toc
      };
    }
  }

  throw new Error(
    'Lazy Lake Mesh is absent from the generated package-id index'
  );
}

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
  const lazyLake = findPackageLocationByPath(LAZY_LAKE_MESH);

  assert.match(
    lazyLake.toc,
    /pakchunk11-WindowsClient\.utoc$/i,
    'Lazy Lake no-index proof no longer targets pakchunk11'
  );

  await page.addScriptTag({ url: '/mesh-renderer.js' });

  const actual = await page.evaluate(async ({ reference, manifestUrl, chunkBase }) => {
    return await new Promise((resolve, reject) => {
      const url = new URL('/worker.js', location.href);
      for (const [key, value] of Object.entries({
        test: 'resolve-mesh-relay',
        path: reference.path.toLowerCase(),
        toc: reference.containerToc,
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

  assert.deepEqual(actual.materialPaths, reference.materialPaths, 'materialPaths');
  assert.equal(actual.materialPaths.length, actual.materialSlots, 'material path count');
  assert.ok(actual.materialPaths.some(Boolean), 'Mesh has no resolved material path');
  assert.deepEqual(actual.materialMetadata, reference.materialMetadata, 'materialMetadata');
  assert.equal(actual.materialMetadata.length, actual.materialSlots, 'material metadata count');
  assert.ok(
    actual.materialMetadata.every(material => material.exportType === 'MaterialInstanceConstant'),
    'Unexpected Mesh material type'
  );

  const textureCandidates = actual.materialMetadata
    .flatMap((material, materialIndex) =>
      (material.textureParameters || []).map(parameter => ({
        ...parameter,
        materialIndex,
        score: textureRoleScore(parameter)
      }))
    )
    .filter(parameter =>
      parameter.score > -1000 &&
      (
        /^[0-9a-f]{16}$/i.test(String(parameter.packageId || '')) ||
        Boolean(parameter.path)
      )
    )
    .sort((left, right) =>
      right.score - left.score ||
      left.materialIndex - right.materialIndex ||
      String(left.name).localeCompare(String(right.name))
    );

  assert.ok(textureCandidates.length > 0, 'Mesh material exposed no usable Texture reference');

  const selectedTexture = textureCandidates[0];

  const rendered = await page.evaluate(async ({
    selectedTexture,
    manifestUrl,
    chunkBase
  }) => {
    const mesh = globalThis.meshProofGeometry;
    if (!mesh) throw new Error('Mesh geometry was released before rendering');

    async function readJson(response, label) {
      if (!response.ok) {
        throw new Error(`${label} returned HTTP ${response.status}`);
      }

      return JSON.parse(await response.text());
    }

    async function resolvePackageId(packageId) {
      const key = String(packageId || '').toLowerCase();
      if (!/^[0-9a-f]{16}$/.test(key)) {
        throw new Error('Texture package ID is invalid');
      }

      const manifest = await readJson(
        await fetch('/package-id-index/manifest.json', { cache: 'no-store' }),
        'Package ID manifest'
      );

      if (
        manifest.schema !== 'novasparx.package-locations.v1' ||
        manifest.hash !== 'package-id-low-byte' ||
        manifest.valueProperty !== 'path-tab-toc'
      ) {
        throw new Error('Package ID index schema mismatch');
      }

      const shard = key.slice(-2);
      const response = await fetch(
        `/package-id-index/${shard}.json.gz`,
        { cache: 'no-store' }
      );

      if (!response.ok) {
        throw new Error(`Package ID shard returned HTTP ${response.status}`);
      }

      if (typeof DecompressionStream !== 'function') {
        throw new Error('Browser gzip streaming is unavailable');
      }

      const expanded = response.body.pipeThrough(new DecompressionStream('gzip'));
      const data = JSON.parse(await new Response(expanded).text());

      if (
        data.schema !== manifest.schema ||
        data.valueProperty !== manifest.valueProperty
      ) {
        throw new Error('Package ID shard schema mismatch');
      }

      const value = data.items?.[key];
      if (typeof value !== 'string' || !value.includes('\t')) {
        throw new Error(`Texture package ${key} is absent from package ID index`);
      }

      const separator = value.indexOf('\t');
      const path = value.slice(0, separator);
      const toc = value.slice(separator + 1);

      if (!path || !/\.uasset$/i.test(path) || !toc || !/\.utoc$/i.test(toc)) {
        throw new Error('Package ID location entry is invalid');
      }

      return { packageId: key, path, toc };
    }

    async function decodeTexture(location) {
      return await new Promise((resolve, reject) => {
        const url = new URL('/worker.js', self.location.href);

        for (const [key, value] of Object.entries({
          test: 'resolve-texture-relay',
          path: location.path.toLowerCase(),
          toc: location.toc,
          manifest: manifestUrl,
          chunkBase,
          relay: new URL('/edge/range', self.location.href).href,
          maxSize: '512'
        })) {
          url.searchParams.set(key, value);
        }

        const worker = new Worker(url, { type: 'module' });
        let frame = null;

        const finish = (error, value) => {
          clearTimeout(timer);
          worker.terminate();
          error ? reject(error) : resolve(value);
        };

        const timer = setTimeout(
          () => finish(new Error('Material Texture Worker timed out')),
          180000
        );

        worker.onerror = event =>
          finish(new Error(event.message || 'Material Texture Worker failed'));

        worker.onmessage = ({ data: message }) => {
          if (message.type === 'error') {
            finish(new Error(message.error || 'Material Texture Worker failed'));
            return;
          }

          if (message.type === 'pixels') {
            if (frame) {
              finish(new Error('Material Texture Worker emitted duplicate pixels'));
              return;
            }

            if (
              !(message.pixels instanceof ArrayBuffer) ||
              !Number.isInteger(message.width) ||
              !Number.isInteger(message.height) ||
              message.width <= 0 ||
              message.height <= 0 ||
              message.pixels.byteLength !== message.width * message.height * 4
            ) {
              finish(new Error('Material Texture Worker returned invalid RGBA pixels'));
              return;
            }

            frame = {
              path: message.path,
              width: message.width,
              height: message.height,
              pixels: message.pixels
            };
            return;
          }

          if (message.type !== 'done') return;

          if (message.exitCode !== 0 || !frame) {
            finish(new Error('Material Texture Worker completed without pixels'));
            return;
          }

          finish(null, frame);
        };
      });
    }

    const location = selectedTexture.packageId
      ? await resolvePackageId(selectedTexture.packageId)
      : null;

    if (!location) {
      throw new Error('Selected Mesh Texture has no package ID location');
    }

    const texture = await decodeTexture(location);

    const textureCanvas = document.createElement('canvas');
    textureCanvas.width = texture.width;
    textureCanvas.height = texture.height;

    const textureContext = textureCanvas.getContext('2d');
    if (!textureContext) throw new Error('Texture canvas 2D context is unavailable');

    textureContext.putImageData(
      new ImageData(
        new Uint8ClampedArray(texture.pixels),
        texture.width,
        texture.height
      ),
      0,
      0
    );

    const textureBlob = await new Promise((resolve, reject) => {
      textureCanvas.toBlob(
        blob => blob ? resolve(blob) : reject(new Error('Material Texture PNG encoding failed')),
        'image/png'
      );
    });

    const textureUrl = URL.createObjectURL(textureBlob);

    try {
      const materials = Array.from(
        { length: Math.max(1, mesh.materialSlotCount) },
        () => ({})
      );

      materials[Math.min(
        Math.max(0, selectedTexture.materialIndex),
        materials.length - 1
      )] = {
        baseColorTexture: textureUrl,
        roughness: 0.62,
        metallic: 0,
        specular: 0.5
      };

      const result = await window.NovaSparxRenderer.render({
        geometry: {
          positions: new Float32Array(mesh.positions),
          indices: new Uint32Array(mesh.indices),
          uv0: new Float32Array(mesh.uv0)
        },
        sections: mesh.sections.map(section => ({
          ...section,
          indexCount: section.numTriangles * 3
        })),
        materials,
        metadata: {
          materialFidelity: 'resolved-texture',
          texturePath: location.path,
          textureParameter: selectedTexture.name
        }
      }, {
        size: 512
      });

      const outputUrl = URL.createObjectURL(result.blob);
      const image = new Image();
      image.id = 'mesh-proof';
      image.src = outputUrl;
      document.body.append(image);
      await image.decode();

      const canvas = document.createElement('canvas');
      canvas.width = 512;
      canvas.height = 512;
      const context = canvas.getContext('2d');
      context.drawImage(image, 0, 0);

      const pixels = context.getImageData(0, 0, 512, 512).data;
      const colors = new Set();

      for (let index = 0; index < pixels.length; index += 4) {
        colors.add(
          pixels[index] + ',' +
          pixels[index + 1] + ',' +
          pixels[index + 2] + ',' +
          pixels[index + 3]
        );
      }

      delete globalThis.meshProofGeometry;

      return {
        width: image.naturalWidth,
        height: image.naturalHeight,
        triangleCount: result.triangleCount,
        textured: result.textured,
        distinctColors: colors.size,
        texturePath: location.path,
        textureToc: location.toc,
        textureWidth: texture.width,
        textureHeight: texture.height,
        textureParameter: selectedTexture.name,
        texturePackageId: selectedTexture.packageId
      };
    } finally {
      URL.revokeObjectURL(textureUrl);
    }
  }, {
    selectedTexture,
    manifestUrl,
    chunkBase
  });

  assert.equal(rendered.triangleCount, reference.indexCount / 3);
  assert.equal(rendered.width, 512);
  assert.equal(rendered.height, 512);
  assert.equal(rendered.textured, true, 'Mesh renderer did not load the resolved material Texture');
  assert.ok(rendered.distinctColors > 8, 'Rendered Mesh is blank');
  assert.ok(rendered.texturePath && /\.uasset$/i.test(rendered.texturePath));
  assert.ok(rendered.textureWidth > 0 && rendered.textureHeight > 0);
  assert.equal(rendered.texturePackageId.toLowerCase(), selectedTexture.packageId.toLowerCase());

  await page.locator('#mesh-proof').screenshot({
    path: 'real-mesh-material.png'
  });

  actual.texturePaths = [rendered.texturePath];
  actual.selectedTexture = selectedTexture;
  actual.rendered = rendered;

  console.log(
    'REAL_MESH_WORKER_PROVEN',
    JSON.stringify(actual)
  );

  const lazyLakeGeometry = await page.evaluate(async ({
    lazyLake,
    manifestUrl,
    chunkBase
  }) => {
    return await new Promise((resolve, reject) => {
      const url = new URL('/worker.js', location.href);

      for (const [key, value] of Object.entries({
        test: 'resolve-mesh-relay',
        path: lazyLake.path.toLowerCase(),
        toc: lazyLake.toc,
        packageId: lazyLake.packageId,
        geometryOnly: '1',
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
        () => finish(new Error('Lazy Lake no-index Mesh Worker timed out')),
        180000
      );

      worker.onerror = event =>
        finish(
          new Error(
            event.message ||
            'Lazy Lake no-index Mesh Worker failed'
          )
        );

      worker.onmessage = ({ data: message }) => {
        if (message.type === 'error') {
          finish(
            new Error(
              message.error ||
              'Lazy Lake no-index Mesh Worker failed'
            )
          );
          return;
        }

        if (message.type === 'mesh') {
          if (geometry) {
            finish(new Error('Lazy Lake no-index Mesh emitted duplicate geometry'));
            return;
          }

          geometry = message;
          return;
        }

        if (message.type !== 'done') return;

        if (message.exitCode !== 0 || !geometry) {
          finish(
            new Error(
              'Lazy Lake no-index Mesh Worker completed without geometry'
            )
          );
          return;
        }

        finish(null, {
          path: geometry.path,
          vertexCount: geometry.positions.byteLength / 12,
          indexCount: geometry.indices.byteLength / 4,
          uvValueCount: geometry.uv0.byteLength / 4,
          materialSlots: geometry.materialSlotCount
        });
      };
    });
  }, {
    lazyLake,
    manifestUrl,
    chunkBase
  });

  assert.equal(
    lazyLakeGeometry.path.toLowerCase(),
    lazyLake.path.toLowerCase(),
    'Lazy Lake canonical Mesh path'
  );

  assert.ok(
    lazyLakeGeometry.vertexCount >= 3 &&
    lazyLakeGeometry.vertexCount <= 250000,
    'Lazy Lake no-index Mesh returned an invalid vertex count'
  );

  assert.ok(
    lazyLakeGeometry.indexCount >= 3 &&
    lazyLakeGeometry.indexCount <= 1500000 &&
    lazyLakeGeometry.indexCount % 3 === 0,
    'Lazy Lake no-index Mesh returned an invalid index count'
  );

  assert.equal(
    lazyLakeGeometry.uvValueCount,
    lazyLakeGeometry.vertexCount * 2,
    'Lazy Lake no-index Mesh UV count'
  );

  assert.ok(
    Number.isInteger(lazyLakeGeometry.materialSlots) &&
    lazyLakeGeometry.materialSlots >= 0 &&
    lazyLakeGeometry.materialSlots <= 256,
    'Lazy Lake no-index Mesh material slot count'
  );

  console.log(
    'REAL_LAZY_LAKE_NOINDEX_MESH_PROVEN',
    JSON.stringify({
      ...lazyLake,
      ...lazyLakeGeometry
    })
  );

  actual.lazyLakeNoIndex = {
    ...lazyLake,
    ...lazyLakeGeometry
  };

  return actual;
}
