"""M2.7e.3: offline-first inventory. No extraction, dynamic loading or IPA build."""
import argparse
import hashlib
import http.client
import json
import os
from pathlib import Path, PurePosixPath
import struct
import tempfile
import sys
import time
import urllib.request
import zipfile

VERSION = "M2.7e.3"
ROOT = Path(__file__).resolve().parent
PINS = json.loads((ROOT / "native-sources.json").read_text("utf8"))
ARM = 0x0100000C
LIMIT = 512 << 20
ROLES = {
    "spine": {"spine": "_spine_godot_library_init"},
    "fmod": {"wrapper": "_fmod_library_init", "core": "_FMOD_System_Create",
             "studio": "_FMOD_Studio_System_Create"},
}


def require(ok, message):
    if not ok:
        raise ValueError(message)


def part(buf, offset, size):
    require(offset >= 0 and size > 0 and offset + size <= len(buf), "truncated binary")
    return buf[offset:offset+size]


def objects(buf, depth=0):
    require(depth < 4, "unexpected nested binary")
    if buf[:4] in (b"\xca\xfe\xba\xbe", b"\xca\xfe\xba\xbf"):
        wide = buf[3] == 0xbf
        count, = struct.unpack_from(">I", buf, 4)
        require(0 < count <= 64, "invalid slice count")
        for i in range(count):
            cpu, subtype, off, length = struct.unpack_from(
                ">IIQQ" if wide else ">IIII", buf, 8+i*(32 if wide else 20))
            if cpu == ARM and subtype & 255 == 0:
                yield from objects(part(buf, off, length), depth+1)
                return
        raise ValueError("no generic arm64 slice")
    if buf[:8] == b"!<arch>\n":
        pos = 8
        while pos < len(buf):
            header = bytes(part(buf, pos, 60))
            require(header[58:] == b"`\n", "bad ar header")
            size = int(header[48:58])
            data = part(buf, pos+60, size)
            name = header[:16].strip()
            if name.startswith(b"#1/"):
                n = int(name[3:])
                require(0 < n <= len(data), "bad ar name")
                name, data = bytes(data[:n]), data[n:]
            if not name.startswith(b"__.SYMDEF") and name not in (b"/", b"//"):
                yield from objects(data, depth+1)
            pos += 60 + size + size % 2
        return
    yield buf


def inspect_binary(data, symbol):
    dynamic = set()
    found = False
    count = minimum = 0
    kinds, deps, ids = set(), set(), set()
    for buf in objects(memoryview(data)):
        magic, cpu, sub, kind, n, length = struct.unpack_from("<6I", buf)
        require(magic == 0xfeedfacf and cpu == ARM and sub & 255 == 0, "wrong Mach-O architecture")
        require(kind in (1, 6) and n <= 65536 and length <= len(buf)-32, "bad Mach-O header")
        kinds.add("object" if kind == 1 else "dylib")
        offset, platform, table = 32, None, None
        for _ in range(n):
            cmd, size = struct.unpack_from("<II", buf, offset)
            require(size >= 8 and offset+size <= 32+length, "bad load command")
            command = part(buf, offset, size)
            if cmd == 0x32:
                platform, version = struct.unpack_from("<II", command, 8)
                require(platform == 2, "not iPhoneOS (simulator or wrong platform)")
                minimum = max(minimum, version)
            elif cmd == 0x25:
                platform = 2
                minimum = max(minimum, struct.unpack_from("<I", command, 8)[0])
            elif cmd == 2:
                table = struct.unpack_from("<IIII", command, 8)
            elif cmd & 0x7fffffff in (0xc, 0xd, 0x18, 0x1f, 0x23):
                start, = struct.unpack_from("<I", command, 8)
                require(24 <= start < size, "bad dylib name")
                (ids if cmd == 0xd else deps).add(bytes(command[start:]).split(b"\0")[0].decode())
            offset += size
        require(offset == 32+length and platform == 2, "missing iOS platform evidence")
        count += 1
        if table and table[1]:
            off, amount, strings, total = table
            names = bytes(part(buf, strings, total))
            needle = symbol.encode()+b"\0"
            for idx, flags, section, desc, value in struct.iter_unpack("<IBBHQ", part(buf, off, amount*16)):
                if flags == 0xf and section and names.startswith(needle, idx):
                    found = True
                if kind == 6 and flags == 1 and desc >> 8 == 0xfe:
                    end = names.find(b"\0", idx)
                    require(end > idx, "invalid dynamic symbol")
                    dynamic.add(names[idx:end].decode())
    require(count and found, "no defined public symbol " + symbol)
    require(minimum <= (16 << 16), "requires newer than iOS 16.0")
    return dict(dynamic_lookup=sorted(dynamic), install_names=sorted(ids), arm64_ios_objects=count, formats=sorted(kinds), symbol=symbol,
                min_ios=f"{minimum>>16}.{(minimum>>8)&255}.{minimum&255}", dependencies=sorted(deps))


def role(name):
    low = name.lower()
    leaf = PurePosixPath(low).name
    if "simulator" in low or "ios" not in low.split("/") and "/ios-arm64/" not in low:
        return None
    if leaf in ("libfmod_iphoneos.a", "libfmodstudio_iphoneos.a"):
        return "studio" if "studio" in leaf else "core"
    if "template_release" not in low or leaf.endswith((".plist", ".json", ".h", ".swiftmodule")):
        return None
    if leaf.startswith("libspine_godot.ios.") or leaf == "libspine_godot":
        return "spine"
    if leaf.startswith("libgodotfmod.ios.") or leaf == "libgodotfmod":
        return "wrapper"
    return None


def inspect_archive(path, plugin):
    result = {}
    with zipfile.ZipFile(path) as z:
        for item in z.infolist():
            key = role(item.filename)
            if item.is_dir() or key not in ROLES[plugin]:
                continue
            require(key not in result, "duplicate " + key)
            require(0 < item.file_size <= LIMIT, "invalid member size")
            raw = z.read(item)
            result[key] = dict(member=item.filename, sha256=hashlib.sha256(raw).hexdigest(),
                               **inspect_binary(raw, ROLES[plugin][key]))
        missing = set(ROLES[plugin])-set(result)
        require(not missing, "missing " + ", ".join(sorted(missing)))
    return result


def verify(path, expected):
    require(0 < path.stat().st_size <= LIMIT, "invalid archive size")
    with path.open("rb") as stream:
        digest = hashlib.sha256()
        for block in iter(lambda: stream.read(1 << 20), b""):
            digest.update(block)
        require(digest.hexdigest() == expected, "SHA256 mismatch")


def progress(key, message):
    print(f"[{key}] {message}", file=sys.stderr, flush=True)


def acquire(folder, key, fetch, proxy_port=None):
    pin = PINS[key]
    path = folder / pin["url"].split("/")[-1]
    if not path.exists() and fetch:
        with tempfile.TemporaryDirectory(dir=folder) as td:
            tmp = Path(td) / "download"
            progress(key, f"connecting via 127.0.0.1:{proxy_port}" if proxy_port else "connecting")
            client = urllib.request.build_opener(urllib.request.ProxyHandler(
                {"https": f"http://127.0.0.1:{proxy_port}"})) if proxy_port else urllib.request.build_opener()
            with client.open(pin["url"], timeout=45) as src, tmp.open("wb") as out:
                require(src.geturl().startswith("https://"), "non-HTTPS redirect")
                length = int(src.headers.get("Content-Length", 0))
                require(0 <= length <= LIMIT, "invalid Content-Length")
                start = last = time.monotonic()
                progress(key, f"connected, {length or 'unknown'} bytes")
                while chunk := src.read1(65536):
                    require(out.tell()+len(chunk) <= LIMIT, "download too large")
                    out.write(chunk)
                    now = time.monotonic()
                    if now-last >= 2 or out.tell() == length:
                        last = now
                        pct = f" {out.tell()/length:.1%}" if length else ""
                        progress(key, f"{out.tell()/1048576:.2f} MiB{pct}  {out.tell()/1024/max(.001, now-start):.0f} KiB/s")
                require(not length or out.tell() == length, "incomplete download")
            verify(tmp, pin["sha256"])
            try:
                os.link(tmp, path)
            except FileExistsError:
                # Another verified download may have completed during this request.
                pass
    progress(key, "checking SHA-256")
    verify(path, pin["sha256"])
    return path


def run(folder, fetch=False, proxy_port=None):
    folder.mkdir(parents=True, exist_ok=True)
    report = dict(version=VERSION, on_device_verified=False, plugins={})
    verified = {}
    for key in ROLES:
        try:
            path = acquire(folder, key, fetch, proxy_port)
            if zipfile.is_zipfile(path):
                verified[key] = path
            report["plugins"][key] = dict(status="METADATA_OK", sha256=PINS[key]["sha256"],
                                          libraries=inspect_archive(path, key))
        except (OSError, ValueError, struct.error, zipfile.BadZipFile, RuntimeError, http.client.HTTPException) as exc:
            report["plugins"][key] = dict(status="BLOCKED", reason=str(exc))
            if key in verified:
                with zipfile.ZipFile(verified[key]) as z:
                    candidates = [i.filename for i in z.infolist() if not i.is_dir() and
                                  "ios" in i.filename.lower() and "debug" not in i.filename.lower()]
                    report["plugins"][key]["ios_members"] = candidates[:40]
        progress(key, report["plugins"][key]["status"] + " " + report["plugins"][key].get("reason", ""))
    return report


if __name__ == "__main__":
    cli = argparse.ArgumentParser()
    cli.add_argument("--fetch", action="store_true", help="download only missing pinned public archives")
    cli.add_argument("--folder", type=Path, default=ROOT.parent.parent / "private" / "native")
    cli.add_argument("--proxy-port", type=int, help="use a local HTTP proxy for this download only")
    args = cli.parse_args()
    if args.proxy_port is not None and not 1 <= args.proxy_port <= 65535:
        cli.error("proxy port must be 1..65535")
    report = run(args.folder, args.fetch, args.proxy_port)
    text = json.dumps(report, indent=2)
    (args.folder / "preflight.json").write_text(text+"\n", encoding="utf8")
    print(text)
    raise SystemExit(0 if all(v["status"] == "METADATA_OK" for v in report["plugins"].values()) else 1)
