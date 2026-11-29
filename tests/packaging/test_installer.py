import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location('installer', ROOT / 'scripts/package-installer.py')
package = importlib.util.module_from_spec(spec)
spec.loader.exec_module(package)


class InstallerSelectionTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.client = self.root / 'Amplifier'
        self.client.mkdir()
        (self.client / 'Amplifier.exe').write_bytes(b'MZfixture')
        self.manifest = self.root / 'client.json'
        self.metadata = dict(schema_version=1, product='amplifier-client-windows',
                             version='0.1.0-preview.4', source='a' * 40,
                             targets=['windows-x86_64'], entrypoint='Amplifier.exe')
        self.manifest.write_text(json.dumps(self.metadata))

    def full(self):
        host = self.client / 'support/host'
        host.mkdir(parents=True)
        for filename in ('host.zip', 'host.manifest.json', 'Setup.exe'):
            (host / filename).write_bytes(b'captured ' + filename.encode())
        delivery = dict(schema_version=1, version='1.2.3', source='b' * 40,
                        target='windows-x86_64', asset_name='amplifier-unified-1.2.3-windows-x86_64.zip',
                        archive_sha256=package.digest(host / 'host.zip'),
                        manifest_sha256=package.digest(host / 'host.manifest.json'))
        setup = dict(schema_version=1, version='1.2.3', source='b' * 40,
                     asset_name='AmplifierUnifiedSetup-1.2.3-windows-x64.exe',
                     sha256=package.digest(host / 'Setup.exe'), bytes=(host / 'Setup.exe').stat().st_size)
        (host / 'delivery.json').write_text(json.dumps(delivery))
        (host / 'setup.json').write_text(json.dumps(setup))
        receipt = dict(schema_version=1, product='amplifier-desktop', target='windows-x86_64',
                       client={**self.metadata, 'path': 'Amplifier'}, host_setup=setup,
                       host={k: delivery[k] for k in ('version', 'source', 'archive_sha256', 'manifest_sha256')})
        receipt['host']['path'] = 'Amplifier/support/host/host.zip'
        composition = self.root / 'desktop.json'
        composition.write_text(json.dumps(receipt))
        return composition

    def test_client_only_does_not_require_a_host(self):
        value, files, full = package.selection(self.client, self.manifest)
        self.assertIsNone(full)
        self.assertEqual(value, self.metadata)
        self.assertEqual(files[0]['sha256'], package.digest(self.client / 'Amplifier.exe'))

    def test_full_preserves_exact_original_host_and_setup(self):
        composition = self.full()
        _, files, full = package.selection(self.client, self.manifest, composition)
        self.assertIsNotNone(full)
        self.assertEqual(len(files), 6)
        self.assertEqual(next(f['sha256'] for f in files if f['path'] == 'support/host/host.zip'),
                         full['host']['archive_sha256'])

    def test_full_cannot_be_relabelled_client_only(self):
        self.full()
        with self.assertRaisesRegex(ValueError, 'composition receipt'):
            package.selection(self.client, self.manifest)

    def test_changed_composed_files_are_refused(self):
        for filename in ('host.zip', 'Setup.exe', 'host.manifest.json'):
            with self.subTest(filename=filename):
                composition = self.full() if not (self.root / 'desktop.json').exists() else self.root / 'desktop.json'
                path = self.client / 'support/host' / filename
                original = path.read_bytes()
                path.write_bytes(b'changed')
                with self.assertRaisesRegex(ValueError, 'artifact changed'):
                    package.selection(self.client, self.manifest, composition)
                path.write_bytes(original)

    def test_other_client_source_is_not_selected(self):
        composition = self.full()
        value = json.loads(composition.read_text())
        value['client']['source'] = 'c' * 40
        composition.write_text(json.dumps(value))
        with self.assertRaisesRegex(ValueError, 'select this client'):
            package.selection(self.client, self.manifest, composition)

    def test_other_architecture_is_refused(self):
        self.metadata['targets'] = ['windows-aarch64']
        self.manifest.write_text(json.dumps(self.metadata))
        with self.assertRaisesRegex(ValueError, 'Windows x64'):
            package.selection(self.client, self.manifest)

    def test_link_cannot_enter_installer(self):
        try:
            (self.client / 'alias').symlink_to(self.manifest)
        except OSError:
            self.skipTest('symlink creation unavailable')
        with self.assertRaisesRegex(ValueError, 'link'):
            package.selection(self.client, self.manifest)

    def test_windows_path_aliases_and_reserved_names_are_refused(self):
        for name in ('NUL.txt', 'x.', 'trailing ', 'bad:name'):
            with self.subTest(name=name):
                try:
                    path = self.client / name
                    path.write_bytes(b'x')
                except OSError:
                    continue  # Native Windows itself refuses these filenames.
                with self.assertRaises(ValueError):
                    package.selection(self.client, self.manifest)
                path.unlink()

    def test_build_requires_native_windows(self):
        if package.os.name == 'nt':
            self.skipTest('non-Windows admission check')
        with self.assertRaisesRegex(ValueError, 'on Windows'):
            package.build(self.client, self.manifest, self.root / 'output')


if __name__ == '__main__':
    unittest.main()
