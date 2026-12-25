#!/usr/bin/env bash
# Candidate only. Building requires a separately authorized, preinstalled macOS toolchain.
set -euo pipefail
export LC_ALL=C
export DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=true
export DOTNET_NOLOGO=1
stage=usage
trap 'rc=$?; printf "M2.4 failed: stage=%s line=%s exit=%s\n" "$stage" "$LINENO" "$rc" >&2' ERR
fail() { printf 'M2.4 %s: %s\n' "$stage" "$*" >&2; exit 1; }
[[ $# == 3 ]] || fail 'usage: bash build-unsigned-ios.sh SOURCE_DIR NEW_OUTPUT_DIR VALIDATOR_PY'
stage=toolchain
[[ "$(uname -s)" == Darwin && "$(uname -m)" == arm64 ]] || fail 'requires Apple Silicon macOS'
for cmd in dotnet pwsh python3 xcodebuild xcrun plutil; do
    command -v "$cmd" >/dev/null || fail "required tool missing: $cmd"
done
export DEVELOPER_DIR=/Applications/Xcode_26.3.app/Contents/Developer
[[ -d "$DEVELOPER_DIR" ]] || fail 'Xcode 26.3 not installed at pinned path'
[[ "$(xcodebuild -version | sed -n '1p')" == 'Xcode 26.3' ]] || fail 'wrong Xcode version'
[[ "$(xcrun --sdk iphoneos --show-sdk-version)" == '26.2' ]] || fail 'wrong iPhoneOS SDK'
src=$(cd -- "$1" && pwd -P) || fail 'source directory unavailable'
joint="$src/../JointProbe/joint.py"
validator=$(cd -- "$(dirname -- "$3")" && pwd -P)/$(basename -- "$3")
[[ -s "$validator" && ! -L "$validator" ]] || fail 'reviewed package validator required'
output_parent=$(cd -- "$(dirname -- "$2")" && pwd -P) || fail 'output parent directory unavailable'
output="$output_parent/$(basename -- "$2")"
[[ ! -e "$output" && ! -L "$output" ]] || fail 'output directory must not already exist'
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
stage=source
for f in Prepare-Fixtures.ps1 generate-build-identity.py PinnedLoader.cs.in NuGet.Config iOS/NuGet.Config Fixture/ProbeMath.cs Fixture/ProbeMath.csproj Entry/Pair.cs Entry/Pair.csproj iOS/iOS.csproj iOS/Airspire.LinkInventory.targets iOS/Info.plist iOS/Program.cs; do
    [[ -s "$src/$f" && ! -L "$src/$f" ]] || fail "missing/linked source: $f"
    mkdir -p "$work/src/$(dirname -- "$f")"
    cp "$src/$f" "$work/src/$f"
done
cd "$work/src"
printf '%s\n' '{"sdk":{"version":"9.0.313","rollForward":"disable","workloadVersion":"9.0.313"}}' > global.json
stage=toolchain
[[ "$(dotnet --version)" == '9.0.313' ]] || fail 'wrong .NET SDK'
[[ "$(dotnet workload --version)" == '9.0.313' ]] || fail 'wrong .NET workload set'
dotnet workload list > "$work/workloads.txt"
grep -Eq '^[[:space:]]*ios[[:space:]]+26\.2\.9008([/[:space:]]|$)' "$work/workloads.txt" || fail 'required iOS workload manifest 26.2.9008 not listed'
echo 'M2.4 toolchain preflight passed (.NET 9.0.313, workload 9.0.313, Xcode 26.3)'
stage=build-identity
expected_build_version=$(python3 -B generate-build-identity.py "$work/src/iOS")
printf 'M2.4 staged CFBundleVersion: %s\n' "$expected_build_version"
stage=fixture
if [[ -n "${AIRSPIRE_JOINT_DIR:-}" ]]; then
    cp -R "$AIRSPIRE_JOINT_DIR/Generated" "$work/src/"
    python3 -B "$joint" host "$AIRSPIRE_JOINT_DIR" "$work/src/iOS"
    if [[ "$AIRSPIRE_DEVICE_FAMILY" == modlab ]]; then
        xcrun --sdk iphoneos clang -arch arm64 -miphoneos-version-min=16.0 -std=gnu11 \
            -Wall -Wextra -Werror -c iOS/ModLabStartup.c -o iOS/ModLabStartup.o
    fi
else
    pwsh -NoProfile -File ./Prepare-Fixtures.ps1
fi
fixture="$work/src/Generated/Right/AirspirePair.zip"
[[ -s "$fixture" && ! -L "$fixture" ]] || fail 'external synthetic pair missing'
digest=$(shasum -a 256 "$fixture" | awk '{print toupper($1)}')
grep -Fq "$digest" "$work/src/Generated/PinnedLoader.cs" || fail 'external fixture hash does not match generated host pin'
stage=unsigned-build
echo 'M2.4 building synthetic iOS host. No signing identities or profiles.'
host_llvm=sdk-default
if [[ "${AIRSPIRE_FAST_HOST:-}" == true && "${AIRSPIRE_DEVICE_FAMILY:-}" == modlab &&
      "${AIRSPIRE_NATIVE:-}" == false && -n "${AIRSPIRE_JOINT_DIR:-}" ]]; then
    host_llvm=false
fi
echo "HOST llvm=$host_llvm"
build_ios() {
    if [[ "$host_llvm" == false ]]; then
        set -- -p:MtouchUseLlvm=false "$@"
    fi
    DOTNET_CLI_UI_LANGUAGE=en-US dotnet build iOS/iOS.csproj -c Release -r ios-arm64 -tl:off -clp:PerformanceSummary \
    -p:EnableCodeSigning=false -p:BuildIpa=false -p:ArchiveOnBuild=false \
    -p:RestoreConfigFile="$work/src/iOS/NuGet.Config" "$@"
}
if [[ "${AIRSPIRE_LINK_INVENTORY:-false}" == true ]]; then
    status=0
    # Keep the complete inventory for validation, but surface milestones even
    # if the runner cancels before build_ios returns. pipefail preserves errors.
    started=$SECONDS
    printf 'BUILD START stage=dotnet-ios-host\n'
    build_ios -p:AirspireLinkInventory=true 2>&1 |
        tee "$work/ios-build.log" |
        awk '
            /Undefined symbols|duplicate symbol|(^|[[:space:]])ld:|[Ff]atal [Ee]rror|[Ee]rror([ :]|$)|[Ee]xception:|[Aa]ssertion failed|[Kk]illed:|[Aa]bort trap/ {
                if (++errors <= 20) print "[iOS] " substr($0, 1, 1200)
                context=(errors <= 20 ? 3 : 0); fflush(); next
            }
            context > 0 { print "[iOS] " substr($0, 1, 500); context--; fflush(); next }
            /Determining projects to restore|Restored .*csproj|M24-LINK (PRE|POST)|AIRSPIRE LINK|Optimizing assemblies|Compiling to native code|Build succeeded|Build FAILED/ {
                print "[iOS]", $0
                fflush()
            }
        ' || status=$?
    printf 'BUILD END stage=dotnet-ios-host elapsed=%ss exit=%s\n' "$((SECONDS-started))" "$status"
    # Report target totals only. Task and project summaries overlap these.
    awk '
        /Target Performance Summary:/ { targets=1; next }
        /Task Performance Summary:/ { targets=0 }
        targets && $1 ~ /^[0-9]+$/ && $2 == "ms" &&
            $3 ~ /^(Restore|CoreCompile|_RunILLink|_AOTCompile|_CompileNativeExecutable|_LinkNativeExecutable)$/ {
            printf "HOST target=%s elapsed=%sms\n", $3, $1
        }
    ' "$work/ios-build.log"
    if [[ "$status" == 0 && "${AIRSPIRE_DEVICE_FAMILY:-}" == modlab && -n "${AIRSPIRE_JOINT_DIR:-}" ]]; then
        grep -Fq 'AIRSPIRE LINK hot_reload=full' "$work/ios-build.log" || fail 'Missing Mod Lab link confirmation'
    fi
    pre_re='^[[:space:]]*M24-LINK PRE runtimeCandidates=[0-9]+ runtimeExact=(true|false) inputCandidates=[0-9]+ inputExact=(true|false)[[:space:]]*$'
    post_re='^[[:space:]]*M24-LINK POST outputCandidates=[0-9]+ outputExact=(true|false) intermediateLinkedFile=(true|false) linkedExact=(true|false) linkedSha256=(none|[0-9A-Fa-f]{64})[[:space:]]*$'
    if [[ -n "${AIRSPIRE_JOINT_DIR:-}" ]]; then
        # Diagnostic only. The shipped IPA is still subject to strict checks.
        grep -E 'warning IL[0-9]+.*(Unsafe|SizeOf|ExternalApis)' "$work/ios-build.log" || true
        for point in input linked; do
            core=""
            if [[ -s "iOS/core-$point.txt" ]]; then
                core=$(head -n 1 "iOS/core-$point.txt" | tr -d '\r')
                [[ "$core" == /* ]] || core="$work/src/iOS/$core"
            fi
            if [[ -f "$core" ]]; then
                label=INPUT
                [[ "$point" == linked ]] && label=LINKED
                pwsh -NoProfile -File "$(dirname "$joint")/Verify-DriveApi.ps1" "$core" -Stage "$label" ||
                    echo "SizeOf signature not confirmed at $point"
            else
                echo "SizeOf $point metadata unavailable"
            fi
        done
    fi
    if (( status != 0 )); then
        printf 'iOS host build failed (exit=%s). Last build messages before performance summary:\n' "$status" >&2
        awk '/Performance Summary:/ {exit} NF {print substr($0,1,1000)}' "$work/ios-build.log" |
            tail -n 15 | sed 's/^/[iOS tail] /' >&2
        exit "$status"
    fi
    pre_count=$(grep -Ec "$pre_re" "$work/ios-build.log" || true)
    post_count=$(grep -Ec "$post_re" "$work/ios-build.log" || true)
    [[ "$pre_count" == 1 && "$post_count" == 1 ]] || fail "link inventory unavailable: PRE=$pre_count POST=$post_count"
    grep -E "$pre_re|$post_re" "$work/ios-build.log"
    grep -Eq '^[[:space:]]*M24-LINK PRE runtimeCandidates=1 runtimeExact=true inputCandidates=1 inputExact=true[[:space:]]*$' "$work/ios-build.log" ||
        fail 'exact netstandard facade not proven in resolved/runtime linker inputs; no handoff'
    grep -Eq '^[[:space:]]*M24-LINK POST outputCandidates=1 outputExact=true intermediateLinkedFile=true linkedExact=true linkedSha256=[0-9A-Fa-f]{64}[[:space:]]*$' "$work/ios-build.log" ||
        fail 'exact netstandard facade not proven in linker output; no handoff'
    linked_hash=$(grep -E "$post_re" "$work/ios-build.log" | sed -E 's/^.* linkedSha256=([0-9A-Fa-f]{64})[[:space:]]*$/\1/')
else
    fail 'positive link inventory must be enabled for package handoff'
fi
if [[ "${AIRSPIRE_PIPELINE:-}" == 1 ]]; then
    started=$SECONDS
    while [[ ! -f "$AIRSPIRE_JOINT_DIR/engine-ready" ]]; do
        (( SECONDS - started < 3000 )) || fail "engine build timed out"
        sleep 1
    done
    printf 'BUILD END stage=waiting-for-engine elapsed=%ss\n' "$((SECONDS-started))"
fi
started=$SECONDS
printf 'BUILD START stage=ipa-packaging-and-verification\n'
shopt -s nullglob
apps=("$work/src/iOS/bin/Release/net9.0-ios/ios-arm64/"*.app)
[[ "${#apps[@]}" == 1 && -d "${apps[0]}" && ! -L "${apps[0]}" ]] || fail 'expected one device .app in standard Release output'
app="${apps[0]}"
if [[ -n "${AIRSPIRE_JOINT_DIR:-}" ]]; then
    stage=joint-embed
    if [[ "$AIRSPIRE_DEVICE_FAMILY" == modlab ]]; then
        python3 -B iOS/mono_update.py --verify "$app/iOS"
        LC_ALL=C grep -aFq 'AIRSPIRE_MONO_PREMAIN' "$app/iOS" || fail 'Missing Mod Lab constructor marker'
        LC_ALL=C grep -aFq 'Metadata update enabled for debuggable assemblies' "$app/iOS" || fail 'Missing full Hot Reload implementation'
    fi
    python3 -B "$joint" embed "$AIRSPIRE_JOINT_DIR" "$app"
fi
stage=device-bundle
plutil -lint "$app/Info.plist"
[[ "$(plutil -extract CFBundleVersion raw "$app/Info.plist")" == "$expected_build_version" ]] || fail 'built CFBundleVersion does not match the visible build label'
bin=$(plutil -extract CFBundleExecutable raw "$app/Info.plist")
[[ "$bin" =~ ^[[:alnum:]_.-]+$ && "$bin" != '.' && "$bin" != '..' ]] || fail 'unsafe executable name'
[[ -f "$app/$bin" && ! -L "$app/$bin" ]] || fail 'app executable missing'
[[ "$(xcrun lipo -archs "$app/$bin")" == arm64 ]] || fail 'expected an arm64-only device executable'
xcrun vtool -show-build -arch arm64 "$app/$bin" > "$work/vtool.txt"
grep -Eq '^[[:space:]]*platform[[:space:]]+IOS[[:space:]]*$' "$work/vtool.txt" || fail 'Mach-O target is not iOS device'
stage=archive
# Stable order and ZIP metadata for the same inputs. No claim of bit-identical .NET outputs.
ipa="$work/M24PinnedInterpreter-unsigned.ipa"
python3 -B - "$app" "$ipa" <<'PY'
from pathlib import Path
from os import environ
from stat import S_IFREG, S_IXUSR
from sys import argv
from zipfile import ZIP_DEFLATED, ZIP_STORED, ZipFile, ZipInfo
app = Path(argv[1])
# The sideloader failed to inflate AirspireEngine in a CRC-valid r27 IPA.
# Let Actions compress the outer artifact instead for joint builds.
joint = bool(environ.get("AIRSPIRE_JOINT_DIR"))
method = ZIP_STORED if joint else ZIP_DEFLATED
with ZipFile(argv[2], "w", method, allowZip64=False) as archive:
    for path in sorted(app.rglob("*")):
        if path.is_symlink() or not (path.is_file() or path.is_dir()):
            raise SystemExit("Candidate bundle contains an unsupported special file")
        if path.is_dir():
            continue
        key = "Payload/" + app.name + "/" + path.relative_to(app).as_posix()
        entry = ZipInfo(key, (1980, 1, 1, 0, 0, 0))
        entry.create_system = 3
        executable = bool(path.stat().st_mode & S_IXUSR)
        if joint and (path == app / "iOS" or path.parent.name == path.name + ".framework"):
            executable = True
        entry.external_attr = (S_IFREG | (0o755 if executable else 0o644)) << 16
        archive.writestr(entry, path.read_bytes(), compress_type=method, compresslevel=6)
PY
stage=package-verification
python3 -B "$validator" "$ipa" --info-plist "$work/src/iOS/Info.plist" \
    --fixture "$fixture" --linked-netstandard-sha256 "$linked_hash" --report "$work/verify-report.json"
[[ -s "$work/verify-report.json" ]] || fail 'package validator report missing'
stage=deliverables
if [[ -n "${AIRSPIRE_JOINT_DIR:-}" ]]; then
    stage=joint-validation
    python3 -B "$joint" verify "$AIRSPIRE_JOINT_DIR" "$ipa" > "$work/joint-report.json"
    cat "$work/joint-report.json"
    mkdir -- "$output"
    cp "$ipa" "$output/AirspireLab.ipa"
    cp "$AIRSPIRE_JOINT_DIR/AirspireLab.zip" "$work/joint-report.json" "$work/verify-report.json" "$output/"
    (cd "$output" && shasum -a 256 AirspireLab.ipa AirspireLab.zip > SHA256SUMS && shasum -a 256 -c SHA256SUMS)
    printf 'BUILD END stage=ipa-packaging-and-verification elapsed=%ss\n' "$((SECONDS-started))"
    exit 0
fi
(cd "$work" && shasum -a 256 M24PinnedInterpreter-unsigned.ipa > M24PinnedInterpreter-unsigned.ipa.sha256)
(cd "$work/src/Generated/Right" && shasum -a 256 AirspirePair.zip > "$work/AirspirePair.zip.sha256")
mkdir -- "$output"
cp "$fixture" "$work/AirspirePair.zip.sha256" "$output/"
cp "$ipa" "$work/M24PinnedInterpreter-unsigned.ipa.sha256" "$work/verify-report.json" "$output/"
echo 'Verified candidate output written. App not signed, installed or launched by this script.'
printf 'BUILD END stage=ipa-packaging-and-verification elapsed=%ss\n' "$((SECONDS-started))"
