"""Read an unsigned probe IPA without extracting or running its contents."""
import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import plistlib
import stat
import struct
import zipfile

APP = "Payload/TouchProbe.app/"
BUNDLE = "app.airspire.touchprobe"


def inspect_executable(stream):
    header = stream.read(32)
    if len(header) != 32:
        raise ValueError("Short Mach-O header")
    magic, arch, _, kind, count, size = struct.unpack_from("<6I", header)
    if (magic, arch, kind) != (0xfeedfacf, 0x0100000c, 2) or not 0 < count <= size // 8 <= 131072:
        raise ValueError("Expected an arm64 executable")
    commands = stream.read(size)
    offset = 0
    minimum = []
    for _ in range(count):
        if offset + 8 > len(commands):
            raise ValueError("Short command")
        tag, length = struct.unpack_from("<II", commands, offset)
        if length < 8 or offset + length > len(commands):
            raise ValueError("Invalid command length")
        if tag == 50:
            if length < 24:
                raise ValueError("Short build version")
            platform, version = struct.unpack_from("<II", commands, offset + 8)
            if platform != 2:
                raise ValueError("Expected iOS device")
            minimum.append(version)
        offset += length
    if offset != size or minimum != [16 << 16]:
        raise ValueError("Expected iOS 16 deployment target")


def inspect_ipa(path):
    with zipfile.ZipFile(path) as z:
        entries = z.infolist()
        if len(entries) > 2048 or sum(e.file_size for e in entries) > 384 << 20:
            raise ValueError("Unexpected size")
        if len({e.filename.casefold() for e in entries}) != len(entries):
            raise ValueError("Duplicate entries")
        for e in entries:
            name = e.filename
            if (name != "Payload/" and not name.startswith(APP)) or "\\" in name or ".." in PurePosixPath(name).parts:
                raise ValueError("Unexpected path")
            if stat.S_ISLNK(e.external_attr >> 16) or name.lower().endswith((".mobileprovision", ".dll", ".p12", ".pem", ".key")):
                raise ValueError("Unexpected linked or private file")
        if z.testzip() is not None:
            raise ValueError("Corrupt IPA")
        if z.getinfo(APP + "Info.plist").file_size > 1 << 20:
            raise ValueError("Oversized plist")
        info = plistlib.loads(z.read(APP + "Info.plist"))
        required = dict(CFBundleIdentifier=BUNDLE, CFBundleExecutable="TouchProbe",
                        CFBundlePackageType="APPL", UIDeviceFamily=[2], MinimumOSVersion="16.0")
        for key, value in required.items():
            if info.get(key) != value:
                raise ValueError("Unexpected " + key)
        with z.open(APP + "TouchProbe") as stream:
            inspect_executable(stream)
        with z.open(APP + "TouchProbe.pck") as stream:
            if stream.read(20) != struct.pack("<4s4I", b"GDPC", 3, 4, 5, 1):
                raise ValueError("Expected Godot 4.5.1 PCK")
        return required


def fingerprint(path):
    digest = hashlib.sha256()
    with path.open("rb") as source:
        for block in iter(lambda: source.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("ipa", type=Path)
    parser.add_argument("--report", type=Path)
    args = parser.parse_args()
    report = dict(inspect_ipa(args.ipa), sha256=fingerprint(args.ipa),
                  commit=os.getenv("GITHUB_SHA", "local"), run=os.getenv("GITHUB_RUN_ID", "local"))
    result = json.dumps(report, sort_keys=True, indent=2)
    print(result)
    if args.report:
        with args.report.open("x", encoding="utf-8") as out:
            out.write(result + "\n")
