import importlib.util
import json
from pathlib import Path
import stat
import tempfile
import unittest
import zipfile

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location('baseline', ROOT / 'scripts/prepare-installer-baseline.py')
baseline = importlib.util.module_from_spec(spec)
spec.loader.exec_module(baseline)


class BaselineSelectionTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.artifact = self.root / 'retained'
        self.artifact.mkdir()
        (self.artifact / 'client-win-x64.json').write_text(json.dumps(dict(source='a'*40,
            product='amplifier-client-windows', targets=['windows-x86_64'], entrypoint='Amplifier.exe', version='0.1.0-preview.4')))

    def write(self, name='Amplifier.exe', symlink=False):
        with zipfile.ZipFile(self.artifact / 'amplifier-windows-preview-x64.zip', 'w') as package:
            info = zipfile.ZipInfo(name)
            if symlink:
                info.create_system = 3
                info.external_attr = (stat.S_IFLNK | 0o777) << 16
            package.writestr(info, b'MZfixture')

    def test_retained_source_is_exact_and_not_historical_installer(self):
        self.write()
        report = baseline.prepare(self.artifact, 'a'*40, self.root/'client')
        self.assertFalse(report['historical_installer'])
        self.assertEqual((self.root/'client/Amplifier.exe').read_bytes(), b'MZfixture')

    def test_other_build_is_refused(self):
        self.write()
        with self.assertRaisesRegex(ValueError, 'identity differs'):
            baseline.prepare(self.artifact, 'b'*40, self.root/'client')

    def test_unsafe_names_and_links_cannot_escape(self):
        for name, link in [('../escape',False),('/absolute',False),('C:/drive',False),('folder\\file',False),('NUL.txt',False),('file. ',False),('Amplifier.exe',True)]:
            with self.subTest(name=name):
                self.write(name,link)
                with self.assertRaisesRegex(ValueError, 'Unsafe'):
                    baseline.prepare(self.artifact, 'a'*40, self.root/'client')
                self.assertFalse((self.root/'client').exists())

    def test_existing_output_is_preserved(self):
        self.write()
        output = self.root/'client'
        output.mkdir()
        (output/'existing').write_text('keep')
        with self.assertRaisesRegex(ValueError, 'new owned'):
            baseline.prepare(self.artifact, 'a'*40, output)
        self.assertEqual((output/'existing').read_text(), 'keep')


if __name__ == '__main__':
    unittest.main()
