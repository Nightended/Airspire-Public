#!/usr/bin/env bash
# Run on a Mac with Xcode. Only the synthetic managed fixture is staged.
set -euo pipefail
stage=preflight
stage_started=$SECONDS
printf 'BUILD START stage=%s\n' "$stage"
start_stage() {
    printf 'BUILD END stage=%s elapsed=%ss\n' "$stage" "$((SECONDS-stage_started))"
    stage=$1
    stage_started=$SECONDS
    printf 'BUILD START stage=%s\n' "$stage"
}
trap 'rc=$?; printf "Build failed: stage=%s line=%s exit=%s\n" "$stage" "$LINENO" "$rc" >&2' ERR
cd "$(dirname "$0")"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work"/{tools,src,export,products,Payload} build
[[ "$(uname -s)" == Darwin ]] || { echo "Requires macOS with Xcode" >&2; exit 1; }
sdk=$(dotnet --list-sdks | awk '$1 ~ /^9\.[0-9]+\.[0-9]+$/ {print $1}' | tail -n 1)
if [[ -n "${AIRSPIRE_JOINT_DIR:-}" ]]; then sdk=9.0.313; fi
[[ -n "$sdk" ]] || { echo "A stable .NET 9 SDK must already be installed" >&2; exit 1; }
printf '{"sdk":{"version":"%s","rollForward":"disable"}}\n' "$sdk" > "$work/src/global.json"
pushd "$work/src" >/dev/null
[[ "$(dotnet --version)" == "$sdk" ]]
printf 'Selected .NET SDK: %s\n' "$sdk"
popd >/dev/null
xcodebuild -version
xcrun --sdk iphoneos --show-sdk-version
xcrun --sdk iphoneos --find clang
for file in project.godot Main.tscn Fixture.tscn ManagedProbe.cs AirspireManagedProbe.sln AirspireManagedProbe.csproj export_presets.cfg ProbeIcon.svg; do
    if [[ ! -f "CSharpProbe/$file" || -L "CSharpProbe/$file" || ! -s "CSharpProbe/$file" ]]; then
        echo "Missing, empty or linked Godot input: CSharpProbe/$file" >&2
        exit 1
    fi
    cp "CSharpProbe/$file" "$work/src/"
done
start_stage managed-solution-validation
echo "Validating staged Godot .NET solution"
(
    cd "$work/src"
    dotnet sln AirspireManagedProbe.sln list > "$work/solution-projects.txt"
)
if ! grep -Eq '^AirspireManagedProbe\.csproj[[:space:]]*$' "$work/solution-projects.txt"; then
    echo "AirspireManagedProbe.sln does not include AirspireManagedProbe.csproj" >&2
    cat "$work/solution-projects.txt" >&2
    exit 1
fi

grep -Fxq 'renderer/rendering_method.mobile="mobile"' "$work/src/project.godot"
base=https://github.com/godotengine/godot-builds/releases/download/4.5.1-stable
editor=Godot_v4.5.1-stable_mono_macos.universal.zip
templates=Godot_v4.5.1-stable_mono_export_templates.tpz
download() {
    local name="$1" sha="$2" cache="${AIRSPIRE_DOWNLOAD_CACHE:-}"
    if [[ -n "$cache" ]]; then
        mkdir -p "$cache"
        if [[ -f "$cache/$name" && ! -L "$cache/$name" ]] &&
           (cd "$cache" && printf '%s  %s\n' "$sha" "$name" | shasum -a 256 -c -); then
            echo "Godot cache hit $name"
            cp "$cache/$name" "$work/$name"
            return
        fi
        echo "Godot cache miss $name"
    fi
    curl --proto '=https' --proto-redir '=https' --fail --location --silent --show-error \
        --connect-timeout 20 --max-time 240 "$base/$name" -o "$work/$name"
    (cd "$work" && printf '%s  %s\n' "$sha" "$name" | shasum -a 256 -c -)
    if [[ -n "$cache" ]]; then
        cp "$work/$name" "$cache/$name.tmp"
        mv "$cache/$name.tmp" "$cache/$name"
    fi
}
build_managed() {
    start_stage mono-runtime
    joint="$AIRSPIRE_JOINT_DIR"
    (cd "$1" && dotnet build AirspireManagedProbe.csproj -c ExportRelease \
        -p:GodotTargetPlatform=ios -p:PublishAot=false -p:PublishTrimmed=false -o "$work/managed")
    cp "$work/managed/AirspireManagedProbe.dll" "$joint/"
    mkdir "$work/api"
    cp JointProbe/MonoApi/{Program.cs,GodotSharpRewrites.cs,HarmonyRewrite.cs,ImporterModifiers.cs,MonoApi.csproj,packages.lock.json} "$work/api/"
    cp "$joint/global.json" "$work/api/"
    (cd "$work/api" && dotnet restore --locked-mode --source https://api.nuget.org/v3/index.json &&
        dotnet run --no-restore -c Release -- "$joint")
    xcrun --sdk iphoneos clang -arch arm64 -miphoneos-version-min=16.0 -dynamiclib \
        -install_name @rpath/AirspireManagedProbe.framework/AirspireManagedProbe \
        JointProbe/MonoEntry.c -o "$joint/MonoEntry"
    xcrun nm -gU "$joint/MonoEntry" > "$work/relay-symbols"
    for symbol in _airspire_install_mono _godotsharp_game_main_init; do
        grep -Eq " $symbol$" "$work/relay-symbols" || exit 1
    done
}
verify_engine() {
    local product="$1"
    xcrun nm -gU "$product/CSharpProbe" > "$work/symbols" || return 1
    for symbol in _airspire_start _airspire_mod_lab _airspire_request _airspire_move _airspire_documents _airspire_phone_landscape _airspire_footprint _airspire_available_memory _airspire_thermal_state _airspire_sample_boot_memory _airspire_audio_missing _load_all_fmod_plugins; do
        grep -Eq " $symbol$" "$work/symbols" || { echo "Missing $symbol"; return 1; }
    done
    xcrun otool -L "$product/CSharpProbe"
}
start_stage godot-download
download "$editor" f00ee565e9d3682584117ef8865f5ff6d8f571fbf2733075ee06b9e0953261b8
start_stage godot-editor-setup
ditto -x -k "$work/$editor" "$work/tools"
touch "$work/tools/_sc_"
shopt -s nullglob
editors=("$work/tools/"*.app/Contents/MacOS/Godot "$work/tools/"*.app/Contents/MacOS/Godot_mono)
[[ "${#editors[@]}" == 1 ]] || { echo "Expected one Godot Mono executable" >&2; exit 1; }
godot="${editors[0]}"
"$godot" --version | grep -E '^4\.5\.1\.stable\.mono\.'
if [[ -n "${AIRSPIRE_JOINT_DIR:-}" ]]; then
    start_stage joint-bindings
    bash JointProbe/prepare.sh "$AIRSPIRE_JOINT_DIR" "$work/tools"
    font="$work/NotoSansCJKsc-Regular.otf"
    curl --proto '=https' --proto-redir '=https' --fail --location --silent --show-error \
        --retry 3 --connect-timeout 20 --max-time 120 \
        'https://raw.githubusercontent.com/notofonts/noto-cjk/523d033d6cb47f4a80c58a35753646f5c3608a78/Sans/OTF/SimplifiedChinese/NotoSansCJKsc-Regular.otf' \
        -o "$font"
    printf '%s  %s\n' '2c76254f6fc379fddfce0a7e84fb5385bb135d3e399294f6eeb6680d0365b74b' "$font" | shasum -a 256 -c -
    mkdir "$work/pck-test"
    printf 'config_version=5\n' > "$work/pck-test/project.godot"
    "$godot" --headless --path "$work/pck-test" --script "$PWD/JointProbe/LauncherFont.gd" -- \
        "$font" "$work/src/airspire_launcher_font.res"
    python3 -B JointProbe/joint.py godot "$AIRSPIRE_JOINT_DIR" "$work/src"
    start_stage direct-external-script
    bash JointProbe/desktop-round.sh "$godot" "$AIRSPIRE_JOINT_DIR" "$work/script-round"
    start_stage independent-pck-test
    cp JointProbe/pack.gd "$work/pck-test/"
    "$godot" --headless --path "$work/pck-test" --script res://pack.gd -- \
        "$AIRSPIRE_JOINT_DIR/A.pck" "$AIRSPIRE_JOINT_DIR/B.pck" | tee "$work/pck-test.log"
    grep -Fq 'AIRSPIRE TWO PCK SCENES OK' "$work/pck-test.log"
fi
if [[ "${AIRSPIRE_PIPELINE:-}" == 1 ]]; then
    # Keep managed obj/bin separate from Godot's export-time build.
    cp -R "$work/src" "$work/current"
    build_managed "$work/current"
    touch "$joint/managed-ready"
    start_stage engine-restore
    if python3 -B JointProbe/incremental.py restore "$work/src"; then
        if verify_engine "$joint/engine.app"; then
            printf 'BUILD END stage=%s elapsed=%ss\n' "$stage" "$((SECONDS-stage_started))"
            exit 0
        fi
        echo 'Engine cache miss InvalidSymbols'
        mv "$joint/engine.app" "$joint/rejected-engine.app"
    fi
    # Preserve inputs before Godot writes import and UID sidecars.
    cp -R "$work/src" "$work/cache-inputs"
fi
start_stage godot-template-download
download "$templates" c425633061bb49f4390bdcece2b9ce68b3b0be3c71095b40644d8f6f17b1146e
start_stage godot-template-setup
dest="$work/tools/editor_data/export_templates/4.5.1.stable.mono"
mkdir -p "$dest"
for item in ios.zip version.txt; do
    unzip -p "$work/$templates" "templates/$item" > "$dest/$item"
    test -s "$dest/$item"
done
grep -Fxq '4.5.1.stable.mono' "$dest/version.txt"
out="$work/export/CSharpProbe.xcodeproj"
start_stage godot-export
echo "Starting Godot managed Xcode-project export"
if "$godot" --headless --editor --path "$work/src" --export-release iPad "$out" 2>&1 | tee "$work/export.log"; then
    export_status=("${PIPESTATUS[@]}")
else
    export_status=("${PIPESTATUS[@]}")
fi
printf 'Godot export command exit=%s; log capture exit=%s\n' "${export_status[@]}"
if grep -nE 'SCRIPT ERROR:|ERROR:|WARNING:' "$work/export.log"; then
    echo "End of Godot diagnostic summary"
fi
if (( export_status[0] != 0 || export_status[1] != 0 )) ||
        ! python3 -B csharp_probe_export_log.py "$work/export.log"; then
    echo "Godot export failed; checking isolated MSBuild diagnostics" >&2
    if ! python3 -B csharp_probe_export_log.py --build-errors "$work" &&
            grep -Fq 'Failed to build project' "$work/export.log"; then
        echo "No original MSBuild errors available. Diagnostic build only (not an export)." >&2
        rc=0
        (cd "$work/src" && dotnet build AirspireManagedProbe.csproj -c ExportRelease \
            -p:GodotTargetPlatform=ios -r ios-arm64 -v:minimal) > "$work/retry.log" 2>&1 || rc=$?
        echo "Diagnostic build exit=$rc; original Godot export remains failed" >&2
        python3 -B csharp_probe_export_log.py --build-errors "$work" ||
            echo "No compiler error lines in diagnostic build." >&2
    fi
    echo "Build failed: stage=$stage; not proceeding to Xcode" >&2
    exit 1
fi
start_stage xcode-project-validation
echo "Checking generated Xcode project, PCK, icons and AOT reference"
icons="$work/export/CSharpProbe/Images.xcassets/AppIcon.appiconset"
for file in "$out/project.pbxproj" "$work/export/CSharpProbe.pck" \
    "$icons/Contents.json" "$icons/Icon-58.png" "$icons/Icon-1024.png"; do
    test -s "$file" || { echo "Godot export incomplete: $file" >&2; exit 1; }
done
if [[ -n "${AIRSPIRE_JOINT_DIR:-}" ]]; then
    python3 -B - "$work/export/CSharpProbe.pck" <<'PY'
from pathlib import Path
import sys

from JointProbe.native_lab import unpack_host

files = unpack_host(Path(sys.argv[1]).read_bytes())
font = "airspire_launcher_font.res"
if not files.get(font, b"").startswith((b"RSRC", b"RSCC")) or ("res://" + font).encode() not in files["project.binary"]:
    raise SystemExit("Godot export is missing the configured launcher font")
PY
fi
if ! grep -Fq AirspireManagedProbe_aot.xcframework "$out/project.pbxproj"; then
    echo "Missing AirspireManagedProbe_aot.xcframework reference in CSharpProbe.xcodeproj/project.pbxproj" >&2
    echo "Generated xcframework directories (relative to staging root):" >&2
    (cd "$work" && find src export -type d -name '*.xcframework' -print -prune) >&2
    exit 1
fi
framework_binary() {
    local folder="$1" executable
    [[ -s "$folder/Info.plist" ]] || { echo "Missing managed framework Info.plist: $folder" >&2; return 1; }
    executable=$(/usr/libexec/PlistBuddy -c 'Print :CFBundleExecutable' "$folder/Info.plist") || return 1
    case "$executable" in
        AirspireManagedProbe|AirspireManagedProbe.dylib) ;;
        *) echo "Unexpected managed framework executable" >&2; return 1 ;;
    esac
    [[ -s "$folder/$executable" ]] || { echo "Missing managed framework executable: $folder/$executable" >&2; return 1; }
    printf '%s\n' "$folder/$executable"
}
aot_source="$work/export/CSharpProbe/dylibs/ExportRelease/AirspireManagedProbe_aot.xcframework/ios-arm64/AirspireManagedProbe.framework"
aot_source_bin=$(framework_binary "$aot_source")
xcrun lipo "$aot_source_bin" -verify_arch arm64
start_stage xcode-build
if [[ -n "${AIRSPIRE_JOINT_DIR:-}" ]]; then
    device_family=2
    bridge_mod_lab=0
    case "${AIRSPIRE_DEVICE_FAMILY:-ipad}" in
        universal) device_family=1,2 ;;
        modlab) device_family=1,2; bridge_mod_lab=1 ;;
    esac
    # Link the original engine entry into a framework. The .NET iOS process calls it once.
    xcrun --sdk iphoneos clang -arch arm64 -miphoneos-version-min=16.0 -fobjc-arc \
        "-DAIRSPIRE_BUILD_MOD_LAB=$bridge_mod_lab" -c JointProbe/Bridge.m -o "$work/Bridge.o"
    xcodebuild -quiet -project "$out" -target CSharpProbe -sdk iphoneos -configuration Release \
        ARCHS=arm64 "TARGETED_DEVICE_FAMILY=$device_family" IPHONEOS_DEPLOYMENT_TARGET=16.0 \
        DEVELOPMENT_TEAM="" CODE_SIGNING_ALLOWED=NO CODE_SIGNING_REQUIRED=NO CODE_SIGN_IDENTITY="" \
        MACH_O_TYPE=mh_dylib LD_DYLIB_INSTALL_NAME='@rpath/AirspireEngine.framework/AirspireEngine' \
        'LD_RUNPATH_SEARCH_PATHS=$(inherited) @executable_path/Frameworks' \
        "OTHER_LDFLAGS=\$(inherited) $work/Bridge.o -Wl,-u,_airspire_start -Wl,-u,_airspire_mod_lab -Wl,-u,_airspire_request -Wl,-u,_airspire_move -Wl,-u,_airspire_documents -Wl,-u,_airspire_phone_landscape -Wl,-u,_airspire_footprint -Wl,-u,_airspire_available_memory -Wl,-u,_airspire_thermal_state -Wl,-u,_airspire_sample_boot_memory -Wl,-u,_airspire_audio_missing -Wl,-u,_load_all_fmod_plugins -framework AVFAudio -framework AudioToolbox -framework Metal -framework UniformTypeIdentifiers" \
        CONFIGURATION_BUILD_DIR="$work/products" build
    start_stage joint-framework
    product="$work/products/CSharpProbe.app"
    verify_engine "$product"
    if [[ "${AIRSPIRE_PIPELINE:-}" != 1 ]]; then
        build_managed "$work/src"
    fi
    ditto "$product" "$joint/engine.app"
    cp "$joint/MonoEntry" "$joint/engine.app/Frameworks/AirspireManagedProbe.framework/AirspireManagedProbe"
    if [[ "${AIRSPIRE_PIPELINE:-}" == 1 ]]; then
        start_stage engine-save
        python3 -B JointProbe/incremental.py save "$work/cache-inputs" || echo "Engine cache save skipped"
    fi
    printf 'BUILD END stage=%s elapsed=%ss\n' "$stage" "$((SECONDS-stage_started))"
    exit 0
fi
echo "Starting unsigned Xcode Release build for iPad (iphoneos arm64)"
xcodebuild -quiet -project "$out" -target CSharpProbe -sdk iphoneos -configuration Release \
    ARCHS=arm64 TARGETED_DEVICE_FAMILY=2 IPHONEOS_DEPLOYMENT_TARGET=16.0 \
    DEVELOPMENT_TEAM="" CODE_SIGNING_ALLOWED=NO CODE_SIGNING_REQUIRED=NO CODE_SIGN_IDENTITY="" \
    CONFIGURATION_BUILD_DIR="$work/products" build
start_stage bundle-validation
app="$work/Payload/CSharpProbe.app"
ditto "$work/products/CSharpProbe.app" "$app"
plutil -lint "$app/Info.plist"
managed_framework="$app/Frameworks/AirspireManagedProbe.framework"
if [[ -d "$managed_framework" ]]; then
    aot_bin=$(framework_binary "$managed_framework")
else
    aot_bin="$app/Frameworks/AirspireManagedProbe.dylib"
    [[ -s "$aot_bin" ]] || { echo "Missing embedded managed AOT framework or dylib" >&2; exit 1; }
fi
for bin in "$app/CSharpProbe" "$aot_bin"; do
    xcrun lipo "$bin" -verify_arch arm64
    xcrun vtool -show-build -arch arm64 "$bin" > "$work/vtool.txt"
    if ! grep -Eq '^[[:space:]]*platform[[:space:]]+IOS[[:space:]]*$' "$work/vtool.txt"; then
        printf 'Expected iphoneos arm64 Mach-O for %s; vtool reported:\n' "${bin#"$work/Payload/"}" >&2
        cat "$work/vtool.txt" >&2
        exit 1
    fi
done
start_stage ipa-validation
(cd "$work" && /usr/bin/zip -q -r CSharpProbe.ipa Payload)
if ! python3 -B csharp_probe_package.py "$work/CSharpProbe.ipa" --report "$work/csharp-probe-report.json"; then
    echo "IPA validation failed; showing bundled executable and AOT dyld paths"
    for bin in "$app/CSharpProbe" "$aot_bin"; do
        xcrun otool -arch arm64 -L "$bin" || true
        xcrun otool -arch arm64 -l "$bin" | grep -A 2 'cmd LC_RPATH' || true
    done
    exit 1
fi
(cd "$work" && shasum -a 256 CSharpProbe.ipa > CSharpProbe.ipa.sha256 && shasum -a 256 -c CSharpProbe.ipa.sha256)
cp "$work/CSharpProbe.ipa" "$work/CSharpProbe.ipa.sha256" "$work/csharp-probe-report.json" build/
printf 'BUILD END stage=%s elapsed=%ss\n' "$stage" "$((SECONDS-stage_started))"
