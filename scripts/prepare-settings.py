"""Stage only the three shared offline Settings assets from the published app."""
import argparse
import hashlib
import io
import json
from pathlib import Path
from urllib.request import urlopen
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]
FILES = ('native-settings.html', 'assets/native-settings/native-settings.js',
         'assets/native-settings/native-settings.css')


def stage(wheel, pin, output):
    if hashlib.sha256(wheel).hexdigest() != pin['sha256']:
        raise ValueError('Application wheel differs from the selected release')
    with ZipFile(io.BytesIO(wheel)) as archive:
        prefix = 'amplifier_web/static/'
        receipt = json.loads(archive.read(prefix + 'client-component.json'))
        if receipt['source']['revision'] != pin['clientRevision']:
            raise ValueError('Selected shared client differs')
        for name in FILES:
            data = archive.read(prefix + name)
            if hashlib.sha256(data).hexdigest() != receipt['assets'][name]['sha256']:
                raise ValueError('Shared Settings asset differs')
            target = output / name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--wheel', type=Path)
    args = parser.parse_args()
    pin = json.loads((ROOT / 'shared-settings.source.json').read_text())
    version = pin['version']
    url = ('https://github.com/microsoft/amplifier-unified/releases/download/'
           f'v{version}/amplifier_unified-{version}-py3-none-any.whl')
    if args.wheel:
        wheel = args.wheel.read_bytes()
    else:
        with urlopen(url, timeout=120) as response:
            wheel = response.read()
    stage(wheel, pin, ROOT / '.artifacts' / 'Settings')
