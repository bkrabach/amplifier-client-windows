"""Build the shared offline Settings entry from one public client revision."""
from hashlib import sha256
import os
from pathlib import Path
from shutil import which
from subprocess import run
from tempfile import TemporaryDirectory

CLIENT = 'https://github.com/microsoft/amplifier-client-web.git'
REVISION = 'ce2cbe54b2c0b25f6686e4f63697e75e648fef82'
OUTPUT = Path(__file__).resolve().parents[1] / '.artifacts' / 'Settings'
ASSETS = {
    'native-settings.html': 'b8dde4a6e4e63d6365847e080c18794e9986ab6a7f69541b740e7b34aa4063a0',
    'assets/native-settings/native-settings.css': '456df98df413d99f72e0c6848f9debb7fa08894184b4188599eafd52b2af4d9c',
    'assets/native-settings/native-settings.js': '04773b26dfe397efa3f2de17f2ce03f09a05dc975b85ac5374b6bcdee5263627',
}


def build():
    npm = which('npm.cmd' if os.name == 'nt' else 'npm')
    if not npm:
        raise SystemExit('Install Node 22 with npm to build the shared Settings page.')
    with TemporaryDirectory(prefix='amplifier-settings-') as directory:
        def checked(*args):
            run(args, cwd=directory, check=True)

        checked('git', 'init', '--quiet')
        checked('git', 'fetch', '--depth=1', CLIENT, REVISION)
        checked('git', 'checkout', '--detach', REVISION)
        checked(npm, 'ci')
        checked(npm, 'run', 'prepare:inputs')
        checked(npm, 'run', 'build')
        files = {name: (Path(directory) / 'dist' / name).read_bytes() for name in ASSETS}
        if {name: sha256(data).hexdigest() for name, data in files.items()} != ASSETS:
            raise SystemExit('The shared Settings build differs from the selected client.')
        for name, data in files.items():
            target = OUTPUT / name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)


if __name__ == '__main__':
    build()
