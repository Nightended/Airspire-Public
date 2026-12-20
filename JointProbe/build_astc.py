"""Optional iOS texture worker. Only public encoder sources enter the build."""
import hashlib
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile

URL = "https://github.com/ARM-software/astc-encoder/archive/bf32abd05eccaf3042170b2a85cebdf0bfee5873.tar.gz"
SHA = "c3563b1c8839c9e737ebe1085f4b0bc0da4189fb19d498309d2735a90de9f8df"
UNITS = """averages_and_directions block_sizes color_quantize color_unquantize
compress_symbolic compute_variance decompress_symbolic diagnostic_trace entry
find_best_partitioning ideal_endpoints_and_weights image integer_sequence mathlib
mathlib_softfloat partition_tables percentile_tables pick_best_endpoint_format
quantization symbolic_physical weight_align weight_quant_xfer_tables""".split()


def unpack(archive, folder):
    if hashlib.sha256(archive.read_bytes()).hexdigest() != SHA:
        raise ValueError("astcenc source checksum")
    with tarfile.open(archive) as tar:
        for member in tar:
            path = member.name.partition("/")[2]
            if not member.isfile():
                continue
            if path in ("LICENSE", "LICENSE.txt"):
                target = folder / "AstcLicense.txt"
            elif path.startswith("Source/astcenc") and path.count("/") == 1 and path.endswith((".cpp", ".h", ".inl")):
                target = folder / Path(path).name
            else:
                continue
            target.write_bytes(tar.extractfile(member).read())


def build(work):
    with tempfile.TemporaryDirectory(dir=work) as tmp:
        folder = Path(tmp)
        archive = folder / "source.tar.gz"
        subprocess.run(["curl", "-fsSL", "--retry", "2", "--max-time", "120", URL, "-o", archive], check=True)
        unpack(archive, folder)
        binary = folder / "AirspireAstc"
        subprocess.run(["xcrun", "--sdk", "iphoneos", "clang++", "-arch", "arm64",
                        "-miphoneos-version-min=16.0", "-std=c++17", "-O2", "-ffp-contract=off",
                        "-fvisibility=hidden", "-fvisibility-inlines-hidden", "-DASTCENC_NEON=1",
                        *["-DASTCENC_" + name + "=0" for name in ("SVE", "SSE", "AVX", "POPCNT", "F16C")],
                        "-dynamiclib", "-install_name", "@rpath/AirspireAstc.framework/AirspireAstc",
                        "-I", folder, Path(__file__).with_name("MenuEncoder.cpp"),
                        *[folder / ("astcenc_" + unit + ".cpp") for unit in UNITS], "-o", binary], check=True)
        if "_airspire_astc" not in subprocess.check_output(["xcrun", "nm", "-gU", binary], text=True):
            raise ValueError("encoder export")
        (folder / "AstcLicense.txt").rename(work / "AstcLicense.txt")
        binary.rename(work / binary.name)
        print("ASTC encoder ready")


if __name__ == "__main__":
    try:
        build(Path(sys.argv[1]))
    except (OSError, ValueError, tarfile.TarError, subprocess.CalledProcessError) as error:
        print(f"::warning::ASTC unavailable, using half-size RGBA ({error})")
