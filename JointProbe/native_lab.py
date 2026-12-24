"""Stage synthetic plugins. Optional --pack checks an external local PCK on Windows only."""
import hashlib
import json
import os
from pathlib import Path
import plistlib
import shutil
import struct
import subprocess
import sys
import tempfile
import zipfile

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT.parent))
from JointProbe import joint, native_preflight as pre, native_samples

TARGETS = {"spine": ("spine", "AirspireSpine", "libspine_godot"),
           "fmod": ("wrapper", "AirspireFmod", "libGodotFmod")}


def extension_file(key, platform):
    role, name, dll = TARGETS[key]
    symbol = pre.ROLES[key][role][1:]
    target = name + ".framework" if platform == "ios" else dll + ".windows.template_release.x86_64.dll"
    return (f'[configuration]\nentry_symbol="{symbol}"\ncompatibility_minimum="4.5"\n'
            f'[libraries]\n{platform}="res://{target}"\n').encode()


def plugin_files(platform):
    files = {"samples/" + name: data for name, data in native_samples.make_samples().items()}
    files.update({key + ".gdextension": extension_file(key, platform) for key in TARGETS})
    return files


def pack(platform):
    return joint.pack_files(plugin_files(platform))


def unpack_host(data):
    # Reject encrypted, embedded, sparse or non-4.5.1 exports instead of losing flags.
    magic, ver, major, minor, patch, flags, base, index = struct.unpack_from("<4s5I2Q", data)
    pre.require((magic, ver, major, minor, patch, flags) == (b"GDPC", 3, 4, 5, 1, 2), "host pack version")
    pre.require(112 <= base <= index <= len(data)-4, "host pack bounds")
    count, = struct.unpack_from("<I", data, index)
    pre.require(0 < count < 4096, "host pack directory")
    pos = index + 4
    files = {}
    for _ in range(count):
        length, = struct.unpack_from("<I", data, pos)
        pos += 4
        pre.require(0 < length <= 4096 and pos+length+36 <= len(data), "host path")
        name = data[pos:pos+length].rstrip(b"\0").decode("utf8")
        pos += length
        offset, size, digest, flags = struct.unpack_from("<QQ16sI", data, pos)
        pos += 36
        pre.require(not flags and name and name not in files and base+offset+size <= index, "host entry")
        payload = data[base+offset:base+offset+size]
        pre.require(hashlib.md5(payload).digest() == digest, "host pack checksum")
        files[name] = payload
    pre.require(pos == len(data) and "project.binary" in files, "host directory mismatch")
    return files


def early_fmod(data):
    # GDScript resolves native class names when the language starts. A later
    # successful extension load alone leaves FmodBus unknown to compiled scripts.
    files = unpack_host(data)
    additions = {".godot/extension_list.cfg": b"res://fmod.gdextension\n",
                 "fmod.gdextension": extension_file("fmod", "ios")}
    pre.require(not files.keys() & additions.keys(), "extension path conflict")
    files.update(additions)
    result = joint.pack_files(dict(sorted(files.items())))
    pre.require(unpack_host(result) == files, "extension staging mismatch")
    return result


def desktop(folder, check_pack=False, gpu=False):
    exe = folder / "desktop/Godot_v4.5.1-stable_win64.exe"
    pre.verify(exe, "a829242096d640007de9fa93ea923d0f666d13d6a3b472a0231c820be6dc7627")
    with tempfile.TemporaryDirectory(dir=folder) as temp:
        root = Path(temp)
        for key, (_, _, dll) in TARGETS.items():
            prefix = "bin/windows/" if key == "spine" else "fmod/libs/windows/"
            names = [dll + ".windows.template_release.x86_64.dll"]
            if key == "fmod":
                names.extend(["fmod.dll", "fmodstudio.dll"])
            with zipfile.ZipFile(pre.acquire(folder, key, False)) as z:
                for name in names:
                    (root / name).write_bytes(z.read(prefix + name))
        for script in ("NativeLab.gd", "NativeTest.gd", "PackCheck.gd", "AssetLab.gd", "HostCheck.gd"):
            shutil.copyfile(ROOT / script, root / script)
        (root / "Native.pck").write_bytes(pack("windows"))
        (root / "project.godot").write_text('config_version=5\n[application]\nconfig/name="Airspire Native Lab"\n')
        env = dict(os.environ, APPDATA=temp, LOCALAPPDATA=temp)
        env.pop("AIRSPIRE_TEST_PACK", None)
        if check_pack:
            pack_path = folder.parent / "Game/SlayTheSpire2.pck"
            with pack_path.open("rb") as stream:
                digest = hashlib.sha256()
                for block in iter(lambda: stream.read(1 << 20), b""):
                    digest.update(block)
                pre.require(digest.hexdigest() ==
                            "ece1c4fc499c23d9cec69daa54d91be70392bdb3508aaebdb4585e1a8b2d6b8c",
                            "unexpected Windows pack")
            env["AIRSPIRE_TEST_PACK"] = str(pack_path)
        env["AIRSPIRE_TEST_GPU"] = "1" if gpu else "0"
        display = ["--rendering-method", "mobile", "--resolution", "240x160"] if gpu else ["--headless"]
        p = subprocess.run([exe, *display, "--quit-after", "6000", "--log-file", folder / "desktop-godot.log", "--path", root, "--script", "res://NativeTest.gd"],
                           cwd=root, env=env, timeout=60, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        (folder / "desktop-native.log").write_bytes(p.stdout)
        print(p.stdout.decode("utf8", "replace"))
        if check_pack:
            pre.require(b"PACK MOUNT OK   READ 6/6   JSON 2/2" in p.stdout and
                        b"CPU   S3TC OK   BPTC OK" in p.stdout, "pack check did not pass")
            pre.require(b"Run All PASS" in p.stdout and p.stdout.count(b"release refs 0 banks 0") == 10,
                        "real resource checks failed")
        if gpu:
            pre.require(b"GPU   S3TC OK   BPTC OK" in p.stdout, "GPU check did not pass")
        pre.require(p.returncode == 0 and b"HOST PASS" in p.stdout and b"NATIVE PASS" in p.stdout and b"SCRIPT ERROR" not in p.stdout,
                    "desktop probe failed")


def check_symbols(key, symbols):
    # Mach-O prefixes externals with one underscore. dlsym uses the C spelling.
    expected = []
    if key == "fmod":
        lines = (ROOT / "FmodSymbols.inc").read_text("ascii").splitlines()
        expected = ["_" + json.loads(line.removesuffix(",")) for line in lines]
        pre.require("_load_all_fmod_plugins" in expected, "missing FMOD callback")
    pre.require(symbols == expected, f"{key} dynamic symbol mismatch")


def validate(name, data, key):
    role = TARGETS[key][0]
    info = pre.inspect_binary(data, pre.ROLES[key][role])
    pre.require(info["install_names"] == [f"@rpath/{name}.framework/{name}"], "wrong install name")
    pre.require(all(d.startswith("/usr/lib/") for d in info["dependencies"]), "unexpected dependency")
    pre.require(info["formats"] == ["dylib"] and info["arm64_ios_objects"] == 1, "expected one dylib")
    check_symbols(key, info["dynamic_lookup"])
    return info


def embed(folder, app, meta):
    for key, (role, name, _) in TARGETS.items():
        archive = pre.acquire(folder, key, False)
        record = pre.inspect_archive(archive, key)[role]
        dest = app / "Frameworks" / (name + ".framework")
        dest.mkdir()
        binary = dest / name
        with zipfile.ZipFile(archive) as z:
            binary.write_bytes(z.read(record["member"]))
        binary.chmod(0o755)
        if subprocess.run(["codesign", "-d", binary], stderr=subprocess.DEVNULL).returncode == 0:
            subprocess.run(["codesign", "--remove-signature", binary], check=True)
        subprocess.run(["xcrun", "install_name_tool", "-id", f"@rpath/{name}.framework/{name}", binary], check=True)
        validate(name, binary.read_bytes(), key)
        info = dict(meta, CFBundleName=name, CFBundleExecutable=name, CFBundleIdentifier=joint.BUNDLE + "." + key)
        (dest / "Info.plist").write_bytes(plistlib.dumps(info))
    main = app / "iOS.pck"
    main.write_bytes(early_fmod(main.read_bytes()))
    (app / "Native.pck").write_bytes(pack("ios"))
    shutil.copyfile(ROOT / "NativeNotices.txt", app / "NativeNotices.txt")


def verify(z, base, *, native_pack=None):
    host = unpack_host(z.read(base + "iOS.pck"))
    pre.require(host.get(".godot/extension_list.cfg") == b"res://fmod.gdextension\n" and
                host.get("fmod.gdextension") == extension_file("fmod", "ios"), "missing early FMOD")
    expected_pack = pack("ios") if native_pack is None else native_pack
    pre.require(z.read(base + "Native.pck") == expected_pack, "wrong synthetic pack")
    pre.require(z.read(base + "NativeNotices.txt") == (ROOT / "NativeNotices.txt").read_bytes(), "wrong notices")
    result = {}
    for key, (_, name, _) in TARGETS.items():
        root = base + f"Frameworks/{name}.framework/"
        info = plistlib.loads(z.read(root + "Info.plist"))
        pre.require(info["CFBundleExecutable"] == name and info["CFBundleIdentifier"] == joint.BUNDLE + "." + key,
                    "wrong framework identity")
        result[key] = validate(name, z.read(root + name), key)
    return result


if __name__ == "__main__":
    gpu = "--gpu" in sys.argv[1:]
    desktop(ROOT.parents[1] / "private/native", gpu or "--pack" in sys.argv[1:], gpu)
