import hashlib
import json
from pathlib import Path
import struct
import tempfile
import unittest
from unittest.mock import patch

import airspire as a


class TestInventory(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.folder = Path(tmp.name) / "game"
        self.out = Path(tmp.name) / "report.json"
        self.paths = [self.folder / n for n in a.ITEMS]
        self.paths[2].parent.mkdir(parents=True)
        self.paths[0].write_text('{"version":"v1.2.3","ignore":"private"}')
        self.paths[1].write_bytes(b"GDPC" + struct.pack("<4I", 3, 4, 5, 1) + b"x" * (a.BLOCK + 17))
        self.paths[2].write_bytes(b"MZsample")

    def test_hashes_and_privacy(self):
        (self.folder / "account.txt").write_text("private")
        doc = a.save(self.folder, self.out)
        text = self.out.read_text()
        self.assertEqual(json.loads(text), doc)
        self.assertNotIn("private", text)
        self.assertNotIn(self.folder.parent.name, text)
        self.assertEqual(len(doc["files"]), 3)
        for file, row in zip(self.paths, doc["files"]):
            self.assertEqual(row["sha256"], hashlib.sha256(file.read_bytes()).hexdigest())
            self.assertEqual(row["bytes"], file.stat().st_size)

    def test_no_overwrite(self):
        self.out.write_text("keep")
        with self.assertRaises(FileExistsError):
            a.save(self.folder, self.out)
        self.assertEqual(self.out.read_text(), "keep")

    def test_bad_inputs(self):
        for file, invalid in zip(self.paths, [b'{"version":"../x"}', b"GDPC", b"not dll"]):
            with self.subTest(name=file.name):
                original = file.read_bytes()
                file.write_bytes(invalid)
                with self.assertRaises(ValueError):
                    a.save(self.folder, self.out)
                self.assertFalse(self.out.exists())
                file.write_bytes(original)

    def test_missing(self):
        self.paths[-1].unlink()
        with self.assertRaises(FileNotFoundError):
            a.save(self.folder, self.out)
        self.assertFalse(self.out.exists())

    def test_size_limit(self):
        with patch.object(a, "LIMITS", (65536, 100, 100)):
            with self.assertRaises(ValueError):
                a.inventory(self.folder)

    def test_output_outside_game(self):
        with self.assertRaises(ValueError):
            a.save(self.folder, self.folder / "report.json")

    def test_reparse_point_refused(self):
        from types import SimpleNamespace
        with patch.object(Path, "lstat", return_value=SimpleNamespace(st_mode=0, st_file_attributes=1024)):
            with self.assertRaises(ValueError):
                a.regular(self.folder, a.ITEMS[-1])


if __name__ == "__main__":
    unittest.main()
