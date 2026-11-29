"""Unpack a retained exact client build for a current-installer upgrade fixture.

This builds no historical-installer claim: the retained client is wrapped by
today's reviewed installer owner and labelled that way in the test receipt.
"""
import argparse
import hashlib
import json
from pathlib import Path, PurePosixPath
import re
import shutil
import stat
import zipfile


def prepare(artifact, expected_source, output):
    if not re.fullmatch('[0-9a-f]{40}', expected_source):
        raise ValueError('An independently observed exact baseline source is required.')
    manifest = json.loads((artifact / 'client-win-x64.json').read_bytes())
    if (manifest.get('source') != expected_source or manifest.get('product') != 'amplifier-client-windows'
            or manifest.get('targets') != ['windows-x86_64'] or manifest.get('entrypoint') != 'Amplifier.exe'):
        raise ValueError('Retained client identity differs from the selected successful build.')
    archive = artifact / 'amplifier-windows-preview-x64.zip'
    if output.exists() or output.is_symlink():
        raise ValueError('Baseline extraction needs a new owned directory.')
    with zipfile.ZipFile(archive) as package:
        items = package.infolist()
        if len(items) > 10000 or sum(x.file_size for x in items) > 2 * 1024**3:
            raise ValueError('The retained client archive exceeds its bound.')
        seen = set()
        for item in items:
            raw = item.filename.rstrip('/')
            path = PurePosixPath(raw)
            windows_alias = any(part.endswith((' ', '.')) or any(c in part for c in '<>"|?*\r\n\0')
                or re.fullmatch(r'(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\..*)?', part, re.I)
                for part in raw.split('/'))
            if (not raw or path.is_absolute() or '\\' in raw or ':' in raw
                    or windows_alias
                    or any(part in ('', '.', '..') for part in raw.split('/'))
                    or raw.casefold() in seen or stat.S_ISLNK(item.external_attr >> 16)
                    or item.flag_bits & 1):
                raise ValueError('Unsafe or duplicate retained client archive path.')
            seen.add(raw.casefold())
        output.mkdir(parents=True)
        try:
            package.extractall(output)
            if not (output / 'Amplifier.exe').is_file() or (output / 'support/host').exists():
                raise ValueError('Select the prior client-only native build.')
        except BaseException:
            shutil.rmtree(output)
            raise
    with archive.open('rb') as stream:
        archive_hash = hashlib.file_digest(stream, 'sha256').hexdigest()
    return {'source': expected_source, 'version': manifest['version'], 'archive_sha256': archive_hash,
            'historical_installer': False, 'method': 'retained native client wrapped by current installer owner'}


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--artifact', type=Path, required=True)
    parser.add_argument('--source', required=True)
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    result = prepare(args.artifact, args.source, args.output)
    (args.output.parent / 'baseline.json').write_text(json.dumps(result, indent=2) + '\n')
