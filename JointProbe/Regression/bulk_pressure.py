"""Run the actual rewritten Harmony bridge on generated targets, without game files."""
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
PROJECT = """<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup>
<TargetFramework>net9.0</TargetFramework><OutputType>Exe</OutputType>
<AllowUnsafeBlocks>true</AllowUnsafeBlocks><Nullable>enable</Nullable>
<AssemblyName>AirspireHarmonyFixture</AssemblyName>
</PropertyGroup>
<ItemGroup>
<Reference Include="0Harmony"><HintPath>0Harmony.dll</HintPath></Reference>
<Reference Include="GodotSharp"><HintPath>GodotSharp.dll</HintPath></Reference>
</ItemGroup></Project>"""

PROGRAM = """
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Collections.Generic;
using System.Diagnostics;
using Airspire.ModInterop;
using HarmonyLib;

try {
AppContext.SetData("MonoMod.DMDType", "cecil");
var game = typeof(Targets).Assembly;
using var updates = new MethodDetour(game, File.ReadAllBytes(game.Location));
using var host = new HarmonyUpdates(typeof(Harmony).Assembly);
host.RegisterFixture(game, updates);
host.WatchProcessors(game, new[] { game }, true, () => {}, false);
bool fast = args[0] == "bulk";
if (fast) host.EnableBulk(game);
var h = new Harmony("airspire.bulk.test");
var clock = Stopwatch.StartNew();
var start = Process.GetCurrentProcess().PrivateMemorySize64;
var replacements = h.CreateClassProcessor(typeof(Scope)).Patch();
int count = Targets.All.Length;
int expected = fast ? (count + 15) / 16 : count;
if (updates.Generation != expected || replacements.Count != count)
    throw new Exception($"expected {expected} updates, got {updates.Generation}, methods={replacements.Count}");
for (int i = 0; i < count; i++)
    if ((int)Targets.All[i].Invoke(null,new object[] { 2 })! != i + 13)
        throw new Exception($"invisible redirect {i}");
Console.WriteLine($"{args[0]} methods={count} updates={updates.Generation} delta={updates.UpdateBytes} ms={clock.ElapsedMilliseconds} privateGrowth={Process.GetCurrentProcess().PrivateMemorySize64 - start}");
new Harmony("airspire.second").CreateClassProcessor(typeof(Mixed)).Patch();
if (updates.Generation != expected + 2 || Targets.M000(2) != 16 || Targets.M001(2) != 18)
    throw new Exception("multiple owners not synchronous");
h.CreateClassProcessor(typeof(WithCleanup)).Patch();
if (updates.Generation != expected + 4 || Targets.Other(0) != 1 || Targets.Another(1) != 2)
    throw new Exception("cleanup must see synchronous updates");
host.ModelsReady();
host.Reclaim();
if (host.Refusal != null || updates.Generation != expected + 4) throw new Exception("pending work");
Console.WriteLine("PASS owner isolation, cleanup and phase flush");

} catch(Exception e) { Console.Error.WriteLine(e); Environment.ExitCode = 1; }

[HarmonyPatch]
public static class Scope {
    static IEnumerable<MethodBase> TargetMethods() => Targets.All;
    static void Prefix(ref int value) => value++;
    static void Finalizer(ref int __result) => __result += 10;
}
[HarmonyPatch]
public static class Mixed {
    static IEnumerable<MethodBase> TargetMethods() => Targets.All.Take(2);
    static void Postfix(ref int __result) => __result *= 2;
}
[HarmonyPatch]
public static class WithCleanup {
    static IEnumerable<MethodBase> TargetMethods() => new[] {typeof(Targets).GetMethod("Other")!,typeof(Targets).GetMethod("Another")!};
    static void Prefix(ref int value) => value++;
    static void Cleanup() {}
}
public static class Targets {
    public static readonly MethodInfo[] All = typeof(Targets).GetMethods(BindingFlags.Public|BindingFlags.Static)
        .Where(m => m.Name.StartsWith("M")).OrderBy(m=>m.Name).ToArray();
    public static int Other(int value) => value;
    public static int Another(int value) => value;
    // METHODS
}
"""

def main(bridge, godot):
    with tempfile.TemporaryDirectory() as folder:
        work = Path(folder)
        shutil.copyfile(bridge, work / "0Harmony.dll")
        shutil.copyfile(godot, work / "GodotSharp.dll")
        for name in ["MethodDetour", "HarmonyUpdates", "HarmonyFixture", "PackedScenePostfix"]:
            shutil.copyfile(ROOT / "ModInterop" / (name + ".cs"), work / (name + ".cs"))
        shutil.copyfile(ROOT / "PortableStartup.cs", work / "PortableStartup.cs")
        (work / "Test.csproj").write_text(PROJECT, encoding="utf-8")
        methods = "\n".join(f"public static int M{i:03}(int value) => value + {i};" for i in range(385))
        (work / "Program.cs").write_text(PROGRAM.replace("// METHODS", methods), encoding="utf-8")
        subprocess.run(["dotnet", "build", "-c", "Debug", "--source", str(work)], cwd=work, check=True)
        for mode in ["sync", "bulk"]:
            subprocess.run(["dotnet", "bin/Debug/net9.0/AirspireHarmonyFixture.dll", mode],
                           cwd=work, env=dict(os.environ, DOTNET_MODIFIABLE_ASSEMBLIES="debug"), check=True)

if __name__ == "__main__":
    main(*sys.argv[1:])
