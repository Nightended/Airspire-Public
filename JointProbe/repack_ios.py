"""Repack a verified public joint-probe artifact using a local native donor IPA."""

import argparse
from contextlib import ExitStack
from copy import copy
import hashlib
import json
from pathlib import Path, PurePosixPath
import plistlib
import re
import runpy
import shutil
import stat
import tempfile
from uuid import uuid4
import zipfile

from InterpreterProbe import verify_m24_ipa as ipa
from JointProbe import joint, native_lab


def require(condition, message):
    if not condition:
        raise ValueError(message)


def sha(data):
    return hashlib.sha256(data).hexdigest()


def verify_input(stream, expected, label):
    require(ipa.digest(stream) == expected, f"{label} SHA-256 mismatch")
    stream.seek(0)


def read_public(artifact, work):
    names = artifact.namelist()
    require(len(names) == len(set(names)), "duplicate public artifact member")
    expected = {}
    for line in artifact.read("SHA256SUMS").decode("ascii").splitlines():
        digest, name = line.split()
        require(name not in expected, "duplicate public checksum")
        expected[name] = digest
    require(set(expected) == {"AirspireLab.ipa", joint.NAME}, "unexpected public checksum list")
    for name, digest in expected.items():
        data = artifact.read(name)
        require(sha(data) == digest, f"{name} SHA-256 mismatch")
        (work / name).write_bytes(data)
    report = json.loads(artifact.read("verify-report.json"))
    joint_report = json.loads(artifact.read("joint-report.json"))
    commit = report["commit"]
    label = joint_report["label"]
    match = re.fullmatch(r"M[0-9]+(?:\.[0-9]+)* \| Build ([1-9][0-9]{0,3}\.[1-9][0-9]?) \| ([0-9a-f]{8})", label)
    require(re.fullmatch(r"[0-9a-f]{40}", commit) and match and match[2] == commit[:8], "public build identity mismatch")
    require(report["ipa_sha256"] == expected["AirspireLab.ipa"] and joint_report["lab_sha256"].lower() == expected[joint.NAME],
            "public reports do not describe the supplied files")
    (work / "joint-report.json").write_bytes(artifact.read("joint-report.json"))
    runpy.run_path(str(joint.ROOT / ".github/verify-public-probe.py"))["verify"](work)
    return report, joint_report, (match[1], label)


def local_lan_info(raw):
    info = plistlib.loads(raw)
    require(info.get("CFBundleIdentifier") == joint.MOD_LAB_BUNDLE, "LAN test requires Mod Lab")
    require("NSAppTransportSecurity" not in info, "unexpected existing transport policy")
    # Discovery can return HTTP/IP endpoints outside the seed list. This is
    # app-wide and only enabled explicitly on an unsigned local test copy.
    info["NSAppTransportSecurity"] = {"NSAllowsArbitraryLoads": True}
    return plistlib.dumps(info, sort_keys=False)


def write_ipa(source, candidate, app, additions, frameworks, lan_test=False):
    original = source.namelist()
    require(len(original) == len(set(original)), "duplicate public IPA member")
    require(not set(original).intersection(app + name for name in additions), "native plugin already present")
    with zipfile.ZipFile(candidate, "x", compression=zipfile.ZIP_STORED, allowZip64=False) as merged:
        for member in source.infolist():
            data = source.read(member)
            if lan_test and member.filename == app + "Info.plist":
                data = local_lan_info(data)
            if member.filename == app + "iOS.pck":
                data = native_lab.early_fmod(data)
            merged.writestr(copy(member), data, compress_type=zipfile.ZIP_STORED)
        for name, data in sorted(additions.items()):
            member = zipfile.ZipInfo(app + name)
            member.create_system = 3
            member.external_attr = (stat.S_IFREG | (0o755 if name in frameworks else 0o644)) << 16
            merged.writestr(member, data)


def runtime_files(folder):
    # Only the two pinned runtime inputs. The optional external diagnostics stay separate.
    files = {}
    for name, size, digest in (
        ("AirspireDeps.zip", 4813952, "3cbd15185fffae90d464c9c6f1faad564869ac498c56b36978ac211d456b2cd4"),
        ("Airspire-Harmony.bin", 2331648, "26dd43c9ff06dc4f481c7389907d2ff140ee9f546845c001b356100de4099506"),
    ):
        path = folder / name
        require(path.stat().st_size == size, "wrong size: " + name)
        data = path.read_bytes()
        require(sha(data) == digest, "wrong SHA-256: " + name)
        files["AirspireRuntime/" + name] = data
    return files


def repack(artifact_path, donor_path, output, artifact_sha, donor_sha, expected_ipa_sha=None, *,
           lan_test=False, runtime_dir=None):
    output = output.parent.resolve(strict=True) / output.name
    require(not output.exists(), "output directory already exists")
    with (artifact_path.open("rb") as artifact_file, donor_path.open("rb") as donor_file,
          tempfile.TemporaryDirectory(dir=output.parent, prefix="airspire-repack-") as temporary,
          ExitStack() as cleanup):
        verify_input(artifact_file, artifact_sha, "public artifact")
        verify_input(donor_file, donor_sha, "local donor")
        work = Path(temporary)
        # A sibling staging directory inherits the destination's ACL on Windows.
        delivery = output.with_name(f".airspire-delivery-{uuid4().hex}")
        delivery.mkdir()
        cleanup.callback(shutil.rmtree, delivery, ignore_errors=True)
        with zipfile.ZipFile(artifact_file) as artifact, zipfile.ZipFile(donor_file) as donor:
            report, joint_report, identity = read_public(artifact, work)
            app = report["app"]
            require(app == "Payload/iOS.app/", "unexpected public bundle path")
            bundle = report["bundle_id"]
            targets = {joint.BUNDLE: "ipad", joint.UNIVERSAL_BUNDLE: "universal", joint.MOD_LAB_BUNDLE: "modlab"}
            require(bundle in targets, "unexpected public bundle identifier")
            target = targets[bundle]
            version, label = identity
            info_path = work / "Info.plist"
            candidate = delivery / "AirspireLab.ipa"
            # The existing sample pack comes from the locally pinned donor IPA.
            native_pack = donor.read(app + "Native.pck")
            native_lab.verify(donor, app, native_pack=native_pack)
            frameworks = {f"Frameworks/{name}.framework/{name}" for _, name, _ in native_lab.TARGETS.values()} | {joint.ASTC}
            additions = {name: donor.read(app + name) for name in ("Native.pck", "NativeNotices.txt", "AstcLicense.txt")}
            if runtime_dir is not None:
                require(target == "modlab", "bundled runtime requires Mod Lab")
                additions.update(runtime_files(runtime_dir))
                for name in artifact.namelist():
                    if re.fullmatch(r"licenses/[A-Za-z0-9_.-]+\.txt", name):
                        additions["AirspireNotices/" + name.split("/")[1]] = artifact.read(name)
            for binary in frameworks:
                additions[binary] = donor.read(app + binary)
                plist_name = str(PurePosixPath(binary).parent / "Info.plist")
                info = plistlib.loads(donor.read(app + plist_name))
                info["CFBundleVersion"] = version
                additions[plist_name] = plistlib.dumps(info)
            (work / "AirspireAstc").write_bytes(additions[joint.ASTC])
            (work / "AstcLicense.txt").write_bytes(additions["AstcLicense.txt"])

            with zipfile.ZipFile(work / joint.NAME) as samples:
                pair = samples.read(ipa.PAIR)
            require(sha(pair) == report["external_fixture_sha256"], "sample fixture checksum mismatch")
            fixture = work / "Generated" / "Right" / ipa.PAIR
            fixture.parent.mkdir(parents=True)
            fixture.write_bytes(pair)
            with zipfile.ZipFile(work / "AirspireLab.ipa") as source:
                raw = source.read(app + "Info.plist")
                info_path.write_bytes(local_lan_info(raw) if lan_test else raw)
                bindings = source.read(app + joint.SDK)
                require(sha(bindings) == joint_report["godotsharp_sha256"].lower() and bindings == donor.read(app + joint.SDK),
                        "public probe and native donor Godot bindings differ")
                (work / joint.SDK).write_bytes(bindings)
                (work / "MonoEntry").write_bytes(source.read(app + joint.AOT))
                write_ipa(source, candidate, app, additions, frameworks, lan_test)

            joint_check = joint.verify(work, candidate, build_identity=identity, native_pack=native_pack, device_family=target)
            device_check = ipa.inspect_ipa(candidate, info_path, fixture)
            require(device_check["pair_members_sha256"] == report["pair_members_sha256"], "sample assemblies changed")
            require(device_check["mach_o_signature_command"] == report["mach_o_signature_command"], "executable signing state changed")
            device_check["commit"] = report["commit"]
            result_sha = device_check["ipa_sha256"]
            require(expected_ipa_sha is None or result_sha == expected_ipa_sha, "repacked IPA differs from the expected baseline")
            shutil.copyfile(work / joint.NAME, delivery / joint.NAME)
            notices = delivery / "licenses"
            notices.mkdir()
            for name in ("Godot-LICENSE.txt", "Godot-COPYRIGHT.txt", "dotnet-LICENSE.txt", "dotnet-ThirdPartyNotices.txt", "MonoApi-LICENSE.txt"):
                (notices / name).write_bytes(artifact.read("licenses/" + name))
            for name in ("Airspire-Harmony-bridge-MIT.txt", "NotoSansCJK-OFL.txt"):
                if "licenses/" + name in artifact.namelist():
                    (notices / name).write_bytes(artifact.read("licenses/" + name))
            for name in ("NativeNotices.txt", "AstcLicense.txt"):
                (notices / name).write_bytes(additions[name])
            (delivery / "SHA256SUMS").write_text(f"{result_sha}  {candidate.name}\n{joint_check['lab_sha256'].lower()}  {joint.NAME}\n", encoding="ascii")
            (delivery / "local-verification.json").write_text(json.dumps({
                "bundled_runtime": {n: sha(b) for n, b in additions.items() if n.startswith("AirspireRuntime/")},
                "local_lan_test": lan_test,
                "public_artifact_sha256": artifact_sha,
                "public_ipa_sha256": report["ipa_sha256"],
                "donor_ipa_sha256": donor_sha,
                "framework_sha256": {name: sha(additions[name]) for name in sorted(frameworks)},
                "device_bundle": device_check,
                "joint_probe": joint_check,
            }, indent=2) + "\n", encoding="utf-8")
        require(not output.exists(), "output directory already exists")
        delivery.rename(output)
    return label, result_sha


def checksum(value):
    if not re.fullmatch(r"[0-9a-fA-F]{64}", value):
        raise argparse.ArgumentTypeError("expected a SHA-256 digest in hexadecimal")
    return value.lower()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("artifact", type=Path)
    parser.add_argument("donor", type=Path)
    parser.add_argument("output", type=Path, help="new local output directory")
    parser.add_argument("--artifact-sha256", required=True, type=checksum)
    parser.add_argument("--donor-sha256", required=True, type=checksum)
    parser.add_argument("--expected-ipa-sha256", type=checksum)
    parser.add_argument("--lan-test", action="store_true", help="Mod Lab only: allow HTTP app-wide on this local test copy")
    parser.add_argument("--runtime-dir", type=Path, help="local Mod Lab runtime inputs, excluding game and Mods")
    args = parser.parse_args()
    try:
        label, digest = repack(args.artifact, args.donor, args.output, args.artifact_sha256, args.donor_sha256, args.expected_ipa_sha256, lan_test=args.lan_test, runtime_dir=args.runtime_dir)
    except (OSError, ValueError, KeyError, plistlib.InvalidFileException, zipfile.BadZipFile) as exc:
        parser.exit(1, f"Repack failed: {exc}\n")
    print(label)
    print(f"{digest}  {args.output / 'AirspireLab.ipa'}")


if __name__ == "__main__":
    main()
