"""Validate SDK bundling offline before CI downloads the pinned release."""
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import tarfile
import tempfile
import unittest

spec = importlib.util.spec_from_file_location('sdk', Path(__file__).resolve().parents[1] / 'tools/TmapTool/bundle_sdk.py')
sdk = importlib.util.module_from_spec(spec)
spec.loader.exec_module(sdk)


def fixture(extra=None):
    output = io.BytesIO()
    with tarfile.open(fileobj=output, mode='w:gz') as archive:
        files = {name: b'test' for name in ('LICENSE', 'COPYRIGHT', 'NOTICE.md', 'THIRD_PARTY_NOTICES.md',
                 'tools/import_osm.py', 'tools/tmap_pack.py', 'tools/compose_map.py', 'tools/stream_sections.py')}
        files['library.json'] = json.dumps(dict(version=sdk.VERSION)).encode()
        for name, data in files.items():
            member = tarfile.TarInfo(f'tmap-{sdk.VERSION}/' + name)
            member.size = len(data)
            archive.addfile(member, io.BytesIO(data))
        if extra is not None:
            archive.addfile(extra, io.BytesIO(b'bad'))
    return output.getvalue()


class BundleSdkTests(unittest.TestCase):
    def test_preserves_tools_and_notices(self):
        payload = fixture()
        with tempfile.TemporaryDirectory() as temporary:
            target = Path(temporary) / 'sdk'
            sdk.install_archive(payload, target, digest=hashlib.sha256(payload).hexdigest())
            self.assertTrue((target / 'tools/compose_map.py').is_file())
            self.assertEqual(json.loads((target / 'distribution.json').read_text())['version'], sdk.VERSION)
            with self.assertRaises(FileExistsError):
                sdk.install_archive(payload, target, digest=hashlib.sha256(payload).hexdigest())

    def test_mismatched_digest_does_not_publish(self):
        with tempfile.TemporaryDirectory() as temporary:
            target = Path(temporary) / 'sdk'
            with self.assertRaises(ValueError):
                sdk.install_archive(fixture(), target, digest='0' * 64)
            self.assertFalse(target.exists())

    def test_rejects_traversal_and_links(self):
        for member in (tarfile.TarInfo(f'tmap-{sdk.VERSION}/../escape'), tarfile.TarInfo(f'tmap-{sdk.VERSION}/link')):
            if member.name.endswith('/link'):
                member.type = tarfile.SYMTYPE
                member.linkname = '../escape'
            payload = fixture(member)
            with tempfile.TemporaryDirectory() as temporary:
                target = Path(temporary) / 'sdk'
                with self.assertRaises(ValueError):
                    sdk.install_archive(payload, target, digest=hashlib.sha256(payload).hexdigest())
                self.assertFalse(target.exists())


if __name__ == '__main__':
    unittest.main()
