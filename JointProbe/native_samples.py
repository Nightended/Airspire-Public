"""Deterministic, original inputs for the native plugin evaluation. Standard library only."""
import io
import json
import math
from pathlib import Path
import struct
import wave
import zlib


def make_samples():
    # 32 x 8 opaque turquoise rectangle, single region and a two-bone skeleton.
    def chunk(tag, data):
        crc = zlib.crc32(tag + data)
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", crc)
    pixels = (b"\0" + bytes((20, 205, 196, 255)) * 32) * 8
    png = (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">2I5B", 32, 8, 8, 6, 0, 0, 0))
           + chunk(b"IDAT", zlib.compress(pixels)) + chunk(b"IEND", b""))
    atlas = b"bar.png\nsize: 32, 8\nfilter: Linear, Linear\nbar\nbounds: 0, 0, 32, 8\n"
    skeleton = {
        "skeleton": {"spine": "4.2.00", "width": 32, "height": 8},
        "bones": [{"name": "root"}, {"name": "arm", "parent": "root", "length": 32}],
        "slots": [{"name": "slot", "bone": "arm", "attachment": "bar"}],
        "skins": [{"name": "default", "attachments": {"slot": {"bar": {"width": 32, "height": 8, "x": 16}}}}],
        "animations": {"swing": {"bones": {"arm": {"rotate": [
            {"time": 0, "value": -30}, {"time": 0.5, "value": 30}, {"time": 1, "value": -30}]}}}},
    }
    tone = io.BytesIO()
    with wave.open(tone, "wb") as out:
        out.setparams((1, 2, 48000, 0, "NONE", "not compressed"))
        for hz in (440, 660):
            samples = (round(2800 * min(1, i/480, (11999-i)/480) * math.sin(2*math.pi*hz*i/48000))
                       for i in range(12000))
            out.writeframes(struct.pack("<12000h", *samples))
    return {"bar.png": png, "bar.atlas": atlas,
            "bar.spine-json": json.dumps(skeleton, separators=(",", ":")).encode(), "tone.wav": tone.getvalue()}


if __name__ == "__main__":
    dest = Path(__file__).resolve().parents[2] / "private/native/samples"
    dest.mkdir(parents=True, exist_ok=True)
    for name, data in make_samples().items():
        (dest / name).write_bytes(data)
