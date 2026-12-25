"""Correct the cached return of Mono 9.0.15 hot_reload_update_enabled (iOS arm64)."""
import hashlib
from pathlib import Path
import struct
import sys


# Microsoft.NETCore.App.Runtime.Mono.ios-arm64 9.0.15, native static archive.
# hot_reload.c.o starts at 296, __text at 0x648 within it, function at +0x368.
SOURCE = "67b9a63e25815d4517b0e1f2e6b86c9dde28f4f8330ff21c70d22b47086508a5"
RESULT = "42a2dab61ef03f45574b3686fc0fccd5cdfd5b333b35a9204618c754663741e4"
SITE = 296 + 0x648 + 0x368 + 0x14
OLD = struct.pack("<5I", 0x39400108, 0x36000088, 0x52800000, 0xB50002B3, 0x14000017)
# Keep the ADRP and its PAGEOFF12 relocation. Both the old byte load and
# this ADD use an unscaled page offset. No linker optimization hint covers it.
NEW = struct.pack("<5I",
    0x91000108,  # add x8, x8, __MergedGlobals@PAGEOFF
    0x39400109,  # ldrb w9, [x8]       (initialized)
    0x36000069,  # tbz w9, 0, +0x28    (original environment check)
    0x39401100,  # ldrb w0, [x8, 4]    (cached NONE=0 or DEBUG=1)
    0x14000013)  # b function+0x70     (preserve optional output and return)


def corrected(data):
    if hashlib.sha256(data).hexdigest() != SOURCE or data[SITE:SITE+len(OLD)] != OLD:
        raise ValueError("unexpected iOS Mono Hot Reload archive or query instructions")
    result = data[:SITE] + NEW + data[SITE+len(OLD):]
    if hashlib.sha256(result).hexdigest() != RESULT:
        raise ValueError("unexpected corrected archive digest")
    return result


def verify_linked(image):
    # The linker relocates the ADD. The subsequent four instructions are fixed.
    if image.count(NEW[4:]) != 1:
        raise ValueError("missing or ambiguous cached Mono update query in iOS host")


if __name__ == "__main__":
    source, output = sys.argv[1:]
    if source == "--verify":
        verify_linked(Path(output).read_bytes())
    else:
        data = corrected(Path(source).read_bytes())
        dest = Path(output)
        dest.parent.mkdir(parents=True, exist_ok=True)
        with dest.open("xb") as stream:
            stream.write(data)
    print("AIRSPIRE LINK Mono 9.0.15 cached metadata query verified")
