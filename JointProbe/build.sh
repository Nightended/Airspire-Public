#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
export AIRSPIRE_DEVICE_FAMILY="${AIRSPIRE_DEVICE_FAMILY:-modlab}"
case "$AIRSPIRE_DEVICE_FAMILY" in
    ipad|universal|modlab) ;;
    *) echo 'AIRSPIRE_DEVICE_FAMILY must be ipad, universal or modlab' >&2; exit 1 ;;
esac
[[ $# == 1 && "$1" == /* && ! -e "$1" && "$(uname -s)" == Darwin ]]
export AIRSPIRE_LINK_INVENTORY=true
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
export AIRSPIRE_JOINT_DIR="$work"
clang -std=c11 -Wall -Wextra -Werror JointProbe/TestMonoEntry.c -o "$work/check-entry"
"$work/check-entry"
mkdir "$work"/{Entry,Fixture}
for file in Prepare-Fixtures.ps1 PinnedLoader.cs.in NuGet.Config Entry/Pair.cs Entry/Pair.csproj Fixture/ProbeMath.cs Fixture/ProbeMath.csproj; do
    [[ -s "InterpreterProbe/$file" && ! -L "InterpreterProbe/$file" ]]
    cp "InterpreterProbe/$file" "$work/$file"
done
printf '%s\n' '{"sdk":{"version":"9.0.313","rollForward":"disable","workloadVersion":"9.0.313"}}' > "$work/global.json"
if [[ "${AIRSPIRE_NATIVE:-}" == true ]]; then
    python3 -B JointProbe/build_astc.py "$work"
    python3 -B JointProbe/native_preflight.py --fetch --folder "$work/native"
fi
if [[ "${AIRSPIRE_INCREMENTAL:-}" == true && "${AIRSPIRE_NATIVE:-}" == false ]]; then
    python3 -B JointProbe/incremental.py build "$1"
else
    bash csharp-probe-build.sh
    bash InterpreterProbe/build-unsigned-ios.sh InterpreterProbe "$1" InterpreterProbe/verify_m24_ipa.py
fi
pwsh -NoProfile -File JointProbe/Verify-DriveApi.ps1 "$1/AirspireLab.ipa"
