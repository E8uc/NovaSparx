#!/usr/bin/env bash
# Run from the repository root. Builds the browser runtime and pushes the archive
# to the runtime-build branch.
set -euo pipefail

if ! dotnet --list-sdks 2>/dev/null | grep -q '^10\.'; then
  curl -sSfL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0
  export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"
fi

dotnet workload install wasm-tools
bash tools/CUE4Parse.BrowserProbe/native/rada/fetch-sdk.sh
# Fortnite 44.00 uses a newer container header than the CUE4Parse package, so build
# against a pinned upstream source revision (set CUE4PARSE_deb2ff599033a7db99d7d5856521597cfa7c2b43="" to use the package).
c4p_ref="${CUE4PARSE_deb2ff599033a7db99d7d5856521597cfa7c2b43-deb2ff599033a7db99d7d5856521597cfa7c2b43}"
extra=()
if [ -n "$c4p_ref" ]; then
  c4p_dir="${TMPDIR:-/tmp}/CUE4Parse"
  if [ ! -d "$c4p_dir/.git" ]; then
    git clone --filter=blob:none https://github.com/FabianFG/CUE4Parse.git "$c4p_dir"
  fi
  git -C "$c4p_dir" fetch -q origin "$c4p_ref" || true
  git -C "$c4p_dir" checkout -q "$c4p_ref"
  git -C "$c4p_dir" submodule update --init --recursive -q || true
  extra=(-p:CUE4ParseSourceProject="$c4p_dir/CUE4Parse/CUE4Parse.csproj")
fi
dotnet publish tools/CUE4Parse.BrowserProbe/CUE4Parse.BrowserProbe.csproj --configuration Release "${extra[@]}"

out=tools/CUE4Parse.BrowserProbe/bin/Release/net10.0
dotnet_js="$(find "$out" -type f -path '*/_framework/dotnet.js' -print -quit)"
test -n "$dotnet_js"
bundle="$(dirname "$(dirname "$dotnet_js")")"
cp tools/CUE4Parse.BrowserProbe/{worker.js,main.js} "$bundle/"

revision="$(git rev-parse HEAD)"
printf '{"schema":"novasparx.browser-runtime-source.v1","sourceRevision":"%s","repository":"E8uc/NovaSparx","referenceFixturesEmbedded":false}\n' "$revision" > "$bundle/runtime-source.json"
name="novasparx-browser-runtime-${revision:0:12}.tar.gz"
tar -czf "$name" -C "$bundle" .


index="$(mktemp -u)"
GIT_INDEX_FILE="$index" git add -f "$name"
tree="$(GIT_INDEX_FILE="$index" git write-tree)"
commit="$(git commit-tree "$tree" -m "Browser runtime ${revision:0:12}")"
git push -f origin "$commit:refs/heads/runtime-build"
rm -f "$index"
echo "Done: $name is on the runtime-build branch."
