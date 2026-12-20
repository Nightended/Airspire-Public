"""Synthetic tests for the CSharpProbe package validator, no real files needed."""
import hashlib
import io
import json
import os
from pathlib import Path
import plistlib
import shlex
import stat
import struct
import subprocess
import sys
import tempfile
import unittest
import zipfile

from csharp_probe_package import AOT_DYLIB, AOT_FRAMEWORK, AOT_NAME, APP, BUNDLE, NAME, REQ, inspect_ipa


def path_cmd(tag, value, fixed):
    value = value.encode() + b"\0"
    size = (fixed + len(value) + 7) & ~7
    return struct.pack("<III", tag, size, fixed) + bytes(fixed - 12) + value + bytes(size - fixed - len(value))


def macho(platform=2, cpu=0x0100000C, minimum=16 << 16, kind=2, deps=(), rpaths=()):
    cmds = [struct.pack("<6I", 0x32, 24, platform, minimum, 0, 0)]
    cmds += [path_cmd(0xC, s, 24) for s in deps]
    cmds += [path_cmd(0x8000001C, s, 12) for s in rpaths]
    return struct.pack("<8I", 0xFEEDFACF, cpu, 0, kind, len(cmds), sum(map(len, cmds)), 0, 0) + b"".join(cmds)


def framework(binary=None, metadata=None):
    return [
        (APP + AOT_FRAMEWORK + "Info.plist",
         plistlib.dumps(dict(CFBundleExecutable=AOT_NAME, CFBundlePackageType="FMWK") if metadata is None else metadata)),
        (APP + AOT_FRAMEWORK + AOT_NAME, macho(kind=6) if binary is None else binary),
    ]


def example(*, info=None, binary=None, engine=1, extra=(), aot=None):
    if aot is None:
        aot = framework()
    data = io.BytesIO()
    with zipfile.ZipFile(data, "w") as z:
        z.writestr(APP + "Info.plist", plistlib.dumps(REQ if info is None else info))
        z.writestr(APP + NAME, macho() if binary is None else binary)
        z.writestr(APP + NAME + ".pck", struct.pack("<4s4I", b"GDPC", 3, 4, 5, engine))
        for name, payload in [*aot, *extra]:
            z.writestr(name, payload)
    return data


class PackageTests(unittest.TestCase):
    def test_ipad_accepts_an_unlinked_canonical_framework_without_claiming_runtime(self):
        report = inspect_ipa(example())
        self.assertEqual(report["CFBundleIdentifier"], BUNDLE)
        self.assertEqual(report["architecture"], "arm64")
        self.assertFalse(report["managed_runtime_verified"])
        self.assertEqual(report["mach_o"][NAME]["packaged_dependencies"], [])
        self.assertEqual(report["managed_aot_path"], AOT_FRAMEWORK + AOT_NAME)
        self.assertFalse(report["managed_aot_linked"])

    def test_valid_linked_aot_framework(self):
        binary = macho(deps=("@rpath/" + AOT_NAME + ".framework/" + AOT_NAME,),
                       rpaths=("@executable_path/Frameworks",))
        report = inspect_ipa(example(binary=binary))
        self.assertTrue(report["managed_aot_linked"])
        self.assertFalse(report["managed_runtime_verified"])

    def test_valid_linked_legacy_aot_dylib(self):
        binary = macho(deps=("@rpath/" + AOT_NAME + ".dylib",),
                       rpaths=("@executable_path/Frameworks",))
        report = inspect_ipa(example(binary=binary, aot=[(APP + AOT_DYLIB, macho(kind=6))]))
        self.assertEqual(report["managed_aot_path"], AOT_DYLIB)
        self.assertTrue(report["managed_aot_linked"])

    def test_reject_absent_or_multiple_canonical_candidates(self):
        legacy = (APP + AOT_DYLIB, macho(kind=6))
        disguised = (APP + "NotFrameworks/" + AOT_NAME + ".dylib", macho(kind=6))
        for aot in ([], [disguised], framework() + [legacy]):
            with self.subTest(aot=aot), self.assertRaisesRegex(ValueError, "exactly one"):
                inspect_ipa(example(aot=aot))

    def test_reject_framework_without_valid_metadata_or_executable(self):
        cases = [framework()[1:], framework()[:1], framework(metadata={}),
                 framework(metadata={"CFBundleExecutable": "../" + AOT_NAME}),
                 framework(metadata={"CFBundleExecutable": AOT_NAME, "CFBundlePackageType": "APPL"})]
        for aot in cases:
            with self.subTest(aot=aot), self.assertRaisesRegex(ValueError, "framework"):
                inspect_ipa(example(aot=aot))

    def test_reject_simulator_static_and_over_target_aot_even_when_unlinked(self):
        binaries = [macho(kind=6, platform=7), macho(kind=1), macho(kind=6, minimum=17 << 16),
                    macho(kind=6, cpu=0x01000007)]
        for binary in binaries:
            for aot in (framework(binary=binary), [(APP + AOT_DYLIB, binary)]):
                with self.subTest(aot=aot), self.assertRaises(ValueError):
                    inspect_ipa(example(aot=aot))

    def test_unlinked_aot_can_resolve_sibling_library_using_app_rpath(self):
        aot = framework(binary=macho(kind=6, deps=("@rpath/Extra.dylib",)))
        binary = macho(rpaths=("@executable_path/Frameworks",))
        extra = [(APP + "Frameworks/Extra.dylib", macho(kind=6))]
        report = inspect_ipa(example(binary=binary, aot=aot, extra=extra))
        self.assertFalse(report["managed_aot_linked"])
        self.assertEqual(report["mach_o"][AOT_FRAMEWORK + AOT_NAME]["packaged_dependencies"],
                         ["Frameworks/Extra.dylib"])

    def test_reject_missing_dependency_of_unlinked_aot(self):
        binary = macho(kind=6, deps=("@loader_path/NotPackaged.dylib",))
        with self.assertRaisesRegex(ValueError, "Missing packaged dependency"):
            inspect_ipa(example(aot=framework(binary=binary)))

    def test_managed_payload_can_be_present_without_fixed_layout(self):
        report = inspect_ipa(example(extra=[(APP + "Example/Probe.dll", b"fixture")]))
        self.assertFalse(report["managed_runtime_verified"])

    def test_valid_linked_framework_and_transitive_dylib(self):
        framework = "Frameworks/Test.framework/Test"
        lib = "Frameworks/libFoo.dylib"
        binary = macho(deps=("@rpath/Test.framework/Test", "/usr/lib/libSystem.B.dylib"),
                       rpaths=("@executable_path/Frameworks",))
        inner = macho(kind=6, minimum=13 << 16, deps=("@loader_path/../libFoo.dylib",))
        report = inspect_ipa(example(binary=binary, extra=[(APP + framework, inner), (APP + lib, macho(kind=6))]))
        self.assertEqual(report["mach_o"][NAME]["packaged_dependencies"], [framework])
        self.assertEqual(report["mach_o"][framework]["packaged_dependencies"], [lib])

    def test_reject_missing_or_incompatible_dependency(self):
        binary = macho(deps=("@rpath/Probe.dylib",), rpaths=("@executable_path/Frameworks",))
        for extra in ([], [(APP + "Frameworks/Probe.dylib", macho(kind=6, platform=7))],
                      [(APP + "Frameworks/Probe.dylib", macho(kind=6, minimum=17 << 16))]):
            with self.subTest(extra=extra), self.assertRaises(ValueError):
                inspect_ipa(example(binary=binary, extra=extra))

    def test_reject_simulator_x86_invalid_install_target_and_corruption(self):
        cases = [
            dict(binary=macho(platform=7)),
            dict(binary=macho(cpu=0x01000007)),
            dict(binary=macho(minimum=15 << 16)),
            dict(binary=macho()[:-1]),
            dict(binary=macho(deps=("@executable_path/../../Payload/x",))),
            dict(engine=2),
            dict(info=dict(REQ, UIDeviceFamily=[1, 2])),
            dict(info=dict(REQ, CFBundleIdentifier="app.airspire.touchprobe")),
            dict(info=dict(REQ, CFBundleExecutable="TouchProbe")),
            dict(extra=[(APP + "embedded.mobileprovision", b"x")]),
            dict(extra=[(APP + "../outside", b"x")]),
            dict(extra=[(APP + "info.PLIST", b"x")]),
        ]
        link = zipfile.ZipInfo(APP + "symlink")
        link.create_system = 3
        link.external_attr = stat.S_IFLNK << 16
        cases.append(dict(extra=[(link, b"Info.plist")]))
        for case in cases:
            with self.subTest(case=case), self.assertRaises(ValueError):
                inspect_ipa(example(**case))

    def test_cli_writes_sha_and_run_only_for_valid_artifacts_and_no_overwrite(self):
        entry = Path(__file__).with_name("csharp_probe_package.py")
        with tempfile.TemporaryDirectory() as name:
            ipa, report = (Path(name) / f for f in ("probe.ipa", "report.json"))
            command = [sys.executable, "-B", str(entry), str(ipa), "--report", str(report)]
            ipa.write_bytes(example(engine=2).getvalue())
            self.assertNotEqual(subprocess.run(command, capture_output=True).returncode, 0)
            self.assertFalse(report.exists())
            ipa.write_bytes(example().getvalue())
            env = dict(os.environ, GITHUB_SHA="test-commit", GITHUB_RUN_ID="test-run")
            proc = subprocess.run(command, env=env, capture_output=True, check=True)
            payload = json.loads(report.read_text(encoding="utf8"))
            self.assertEqual(json.loads(proc.stdout), payload)
            self.assertEqual(payload["sha256"], hashlib.sha256(ipa.read_bytes()).hexdigest())
            self.assertEqual((payload["commit"], payload["run"]), ("test-commit", "test-run"))
            self.assertNotEqual(subprocess.run(command, capture_output=True).returncode, 0)
            self.assertEqual(json.loads(report.read_text(encoding="utf8")), payload)

class BareRunpathTests(unittest.TestCase):
    AOT = "Frameworks/AirspireManagedProbe.dylib"
    HELPER = "Frameworks/Helper.dylib"
    AOT_FRAMEWORK = "Frameworks/AirspireManagedProbe.framework/AirspireManagedProbe"

    def test_main_executable_directory_is_a_valid_bare_runpath(self):
        binary = macho(deps=("@rpath/" + self.AOT,), rpaths=("@executable_path",))
        result = inspect_ipa(example(binary=binary, aot=[(APP + self.AOT, macho(kind=6))]))
        self.assertTrue(result["managed_aot_linked"])

    def test_nested_loader_directory_is_a_valid_bare_runpath(self):
        framework_dir = self.AOT_FRAMEWORK.rsplit("/", 1)[0]
        binary = macho(deps=("@rpath/" + self.AOT_FRAMEWORK,), rpaths=("@executable_path",))
        inner = macho(kind=6, deps=("@rpath/Helper.dylib",), rpaths=("@loader_path",))
        extra = [
            (APP + self.AOT_FRAMEWORK, inner),
            (APP + framework_dir + "/Info.plist", plistlib.dumps({"CFBundleExecutable": "AirspireManagedProbe"})),
            (APP + framework_dir + "/Helper.dylib", macho(kind=6)),
        ]
        result = inspect_ipa(example(binary=binary, aot=(), extra=extra))
        self.assertIn(framework_dir + "/Helper.dylib",
                      result["mach_o"][self.AOT_FRAMEWORK]["packaged_dependencies"])

    def test_separately_loaded_aot_inherits_bare_main_runpath(self):
        binary = macho(rpaths=("@executable_path",))
        aot = macho(kind=6, deps=("@rpath/" + self.HELPER,))
        result = inspect_ipa(example(binary=binary, aot=(), extra=[
            (APP + self.AOT, aot), (APP + self.HELPER, macho(kind=6)),
        ]))
        self.assertFalse(result["managed_aot_linked"])
        self.assertIn(self.HELPER, result["mach_o"][self.AOT]["packaged_dependencies"])

    def test_bare_dependency_and_bundle_escape_are_rejected(self):
        for dependency in ("@executable_path", "@loader_path", "@rpath/../../../outside"):
            with self.subTest(dependency=dependency), self.assertRaises(ValueError):
                binary = macho(deps=(dependency,), rpaths=("@executable_path",))
                inspect_ipa(example(binary=binary, aot=[(APP + self.AOT, macho(kind=6))]))


class ExportContractTests(unittest.TestCase):
    def test_lipo_input_precedes_variable_length_architecture_list(self):
        # Xcode 26.3 treats every argument after -verify_arch as an architecture.
        root = Path(__file__).resolve().parent
        for script, expected in (("build.sh", 1), ("probe-build.sh", 1), ("csharp-probe-build.sh", 2)):
            lines = (root / script).read_text(encoding="utf-8").splitlines()
            checks = [shlex.split(line) for line in lines if line.strip().startswith("xcrun lipo ")]
            with self.subTest(script=script):
                self.assertEqual(len(checks), expected)
                for args in checks:
                    self.assertEqual(args[3:], ["-verify_arch", "arm64"])
                    self.assertFalse(args[2].startswith("-"))

    def test_solution_matches_project_and_is_staged(self):
        root = Path(__file__).resolve().parent
        probe = root / "CSharpProbe"
        name = "AirspireManagedProbe"
        self.assertIn(f'project/assembly_name="{name}"', (probe / "project.godot").read_text())
        self.assertIn(f'"{name}.csproj"', (probe / (name + ".sln")).read_text(encoding="utf-8-sig"))
        self.assertTrue((probe / (name + ".csproj")).is_file())
        self.assertIn(f"AirspireManagedProbe.sln AirspireManagedProbe.csproj", (root / "csharp-probe-build.sh").read_text())
        self.assertIn(f"!/CSharpProbe/{name}.sln", (root / ".gitignore").read_text())
