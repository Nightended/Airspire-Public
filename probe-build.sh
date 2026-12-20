#!/usr/bin/env bash
# Run on a Mac with Xcode. Only a small, original Godot project is staged.
set -euo pipefail
cd "$(dirname "$0")"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work"/{tools,src,export,products,Payload} build
for file in project.godot Probe.tscn Probe.gd export_presets.cfg TouchProbe.svg; do
    if [[ ! -f "probe/$file" || -L "probe/$file" || ! -s "probe/$file" ]]; then
        echo "Missing, empty or linked Godot input: probe/$file" >&2
        exit 1
    fi
    cp "probe/$file" "$work/src/"
done
base=https://github.com/godotengine/godot-builds/releases/download/4.5.1-stable
editor=Godot_v4.5.1-stable_macos.universal.zip
templates=Godot_v4.5.1-stable_export_templates.tpz
download() {
    curl --proto '=https' --proto-redir '=https' --fail --location --silent --show-error \
        --retry 2 --connect-timeout 15 --max-time 180 "$base/$1" -o "$work/$1"
}
verified_download() {
    local expected
    expected=$(awk -v target="$1" '$2 == target || $2 == "*" target {print $1}' "$work/SHA512-SUMS.txt")
    [[ "$expected" =~ ^[0-9a-fA-F]{128}$ ]] || { echo "Missing checksum for $1"; exit 1; }
    download "$1"
    (cd "$work" && printf '%s  %s\n' "$expected" "$1" | shasum -a 512 -c -)
}
download SHA512-SUMS.txt
verified_download "$editor"
ditto -x -k "$work/$editor" "$work/tools"
touch "$work/tools/_sc_"
godot="$work/tools/Godot.app/Contents/MacOS/Godot"
"$godot" --version | grep -E '^4\.5\.1\.stable\.'
"$godot" --headless --path "$work/src" --quit-after 120 -- --self-test 2>&1 | tee "$work/test.log"
grep -Fq 'Airspire icon check passed' "$work/test.log"
grep -Fq 'Airspire input checks passed' "$work/test.log"
if grep -Eq 'SCRIPT ERROR:|ERROR:' "$work/test.log"; then exit 1; fi

verified_download "$templates"
dest="$work/tools/editor_data/export_templates/4.5.1.stable"
mkdir -p "$dest"
for item in ios.zip version.txt; do
    unzip -p "$work/$templates" "templates/$item" > "$dest/$item"
    test -s "$dest/$item"
done
grep -Fq '4.5.1.stable' "$dest/version.txt"
out="$work/export/TouchProbe.xcodeproj"
echo "Exporting the iPad preset with Godot 4.5.1"
"$godot" --headless --verbose --editor --path "$work/src" --export-release iPad "$out"
icons="$work/export/TouchProbe/Images.xcassets/AppIcon.appiconset"
for file in "$out/project.pbxproj" "$work/export/TouchProbe.pck" \
    "$icons/Contents.json" "$icons/Icon-58.png" "$icons/Icon-1024.png"; do
    test -s "$file" || { echo "Godot export missing or empty: $file" >&2; exit 1; }
done
echo "Godot export complete. Building TouchProbe for iPad."
xcodebuild -version
xcodebuild -quiet -project "$out" -target TouchProbe -sdk iphoneos -configuration Release \
    ARCHS=arm64 TARGETED_DEVICE_FAMILY=2 IPHONEOS_DEPLOYMENT_TARGET=16.0 \
    DEVELOPMENT_TEAM="" CODE_SIGNING_ALLOWED=NO CODE_SIGNING_REQUIRED=NO CODE_SIGN_IDENTITY="" \
    CONFIGURATION_BUILD_DIR="$work/products" build
app="$work/Payload/TouchProbe.app"
ditto "$work/products/TouchProbe.app" "$app"
plutil -lint "$app/Info.plist"
xcrun lipo "$app/TouchProbe" -verify_arch arm64
(cd "$work" && /usr/bin/zip -q -r TouchProbe.ipa Payload)
python3 -B probe_package.py "$work/TouchProbe.ipa" --report "$work/probe-report.json"
cp "$work/TouchProbe.ipa" "$work/probe-report.json" build/
(cd build && shasum -a 256 TouchProbe.ipa > TouchProbe.ipa.sha256 && shasum -a 256 -c TouchProbe.ipa.sha256)
