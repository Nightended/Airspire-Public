"""Inspect an unsigned IPA for the original M2.4 pinned interpreter experiment."""
import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import plistlib
import re
import stat
import struct
import zipfile

FIXTURE = "AirspireSyntheticDependency.dll"
ENTRY = "AirspireSyntheticEntry.dll"
PAIR = "AirspirePair.zip"
IPA_CAP = 512 << 20
PLIST_CAP = 1 << 20
FIXTURE_CAP = 64 << 10
PRIVATE_NAMES = {"_codesignature", "coderesources", "sc_info"}
PRIVATE_SUFFIXES = (".mobileprovision", ".provisionprofile", ".xcent", ".entitlements",
                    ".p12", ".pfx", ".pem", ".key", ".cer", ".crt", ".der")


def digest(stream):
    h = hashlib.sha256()
    for block in iter(lambda: stream.read(1 << 20), b""):
        h.update(block)
    return h.hexdigest()


def read_plist(stream):
    data = stream.read(PLIST_CAP + 1)
    if len(data) > PLIST_CAP:
        raise ValueError("oversized Info.plist")
    parsed = plistlib.loads(data)
    if not isinstance(parsed, dict):
        raise ValueError("Info.plist must be a dictionary")
    return parsed


def source_id(path):
    with path.open("rb") as stream:
        value = read_plist(stream).get("CFBundleIdentifier")
    if not isinstance(value, str) or not re.fullmatch(r"[A-Za-z0-9-]+(?:[.][A-Za-z0-9-]+)+", value):
        raise ValueError("source Info.plist must contain a literal bundle identifier")
    return value


def fixture_proof(path):
    if path.name not in (FIXTURE, PAIR):
        raise ValueError("unexpected external fixture name")
    with path.open("rb") as stream:
        data = stream.read(FIXTURE_CAP + 1)
    if not 2 < len(data) <= FIXTURE_CAP:
        raise ValueError("expected a nonempty fixture within 64 KiB")
    blobs = {path.name: data}
    if path.name == PAIR:
        with zipfile.ZipFile(io.BytesIO(data)) as pair:
            if sorted(pair.namelist()) != sorted([ENTRY, FIXTURE]):
                raise ValueError("expected exactly the two named fixture assemblies")
            for member in pair.infolist():
                if (member.orig_filename != member.filename or member.compress_type != zipfile.ZIP_STORED
                        or member.flag_bits & 1 or not 2 < member.file_size <= FIXTURE_CAP):
                    raise ValueError("unexpected pair fixture format")
                blobs[member.filename] = pair.read(member)
        if blobs[ENTRY] == blobs[FIXTURE]:
            raise ValueError("duplicate fixture binary")
    if any(not blob.startswith(b"MZ") for name, blob in blobs.items() if name != PAIR):
        raise ValueError("expected PE fixture bytes")
    return {name: (len(blob), hashlib.sha256(blob).hexdigest()) for name, blob in blobs.items()}


def encoded_os(value):
    if not isinstance(value, str) or not re.fullmatch(r"[0-9]{1,4}[.][0-9]{1,3}(?:[.][0-9]{1,3})?", value):
        raise ValueError("invalid minimum OS version")
    parts = tuple(map(int, value.split(".")))
    major, minor, patch = (parts + (0,))[:3]
    if minor > 255 or patch > 255:
        raise ValueError("invalid minimum OS version")
    return major << 16 | minor << 8 | patch


def inspect_embedded_signature(stream, offset, size, commands_end):
    # Allow ad-hoc linker metadata, but not an identity-bearing CMS slot.
    if offset < commands_end or not 12 <= size <= 8 << 20:
        raise ValueError("invalid embedded Mach-O signature bounds")
    stream.seek(offset)
    blob = stream.read(size)
    if len(blob) != size:
        raise ValueError("truncated embedded Mach-O signature")
    magic, length, count = struct.unpack_from(">3I", blob)
    if magic != 0xFADE0CC0 or not 12 <= length <= size or count > min(2048, (length - 12) // 8):
        raise ValueError("invalid embedded Mach-O signature directory")
    index_end = 12 + count * 8
    for slot, sub in struct.iter_unpack(">II", blob[12:index_end]):
        if not index_end <= sub <= length - 8:
            raise ValueError("invalid embedded Mach-O signature slot")
        blob_magic, blob_len = struct.unpack_from(">II", blob, sub)
        if not 8 <= blob_len <= length - sub:
            raise ValueError("invalid embedded Mach-O signature slot size")
        if (slot == 0x10000 or blob_magic == 0xFADE0B01) and blob_len > 8:
            raise ValueError("unexpected CMS signature in bundle executable")

def inspect_executable(stream, expected_minimum):
    header = stream.read(32)
    if len(header) != 32:
        raise ValueError("short Mach-O header")
    magic, cpu, _, kind, cmd_count, command_bytes = struct.unpack_from("<6I", header)
    if (magic, cpu, kind) != (0xFEEDFACF, 0x0100000C, 2):
        raise ValueError("expected a thin arm64 Mach-O executable")
    if not 0 < cmd_count <= command_bytes // 8 <= 131072:
        raise ValueError("invalid Mach-O command table size")
    commands = stream.read(command_bytes)
    if len(commands) != command_bytes:
        raise ValueError("truncated Mach-O command table")
    offset, versions, signature_cmd = 0, [], None
    for _ in range(cmd_count):
        if offset + 8 > command_bytes:
            raise ValueError("truncated Mach-O command")
        tag, size = struct.unpack_from("<II", commands, offset)
        if size < 8 or size % 8 or offset + size > command_bytes:
            raise ValueError("invalid Mach-O command size")
        if tag == 0x32:  # LC_BUILD_VERSION (iOS device platform = 2)
            if size < 24:
                raise ValueError("short Mach-O build version")
            platform, version, _, tools = struct.unpack_from("<4I", commands, offset + 8)
            if platform != 2 or size != 24 + 8 * tools:
                raise ValueError("expected iOS device Mach-O build version, not simulator")
            versions.append(version)
        elif tag == 0x1D:  # LC_CODE_SIGNATURE: the arm64 linker can emit an ad-hoc blob.
            if size != 16 or signature_cmd is not None:
                raise ValueError("invalid Mach-O code-signature command")
            signature_cmd = struct.unpack_from("<2I", commands, offset + 8)
        offset += size
    if offset != command_bytes or versions != [expected_minimum]:
        raise ValueError("expected exactly one matching iOS Mach-O deployment target")
    if signature_cmd is not None:
        inspect_embedded_signature(stream, *signature_cmd, 32 + command_bytes)
    return signature_cmd is not None


def archive_members(z, proofs):
    entries = z.infolist()
    if not entries or len(entries) > 8192 or sum(e.file_size for e in entries) > IPA_CAP:
        raise ValueError("IPA exceeds configured entry or uncompressed-size limit")
    apps, files, directory_keys, path_keys = set(), set(), {}, set()
    maybe_fixture = []
    blocked_names = {n.casefold() for n in (FIXTURE, ENTRY, PAIR)}
    sizes = {size for size, _ in proofs.values()}
    digests = {sha for _, sha in proofs.values()}
    for entry in entries:
        name = entry.orig_filename
        parts = name.rstrip("/").split("/")
        if (entry.filename != name or "\\" in name or name.endswith("//")
                or any(not part or part in (".", "..") or part != part.rstrip(" .")
                       or ":" in part or any(ord(ch) < 32 or ord(ch) == 127 for ch in part) for part in parts)):
            raise ValueError("unsafe IPA path: " + repr(name))
        folded = [p.casefold() for p in parts]
        key = "/".join(folded)
        if key in path_keys:
            raise ValueError("duplicate IPA path: " + repr(name))
        path_keys.add(key)
        if folded[-1] in blocked_names:
            raise ValueError("external fixture filename is bundled")
        if any(p in PRIVATE_NAMES or p.endswith(PRIVATE_SUFFIXES) for p in folded):
            raise ValueError("unexpected signature or provisioning material: " + repr(name))
        if entry.flag_bits & 1:
            raise ValueError("encrypted IPA member")
        mode = stat.S_IFMT(entry.external_attr >> 16)
        if mode not in (0, stat.S_IFDIR if entry.is_dir() else stat.S_IFREG):
            raise ValueError("unsupported IPA file type: " + repr(name))
        if parts[0] != "Payload" or (len(parts) == 1 and not entry.is_dir()):
            raise ValueError("expected a Payload/ app bundle only")
        if len(parts) > 1:
            if not parts[1].endswith(".app") or (len(parts) == 2 and not entry.is_dir()):
                raise ValueError("expected exactly one Payload/*.app bundle")
            apps.add("/".join(parts[:2]) + "/")
        n_parents = len(parts) if entry.is_dir() else len(parts) - 1
        for n in range(1, n_parents + 1):
            directory = "/".join(parts[:n])
            dkey = "/".join(folded[:n])
            if directory_keys.setdefault(dkey, directory) != directory:
                raise ValueError("inconsistent IPA directory casing: " + repr(directory))
        if not entry.is_dir():
            files.add(name)
            if entry.file_size in sizes:
                maybe_fixture.append(entry)
    if len(apps) != 1:
        raise ValueError("expected exactly one Payload/*.app bundle")
    if any(path.casefold() in directory_keys for path in files):
        raise ValueError("IPA file/directory collision")
    for entry in maybe_fixture:
        with z.open(entry) as stream:
            if digest(stream) in digests:
                raise ValueError("exact external fixture bytes are bundled under another name")
    if z.testzip() is not None:
        raise ValueError("corrupted IPA (entry CRC mismatch)")
    return apps.pop(), files


def inspect_ipa(path, info_plist, fixture, minimum_os="16.0", linked_netstandard_sha256=None):
    bundle = source_id(info_plist)
    proofs = fixture_proof(fixture)
    fixture_sha = proofs[fixture.name][1]
    expected_minimum = encoded_os(minimum_os)
    with zipfile.ZipFile(path) as z:
        app, files = archive_members(z, proofs)
        with z.open(app + "Info.plist") as stream:
            info = read_plist(stream)
        if info.get("CFBundleIdentifier") != bundle or info.get("CFBundlePackageType") != "APPL":
            raise ValueError("unexpected app bundle identifier or package type")
        if encoded_os(info.get("MinimumOSVersion")) != expected_minimum:
            raise ValueError("unexpected Info.plist deployment target")
        family = info.get("UIDeviceFamily")
        if not isinstance(family, list) or 2 not in family:
            raise ValueError("device family is missing or excludes iPad")
        executable = info.get("CFBundleExecutable")
        if not isinstance(executable, str) or "/" in executable or app + executable not in files:
            raise ValueError("missing or invalid bundle executable")
        with z.open(app + executable) as stream:
            linker_blob = inspect_executable(stream, expected_minimum)
        if fixture.name == PAIR:
            host = app + "iOS.dll"
            if host not in files or z.getinfo(host).file_size > 16 << 20:
                raise ValueError("missing or oversized managed host")
            if fixture_sha.upper().encode("utf-16-le") not in z.read(host):
                raise ValueError("host does not pin this pair fixture")
        if linked_netstandard_sha256 is not None:
            if not re.fullmatch(r"[0-9a-fA-F]{64}", linked_netstandard_sha256):
                raise ValueError("invalid linked netstandard SHA-256")
            candidates = [n for n in files if n.rsplit("/", 1)[-1].lower() == "netstandard.dll"]
            if len(candidates) != 1:
                raise ValueError("packaged netstandard unproven (missing, opaque, or ambiguous); no handoff")
            with z.open(candidates[0]) as stream:
                if digest(stream) != linked_netstandard_sha256.lower():
                    raise ValueError("packaged netstandard does not match exact linked output; no handoff")
    with path.open("rb") as stream:
        ipa_sha = digest(stream)
    report = dict(bundle_id=bundle, app=app, executable=executable, architecture="arm64",
                platform="iOS device", device_family=family, minimum_os=minimum_os, ipa_sha256=ipa_sha,
                external_fixture_sha256=fixture_sha, exact_or_named_fixture_in_bundle=False,
                linked_netstandard_bytes_verified_in_ipa=(True if linked_netstandard_sha256 else None),
                bundle_signature_material_present=False, mach_o_signature_command=linker_blob,
                on_device_runtime_verified=False, commit=os.getenv("GITHUB_SHA", "local"))
    if fixture.name == PAIR:
        report["pair_members_sha256"] = {name: proofs[name][1] for name in (ENTRY, FIXTURE)}
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("ipa", type=Path)
    parser.add_argument("--info-plist", type=Path, required=True, help="original iOS source Info.plist")
    parser.add_argument("--fixture", type=Path, required=True, help="original generated Right fixture")
    parser.add_argument("--linked-netstandard-sha256")
    parser.add_argument("--minimum-os", default="16.0")
    parser.add_argument("--report", type=Path, help="write new JSON report; never overwrite")
    args = parser.parse_args()
    try:
        report = inspect_ipa(args.ipa, args.info_plist, args.fixture, args.minimum_os, args.linked_netstandard_sha256)
        result = json.dumps(report, indent=2, sort_keys=True)
        if args.report:
            with args.report.open("x", encoding="utf-8") as stream:
                stream.write(result + "\n")
        print(result)
    except (ValueError, TypeError, KeyError, OSError, RuntimeError, zipfile.BadZipFile) as exc:
        parser.exit(1, f"M2.4 IPA validation failed: {exc}\n")


if __name__ == "__main__":
    main()
