#!/usr/bin/env bash
set -euo pipefail
work=$1
python3 -B JointProbe/joint.py sdk "$work" "$2"
cp JointProbe/{Bindings,RuntimeChecks}.cs "$work/Entry/"
pwsh -NoProfile -File "$work/Prepare-Fixtures.ps1" -FixtureTarget net9.0
python3 -B JointProbe/joint.py samples "$work" "$work/Generated"
if [[ "${AIRSPIRE_DEVICE_FAMILY:-ipad}" == modlab ]]; then
    mkdir "$work/HarmonyFixture"
    cp JointProbe/ModInterop/{HarmonyFixture.cs,HarmonyFixture.csproj} "$work/HarmonyFixture/"
    (cd "$work" && dotnet build HarmonyFixture/HarmonyFixture.csproj -c Debug --configfile NuGet.Config -o "$work/harmony-fixture")
fi
mkdir "$work/Smoke"
cp JointProbe/{Smoke.csproj,Smoke.cs,ModelOrder.cs,PreloadTrace.cs,OverlayCache.cs,PreloadCacheTests.cs,CodeProbe.cs,GameCheck.cs,BindCheck.cs,BindingCheck.cs,InputCheck.cs,InputTests.cs,FrameRecorder.cs,RoomPolicy.cs,SaveZip.cs,DiagnosticZip.cs,LocalMods.cs,DllModAudit.cs,PortableMods.cs,ModCompatibility.cs,SavedPropertyFilter.cs,PortableStartup.cs} "$work/Smoke/"
cp "$work/Lab.cs" "$work/Generated/PinnedLoader.cs" "$work/Smoke/"
(
    cd "$work"
    dotnet build Smoke/Smoke.csproj -c Release --configfile NuGet.Config
    dotnet Smoke/bin/Release/net9.0/Smoke.dll "$work"
)
