"""Check that the joint build produced an unsigned synthetic probe."""

import json
import sys
from pathlib import Path, PurePosixPath
from zipfile import ZipFile


def verify(output):
    report = json.loads((output / "joint-report.json").read_text(encoding="utf-8"))
    if report["native_plugins"] != {} or report["on_device_runtime_verified"] is not False:
        raise ValueError("Expected an unsigned probe with no native plugins or device claim")

    with ZipFile(output / "AirspireLab.ipa") as ipa:
        frameworks = set()
        for entry in ipa.namelist():
            parts = PurePosixPath(entry).parts
            if len(parts) < 3 or parts[0] != "Payload":
                raise ValueError(f"Unexpected IPA member: {entry}")
            bundle_path = parts[2:]
            if bundle_path[0] == "Frameworks":
                frameworks.add(bundle_path[1])
            name = bundle_path[-1].lower()
            forbidden = {"game", "default", "add-ons", "addons", "_codesignature", "sc_info"}
            if (forbidden.intersection(part.lower() for part in bundle_path)
                    or name in {"airspiredeps.zip", "sts2.dll", "slaythespire2.pck", "release_info.json",
                                "coderesources", "nativenotices.txt"}
                    or name.startswith(("libfmod", "libgodotfmod", "libspine"))
                    or name.endswith((".mobileprovision", ".provisionprofile", ".p12", ".pfx",
                                      ".key", ".pem", ".cer", ".ips", ".log", ".bank"))):
                raise ValueError(f"Restricted IPA member: {entry}")
        if frameworks != {"AirspireEngine.framework", "AirspireManagedProbe.framework"}:
            raise ValueError(f"Unexpected framework set: {sorted(frameworks)}")

    with ZipFile(output / "AirspireLab.zip") as samples:
        if sorted(samples.namelist()) != ["A.pck", "AirspirePair.zip", "B.pck"]:
            raise ValueError("Unexpected synthetic sample archive contents")


if __name__ == "__main__":
    verify(Path(sys.argv[1]))
    print("Verified public probe: approved frameworks and synthetic samples only.")
