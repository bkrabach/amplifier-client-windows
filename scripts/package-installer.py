"""Build an unsigned current-user Windows installer from a selected client tree.

The full path consumes Unified's composed tree unchanged. Inno Setup is a build
tool only; no package manager or downloader runs on the consumer's computer.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def regular(path):
    mode = path.lstat()
    if path.is_symlink() or getattr(mode, 'st_file_attributes', 0) & 0x400:
        raise ValueError('Installer input contains a link or reparse point.')
    if not stat.S_ISREG(mode.st_mode):
        raise ValueError('Installer inputs must be regular files.')


def quoted(value):
    # Inno expands braces in runtime strings, but doubled opening braces are literal.
    if any(c in str(value) for c in '\r\n\0'):
        raise ValueError('An installer path contains control characters.')
    return '"' + str(value).replace('{', '{{').replace('"', '""') + '"'


def inventory(client):
    result = []
    seen = set()
    for path in sorted(client.rglob('*')):
        mode = path.lstat()
        if path.is_symlink() or getattr(mode, 'st_file_attributes', 0) & 0x400:
            raise ValueError('Installer input contains a link or reparse point.')
        relative = path.relative_to(client).as_posix()
        key = relative.casefold()
        invalid = any(any(c in part for c in '\r\n\0:<>"|?*') or part.endswith((' ', '.'))
                      or re.fullmatch(r'(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\..*)?', part, re.I)
                      for part in path.relative_to(client).parts)
        if key in seen or invalid:
            raise ValueError('Installer input has an ambiguous Windows path.')
        seen.add(key)
        if path.is_dir():
            continue
        regular(path)
        result.append({'path': relative, 'sha256': digest(path), 'bytes': mode.st_size})
    return result


def selection(client, manifest, composition=None):
    if client.is_symlink() or getattr(client.lstat(), 'st_file_attributes', 0) & 0x400:
        raise ValueError('The client directory cannot be a link.')
    client = client.resolve(strict=True)
    regular(manifest)
    value = json.loads(manifest.read_text(encoding='utf-8'))
    if (value.get('schema_version') != 1 or value.get('product') != 'amplifier-client-windows'
            or value.get('targets') != ['windows-x86_64'] or value.get('entrypoint') != 'Amplifier.exe'
            or not re.fullmatch('[0-9a-f]{40}', value.get('source', ''))
            or not re.fullmatch(r'[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.]+)?', value.get('version', ''))):
        raise ValueError('The installer needs an exact Windows x64 client build manifest.')
    files = inventory(client)
    regular(client / 'Amplifier.exe')
    with (client / 'Amplifier.exe').open('rb') as stream:
        signature = stream.read(2)
    if signature != b'MZ':
        raise ValueError('The client is not a Windows executable.')
    full = (client / 'support/host').exists()
    if full != (composition is not None):
        raise ValueError('A full package requires its selected Unified composition receipt.')
    receipt = None
    if composition is not None:
        regular(composition)
        receipt = json.loads(composition.read_text(encoding='utf-8'))
        if (receipt.get('schema_version') != 1 or receipt.get('product') != 'amplifier-desktop'
                or receipt.get('target') != 'windows-x86_64'
                or receipt.get('client') != {**value, 'path': client.name}
                or composition.parent.resolve() / client.name != client):
            raise ValueError('The composition receipt does not select this client tree.')
        host = client / 'support/host'
        delivery = json.loads((host / 'delivery.json').read_text(encoding='utf-8'))
        setup = json.loads((host / 'setup.json').read_text(encoding='utf-8'))
        selected = receipt['host']
        if (selected['path'] != client.name + '/support/host/host.zip'
                or selected['archive_sha256'] != delivery['archive_sha256']
                or selected['manifest_sha256'] != delivery['manifest_sha256']
                or selected['version'] != delivery['version'] or selected['source'] != delivery['source']
                or setup['version'] != selected['version'] or setup['source'] != selected['source']
                or receipt.get('host_setup') != setup):
            raise ValueError('The selected host and native setup do not match the composition.')
        for filename, expected in [('host.zip', delivery['archive_sha256']),
                                   ('host.manifest.json', delivery['manifest_sha256']),
                                   ('Setup.exe', setup['sha256'])]:
            if digest(host / filename) != expected:
                raise ValueError('A composed host artifact changed before installer packaging.')
        if (host / 'Setup.exe').stat().st_size != setup['bytes']:
            raise ValueError('The composed native setup size changed.')
    return value, files, receipt


def build(client, manifest, output, *, composition=None, compiler=None):
    if os.name != 'nt':
        raise ValueError('Compile the native installer on Windows.')
    client, manifest, output = map(Path, (client, manifest, output))
    # Inno resolves relative Source paths beside its .iss, not our invocation.
    # Keep the original spelling for link admission, then use the selected
    # canonical directory when writing the explicit compiler file list.
    value, files, full = selection(client, manifest, composition)
    client = client.resolve(strict=True)
    if output.exists() or output.resolve().is_relative_to(client):
        raise ValueError('Installer output must be a new directory outside the client input.')
    compiler = Path(compiler or Path(os.environ.get('ProgramFiles(x86)', r'C:\Program Files (x86)')) / 'Inno Setup 6/ISCC.exe')
    regular(compiler)
    kind = 'full' if full else 'client-only'
    name = f"Amplifier-{value['version']}-{kind}-windows-x64"
    output.mkdir(parents=True)
    with tempfile.TemporaryDirectory(prefix='amplifier-installer-') as temporary:
        filelist = Path(temporary) / 'files.iss'
        lines = []
        for item in files:
            relative = Path(item['path'])
            parent = str(relative.parent).replace('{', '{{')
            dest = '{app}' + ('\\' + parent if relative.parent != Path('.') else '')
            # The trusted destination constant is intentional; source paths are escaped.
            lines.append(f'Source: {quoted(client / relative)}; DestDir: "{dest}"; Flags: ignoreversion')
        filelist.write_text('\n'.join(lines) + '\n', encoding='utf-8-sig')
        subprocess.run([str(compiler), '/Qp', f'/DProductVersion={value["version"]}',
                        f'/DPackageKind={kind}', f'/DArtifactDirectory={output.resolve()}',
                        f'/DArtifactName={name}', f'/DFileList={filelist}',
                        str(ROOT / 'installer/Amplifier.iss')], check=True)
    # Do not publish a receipt if staging changed while the compiler read it.
    if selection(client, manifest, composition)[1] != files:
        raise ValueError('The input tree changed while the installer was being compiled.')
    artifact = output / (name + '.exe')
    regular(artifact)
    # ISCC prints its version/help to stderr and deliberately returns 1 for /?.
    compiler_help = subprocess.run([str(compiler), '/?'], capture_output=True, text=True,
                                   errors='replace', check=False)
    if compiler_help.returncode not in (0, 1):
        raise ValueError('Could not observe the native compiler identity.')
    compiler_identity = (compiler_help.stdout + compiler_help.stderr).strip().splitlines()[:4]
    if not compiler_identity:
        raise ValueError('The native compiler returned no identity.')
    result = {'schema_version': 1, 'product': 'amplifier-client-windows-installer',
              'kind': kind, 'client': value, 'composition_sha256': digest(composition) if composition else None,
              'artifact': artifact.name, 'sha256': digest(artifact), 'bytes': artifact.stat().st_size,
              'compiler_sha256': digest(compiler), 'compiler_version': compiler_identity,
              'build_tools': {name: digest(ROOT / name) for name in
                              ('scripts/package-installer.py', 'installer/Amplifier.iss')},
              'files': files, 'signed': False, 'public_acceptance': False}
    (output / 'installer.json').write_text(json.dumps(result, indent=2) + '\n', encoding='utf-8')
    return result


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--client', type=Path, required=True)
    parser.add_argument('--client-manifest', type=Path, required=True)
    parser.add_argument('--composition', type=Path)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--compiler', type=Path)
    args = parser.parse_args()
    print(json.dumps(build(args.client, args.client_manifest, args.output,
                           composition=args.composition, compiler=args.compiler), indent=2))
