import hashlib
import os
import shutil
import subprocess
from pathlib import Path
import plistlib
import struct
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile
import xml.etree.ElementTree as ET

from JointProbe import incremental, joint
from JointProbe.ModInterop import mono_update


def framework(link=False):
    commands = [struct.pack("<6I", 0x32, 24, 2, 16 << 16, 0, 0)]
    if link:
        for tag, text, size in ((0xC, "@rpath/" + joint.AOT.split("/", 1)[1], 24),
                                (0x8000001C, "@executable_path/Frameworks", 12)):
            data = text.encode() + b"\0"
            data += bytes(-(len(data) + size) % 8)
            commands.append(struct.pack("<III", tag, size + len(data), size) + bytes(size - 12) + data)
    return struct.pack("<8I", 0xFEEDFACF, 0x0100000C, 0, 6, len(commands), sum(map(len, commands)), 0, 0) + b"".join(commands)


class JointTest(unittest.TestCase):
    def test_local_lan_requires_explicit_mod_lab_copy(self):
        from JointProbe.repack_ios import local_lan_info
        info = {"CFBundleIdentifier": joint.MOD_LAB_BUNDLE, "CFBundleVersion": "38.1"}
        patched = plistlib.loads(local_lan_info(plistlib.dumps(info)))
        self.assertEqual(patched.pop("NSAppTransportSecurity"), {"NSAllowsArbitraryLoads": True})
        self.assertEqual(patched, info)
        for bad in (dict(info, CFBundleIdentifier=joint.UNIVERSAL_BUNDLE),
                    dict(info, NSAppTransportSecurity={})):
            with self.assertRaises(ValueError):
                local_lan_info(plistlib.dumps(bad))

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.work = Path(tmp.name)
        gen = self.work / "Generated"
        (gen / "Right").mkdir(parents=True)
        self.pair = gen / "Right" / joint.ipa.PAIR
        with zipfile.ZipFile(self.pair, "w") as z:
            z.writestr(joint.ipa.ENTRY, b"MZentry")
            z.writestr(joint.ipa.FIXTURE, b"MZdependency")
        (self.work / joint.SDK).write_bytes(b"MZ synthetic API")
        joint.samples(self.work, gen)
        self.lab = self.work / joint.NAME
        self.pin = joint.sha(self.lab.read_bytes())

    def test_smoke_stages_diagnostic_test_dependencies(self):
        script = (joint.HERE / "prepare.sh").read_text(encoding="utf-8")
        sources = next(line for line in script.splitlines() if line.startswith("cp JointProbe/{Smoke.csproj,"))
        staged = set(sources.split("{", 1)[1].split("}", 1)[0].split(","))
        for name in ("InputTests.cs", "DiagnosticZip.cs", "FrameRecorder.cs", "RoomPolicy.cs", "PortableMods.cs", "ModCompatibility.cs", "DllModAudit.cs", "SavedPropertyFilter.cs", "PortableStartup.cs"):
            self.assertIn(name, staged)
            self.assertTrue((joint.HERE / name).is_file())

    @patch.dict(os.environ, AIRSPIRE_DEVICE_FAMILY="modlab")
    def test_engine_reuse_only_for_compatible_inputs(self):
        src, app, cache = (self.work / n for n in ("src", "engine.app", "cache"))
        src.mkdir()
        (src / "Lab.cs").write_text("old")
        (src / "Main.tscn").write_text("scene")
        (app / joint.AOT).parent.mkdir(parents=True)
        (app / joint.AOT).write_bytes(b"old relay")
        (app / incremental.FRAME / "Info.plist").write_bytes(b"framework")
        (app / "Info.plist").write_bytes(plistlib.dumps({"UIDeviceFamily": [1, 2]}))
        (app / "Assets.car").write_bytes(b"icons")
        (app / "CSharpProbe").write_bytes(framework(True))
        files = {"project.binary": b"res://airspire_launcher_font.res",
                 "airspire_launcher_font.res": b"RSCC", "Lab.cs": b"\n"}
        (app / "CSharpProbe.pck").write_bytes(joint.pack_files(files))
        args = (src, self.work, cache, "modlab")
        (app / "private.bin").touch()
        with self.assertRaises(ValueError):
            incremental.engine_cache("save", *args)
        (app / "private.bin").unlink()
        (app / "CSharpProbe.pck").write_bytes(joint.pack_files({**files, "extra.gdextension": b"x"}))
        with self.assertRaises(ValueError):
            incremental.engine_cache("save", *args)
        (app / "CSharpProbe.pck").write_bytes(joint.pack_files(files))
        incremental.engine_cache("save", *args)
        self.assertFalse((cache / "shell" / joint.AOT).exists())
        app.rename(self.work / "previous")
        (self.work / "MonoEntry").write_bytes(b"current relay")
        (src / "Lab.cs").write_text("new")
        incremental.engine_cache("restore", *args)
        self.assertEqual((app / joint.AOT).read_bytes(), b"current relay")
        app.rename(self.work / "restored")
        with self.assertRaises(ValueError):
            incremental.engine_cache("restore", src, self.work, cache, "universal")
        with patch.dict(os.environ, AIRSPIRE_DEVICE_FAMILY="ipad"), self.assertRaises(ValueError):
            incremental.engine_cache("restore", *args)
        for path in (src / "Extra.cs", src / "Main.tscn", cache / "shell" / "CSharpProbe"):
            original = path.read_bytes() if path.exists() else None
            path.write_bytes(b"changed")
            with self.assertRaises(ValueError):
                incremental.engine_cache("restore", *args)
            self.assertFalse(app.exists())
            if original is None:
                path.unlink()
            else:
                path.write_bytes(original)

    def test_host_overlaps_export_but_waits_for_engine(self):
        base = f"from pathlib import Path\nimport time\np=Path({str(self.work)!r})\n" + """
def wait(name):
    for _ in range(200):
        if (p/name).exists():
            return
        time.sleep(.025)
    raise TimeoutError(name)
"""
        engine = base + "(p/'managed-ready').touch()\nwait('host-started')\n(p/'exported').touch()"
        host = base + """assert (p/'managed-ready').exists()
(p/'host-started').touch()
wait('engine-ready')
assert (p/'exported').exists()
"""
        incremental.parallel(self.work, [sys.executable, "-c", engine], [sys.executable, "-c", host])

    def test_failed_engine_never_authorizes_packaging(self):
        with self.assertRaises(subprocess.CalledProcessError):
            incremental.parallel(self.work, [sys.executable, "-c", "raise SystemExit(3)"], [])
        self.assertFalse((self.work / "engine-ready").exists())

    def test_public_cache_rechecks_downloads(self):
        source = Path(__file__).with_name("csharp-probe-build.sh").read_text(encoding="utf-8")
        download = source[source.index("download() {"):source.index("start_stage godot-download")]
        script = """set -euo pipefail
work=$PWD
base=unused
export AIRSPIRE_DOWNLOAD_CACHE="$work/cache"
shasum() { sha256sum -c -; }
curl() { printf fixture > "${!#}"; echo fetched >> calls; }
""" + download + """
digest=$(printf fixture | sha256sum | cut -d' ' -f1)
download editor "$digest"
download editor "$digest"
test "$(wc -l < calls)" -eq 1
printf broken > cache/editor
download editor "$digest"
test "$(wc -l < calls)" -eq 2
test "$(cat editor)" = fixture
"""
        bash = "bash"
        if os.name == "nt":
            import shutil
            bash = str(Path(shutil.which("git")).parent.parent / "bin" / "bash.exe")
            if not Path(bash).is_file():
                self.skipTest("Git Bash unavailable")
        result = subprocess.run([bash, "-c", script], cwd=self.work, capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_relay_and_managed_images(self):
        (self.work / "MonoEntry").write_bytes(b"relay")
        actual = {"AirspireScripts.pck": joint.script_pack(), joint.AOT: b"relay", "GodotSharp.dll": b"MZProofCallableTrampolines",
                  "AirspireManagedProbe.dll": b"MZmanaged"}
        class Package:
            def read(self, key):
                return actual[key]
        joint.verify_unified(Package(), "", self.work)
        for key, wrong in (("AirspireScripts.pck", b"bad"), (joint.AOT, b"old AOT"), ("GodotSharp.dll", b"MZoriginal"),
                           ("AirspireManagedProbe.dll", b"")):
            old = actual[key]
            actual[key] = wrong
            with self.assertRaises(ValueError):
                joint.verify_unified(Package(), "", self.work)
            actual[key] = old

    def test_pack_directory_and_scene(self):
        with zipfile.ZipFile(self.lab) as z:
            self.assertEqual(z.read(joint.ipa.PAIR), self.pair.read_bytes())
            for key, value in (("A", 8), ("B", 9)):
                data = z.read(key + ".pck")
                magic, version, major, minor, patch, flags, base, index = struct.unpack_from("<4s5I2Q", data)
                self.assertEqual((magic, version, major, minor, patch, flags), (b"GDPC", 3, 4, 5, 1, 2))
                count, length = struct.unpack_from("<II", data, index)
                self.assertEqual(count, 2)
                name = data[index+8:index+8+length].rstrip(b"\0").decode()
                self.assertEqual(name, f"airspire_lab/{key}.tscn")
                offset, size, md5, flags = struct.unpack_from("<QQ16sI", data, index+8+length)
                self.assertEqual(flags, 0)
                scene = data[base+offset:base+offset+size]
                self.assertEqual(md5, hashlib.md5(scene).digest())
                self.assertIn(f'text = "{value}"'.encode(), scene)
                self.assertIn(b'GradientTexture2D', scene)
                self.assertNotIn(b'ext_resource', scene)
                cursor = index + 8 + length + 36
                n, = struct.unpack_from("<I", data, cursor)
                cursor += 4
                self.assertEqual(data[cursor:cursor+n].rstrip(b"\0"), f"airspire_lab/Proof{key}.tscn".encode())
                start, size, digest, flags = struct.unpack_from("<QQ16sI", data, cursor+n)
                self.assertEqual(cursor + n + 36, len(data))
                self.assertEqual((start % 32, flags), (0, 0))
                proof = data[base+start:base+start+size]
                self.assertEqual(hashlib.md5(proof).digest(), digest)
                self.assertIn(b'path="res://RoundNode.cs"', proof)
                self.assertIn(f'Marker = {32 if key == "A" else 96}'.encode(), proof)

    def test_staging_isolated(self):
        ios = self.work / "ios"
        ios.mkdir()
        (ios / "Info.plist").write_bytes((joint.PROBE / "iOS/Info.plist").read_bytes())
        (ios / "iOS.csproj").write_bytes((joint.PROBE / "iOS/iOS.csproj").read_bytes())
        for name in ("GodotSharp.dll", "AirspireManagedProbe.dll"):
            (self.work / name).write_bytes(b"MZ" + name.encode())
        joint.stage_host(self.work, ios)
        info = plistlib.loads((ios / "Info.plist").read_bytes())
        self.assertEqual((info["CFBundleIdentifier"], info["UIDeviceFamily"]), (joint.BUNDLE, [2]))
        for name in ("GodotSharp.dll", "AirspireManagedProbe.dll"):
            self.assertEqual((ios / "runtime" / name).read_bytes(), (self.work / name).read_bytes())
        project_xml = ET.parse(ios / "iOS.csproj")
        roots = {d.attrib["Include"] for d in project_xml.findall(".//TrimmerRootAssembly")}
        self.assertTrue({"System.Runtime", "System.Private.CoreLib", "System.Linq", "GodotSharp", "AirspireManagedProbe"} <= roots)
        self.assertEqual(project_xml.findtext(".//MtouchInterpreter"), "all,-GodotSharp,-AirspireManagedProbe,-iOS")
        descriptor = project_xml.find(".//TrimmerRootDescriptor")
        self.assertIsNotNone(descriptor)
        roots = ET.parse(ios / descriptor.attrib["Include"])
        methods = roots.findall("./assembly[@fullname='System.Private.CoreLib']/type[@fullname='System.Runtime.CompilerServices.Unsafe']/method")
        self.assertEqual({m.attrib["name"] for m in methods}, {"SizeOf", "As", "ReadUnaligned", "AddByteOffset"})
        self.assertIn("GodotTypes.xml", [d.attrib["Include"] for d in project_xml.findall(".//TrimmerRootDescriptor")])
        types = ET.parse(ios / "GodotTypes.xml")
        required = {(a.attrib["fullname"], t.attrib["fullname"]) for a in types.findall("assembly")
                    for t in a.findall("type") if t.attrib["preserve"] == "all"}
        self.assertEqual(len(required), 41)
        for name in ("System.Runtime.CompilerServices.ExtensionAttribute", "System.CodeDom.Compiler.GeneratedCodeAttribute"):
            self.assertIn(("System.Private.CoreLib", name), required)
        self.assertIn(("System.Private.CoreLib", "System.Runtime.CompilerServices.INotifyCompletion"), required)
        self.assertIn(("System.Collections.Concurrent", "System.Collections.Concurrent.BlockingCollection`1"), required)
        self.assertIn("Unsafe.SizeOf<int>", (ios / "Program.cs").read_text())
        self.assertTrue((ios / "CodeProbe.cs").is_file())
        self.assertTrue((ios / "GameCheck.cs").is_file())
        self.assertTrue((ios / "BindCheck.cs").is_file())
        self.assertFalse((ios / "sts2.dll").exists())
        self.assertIn("System.Reflection.MetadataLoadContext.dll", (ios / "iOS.csproj").read_text())
        for lib in joint.BCL:
            self.assertIn(f'TrimmerRootAssembly Include="{lib}"', (ios / "iOS.csproj").read_text())
        godot = self.work / "godot"
        godot.mkdir()
        project = godot / "AirspireManagedProbe.csproj"
        project.write_bytes((joint.ROOT / "CSharpProbe" / project.name).read_bytes())
        joint.stage_godot(self.work, godot)
        self.assertIn("AllowUnsafeBlocks", project.read_text())
        script = (godot / "ManagedProbe.cs").read_text(encoding="utf-8")
        dashboard = (godot / "LauncherDashboard.cs").read_text(encoding="utf-8")
        self.assertEqual((godot / "airspire-launcher-banner.jpg").read_bytes(),
                         (joint.HERE / "airspire-launcher-banner.jpg").read_bytes())
        self.assertTrue((godot / "PortableMods.cs").is_file())
        self.assertTrue((godot / "FrameRecorder.cs").is_file())
        self.assertTrue((godot / "RoomPolicy.cs").is_file())
        self.assertTrue((godot / "RoomMemory.cs").is_file())
        self.assertTrue((godot / "CombatResources.cs").is_file())
        self.assertTrue((godot / "RoundNode.cs").is_file())
        self.assertTrue((godot / "RoundTrip.cs").is_file())
        self.assertTrue((godot / "InputCheck.cs").is_file())
        self.assertTrue((godot / "PackCheck.gd").is_file())
        self.assertTrue((godot / "AssetLab.gd").is_file())
        self.assertTrue((godot / "HostCheck.gd").is_file())
        self.assertFalse((godot / "InputTests.cs").exists())
        self.assertFalse((godot / "DesktopRound.cs").exists())
        self.assertIn("HOST PROXY", script)
        self.assertIn('AddCode(tools, "Unified", 9)', script)
        self.assertTrue((ios / "MonoEntry.cs").is_file())
        self.assertTrue((ios / "Unified.cs").is_file())
        self.assertTrue((ios / "FirstBoot.cs").is_file())
        self.assertTrue((ios / "BuiltinRestart.cs").is_file())
        self.assertTrue((ios / "UnlockAllCommand.cs").is_file())
        self.assertTrue((ios / "ModelOrder.cs").is_file())
        self.assertTrue((godot / "BootLogger.cs").is_file())
        self.assertTrue((godot / "ResourceTrace.cs").is_file())
        self.assertTrue((godot / "ParticlePlan.cs").is_file())
        self.assertTrue((godot / "MenuWarmup.cs").is_file())
        self.assertTrue((godot / "MenuOverlay.cs").is_file())
        self.assertIn("if (_canStartGame) BeginBoot();", dashboard)
        self.assertIn("Request(8,10,", script)
        self.assertIn("CodeProbe.FirstBoot", (ios / "Program.cs").read_text())
        bridge = (joint.ROOT / "JointProbe" / "Bridge.m").read_text()
        self.assertIn("--force-steam=off", bridge)
        self.assertIn("--nomods", bridge)
        self.assertIn("main(3, argv)", bridge)
        self.assertIn("MonoEntry.Install", (ios / "Program.cs").read_text())
        self.assertIn("host._round.Run(host, x, typeof(ManagedProbe).Assembly)", script)
        self.assertNotIn("LookupScriptsInAssembly", script)
        self.assertIn("airspire_request", script)
        self.assertRegex(script, r"static class NativeCallbacks\s*\{\s*\[UnmanagedCallersOnly\]")
        self.assertIn("&NativeCallbacks.MoveLabel;", script)
        self.assertIn(self.pin, (ios / "Lab.cs").read_text())
        self.assertNotIn("Assembly.Load", script)

    def test_universal_staging(self):
        ios = self.work / "ios"
        ios.mkdir()
        for name in ("Info.plist", "iOS.csproj"):
            (ios / name).write_bytes((joint.PROBE / "iOS" / name).read_bytes())
        for name in ("GodotSharp.dll", "AirspireManagedProbe.dll"):
            (self.work / name).write_bytes(b"MZ synthetic")
        godot = self.work / "godot"
        godot.mkdir()
        for name in ("AirspireManagedProbe.csproj", "export_presets.cfg"):
            (godot / name).write_bytes((joint.ROOT / "CSharpProbe" / name).read_bytes())
        with patch.dict("os.environ", AIRSPIRE_DEVICE_FAMILY="universal"):
            joint.stage_host(self.work, ios)
            joint.stage_godot(self.work, godot)
        info = plistlib.loads((ios / "Info.plist").read_bytes())
        self.assertEqual(info["CFBundleIdentifier"], "app.airspire.jointprobe.universal")
        self.assertEqual(info["UIDeviceFamily"], [1, 2])
        self.assertEqual(info["CFBundleDisplayName"], "Airspire Test")
        self.assertIn("application/targeted_device_family=2", (godot / "export_presets.cfg").read_text())
        self.assertFalse((ios / "PackedScenePostfix.cs").exists())
        self.assertFalse((ios / "DllModLaunch.cs").exists())
        project = (ios / "iOS.csproj").read_text()
        self.assertNotIn("MetadataUpdaterSupport", project)
        self.assertNotIn('Include="mscorlib"', project)
        self.assertNotIn('Include="System.ComponentModel.TypeConverter"', project)
        self.assertNotIn("DOTNET_MODIFIABLE_ASSEMBLIES", project)
        self.assertNotIn("ModLabStartup", project)
        self.assertFalse((ios / "ModLabStartup.c").exists())

    def test_mod_lab_stages_only_the_synthetic_method_update_target(self):
        ios = self.work / "ios"
        ios.mkdir()
        for name in ("Info.plist", "iOS.csproj"):
            (ios / name).write_bytes((joint.PROBE / "iOS" / name).read_bytes())
        for name in ("GodotSharp.dll", "AirspireManagedProbe.dll"):
            (self.work / name).write_bytes(b"MZ synthetic")
        output = self.work / "harmony-fixture"
        output.mkdir()
        (output / "AirspireHarmonyFixture.dll").write_bytes(b"MZ synthetic fixture")
        with patch.dict("os.environ", AIRSPIRE_DEVICE_FAMILY="modlab"):
            joint.stage_host(self.work, ios)
        project = (ios / "iOS.csproj").read_text()
        self.assertIn('<_BundlerEnvironmentVariables Include="DOTNET_MODIFIABLE_ASSEMBLIES" Value="debug" Overwrite="true"', project)
        self.assertEqual(ET.fromstring(project).findtext(".//MetadataUpdaterSupport"), "true")
        self.assertEqual(plistlib.loads((ios / "Info.plist").read_bytes())["NSLocalNetworkUsageDescription"], joint.LOCAL_NETWORK)
        for lib in joint.MOD_NETWORK + joint.MOD_SUPPORT:
            self.assertIn(f'TrimmerRootAssembly Include="{lib}"', project)
        self.assertIsNotNone(ET.fromstring(project).find(".//TrimmerRootAssembly[@Include='mscorlib']"))
        self.assertIsNotNone(ET.fromstring(project).find(".//TrimmerRootAssembly[@Include='System.ComponentModel.TypeConverter']"))
        self.assertIsNotNone(ET.fromstring(project).find("Import[@Project='ModLabStartup.targets']"))
        self.assertTrue((ios / "ModLabStartup.c").is_file())
        self.assertTrue((ios / "mono_update.py").is_file())
        self.assertIsNotNone(ET.parse(ios / "ModLabStartup.targets").find("Target[@BeforeTargets='_ComputeLinkNativeExecutableInputs']"))
        self.assertIn('LogicalName="AirspireHarmonyFixture.bin"', project)
        self.assertIn("AIRSPIRE_HARMONY_PROOF", project)
        self.assertEqual((ios / "AirspireHarmonyFixture.bin").read_bytes(), b"MZ synthetic fixture")
        self.assertTrue((ios / "HarmonyUpdates.cs").exists())
        self.assertTrue((ios / "PackedScenePostfix.cs").exists())
        for name in ("DllModLaunch.cs", "DllModAudit.cs", "PortableMods.cs", "ModCompatibility.cs", "SavedPropertyFilter.cs", "PortableStartup.cs", "LocalMods.cs", "InputCheck.cs"):
            self.assertTrue((ios / name).exists())
        self.assertFalse((ios / "0Harmony.dll").exists())

    def test_mono_query_correction_is_pinned_and_local(self):
        fix = mono_update
        sample = bytes(fix.SITE) + fix.OLD + b"unchanged suffix"
        expected = bytes(fix.SITE) + fix.NEW + b"unchanged suffix"
        with self.assertRaises(ValueError):
            fix.corrected(sample)
        with patch.object(fix, "SOURCE", hashlib.sha256(sample).hexdigest()):
            with self.assertRaises(ValueError):
                fix.corrected(sample)
            with patch.object(fix, "RESULT", hashlib.sha256(expected).hexdigest()):
                self.assertEqual(fix.corrected(sample), expected)
        self.assertEqual(len(fix.NEW), len(fix.OLD))
        fix.verify_linked(expected)
        for bad in (sample, expected + expected, b""):
            with self.assertRaises(ValueError):
                fix.verify_linked(bad)

    @unittest.skipUnless(shutil.which("dotnet"), "MSBuild unavailable")
    def test_mod_lab_link_inputs(self):
        full = "libmono-component-hot_reload-static.a"
        stub = "libmono-component-hot_reload-stub-static.a"
        obj = "ModLabStartup.o"
        for name in (full, stub, obj, "other.a"):
            (self.work / name).touch()
        shutil.copyfile(joint.HERE / "ModInterop/ModLabStartup.targets", self.work / "link.targets")
        # Exercise MSBuild selection with synthetic archives. Replace the tool
        # only in this scratch project, keeping the production digest gate strict.
        (self.work / "mono_update.py").write_text(
            "import sys, pathlib\n"
            "src, dst = map(pathlib.Path, sys.argv[1:])\n"
            "assert src.is_file() and src.name == dst.name and src != dst\n"
            "dst.parent.mkdir(parents=True, exist_ok=True)\n"
            "dst.write_bytes(src.read_bytes())\n")
        target = self.work / "link.targets"
        target.write_text(target.read_text().replace("python3 -B", "&quot;" + sys.executable + "&quot; -B"))
        project = self.work / "test.proj"
        project.write_text("""<Project>
          <Import Project="link.targets" />
          <ItemGroup><_MonoLibrary Include="other.a;$(Components)" /></ItemGroup>
          <Target Name="_ComputeMonoLibraries" />
          <Target Name="_ComputeLinkNativeExecutableInputs">
            <ItemGroup><_XamarinMainLibraries Include="@(_MonoLibrary)" /></ItemGroup>
          </Target>
          <Target Name="_LinkNativeExecutable" DependsOnTargets="_ComputeMonoLibraries;_ComputeLinkNativeExecutableInputs">
            <WriteLinesToFile File="selected.txt" Lines="@(_XamarinMainLibraries);@(_NativeExecutableObjectFiles)" Overwrite="true" />
          </Target>
        </Project>""")
        for case in ([full], [stub], [full, stub], [], [full, full], [full, "other/" + full], ["fallback"], ["missing"]):
            with self.subTest(case=case):
                env = dict(os.environ, Components=";".join(case))
                if case in (["fallback"], ["missing"]):
                    env.update(Components="", _MonoRuntimePackPathNative=str(self.work) + os.sep)
                if case == ["missing"]:
                    (self.work / full).unlink()
                result = subprocess.run(["dotnet", "msbuild", project.name, "-nologo", "-t:_LinkNativeExecutable"],
                                        env=env, cwd=self.work, capture_output=True)
                if not case or "other/" + full in case or case == ["missing"]:
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn(b"ASP1901", result.stdout)
                    self.assertNotIn(b"premain=direct", result.stdout)
                else:
                    self.assertEqual(result.returncode, 0, result.stdout)
                    selected = (self.work / "selected.txt").read_text(encoding="utf-8-sig").splitlines()
                    self.assertCountEqual([Path(p).name for p in selected], ["other.a", full, obj])
                    self.assertIn(self.work / "obj/airspire" / full, [Path(p) for p in selected])

    @unittest.skipUnless(os.name == "posix" and shutil.which("cc"), "POSIX compiler required")
    def test_mod_lab_constructor_runs_before_main(self):
        (self.work / "main.c").write_text("""#include <stdlib.h>
        #include <string.h>
        int main(void) {
            const char *flag = getenv("DOTNET_MODIFIABLE_ASSEMBLIES");
            const char *marker = getenv("AIRSPIRE_MONO_PREMAIN");
            return !(flag && marker && !strcmp(flag, "debug") && !strcmp(marker, "ready"));
        }""")
        subprocess.run(["cc", "-std=gnu11", "-Wall", "-Wextra", "-Werror",
                        joint.HERE / "ModInterop/ModLabStartup.c", "main.c", "-o", "startup"],
                       cwd=self.work, check=True)
        subprocess.run([self.work / "startup"], env=dict(os.environ, DOTNET_MODIFIABLE_ASSEMBLIES="off",
                       AIRSPIRE_MONO_PREMAIN="unset"), check=True)

    def test_mod_lab_rejects_disabled_update_feature_in_release_host(self):
        flag = b"\x36System.Reflection.Metadata.MetadataUpdater.IsSupported"
        enabled = flag + b"\x04true"
        joint.check_mod_runtime(b"\x01" + enabled)
        for fields in (b"", flag + b"\x05false", enabled + enabled, flag + b"\x04tru"):
            with self.assertRaisesRegex(ValueError, "MetadataUpdaterSupport"):
                joint.check_mod_runtime(fields)

    def package(self, wrong_pin=False, leak=False, broken_link=False, missing=None, wrong_api=False, engine_family=None):
        src = self.work / "engine.app"
        app = self.work / "iOS.app"
        app.mkdir()
        aot = src / joint.AOT
        aot.parent.mkdir(parents=True)
        aot.write_bytes(framework())
        (self.work / "MonoEntry").write_bytes(framework())
        (app / "GodotSharp.dll").write_bytes(b"MZProofCallableTrampolines")
        (app / "AirspireManagedProbe.dll").write_bytes(b"MZmanaged")
        (aot.parent / "Info.plist").write_bytes(plistlib.dumps(dict(CFBundleExecutable=aot.name)))
        (src / "CSharpProbe").write_bytes(framework(not broken_link))
        (src / "CSharpProbe.pck").write_bytes(struct.pack("<4s4I", b"GDPC", 3, 4, 5, 1))
        bundle, family, _ = joint.device_target()
        (src / "Info.plist").write_bytes(plistlib.dumps(dict(UIDeviceFamily=family if engine_family is None else engine_family)))
        info = dict(CFBundleIdentifier=bundle, CFBundleVersion=joint.identity()[0], CFBundleExecutable="iOS", UIDeviceFamily=family,
                    UIFileSharingEnabled=True, LSSupportsOpeningDocumentsInPlace=True)
        if bundle == joint.MOD_LAB_BUNDLE:
            info["NSLocalNetworkUsageDescription"] = joint.LOCAL_NETWORK
            for lib in joint.MOD_NETWORK + joint.MOD_SUPPORT:
                if lib != missing:
                    data = b"MZ network"
                    if lib == "System.ObjectModel":
                        data = b"".join(name.encode() + b"\0" for name in joint.OBJECT_MODEL_TYPES)
                    (app / (lib + ".dll")).write_bytes(data)
        (app / "Info.plist").write_bytes(plistlib.dumps(info))
        for lib in joint.BCL + joint.BASELINE:
            if lib != missing:
                (app / (lib + ".dll")).write_bytes(b"MZ synthetic")
        api = "wrong" if wrong_api else joint.sha((self.work / joint.SDK).read_bytes())
        (app / "iOS.dll").write_bytes((joint.identity()[1] + api + ("wrong" if wrong_pin else self.pin)).encode("utf-16-le"))
        if bundle == joint.MOD_LAB_BUNDLE:
            if missing != "System.ComponentModel.TypeConverter":
                (app / "System.ComponentModel.TypeConverter.dll").write_bytes(b"MZ converter")
            if missing != "mscorlib":
                (app / "mscorlib.dll").write_bytes(b"MZ synthetic facade")
            (app / "runtimeconfig.bin").write_bytes(b"\x01\x36System.Reflection.Metadata.MetadataUpdater.IsSupported\x04true")
        joint.embed(self.work, app)
        ipa = self.work / "lab.ipa"
        with zipfile.ZipFile(ipa, "w") as z:
            for path in app.rglob("*"):
                if path.is_file():
                    z.write(path, "Payload/iOS.app/" + path.relative_to(app).as_posix())
            if leak:
                z.writestr("Payload/iOS.app/renamed", joint.pck("B"))
        return ipa

    def test_encoder_packaging(self):
        from JointProbe import native_lab
        (self.work / "AirspireAstc").write_bytes(framework())
        license_file = self.work / "AstcLicense.txt"
        license_file.write_bytes(b"license")
        with patch.dict("os.environ", AIRSPIRE_NATIVE="true"), patch.object(native_lab, "embed"), patch.object(native_lab, "verify"):
            package = self.package()
            joint.verify(self.work, package)
            license_file.write_bytes(b"wrong")
            with self.assertRaisesRegex(ValueError, "ASTC license"):
                joint.verify(self.work, package)

    def test_encoder_rejects_changed_source(self):
        from JointProbe import build_astc
        with self.assertRaisesRegex(ValueError, "checksum"):
            build_astc.unpack(self.lab, self.work)

    def test_verify_combined(self):
        result = joint.verify(self.work, self.package())
        self.assertEqual(result["lab_sha256"], self.pin)
        self.assertEqual(result["device_family"], [2])
        self.assertFalse(result["on_device_runtime_verified"])

    def test_verify_universal_package(self):
        with patch.dict("os.environ", AIRSPIRE_DEVICE_FAMILY="universal"):
            package = self.package()
        result = joint.verify(self.work, package, device_family="universal")
        self.assertEqual(result["device_family"], [1, 2])
        self.assertEqual(result["bundle_id"], "app.airspire.jointprobe.universal")
        with self.assertRaisesRegex(ValueError, "wrong IPA device family"):
            joint.verify(self.work, package, device_family="ipad")

    def test_reject_mod_lab_without_harmony_facade(self):
        with patch.dict("os.environ", AIRSPIRE_DEVICE_FAMILY="modlab"):
            package = self.package(missing="mscorlib")
            with self.assertRaisesRegex(ValueError, "missing Mono runtime files: mscorlib"):
                joint.verify(self.work, package)

    @patch.dict("os.environ", AIRSPIRE_DEVICE_FAMILY="modlab")
    def test_mod_lab_requires_websocket_client(self):
        with self.assertRaisesRegex(ValueError, "missing Mono runtime files: System.Net.WebSockets.Client"):
            joint.verify(self.work, self.package(missing="System.Net.WebSockets.Client"))

    @patch.dict("os.environ", AIRSPIRE_DEVICE_FAMILY="modlab")
    def test_mod_lab_requires_xml_implementation(self):
        with self.assertRaisesRegex(ValueError, "missing Mono runtime files: System.Private.Xml.Linq"):
            joint.verify(self.work, self.package(missing="System.Private.Xml.Linq"))

    @patch.dict("os.environ", AIRSPIRE_DEVICE_FAMILY="modlab")
    def test_mod_lab_requires_serialization_primitives(self):
        with self.assertRaisesRegex(ValueError, "missing Mono runtime files: System.Runtime.Serialization.Primitives"):
            joint.verify(self.work, self.package(missing="System.Runtime.Serialization.Primitives"))

    @patch.dict("os.environ", AIRSPIRE_DEVICE_FAMILY="modlab")
    def test_mod_lab_requires_collection_notifications(self):
        with self.assertRaisesRegex(ValueError, "missing Mono runtime files: System.ObjectModel"):
            joint.verify(self.work, self.package(missing="System.ObjectModel"))
        with self.assertRaisesRegex(ValueError, "trimmed System.ObjectModel: INotifyCollectionChanged"):
            joint.check_object_model(b"".join(name.encode() + b"\0" for name in joint.OBJECT_MODEL_TYPES
                                              if name != "INotifyCollectionChanged"))

    def test_mod_lab_requires_config_converters(self):
        with patch.dict("os.environ", AIRSPIRE_DEVICE_FAMILY="modlab"):
            with self.assertRaisesRegex(ValueError, "missing Mono runtime files: System.ComponentModel.TypeConverter"):
                joint.verify(self.work, self.package(missing="System.ComponentModel.TypeConverter"))

    def test_verify_mod_lab_has_its_own_bundle_identifier(self):
        with patch.dict("os.environ", AIRSPIRE_DEVICE_FAMILY="modlab"):
            package = self.package()
        result = joint.verify(self.work, package, device_family="modlab")
        self.assertEqual(result["device_family"], [1, 2])
        self.assertEqual(result["bundle_id"], "app.airspire.jointprobe.modlab")
        self.assertIn("mscorlib", result["retained_runtime_files"])
        with self.assertRaisesRegex(ValueError, "wrong host identity"):
            joint.verify(self.work, package, device_family="universal")

    def test_reject_ipad_only_engine_for_universal(self):
        with patch.dict("os.environ", AIRSPIRE_DEVICE_FAMILY="universal"):
            with self.assertRaisesRegex(ValueError, "Godot export device family"):
                self.package(engine_family=[2])

    def test_reject_deflated_joint_binary(self):
        package = self.package()
        with zipfile.ZipFile(package, "a") as z:
            z.writestr("Payload/iOS.app/extra", b"compressed", compress_type=zipfile.ZIP_DEFLATED)
        with self.assertRaisesRegex(ValueError, "uncompressed entries"):
            joint.verify(self.work, package)

    def test_existing_runtime_dependencies_are_still_checked(self):
        self.assertEqual(len(set(joint.BASELINE + joint.BCL)), 28)
        with self.assertRaisesRegex(ValueError, "System.Runtime.Loader"):
            joint.verify(self.work, self.package(missing="System.Runtime.Loader"))

    def test_missing_core_runtime(self):
        with self.assertRaisesRegex(ValueError, "System.Private.CoreLib"):
            joint.verify(self.work, self.package(missing="System.Private.CoreLib"))

    def test_missing_runtime_root(self):
        with self.assertRaisesRegex(ValueError, "System.Text.Json"):
            joint.verify(self.work, self.package(missing="System.Text.Json"))

    def test_wrong_api_pin(self):
        with self.assertRaisesRegex(ValueError, "SDK pin"):
            joint.verify(self.work, self.package(wrong_api=True))

    def test_release_api_selection(self):
        path = self.work / "Api/Release"
        path.mkdir(parents=True)
        (path / "GodotSharp.dll").write_bytes(b"MZ api")
        entry = self.work / "Entry"
        entry.mkdir()
        (entry / "Pair.csproj").write_bytes((joint.PROBE / "Entry/Pair.csproj").read_bytes())
        joint.stage_sdk(self.work, self.work)
        self.assertEqual((self.work / joint.SDK).read_bytes(), b"MZ api")
        self.assertIn("net9.0", (entry / "Pair.csproj").read_text())

    def test_wrong_pin(self):
        with self.assertRaisesRegex(ValueError, "pin joint"):
            joint.verify(self.work, self.package(wrong_pin=True))

    def test_renamed_leak(self):
        with self.assertRaisesRegex(ValueError, "bundled"):
            joint.verify(self.work, self.package(leak=True))

    def test_missing_link(self):
        with self.assertRaisesRegex(ValueError, "locate managed"):
            joint.verify(self.work, self.package(broken_link=True))

    def test_swapped_pair(self):
        self.pair.write_bytes(b"unrelated")
        with self.assertRaisesRegex(ValueError, "pair mismatch"):
            joint.verify(self.work, self.package())
