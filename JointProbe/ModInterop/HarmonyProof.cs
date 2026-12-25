using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.Loader;

namespace Airspire.ModInterop;

internal static class HarmonyProof
{
    [System.Diagnostics.CodeAnalysis.DynamicDependency(
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods, typeof(HarmonyProof))]
    internal static string Run(byte[] harmonyBytes, byte[] fixtureBytes, Action<string> log, bool requireInterpreter)
    {
        if (!MetadataUpdater.IsSupported)
            return "HARMONY BLOCKED / Mono metadata updates unavailable";
        if (requireInterpreter && System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled)
            return "HARMONY BLOCKED / Expected the iOS interpreter";

        // Start in a dedicated load context. No game or user Mod can become a target.
        var scope = new AssemblyLoadContext("AirspireHarmonyProof", isCollectible: false);
        using var contextual = scope.EnterContextualReflection();
        using var harmonyFile = new MemoryStream(harmonyBytes, writable: false);
        using var targetFile = new MemoryStream(fixtureBytes, writable: false);
        var harmony = scope.LoadFromStream(harmonyFile);
        var target = scope.LoadFromStream(targetFile);
        if (harmony.GetName().Name != "0Harmony" || harmony.GetName().Version != new Version(2, 4, 2, 0) ||
            target.GetName().Name != "AirspireHarmonyFixture")
            throw new InvalidDataException("Unexpected synthetic Harmony input identity.");

        AppContext.SetData("MonoMod.DMDType", "cecil");
        using var host = new HarmonyUpdates(harmony);
        host.Register(target, fixtureBytes);
        var method = target.GetType("Airspire.HarmonyFixture.Arithmetic", true)!.GetMethod("Sum")!;
        // The generated replacement must resolve a type that exists only in the same load context.
        var offset = Activator.CreateInstance(target.GetType("Airspire.HarmonyFixture.Offset", true)!)!;
        int Read() => (int)method.Invoke(null, new object[] { 2, offset })!;
        if (Read() != 6) throw new InvalidDataException("Unexpected synthetic method result.");

        var instanceType = harmony.GetType("HarmonyLib.Harmony", true)!;
        var patchType = harmony.GetType("HarmonyLib.HarmonyMethod", true)!;
        var instance = Activator.CreateInstance(instanceType, "app.airspire.modlab.harmony-proof");
        var patch = instanceType.GetMethods().Single(info => info.Name == "Patch" &&
            info.GetParameters().Length == 5 && info.GetParameters()[0].ParameterType == typeof(MethodBase));
        object? Hook(string name) => Activator.CreateInstance(patchType,
            typeof(HarmonyProof).GetMethod(name, BindingFlags.Static | BindingFlags.Public)!);
        patch.Invoke(instance, new[] { method, null, Hook(nameof(Postfix)), null, null });
        if (Read() != 18) throw new InvalidDataException("Harmony postfix was not applied.");
        patch.Invoke(instance, new[] { method, Hook(nameof(Prefix)), null, null, null });
        if (Read() != 24) throw new InvalidDataException("Harmony prefix did not preserve the earlier postfix.");
        log("HARMONY PROOF managed replacement passed 6 -> 18 -> 24");
        return "HARMONY PROOF PASSED / 6 -> 18 -> 24";
    }

    public static void Prefix(ref int value) => value += 2;
    public static void Postfix(ref int __result) => __result *= 3;
}
