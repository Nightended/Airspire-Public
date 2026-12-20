"""Synthetic zip/Mach-O fixtures. These are not runnable iOS builds."""
import hashlib
import json
from pathlib import Path
import plistlib
import stat
import struct
import subprocess
import sys
import tempfile
import unittest
import warnings
import zipfile

from verify_m24_ipa import ENTRY, FIXTURE, PAIR, inspect_ipa

APP = "Payload/Pinned Probe.app/"
EXE = "PinnedProbe"
BUNDLE = "local.airspire.pinned-probe"
INFO = dict(CFBundleIdentifier=BUNDLE, CFBundlePackageType="APPL",
            CFBundleExecutable=EXE, MinimumOSVersion="16.0", UIDeviceFamily=[1, 2])
FIXTURE_BYTES = b"MZfake original PE fixture"


def macho(cpu=0x0100000C, platform=2, minimum=16 << 16, signature=False, cms=False):
    commands = struct.pack("<6I", 0x32, 24, platform, minimum, 0, 0)
    blob = b""
    if signature:
        payload = b"CMS" if cms else b""
        blob = (struct.pack(">5I", 0xFADE0CC0, 28 + len(payload), 1, 0x10000, 20)
                + struct.pack(">2I", 0xFADE0B01, 8 + len(payload)) + payload)
        commands += struct.pack("<4I", 0x1D, 16, 72, len(blob))
    return struct.pack("<8I", 0xFEEDFACF, cpu, 0, 2, 1 + signature, len(commands), 0, 0) + commands + blob

class TestM24IPA(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        base = Path(self.tmp.name)
        self.ipa = base / "Synthetic.ipa"
        self.source = base / "Info.plist"
        self.fixture = base / FIXTURE
        self.source.write_bytes(plistlib.dumps({"CFBundleIdentifier": BUNDLE}))
        self.fixture.write_bytes(FIXTURE_BYTES)

    def ipa_fixture(self, *, info=None, binary=None, extra=()):
        with warnings.catch_warnings():
            warnings.simplefilter("ignore", UserWarning)
            with zipfile.ZipFile(self.ipa, "w") as z:
                z.writestr(APP + "Info.plist", plistlib.dumps(INFO if info is None else info))
                z.writestr(APP + EXE, macho() if binary is None else binary)
                for name, data in extra:
                    z.writestr(name, data)
        if any(isinstance(name, str) and "\\" in name for name, _ in extra):
            # zipfile's Windows writer normalizes the separator; create the raw entry.
            self.ipa.write_bytes(self.ipa.read_bytes().replace(b"app/a/b", b"app/a\\b"))

    def verify(self):
        return inspect_ipa(self.ipa, self.source, self.fixture)

    def test_valid_shape_and_false_runtime_claim(self):
        self.ipa_fixture(extra=[(APP + "Frameworks/Example.framework/Contents/Info.plist", b"x")])
        report = self.verify()
        self.assertEqual(report["bundle_id"], BUNDLE)
        self.assertFalse(report["on_device_runtime_verified"])
        self.assertFalse(report["exact_or_named_fixture_in_bundle"])
        self.assertFalse(report["mach_o_signature_command"])
        self.assertEqual(report["external_fixture_sha256"], hashlib.sha256(FIXTURE_BYTES).hexdigest())

    def test_pair_must_match_host_and_stay_external(self):
        self.fixture = self.fixture.with_name(PAIR)
        entry = b"MZentry" + bytes(len(FIXTURE_BYTES) - 7)
        with zipfile.ZipFile(self.fixture, "w") as z:
            z.writestr(ENTRY, entry)
            z.writestr(FIXTURE, FIXTURE_BYTES)
        bundle = self.fixture.read_bytes()
        pin = hashlib.sha256(bundle).hexdigest().upper().encode("utf-16-le")
        host = (APP + "iOS.dll", pin)
        self.ipa_fixture(extra=[host])
        report = self.verify()
        self.assertEqual(report["pair_members_sha256"], {
            ENTRY: hashlib.sha256(entry).hexdigest(), FIXTURE: hashlib.sha256(FIXTURE_BYTES).hexdigest()})
        for name, blob in ((ENTRY, entry), (FIXTURE, FIXTURE_BYTES), (PAIR, bundle)):
            for path, data in ((name.swapcase(), b"x"), ("renamed.bin", blob)):
                with self.subTest(name=name, path=path), self.assertRaisesRegex(ValueError, "fixture"):
                    self.ipa_fixture(extra=[host, (APP + path, data)])
                    self.verify()
        self.ipa_fixture(extra=[(APP + "iOS.dll", b"wrong pin")])
        with self.assertRaisesRegex(ValueError, "pin"):
            self.verify()

    def test_pair_rejects_missing_extra_or_invalid_members(self):
        self.fixture = self.fixture.with_name(PAIR)
        self.ipa_fixture()
        for members in ({ENTRY: b"MZx"}, {ENTRY: b"MZx", FIXTURE: b"MZx"},
                        {ENTRY: b"MZx", FIXTURE: b"bad"}, {ENTRY: b"MZx", FIXTURE: b"MZy", "other": b"x"}):
            with self.subTest(names=list(members)), self.assertRaisesRegex(ValueError, "fixture"):
                with zipfile.ZipFile(self.fixture, "w") as z:
                    for name, data in members.items():
                        z.writestr(name, data)
                self.verify()

    def test_positive_link_gate_requires_one_identical_loose_facade(self):
        linked = b"known post-link facade bytes"
        sha = hashlib.sha256(linked).hexdigest()
        facade = APP + "netstandard.dll"
        def check():
            return inspect_ipa(self.ipa, self.source, self.fixture, linked_netstandard_sha256=sha.upper())
        self.ipa_fixture(extra=[(facade, linked)])
        self.assertTrue(check()["linked_netstandard_bytes_verified_in_ipa"])
        for entries, message in (
            ([], "unproven"),
            ([(APP + "assemblies.blob", linked)], "opaque"),
            ([(facade, b"wrong")], "does not match"),
            ([(facade, linked), (APP + "nested/netstandard.dll", linked)], "ambiguous"),
        ):
            with self.subTest(entries=entries):
                self.ipa_fixture(extra=entries)
                with self.assertRaisesRegex(ValueError, message):
                    check()

    def test_linker_command_is_reported_separately(self):
        self.ipa_fixture(binary=macho(signature=True))
        self.assertTrue(self.verify()["mach_o_signature_command"])
        self.assertFalse(self.verify()["bundle_signature_material_present"])

    def test_reject_cms_and_truncated_embedded_signature(self):
        self.ipa_fixture(binary=macho(signature=True, cms=True))
        with self.assertRaisesRegex(ValueError, "CMS"):
            self.verify()
        self.ipa_fixture(binary=macho(signature=True)[:-1])
        with self.assertRaisesRegex(ValueError, "truncated"):
            self.verify()

    def test_reject_wrong_platform_arch_minimum_bundle_family_missing_executable(self):
        for args in (
            dict(binary=macho(platform=7)),
            dict(binary=macho(cpu=0x01000007)),
            dict(binary=macho(minimum=17 << 16)),
            dict(binary=macho()[:-1]),
            dict(info=dict(INFO, MinimumOSVersion="17.0")),
            dict(info=dict(INFO, CFBundleIdentifier="local.airspire.other")),
            dict(info=dict(INFO, CFBundlePackageType="FMWK")),
            dict(info=dict(INFO, CFBundleExecutable="../Probe")),
            dict(info=dict(INFO, UIDeviceFamily=[1])),
            dict(info={key: value for key, value in INFO.items() if key != "UIDeviceFamily"}),
        ):
            with self.subTest(args=args), self.assertRaises(ValueError):
                self.ipa_fixture(**args)
                self.verify()

    def test_reject_external_fixture_literals_or_renamed_exact_copy(self):
        for name, data in (
            (APP + FIXTURE, b"x"),
            (APP + "Frameworks/one/" + FIXTURE.swapcase(), b"not even the same contents"),
            (APP + "renamed.dat", FIXTURE_BYTES),
        ):
            with self.subTest(name=name), self.assertRaisesRegex(ValueError, "fixture"):
                self.ipa_fixture(extra=[(name, data)])
                self.verify()

    def test_reject_profile_certificate_and_signature_material(self):
        for suffix in ("embedded.mobileprovision", "assets/a.PFX", "Entitlements.xcent",
                       "Frameworks/Inner.framework/_CodeSignature/CodeResources"):
            with self.subTest(suffix=suffix), self.assertRaisesRegex(ValueError, "signat|provision"):
                self.ipa_fixture(extra=[(APP + suffix, b"x")])
                self.verify()

    def test_reject_duplicate_traversal_symlink_outside_and_collisions(self):
        symlink = zipfile.ZipInfo(APP + "a-link")
        symlink.create_system = 3
        symlink.external_attr = stat.S_IFLNK << 16
        for extra in (
            [(APP + "Info.plist", b"x")], [(APP + "INFO.PLIST", b"x")],
            [(APP + "../Escape.dat", b"x")], [(APP + "a\\b", b"x")],
            [(APP + "a./a.dat", b"x")], [(APP + "a/./b", b"x")],
            [(APP + "file", b"x"), (APP + "file/inside.dat", b"x")],
            [(APP + "Case/one", b"x"), (APP + "case/two", b"x")],
            [("Payload/Other.app/Info.plist", b"x")], [(symlink, b"Info.plist")],
            [("outside/../Payload/Info.plist", b"x")],
        ):
            with self.subTest(extra=extra), self.assertRaises(ValueError):
                self.ipa_fixture(extra=extra)
                self.verify()

    def test_tampered_zip(self):
        self.ipa_fixture(extra=[(APP + "Unique.txt", b"unique string for crc")])
        self.ipa.write_bytes(self.ipa.read_bytes().replace(b"unique string for crc", b"changed string forcrc"))
        with self.assertRaises((ValueError, zipfile.BadZipFile)):
            self.verify()

    def test_wrong_fixture_or_declared_source_id(self):
        self.ipa_fixture()
        self.fixture.write_bytes(b"")
        with self.assertRaisesRegex(ValueError, "fixture"):
            self.verify()
        self.fixture.write_bytes(FIXTURE_BYTES)
        self.source.write_bytes(plistlib.dumps({"CFBundleIdentifier": "$(PRODUCT_BUNDLE_IDENTIFIER)"}))
        with self.assertRaisesRegex(ValueError, "literal"):
            self.verify()

    def test_cli_report_and_failure_do_not_overwrite(self):
        self.ipa_fixture()
        target = self.ipa.with_name("verification.json")
        command = [sys.executable, "-B", str(Path(__file__).with_name("verify_m24_ipa.py")),
                   str(self.ipa), "--info-plist", str(self.source), "--fixture", str(self.fixture),
                   "--report", str(target)]
        result = subprocess.run(command, capture_output=True, check=True)
        payload = target.read_bytes()
        self.assertEqual(json.loads(payload), json.loads(result.stdout))
        result = subprocess.run(command, capture_output=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(b"validation failed", result.stderr)
        self.assertEqual(target.read_bytes(), payload)


if __name__ == "__main__":
    unittest.main()
