const MANIFEST_MAX_BYTES = 128 * 1024;
const SHARD_COMPRESSED_MAX_BYTES = 2 * 1024 * 1024;
const SHARD_EXPANDED_MAX_BYTES = 16 * 1024 * 1024;
const MAX_CACHED_SHARDS = 16;

let manifestCache = null;
const shardCache = new Map();

function abortError(signal) {
  const error = new Error(
    "NovaSparx visual lookup was cancelled because a newer request replaced it."
  );
  error.name = "AbortError";
  error.code = "NOVASPARX_REQUEST_REPLACED";
  error.reason = signal?.reason || "cancelled";
  return error;
}

function throwIfAborted(signal) {
  if (signal?.aborted) throw abortError(signal);
}

export function normalizeVisualAssetPath(raw) {
  let value = String(raw || "").trim();

  const quoted = value.match(/^[^']*'(.+)'$/);
  if (quoted) value = quoted[1];

  value = value
    .replaceAll("\\", "/")
    .replace(/^\/+/, "")
    .replace(/[?#].*$/, "");

  if (!value) return "";

  if (!/\.(?:uasset|umap)$/i.test(value)) {
    const slash = value.lastIndexOf("/");
    const objectSeparator = value.indexOf(".", slash + 1);

    if (objectSeparator > slash) {
      value = value.slice(0, objectSeparator);
    }

    value += ".uasset";
  }

  return value.toLowerCase();
}

function shardFor(key) {
  let hash = 2166136261;

  for (const byte of new TextEncoder().encode(key)) {
    hash = Math.imul(hash ^ byte, 16777619) >>> 0;
  }

  return (hash & 0xff).toString(16).padStart(2, "0");
}

function normalizedBase(raw) {
  const base = new URL(
    String(raw || "/visual-index/"),
    document.baseURI
  );

  if (base.origin !== location.origin) {
    throw new Error(
      "NovaSparx visual index must be loaded from the current origin."
    );
  }

  base.hash = "";
  base.search = "";

  if (!base.pathname.endsWith("/")) {
    base.pathname += "/";
  }

  return base;
}

async function readBounded(response, maxBytes, label, signal = null) {
  throwIfAborted(signal);

  if (!response.ok) {
    throw new Error(
      `${label} returned HTTP ${response.status}.`
    );
  }

  const declared = Number(
    response.headers.get("content-length") || 0
  );

  if (declared > maxBytes) {
    try { await response.body?.cancel(); } catch {}
    throw new Error(`${label} exceeded its byte budget.`);
  }

  if (!response.body?.getReader) {
    const bytes = new Uint8Array(await response.arrayBuffer());
    throwIfAborted(signal);

    if (bytes.byteLength > maxBytes) {
      throw new Error(`${label} exceeded its byte budget.`);
    }

    return bytes;
  }

  const reader = response.body.getReader();
  const chunks = [];
  let total = 0;

  try {
    for (;;) {
      throwIfAborted(signal);

      const { value, done } = await reader.read();
      if (done) break;
      if (!value?.byteLength) continue;

      total += value.byteLength;

      if (total > maxBytes) {
        try { await reader.cancel(); } catch {}
        throw new Error(`${label} exceeded its byte budget.`);
      }

      chunks.push(value);
    }
  } finally {
    try { reader.releaseLock(); } catch {}
  }

  throwIfAborted(signal);

  const output = new Uint8Array(total);
  let offset = 0;

  for (const chunk of chunks) {
    output.set(chunk, offset);
    offset += chunk.byteLength;
  }

  return output;
}

async function jsonResponse(url, maxBytes, label, options) {
  const fetchImpl = options.fetch || globalThis.fetch?.bind(globalThis);
  if (!fetchImpl) throw new Error("Fetch is unavailable.");

  const response = await fetchImpl(url, {
    method: "GET",
    credentials: "same-origin",
    cache: options.refresh ? "no-store" : "force-cache",
    signal: options.signal || undefined,
    headers: { accept: "application/json" }
  });

  const bytes = await readBounded(
    response,
    maxBytes,
    label,
    options.signal || null
  );

  try {
    return JSON.parse(new TextDecoder().decode(bytes));
  } catch {
    throw new Error(`${label} contained invalid JSON.`);
  }
}

async function gzipJsonResponse(url, options) {
  if (typeof DecompressionStream !== "function") {
    const error = new Error(
      "This browser does not support the gzip stream required by the NovaSparx visual index."
    );
    error.code = "NOVASPARX_GZIP_UNAVAILABLE";
    throw error;
  }

  const fetchImpl = options.fetch || globalThis.fetch?.bind(globalThis);
  if (!fetchImpl) throw new Error("Fetch is unavailable.");

  const response = await fetchImpl(url, {
    method: "GET",
    credentials: "same-origin",
    cache: options.refresh ? "no-store" : "force-cache",
    signal: options.signal || undefined,
    headers: { accept: "application/gzip,application/octet-stream" }
  });

  const compressed = await readBounded(
    response,
    SHARD_COMPRESSED_MAX_BYTES,
    "NovaSparx visual-index shard",
    options.signal || null
  );

  throwIfAborted(options.signal);

  const expandedStream = new Blob([compressed])
    .stream()
    .pipeThrough(new DecompressionStream("gzip"));

  const expanded = await readBounded(
    new Response(expandedStream),
    SHARD_EXPANDED_MAX_BYTES,
    "NovaSparx expanded visual-index shard",
    options.signal || null
  );

  try {
    return JSON.parse(new TextDecoder().decode(expanded));
  } catch {
    throw new Error(
      "NovaSparx visual-index shard contained invalid JSON."
    );
  }
}

async function loadManifest(base, options) {
  const key = base.toString();

  if (
    !options.refresh &&
    manifestCache?.key === key
  ) {
    return manifestCache.value;
  }

  const manifest = await jsonResponse(
    new URL("manifest.json", base),
    MANIFEST_MAX_BYTES,
    "NovaSparx visual-index manifest",
    options
  );

  if (
    manifest?.schema !== "novasparx.visual-textures.v1" ||
    manifest?.hash !== "fnv1a32-low-byte" ||
    manifest?.valueProperty !== "textures" ||
    !Number.isSafeInteger(Number(manifest?.entries)) ||
    Number(manifest.entries) < 1
  ) {
    throw new Error(
      "NovaSparx visual-index manifest is invalid or empty."
    );
  }

  if (
    options.fortniteVersion &&
    String(manifest.fortniteVersion || "") !==
      String(options.fortniteVersion)
  ) {
    const error = new Error(
      "NovaSparx visual index does not match the active Fortnite build."
    );
    error.code = "NOVASPARX_VISUAL_INDEX_BUILD_MISMATCH";
    throw error;
  }

  manifestCache = {
    key,
    value: manifest
  };

  return manifest;
}

async function loadShard(base, shard, manifest, options) {
  const cacheKey = base.toString() + shard;

  if (!options.refresh && shardCache.has(cacheKey)) {
    const cached = shardCache.get(cacheKey);
    shardCache.delete(cacheKey);
    shardCache.set(cacheKey, cached);
    return cached;
  }

  const document = await gzipJsonResponse(
    new URL(
      String(manifest.path || "{shard}.json.gz")
        .replace("{shard}", shard),
      base
    ),
    options
  );

  if (
    document?.schema !== manifest.schema ||
    document?.valueProperty !== "textures" ||
    !document?.items ||
    typeof document.items !== "object" ||
    Array.isArray(document.items)
  ) {
    throw new Error(
      "NovaSparx visual-index shard schema is invalid."
    );
  }

  shardCache.set(cacheKey, document);

  while (shardCache.size > MAX_CACHED_SHARDS) {
    shardCache.delete(shardCache.keys().next().value);
  }

  return document;
}

function validateTexturePath(raw) {
  const value = String(raw || "")
    .trim()
    .replaceAll("\\", "/")
    .replace(/^\/+/, "");

  if (
    !value ||
    value.length > 1024 ||
    value.includes("..") ||
    value.includes("://") ||
    !value.toLowerCase().endsWith(".uasset")
  ) {
    return null;
  }

  return value;
}

export async function resolveVisualTextures(assetPath, options = {}) {
  throwIfAborted(options.signal);

  const key = normalizeVisualAssetPath(assetPath);
  if (!key) {
    throw new TypeError(
      "NovaSparx visual lookup requires an asset path."
    );
  }

  const base = normalizedBase(options.baseUrl);
  const manifest = await loadManifest(base, options);

  throwIfAborted(options.signal);

  const shard = shardFor(key);
  const document = await loadShard(
    base,
    shard,
    manifest,
    options
  );

  throwIfAborted(options.signal);

  const raw = document.items[key];

  if (!Array.isArray(raw)) {
    return {
      found: false,
      path: key,
      textures: [],
      shard,
      fortniteVersion: manifest.fortniteVersion
    };
  }

  const textures = [];
  const seen = new Set();

  for (const item of raw.slice(0, 64)) {
    const texture = validateTexturePath(item);
    if (!texture) continue;

    const identity = texture.toLowerCase();
    if (seen.has(identity)) continue;

    seen.add(identity);
    textures.push(texture);
  }

  return {
    found: textures.length > 0,
    path: key,
    textures,
    shard,
    fortniteVersion: manifest.fortniteVersion
  };
}

export function clearVisualIndexCache() {
  manifestCache = null;
  shardCache.clear();
}

export function visualIndexStatus() {
  return {
    version: "1.0.0",
    manifestCached: Boolean(manifestCache),
    cachedShards: shardCache.size,
    maxCachedShards: MAX_CACHED_SHARDS
  };
}

globalThis.NovaSparxVisualIndex = Object.freeze({
  version: "1.0.0",
  normalizeVisualAssetPath,
  resolveVisualTextures,
  clearVisualIndexCache,
  status: visualIndexStatus
});
