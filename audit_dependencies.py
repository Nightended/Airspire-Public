"""Local M2.7 inventory. Never load game code, extract resources or transmit data."""
import hashlib
import json
from pathlib import Path
import struct
import subprocess
import sys
import zipfile

from airspire import regular, ITEMS

DATA = "data_sts2_windows_x86_64"
TOOL = Path(__file__).parent / "DependencyAudit/bin/Release/net7.0/Audit.dll"
INDEX = ".godot/extension_list.cfg"


def read(f, size):
    data = f.read(size)
    if len(data) != size:
        raise ValueError("truncated PCK")
    return data


def extension_summary(f):
    length = f.seek(0, 2)
    f.seek(0)
    magic, fmt, major, minor, patch, flags, base, index = struct.unpack("<4s5I2Q", read(f, 40))
    if (magic, fmt, major, minor, patch, flags) != (b"GDPC", 3, 4, 5, 1, 2) or not 104 <= base <= index < length:
        raise ValueError("unsupported Godot pack")
    f.seek(index)
    count, = struct.unpack("<I", read(f, 4))
    if not 0 < count <= 200000 or length - index > 64 << 20:
        raise ValueError("unexpected PCK directory size")
    names, configs = set(), {}
    for _ in range(count):
        n, = struct.unpack("<I", read(f, 4))
        if not 0 < n <= 16384:
            raise ValueError("invalid name length")
        name = read(f, n).rstrip(b"\0").decode()
        offset, size, checksum, flags = struct.unpack("<QQ16sI", read(f, 36))
        if name in names or flags or base + offset + size > index or "\0" in name:
            raise ValueError("invalid or duplicate PCK member")
        names.add(name)
        if name == INDEX or name.endswith(".gdextension"):
            if size > 262144 or len(configs) >= 128:
                raise ValueError("extension config exceeds limit")
            configs[name] = (base + offset, size, checksum)

    def config(key):
        offset, size, checksum = configs[key]
        f.seek(offset)
        text = read(f, size)
        if hashlib.md5(text).digest() != checksum:
            raise ValueError("extension config checksum mismatch")
        return text.decode("utf-8-sig").splitlines()

    if INDEX not in configs:
        raise ValueError("extension registry missing")
    result = {}
    for entry in config(INDEX):
        entry = entry.strip()
        if not entry:
            continue
        key = entry.removeprefix("res://")
        if not entry.startswith("res://") or not key.endswith(".gdextension") or key not in configs or key in result:
            raise ValueError("invalid extension registration")
        section, targets = "", []
        for line in config(key):
            line = line.strip()
            if line.startswith("["):
                section = line
            elif section == "[libraries]" and "=" in line:
                target = line.split("=", 1)[0].strip()
                if target.split(".")[0] in ("ios", "windows"):
                    targets.append(target)
        result[key] = sorted(set(targets))
    return {"entries": count, "registered_library_keys": result}


def summarize(modules, framework):
    if "sts2" not in modules:
        raise ValueError("missing game assembly")
    pending, seen, missing, version_delta = ["sts2"], {}, set(), {}
    while pending:
        name = pending.pop()
        if name in seen:
            continue
        module = modules[name]
        refs = {k: versions for k, versions in module["References"].items() if k not in framework}
        seen[name] = dict(version=module["Version"], references=sorted(refs),
                          native_declarations=module["NativeImports"])
        for ref, versions in refs.items():
            if ref not in modules:
                missing.add(ref)
                continue
            pending.append(ref)
            if any(v != modules[ref]["Version"] for v in versions):
                version_delta[name + " -> " + ref] = dict(requested=versions, present=modules[ref]["Version"])
    return dict(application_modules=seen, missing_nonframework=sorted(missing),
                reference_version_differences=version_delta,
                direct_type_refs={k: v for k, v in modules["sts2"]["TypeRefs"].items() if k not in framework})


def compare_host(archive, modules, framework, names):
    with zipfile.ZipFile(archive) as z:
        roots = [p[:-len("iOS.dll")] for p in z.namelist()
                 if p.startswith("Payload/") and p.endswith(".app/iOS.dll") and p.count("/") == 2]
        if len(roots) != 1:
            raise ValueError("expected one joint Mono host")
        available = {Path(p).stem for p in z.namelist() if p.startswith(roots[0])
                     and p.endswith(".dll") and p.count("/") == 2}
    result = {}
    for name in names:
        needed = set(modules[name]["References"]) & framework
        result[name] = dict(framework_refs=len(needed), absent_as_files=sorted(needed - available))
    return dict(godotsharp_as_file="GodotSharp" in available, by_module=result)


def audit(root, archive=None):
    path = regular(root, DATA + "/sts2.deps.json")
    if path.stat().st_size > 1 << 20:
        raise ValueError("oversized dependency manifest")
    deps = json.loads(path.read_bytes())
    target = deps["runtimeTarget"]["name"]
    if not target.endswith("/win-x64"):
        raise ValueError("expected win-x64")
    packs = [v for k, v in deps["targets"][target].items()
             if k.startswith("runtimepack.Microsoft.NETCore.App.Runtime.win-x64/")]
    if len(packs) != 1 or not packs[0].get("runtime"):
        raise ValueError("expected one runtime pack")
    framework = {Path(k).stem for k in packs[0]["runtime"] if k.endswith(".dll")}
    with regular(root, ITEMS[1]).open("rb") as stream:
        pack = extension_summary(stream)
    result = subprocess.run(["dotnet", str(TOOL), str(root / DATA)], capture_output=True, timeout=90)
    if result.returncode:
        raise ValueError("build DependencyAudit and check the managed input directory")
    modules = json.loads(result.stdout)
    report = dict(schema=1, metadata_only=True, device_verified=False, pack=pack,
                  **summarize(modules, framework))
    if archive:
        report["mono_file_inventory"] = compare_host(archive, modules, framework, report["application_modules"])
    return report


if __name__ == "__main__":
    if len(sys.argv) not in (2, 3):
        sys.exit("usage: python audit_dependencies.py GAME_DIRECTORY [JOINT_IPA]")
    try:
        print(json.dumps(audit(Path(sys.argv[1]), sys.argv[2] if len(sys.argv) == 3 else None), indent=2, sort_keys=True))
    except (OSError, ValueError, KeyError, TypeError, subprocess.TimeoutExpired, zipfile.BadZipFile) as exc:
        sys.exit("Audit stopped: " + (str(exc) if type(exc) is ValueError else type(exc).__name__))
