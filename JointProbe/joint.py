"""Stage only the synthetic inputs for the joint iOS probe."""
import hashlib
import json
import os
from pathlib import Path
import plistlib
import runpy
import shutil
import struct
import sys
import zipfile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
PROBE = ROOT / "InterpreterProbe"
sys.path.insert(0, str(ROOT))
from InterpreterProbe import verify_m24_ipa as ipa
from csharp_probe_package import inspect_executable

NAME = "AirspireLab.zip"
BUNDLE = "app.airspire.jointprobe"
UNIVERSAL_BUNDLE = BUNDLE + ".universal"
MOD_LAB_BUNDLE = BUNDLE + ".modlab"
ASTC = "Frameworks/AirspireAstc.framework/AirspireAstc"
ENGINE = "Frameworks/AirspireEngine.framework/AirspireEngine"
AOT = "Frameworks/AirspireManagedProbe.framework/AirspireManagedProbe"


SDK = "AirspireBindings.bin"
BCL = tuple("System." + part for part in (
    # Runtime-loaded game IL is invisible to the iOS linker. Keep core APIs and async helpers.
    "Runtime", "Private.CoreLib", "Collections.Immutable", "ComponentModel.Primitives", "Console", "Data.Common",
    "Diagnostics.Process", "IO.FileSystem.DriveInfo", "Net.Http", "Net.Primitives",
    "Runtime.Numerics", "Text.Encodings.Web", "Text.Json", "Text.RegularExpressions",
    "Diagnostics.TraceSource", "Reflection.Metadata", "Reflection.MetadataLoadContext",
    # Dynamically loaded GodotSharp and game scripts call generic Enumerable overloads.
    "Linq", "Collections", "Collections.Concurrent", "IO.Compression", "Security.Cryptography",
))


MOD_NETWORK = tuple("System.Net." + part for part in (
    "WebSockets", "WebSockets.Client", "Sockets", "NetworkInformation", "NameResolution", "Security",
))
# Imported DLLs can reach these facades and their implementation only at runtime.
MOD_SUPPORT = ("System.IO.FileSystem.Watcher", "System.Threading.Channels", "System.IO.Compression.ZipFile",
               "System.ObjectModel", "System.ComponentModel", "System.Runtime.Serialization.Primitives",
               "System.Runtime.Serialization.Xml", "System.Private.DataContractSerialization",
               "System.Xml.XDocument", "System.Xml.Linq", "System.Xml.ReaderWriter",
               "System.Private.Xml.Linq", "System.Private.Xml")
LOCAL_NETWORK = "允许已启用的联机模组连接同一局域网内的玩家。"

BASELINE = tuple("System." + part for part in (
    "Runtime.InteropServices",
    "Runtime.Loader", "Diagnostics.StackTrace", "Threading.Thread",
    "Threading", "Memory",
))


OBJECT_MODEL_TYPES = (
    "ReadOnlyDictionary`2", "INotifyCollectionChanged", "NotifyCollectionChangedAction",
    "NotifyCollectionChangedEventArgs", "NotifyCollectionChangedEventHandler",
    "INotifyPropertyChanging", "PropertyChangingEventArgs", "PropertyChangingEventHandler",
    "ObservableCollection`1", "INotifyPropertyChanged", "PropertyChangedEventArgs",
)


def check_object_model(image):
    for name in OBJECT_MODEL_TYPES:
        if name.encode() + b"\0" not in image:
            raise ValueError("trimmed System.ObjectModel: " + name)


def device_target(device_family=None):
    target = device_family if device_family is not None else os.getenv("AIRSPIRE_DEVICE_FAMILY") or "ipad"
    if target == "ipad":
        return BUNDLE, [2], "Airspire Lab"
    if target == "universal":
        return UNIVERSAL_BUNDLE, [1, 2], "Airspire Test"
    if target == "modlab":
        return MOD_LAB_BUNDLE, [1, 2], "Airspire Mod Lab"
    raise ValueError("device family must be ipad, universal or modlab")


def stage_sdk(work, editor):
    # Only use the release API from the checksum-verified Godot Mono editor archive.
    releases = [p for p in editor.rglob("GodotSharp.dll")
                if p.parent.name.lower() == "release" and p.parent.parent.name.lower() == "api"]
    if len(releases) == 1:
        data = releases[0].read_bytes()
    else:
        packages = [p for p in editor.rglob("*.nupkg") if p.name.lower() == "godotsharp.4.5.1.nupkg"]
        if len(packages) != 1:
            raise ValueError("expected one editor GodotSharp 4.5.1 package")
        with zipfile.ZipFile(packages[0]) as z:
            data = z.read("lib/net8.0/GodotSharp.dll")
    if not data.startswith(b"MZ") or len(data) > 32 << 20:
        raise ValueError("invalid GodotSharp")
    (work / SDK).write_bytes(data)
    (work / "GodotSharp.dll").write_bytes(data)
    project = work / "Entry/Pair.csproj"
    text = project.read_text()
    if text.count("<TargetFramework>netstandard2.1</TargetFramework>") != 1:
        raise ValueError("unexpected entry framework")
    project.write_text(text.replace("netstandard2.1", "net9.0").replace("</Project>",
        '<ItemGroup><Reference Include="GodotSharp"><HintPath>../GodotSharp.dll</HintPath>'
        '<Private>false</Private></Reference></ItemGroup></Project>'))
    print("Editor GodotSharp SHA256", sha(data))


def identity():
    version, label = runpy.run_path(str(PROBE / "generate-build-identity.py"))["choose"](os.environ)
    return version, label.replace("M2.4", "M2.12.1")


def pck(key):
    # Godot 4.5 PCK v3. A single text scene with a built-in gradient needs no import cache.
    number, colors = {"A": (8, "0.05, 0.22, 0.53, 1, 0.03, 0.49, 0.62, 1"),
                      "B": (9, "0.53, 0.16, 0.04, 1, 0.72, 0.39, 0.03, 1")}[key]
    content = f'''[gd_scene load_steps=3 format=3]

[sub_resource type="Gradient" id="Gradient_{key}"]
colors = PackedColorArray({colors})

[sub_resource type="GradientTexture2D" id="GradientTexture2D_{key}"]
gradient = SubResource("Gradient_{key}")
width = 128
height = 16

[node name="Sample{key}" type="Control"]
offset_right = 576.0
offset_bottom = 58.0

[node name="Swatch" type="TextureRect" parent="."]
offset_right = 576.0
offset_bottom = 58.0
texture = SubResource("GradientTexture2D_{key}")

[node name="Result" type="Label" parent="."]
offset_left = 18.0
offset_top = 14.0
offset_right = 557.0
offset_bottom = 47.0
theme_override_font_sizes/font_size = 20
text = "{number}"
'''.encode()
    proof = f'''[gd_scene load_steps=2 format=3]

[ext_resource type="Script" path="res://RoundNode.cs" id="1_script"]

[node name="Proof{key}" type="Node"]
script = ExtResource("1_script")
Marker = {32 if key == "A" else 96}
'''.encode()
    return pack_files({f"airspire_lab/{key}.tscn": content, f"airspire_lab/Proof{key}.tscn": proof})


def script_pack():
    # The managed implementation comes only from the user's pinned DLL.
    # The editor C# resource loader also expects a readable path for the script.
    return pack_files({"src/Core/Nodes/TopBar/NTopBarPortrait.cs":
                       b"// Script path for the verified external assembly. No implementation.\n"})


def pack_files(files):
    data, records = bytearray(), bytearray()
    for path, payload in files.items():
        name = path.encode()
        name += bytes(-len(name) % 4)
        records += struct.pack("<I", len(name)) + name + struct.pack(
            "<QQ16sI", len(data), len(payload), hashlib.md5(payload).digest(), 0)
        data += payload + bytes(-len(payload) % 32)
    header = struct.pack("<4s5I2Q", b"GDPC", 3, 4, 5, 1, 2, 128, 128 + len(data))
    return header.ljust(128, b"\0") + data + struct.pack("<I", len(files)) + records


def sha(data):
    return hashlib.sha256(data).hexdigest().upper()


def offline_samples(work, generated):
    samples(work, generated, offline=True)


def samples(work, generated, offline=False):
    pair = generated / "Right" / ipa.PAIR
    ipa.fixture_proof(pair)
    packs = {k + ".pck": pck(k) for k in "AB"}
    for name, data in packs.items():
        (work / name).write_bytes(data)
    with zipfile.ZipFile(work / NAME, "w") as z:
        for name, data in {ipa.PAIR: pair.read_bytes(), **packs}.items():
            z.writestr(zipfile.ZipInfo(name), data)
    api_hash = "" if offline else sha((work / SDK).read_bytes())
    _, label = identity()
    (work / "Lab.cs").write_text(
        'internal static class Lab { internal const string Hash = "' + sha((work / NAME).read_bytes())
        + '"; internal const string ApiHash = "' + api_hash
        + '"; internal const string Label = ' + json.dumps(label) + '; }\n', encoding="ascii")


def stage_host(work, ios):
    for name in ("Sample.cs", "Host.cs", "MonoEntry.cs", "Unified.cs", "FirstBoot.cs", "BuiltinRestart.cs", "UnlockAllCommand.cs", "ModelOrder.cs", "PreloadTrace.cs", "CodeProbe.cs", "GameCheck.cs", "BindCheck.cs"):
        shutil.copyfile(HERE / name, ios / ("Program.cs" if name == "Host.cs" else name))
    shutil.copyfile(work / "Lab.cs", ios / "Lab.cs")
    shutil.copyfile(HERE / "BindingCheck.cs", ios / "BindingCheck.cs")
    project = ios / "iOS.csproj"
    text = project.read_text()
    roots = "".join(f'<TrimmerRootAssembly Include="{lib}" />' for lib in BCL)
    if text.count("</Project>") != 1:
        raise ValueError("unexpected Mono project")
    for name in ("GodotSharp", "AirspireManagedProbe"):
        roots += (f'<Reference Include="{name}"><HintPath>runtime/{name}.dll</HintPath>'
                  f'<Private>true</Private></Reference><TrimmerRootAssembly Include="{name}" />')
    (ios / "runtime").mkdir()
    for name in ("GodotSharp.dll", "AirspireManagedProbe.dll"):
        shutil.copyfile(work / name, ios / "runtime" / name)
    text = text.replace("</Project>", """<PropertyGroup>
        <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
        <JsonSerializerIsReflectionEnabledByDefault>true</JsonSerializerIsReflectionEnabledByDefault>
        <MtouchInterpreter>all,-GodotSharp,-AirspireManagedProbe,-iOS</MtouchInterpreter>
    </PropertyGroup></Project>""")
    if device_target()[0] == MOD_LAB_BUNDLE:
        for name in ("MethodDetour.cs", "HarmonyUpdates.cs", "HarmonyProof.cs", "PackedScenePostfix.cs", "DllModLaunch.cs"):
            shutil.copyfile(HERE / "ModInterop" / name, ios / name)
        for name in ("DllModAudit.cs", "PortableMods.cs", "ModCompatibility.cs", "SavedPropertyFilter.cs", "PortableStartup.cs", "LocalMods.cs", "InputCheck.cs"):
            shutil.copyfile(HERE / name, ios / name)
        shutil.copyfile(work / "harmony-fixture" / "AirspireHarmonyFixture.dll", ios / "AirspireHarmonyFixture.bin")
        for name in ("ModLabStartup.c", "ModLabStartup.targets", "mono_update.py"):
            shutil.copyfile(HERE / "ModInterop" / name, ios / name)
        # Keep SDK startup settings as a fallback to the pre-main constructor.
        roots += ('<EmbeddedResource Include="AirspireHarmonyFixture.bin" LogicalName="AirspireHarmonyFixture.bin" />'
                  # HarmonySharedState is generated at runtime by Mono.Cecil.
                  # Its classic core-library reference is invisible to ILLink.
                  '<TrimmerRootAssembly Include="mscorlib" />'
                  '<_BundlerEnvironmentVariables Include="DOTNET_MODIFIABLE_ASSEMBLIES" Value="debug" Overwrite="true" />')
        roots += "".join(f'<TrimmerRootAssembly Include="{name}" />' for name in MOD_NETWORK + MOD_SUPPORT + (
            # Generated interop signatures in imported UI libraries.
            "System.Runtime.InteropServices",
            # BaseLib.ModConfig registers type converters before applying patches.
            "System.ComponentModel.TypeConverter",
            "System.Reflection.Emit", "System.Reflection.Emit.ILGeneration", "System.Reflection.Emit.Lightweight",
            "System.Reflection.Primitives", "System.Runtime.Serialization.Formatters", "System.Linq.Expressions",
            "System.Threading.Tasks.Parallel", "System.Text.Encoding.Extensions",
        ))
        text = text.replace("</Project>", """<PropertyGroup>
            <MetadataUpdaterSupport>true</MetadataUpdaterSupport>
            <DefineConstants>$(DefineConstants);AIRSPIRE_HARMONY_PROOF</DefineConstants>
        </PropertyGroup><Import Project="ModLabStartup.targets" /></Project>""")
    # The dynamically loaded fixture is not a linker input. Root its generic
    # intrinsics by metadata name in the implementation assembly, not a facade.
    (ios / "ExternalApis.xml").write_text("""<linker>
  <assembly fullname="System.Private.CoreLib">
    <type fullname="System.Runtime.CompilerServices.Unsafe">
      <method name="SizeOf" />
      <method name="As" />
      <method name="ReadUnaligned" />
      <method name="AddByteOffset" />
    </type>
    <type fullname="System.Runtime.CompilerServices.YieldAwaitable" preserve="all" />
    <type fullname="System.Runtime.CompilerServices.RequiredMemberAttribute" preserve="all" />
    <type fullname="System.Runtime.CompilerServices.SwitchExpressionException" preserve="all" />
    <type fullname="System.IO.SearchOption" preserve="all" />
  </assembly>
  <assembly fullname="System.Collections">
    <type fullname="System.Collections.Generic.PriorityQueue`2" preserve="all" />
  </assembly>
</linker>
""", encoding="utf-8")
    roots += '<Reference Include="System.Reflection.MetadataLoadContext" HintPath="$(MSBuildToolsPath)/System.Reflection.MetadataLoadContext.dll" Private="true" />'
    # GodotSharp is loaded from bytes and invisible to ILLink. Retain its external type dependencies.
    shutil.copyfile(HERE / "GodotTypes.xml", ios / "GodotTypes.xml")
    roots += '<TrimmerRootDescriptor Include="ExternalApis.xml" /><TrimmerRootDescriptor Include="GodotTypes.xml" />'
    inventory = """<Target Name="JointCoreInventory" BeforeTargets="_RunILLink">
      <ItemGroup>
        <_JointCore Include="@(ManagedAssemblyToLink)" Condition="'%(ManagedAssemblyToLink.Filename)' == 'System.Private.CoreLib'" />
      </ItemGroup>
      <WriteLinesToFile File="$(MSBuildProjectDirectory)/core-input.txt" Lines="@(_JointCore->'%(FullPath)')" Overwrite="true" />
      <WriteLinesToFile File="$(MSBuildProjectDirectory)/core-linked.txt" Lines="$(IntermediateLinkDir)System.Private.CoreLib.dll" Overwrite="true" />
    </Target>"""
    project.write_text(text.replace("</Project>", "<ItemGroup>" + roots + "</ItemGroup>" + inventory + "</Project>"))
    info = plistlib.loads((ios / "Info.plist").read_bytes())
    bundle, family, name = device_target()
    info.update(CFBundleIdentifier=bundle, CFBundleDisplayName=name, CFBundleName=name, UIDeviceFamily=family)
    if bundle == MOD_LAB_BUNDLE:
        info["NSLocalNetworkUsageDescription"] = LOCAL_NETWORK
    (ios / "Info.plist").write_bytes(plistlib.dumps(info))


def stage_godot(work, src):
    if device_target()[1] == [1, 2]:
        preset = src / "export_presets.cfg"
        lines = preset.read_text(encoding="utf-8").splitlines()
        ipad = "application/targeted_device_family=1"
        if lines.count(ipad) != 1:
            raise ValueError("unexpected Godot iPad export preset")
        lines[lines.index(ipad)] = "application/targeted_device_family=2"
        preset.write_text("\n".join(lines) + "\n", encoding="utf-8")
    settings = src / "project.godot"
    if settings.is_file():
        with settings.open("a", encoding="utf8") as cfg:
            cfg.write('\n[gui]\ntheme/custom_font="res://airspire_launcher_font.res"\n')
            cfg.write("\n[Fmod]\nGeneral/is_live_update_enabled=false\n")
    for name in ("ManagedProbe.cs", "FrameRecorder.cs", "RoomPolicy.cs", "RoomMemory.cs", "CombatResources.cs", "LauncherDashboard.cs", "airspire-launcher-banner.jpg", "LaunchProfiles.cs", "LauncherLanguage.cs", "TouchAssist.cs", "TouchConfirmation.cs", "DiagnosticZip.cs", "LocalMods.cs", "DllModAudit.cs", "PortableMods.cs", "ModCompatibility.cs", "ModTextures.cs", "MenuOverlay.cs", "OverlayCache.cs", "ParticlePlan.cs", "MenuWarmup.cs", "BootLogger.cs", "ResourceTrace.cs", "RoundNode.cs", "RoundTrip.cs", "InputCheck.cs", "SaveZip.cs", "NativeLab.gd", "PackCheck.gd", "AssetLab.gd", "HostCheck.gd"):
        shutil.copyfile(HERE / name, src / name)
    shutil.copyfile(work / "Lab.cs", src / "Lab.cs")
    project = src / "AirspireManagedProbe.csproj"
    text = project.read_text()
    if text.count("</PropertyGroup>") != 1:
        raise ValueError("unexpected Godot project")
    project.write_text(text.replace("</PropertyGroup>", "<AllowUnsafeBlocks>true</AllowUnsafeBlocks></PropertyGroup>"))


def check_mod_runtime(config):
    # The pinned Apple SDK encodes an item count followed by length-prefixed UTF-8 pairs.
    # This check runs on the compiled host before packaging, not on old archived IPAs.
    key = b"System.Reflection.Metadata.MetadataUpdater.IsSupported"
    field = bytes([len(key)]) + key
    if config.count(field) != 1 or field + b"\x04true" not in config:
        raise ValueError("Mod Lab requires MetadataUpdaterSupport=true in runtimeconfig.bin")


def embed(work, app):
    src = work / "engine.app"
    info = plistlib.loads((app / "Info.plist").read_bytes())
    bundle, family, _ = device_target()
    if (info["CFBundleIdentifier"] != bundle or info.get("UIDeviceFamily") != family or
            info["CFBundleExecutable"] != "iOS"):
        raise ValueError("incorrect joint host")
    if bundle == MOD_LAB_BUNDLE:
        check_mod_runtime((app / "runtimeconfig.bin").read_bytes())
    original = plistlib.loads((src / "Info.plist").read_bytes())
    if original.get("UIDeviceFamily") != family:
        raise ValueError("Godot export device family does not match the joint host")
    for key in ("UISupportedInterfaceOrientations", "UISupportedInterfaceOrientations~ipad",
                "UIRequiresFullScreen", "UIStatusBarHidden", "CADisableMinimumFrameDurationOnPhone",
                "CFBundleIcons", "CFBundleIcons~ipad", "UILaunchStoryboardName"):
        if key in original:
            info[key] = original[key]
    if "UILaunchStoryboardName" in info:
        info.pop("UILaunchScreen", None)
    (app / "Info.plist").write_bytes(plistlib.dumps(info))
    for item in src.iterdir():
        if item.name in ("CSharpProbe", "Info.plist", "PkgInfo", "en.lproj", "_CodeSignature"):
            continue
        destination = app / ("iOS.pck" if item.name == "CSharpProbe.pck" else item.name)
        if item.is_dir():
            shutil.copytree(item, destination, dirs_exist_ok=True)
        elif item.name == "PrivacyInfo.xcprivacy" and destination.exists():
            original_privacy = plistlib.loads(item.read_bytes())
            privacy = plistlib.loads(destination.read_bytes())
            for key, values in original_privacy.items():
                if isinstance(values, list):
                    privacy.setdefault(key, []).extend(values)
                elif values:
                    privacy[key] = values
            destination.write_bytes(plistlib.dumps(privacy))
        else:
            shutil.copyfile(item, destination)
    shutil.copyfile(work / SDK, app / SDK)
    (app / "AirspireScripts.pck").write_bytes(script_pack())
    engine = app / ENGINE
    engine.parent.mkdir(parents=True)
    shutil.copy2(src / "CSharpProbe", engine)
    meta = dict(CFBundleExecutable=engine.name, CFBundleIdentifier=BUNDLE + ".engine",
                CFBundleName=engine.name, CFBundlePackageType="FMWK", CFBundleInfoDictionaryVersion="6.0",
                CFBundleVersion=info["CFBundleVersion"], CFBundleShortVersionString="1.0",
                MinimumOSVersion="16.0", CFBundleSupportedPlatforms=["iPhoneOS"])
    (engine.parent / "Info.plist").write_bytes(plistlib.dumps(meta))
    if os.getenv("AIRSPIRE_NATIVE") == "true":
        from JointProbe import native_lab
        if (work / "AirspireAstc").is_file():
            encoder = app / ASTC
            encoder.parent.mkdir()
            shutil.copy2(work / encoder.name, encoder)
            shutil.copy2(work / "AstcLicense.txt", app)
            identity = dict(meta, CFBundleName=encoder.name, CFBundleExecutable=encoder.name,
                            CFBundleIdentifier=BUNDLE + ".astc")
            (encoder.parent / "Info.plist").write_bytes(plistlib.dumps(identity))
        native_lab.embed(work / "native", app, meta)


def verify_unified(z, base, work):
    if z.read(base + "AirspireScripts.pck") != script_pack():
        raise ValueError("wrong script path pack")
    if z.read(base + AOT) != (work / "MonoEntry").read_bytes():
        raise ValueError("wrong runtime relay")
    for dll in ("GodotSharp.dll", "AirspireManagedProbe.dll"):
        if not z.read(base + dll).startswith(b"MZ"):
            raise ValueError("missing runtime assembly " + dll)
    if b"ProofCallableTrampolines" not in z.read(base + "GodotSharp.dll"):
        raise ValueError("unadapted GodotSharp")


def verify(work, archive, *, build_identity=None, native_pack=None, device_family=None):
    bundle, family, _ = device_target(device_family)
    sample = work / NAME
    digest = sha(sample.read_bytes())
    proofs = {NAME: (sample.stat().st_size, digest.lower())}
    with zipfile.ZipFile(sample) as z:
        if sorted(z.namelist()) != ["A.pck", ipa.PAIR, "B.pck"]:
            raise ValueError("incorrect sample set")
        for k in "AB":
            data = pck(k)
            if z.read(k + ".pck") != data:
                raise ValueError("external scene mismatch")
            proofs[k + ".pck"] = (len(data), sha(data).lower())
        if z.read(ipa.PAIR) != (work / "Generated" / "Right" / ipa.PAIR).read_bytes():
            raise ValueError("pair mismatch")
    with zipfile.ZipFile(archive) as z:
        base, files = ipa.archive_members(z, proofs)
        if any(item.compress_type != zipfile.ZIP_STORED for item in z.infolist()):
            raise ValueError("joint IPA requires uncompressed entries for sideloading")
        if any(Path(f).name.lower() in {n.lower() for n in proofs} for f in files):
            raise ValueError("sample bundled")
        info = plistlib.loads(z.read(base + "Info.plist"))
        version, label = identity() if build_identity is None else build_identity
        if info.get("UIDeviceFamily") != family:
            raise ValueError("wrong IPA device family")
        if (info["CFBundleIdentifier"] != bundle or info["CFBundleVersion"] != version or
                not info.get("UIFileSharingEnabled") or not info.get("LSSupportsOpeningDocumentsInPlace")):
            raise ValueError("wrong host identity or sharing settings")
        host = z.read(base + "iOS.dll")
        if digest.encode("utf-16-le") not in host:
            raise ValueError("host does not pin joint sample")
        if label.encode("utf-16-le") not in host:
            raise ValueError("host does not contain the joint build label")
        api = sha((work / SDK).read_bytes())
        if sha(z.read(base + SDK)) != api or api.encode("utf-16-le") not in host:
            raise ValueError("GodotSharp SDK pin mismatch")
        if bundle == MOD_LAB_BUNDLE and not info.get("NSLocalNetworkUsageDescription", "").strip():
            raise ValueError("missing local network usage description")
        required = BCL + BASELINE + (MOD_NETWORK + MOD_SUPPORT + ("mscorlib", "System.ComponentModel.TypeConverter") if bundle == MOD_LAB_BUNDLE else ())
        missing = [lib for lib in required if base + lib + ".dll" not in files or not z.getinfo(base + lib + ".dll").file_size]
        if missing:
            raise ValueError("missing Mono runtime files: " + ", ".join(missing))
        if bundle == MOD_LAB_BUNDLE:
            # Presence of the DLL alone passed on r36 even though ILLink had
            # removed notification types. Actual member calls run on device.
            check_object_model(z.read(base + "System.ObjectModel.dll"))
        pack = z.read(base + "iOS.pck")
        if pack[:20] != struct.pack("<4s4I", b"GDPC", 3, 4, 5, 1) or b"airspire_lab/" in pack:
            raise ValueError("expected clean Godot main pack")
        native = {}
        verify_unified(z, base, work)
        if native_pack is not None or os.getenv("AIRSPIRE_NATIVE") == "true":
            from JointProbe import native_lab
            native = native_lab.verify(z, base, native_pack=native_pack)
        frameworks = [ENGINE, AOT]
        if (work / "AirspireAstc").is_file():
            if z.read(base + "AstcLicense.txt") != (work / "AstcLicense.txt").read_bytes():
                raise ValueError("ASTC license")
            frameworks.append(ASTC)
        for path in frameworks:
            meta = plistlib.loads(z.read(base + Path(path).parent.as_posix() + "/Info.plist"))
            if meta.get("CFBundleExecutable") != Path(path).name:
                raise ValueError("framework identity")
            with z.open(base + path) as stream:
                minimum, deps, paths = inspect_executable(stream, 6)
            if minimum > 16 << 16:
                raise ValueError("framework requires newer iOS")
            if path == ENGINE and ("@rpath/" + AOT.removeprefix("Frameworks/") not in deps or
                                   "@executable_path/Frameworks" not in paths):
                raise ValueError("engine cannot locate managed framework")
    return dict(native_plugins=native, runtime="Mono + Godot relay", label=label, lab_sha256=digest, pck_members=proofs, godotsharp_sha256=api,
                bundle_id=bundle, device_family=family,
                retained_runtime_files=list(required), on_device_runtime_verified=False)


if __name__ == "__main__":
    action, *args = sys.argv[1:]
    result = {"sdk": stage_sdk, "offline": offline_samples, "samples": samples, "host": stage_host, "godot": stage_godot, "embed": embed,
              "verify": verify}[action](*(Path(x) for x in args))
    if result:
        print(json.dumps(result, indent=2))
