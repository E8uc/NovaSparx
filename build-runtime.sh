#!/usr/bin/env bash
# Run from the NovaSparx repository root. Needs: .NET 10 SDK, git, curl, python3.
# Run from the repository root. Builds the browser runtime and pushes the archive
# to the runtime-build branch.
set -euo pipefail

if ! dotnet --list-sdks 2>/dev/null | grep -q '^10\.'; then
  curl -sSfL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0
  export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"
fi

dotnet workload install wasm-tools
bash tools/CUE4Parse.BrowserProbe/native/rada/fetch-sdk.sh
dotnet publish tools/CUE4Parse.BrowserProbe/CUE4Parse.BrowserProbe.csproj --configuration Release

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
