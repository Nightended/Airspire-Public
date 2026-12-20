import unittest
import json
from JointProbe import native_lab as lab


class NativeLabTests(unittest.TestCase):
    def test_flat_namespace(self):
        names = ["_" + json.loads(line.rstrip(",")) for line in
                 (lab.ROOT / "FmodSymbols.inc").read_text("ascii").splitlines()]
        self.assertEqual(len(set(names)), 30)
        self.assertIn("_load_all_fmod_plugins", names)
        lab.check_symbols("fmod", names)
        for bad in (names[:-1], names + ["_unknown"]):
            with self.assertRaises(ValueError):
                lab.check_symbols("fmod", bad)
        with self.assertRaises(ValueError):
            lab.check_symbols("spine", names)

    def test_boot_pack(self):
        files = {"project.binary": b"ECFG", "Main.tscn": b"demo"}
        raw = lab.joint.pack_files(files)
        staged = lab.early_fmod(raw)
        result = lab.unpack_host(staged)
        self.assertEqual(result.pop(".godot/extension_list.cfg"), b"res://fmod.gdextension\n")
        self.assertIn(b"AirspireFmod.framework", result.pop("fmod.gdextension"))
        self.assertEqual(result, files)
        with self.assertRaises(ValueError):
            lab.early_fmod(staged)
        with self.assertRaises(ValueError):
            lab.early_fmod(raw.replace(b"demo", b"oops"))

    def test_pack(self):
        data = lab.pack("ios")
        self.assertEqual(data, lab.pack("ios"))
        self.assertNotIn(b".dll", data)
        for key, (role, name, _) in lab.TARGETS.items():
            self.assertIn(("res://" + name + ".framework").encode(), data)
            self.assertIn(lab.pre.ROLES[key][role][1:].encode(), data)
            self.assertIn((key + ".gdextension").encode(), data)
        for path in lab.native_samples.make_samples():
            self.assertIn(("samples/" + path).encode(), data)
