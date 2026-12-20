"""Validate an unsigned ManagedProbe IPA without extracting or executing it."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import plistlib
import re
import stat
import struct
import zipfile

NAME = "CSharpProbe"
APP = "Payload/" + NAME + ".app/"
BUNDLE = "app.airspire.csharpprobe"
MIN_VERSION = "16.0"
VERSION = "4.5.1"
ARCH = 0x0100000C
AOT_NAME = "AirspireManagedProbe"
AOT_FRAMEWORK = "Frameworks/" + AOT_NAME + ".framework/"
AOT_DYLIB = "Frameworks/" + AOT_NAME + ".dylib"
REQ = dict(CFBundleIdentifier=BUNDLE, CFBundleExecutable=NAME,
           CFBundlePackageType="APPL", UIDeviceFamily=[2], MinimumOSVersion=MIN_VERSION)
LOAD_DYLIB = {0xC, 0x80000018, 0x8000001F, 0x20, 0x80000023}


def inspect_executable(stream, kind=2):
    header = stream.read(32)
    if len(header) != 32:
        raise ValueError("Short Mach-O header")
    magic, cpu, _, actual_kind, count, size = struct.unpack_from("<6I", header)
    if (magic, cpu, actual_kind) != (0xFEEDFACF, ARCH, kind) or not 0 < count <= size // 8 <= 131072:
        raise ValueError("Expected a thin arm64 Mach-O")
    commands = stream.read(size)
    if len(commands) != size:
        raise ValueError("Short Mach-O commands")
    offset, minimum, deps, rpaths = 0, [], [], []
    for _ in range(count):
        if offset + 8 > size:
            raise ValueError("Truncated Mach-O command")
        tag, length = struct.unpack_from("<II", commands, offset)
        if length < 8 or length % 8 or offset + length > size:
            raise ValueError("Invalid Mach-O command length")
        if tag == 0x32:
            if length < 24:
                raise ValueError("Short build version")
            platform, version, _, tools = struct.unpack_from("<4I", commands, offset + 8)
            if platform != 2 or length != 24 + 8 * tools:
                raise ValueError("Expected iOS device build version")
            minimum.append(version)
        elif tag in LOAD_DYLIB or tag == 0x8000001C:
            fixed = 24 if tag in LOAD_DYLIB else 12
            if length < fixed:
                raise ValueError("Short Mach-O string command")
            start, = struct.unpack_from("<I", commands, offset + 8)
            value, terminator, _ = commands[offset + start:offset + length].partition(b"\0")
            if not fixed <= start < length or not value or not terminator:
                raise ValueError("Malformed Mach-O path")
            (deps if tag in LOAD_DYLIB else rpaths).append(value.decode("utf-8"))
        offset += length
    if offset != size or len(minimum) != 1 or minimum[0] < 9 << 16:
        raise ValueError("Expected exactly one plausible iOS device build version")
    return minimum[0], deps, rpaths


def bundle_path(origin, value):
    if not value or "\\" in value or any(c in value for c in "\r\n"):
        raise ValueError("Invalid linked path " + repr(value))
    parts = origin.rstrip("/").split("/")
    for part in value.split("/"):
        if part == ".":
            continue
        if part == "..":
            if len(parts) <= 2:
                raise ValueError("Linked path leaves app bundle")
            parts.pop()
        elif part and not part.startswith("@"):
            parts.append(part)
        else:
            raise ValueError("Invalid linked path " + repr(value))
    return "/".join(parts)


def executable_rpath(value, loader, *, allow_bare=False):
    if allow_bare:
        if value == "@executable_path":
            return APP.rstrip("/")
        if value == "@loader_path":
            return loader.rstrip("/")
    for token, origin in (("@executable_path/", APP), ("@loader_path/", loader)):
        if value.startswith(token):
            return bundle_path(origin, value[len(token):])
    raise ValueError("Unsupported linked path " + repr(value))

def check_links(z, present, path, cap, evidence, inherited=(), visited=None):
    if visited is None:
        visited = set()
    if path in visited:
        return
    visited.add(path)
    with z.open(path) as stream:
        version, deps, rpaths = inspect_executable(stream, 2 if path == APP + NAME else 6)
    if (path == APP + NAME and version != cap) or version > cap:
        raise ValueError("Unexpected deployment target for " + path)
    loader = path.rsplit("/", 1)[0]

    def expand(value):
        return executable_rpath(value, loader)

    roots = tuple(executable_rpath(value, loader, allow_bare=True) for value in rpaths) + inherited
    packaged = []
    for dep in deps:
        if dep.startswith(("/System/Library/", "/usr/lib/")) and not any(part in (".", "..") for part in dep.split("/")):
            continue
        candidates = ([bundle_path(root, dep[len("@rpath/"):]) for root in roots]
                      if dep.startswith("@rpath/") else [expand(dep)])
        match = next((item for item in candidates if item in present), None)
        if match is None:
            raise ValueError("Missing packaged dependency " + dep + " (from " + path + ")")
        packaged.append(match[len(APP):])
        check_links(z, present, match, cap, evidence, roots, visited)
    evidence[path[len(APP):]] = dict(rpaths=rpaths, packaged_dependencies=packaged)


def packaged_aot(z, present):
    framework = APP + AOT_FRAMEWORK
    plist_name = framework + "Info.plist"
    legacy = APP + AOT_DYLIB
    has_framework = any(name.startswith(framework) for name in present)
    if has_framework == (legacy in present):
        raise ValueError("Expected exactly one packaged managed AOT framework or dylib")
    if not has_framework:
        return legacy

    if plist_name not in present or z.getinfo(plist_name).file_size > 1 << 20:
        raise ValueError("Missing or oversized managed AOT framework Info.plist")
    metadata = plistlib.loads(z.read(plist_name))
    if not isinstance(metadata, dict) or metadata.get("CFBundleExecutable") != AOT_NAME:
        raise ValueError("Unexpected managed AOT framework CFBundleExecutable")
    if metadata.get("CFBundlePackageType", "FMWK") != "FMWK":
        raise ValueError("Unexpected managed AOT framework CFBundlePackageType")
    binary = framework + metadata["CFBundleExecutable"]
    if binary not in present:
        raise ValueError("Missing managed AOT framework executable")
    return binary


def inspect_ipa(path, godot_version=VERSION):
    version = tuple(map(int, godot_version.split(".")))
    if len(version) != 3:
        raise ValueError("Expected a MAJOR.MINOR.PATCH Godot version")
    with zipfile.ZipFile(path) as z:
        entries = z.infolist()
        if len(entries) > 4096 or sum(e.file_size for e in entries) > 512 << 20:
            raise ValueError("Unexpected IPA size")
        if len({e.filename.rstrip("/").casefold() for e in entries}) != len(entries):
            raise ValueError("Duplicate entries")
        for entry in entries:
            name = entry.filename
            if ((name != "Payload/" and not name.startswith(APP)) or "\\" in name
                    or any(part in ("", ".", "..") or ":" in part
                           for part in name.rstrip("/").split("/"))):
                raise ValueError("Unexpected IPA path")
            if stat.S_ISLNK(entry.external_attr >> 16) or name.lower().endswith(
                (".mobileprovision", ".p12", ".pfx", ".pem", ".key")
            ):
                raise ValueError("Unexpected linked or private file")
        present = {entry.filename for entry in entries if not entry.is_dir()}
        if z.testzip() is not None:
            raise ValueError("Corrupt IPA")
        if z.getinfo(APP + "Info.plist").file_size > 1 << 20:
            raise ValueError("Oversized plist")
        info = plistlib.loads(z.read(APP + "Info.plist"))
        if not isinstance(info, dict):
            raise ValueError("Expected dictionary plist")
        for key, value in REQ.items():
            if info.get(key) != value:
                raise ValueError("Unexpected " + key)
        with z.open(APP + NAME + ".pck") as stream:
            if stream.read(20) != struct.pack("<4s4I", b"GDPC", 3, *version):
                raise ValueError("Expected Godot " + godot_version + " PCK")
        aot = packaged_aot(z, present)
        evidence = {}
        check_links(z, present, APP + NAME, 16 << 16, evidence)
        aot_relative = aot[len(APP):]
        aot_linked = aot_relative in evidence
        if not aot_linked:
            # A runtime-loaded AOT library need not occur in the app's Mach-O graph.
            # Check its own Mach-O and dependencies independently.
            main_roots = tuple(executable_rpath(value, APP, allow_bare=True)
                               for value in evidence[NAME]["rpaths"])
            check_links(z, present, aot, 16 << 16, evidence, inherited=main_roots)
        return dict(REQ, architecture="arm64", platform="iOS device", godot=godot_version,
                    pck=NAME + ".pck", mach_o=evidence, managed_aot_path=aot_relative,
                    managed_aot_linked=aot_linked, managed_runtime_verified=False)


def fingerprint(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("ipa", type=Path)
    parser.add_argument("--report", type=Path)
    parser.add_argument("--godot-version", default=VERSION)
    args = parser.parse_args()
    try:
        if not re.fullmatch("[0-9]{1,4}(?:[.][0-9]{1,4}){2}", args.godot_version):
            raise ValueError("Invalid Godot version")
        report = dict(inspect_ipa(args.ipa, args.godot_version), sha256=fingerprint(args.ipa),
                      commit=os.getenv("GITHUB_SHA", "local"), run=os.getenv("GITHUB_RUN_ID", "local"))
        result = json.dumps(report, sort_keys=True, indent=2)
        if args.report:
            with args.report.open("x", encoding="utf-8") as out:
                out.write(result + "\n")
        print(result)
    except (KeyError, OSError, ValueError, zipfile.BadZipFile) as exc:
        parser.exit(1, f"ManagedProbe validation failed: {exc}\n")


if __name__ == "__main__":
    main()
