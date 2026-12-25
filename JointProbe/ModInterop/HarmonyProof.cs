using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.Loader;
using System.Threading.Tasks;
using Godot;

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
        scope.Resolving += ResolveProofReference;
        using var contextual = scope.EnterContextualReflection();
        using var harmonyFile = new MemoryStream(harmonyBytes, writable: false);
        using var targetFile = new MemoryStream(fixtureBytes, writable: false);
        var harmony = scope.LoadFromStream(harmonyFile);
        var target = scope.LoadFromStream(targetFile);
        if (harmony.GetName().Name != "0Harmony" || harmony.GetName().Version != new Version(2, 4, 2, 0) ||
            target.GetName().Name != "AirspireHarmonyFixture")
            throw new InvalidDataException("Unexpected synthetic Harmony input identity.");

        AppContext.SetData("MonoMod.DMDType", "cecil");
        var scenePostfix = typeof(HarmonyProof).GetMethod(nameof(ScenePostfix))!;
        using var host = new HarmonyUpdates(harmony, scenePostfix);
        log("HARMONY PROOF registering synthetic metadata delta");
        var updates = host.Register(target, fixtureBytes);
        var arithmetic = target.GetType("Airspire.HarmonyFixture.Arithmetic", true)!;
        var before = arithmetic.GetMethod("BeforeUpdate")!;
        var after = arithmetic.GetMethod("AfterUpdate")!;
        if ((int)before.Invoke(null, null)! != 7) throw new InvalidDataException("Unexpected update baseline.");
        log("HARMONY PROOF applying direct synthetic update");
        updates.Redirect(new (MethodBase, IntPtr)[] { (before, MethodDetour.FunctionPointer(after)) });
        if ((int)before.Invoke(null, null)! != 11) throw new InvalidDataException("Direct metadata update failed.");
        log("HARMONY PROOF direct update passed 7 -> 11");
        var method = arithmetic.GetMethod("Sum")!;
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
        int backgroundResult = Task.Run(() => (int)target.GetType("Airspire.HarmonyFixture.Arithmetic", true)!
            .GetMethod("Sum")!.Invoke(null, new object[] { 2, offset })!).GetAwaiter().GetResult();
        if (backgroundResult != 24) throw new InvalidDataException("Harmony update was not visible on the worker thread.");
        log("HARMONY PROOF worker thread saw the managed replacement");
        using var scene = new PackedScene();
        var source = new Node { Name = "Original" };
        try
        {
            if (scene.Pack(source) != Error.Ok) throw new InvalidDataException("Could not pack the synthetic scene.");
        }
        finally { source.Free(); }
        CheckRoot(scene.Instantiate(), converted: false);
        patch.Invoke(instance, new[] { PackedScenePostfix.Target, null, Hook(nameof(ScenePostfix)), null, null });
        CheckRoot(scene.Instantiate<Label>(), converted: true);
        var unpatch = instanceType.GetMethod("Unpatch", new[] { typeof(MethodBase), typeof(MethodInfo) })!;
        unpatch.Invoke(instance, new object[] { PackedScenePostfix.Target, scenePostfix });
        CheckRoot(scene.Instantiate(), converted: false);
        log("HARMONY PROOF PackedScene postfix converted the root and cleared cleanly");
        return "HARMONY PROOF PASSED / 6 -> 18 -> 24";
    }

    private static Assembly? ResolveProofReference(AssemblyLoadContext _, AssemblyName name)
    {
        foreach (var known in new[] { typeof(HarmonyProof).Assembly, typeof(Node).Assembly })
            if (known.FullName == name.FullName) return known;
        return null;
    }

    private static void CheckRoot(Node node, bool converted)
    {
        try
        {
            if ((node is Label) != converted || node.Name.ToString() != (converted ? "Converted" : "Original"))
                throw new InvalidDataException("Unexpected synthetic PackedScene root.");
        }
        finally { node.Free(); }
    }

    public static void Prefix(ref int value) => value += 2;
    public static void Postfix(ref int __result) => __result *= 3;
    public static void ScenePostfix(PackedScene __instance, ref Node __result)
    {
        __result.Free();
        __result = new Label { Name = "Converted" };
    }
}
