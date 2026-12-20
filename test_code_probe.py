import hashlib
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from JointProbe import prepare_deps as deps


class CodeTests(unittest.TestCase):
    def test_pins(self):
        code = (Path(deps.__file__).parent / "CodeProbe.cs").read_text()
        self.assertIn(deps.PIN, code)
        self.assertEqual(len(set(deps.NAMES)), 12)
        self.assertTrue({"sts2", "GodotSharp"}.isdisjoint(deps.NAMES))

    def test_mixed_and_overwrite(self):
        with tempfile.TemporaryDirectory() as path:
            root = Path(path)
            data = root / "data_sts2_windows_x86_64"
            data.mkdir()
            with self.assertRaises(ValueError):
                deps.prepare(root,root)
            for name in reversed(deps.NAMES):
                (data / (name + ".dll")).write_bytes(name.encode())
            target = root / "AirspireDeps.zip"
            with self.assertRaises(ValueError):
                deps.prepare(root,root)
            self.assertFalse(target.exists())
            fixture = deps.build(data)
            with patch.object(deps, "PIN", hashlib.sha256(fixture).hexdigest()):
                deps.prepare(root,root)
                with self.assertRaises(FileExistsError):
                    deps.prepare(root,root)
            self.assertEqual(target.read_bytes(), fixture)
