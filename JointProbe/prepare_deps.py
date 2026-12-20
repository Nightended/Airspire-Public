"""Rebuild the local supplement from a pinned Windows installation. Never upload it."""
import hashlib
import io
from pathlib import Path
import sys
import zipfile

NAMES = ("0Harmony", "Sentry", "Sentry.Godot", "SharpGen.Runtime", "SharpGen.Runtime.COM",
         "SmartFormat", "SmartFormat.ZString", "Steamworks.NET", "System.IO.Hashing",
         "Vortice.DXGI", "Vortice.DirectX", "Vortice.Mathematics")
PIN = "3cbd15185fffae90d464c9c6f1faad564869ac498c56b36978ac211d456b2cd4"


def build(data):
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w") as archive:
        for module in NAMES:
            name = module + ".dll"
            file = data / name
            if file.is_symlink() or not file.is_file() or not 0 < file.stat().st_size <= 3 << 20:
                raise ValueError(name)
            info = zipfile.ZipInfo(name)
            info.create_system = 0
            archive.writestr(info, file.read_bytes())
    return buffer.getvalue()


def prepare(game, destination):
    result = build(game / "data_sts2_windows_x86_64")
    if hashlib.sha256(result).hexdigest() != PIN:
        raise ValueError("Dependency versions differ from Windows v0.115.0 baseline")
    with (destination / "AirspireDeps.zip").open("xb") as output:
        output.write(result)


if __name__ == "__main__":
    if len(sys.argv) != 3:
        sys.exit("Usage: prepare_deps.py WINDOWS_GAME_DIRECTORY OUTPUT_DIRECTORY")
    prepare(Path(sys.argv[1]), Path(sys.argv[2]))
