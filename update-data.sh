#!/usr/bin/env bash
# Run from the repository root. Rebuilds the asset indexes for the current Fortnite
# build and pushes the validated release to the data-build branch.
set -euo pipefail

if ! dotnet --list-sdks 2>/dev/null | grep -q '^10\.'; then
  curl -sSfL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0
  export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"
fi

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# Small machines get killed while the archives are mounted, so add swap first.
mem_mb="$(awk '/MemTotal/ {print int($2/1024)}' /proc/meminfo)"
if [ "$mem_mb" -lt 14000 ] && ! swapon --show | grep -q /swapfile; then
  echo "Only ${mem_mb} MB of RAM, adding swap..."
  sudo fallocate -l 12G /swapfile && sudo chmod 600 /swapfile \
    && sudo mkswap /swapfile >/dev/null && sudo swapon /swapfile \
    || echo "Could not add swap, continuing without it."
fi
export DOTNET_GCConserveMemory=7 DOTNET_gcConcurrent=0 DOTNET_TieredPGO=0

echo "Reading the current build from Dilly..."
echo '{"fortniteBuild":"none","manifestSources":{"live":{},"studio":{}}}' > "$work/current.json"
node tools/check-live-build.mjs --current "$work/current.json" > "$work/build.json" || [ $? -eq 10 ]

echo "Building the indexes (this is the long step)..."
( while sleep 3; do awk '/MemTotal/{t=$2} /MemAvailable/{a=$2} END{print int((t-a)/1024)}' /proc/meminfo; done ) > "$work/mem.log" &
sampler=$!
code=0
dotnet run --project tools/NovaSparx.ReferenceIndex -c Release -- "$work/web/reference-index" 2>&1 | tee "$work/index.log" || code=${PIPESTATUS[0]}
kill "$sampler" 2>/dev/null || true
echo "Peak memory use: $(sort -n "$work/mem.log" | tail -1) MB"
if [ "$code" -ne 0 ]; then
  echo "The index build stopped with exit code $code (137 or 143 usually means the machine killed it for memory)."
  free -m
  exit "$code"
fi

# Use the manifest records of the build the indexes were actually made from.
built="$(grep -oE '\+\+Fortnite\+Release-[0-9.]+-CL-[0-9]+-Windows' "$work/index.log" | head -1)"
echo "Indexed build: $built"
node tools/check-live-build.mjs --current "$work/current.json" --build "$built" > "$work/build.json" || [ $? -eq 10 ]
node -e 'const b=require(process.argv[1]);require("fs").writeFileSync(process.argv[2],JSON.stringify(b.manifestSources,null,2))' \
  "$work/build.json" "$work/manifest-sources.json"

mappings="$work/current.usmap"
node - "$mappings" <<'JS'
const fs = require("fs"), zlib = require("zlib");
const find = (v, out = []) => {
  if (typeof v === "string") { if (/^https:\/\//.test(v) && /usmap/i.test(v)) out.push(v); }
  else if (v && typeof v === "object") for (const x of Object.values(v)) find(x, out);
  return out;
};
const score = u => (u.toLowerCase().endsWith(".usmap") ? 50 : 0) + (/latest/i.test(u) ? 10 : 0) - (/zst/i.test(u) ? 20 : 0);
(async () => {
  const direct = process.env.NOVASPARX_MAPPINGS_URL;
  let urls = direct ? [direct] : [];
  for (const api of ["https://fortnite-api.com/v1/mappings", "https://api.fortniteapi.com/v1/mappings"]) {
    if (urls.length) break;
    try {
      const r = await fetch(api);
      if (r.ok) urls = find(await r.json()).sort((a, b) => score(b) - score(a));
    } catch {}
  }
  for (const url of urls) {
    try {
      let b = Buffer.from(await (await fetch(url)).arrayBuffer());
      if (b[0] === 0x1f && b[1] === 0x8b) b = zlib.gunzipSync(b);
      if (b.length < 32 || b.readUInt32BE(0) === 0x28b52ffd) continue;
      fs.writeFileSync(process.argv[2], b);
      console.log("Mappings: " + url);
      return;
    } catch {}
  }
  console.error("No usable .usmap found. Set NOVASPARX_MAPPINGS_URL to a raw or gzip .usmap link.");
  process.exit(1);
})();
JS
python3 tools/create-browser-data-release.py \
  --web-root "$work/web" --mappings "$mappings" \
  --manifest-sources "$work/manifest-sources.json" --output "$work/release"

if [ -n "${NOVASPARX_NO_PUSH:-}" ]; then
  rm -rf data-release-out && cp -r "$work/release" data-release-out
  echo "Done: the release is in data-release-out (not pushed)."
  exit 0
fi

index="$(mktemp -u)"
export GIT_INDEX_FILE="$index"
cp -r "$work/release" data-release
git add -f data-release
tree="$(git write-tree)"
commit="$(git commit-tree "$tree" -m "Browser data $(date -u +%F)")"
git push -f origin "$commit:refs/heads/data-build"
rm -rf data-release "$index"
echo "Done: the release is on the data-build branch."
