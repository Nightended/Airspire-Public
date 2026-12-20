#!/usr/bin/env bash
# Same Godot editor as the export, but a separate project with no reference to the fixture.
set -euo pipefail
trap 'printf "Desktop script check failed at line %s\n" "$LINENO" >&2' ERR
[[ $# == 3 && -x "$1" && -d "$2" && ! -e "$3" ]]
editor=$1
packs=$2
root=$3
mkdir -p "$root/fixture" "$root/host"
cp "$packs/global.json" "$root/"
cp JointProbe/RoundNode.cs "$root/fixture/"
cp JointProbe/{DesktopRound,RoundTrip}.cs "$root/host/"
for target in fixture host; do
    dir="$root/$target"
    name="AirspireRound$target"
    cat > "$dir/$name.csproj" <<'EOF'
<Project Sdk="Godot.NET.Sdk/4.5.1">
  <PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup>
</Project>
EOF
    cat > "$dir/project.godot" <<EOF
config_version=5
[application]
config/name="$name"
config/features=PackedStringArray("4.5", "C#")
run/main_scene="res://Main.tscn"
[dotnet]
project/assembly_name="$name"
EOF
    echo "Generating Godot scripts: $target"
    (cd "$dir" && dotnet build "$name.csproj" -c Debug -v:minimal)
done
dll="$root/fixture/.godot/mono/temp/bin/Debug/AirspireRoundfixture.dll"
test -s "$dll"
test ! -e "$root/host/.godot/mono/temp/bin/Debug/AirspireRoundfixture.dll"
# Supply the resource path only after the host has compiled. Host cannot generate this class.
cp JointProbe/RoundNode.cs "$root/host/"
cat > "$root/host/Main.tscn" <<'EOF'
[gd_scene load_steps=2 format=3]
[ext_resource type="Script" path="res://DesktopRound.cs" id="1_script"]
[node name="Round" type="Node"]
script = ExtResource("1_script")
EOF
"$editor" --headless --path "$root/host" --quit-after 300 -- "$dll" "$packs/A.pck" "$packs/B.pck" 2>&1 | tee "$root/direct.log"
grep -Fxq 'AIRSPIRE DESKTOP DIRECT A-B-A OK' "$root/direct.log"
