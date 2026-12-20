#!/usr/bin/env bash
# Run with bash on a Mac with Xcode. Does not require any device, game, or Apple credentials.
set -euo pipefail
cd "$(dirname "$0")"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
app="$work/Payload/Airspire.app"
mkdir -p "$app" build
xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library ScanCore.swift TestCore.swift -o "$work/check"
"$work/check"
# Verify interoperability with an artificial Windows dataset only.
python3 - "$work" <<'PY'
import pathlib, struct, sys
from airspire import ITEMS, save
root = pathlib.Path(sys.argv[1])
game = root / "synthetic"
(game / ITEMS[2]).parent.mkdir(parents=True)
(game / ITEMS[0]).write_text('{"version":"v1.2.3"}')
(game / ITEMS[1]).write_bytes(b"GDPC" + struct.pack("<4I",3,4,5,1) + bytes(1000))
(game / ITEMS[2]).write_bytes(b"MZsynthetic")
save(game, root / "inventory.json")
PY
"$work/check" "$work/inventory.json" "$work/synthetic"
sdk=$(xcrun --sdk iphoneos --show-sdk-path)
xcrun --sdk iphoneos swiftc -sdk "$sdk" -swift-version 5 -target arm64-apple-ios16.0 \
    -parse-as-library -module-name Airspire -Osize ScanCore.swift Airspire.swift -o "$app/Airspire"
python3 - "$app" <<'PY'
import pathlib, plistlib, sys
info = dict(CFBundleName="Airspire", CFBundleDisplayName="Airspire",
            CFBundleExecutable="Airspire", CFBundleIdentifier="app.airspire.localcheck",
            CFBundleVersion="2", CFBundleShortVersionString="0.1.1",
            UIFileSharingEnabled=True, LSSupportsOpeningDocumentsInPlace=True,
            CFBundlePackageType="APPL", CFBundleInfoDictionaryVersion="6.0",
            CFBundleDevelopmentRegion="zh_CN", CFBundleSupportedPlatforms=["iPhoneOS"],
            LSRequiresIPhoneOS=True, UIDeviceFamily=[2], MinimumOSVersion="16.0",
            UIRequiredDeviceCapabilities=["arm64"], UILaunchScreen={},
            UISupportedInterfaceOrientations=["UIInterfaceOrientation"+name for name in
            ("LandscapeLeft","LandscapeRight","Portrait","PortraitUpsideDown")])
pathlib.Path(sys.argv[1], "Info.plist").write_bytes(plistlib.dumps(info))
PY
plutil -lint "$app/Info.plist"
xcrun lipo "$app/Airspire" -verify_arch arm64
(cd "$work" && /usr/bin/zip -q -r Airspire.ipa Payload)
cp "$work/Airspire.ipa" build/Airspire.ipa
(cd build && shasum -a 256 Airspire.ipa > Airspire.ipa.sha256 && shasum -a 256 -c Airspire.ipa.sha256)
