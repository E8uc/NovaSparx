import gzip
import hashlib
import importlib.util
import json
from pathlib import Path
import tarfile
import tempfile
import unittest


SCRIPT = Path(__file__).with_name('create-browser-data-release.py')
SPEC = importlib.util.spec_from_file_location('browser_data_release', SCRIPT)
producer = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(producer)
BUILD = '++Fortnite+Release-42.30-CL-58557680-Windows'


def write_json(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value), encoding='utf-8')


def fixture(root):
    web = root / 'web'
    asset = web / 'asset-list' / 'fortnite_assets.gz'
    asset.parent.mkdir(parents=True)
    asset.write_bytes(gzip.compress(b'FortniteGame/Content/A.uasset\nFortniteGame/Content/B.umap\n', mtime=0))
    write_json(asset.parent / 'manifest.json', {
        'schema': 'novasparx.asset-list.v1', 'fortniteVersion': BUILD,
        'entries': 2, 'bytes': asset.stat().st_size,
        'sha256': hashlib.sha256(asset.read_bytes()).hexdigest(), 'path': asset.name
    })
    for name in ['location-index', 'studio-location-index', 'package-id-index']:
        folder = web / name
        folder.mkdir()
        package = name == 'package-id-index'
        schema = 'novasparx.package-locations.v1' if package else 'novasparx.asset-locations.v1'
        total_bytes = 0
        for index in range(256):
            data = {'schema': schema, 'valueProperty': 'path-tab-toc' if package else 'toc', 'items': {}}
            if index == 0:
                key = '0000000000000000' if package else 'fortnitegame/content/a.uasset'
                value = 'FortniteGame/Content/A.uasset\tFortniteGame/Content/Paks/a.utoc' if package else 'FortniteGame/Content/Paks/a.utoc'
                data['items'][key] = value
            compressed = gzip.compress(json.dumps(data).encode(), mtime=0)
            (folder / f'{index:02x}.json.gz').write_bytes(compressed)
            total_bytes += len(compressed)
        write_json(folder / 'manifest.json', {
            'schema': schema, 'fortniteVersion': BUILD, 'entries': 1,
            'bytes': total_bytes, 'shards': 256, 'path': '{shard}.json.gz',
            'hash': 'package-id-low-byte' if package else 'fnv1a32-low-byte',
            **({'valueProperty': 'path-tab-toc'} if package else {})
        })
    write_json(web / 'reference-index' / 'manifest.json', {
        'schema': 'novasparx.asset-references.v1', 'fortniteVersion': BUILD,
        'meshToBlueprints': {'entries': 0}, 'blueprintToMeshes': {'entries': 0}
    })
    mappings = root / 'current.usmap'
    mappings.write_bytes(b'\xc4\x30\x00fixture mappings')
    return web, mappings


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.root = Path(self.temporary.name)
        self.web, self.mappings = fixture(self.root)

    def tearDown(self):
        self.temporary.cleanup()

    def create(self, name='release', **options):
        output = self.root / name
        result = producer.create_release(self.web, self.mappings, output, producer_revision='a' * 40, part_bytes=4096, **options)
        return output, result

    def test_deterministic_parts_reassemble_to_exact_inventory(self):
        (self.web / 'private-source.cs').write_text('private source excluded')
        first, manifest = self.create()
        second, repeated = self.create('repeated')
        self.assertEqual(manifest, repeated)
        self.assertEqual(manifest['schema'], 'fnaa.browser-data-release.v1')
        self.assertEqual(manifest['fortniteBuild'], BUILD)
        self.assertEqual(manifest['assetCount'], 2)
        self.assertFalse(manifest['reference']['available'])
        self.assertFalse(manifest['classes']['available'])
        archive = b''
        for part in manifest['parts']:
            data = (first / part['path']).read_bytes()
            self.assertEqual(data, (second / part['path']).read_bytes())
            self.assertLessEqual(len(data), 4096)
            self.assertEqual(len(data), part['bytes'])
            self.assertEqual(hashlib.sha256(data).hexdigest(), part['sha256'])
            archive += data
        self.assertGreater(len(manifest['parts']), 1)
        self.assertEqual(len(archive), manifest['archiveBytes'])
        self.assertEqual(hashlib.sha256(archive).hexdigest(), manifest['archiveSha256'])
        archive_path = self.root / 'archive.tar.gz'
        archive_path.write_bytes(archive)
        with tarfile.open(archive_path, 'r:gz') as tar:
            self.assertEqual(tar.getnames(), [item['path'] for item in manifest['files']])
            self.assertIn('reference-index/manifest.json', tar.getnames())
            self.assertNotIn('private-source.cs', tar.getnames())
            for item in manifest['files']:
                member = tar.getmember(item['path'])
                self.assertTrue(member.isfile())
                data = tar.extractfile(member).read()
                self.assertEqual(len(data), item['bytes'])
                self.assertEqual(hashlib.sha256(data).hexdigest(), item['sha256'])
        self.assertEqual(manifest['mappings']['sha256'], hashlib.sha256(self.mappings.read_bytes()).hexdigest())

    def test_exact_build_mismatch_rejected_before_output(self):
        path = self.web / 'studio-location-index/manifest.json'
        data = json.loads(path.read_text())
        data['fortniteVersion'] = BUILD.replace('58557680', '58557681')
        write_json(path, data)
        with self.assertRaisesRegex(ValueError, 'Fortnite build'):
            self.create()
        self.assertFalse((self.root / 'release').exists())

    def test_missing_shard_rejected(self):
        (self.web / 'package-id-index/ff.json.gz').unlink()
        with self.assertRaisesRegex(ValueError, '256 shards'):
            self.create()

    def test_wrong_shard_schema_rejected(self):
        shard = self.web / 'location-index/00.json.gz'
        data = json.loads(gzip.decompress(shard.read_bytes()))
        data['schema'] = 'wrong'
        shard.write_bytes(gzip.compress(json.dumps(data).encode(), mtime=0))
        with self.assertRaisesRegex(ValueError, 'schema'):
            self.create()

    def test_routing_byte_estimate_does_not_override_file_inventory(self):
        path = self.web / 'location-index/manifest.json'
        data = json.loads(path.read_text())
        data['bytes'] -= 10 * 256
        write_json(path, data)
        _, manifest = self.create()
        actual = sum(item['bytes'] for item in manifest['files'] if item['path'].startswith('location-index/') and item['path'].endswith('.json.gz'))
        self.assertEqual(actual, data['bytes'] + 10 * 256)

    def test_corrupt_gzip_rejected(self):
        shard = self.web / 'package-id-index/00.json.gz'
        shard.write_bytes(shard.read_bytes()[:-4])
        with self.assertRaisesRegex(ValueError, 'gzip'):
            self.create()

    def test_asset_count_and_hash_are_checked(self):
        path = self.web / 'asset-list/manifest.json'
        original = json.loads(path.read_text())
        for key, value, message in [('entries', 3, 'asset count'), ('sha256', '0' * 64, 'hash')]:
            with self.subTest(key=key):
                write_json(path, {**original, key: value})
                with self.assertRaisesRegex(ValueError, message):
                    self.create()

    def test_private_file_inside_selected_index_rejected(self):
        (self.web / 'location-index/secret.txt').write_text('not published')
        with self.assertRaisesRegex(ValueError, '256 shards'):
            self.create()

    def test_symlink_rejected(self):
        target = self.web / 'location-index/00.json.gz'
        backup = self.root / 'outside.json.gz'
        target.replace(backup)
        target.symlink_to(backup)
        with self.assertRaisesRegex(ValueError, 'regular file'):
            self.create()

    def test_mappings_must_be_usmap(self):
        self.mappings.write_text('not mappings')
        with self.assertRaisesRegex(ValueError, 'USMAP'):
            self.create()

    def reference_fixture(self):
        path = self.web / 'reference-index/manifest.json'
        manifest = json.loads(path.read_text())
        manifest['hash'] = 'fnv1a32-low-byte'
        manifest['meshToBlueprints'] = {'entries': 2, 'path': 'mesh/{shard}.json.gz'}
        manifest['blueprintToMeshes'] = {'entries': 1, 'path': 'blueprint/{shard}.json.gz'}
        write_json(path, manifest)
        relationships = {
            ('mesh', '9f'): ('blueprints', {'/game/props/sm_test': ['/Game/BP/BP_Test']}),
            ('mesh', '57'): ('blueprints', {'/game/props/sm_test2': ['/Game/BP/BP_Test']}),
            ('blueprint', 'b7'): ('meshes', {'/game/bp/bp_test': ['/Game/Props/SM_Test', '/Game/Props/SM_Test2']}),
        }
        for (family, shard), (value_property, items) in relationships.items():
            shard_path = path.parent / family / f'{shard}.json.gz'
            shard_path.parent.mkdir(exist_ok=True)
            shard_path.write_bytes(gzip.compress(json.dumps({
                'schema': 'novasparx.asset-references.v1', 'valueProperty': value_property, 'items': items
            }).encode(), mtime=0))
        return path

    def test_positive_reference_counts_require_corresponding_shards(self):
        path = self.web / 'reference-index/manifest.json'
        manifest = json.loads(path.read_text())
        manifest['meshToBlueprints']['entries'] = 1
        write_json(path, manifest)
        with self.assertRaisesRegex(ValueError, 'reference'):
            self.create()

    def test_sparse_reference_counts_are_source_keys_not_relationships(self):
        self.reference_fixture()
        _, manifest = self.create()
        self.assertTrue(manifest['reference']['available'])
        shards = [item for item in manifest['files'] if item['path'].startswith('reference-index/') and item['path'].endswith('.gz')]
        self.assertEqual(len(shards), 3)

    def test_reference_declared_count_must_equal_actual_keys(self):
        path = self.reference_fixture()
        manifest = json.loads(path.read_text())
        manifest['blueprintToMeshes']['entries'] = 2
        write_json(path, manifest)
        with self.assertRaisesRegex(ValueError, 'reference'):
            self.create()

    def test_reference_path_shape_and_routing_are_checked(self):
        self.reference_fixture()
        shard = self.web / 'reference-index/mesh/9f.json.gz'
        original = json.loads(gzip.decompress(shard.read_bytes()))
        for index, replacement in enumerate(['not-a-package', '/Game/../Private']):
            with self.subTest(path=replacement):
                data = {**original, 'items': {'/game/props/sm_test': [replacement]}}
                shard.write_bytes(gzip.compress(json.dumps(data).encode(), mtime=0))
                with self.assertRaisesRegex(ValueError, 'reference'):
                    self.create(f'invalid-reference-{index}')
        shard.write_bytes(gzip.compress(json.dumps(original).encode(), mtime=0))
        shard.rename(shard.with_name('00.json.gz'))
        with self.assertRaisesRegex(ValueError, 'reference'):
            self.create('invalid-reference-routing')

    def manifest_sources(self):
        return {kind: {
            'url': f'https://export-service-new.dillyapis.com/v1/manifest/{kind}-42.30',
            'id': f'{kind}-42.30', 'fullBuild': BUILD, 'hash': 'b' * 40, 'size': 123
        } for kind in ['live', 'studio']}

    def test_build_matched_manifest_sources_are_archived(self):
        snapshot = self.root / 'sources.json'
        sources = self.manifest_sources()
        write_json(snapshot, sources)
        _, manifest = self.create(manifest_sources=snapshot)
        self.assertEqual(manifest['manifestSources'], sources)
        self.assertIn('manifest-sources.json', [item['path'] for item in manifest['files']])

    def test_mismatched_or_private_manifest_source_rejected(self):
        snapshot = self.root / 'sources.json'
        for key, value, message in [
            ('fullBuild', BUILD.replace('58557680', '58557681'), 'Fortnite build'),
            ('url', 'https://example.org/private.manifest', 'Dilly'),
            ('url', 'https://secret@example.org/private.manifest', 'Dilly'),
        ]:
            with self.subTest(value=value):
                sources = self.manifest_sources()
                sources['studio'][key] = value
                write_json(snapshot, sources)
                with self.assertRaisesRegex(ValueError, message):
                    self.create(manifest_sources=snapshot)


if __name__ == '__main__':
    unittest.main()
