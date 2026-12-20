"""Run the menu checks against the user's verified Windows pack without an iOS build."""
import argparse
import hashlib
import io
from pathlib import Path
import struct
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]


def inventory(pack):
    with pack.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != "ece1c4fc499c23d9cec69daa54d91be70392bdb3508aaebdb4585e1a8b2d6b8c":
            raise ValueError("Expected the original Windows v0.115.0 pack")
        stream.seek(2161708968)
        index = io.BytesIO(stream.read())
        entries = {}

        def number():
            return struct.unpack("<I", index.read(4))[0]

        for _ in range(number()):
            path = index.read(number()).rstrip(b"\0").decode()
            offset, length = struct.unpack("<QQ", index.read(16))
            index.read(20)
            entries[path] = (112 + offset, length)

        def read(path, limit):
            offset, length = entries[path]
            stream.seek(offset)
            return stream.read(min(length, limit))

        desktop = [p for p in entries if p.endswith((".bptc.ctex", ".s3tc.ctex"))]
        atlases = [p for p in entries if p.startswith("images/atlases/") and p.endswith(".png.import")]
        total = 0
        for path in desktop:
            w, h = struct.unpack_from("<HH", read(path, 52), 40)
            total += w * h * 4
        print(f"Desktop textures {len(desktop)}, base RGBA equivalent {total/1048576:.1f} MiB (not resident)", flush=True)
        if len(desktop) != 1572 or len(atlases) != 14:
            raise ValueError("Texture inventory mismatch")
        return {p[:-7]: read(p, 16384) for p in entries if p.endswith(".png.import")}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("game", type=Path)
    args = parser.parse_args()
    game = args.game.resolve()
    pack = game / "SlayTheSpire2.pck"
    imports = inventory(pack)
    project = "JointProbe/Test.csproj"
    subprocess.run(["dotnet", "build", project, "--nologo"], cwd=ROOT, check=True)
    command = ["dotnet", "run", "--project", project, "--no-build", "--"]
    for check in (["--bridge-guard"], ["--jit-plan", game / "data_sts2_windows_x86_64/sts2.dll"],
                  ["--atlas-stage"], ["--menu-plan", pack]):
        output = subprocess.check_output(command + check, cwd=ROOT, text=True)
        print(output, end="")
        if check[0] == "--menu-plan":
            selected = set()
            for line in output.splitlines():
                if line.startswith("MAP "):
                    source, target = line[4:].split("|")
                    if target.encode() not in imports[source.removeprefix("res://")]:
                        raise ValueError("Texture import mismatch: " + source)
                    selected.add(source)
            if len(selected) != 291 or sum("/atlases/" in p for p in selected) != 12:
                raise ValueError("Incomplete texture map")
    subprocess.run([sys.executable, "-B", "-m", "unittest", "discover"], cwd=ROOT, check=True)


if __name__ == "__main__":
    main()
