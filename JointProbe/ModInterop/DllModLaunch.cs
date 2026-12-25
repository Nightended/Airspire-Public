#if AIRSPIRE_HARMONY_PROOF
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.Loader;
using Airspire.ModInterop;
using Godot;
using File = System.IO.File;

internal sealed class DllModLaunch
{
    internal const string HarmonyName = "Airspire-Harmony.bin";
    internal const string HarmonySha = DllModAudit.HarmonySha;
    internal const string ProofPassed = "HARMONY PROOF PASSED";
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private sealed record StagedModule(string Id, byte[] Image);
    private readonly StagedModule[] _modules;
    private readonly string _directory;
    private HarmonyUpdates? _updates;
    private Assembly? _harmony;

    private DllModLaunch(StagedModule[] modules, string directory)
    {
        _modules = modules;
        _directory = directory;
    }

    private static string ProofFile => Path.Combine(ProjectSettings.GlobalizePath("user://"), ".airspire-dll-proof");
    private static string ProofIdentity => Lab.Label + "\n" + HarmonySha + "\n" + OS.GetVersion();

    internal static void RecordProof(string result)
    {
        if (result.StartsWith(ProofPassed, StringComparison.Ordinal)) File.WriteAllText(ProofFile, ProofIdentity);
        else File.Delete(ProofFile);
    }

    internal static DllModLaunch Prepare(string docs, Dictionary<string, byte[]> images, Action<string> log)
    {
        if (!Host.ModLabEnabled || !MetadataUpdater.IsSupported || System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled ||
            !File.Exists(ProofFile) || File.ReadAllText(ProofFile) != ProofIdentity)
            throw new InvalidDataException("Run this build's Harmony probe successfully, then restart Mod Lab.");
        images["0Harmony"] = CodeProbe.Read(Path.Combine(docs, HarmonyName), 2331136, HarmonySha);
        var modules = DllModAudit.ReadPair(DllModAudit.PairPath(ProjectSettings.GlobalizePath("user://")));
        PatchGame(images["sts2"]);
        log("DLL MOD prepared BaseLib 3.4.10 and QuickRestart 2.0.0");
        return Stage(modules);
    }

    internal static DllModLaunch Stage(DllModAudit.RuntimeModule[] modules)
    {
        var directory = Directory.CreateTempSubdirectory("AirspireDllPair-").FullName;
        try
        {
            foreach (var mod in modules)
            {
                foreach (string path in mod.Resources)
                    if (Godot.FileAccess.FileExists("res://" + path) || ResourceLoader.HasCached("res://" + path))
                        throw new InvalidDataException("DLL Mod resource conflicts with a loaded path: " + path);
                string folder = Directory.CreateDirectory(Path.Combine(directory, mod.Id)).FullName;
                if (mod.Id == "BaseLib") MarkDebug(mod.Image, 0x10d154);
                File.WriteAllBytes(Path.Combine(folder, mod.Id + ".json"), mod.Manifest);
                File.WriteAllBytes(Path.Combine(folder, mod.Id + ".dll"), mod.Image);
                File.WriteAllBytes(Path.Combine(folder, mod.Id + ".pck"), mod.Pack);
            }
        }
        catch
        {
            foreach (var mod in modules)
            {
                string folder = Path.Combine(directory, mod.Id);
                if (!Directory.Exists(folder)) continue;
                foreach (string suffix in new[] { ".json", ".dll", ".pck" }) File.Delete(Path.Combine(folder, mod.Id + suffix));
                Directory.Delete(folder);
            }
            Directory.Delete(directory);
            throw;
        }
        return new DllModLaunch(modules.Select(mod => new StagedModule(mod.Id, mod.Image)).ToArray(), directory);
    }

    // The caller holds the verified v0.115.0 image after Airspire's normal iOS edits.
    internal static void PatchGame(byte[] image)
    {
        MarkDebug(image, 0xa19e5b);
        // Opt-in only: keep --nomods in the process arguments; this one loader may proceed.
        Replace(image, 0x43023a, "28e4540006", "2616000000");
        // The host pre-populates this loader with the explicit pair. Skip its bundle folder scan.
        Replace(image, 0x4302bb, "6f63500006", "2626160000");
        // The host's explicit launch choice is consent for this one run, without rewriting its saved setting.
        Replace(image, 0x10ad64, "7eed160004252d0326162a28e15000062a", "172a00000000000000000000000000002a");
        // Mod loading is local; replace the optional Workshop query with Task.CompletedTask.
        Replace(image, 0x430355, "28b5500006", "28fd0d000a");
    }

    private static void MarkDebug(byte[] image, int offset) =>
        Replace(image, offset, "080100020000000000", "080100070100000000");

    private static void Replace(byte[] image, int offset, string before, string after)
    {
        var expected = Convert.FromHexString(before);
        var changed = Convert.FromHexString(after);
        if (expected.Length != changed.Length || !image.AsSpan(offset, expected.Length).SequenceEqual(expected))
            throw new InvalidDataException("Unexpected DLL Mod input assembly layout.");
        changed.CopyTo(image, offset);
    }

    internal void Install(AssemblyLoadContext scope, Assembly game, byte[] gameImage, Action<string> log)
    {
        using var reflection = scope.EnterContextualReflection();
        HarmonyProof.CheckSharedStateReferences(scope, log);
        AppContext.SetData("MonoMod.DMDType", "cecil");
        _harmony = scope.LoadFromAssemblyName(new AssemblyName("0Harmony"));
        var assemblies = _modules.Select(mod => scope.LoadFromAssemblyPath(
            Path.Combine(_directory, mod.Id, mod.Id + ".dll"))).ToArray();
        var conversion = assemblies[0].GetType("BaseLib.Patches.UI.SceneConversionPatch", true)!.GetMethod("Postfix", Static)!;
        _updates = new HarmonyUpdates(_harmony, conversion);
        _updates.Register(game, gameImage);
        for (int i = 0; i < assemblies.Length; i++) _updates.Register(assemblies[i], _modules[i].Image);
        // BaseLib registers its own scripts from its initializer; QuickRestart does not.
        Godot.Bridge.ScriptManagerBridge.LookupScriptsInAssembly(assemblies[1]);

        var manager = Find(game, "ModManager");
        var fileIo = Activator.CreateInstance(Find(game, "ModManagerFileIo"));
        manager.GetField("_fileIo", Static)!.SetValue(null, fileIo);
        var mods = (ICollection)manager.GetField("_mods", Static)!.GetValue(null)!;
        if (mods.Count != 0) throw new InvalidDataException("Original ModManager already has a mod list.");
        var scan = manager.GetMethod("ReadModsInDirRecursive", Static)!;
        var source = Enum.ToObject(Find(game, "ModSource"), 1); // same local source as the pinned game's directory scan
        foreach (var mod in _modules)
        {
            scan.Invoke(null, new[] { Path.Combine(_directory, mod.Id), source, null });
            log("DLL MOD queued " + mod.Id);
        }
        if (mods.Count != _modules.Length) throw new InvalidDataException("Original ModManager did not discover the complete DLL pair.");
    }

    internal void VerifyLoaded(Assembly game, Action<string> log, Action<string> record)
    {
        var mods = (IEnumerable)Find(game, "ModManager").GetMethod("GetLoadedMods", Static)!.Invoke(null, null)!;
        var loaded = new HashSet<string>(StringComparer.Ordinal);
        foreach (object mod in mods)
        {
            var manifest = mod.GetType().GetField("manifest")!.GetValue(mod)!;
            loaded.Add((string)manifest.GetType().GetField("id")!.GetValue(manifest)!);
        }
        foreach (var module in _modules)
            record(module.Id + (loaded.Contains(module.Id) ? " loaded" : " not loaded"));
        if (!loaded.SetEquals(_modules.Select(mod => mod.Id)))
        {
            log("DLL MOD initialization incomplete; loaded=" + string.Join(",", loaded));
            throw new InvalidDataException("DLL Mod initialization incomplete. Restart Mod Lab.");
        }
        var harmony = _harmony!.GetType("HarmonyLib.Harmony", true)!;
        var patches = (IEnumerable)harmony.GetMethod("GetAllPatchedMethods", Static)!.Invoke(null, null)!;
        var info = harmony.GetMethod("GetPatchInfo", Static)!;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var target in patches)
        {
            var patch = info.Invoke(null, new[] { target });
            if (patch == null) continue;
            foreach (string owner in (IEnumerable)patch.GetType().GetProperty("Owners")!.GetValue(patch)!)
                counts[owner] = counts.GetValueOrDefault(owner) + 1;
        }
        if (_updates!.Refusal != null || counts.GetValueOrDefault("BaseLib") != 315 || counts.GetValueOrDefault("QuickRestart") != 4)
        {
            record("Patches incomplete");
            if (_updates.Refusal is { } refusal) log("DLL MOD patch refused / " + refusal);
            throw new InvalidDataException($"DLL Mod patches incomplete (BaseLib {counts.GetValueOrDefault("BaseLib")}/315, QuickRestart {counts.GetValueOrDefault("QuickRestart")}/4). Restart Mod Lab.");
        }
        log("DLL MOD ready BaseLib targets=315 QuickRestart targets=4");
    }

    private static Type Find(Assembly game, string type) => game.GetType("MegaCrit.Sts2.Core.Modding." + type, true)!;
}
#endif
