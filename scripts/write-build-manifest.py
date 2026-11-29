"""Bind one published native client directory for Unified desktop composition."""
import argparse
import json
from pathlib import Path
import struct
import subprocess
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--client', type=Path, required=True)
    parser.add_argument('--target', choices=('windows-x86_64', 'windows-aarch64'), required=True)
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    if subprocess.check_output(['git', 'status', '--porcelain'], cwd=ROOT).strip():
        raise ValueError('A native build manifest requires an exact clean source checkout.')
    revision = subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=ROOT, text=True).strip()
    executable = args.client / 'Amplifier.exe'
    if executable.is_symlink() or not executable.is_file():
        raise ValueError('The native client executable is missing.')
    with executable.open('rb') as stream:
        if stream.read(2) != b'MZ':
            raise ValueError('The native client is not a Windows executable.')
        stream.seek(0x3c)
        offset = struct.unpack('<I', stream.read(4))[0]
        if offset > 1024 * 1024:
            raise ValueError('The native executable header is invalid.')
        stream.seek(offset)
        if stream.read(4) != b'PE\0\0':
            raise ValueError('The native executable header is invalid.')
        machine = struct.unpack('<H', stream.read(2))[0]
    if machine != {'windows-x86_64': 0x8664, 'windows-aarch64': 0xaa64}[args.target]:
        raise ValueError('The native client executable belongs to another architecture.')
    project = ET.parse(ROOT / 'src/Amplifier.Windows/Amplifier.Windows.csproj')
    value = dict(schema_version=1, product='amplifier-client-windows', version=project.findtext('.//Version'),
                 source=revision, targets=[args.target], entrypoint='Amplifier.exe')
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(value, indent=2) + '\n', encoding='utf-8')


if __name__ == '__main__':
    main()
