"""Generate an unambiguous diagnostic identity for the staged synthetic iOS host."""
import json
import os
from pathlib import Path
import plistlib
import re
import sys


def choose(environ):
    if environ.get("GITHUB_ACTIONS") != "true":
        return "1.0", "M2.4 | LOCAL (not a CI artifact)"
    run = environ.get("GITHUB_RUN_NUMBER", "")
    attempt = environ.get("GITHUB_RUN_ATTEMPT", "")
    sha = environ.get("GITHUB_SHA", "")
    if not (re.fullmatch(r"[1-9][0-9]{0,3}", run)
            and re.fullmatch(r"[1-9][0-9]?", attempt)
            and re.fullmatch(r"[0-9a-f]{40}", sha)):
        raise ValueError("invalid GitHub build identity; cannot label candidate")
    return f"{run}.{attempt}", f"M2.4 | Build {run}.{attempt} | {sha[:8]}"


def prepare(source, environ):
    version, label = choose(environ)
    plist = source / "Info.plist"
    code = source / "BuildIdentity.g.cs"
    info = plistlib.loads(plist.read_bytes())
    if info.get("CFBundleIdentifier") != "local.airspire.pinned-probe":
        raise ValueError("unexpected staged app identifier")
    info["CFBundleVersion"] = version
    with code.open("x", encoding="ascii") as stream:
        stream.write("internal static class BuildIdentity { internal const string Label = "
                     + json.dumps(label, ensure_ascii=True) + "; }\n")
    plist.write_bytes(plistlib.dumps(info, fmt=plistlib.FMT_XML, sort_keys=False))
    return version


if __name__ == "__main__":
    if len(sys.argv) != 2:
        raise SystemExit("usage: generate-build-identity.py STAGED_IOS_DIRECTORY")
    try:
        print(prepare(Path(sys.argv[1]), os.environ))
    except (OSError, ValueError, plistlib.InvalidFileException) as exc:
        raise SystemExit(f"Build identity preparation failed: {exc}")
