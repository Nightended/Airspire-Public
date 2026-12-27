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
    // Harmony creates HarmonySharedState dynamically with a classic mscorlib
    // reference. Resolve it through the same context before invoking Patch().
    internal static void CheckSharedStateReferences(AssemblyLoadContext scope, Action<string> log)
    {
        const string identity = "mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089";
        log("HARMONY resolving mscorlib for shared state");
        var facade = scope.LoadFromAssemblyName(new AssemblyName(identity));
        foreach (var type in new[] { typeof(object), typeof(byte), typeof(MethodBase), typeof(System.Collections.Generic.Dictionary<,>) })
            if (facade.GetType(type.FullName!, throwOnError: true) != type)
                throw new TypeLoadException("Unexpected Harmony type identity: " + type.FullName);
        log("HARMONY shared state references OK / " + facade.FullName);
    }

    [System.Diagnostics.CodeAnalysis.DynamicDependency(
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods, typeof(HarmonyProof))]
    internal static string Run(byte[] harmonyBytes, byte[] fixtureBytes, Action<string> log, bool requireInterpreter, Action<bool>? genericResult = null)
    {
        if (!MetadataUpdater.IsSupported)
            return "HARMONY BLOCKED / Mono metadata updates unavailable";
        if (requireInterpreter && System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled)
            return "HARMONY BLOCKED / Expected the iOS interpreter";

        // Start in a dedicated load context. No game or user Mod can become a target.
        var scope = new AssemblyLoadContext("AirspireHarmonyProof", isCollectible: false);
        scope.Resolving += ResolveProofReference;
        using var contextual = scope.EnterContextualReflection();
        using var targetFile = new MemoryStream(fixtureBytes, writable: false);
        var target = scope.LoadFromStream(targetFile);
        if (target.GetName().Name != "AirspireHarmonyFixture")
            throw new InvalidDataException("Unexpected synthetic Harmony input identity.");

        using var updates = new MethodDetour(target, fixtureBytes);
        var arithmetic = target.GetType("Airspire.HarmonyFixture.Arithmetic", true)!;
        var probe = arithmetic.GetMethod("MetadataProbe")!;
        if ((int)probe.Invoke(null, null)! != 3) throw new InvalidDataException("Unexpected metadata baseline.");
        log("HARMONY PROOF submitting IL-only metadata update");
        updates.ProbeConstant(probe);
        int observed = (int)probe.Invoke(null, null)!;
        log($"HARMONY PROOF ApplyUpdate returned, observed={observed}");
        if (observed != 5) throw new InvalidDataException("Metadata update did not change the method result.");
        log("HARMONY PROOF IL-only update passed 3 -> 5");
        var before = arithmetic.GetMethod("BeforeUpdate")!;
        var after = arithmetic.GetMethod("AfterUpdate")!;
        if ((int)before.Invoke(null, null)! != 7) throw new InvalidDataException("Unexpected update baseline.");
        var second = arithmetic.GetMethod("BatchBefore")!;
        int ReadSecond() => (int)second.Invoke(null, new object[] { 20 })!;
        if (ReadSecond() != 19) throw new InvalidDataException("Unexpected batch baseline.");
        log("HARMONY PROOF applying two synthetic redirects in one update");
        int generation = updates.Generation;
        updates.Redirect(new (MethodBase, IntPtr)[] {
            (second, MethodDetour.FunctionPointer(arithmetic.GetMethod("BatchAfter")!)),
            (before, MethodDetour.FunctionPointer(after))
        });
        if (updates.Generation != generation + 1 || (int)before.Invoke(null, null)! != 11 || ReadSecond() != 21)
            throw new InvalidDataException("Batched metadata update failed.");
        log("HARMONY PROOF batch passed methods=2 updates=1");
        log("HARMONY PROOF direct update passed 7 -> 11");
        CheckSharedStateReferences(scope, log);
        using var harmonyFile = new MemoryStream(harmonyBytes, writable: false);
        var harmony = scope.LoadFromStream(harmonyFile);
        if (harmony.GetName().Name != "0Harmony" || harmony.GetName().Version != new Version(2, 4, 2, 0))
            throw new InvalidDataException("Unexpected Harmony identity.");
        AppContext.SetData("MonoMod.DMDType", "cecil");
        var scenePostfix = typeof(HarmonyProof).GetMethod(nameof(ScenePostfix))!;
        using var host = new HarmonyUpdates(harmony, scenePostfix);
        host.RegisterFixture(target, updates);
        var method = arithmetic.GetMethod("Sum")!;
        // The generated replacement must resolve a type that exists only in the same load context.
        var offset = Activator.CreateInstance(target.GetType("Airspire.HarmonyFixture.Offset", true)!)!;
        int Read() => (int)method.Invoke(null, new object[] { 2, offset })!;
        if (Read() != 6) throw new InvalidDataException("Unexpected synthetic method result.");

        var instanceType = harmony.GetType("HarmonyLib.Harmony", true)!;
        var patchType = harmony.GetType("HarmonyLib.HarmonyMethod", true)!;
        const string proofOwner = "app.airspire.modlab.harmony-proof";
        var instance = Activator.CreateInstance(instanceType, proofOwner);
        var patch = instanceType.GetMethods().Single(info => info.Name == "Patch" &&
            info.GetParameters().Length == 5 && info.GetParameters()[0].ParameterType == typeof(MethodBase));
        object? Hook(string name) => Activator.CreateInstance(patchType,
            typeof(HarmonyProof).GetMethod(name, BindingFlags.Static | BindingFlags.Public)!);
        patch.Invoke(instance, new[] { method, null, Hook(nameof(Postfix)), null, null });
        if (Read() != 18) throw new InvalidDataException("Harmony postfix was not applied.");
        patch.Invoke(instance, new[] { method, Hook(nameof(Prefix)), null, null, null });
        if (Read() != 24) throw new InvalidDataException("Harmony prefix did not preserve the earlier postfix.");
        log("HARMONY PROOF managed replacement passed 6 -> 18 -> 24");
        log("HARMONY PROOF protected internal virtual getter passed");
        int backgroundResult = Task.Run(() => (int)target.GetType("Airspire.HarmonyFixture.Arithmetic", true)!
            .GetMethod("Sum")!.Invoke(null, new object[] { 2, offset })!).GetAwaiter().GetResult();
        if (backgroundResult != 24) throw new InvalidDataException("Harmony update was not visible on the worker thread.");
        log("HARMONY PROOF worker thread saw the managed replacement");
        // Use the bridge's real PatchAll boundaries and two distinct owners.
        // The second patch must become visible before the outer batch ends.
        var batch = (Action<bool>)harmony.GetType("HarmonyLib.HostDetour", true)!.GetField("Batch")!.GetValue(null)!;
        var compose = arithmetic.GetMethod("BatchAfter")!;
        int Composed() => (int)compose.Invoke(null, new object[] { 2 })!;
        int initial = updates.Generation;
        batch(true);
        try
        {
            patch.Invoke(instance, new[] { compose, null, Hook(nameof(Postfix)), null, null });
            if (updates.Generation != initial) throw new InvalidDataException("Premature batch update.");
            var other = Activator.CreateInstance(instanceType, proofOwner + ".second");
            patch.Invoke(other, new[] { compose, null, Hook(nameof(Postfix)), null, null });
            if (Composed() != 27) throw new InvalidDataException("Repeated Harmony target lost an owner.");
        }
        finally { batch(false); }
        host.ModelsReady();
        host.ModelsReady();
        host.SceneReady();
        host.SceneReady();
        if (updates.Generation != initial + 1 || Composed() != 27)
            throw new InvalidDataException("Repeated flush modified Harmony state.");
        log("HARMONY PROOF repeated target and idempotent phase flush passed");
        using var scene = new PackedScene();
        var source = new Node { Name = "Original" };
        try
        {
            if (scene.Pack(source) != Error.Ok) throw new InvalidDataException("Could not pack the synthetic scene.");
        }
        finally { source.Free(); }
        CheckRoot(scene.Instantiate(), "baseline", false, log);
        var sceneHook = Activator.CreateInstance(patchType, scenePostfix);
        log($"HARMONY PROOF installing PackedScene postfix token={scenePostfix.MetadataToken:X8}");
        patch.Invoke(instance, new[] { PackedScenePostfix.Target, null, sceneHook, null, null });
        CheckRoot(scene.Instantiate<Label>(), "patched", true, log);
        // Harmony's MethodInfo overload compares reflection wrappers again on
        // removal. Scope removal to this method, patch kind and proof owner.
        var kind = harmony.GetType("HarmonyLib.HarmonyPatchType", true)!;
        var unpatch = instanceType.GetMethod("Unpatch", new[] { typeof(MethodBase), kind, typeof(string) })!;
        log("HARMONY PROOF removing PackedScene postfix by owner");
        unpatch.Invoke(instance, new object[] { PackedScenePostfix.Target, Enum.Parse(kind, "Postfix"), proofOwner });
        CheckRoot(scene.Instantiate(), "removed", false, log);
        log("HARMONY PROOF PackedScene postfix converted the root and cleared cleanly");
        // Optional capability in the isolated fixture only. A runtime lacking
        // generic EnC can still run ordinary mods after the required proof.
        bool generic = false;
        try
        {
            var busType = target.GetType("Airspire.HarmonyFixture.Bus", true)!;
            var bus = Activator.CreateInstance(busType);
            var send = busType.GetMethod("Send")!;
            MethodInfo Close(string name) => send.MakeGenericMethod(target.GetType("Airspire.HarmonyFixture." + name, true)!);
            var a = Close("FirstPacket");
            var b = Close("SecondPacket");
            var otherPacket = Close("OtherPacket");
            int Send(MethodInfo spec, int length)
            {
                var args = new object?[] { 5, Activator.CreateInstance(spec.GetGenericArguments()[0]), null };
                int result = (int)spec.Invoke(bus, args)!;
                if ((int)args[2]! != length) throw new InvalidDataException("Generic out parameter mismatch.");
                return result;
            }
            int previous = updates.Generation;
            try
            {
                patch.Invoke(instance, new[] { send.MakeGenericMethod(typeof(string)), Hook(nameof(Prefix)), null, null, null });
                throw new InvalidDataException("Unsupported generic was accepted.");
            }
            catch (TargetInvocationException ex) when (ex.GetBaseException() is NotSupportedException) { }
            if (host.Refusal != null || updates.Generation != previous)
                throw new InvalidDataException("Preflight rejection contaminated the patch session.");
            patch.Invoke(instance, new[] { a, Hook(nameof(Prefix)), null, null, null });
            if (Send(a, 7) != 7 || Send(b, 6) != 6) throw new InvalidDataException("First route failed.");
            patch.Invoke(instance, new[] { b, null, Hook(nameof(Postfix)), null, null });
            if (Send(a, 7) != 7 || Send(b, 6) != 18 || Send(otherPacket, 6) != 6)
                throw new InvalidDataException("Generic route isolation failed.");
            unpatch.Invoke(instance, new object[] { a, Enum.Parse(kind, "Prefix"), proofOwner });
            if (Send(a, 5) != 5 || Send(b, 6) != 18 || Send(otherPacket, 6) != 6)
                throw new InvalidDataException("Generic owner removal failed.");
            generic = true;
            log("HARMONY PROOF generic dispatch passed routes=2 fallback=1 isolated=1 unpatch=1");
        }
        catch (Exception ex)
        {
            log("HARMONY PROOF generic unavailable " + ex.GetBaseException().GetType().Name + " " + ex.GetBaseException().Message);
            if (!requireInterpreter) throw;
        }
        genericResult?.Invoke(generic);
        return generic ? "HARMONY PROOF PASSED / 6 -> 18 -> 24"
            : "HARMONY PROOF PASSED / generic redirects unavailable";
    }

    private static Assembly? ResolveProofReference(AssemblyLoadContext _, AssemblyName name)
    {
        foreach (var known in new[] { typeof(HarmonyProof).Assembly, typeof(Node).Assembly })
            if (known.FullName == name.FullName) return known;
        return null;
    }

    private static void CheckRoot(Node node, string phase, bool converted, Action<string> log)
    {
        if (node == null) throw new InvalidDataException($"PackedScene {phase} returned null.");
        try
        {
            string name = node.Name.ToString();
            string observed = $"PackedScene {phase} type={node.GetType().FullName} name={name}";
            log("HARMONY PROOF " + observed);
            if (node.GetType() != (converted ? typeof(Label) : typeof(Node)) ||
                name != (converted ? "Converted" : "Original"))
                throw new InvalidDataException("Unexpected synthetic root: " + observed);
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
