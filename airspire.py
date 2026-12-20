"""Create a local, path-free inventory. No networking, game execution or account APIs."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import stat
import struct
import sys

ITEMS = ("release_info.json", "SlayTheSpire2.pck", "data_sts2_windows_x86_64/sts2.dll")
LIMITS = (65536, 32 << 30, 256 << 20)
BLOCK = 1 << 20


def regular(root, name):
    item = root
    for part in name.split("/"):
        item /= part
        info = item.lstat()
        if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & 1024:
            raise ValueError(f"Linked files and junctions are not accepted: {name}")
    if not stat.S_ISREG(info.st_mode):
        raise ValueError(f"Expected a file: {name}")
    return item


def inventory(root):
    root = Path(root).resolve(strict=True)
    rows = []
    for name, limit in zip(ITEMS, LIMITS):
        path = regular(root, name)
        start = path.stat()
        if not 0 < start.st_size <= limit:
            raise ValueError(f"Unexpected size: {name}")
        with path.open("rb") as f:
            head = f.read(20)
            if name == ITEMS[0]:
                f.seek(0)
                data = json.loads(f.read(limit + 1))
                version = data.get("version") if isinstance(data, dict) else None
                if not isinstance(version, str) or not re.fullmatch(r"v?[0-9]+(?:\.[0-9]+){2}", version) or len(version) > 32:
                    raise ValueError("Invalid release version")
            elif name == ITEMS[1]:
                if len(head) < 20 or head[:4] != b"GDPC" or struct.unpack_from("<II", head, 4) != (3, 4):
                    raise ValueError("Expected a standalone Godot 4 PCK v3")
            elif not head.startswith(b"MZ"):
                raise ValueError("Invalid DLL header")
            digest = hashlib.sha256()
            f.seek(0)
            total = 0
            while block := f.read(BLOCK):
                digest.update(block)
                total += len(block)
                if total > start.st_size:
                    raise ValueError("Game files changed during scan")
        end = path.stat()
        if total != start.st_size or (start.st_ino, start.st_size, start.st_mtime_ns) != (end.st_ino, end.st_size, end.st_mtime_ns):
            raise ValueError(f"File changed during scan: {name}")
        rows.append(dict(name=name, bytes=total, sha256=digest.hexdigest()))
    return dict(schema=1, version=version, files=rows)


def save(root, dest):
    document = inventory(root)
    dest = Path(dest)
    if dest.suffix.lower() != ".json":
        raise ValueError("Output must be a new .json file")
    if dest.resolve().is_relative_to(Path(root).resolve()):
        raise ValueError("Choose a destination outside the game folder")
    with dest.open("x", encoding="utf-8", newline="\n") as f:
        json.dump(document, f, indent=2)
        f.write("\n")
    return document


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("game", type=Path, help="Local Steam Windows installation folder")
    parser.add_argument("output", type=Path, help="New local inventory .json outside the game")
    options = parser.parse_args()
    try:
        doc = save(options.game, options.output)
    except (ValueError, OSError) as error:
        print(f"Scan failed: {error}", file=sys.stderr)
        return 1
    print("Inventory ready:", doc["version"], len(doc["files"]), "files.",
          "No game content copied. No ownership or runtime checks performed.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
