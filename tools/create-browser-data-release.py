#!/usr/bin/env python3
"""Validate and package generated Fortnite browser data without Actions or credentials."""

import argparse
import gzip
import hashlib
import json
from pathlib import Path
import re
import subprocess
import tarfile
import tempfile
from urllib.parse import urlsplit


PART_BYTES = 7 * 1024 * 1024
INDEX_SCHEMAS = {
    'asset-list': 'novasparx.asset-list.v1',
    'location-index': 'novasparx.asset-locations.v1',
    'studio-location-index': 'novasparx.asset-locations.v1',
    'package-id-index': 'novasparx.package-locations.v1',
    'reference-index': 'novasparx.asset-references.v1',
}


def regular_file(path):
    if path.is_symlink() or not path.is_file():
        raise ValueError(f'Expected a regular file: {path}')


def file_record(path, name):
    regular_file(path)
    digest = hashlib.sha256()
    with path.open('rb') as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b''):
            digest.update(chunk)
    return {'path': name, 'bytes': path.stat().st_size, 'sha256': digest.hexdigest()}


def read_json(path, compressed=False):
    regular_file(path)
    try:
        opener = gzip.open if compressed else open
        with opener(path, 'rt', encoding='utf-8') as handle:
            value = json.load(handle)
        if not isinstance(value, dict):
            raise ValueError('Expected a JSON object')
        return value
    except (OSError, EOFError, UnicodeError, ValueError) as error:
        label = 'gzip/JSON' if compressed else 'JSON'
        raise ValueError(f'Invalid {label} file: {path}') from error


def integer(value, label):
    if type(value) is not int or value < 0:
        raise ValueError(f'Invalid {label}')
    return value


def package_path(value):
    return (
        isinstance(value, str) and value.startswith('/') and len(value) <= 1024
        and not any(character.isspace() or ord(character) < 32 or character in '\\:' for character in value)
        and all(segment and segment not in ('.', '..') for segment in value[1:].split('/'))
    )


def reference_shard(key):
    result = 2166136261
    for byte in key.lower().encode('utf-8'):
        result = ((result ^ byte) * 16777619) & 0xffffffff
    return f'{result & 255:02x}'


def validate_inputs(web, mappings):
    manifests, sources = {}, {}
    for name, schema in INDEX_SCHEMAS.items():
        folder = web / name
        if folder.is_symlink() or not folder.is_dir():
            raise ValueError(f'Expected a regular directory: {folder}')
        manifest_path = folder / 'manifest.json'
        manifest = read_json(manifest_path)
        if manifest.get('schema') != schema:
            raise ValueError(f'Unexpected manifest schema: {manifest_path}')
        manifests[name] = manifest
        sources[f'{name}/manifest.json'] = manifest_path

    build = manifests['asset-list'].get('fortniteVersion')
    if not isinstance(build, str) or not re.search(r'-CL-\d+', build):
        raise ValueError('Fortnite build must include its exact changelist')
    if any(value.get('fortniteVersion') != build for value in manifests.values()):
        raise ValueError('Fortnite build differs between generated index manifests')

    for name in ['location-index', 'studio-location-index', 'package-id-index']:
        folder, manifest = web / name, manifests[name]
        shards = {f'{index:02x}.json.gz' for index in range(256)}
        if manifest.get('shards') != 256 or manifest.get('path') != '{shard}.json.gz' or {item.name for item in folder.iterdir()} != shards | {'manifest.json'}:
            raise ValueError(f'{name} must contain exactly its declared 256 shards and manifest')
        package = name == 'package-id-index'
        expected_hash = 'package-id-low-byte' if package else 'fnv1a32-low-byte'
        if manifest.get('hash') != expected_hash:
            raise ValueError(f'Unexpected index hash scheme: {name}')
        entries = 0
        for shard in sorted(shards):
            path = folder / shard
            data = read_json(path, compressed=True)
            if data.get('schema') != INDEX_SCHEMAS[name] or data.get('valueProperty') != ('path-tab-toc' if package else 'toc'):
                raise ValueError(f'Unexpected shard schema: {path}')
            items = data.get('items')
            if not isinstance(items, dict) or any(not isinstance(key, str) or not isinstance(value, str) for key, value in items.items()):
                raise ValueError(f'Invalid shard items: {path}')
            entries += len(items)
            sources[f'{name}/{shard}'] = path
        if entries != integer(manifest.get('entries'), f'{name} entries'):
            raise ValueError(f'Index counts differ from manifest: {name}')
        # Historical routing manifests estimate gzip bytes; inventory uses actual sizes.
        integer(manifest.get('bytes'), f'{name} bytes')

    asset_manifest = manifests['asset-list']
    folder = web / 'asset-list'
    if asset_manifest.get('path') != 'fortnite_assets.gz' or {item.name for item in folder.iterdir()} != {'manifest.json', 'fortnite_assets.gz'}:
        raise ValueError('Unexpected asset-list files')
    asset_file = folder / 'fortnite_assets.gz'
    asset_record = file_record(asset_file, 'asset-list/fortnite_assets.gz')
    if asset_record['bytes'] != integer(asset_manifest.get('bytes'), 'asset-list bytes'):
        raise ValueError('Asset-list bytes differ from manifest')
    if asset_record['sha256'] != asset_manifest.get('sha256'):
        raise ValueError('Asset-list hash differs from manifest')
    asset_count = 0
    try:
        with gzip.open(asset_file, 'rt', encoding='utf-8') as handle:
            for line in handle:
                value = line.strip()
                if not value or not value.lower().endswith(('.uasset', '.umap')):
                    raise ValueError('Invalid canonical asset path')
                asset_count += 1
    except (OSError, EOFError, UnicodeError) as error:
        raise ValueError('Invalid asset-list gzip') from error
    if asset_count != integer(asset_manifest.get('entries'), 'asset-list entries') or asset_count < 1:
        raise ValueError('Canonical asset count differs from manifest')
    sources[asset_record['path']] = asset_file

    reference = manifests['reference-index']
    families = {
        'mesh': ('meshToBlueprints', 'blueprints'),
        'blueprint': ('blueprintToMeshes', 'meshes'),
    }
    actual_reference_counts = dict.fromkeys(families, 0)
    for path in (web / 'reference-index').rglob('*'):
        relative = path.relative_to(web).as_posix()
        if path.is_symlink():
            raise ValueError(f'Expected a regular file: {path}')
        if path.is_dir():
            if relative not in ['reference-index/mesh', 'reference-index/blueprint']:
                raise ValueError(f'Unexpected reference directory: {path}')
            continue
        if relative == 'reference-index/manifest.json':
            continue
        if not re.fullmatch(r'reference-index/(mesh|blueprint)/[0-9a-f]{2}\.json\.gz', relative):
            raise ValueError(f'Unexpected reference file: {path}')
        data = read_json(path, compressed=True)
        family = path.parent.name
        if data.get('schema') != INDEX_SCHEMAS['reference-index'] or data.get('valueProperty') != families[family][1]:
            raise ValueError(f'Unexpected reference shard schema: {path}')
        items = data.get('items')
        if not isinstance(items, dict) or not items:
            raise ValueError(f'Invalid reference shard items: {path}')
        for key, targets in items.items():
            if not package_path(key) or key != key.lower() or reference_shard(key) != path.name[:2]:
                raise ValueError(f'Invalid reference package path or shard routing: {path}')
            if not isinstance(targets, list) or not targets or any(not package_path(target) for target in targets):
                raise ValueError(f'Invalid reference target package paths: {path}')
        actual_reference_counts[family] += len(items)
        sources[relative] = path

    for family, (property_name, _) in families.items():
        declaration = reference.get(property_name)
        if not isinstance(declaration, dict):
            raise ValueError(f'Invalid reference declaration: {property_name}')
        expected_count = integer(declaration.get('entries'), 'reference entries')
        if actual_reference_counts[family] != expected_count:
            raise ValueError(f'Actual reference entry count differs from {property_name} declaration')
        if expected_count and (declaration.get('path') != f'{family}/{{shard}}.json.gz' or reference.get('hash') != 'fnv1a32-low-byte'):
            raise ValueError(f'Invalid reference shard path or hash scheme: {property_name}')
    reference_entries = sum(actual_reference_counts.values())

    regular_file(mappings)
    with mappings.open('rb') as handle:
        if handle.read(2) != b'\xc4\x30':
            raise ValueError('Mappings must be an uncompressed USMAP file')
    sources['mappings/current.usmap'] = mappings
    available = reference.get('available', True) is not False and reference_entries > 0
    reference_status = {'available': available}
    if not available:
        reference_status['reason'] = reference.get('reason') or 'Reference index contains no relationships.'
    return build, asset_count, reference_status, sources


def validate_manifest_sources(path, build):
    snapshot = read_json(path)
    if set(snapshot) != {'live', 'studio'}:
        raise ValueError('Manifest sources must declare Live and Studio')
    for kind, source in snapshot.items():
        if not isinstance(source, dict) or set(source) != {'url', 'id', 'fullBuild', 'hash', 'size'}:
            raise ValueError(f'Invalid manifest source fields: {kind}')
        if source['fullBuild'] != build:
            raise ValueError(f'Fortnite build differs from {kind} manifest source')
        url = urlsplit(source['url'])
        if url.scheme != 'https' or url.hostname not in {
            'export-service-new.dillyapis.com', 'fortnite-direct.dillycdn.com', 'stormforge.dillycdn.com'
        } or url.username or url.password or url.fragment or url.port not in (None, 443):
            raise ValueError(f'Manifest source must use an approved public HTTPS Dilly URL: {kind}')
        if not isinstance(source['id'], (str, int)) or isinstance(source['id'], bool) or not str(source['id']):
            raise ValueError(f'Invalid manifest source ID: {kind}')
        if not isinstance(source['hash'], str) or not re.fullmatch(r'[0-9a-fA-F]{32,64}', source['hash']):
            raise ValueError(f'Invalid manifest source hash: {kind}')
        if integer(source['size'], f'{kind} manifest size') < 1:
            raise ValueError(f'Invalid manifest source size: {kind}')
    return snapshot


def create_release(web_root, mappings, output, *, producer_revision=None, part_bytes=PART_BYTES, manifest_sources=None):
    web, mappings, output = Path(web_root), Path(mappings), Path(output)
    if type(part_bytes) is not int or part_bytes < 1:
        raise ValueError('Part size must be a positive integer')
    if output.exists() and (not output.is_dir() or any(output.iterdir())):
        raise ValueError('Output directory must be absent or empty')
    build, asset_count, reference, sources = validate_inputs(web, mappings)
    snapshot = None
    if manifest_sources is not None:
        manifest_sources = Path(manifest_sources)
        snapshot = validate_manifest_sources(manifest_sources, build)
        sources['manifest-sources.json'] = manifest_sources
    if producer_revision is None:
        producer_revision = subprocess.check_output(['git', '-C', str(Path(__file__).resolve().parent.parent), 'rev-parse', 'HEAD'], text=True).strip()
    if not re.fullmatch(r'[0-9a-f]{40}', producer_revision):
        raise ValueError('Producer revision must be an exact Git SHA')
    records = [file_record(sources[name], name) for name in sorted(sources)]
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='.browser-data-', dir=output.parent) as temporary:
        temporary = Path(temporary)
        archive = temporary / 'browser-data.tar.gz'
        stage = temporary / 'release'
        stage.mkdir()
        with archive.open('wb') as raw, gzip.GzipFile(filename='', fileobj=raw, mode='wb', mtime=0) as compressed:
            with tarfile.open(fileobj=compressed, mode='w|', format=tarfile.USTAR_FORMAT) as tar:
                for record in records:
                    member = tarfile.TarInfo(record['path'])
                    member.size = record['bytes']
                    member.mode = 0o644
                    with sources[record['path']].open('rb') as handle:
                        tar.addfile(member, handle)
        archive_record = file_record(archive, archive.name)
        parts = []
        with archive.open('rb') as handle:
            while chunk := handle.read(part_bytes):
                part_name = f'browser-data.tar.gz.part{len(parts) + 1:03d}'
                part = stage / part_name
                part.write_bytes(chunk)
                parts.append(file_record(part, part_name))
        manifest = {
            'schema': 'fnaa.browser-data-release.v1', 'fortniteBuild': build,
            'producerRevision': producer_revision, 'archiveSha256': archive_record['sha256'],
            'archiveBytes': archive_record['bytes'], 'assetCount': asset_count,
            'parts': parts, 'files': records,
            'mappings': next(record for record in records if record['path'] == 'mappings/current.usmap'),
            'reference': reference,
            'classes': {'available': False, 'reason': 'The index producer does not export a class map.'},
        }
        if snapshot is not None:
            manifest['manifestSources'] = snapshot
        (stage / 'manifest.json').write_text(json.dumps(manifest, sort_keys=True, indent=2) + '\n', encoding='utf-8')
        if output.exists():
            output.rmdir()
        stage.replace(output)
    return manifest


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--web-root', type=Path, default=Path('web'))
    parser.add_argument('--mappings', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--manifest-sources', type=Path)
    args = parser.parse_args()
    try:
        manifest = create_release(args.web_root, args.mappings, args.output, manifest_sources=args.manifest_sources)
    except (ValueError, OSError, subprocess.CalledProcessError) as error:
        parser.exit(1, f'Browser data release failed: {error}\n')
    print(f"Validated {manifest['assetCount']:,} assets for {manifest['fortniteBuild']}; wrote {len(manifest['parts'])} parts to {args.output}")


if __name__ == '__main__':
    main()
