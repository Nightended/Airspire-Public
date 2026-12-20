from pathlib import Path
import plistlib
import runpy
import tempfile
import unittest

MODULE = runpy.run_path(str(Path(__file__).with_name("generate-build-identity.py")))
choose = MODULE["choose"]
prepare = MODULE["prepare"]
GOOD = dict(GITHUB_ACTIONS="true", GITHUB_RUN_NUMBER="12",
            GITHUB_RUN_ATTEMPT="2", GITHUB_SHA="1234abcd" + "0" * 32)


class TestIdentity(unittest.TestCase):
    def test_ci_identity(self):
        self.assertEqual(choose(GOOD), ("12.2", "M2.4 | Build 12.2 | 1234abcd"))
        for key, val in (("GITHUB_RUN_NUMBER", "0"), ("GITHUB_RUN_NUMBER", "12345"),
                         ("GITHUB_RUN_ATTEMPT", "100"), ("GITHUB_SHA", "12\n"),
                         ("GITHUB_RUN_ATTEMPT", '1";boom')):
            with self.subTest(key=key, val=val), self.assertRaises(ValueError):
                choose(dict(GOOD, **{key: val}))

    def test_csharp_and_plist_share_identity(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            plist = root / "Info.plist"
            plist.write_bytes(plistlib.dumps(dict(CFBundleIdentifier="local.airspire.pinned-probe",
                                                   UIDeviceFamily=[2], CFBundleVersion="1")))
            self.assertEqual(prepare(root, GOOD), "12.2")
            info = plistlib.loads(plist.read_bytes())
            self.assertEqual((info["CFBundleVersion"], info["UIDeviceFamily"]), ("12.2", [2]))
            self.assertIn('Label = "M2.4 | Build 12.2 | 1234abcd"', (root / "BuildIdentity.g.cs").read_text())
            with self.assertRaises(FileExistsError):
                prepare(root, GOOD)

    def test_local_label_not_confusable(self):
        self.assertIn("LOCAL", choose({})[1])
