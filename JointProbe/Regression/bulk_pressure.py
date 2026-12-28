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
bool fast = args[0] != "sync";
if (fast) host.EnableBulk(game);
var h = new Harmony("airspire.bulk.test");
var clock = Stopwatch.StartNew();
var start = Process.GetCurrentProcess().PrivateMemorySize64;
int applied;
if (args[0] is "direct" or "throw")
{
    for (int i = 0; i < Targets.All.Length; i++)
        if ((int)typeof(StaticTargets).GetMethod(Targets.All[i].Name)!.Invoke(null, new object[]{2})! != i + 13)
            throw new Exception("static weaving mismatch");
    if (updates.Generation != 0) throw new Exception("static update");
    Console.WriteLine($"PASS static methods={Targets.All.Length} updates=0");
    var marker = game.GetType("Airspire.StartupHooks", true)!;
    var observe = host.StartupObserver(marker);
    marker.GetField("Signal")!.SetValue(null, observe);
    System.Threading.Tasks.Task.Run(() => observe("audit", true)).GetAwaiter().GetResult();
    try { applied = DirectLoop.Run(h, args[0] == "throw"); }
    catch (InvalidOperationException ex) when (ex.Message == "intentional")
    {
        if (updates.Generation != 1 || Targets.M000(2) != 13) throw new Exception("missing finally");
        h.Patch(Targets.All[1], new HarmonyMethod(typeof(Scope).GetMethod("Prefix")!));
        if (updates.Generation != 2 || Targets.M001(2) != 4) throw new Exception("leaked scope");
        Console.WriteLine("PASS exceptional exit and immediate visibility");
        return;
    }
}
else applied = h.CreateClassProcessor(typeof(Scope)).Patch().Count;
int count = Targets.All.Length;
int expected = args[0] == "direct" ? (count + 31) / 32 : fast ? (count + 15) / 16 : count;
if (updates.Generation != expected || applied != count)
    throw new Exception($"expected {expected} updates, got {updates.Generation}, methods={applied}");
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
if (!Harmony.GetPatchInfo(Targets.All[0]).Owners.Contains("airspire.bulk.test"))
    throw new Exception("lost patch owner");
h.Unpatch(Targets.All[0], HarmonyPatchType.All, "airspire.bulk.test");
if (Targets.M000(2) != 4 || Harmony.GetPatchInfo(Targets.All[0]).Owners.Contains("airspire.bulk.test"))
    throw new Exception("owner unpatch");
Console.WriteLine("PASS owner isolation, cleanup, phase flush and unpatch");

} catch(Exception e) { Console.Error.WriteLine(e); Environment.ExitCode = 1; }

[HarmonyPatch]
public static class Scope {
    static IEnumerable<MethodBase> TargetMethods() => Targets.All;
    public static void Prefix(ref int value) => value++;
    public static void Finalizer(ref int __result) => __result += 10;
}
[HarmonyPatch]
public static class Mixed {
    static IEnumerable<MethodBase> TargetMethods() => Targets.All.Take(2);
    static void Postfix(ref int __result) => __result *= 2;
}
[HarmonyPatch]
public static class WithCleanup {
    static IEnumerable<MethodBase> TargetMethods() => new[] {typeof(Targets).GetMethod("Other")!,typeof(Targets).GetMethod("Another")!};
    public static void Prefix(ref int value) => value++;
    static void Cleanup() {}
}
public static class DirectLoop {
    public static IEnumerable<CodeInstruction> Identity(IEnumerable<CodeInstruction> instructions) => instructions;
    public static int Run(Harmony h, bool fail) {
        var transformer = new HarmonyMethod(typeof(DirectLoop).GetMethod("Identity")!);
        var prefix = new HarmonyMethod(typeof(Scope).GetMethod("Prefix")!);
        var final = new HarmonyMethod(typeof(Scope).GetMethod("Finalizer")!);
        foreach (var target in Targets.All) {
            h.Patch(target, prefix, null, transformer, final);
            if (fail) throw new InvalidOperationException("intentional");
        }
        return Targets.All.Length;
    }
}
public static class StaticTargets {
    // METHODS
}
public static class Targets {
    public static readonly MethodInfo[] All = typeof(Targets).GetMethods(BindingFlags.Public|BindingFlags.Static)
        .Where(m => m.Name.StartsWith("M")).OrderBy(m=>m.Name).ToArray();
    public static int Other(int value) => value;
    public static int Another(int value) => value;
    // METHODS
}
"""

def main(bridge, godot, weaver=None):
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
        for mode in (["sync", "bulk", "direct", "throw"] if weaver else ["sync", "bulk"]):
            if mode == "direct":
                target = work / "bin/Debug/net9.0/AirspireHarmonyFixture.dll"
                subprocess.run(["dotnet", str(Path(weaver).resolve()), "--weave-startup",
                                str(target), "woven.dll", str(target.parent)], cwd=work, check=True)
                shutil.copyfile(work / "woven.dll", target)
            subprocess.run(["dotnet", "bin/Debug/net9.0/AirspireHarmonyFixture.dll", mode],
                           cwd=work, env=dict(os.environ, DOTNET_MODIFIABLE_ASSEMBLIES="debug"), check=True)

if __name__ == "__main__":
    main(*sys.argv[1:])
