import hashlib
from pathlib import Path
import struct
import tempfile
import unittest
from unittest.mock import patch
import zipfile
from JointProbe import native_preflight as pre


def binary(symbol, platform=2, flags=15, minimum=13, kind=6):
    blob = b"\0" + symbol.encode() + b"\0"
    return (struct.pack("<8I", 0xfeedfacf, pre.ARM, 0, kind, 2, 48, 0, 0)
            + struct.pack("<6I", 0x32, 24, platform, minimum << 16, 0, 0)
            + struct.pack("<6I", 2, 24, 80, 1, 96, len(blob))
            + struct.pack("<IBBHQ", 1, flags, 1, 0, 0) + blob)


def archive(data):
    return b"!<arch>\n" + b"member.o".ljust(48) + str(len(data)).encode().ljust(10) + b"`\n" + data + b"\n"*(len(data)%2)


class TestPreflight(unittest.TestCase):
    def test_multiarch_archive(self):
        body = archive(binary("_test", kind=1))
        fat = struct.pack(">7I", 0xcafebabe, 1, pre.ARM, 0, 28, len(body), 0) + body
        self.assertEqual(pre.inspect_binary(fat, "_test")["formats"], ["object"])

    def test_reject_simulator_newer_os_private_undefined(self):
        for options in (dict(platform=7), dict(minimum=17), dict(flags=1), dict(flags=14)):
            with self.subTest(options=options), self.assertRaises(ValueError):
                pre.inspect_binary(binary("_test", **options), "_test")

    def test_unrelated_symbol_and_truncated(self):
        with self.assertRaisesRegex(ValueError, "symbol"):
            pre.inspect_binary(binary("_test_more"), "_test")
        with self.assertRaisesRegex(ValueError, "truncated"):
            pre.inspect_binary(binary("_test")[:-1], "_test")

    def test_two_packages_independent(self):
        with tempfile.TemporaryDirectory() as name:
            d = Path(name)
            paths = {"spine": "ios/libspine_godot.ios.template_release.framework/libspine_godot.ios.template_release",
                     "wrapper": "fmod/libs/iOS/libGodotFmod.ios.template_release.xcframework/ios-arm64/libGodotFmod.ios.template_release.universal.dylib",
                     "core": "fmod/libs/iOS/libfmod_iphoneos.a",
                     "studio": "fmod/libs/iOS/libfmodstudio_iphoneos.a"}
            pins = {}
            for plugin, roles in pre.ROLES.items():
                p = d / (plugin+".zip")
                with zipfile.ZipFile(p, "w") as z:
                    for key, symbol in roles.items():
                        z.writestr(paths[key], archive(binary(symbol, kind=1)) if key in ("studio", "core") else binary(symbol))
                pins[plugin] = dict(url="https://example.invalid/"+p.name, sha256=hashlib.sha256(p.read_bytes()).hexdigest())
            with patch.object(pre, "PINS", pins):
                self.assertTrue(all(v["status"] == "METADATA_OK" for v in pre.run(d)["plugins"].values()))
                (d / "spine.zip").write_bytes(b"modified")
                result = pre.run(d)
                self.assertEqual(result["plugins"]["spine"]["reason"], "SHA256 mismatch")
                self.assertEqual(result["plugins"]["fmod"]["status"], "METADATA_OK")
                self.assertFalse(result["on_device_verified"])

    def test_missing_and_unrelated(self):
        with tempfile.TemporaryDirectory() as name:
            path = Path(name) / "empty.zip"
            with zipfile.ZipFile(path, "w") as z:
                z.writestr("fmod/libs/ios/ios-arm64-simulator/libfmod_iphoneos.a", b"sim")
            with self.assertRaisesRegex(ValueError, "missing"):
                pre.inspect_archive(path, "fmod")
    def test_original_assets(self):
        import io
        import json
        import wave
        from JointProbe.native_samples import make_samples
        assets = make_samples()
        self.assertEqual(assets, make_samples())
        self.assertEqual(struct.unpack_from(">II", assets["bar.png"], 16), (32, 8))
        self.assertIn(b"bar.png", assets["bar.atlas"])
        data = json.loads(assets["bar.spine-json"])
        self.assertEqual(data["slots"][0]["bone"], data["bones"][1]["name"])
        motion = data["animations"]["swing"]["bones"]["arm"]["rotate"]
        self.assertEqual([x["value"] for x in motion], [-30, 30, -30])
        with wave.open(io.BytesIO(assets["tone.wav"])) as f:
            self.assertEqual((f.getframerate(), f.getnframes()), (48000, 24000))
            samples = struct.unpack("<24000h", f.readframes(24000))
            for start, expected in ((0, 110), (12000, 165)):
                part = samples[start:start+12000]
                self.assertEqual((part[0], part[-1]), (0, 0))
                self.assertEqual(sum(a <= 0 < b for a, b in zip(part, part[1:])), expected)

    def test_per_request_proxy_progress_and_truncation(self):
        import io
        from contextlib import redirect_stderr
        from unittest.mock import Mock
        body = b"temporary test data"
        pin = {"url": "https://example.invalid/test.zip", "sha256": hashlib.sha256(body).hexdigest()}
        with tempfile.TemporaryDirectory() as folder, patch.dict(pre.PINS, {"sample": pin}):
            for short in (True, False):
                src = io.BytesIO(body[:-1] if short else body)
                src.headers = {"Content-Length": str(len(body))}
                src.geturl = Mock(return_value=pin["url"])
                progress = io.StringIO()
                with patch.object(pre.urllib.request, "build_opener") as opener, redirect_stderr(progress):
                    opener.return_value.open.return_value = src
                    if short:
                        with self.assertRaisesRegex(ValueError, "incomplete"):
                            pre.acquire(Path(folder), "sample", True, 30000)
                        self.assertFalse((Path(folder) / "test.zip").exists())
                    else:
                        path = pre.acquire(Path(folder), "sample", True, 30000)
                        self.assertEqual(path.read_bytes(), body)
                        self.assertIn("100.0%", progress.getvalue())
                    self.assertEqual(opener.call_args.args[0].proxies, {"https": "http://127.0.0.1:30000"})
