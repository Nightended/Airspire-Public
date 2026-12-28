using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Godot;

// Only entered after the host has verified and mounted the pinned Windows pack.
internal static partial class CodeProbe
{
    const string ScenePath = "res://scenes/game.tscn";
    const string GameType = "MegaCrit.Sts2.Core.Nodes.NGame";

    static void RestoreSettings(string docs, Action<string> log)
    {
        // The host already has a project.binary. Read the pinned Windows pack's
        // settings directly, without replacing the host project or its autoloads.
        using var file = File.OpenRead(Path.Combine(docs,"Game","SlayTheSpire2.pck"));
        file.Position = 2161684275L;
        byte[] data = new byte[24693];
        file.ReadExactly(data);
        if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)) !=
            "4E156AB5ED4C7B3F2E7CA2E3164D6118EE259980643B8DF6D727380F1353C0A3")
            throw new InvalidDataException("SETTINGS HASH");
        using var r = new BinaryReader(new MemoryStream(data));
        if (r.ReadInt32() != 0x47464345) throw new InvalidDataException("SETTINGS HEADER");
        int total = r.ReadInt32(), count = 0;
        for (int i = 0; i < total; i++)
        {
            string key = System.Text.Encoding.UTF8.GetString(r.ReadBytes(r.ReadInt32()));
            byte[] bytes = r.ReadBytes(r.ReadInt32());
            if (!key.StartsWith("input/",StringComparison.Ordinal)) continue;
            using var value = GD.BytesToVarWithObjects(bytes);
            if (value.VariantType != Variant.Type.Dictionary) throw new InvalidDataException(key);
            ProjectSettings.SetSetting(key,value);
            count++;
        }
        if (count != 118) throw new InvalidDataException("INPUT COUNT " + count);
        InputMap.LoadFromProjectSettings();
        AudioServer.SetBusLayout(ResourceLoader.Load<AudioBusLayout>("res://default_bus_layout.tres")
            ?? throw new InvalidDataException("BUS LAYOUT"));
        if (!InputMap.HasAction("controller_d_pad_right") || AudioServer.GetBusIndex("SFX") < 0)
            throw new InvalidDataException("INPUT OR SFX");
        log("INPUT 118 / SFX OK");
    }

    static void StageScripts(Assembly game, Action<string> log)
    {
        var scripts = game.GetCustomAttribute<AssemblyHasScriptsAttribute>()?.ScriptTypes;
        if (scripts == null || scripts.Length != 745) throw new InvalidDataException("SCRIPT COUNT");
        var paths = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach (var t in scripts)
        {
            var path = t.GetCustomAttribute<ScriptPathAttribute>(false)?.Path;
            if (t.Assembly != game || path == null || !path.StartsWith("res://", StringComparison.Ordinal) ||
                !path.EndsWith(".cs", StringComparison.Ordinal) || path.Contains("..") || path.Contains('\\') ||
                !paths.Add(path) || Godot.FileAccess.FileExists(path))
                throw new InvalidDataException("SCRIPT CONFLICT " + path);
        }
        if (!paths.Contains("res://src/Core/Nodes/NGame.cs")) throw new InvalidDataException("NO ROOT SCRIPT");
#if AIRSPIRE_HARMONY_PROOF
        dllModLaunch?.AddScriptPaths(paths);
#endif
        string dir = Directory.CreateTempSubdirectory("AirspireBoot").FullName;
        string stub = Path.Combine(dir, "binding.txt"), pack = Path.Combine(dir, "bindings.pck");
        File.WriteAllText(stub, "// External script resource. Code lives in the verified assembly.\n");
        using (var writer = new PckPacker())
        {
            if (writer.PckStart(pack) != Error.Ok) throw new IOException("SCRIPT PACK START");
            foreach (var path in paths)
                if (writer.AddFile(path, stub) != Error.Ok) throw new IOException("SCRIPT PACK " + path);
            if (writer.Flush() != Error.Ok) throw new IOException("SCRIPT PACK WRITE");
        }
        File.Delete(stub);
        if (!ProjectSettings.LoadResourcePack(pack, false)) throw new IOException("SCRIPT MOUNT");
        log("SCRIPT PATHS " + paths.Count);
    }

    static PropertyInfo CheckOffline(Assembly game, Action<string> log)
    {
        var args = game.GetType("MegaCrit.Sts2.Core.Helpers.CommandLineHelper",true)!;
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        object? ReadArg(string method, string key) =>
            args.GetMethod(method,flags)!.Invoke(null,new object[] { key });
        if (!Equals(ReadArg("GetValue","force-steam"),"off") ||
            !Equals(ReadArg("HasArg","nomods"),true) || !Equals(ReadArg("HasArg","force-sentry"),false) ||
            !string.IsNullOrEmpty(ProjectSettings.GetSetting("sentry/config/dsn","").AsString()))
            throw new InvalidDataException("OFFLINE OPTIONS");
        var steam = game.GetType("MegaCrit.Sts2.Core.Platform.Steam.SteamInitializer",true)!;
        var initialized = steam.GetProperty("Initialized", flags);
        if (initialized == null || initialized.GetValue(null) is not false)
            throw new InvalidDataException("STEAM ACTIVE");
        log("PLATFORM offline arguments verified / Steam inactive / nomods / no Sentry DSN");
        return initialized;
    }

    // Read only existing cache references. Never invoke lazy model getters or
    // touch scene objects from the sampler. Cache presence is not a completion flag.
    static string MenuCounters(Assembly game)
    {
        object Read(string type, string field) =>
            (game.GetType("MegaCrit.Sts2.Core." + type, true)!
                .GetField(field, BindingFlags.Static | BindingFlags.NonPublic)
                ?? throw new MissingFieldException(type, field)).GetValue(null);
        var loaded = (System.Collections.ICollection)Read("Assets.AtlasManager", "_atlases");
        var known = (string[])Read("Assets.AtlasManager", "_knownAtlases");
        int state = Convert.ToInt32(Read("Helpers.OneTimeInitialization", "_state"));
        int mask = 0;
        if (Read("Models.ModelDb", "_allCards") != null) mask |= 1;
        if (Read("Models.ModelDb", "_allRelics") != null) mask |= 2;
        if (Read("Models.ModelDb", "_allPowers") != null) mask |= 4;
        return $"state={state} atlases={loaded.Count}/{known.Length} modelMask={mask}";
    }

    internal static string FirstBoot(string docs, string sdk, Action<string> log)
    {
        if (!MonoEntry.Ready || Attempts.Contains(11) || !Attempts.Add(10) || Attempts.Contains(9))
            throw new InvalidOperationException("Restart before Boot");
        var parent = ((SceneTree)Engine.GetMainLoop()).CurrentScene as ManagedProbe;
        if (parent == null || !parent.BootVerified) throw new InvalidDataException("UNVERIFIED HOST");
        var root = parent.GetTree().Root;
        if (!Godot.FileAccess.FileExists(ScenePath) || !Engine.HasSingleton("FmodServer") ||
            !ClassDB.ClassExists("SpineSprite") || !ClassDB.ClassExists("FmodBankLoader"))
            throw new InvalidDataException("PACK OR PLUGINS");
        log("BOOT verifying dependencies");
#if AIRSPIRE_HARMONY_PROOF
        long baselineStart = System.Environment.TickCount64;
        void Baseline(string phase)
        {
            var elapsed = System.Environment.TickCount64 - baselineStart;
            string line = $"RUNTIME phase={phase} version={System.Environment.Version.ToString(3)} " +
                $"compiled={System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled} " +
                $"updates={System.Reflection.Metadata.MetadataUpdater.IsSupported} " +
                $"mods={parent.PortableSelection.Length + (parent.BaseLibSelected ? 1 : 0) + (parent.DllModPairSelected ? 1 : 0)} " +
                $"ms={elapsed} managed={GC.GetTotalMemory(false)} footprint={parent.BootFootprint()} available={parent.BootAvailable()}";
            parent.BootTrace(line);
            log(line);
        }
        Baseline("start");
#endif
        bool interpreterBoot = OS.HasFeature("ios");
        int ordinaryLimit = parent.PreloadRequestLimit;
        if (parent.HasDllMods) parent.RecordModStage("Checking DLL selection");
        var game = Identity(docs,sdk,log,interpreterBoot,ordinaryLimit,parent.HasDllMods,parent.DllModPairSelected,parent.BaseLibSelected,parent.PortableSelection,parent.FastModStartup,parent.GuardRoomShaders).Assembly;
        if (parent.HasDllMods) parent.RecordModStage("DLL selection staged");
#if AIRSPIRE_HARMONY_PROOF
        Baseline("prepared");
        dllModLaunch?.Observe(parent.BootFootprint, parent.BootAvailable, parent.BootTrace, parent.BootMetal, parent.TrimModStartup);
#endif
        GD.Print("Airspire startup: PrewarmJit " + (interpreterBoot ? "skipped (verified)" : "unchanged"));
        var steamActive = CheckOffline(game,log);
        Type[] extraModels = Array.Empty<Type>();
#if AIRSPIRE_HARMONY_PROOF
        if (dllModLaunch != null) extraModels = dllModLaunch.StartupModels;
#endif
        var models = ModelOrder.Prepare(game, log, extraModels, parent.HasDllMods);
        parent.ReleaseModelPlan = models.Dispose;
        var preload = game.GetType("MegaCrit.Sts2.Core.Assets.PreloadManager",true)!
            .GetProperty("Enabled",BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (preload == null || preload.PropertyType != typeof(bool) || !preload.CanWrite || !preload.CanRead)
            throw new InvalidDataException("PRELOAD SWITCH");
        PreloadTrace? trace=null;
        if (interpreterBoot)
        {
            try
            {
                trace = PreloadTrace.Bind(game,parent.LogPreload,parent.BootFootprint,parent.BootAvailable,
                    takeResume:parent.TakeResumePreloadRequest);
                parent.WatchPreload = trace.Sample;
                parent.LogPreload("PRELOAD QUEUE observer ready");
            }
            catch (Exception e) { parent.LogPreload("PRELOAD QUEUE unavailable " + e.GetType().Name); }
        }
        bool limited = false;
        RestoreSettings(docs,log);
        StageScripts(game,log);
#if AIRSPIRE_HARMONY_PROOF
        dllModLaunch?.Trace("scripts-staged");
#endif
        Godot.Bridge.ScriptManagerBridge.LookupScriptsInAssembly(game);
#if AIRSPIRE_HARMONY_PROOF
        dllModLaunch?.Trace("scripts-ready");
        dllModLaunch?.ValidateTargets();
#endif
        log("BOOT scripts registered");
        var type = game.GetType(GameType,true)!;
        var startup = type.GetProperty("GameStartupComplete") ?? throw new MissingMemberException(GameType,"GameStartupComplete");
        var menu = type.GetProperty("MainMenu") ?? throw new MissingMemberException(GameType,"MainMenu");
        parent.ConfigureGameplayDisplay(root);
        root.Msaa2D = Viewport.Msaa.Disabled;
        root.Msaa3D = Viewport.Msaa.Disabled;
        root.UseHdr2D = false;
        Engine.MaxFps = 30;
        log("BOOT loading " + ScenePath);
        using var scene = ResourceLoader.Load<PackedScene>(ScenePath) ?? throw new InvalidDataException("GAME SCENE");
        log("BOOT instantiating");
        var gameNode = scene.Instantiate<Node>();
#if AIRSPIRE_HARMONY_PROOF
        dllModLaunch?.Trace("scene-instantiated");
#endif
        try
        {
            if (gameNode.GetType() != type) throw new InvalidDataException("GAME TYPE " + gameNode.GetType());
            VerifyScript(gameNode,type,"res://src/Core/Nodes/NGame.cs",log);
            log("BOOT NGame id=" + gameNode.GetInstanceId() + " children=" + gameNode.GetChildCount());
            log("BOOT entering tree");
            root.AddChild(gameNode);
#if AIRSPIRE_HARMONY_PROOF
            dllModLaunch?.Trace("root-added");
            dllModLaunch?.CheckRegistration(parent.FailedRegistration, log);
#endif
        }
        finally { if (gameNode.GetParent() == null) gameNode.Free(); }
        if (!gameNode.IsInsideTree() || !gameNode.IsNodeReady()) throw new InvalidDataException("GAME NOT READY");
#if AIRSPIRE_HARMONY_PROOF
        dllModLaunch?.BeforeMenu(game, log);
        if (dllModLaunch != null) parent.TrimModStartup();
#endif
        parent.AttachTouchAssist(gameNode);
        var task = startup.GetValue(gameNode) as Task ?? throw new InvalidDataException("STARTUP TASK");
        log("BOOT ready / watching GameStartupComplete");
        if (interpreterBoot) parent.MenuCounters = () => MenuCounters(game);
        AtlasStage? stage = null;
        bool staging = interpreterBoot;
        int reportPhase = 0;
        parent.WatchStartup = () => {
#if AIRSPIRE_HARMONY_PROOF
            dllModLaunch?.CheckRegistration(parent.FailedRegistration, log);
#endif
            if (!GodotObject.IsInstanceValid(gameNode) || !gameNode.IsInsideTree())
                throw new InvalidDataException("GAME EXITED");
            // The pinned startup loads logo and menu essentials before the deferred
            // all-atlas and Common pass. Retain essentials, then use on-demand loads.
            if (!limited && parent.EssentialsLoaded)
            {
                preload.SetValue(null,false);
                limited = preload.GetValue(null) is false;
                if (!limited) throw new InvalidDataException("PRELOAD STILL ENABLED");
                log("PRELOAD on demand after MainMenuEssentials");
                GD.Print("Airspire startup: on-demand preload policy active");
                if (interpreterBoot && !task.IsCompleted) parent.TraceResources();
            }
            if (parent.HasDllMods && reportPhase == 0)
            {
                parent.RecordModStage("Checking models");
                reportPhase = 1;
            }
            models.Check(false);
            if (limited && staging && !task.IsCompleted)
            {
                if (parent.BootMemoryWarning || parent.TightModStartup)
                {
                    staging = false;
                    stage = null;
                    parent.BootTrace("ATLAS STAGE stopped on memory pressure");
                }
                else
                {
                    try
                    {
                        stage ??= AtlasStage.Bind(game);
                        long before = parent.BootFootprint();
                        ulong start = Time.GetTicksMsec();
                        string? name = stage.Step();
                        if (name == null)
                        {
                            staging = false;
                            parent.BootTrace("ATLAS STAGE complete");
                        }
                        else parent.BootTrace($"ATLAS STAGE {name} ms={Time.GetTicksMsec()-start} before={before} after={parent.BootFootprint()} managedBytes={GC.GetTotalMemory(false)}");
                    }
                    catch (Exception ex)
                    {
                        staging = false;
                        parent.BootTrace("ATLAS STAGE fallback " + ex.GetType().Name);
                    }
                }
            }
            if (!task.IsCompleted) return false;
            try
            {
                task.GetAwaiter().GetResult();
#if AIRSPIRE_HARMONY_PROOF
                dllModLaunch?.CheckRegistration(parent.FailedRegistration, log);
                dllModLaunch?.CheckInitializers(game, log, parent.RecordModStage);
#endif
                models.Check(true);
#if AIRSPIRE_HARMONY_PROOF
                if (dllModLaunch != null && reportPhase == 1)
                {
                    dllModLaunch.ModelsReady(log);
                    dllModLaunch.Trace("models-ready");
                    parent.TrimModStartup();
                    parent.RecordModStage("Checking scene");
                    reportPhase = 2;
                }
#endif
            }
            catch
            {
#if AIRSPIRE_HARMONY_PROOF
                try { dllModLaunch?.LogPatchCounts(game, log); }
                catch (Exception ex) { log("DLL MOD counts unavailable " + ex.GetType().Name); }
#endif
                throw;
            }
            var main = menu.GetValue(gameNode) as Node;
            if (main == null || !main.IsInsideTree() || !main.IsNodeReady()) return false;
            if (main is CanvasItem canvas && !canvas.IsVisibleInTree()) return false;
#if AIRSPIRE_HARMONY_PROOF
            if (dllModLaunch != null && parent.PatchAccessFailed)
            {
                parent.RecordModStage("Patches incomplete");
                throw new InvalidDataException("Harmony patch access failed. Check Airspire-Boot.txt.");
            }
            dllModLaunch?.VerifyLoaded(game, log, parent.RecordModStage);
            if (dllModLaunch != null) parent.RecordModStage("DLL selection verified");
#endif
            if (steamActive.GetValue(null) is not false) throw new InvalidDataException("STEAM ACTIVE AT MENU");
            if (parent.TakeUnlockAllRequest())
            {
                UnlockAllCommand.Apply(game);
                log("UNLOCK ALL saved and verified");
                parent.CompleteUnlockAll();
            }
            if (!limited) log("PRELOAD unchanged: essential completion signal missing");
            bool onDemand = interpreterBoot && parent.ReduceMenuPreload();
            if (limited && interpreterBoot && parent.StagedPreload && !parent.BootMemoryWarning && !onDemand)
            {
                if (trace!=null)
                {
                    try
                    {
                        // Read only the original menu's already loaded save result.
                        // A valid Continue run does not need the menu's bulk Common
                        // preload to finish before the character session is queued.
                        var result=main.GetType().GetField("_readRunSaveResult",BindingFlags.Instance|BindingFlags.NonPublic)?.GetValue(main);
                        if (result!=null && result.GetType().GetProperty("Success")?.GetValue(result) is true &&
                            result.GetType().GetProperty("SaveData")?.GetValue(result)!=null)
                        {
                            trace.DeferStartupCommon();
                            parent.LogPreload("PRELOAD PRIORITY startup saved run Common will yield");
                        }
                    }
                    catch (Exception ex) { parent.LogPreload("PRELOAD PRIORITY startup check unavailable "+ex.GetType().Name); }
                }
                preload.SetValue(null,true);
                if (preload.GetValue(null) is not true) throw new InvalidDataException("PRELOAD RESTORE");
                parent.StopPreload = () => preload.SetValue(null,false);
                parent.LogPreload($"PRELOAD run/act/room enabled ordinaryLimit={ordinaryLimit}");
            }
            else
            {
                if (onDemand) preload.SetValue(null, false);
                parent.LogPreload($"PRELOAD policy enabled={preload.GetValue(null)} warning={parent.BootMemoryWarning} demand={onDemand}");
            }
            if (parent.BuiltinRestart)
                BuiltinRestart.Attach(parent.GetTree(), game, parent.ChineseRestart, parent.RestartTrace);
            if (interpreterBoot)
            {
                parent.PlayState = new PlayReader(game, parent).Read;
                parent.CardPoolSweep = () => SweepIdleCards(game);
                parent.ObserveCombatResources(game);
#if AIRSPIRE_HARMONY_PROOF
                if (dllModLaunch != null && parent.RecordSceneCosts)
                    parent.ScenePatchStats = dllModLaunch.MeasureScenes();
#endif
            }
            log("PLATFORM Steam inactive at menu");
            if (interpreterBoot) parent.CheckMenuEffects(main);
#if AIRSPIRE_HARMONY_PROOF
            Baseline("menu");
#endif
            log("MENU READY " + main.GetType().FullName + " id=" + main.GetInstanceId());
            return true;
        };
        return "NGame ready / waiting for menu";
    }

    // The game already disconnects Godot signals in NodePool.Free. Only prune
    // dead managed receivers from the concrete idle card list, never a shared pool.
    internal static (int Idle, int Removed) SweepIdleCards(Assembly game)
    {
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        var card = game.GetType("MegaCrit.Sts2.Core.Nodes.Cards.NCard", true)!;
        var pools = game.GetType("MegaCrit.Sts2.Core.Nodes.Pooling.NodePool", true)!
            .GetField("_pools", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null)
            as System.Collections.IDictionary;
        var pool = pools?[card];
        if (pool == null) return (0, 0);
        var idle = pool.GetType().GetField("_freeObjects", fields)?.GetValue(pool) as System.Collections.IList;
        var changed = card.GetField("ModelChanged", fields);
        var remove = card.GetEvent("ModelChanged")?.RemoveMethod;
        if (idle == null || changed == null || remove == null) return (-1, 0);
        int removed = 0;
        foreach (var item in idle)
        {
            if (item is not Node node || node.GetType() != card || !GodotObject.IsInstanceValid(node) ||
                node.IsInsideTree() || node.IsQueuedForDeletion() || changed.GetValue(node) is not Delegate callbacks) continue;
            foreach (var callback in callbacks.GetInvocationList())
            {
                if (callback.Target is not GodotObject target || GodotObject.IsInstanceValid(target)) continue;
                remove.Invoke(node, new object[] { callback });
                removed++;
            }
        }
        return (idle.Count, removed);
    }

    // Keep only metadata and the last diagnostic value. No room, hand, action
    // or run instance survives a sample in this observer.
    private sealed class PlayReader(Assembly game, ManagedProbe parent)
    {
        private readonly System.Collections.Generic.Dictionary<string, PropertyInfo?> instances = new();
        private readonly System.Collections.Generic.Dictionary<(Type, string), PropertyInfo?> fields = new();
        private object? Instance(string name)
        {
            if (!instances.TryGetValue(name, out var property))
                instances[name] = property = game.GetType("MegaCrit.Sts2.Core."+name)?
                    .GetProperty("Instance", BindingFlags.Static | BindingFlags.Public);
            return property?.GetValue(null);
        }

        private object? Get(object? obj, string name)
        {
            if (obj == null) return null;
            var type = obj.GetType();
            if (!fields.TryGetValue((type, name), out var property))
                fields[(type, name)] = property = type.GetProperty(name,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return property?.GetValue(obj);
        }

        private readonly record struct Snapshot(string? Room, string? Model, bool? Changing, bool? Combat,
            int? Floor, int? Act, int? ActFloor, bool? Starting, bool? Enemy, int Count, string? Mode,
            bool? Paused, bool? Disabled, bool? QueuePaused, bool? Running, string? Action);
        private Snapshot previous;
        private string? text;

        // Only the per-run replay and checksum scratch writers. Never resize a
        // live transport buffer or share packet bytes between writers.
        private readonly WeakReference?[] reserved = new WeakReference?[2];
        private bool skipReserve;
        private void Reserve(object run, int index)
        {
            if (skipReserve) return;
            try
            {
                var owner = Get(run, index == 0 ? "CombatReplayWriter" : "ChecksumTracker");
                if (owner == null || ReferenceEquals(reserved[index]?.Target, owner) ||
                    Get(owner, "IsEnabled") is not true ||
                    (index == 0 && Get(owner, "IsRecordingReplay") is not true)) return;
                const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public;
                var writer = owner.GetType().GetField(index == 0 ? "_writer" : "_packetWriter", flags)?.GetValue(owner);
                if (writer == null) return;
                reserved[index] = new WeakReference(owner);
                var type = writer.GetType();
                if (type.Assembly != game || type.FullName != "MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketWriter" ||
                    Get(writer, "BitPosition") is not 0 || Get(writer, "Buffer") is not byte[] { Length: 1024 }) return;
                var grow = type.GetMethod("ResizeBufferIfNecessary", flags, null, new[] { typeof(int) }, null);
                if (grow?.ReturnType != typeof(void)) return;
                // The stock method doubles at equality and takes a bit count.
                grow.Invoke(writer, new object[] { (32 * 1024 - 1) * 8 });
                if (Get(writer, "Buffer") is byte[] { Length: 32768 })
                    parent.LogPreload(index == 0 ? "LAN reserve=replay bytes=32768" : "LAN reserve=checksum bytes=32768");
            }
            catch (Exception e)
            {
                skipReserve = true;
                parent.LogPreload("LAN reserve skipped " + e.GetType().Name);
            }
        }

        internal string Read()
        {
            var run = Instance("Runs.RunManager");
            var state = Get(run, "State");
            var room = Get(state, "CurrentRoom");
            var combat = Instance("Combat.CombatManager");
            var queue = Get(run, "ActionExecutor");
            var changing = Get(run, "IsChangingRooms") as bool?;
            var active = Get(combat, "IsInProgress") as bool?;
            var starting = Get(combat, "IsStarting") as bool?;
            var running = Get(queue, "IsRunning") as bool?;
            var action = Get(queue, "CurrentlyRunningAction");
            var act = Get(state, "CurrentActIndex") as int?;
            var floor = Get(state, "TotalFloor") as int?;
            var model = Get(room,"Encounter") ?? Get(room,"CanonicalEvent");
            bool fight = active == true || starting == true;
            var hand = fight ? Instance("Nodes.Combat.NPlayerHand") : null;
            int count = Get(hand,"CardHolderContainer") is Node holder && GodotObject.IsInstanceValid(holder)
                ? holder.GetChildCount() : -1;
            var sample = new Snapshot(room?.GetType().Name, model?.GetType().Name, changing, active,
                floor, act, Get(state,"ActFloor") as int?, starting, fight ? Get(combat,"IsEnemyTurnStarted") as bool? : null,
                count, Get(hand,"CurrentMode")?.ToString(), fight ? Get(combat,"IsPaused") as bool? : null,
                fight ? Get(combat,"PlayerActionsDisabled") as bool? : null, Get(queue,"IsPaused") as bool?,
                running, action?.GetType().Name);

            bool mapIdle = false;
            if (room != null && active == false && Instance("Nodes.Screens.Map.NMapScreen") is Node map &&
                GodotObject.IsInstanceValid(map))
            {
                var coord = Get(state, "CurrentMapCoord");
                int Axis(string name) => coord?.GetType().GetField(name)?.GetValue(coord) as int? ?? -1;
                bool open = Get(map,"IsOpen") is true, enabled = Get(map,"IsTravelEnabled") is true;
                var traveling = Get(map,"IsTraveling") as bool?;
                mapIdle = open && enabled && traveling == false;
                parent.ObserveTravel(open, enabled, traveling == true, Axis("col"), Axis("row"), act ?? -1, floor ?? -1);
            }
            if (parent.TrackRooms)
            {
                try
                {
                    bool quiet = running == false && action == null;
                    bool idle = ((combat == null && state == null) || (active == false && starting == false)) &&
                        (quiet || (queue == null && state == null));
                    bool transition = changing == true && idle && combat != null && queue != null &&
                        Get(Get(Instance("Nodes.NGame"),"Transition"),"InTransition") is true;
                    bool player = active == true && starting == false && changing == false && quiet &&
                        sample.Enemy == false && sample.Paused == false && sample.Disabled == false &&
                        sample.QueuePaused == false && sample.Mode == "Play" && count >= 0 &&
                        Get(combat,"IsOverOrEnding") is false && Get(hand,"IsInCardSelection") is false &&
                        Get(Get(Instance("Nodes.NGame"),"Transition"),"InTransition") is false;
                    if (parent.GuardRoomShaders && run != null && state != null &&
                        changing == false && (player || (idle && mapIdle)))
                    {
                        Reserve(run, 0);
                        Reserve(run, 1);
                    }
                    parent.SampleRoom(room, floor ?? -1, changing == true, transition,
                        idle && room == null && changing == false, idle && changing == false &&
                        room?.GetType().FullName == "MegaCrit.Sts2.Core.Rooms.EventRoom",
                        act ?? -1, quiet && idle && room == null && state != null,
                        idle && mapIdle && changing == false, player);
                }
                catch (Exception e) { parent.DisableRoomTracking(e); }
            }
            if (sample == previous && text != null) return text;
            previous = sample;
            text = $"room={sample.Room} model={sample.Model} changing={changing} combat={active} floor={floor} actIndex={act} actFloor={sample.ActFloor}";
            if (fight) text += $" start={starting} enemy={sample.Enemy} handNodes={count} mode={sample.Mode} paused={sample.Paused} disabled={sample.Disabled} queuePaused={sample.QueuePaused} running={running} action={sample.Action}";
            return text;
        }
    }
}
