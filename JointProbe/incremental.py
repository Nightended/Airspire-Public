"""Cache the unsigned Godot shell only. Rebuild all managed images and the relay."""
import hashlib
import json
import os
from pathlib import Path
import plistlib
import shutil
import signal
import subprocess
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
from JointProbe import joint, native_lab

FRAME = "Frameworks/AirspireManagedProbe.framework/"
REQUIRED = {"CSharpProbe", "CSharpProbe.pck", "Info.plist", FRAME + "Info.plist", "Assets.car"}


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def inputs(src):
    # Godot writes one newline per C# file in the PCK. The actual IL and Lab
    # identity come from this run's dotnet build, never from the engine cache.
    # ResourceSaver can generate a fresh UID. The key pins the font SHA and
    # generation script, and the inventory covers the actual exported bytes.
    return {p.relative_to(src).as_posix(): None if p.suffix == ".cs" or
            p == src / "airspire_launcher_font.res" else digest(p)
            for p in src.rglob("*") if p.is_file()}


def inventory(app):
    files = {}
    for path in app.rglob("*"):
        if path.is_symlink():
            raise ValueError("linked engine file")
        if path.is_dir():
            continue
        name = path.relative_to(app).as_posix()
        if not path.is_file() or not (
            name in REQUIRED or name in {"PrivacyInfo.xcprivacy", "PkgInfo"} or
            (path.parent == app and name.startswith("AppIcon") and path.suffix == ".png") or
            (path.parent == app / "Launch Screen.storyboardc" and path.suffix in {".nib", ".plist"})
        ):
            raise ValueError("unexpected engine file")
        files[name] = digest(path)
    if not REQUIRED <= files.keys():
        raise ValueError("incomplete engine")
    return files


def validate(app, staged):
    _, family, _ = joint.device_target()
    if plistlib.loads((app / "Info.plist").read_bytes()).get("UIDeviceFamily") != family:
        raise ValueError("device mismatch")
    with (app / "CSharpProbe").open("rb") as stream:
        minimum, deps, search = joint.inspect_executable(stream, 6)
    if (minimum > 16 << 16 or "@rpath/" + joint.AOT.removeprefix("Frameworks/") not in deps
            or "@executable_path/Frameworks" not in search):
        raise ValueError("invalid engine linkage")
    files = native_lab.unpack_host((app / "CSharpProbe.pck").read_bytes())
    if any(k.endswith((".gdextension", ".dll", ".dylib", ".pck")) for k in files):
        raise ValueError("unexpected embedded plugin or binary")
    if {k for k in files if k.endswith(".cs")} != {k for k in staged if k.endswith(".cs")}:
        raise ValueError("changed C# script paths")
    if any(v != b"\n" for k, v in files.items() if k.endswith(".cs")):
        raise ValueError("non-placeholder script")
    if (not files.get("airspire_launcher_font.res", b"").startswith((b"RSRC", b"RSCC"))
            or b"res://airspire_launcher_font.res" not in files["project.binary"]):
        raise ValueError("missing launcher font")


def engine_cache(action, src, work, cache, key):
    app = work / "engine.app"
    staged = inputs(src)
    if action == "restore":
        if cache.is_symlink() or (cache / "shell").is_symlink():
            raise ValueError("linked cache")
        manifest = json.loads((cache / "manifest.json").read_text())
        if manifest != dict(key=key, inputs=staged, files=inventory(cache / "shell")):
            raise ValueError("stale or corrupt engine")
        validate(cache / "shell", staged)
        with tempfile.TemporaryDirectory(dir=work) as temp:
            copy = Path(temp) / "shell"
            shutil.copytree(cache / "shell", copy)
            shutil.copy2(work / "MonoEntry", copy / joint.AOT)
            copy.rename(app)
    else:
        validate(app, staged)
        with tempfile.TemporaryDirectory(dir=cache.parent) as temp:
            folder = Path(temp) / "entry"
            shell = folder / "shell"
            def exclude(directory, names):
                return [name for name in names if (Path(directory) / name).relative_to(app).as_posix()
                        in {joint.AOT, "en.lproj", "PkgInfo"}]
            shutil.copytree(app, shell, symlinks=True, ignore=exclude)
            manifest = dict(key=key, inputs=staged, files=inventory(shell))
            (folder / "manifest.json").write_text(json.dumps(manifest, sort_keys=True))
            folder.rename(cache)


def parallel(work, engine_cmd, host_cmd):
    # Both children own their temporary directories. The host may link while
    # Godot exports, but cannot package anything until the engine succeeds.
    env = dict(os.environ, AIRSPIRE_PIPELINE="1")
    children = []
    def start(cmd):
        proc = subprocess.Popen(cmd, env=env, start_new_session=True)
        children.append(proc)
        return proc
    try:
        engine = start(engine_cmd)
        host = None
        while True:
            result = engine.poll()
            if result:
                raise subprocess.CalledProcessError(result, engine_cmd)
            if result == 0 and not (work / "engine-ready").exists():
                if not (work / "managed-ready").exists():
                    raise RuntimeError("missing managed inputs")
                (work / "engine-ready").touch()
            if host is None and (work / "managed-ready").exists():
                host = start(host_cmd)
            if host is not None and host.poll() is not None:
                if host.returncode:
                    raise subprocess.CalledProcessError(host.returncode, host_cmd)
                if result == 0:
                    return
            time.sleep(0.25)
    finally:
        for proc in children:
            if proc.poll() is None:
                try:
                    if os.name == "nt":
                        proc.terminate()
                    else:
                        os.killpg(proc.pid, signal.SIGTERM)
                    proc.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    if os.name == "nt":
                        proc.kill()
                    else:
                        os.killpg(proc.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
                proc.wait()


if __name__ == "__main__":
    action, arg = sys.argv[1:]
    work = Path(os.environ["AIRSPIRE_JOINT_DIR"])
    if action == "build":
        parallel(work, ["bash", "csharp-probe-build.sh"],
                 ["bash", "InterpreterProbe/build-unsigned-ios.sh", "InterpreterProbe", arg,
                  "InterpreterProbe/verify_m24_ipa.py"])
    elif action in ("restore", "save"):
        try:
            engine_cache(action, Path(arg), work, Path(os.environ["AIRSPIRE_ENGINE_CACHE"]),
                         os.environ["AIRSPIRE_ENGINE_KEY"])
        except Exception as error:
            print("Engine cache", "miss" if action == "restore" else "skipped", type(error).__name__)
            sys.exit(1)
        print("Engine cache", "hit" if action == "restore" else "stored")
    else:
        raise ValueError(action)
