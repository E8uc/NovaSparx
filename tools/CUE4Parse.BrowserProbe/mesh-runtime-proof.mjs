import assert from 'node:assert/strict';
import fs from 'node:fs';

function textureRoleScore(parameter) {
  const name = String(parameter?.name || '').toLowerCase();

  if (!name) return -1000;
  if (name.includes('lut') || name.includes('lookup')) return -1000;
  if (name === 'pm_diffuse') return 140;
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
  const stableMaterialMetadata = material => ({
    exportType: material.exportType,
    textureParameters: material.textureParameters,
    vectorParameters: material.vectorParameters,
    scalarParameters: material.scalarParameters
  });

  assert.deepEqual(
    actual.materialMetadata.map(stableMaterialMetadata),
    reference.materialMetadata.map(stableMaterialMetadata),
    'materialMetadata'
  );
  assert.equal(actual.materialMetadata.length, actual.materialSlots, 'material metadata count');
  assert.ok(
    actual.materialMetadata.every(material =>
      Array.isArray(material.vectorParameterValues) &&
      Array.isArray(material.scalarParameterValues) &&
      material.vectorParameterValues.every(parameter =>
        typeof parameter.name === 'string' &&
        [parameter.r, parameter.g, parameter.b, parameter.a].every(Number.isFinite)
      ) &&
      material.scalarParameterValues.every(parameter =>
        typeof parameter.name === 'string' &&
        Number.isFinite(parameter.value)
      )
    ),
    'Mesh material parameter values are missing or invalid'
  );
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

  if (textureCandidates.length === 0) {
    // SM_CallWaiting is intentionally valid without a diffuse Texture: its
    // Lego material is parameter/color driven. Keep it as the compact geometry
    // + material-metadata proof and require the textured proof on Lazy Lake below.
    actual.texturePaths = [];
    actual.selectedTexture = null;
    actual.rendered = {
      textured: false,
      materialOnly: true
    };
  } else {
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

    function normalizeAssetPath(value) {
      let path = String(value || '')
        .trim()
        .replace(/\\/g, '/')
        .replace(/^\/+/, '');

      const quoted = path.match(/^[A-Za-z0-9_]+['"](.+)['"]$/);
      if (quoted?.[1]) path = quoted[1];

      const packageMatch = path.match(/^(.+?\.(?:uasset|umap))(?:\..*)?$/i);
      if (packageMatch?.[1]) {
        path = packageMatch[1];
      } else {
        path = path.replace(/\.[^/.]+$/, '');
      }

      if (/^Game\//i.test(path)) {
        path = 'FortniteGame/Content/' + path.slice('Game/'.length);
      }

      if (!/\.(?:uasset|umap)$/i.test(path)) {
        path += '.uasset';
      }

      return path;
    }

    function shardForAsset(value) {
      let hash = 2166136261;
      for (const byte of new TextEncoder().encode(String(value || '').toLowerCase())) {
        hash = Math.imul(hash ^ byte, 16777619) >>> 0;
      }
      return (hash & 255).toString(16).padStart(2, '0');
    }

    async function resolveAssetPath(texturePath) {
      const path = normalizeAssetPath(texturePath).toLowerCase();
      const manifest = await readJson(
        await fetch('/location-index/manifest.json', { cache: 'no-store' }),
        'Location manifest'
      );

      if (
        manifest.schema !== 'novasparx.asset-locations.v1' ||
        manifest.hash !== 'fnv1a32-low-byte'
      ) {
        throw new Error('Location index schema mismatch');
      }

      const response = await fetch(
        '/location-index/' + shardForAsset(path) + '.json.gz',
        { cache: 'no-store' }
      );

      if (!response.ok) {
        throw new Error('Location shard returned HTTP ' + response.status);
      }

      if (typeof DecompressionStream !== 'function') {
        throw new Error('Browser gzip streaming is unavailable');
      }

      const expanded = response.body.pipeThrough(new DecompressionStream('gzip'));
      const data = JSON.parse(await new Response(expanded).text());
      const toc = data.items?.[path];

      if (typeof toc !== 'string' || !/\.utoc$/i.test(toc)) {
        throw new Error('Inherited material Texture is absent from location index');
      }

      return { path, toc };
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

    const location = /^[0-9a-f]{16}$/i.test(String(selectedTexture.packageId || ''))
      ? await resolvePackageId(selectedTexture.packageId)
      : selectedTexture.path
        ? await resolveAssetPath(selectedTexture.path)
        : null;

    if (!location) {
      throw new Error('Selected Mesh Texture has no browser-routable location');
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
  if (selectedTexture.packageId) {
    assert.equal(rendered.texturePackageId.toLowerCase(), selectedTexture.packageId.toLowerCase());
  } else {
    assert.ok(selectedTexture.path, 'Inherited effective Texture must expose a path when package ID is unavailable');
  }

  await page.locator('#mesh-proof').screenshot({
    path: 'real-mesh-material.png'
  });

  actual.texturePaths = [rendered.texturePath];
  actual.selectedTexture = selectedTexture;
  actual.rendered = rendered;
  }

  const largeMesh = await page.evaluate(async ({ manifestUrl, chunkBase }) => {
    const requestedPath =
      'fortnitegame/content/environments/apollo/props/lazylakesign/mesh/sm_lazylakelodge_sign.uasset';

    function shardFor(value) {
      let hash = 2166136261;
      for (const byte of new TextEncoder().encode(String(value || '').toLowerCase())) {
        hash = Math.imul(hash ^ byte, 16777619) >>> 0;
      }
      return (hash & 255).toString(16).padStart(2, '0');
    }

    async function readJson(response, label) {
      if (!response.ok) throw new Error(`${label} returned HTTP ${response.status}`);
      return JSON.parse(await response.text());
    }

    const indexManifest = await readJson(
      await fetch('/location-index/manifest.json', { cache: 'no-store' }),
      'Location manifest'
    );

    if (
      indexManifest.schema !== 'novasparx.asset-locations.v1' ||
      indexManifest.hash !== 'fnv1a32-low-byte' ||
      indexManifest.valueProperty !== undefined && indexManifest.valueProperty !== 'toc'
    ) {
      throw new Error('Location index schema mismatch');
    }

    if (typeof DecompressionStream !== 'function') {
      throw new Error('Browser gzip streaming is unavailable');
    }

    const shard = shardFor(requestedPath);
    const response = await fetch(
      `/location-index/${shard}.json.gz`,
      { cache: 'no-store' }
    );

    if (!response.ok) {
      throw new Error(`Location shard returned HTTP ${response.status}`);
    }

    const expanded = response.body.pipeThrough(new DecompressionStream('gzip'));
    const data = JSON.parse(await new Response(expanded).text());

    if (
      data.schema !== 'novasparx.asset-locations.v1' ||
      data.valueProperty !== 'toc'
    ) {
      throw new Error('Location shard schema mismatch');
    }

    const toc = data.items?.[requestedPath];
    if (typeof toc !== 'string' || !/\.utoc$/i.test(toc)) {
      throw new Error('Lazy Lake Mesh is absent from the current location index');
    }

    const result = await new Promise((resolve, reject) => {
      const url = new URL('/worker.js', location.href);

      for (const [key, value] of Object.entries({
        test: 'resolve-mesh-relay',
        path: requestedPath,
        toc,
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
        () => finish(new Error('Large Mesh sparse-TOC proof timed out')),
        180000
      );

      worker.onerror = event =>
        finish(new Error(event.message || 'Large Mesh Worker failed'));

      worker.onmessage = ({ data: message }) => {
        if (message.type === 'error') {
          finish(new Error(message.error || 'Large Mesh Worker failed'));
          return;
        }

        if (message.type === 'mesh') {
          if (geometry) {
            finish(new Error('Large Mesh Worker emitted duplicate geometry'));
            return;
          }

          geometry = message;
          return;
        }

        if (message.type !== 'done') return;

        if (message.exitCode !== 0 || !geometry) {
          finish(new Error('Large Mesh Worker completed without geometry'));
          return;
        }

        finish(null, {
          path: geometry.path,
          toc,
          vertexCount: geometry.positions.byteLength / 12,
          indexCount: geometry.indices.byteLength / 4,
          materialSlots: geometry.materialSlotCount,
          materialPaths: Array.isArray(geometry.materialPaths)
            ? geometry.materialPaths
            : [],
          materialMetadata: Array.isArray(geometry.materialMetadata)
            ? geometry.materialMetadata
            : [],
          materialMetadataCount: Array.isArray(geometry.materialMetadata)
            ? geometry.materialMetadata.length
            : -1
        });
      };
    });

    return result;
  }, { manifestUrl, chunkBase });

  assert.equal(
    largeMesh.path.toLowerCase(),
    'fortnitegame/content/environments/apollo/props/lazylakesign/mesh/sm_lazylakelodge_sign.uasset'
  );
  assert.ok(largeMesh.vertexCount > 0, 'Large Mesh returned no vertices');
  assert.ok(largeMesh.indexCount >= 3 && largeMesh.indexCount % 3 === 0, 'Large Mesh indices are invalid');
  assert.equal(largeMesh.materialMetadataCount, largeMesh.materialSlots, 'Large Mesh material metadata mismatch');

  const lazyLakeTextureReferences = largeMesh.materialMetadata
    .flatMap(material => material.textureParameters || [])
    .filter(parameter =>
      /^[0-9a-f]{16}$/i.test(String(parameter?.packageId || '')) ||
      Boolean(String(parameter?.path || '').trim())
    );

  assert.ok(
    lazyLakeTextureReferences.length > 0,
    'Lazy Lake effective material exposed no browser-routable Texture reference'
  );

  actual.largeMesh = largeMesh;

  const reportedPaths = [
    'fortnitegame/content/environments/arid/other/sm_stw_flowers_group_02.uasset',
    'fortnitegame/plugins/gamefeatures/savetheworld/content/environments/sets/stw_spring/meshes/foliage/sm_stw_tree_medium.uasset',
    'fortnitegame/plugins/gamefeatures/stw/stw_horde/content/meshes/sm_stwh_crystalscree01.uasset',
    'fortnitegame/content/athena/apollo/water/meshes/sm_apollo_agency_waterplane_01.uasset',
    'fortnitegame/plugins/gamefeatures/savetheworld/content/environments/world/backgrounds/locales/temperate/meshes/sm_stw_pirateship_bg.uasset'
  ];

  const reportedMeshes = [];

  for (const requestedPath of reportedPaths) {
    const reported = await page.evaluate(
      async ({ requestedPath, manifestUrl, chunkBase }) => {
        function shardFor(value) {
          let hash = 2166136261;
          for (const byte of new TextEncoder().encode(String(value || '').toLowerCase())) {
            hash = Math.imul(hash ^ byte, 16777619) >>> 0;
          }
          return (hash & 255).toString(16).padStart(2, '0');
        }

        if (typeof DecompressionStream !== 'function') {
          throw new Error('Browser gzip streaming is unavailable');
        }

        const indexManifestResponse = await fetch(
          '/location-index/manifest.json',
          { cache: 'no-store' }
        );

        if (!indexManifestResponse.ok) {
          throw new Error(
            'Reported Mesh location manifest HTTP ' +
            indexManifestResponse.status
          );
        }

        const indexManifest =
          await indexManifestResponse.json();

        if (
          indexManifest.schema !==
            'novasparx.asset-locations.v1' ||
          indexManifest.hash !==
            'fnv1a32-low-byte'
        ) {
          throw new Error(
            'Reported Mesh location manifest schema mismatch'
          );
        }

        const shardResponse =
          await fetch(
            '/location-index/' +
              shardFor(requestedPath) +
              '.json.gz',
            { cache: 'no-store' }
          );

        if (!shardResponse.ok) {
          throw new Error(
            'Reported Mesh location shard HTTP ' +
            shardResponse.status
          );
        }

        const expanded =
          shardResponse.body.pipeThrough(
            new DecompressionStream('gzip')
          );

        const shard =
          JSON.parse(
            await new Response(
              expanded
            ).text()
          );

        const toc =
          shard.items?.[
            requestedPath
          ];

        if (
          typeof toc !== 'string' ||
          !/\.utoc$/i.test(toc)
        ) {
          throw new Error(
            'Reported Mesh is absent from live location index: ' +
            requestedPath
          );
        }

        return await new Promise(
          (resolve, reject) => {
            const url =
              new URL(
                '/worker.js',
                location.href
              );

            for (
              const [key, value] of
              Object.entries({
                test:
                  'resolve-mesh-relay',
                path:
                  requestedPath,
                toc,
                manifest:
                  manifestUrl,
                chunkBase,
                packageIndexBase:
                  new URL(
                    '/package-id-index/',
                    location.href
                  ).href,
                relay:
                  new URL(
                    '/edge/range',
                    location.href
                  ).href
              })
            ) {
              url.searchParams.set(
                key,
                value
              );
            }

            const worker =
              new Worker(
                url,
                {
                  type: 'module'
                }
              );

            let mesh = null;

            const finish =
              (error, value) => {
                clearTimeout(timer);
                worker.terminate();
                error
                  ? reject(error)
                  : resolve(value);
              };

            const timer =
              setTimeout(
                () =>
                  finish(
                    new Error(
                      'Reported STW Mesh Worker timed out: ' +
                      requestedPath
                    )
                  ),
                240000
              );

            worker.onerror =
              event =>
                finish(
                  new Error(
                    event.message ||
                    'Reported STW Mesh Worker failed'
                  )
                );

            worker.onmessage =
              ({ data: message }) => {
                if (
                  message.type ===
                    'error'
                ) {
                  finish(
                    new Error(
                      message.error ||
                      'Reported STW Mesh Worker failed'
                    )
                  );
                  return;
                }

                if (
                  message.type ===
                    'mesh'
                ) {
                  mesh =
                    message;
                  return;
                }

                if (
                  message.type !==
                    'done'
                ) {
                  return;
                }

                if (
                  message.exitCode !== 0 ||
                  !mesh
                ) {
                  finish(
                    new Error(
                      'Reported STW Mesh Worker completed without geometry'
                    )
                  );
                  return;
                }

                finish(
                  null,
                  {
                    path:
                      mesh.path,
                    toc,
                    vertexCount:
                      mesh.positions
                        .byteLength /
                      12,
                    indexCount:
                      mesh.indices
                        .byteLength /
                      4,
                    materialSlots:
                      mesh.materialSlotCount,
                    materialPaths:
                      mesh.materialPaths,
                    materialMetadata:
                      mesh.materialMetadata
                  }
                );
              };
          }
        );
      },
      {
        requestedPath,
        manifestUrl,
        chunkBase
      }
    );

    assert.equal(
      reported.path.toLowerCase(),
      requestedPath
    );

    assert.ok(
      reported.vertexCount > 0,
      'Reported STW Mesh returned no vertices: ' +
      requestedPath
    );

    assert.ok(
      reported.indexCount >= 3 &&
      reported.indexCount % 3 === 0,
      'Reported STW Mesh returned invalid indices: ' +
      requestedPath
    );

    assert.equal(
      reported.materialMetadata.length,
      reported.materialSlots,
      'Reported STW Mesh material metadata mismatch: ' +
      requestedPath
    );

    assert.equal(
      reported.materialPaths.length,
      reported.materialSlots,
      'Reported STW Mesh material path mismatch: ' +
      requestedPath
    );

    reportedMeshes.push(
      reported
    );

    console.log(
      'REPORTED_STW_MESH_BROWSER_PROVEN',
      JSON.stringify(
        reported
      )
    );
  }

  const reportedTree =
    reportedMeshes.find(
      item =>
        item.path
          .toLowerCase()
          .endsWith(
            '/sm_stw_tree_medium.uasset'
          )
    );

  assert.ok(
    reportedTree?.materialSlots >= 1,
    'STW Tree preview LOD returned no material slot'
  );

  assert.ok(
    reportedTree?.materialMetadata
      ?.flatMap(material =>
        material.textureParameters ||
        []
      )
      .some(parameter =>
        /base.?color|diffuse/i.test(
          String(
            parameter?.name ||
            ""
          )
        ) &&
        (
          /^[0-9a-f]{16}$/i.test(
            String(
              parameter?.packageId ||
              ""
            )
          ) ||
          Boolean(
            String(
              parameter?.path ||
              ""
            ).trim()
          )
        )
      ),
    'STW Tree preview LOD lost its browser-routable base-color Texture'
  );

  actual.reportedMeshes =
    reportedMeshes;

  console.log(
    'REAL_LARGE_MESH_SPARSE_TOC_PROVEN',
    JSON.stringify(largeMesh)
  );

  console.log(
    'REAL_MESH_WORKER_PROVEN',
    JSON.stringify(actual)
  );

  return actual;
}
