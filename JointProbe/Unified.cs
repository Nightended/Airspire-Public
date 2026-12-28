using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using Godot;
using Godot.Bridge;

internal static partial class CodeProbe
{
    const string Portrait = "MegaCrit.sts2.Core.Nodes.TopBar.NTopBarPortrait";
    const string PortraitPath = "res://src/Core/Nodes/TopBar/NTopBarPortrait.cs";

    internal static string Unified(string docs, string sdk, Action<string> log)
    {
        if (!MonoEntry.Ready) throw new InvalidOperationException("NO CALLBACKS");
        if (!Attempts.Add(9)) return "Restart to repeat Unified";
        var api = typeof(Node).Assembly;
        var host = typeof(ManagedProbe).Assembly;
        log($"ENGINE api={api.FullName} mvid={api.ManifestModule.ModuleVersionId} host={host.FullName}");
        var hostContext = AssemblyLoadContext.GetLoadContext(host);
        log($"CONTEXT api={AssemblyLoadContext.GetLoadContext(api)?.Name} host={hostContext?.Name}");
        if (hostContext?.LoadFromAssemblyName(api.GetName()) != api ||
            typeof(ManagedProbe).BaseType != typeof(Control) || typeof(RoundNode).BaseType != typeof(Node))
            throw new InvalidDataException("HOST IDENTITY");
        var parent = ((SceneTree)Engine.GetMainLoop()).CurrentScene as ManagedProbe;
        if (parent == null || !parent.IsInsideTree()) throw new InvalidDataException("HOST SCENE");

        log("SYNTH begin");
        ulong previous = 0;
        for (int i = 0; i < 2; ++i)
        {
            var node = new RoundNode { Marker = 32 + i };
            long challenge = Random.Shared.Next(1, int.MaxValue);
            int count = 0;
            long sender = 0, reply = 0;
            node.SetMeta("challenge", challenge);
            node.RoundProof += (id, value) => { count++; sender = id; reply = value; };
            previous = Cycle(parent, node, typeof(RoundNode), previous, log, () => {
                VerifyScript(node, typeof(RoundNode), "res://RoundNode.cs", log);
                if (count != 1 || sender != (long)node.GetInstanceId() ||
                    reply != (challenge ^ node.Marker ^ sender) || node.GetMeta("round_order").AsString() != "ER")
                    throw new InvalidDataException("SIGNAL");
            });
        }
        log("SYNTH OK x2");
        var type = Identity(docs, sdk, log);
        var game = type.Assembly;
        if (Godot.FileAccess.FileExists(PortraitPath) ||
            !ProjectSettings.LoadResourcePack(Path.Combine(Path.GetDirectoryName(sdk)!, "AirspireScripts.pck"), false) ||
            !Godot.FileAccess.FileExists(PortraitPath))
            throw new InvalidDataException("SCRIPT PATH PACK");
        ScriptManagerBridge.LookupScriptsInAssembly(game);
        log("GAME registered / " + PortraitPath);
        for (int i = 0; i < 2; ++i)
        {
            log("GAME construct " + Portrait + (i == 0 ? " via CLR" : " via Godot"));
            var node = i == 0 ? (Control)Activator.CreateInstance(type)! : CreateFromPath();
            previous = Cycle(parent, node, type, previous, log, () => {
                VerifyScript(node, type, PortraitPath, log);
            });
        }
        return "MONO SHARED OK   SIGNAL x2\nPORTRAIT ERX x2   FREE OK\nNo game startup";
    }

    // Safe for the local binding test. No native API calls and no script registration.
#if AIRSPIRE_HARMONY_PROOF
    private static DllModLaunch? dllModLaunch;
#endif

    internal static Type Identity(string docs, string sdk, Action<string> log, bool interpreterBoot = false, int ordinaryLimit = 2,
        bool loadDllPair = false, bool includeQuickRestart = true, bool baseLib = true, string[]? extra = null, bool fastModStartup = true, bool guardShaders = false)
    {
        var api = typeof(Node).Assembly;
        CheckBridge();
        var files = Inputs(docs,sdk);
        var blocked = new System.Collections.Generic.HashSet<string>();
        Scan(files,log,blocked);
        if (blocked.Count != 6 || !blocked.Contains(Game)) throw new InvalidDataException("INITIALIZER PROFILE");
        // Keep the game and private dependencies isolated, but return the actual engine API.
        if (interpreterBoot)
        {
            // Inputs owns this byte array. No patched DLL is written to disk.
            SkipDesktopJitWarmup(files[Game]);
            LimitRequests(files[Game],ordinaryLimit);
            RouteTestQuit(files[Game],ordinaryLimit);
            PreferRunResources(files[Game],ordinaryLimit);
            RefreshCardMaterials(files[Game],ordinaryLimit);
            SkipDesktopSystemInfo(files[Game]);
            if (loadDllPair && guardShaders)
            {
                PreserveShaderOwners(files[Game]);
                log("BOOT shared shader lifetime guard verified");
            }
            log("BOOT interpreter: skipped desktop system info (verified)");
            log("CARD material cache refresh verified 4/4");
            log("BOOT interpreter: skipped PrewarmJit call (verified)");
            log($"PRELOAD ordinary request limit={ordinaryLimit} verified");
            log("PRELOAD PRIORITY RunSet before CommonAssets verified");
            log("QUIT iOS test exit route verified");
        }
        files.Remove(Api);
#if AIRSPIRE_HARMONY_PROOF
        var gameImage = files[Game];
        if (loadDllPair && interpreterBoot) dllModLaunch = DllModLaunch.Prepare(docs, files, log, includeQuickRestart, baseLib, extra ?? Array.Empty<string>(), fastModStartup);
        else if (loadDllPair) throw new InvalidDataException("DLL Mod runtime requires the iOS Mod Lab.");
#else
        if (loadDllPair) throw new InvalidDataException("DLL Mod runtime requires the iOS Mod Lab.");
#endif
        var scope = new Scope(files, api);
        var game = scope.LoadFromAssemblyName(new AssemblyName(Game));
        var type = game.GetType(Portrait,true)!;
        if (type.Assembly != game || type.BaseType != typeof(Control) ||
            scope.LoadFromAssemblyName(api.GetName()) != api || type.TypeInitializer != null ||
            type.GetCustomAttribute<ScriptPathAttribute>()?.Path != PortraitPath)
            throw new InvalidDataException("GAME IDENTITY");
        if (interpreterBoot)
        {
            var launcher = (ManagedProbe)((SceneTree)Engine.GetMainLoop()).CurrentScene;
            launcher.RestoreGameRelease(docs, game);
        }
        log($"GAME shared API verified {game.FullName} mvid={game.ManifestModule.ModuleVersionId}");
#if AIRSPIRE_HARMONY_PROOF
        dllModLaunch?.Install(scope, game, gameImage, log, fastModStartup);
#endif
        return type;
    }

    static Control CreateFromPath()
    {
        var script = ResourceLoader.Load<Script>(PortraitPath)
            ?? throw new InvalidDataException("SCRIPT LOAD");
        using var value = script.Call("new");
        var result = value.AsGodotObject();
        if (result is Control control) return control;
        if (result is Node stray) stray.Free();
        throw new InvalidDataException("SCRIPT NEW");
    }

    // Exported host scripts can be virtual resources. Check both live maps.
    // The external script additionally has an explicit resource in the path pack.
    static void VerifyScript(Node node, Type expected, string path, Action<string> log)
    {
        const BindingFlags stat = BindingFlags.Static | BindingFlags.NonPublic;
        const BindingFlags inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        using var value = node.GetScript();
        var script = value.AsGodotObject() as Script;
        bool virtualHost = expected == typeof(RoundNode) && string.IsNullOrEmpty(script?.ResourcePath);
        if (script == null || script.NativeInstance == IntPtr.Zero || (!virtualHost && script.ResourcePath != path))
            throw new InvalidDataException("SCRIPT RESOURCE " + script?.ResourcePath);
        var bridge = typeof(ScriptManagerBridge);
        var byScript = bridge.GetField("_scriptTypeBiMap", stat)!.GetValue(null)!;
        var byPath = bridge.GetField("_pathTypeBiMap", stat)!.GetValue(null)!;
        var bound = byScript.GetType().GetMethod("GetScriptType", inst)!.Invoke(byScript,
            new object[] { script.NativeInstance });
        object?[] args = { path, null };
        if (!ReferenceEquals(bound, expected) ||
            byPath.GetType().GetMethod("TryGetScriptType", inst)!.Invoke(byPath, args) is not true ||
            !ReferenceEquals(args[1], expected)) throw new InvalidDataException("SCRIPT BINDING " + path);
        log($"SCRIPT id={script.GetInstanceId()} type={expected.FullName} path={path}");
    }

    static ulong Cycle(Node parent, Node node, Type expected, ulong prior, Action<string> log, Action check)
    {
        ulong id = node.GetInstanceId();
        string name = expected.FullName + " id=" + id;
        string order = "";
        try
        {
            if (node.GetType() != expected || id == 0 || id == prior ||
                !ReferenceEquals(GodotObject.InstanceFromId(id),node)) throw new InvalidDataException("INSTANCE");
            node.TreeEntered += () => order += "E";
            node.Ready += () => order += "R";
            node.TreeExited += () => order += "X";
            log("ADD " + name);
            parent.AddChild(node);
            if (order != "ER" || !node.IsInsideTree() || !node.IsNodeReady())
                throw new InvalidDataException("ENTER/READY " + order);
            check();
            parent.RemoveChild(node);
            if (node.IsInsideTree() || order != "ERX" ||
                (node is RoundNode && node.GetMeta("round_order").AsString() != "ERX"))
                throw new InvalidDataException("EXIT " + order);
        }
        finally
        {
            if (node.GetParent() == parent) parent.RemoveChild(node);
            node.Free();
        }
        if (GodotObject.IsInstanceValid(node) || GodotObject.InstanceFromId(id) != null)
            throw new InvalidDataException("FREE");
        log("ERX FREE " + name);
        return id;
    }
}
