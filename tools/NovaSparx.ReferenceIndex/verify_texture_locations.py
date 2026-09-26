"""Check generated routing against independently captured live Texture packages."""
import gzip
import json
from pathlib import Path
import sys

root, fixture_path, output = map(Path, sys.argv[1:4])
manifest = json.loads((root / 'manifest.json').read_text())
fixture = json.loads(fixture_path.read_text())
if manifest['fortniteVersion'] != fixture['build']:
    raise SystemExit('Index and desktop Texture reference have different Fortnite builds')
if manifest['schema'] != 'novasparx.asset-locations.v1':
    raise SystemExit('Unexpected location index schema')
proof = []
for target in fixture['selected']:
    key = target['path'].replace('\\', '/').lstrip('/').lower()
    hashed = 2166136261
    for byte in key.encode():
        hashed = ((hashed ^ byte) * 16777619) & 0xFFFFFFFF
    shard = f'{hashed & 255:02x}'
    with gzip.open(root / f'{shard}.json.gz', 'rt') as source:
        data = json.load(source)
    actual = data['items'].get(key)
    expected = target['containerToc']
    # Desktop captures IoStoreReader.Name (basename), while the index stores
    # IoStoreReader.Path (the exact manifest-relative container path).
    if not actual or actual.replace('\\', '/').rsplit('/', 1)[-1].casefold() != expected.replace('\\', '/').rsplit('/', 1)[-1].casefold():
        raise SystemExit(f'Wrong/missing live Texture location: {key}: index={actual!r}, desktop={expected!r}')
    proof.append({'path': target['path'], 'toc': actual, 'shard': shard,
                  'rootClass': target['rootClass'], 'pixelsSha256': target['pixelsSha256']})
if len(proof) < 3:
    raise SystemExit('Need at least three independently captured real Textures')
output.write_text(json.dumps({'build': fixture['build'], 'locations': proof}, indent=2) + '\n')
print(f'LIVE_TEXTURE_INDEX_VERIFIED: {len(proof)} exact paths and containers')
