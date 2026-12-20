import hashlib
import io
import struct
import unittest
import zipfile

from audit_dependencies import INDEX, compare_host, extension_summary, summarize


def pack(entries):
    payload = bytearray()
    records = bytearray(struct.pack("<I", len(entries)))
    for name, data in entries:
        key = name.encode()
        key += bytes(-len(key) % 4)
        records.extend(struct.pack("<I", len(key)) + key)
        records.extend(struct.pack("<QQ16sI", len(payload), len(data), hashlib.md5(data).digest(), 0))
        payload.extend(data)
    return struct.pack("<4s5I2Q", b"GDPC", 3, 4, 5, 1, 2, 128, 128 + len(payload)).ljust(128, b"\0") + payload + records


def module(refs):
    return dict(Version="1", References=refs, NativeImports={}, TypeRefs={})


class DependencyTests(unittest.TestCase):
    files = [(INDEX, b"res://demo.gdextension\n"),
             ("demo.gdextension", b"[libraries]\nwindows.debug = x\n[dependencies]\nios.release = y")]

    def test_section_boundary(self):
        self.assertEqual(extension_summary(io.BytesIO(pack(self.files)))["registered_library_keys"],
                         {"demo.gdextension": ["windows.debug"]})

    def test_invalid_pack(self):
        content = bytearray(pack(self.files))
        content[128] ^= 1
        for data in (content, pack(self.files)[:-1], pack(self.files[:1]), pack(self.files * 2)):
            with self.assertRaises(ValueError):
                extension_summary(io.BytesIO(data))

    def test_cycle_version_missing_and_unreachable(self):
        graph = {"sts2": module({"lib": ["1", "2"], "fx": ["1"]}),
                 "lib": module({"sts2": ["1"], "other": ["1"]}), "unused": module({})}
        result = summarize(graph, {"fx"})
        self.assertEqual(set(result["application_modules"]), {"lib", "sts2"})
        self.assertEqual(result["missing_nonframework"], ["other"])
        self.assertEqual(list(result["reference_version_differences"]), ["sts2 -> lib"])

    def test_nested_file_is_not_a_mono_root_dependency(self):
        f = io.BytesIO()
        with zipfile.ZipFile(f, "w") as z:
            for file in ("iOS.dll", "a.dll", "nested/b.dll", "Frameworks/GodotSharp.dll"):
                z.writestr("Payload/Probe.app/" + file, b"")
        graph = {"sts2": module({"a": ["1"], "b": ["1"]})}
        result = compare_host(f, graph, {"a", "b"}, ["sts2"])
        self.assertFalse(result["godotsharp_as_file"])
        self.assertEqual(result["by_module"]["sts2"]["absent_as_files"], ["b"])

    def test_reject_non_host(self):
        f = io.BytesIO()
        with zipfile.ZipFile(f, "w"):
            pass
        with self.assertRaises(ValueError):
            compare_host(f, {}, set(), [])
