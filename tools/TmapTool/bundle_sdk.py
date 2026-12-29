"""Bundle the immutable, authenticated SDK source/tools with a desktop release."""
import argparse
import hashlib
import io
import json
from pathlib import Path, PurePosixPath
import re
import tarfile
import tempfile
import urllib.request

VERSION = '0.3.0'
SHA256 = 'c8b70d0c3b8864d1efc6882842408593e9c014f76f92d3f13e1a18d852a3d4d7'
MAX_ARCHIVE = 8 * 1024 * 1024


def install_archive(payload, destination, version=VERSION, digest=SHA256):
    if len(payload) > MAX_ARCHIVE or hashlib.sha256(payload).hexdigest() != digest:
        raise ValueError('SDK archive size or SHA-256 mismatch')
    destination = Path(destination).resolve()
    if destination.exists():
        raise FileExistsError(destination)
    destination.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='.tmap-sdk-', dir=destination.parent) as temporary:
        stage = Path(temporary) / 'source'
        stage.mkdir()
        total = 0
        with tarfile.open(fileobj=io.BytesIO(payload), mode='r:gz') as archive:
            for index, member in enumerate(archive):
                name = PurePosixPath(member.name)
                if index >= 5000 or not name.parts or name.parts[0] != f'tmap-{version}' or '..' in name.parts:
                    raise ValueError('Unsafe SDK archive path or member count')
                target = stage.joinpath(*name.parts[1:]).resolve()
                if not target.is_relative_to(stage.resolve()) or not (member.isfile() or member.isdir()):
                    raise ValueError('SDK archive links or special files are forbidden')
                if member.isdir():
                    target.mkdir(parents=True, exist_ok=True)
                    continue
                total += member.size
                if member.size < 0 or total > 64 * 1024 * 1024:
                    raise ValueError('SDK source exceeds the extraction budget')
                target.parent.mkdir(parents=True, exist_ok=True)
                with archive.extractfile(member) as source:
                    target.write_bytes(source.read())
        for required in ('LICENSE', 'COPYRIGHT', 'NOTICE.md', 'THIRD_PARTY_NOTICES.md',
                         'tools/import_osm.py', 'tools/tmap_pack.py', 'tools/compose_map.py', 'tools/stream_sections.py'):
            if not (stage / required).is_file():
                raise ValueError('SDK source is missing ' + required)
        if json.loads((stage / 'library.json').read_text())['version'] != version:
            raise ValueError('SDK manifest version mismatch')
        (stage / 'distribution.json').write_text(json.dumps(dict(version=version, archive_sha256=digest,
            source=f'https://github.com/vicliu624/tmap/releases/tag/v{version}'), indent=2) + '\n')
        stage.rename(destination)
    return destination


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', required=True)
    args = parser.parse_args()
    url = f'https://github.com/vicliu624/tmap/releases/download/v{VERSION}/tmap-{VERSION}-source.tar.gz'
    with urllib.request.urlopen(url, timeout=60) as response:
        payload = response.read(MAX_ARCHIVE + 1)
    print(install_archive(payload, args.output))
