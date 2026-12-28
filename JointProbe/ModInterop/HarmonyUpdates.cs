using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Runtime.Loader;

namespace Airspire.ModInterop;

// Replacement IL is handed to the runtime's metadata updater. Only assemblies
// explicitly registered by the caller may be changed.
internal sealed class HarmonyUpdates : IDisposable
{
    private readonly Type _hooks;
    private readonly AssemblyLoadContext _scope;
    private readonly PackedScenePostfix? _scenePostfix;
    private readonly Dictionary<Assembly, MethodDetour> _targets = new();
    private MethodDetour? _borrowedFixture;
    private readonly Dictionary<(Module, int, Type?, Type?), (MethodBase Method, MethodBody? Body)> _originals = new();
    private readonly Dictionary<MethodBase, MethodInfo> _pending = new();
    private readonly int _thread = Environment.CurrentManagedThreadId;
    // Only opt in known post-model UI targets. Never postpone ModelDb or save hooks.
    private readonly Dictionary<MethodBase, MethodInfo> _deferred = new();
    private readonly Queue<(string Name, Action Run)> _initializers = new();
    private readonly HashSet<MethodBase> _afterModels = new();
    private bool _flushing, _ready, _sceneReady;
    private readonly HashSet<Assembly> _portableAssemblies = new();
    private readonly Queue<object> _modelJobs = new(), _sceneJobs = new();
    private readonly Dictionary<Assembly, string> _factoryPhases = new();
    internal void FactoryPhase(Assembly assembly, string phase) => _factoryPhases.Add(assembly, phase);
    private Assembly? _game;
    private bool _combine = true, _startupGroups;
    internal bool GenericEnabled { get; set; } = true;
    private Action? _releaseSerializationFilter;
    private object? _replaying;

    internal void WatchProcessors(Assembly game, IEnumerable<Assembly> selected, bool combine, Action releaseSerializationFilter, bool startupGroups)
    {
        _game = game;
        _releaseSerializationFilter = releaseSerializationFilter;
        _portableAssemblies.UnionWith(selected);
        // A new processor can call an earlier target from its factory, Prepare,
        // transpiler or Cleanup. Without an audited order, publish synchronously.
        _combine = combine && _portableAssemblies.Count == 0;
        _startupGroups = combine && startupGroups;
        _log?.Invoke($"DLL MOD bounded startup groups={_startupGroups}");
        _log?.Invoke($"DLL MOD processor scan assemblies={_portableAssemblies.Count} batch={_combine}");
    }

    // Inspect metadata only. Do not invoke attribute constructors, field getters,
    // iterator factories or target factories to decide which phase they need.
    private bool DeferProcessor(object processor)
    {
        if (_sceneBatch.Count != 0) { CheckThread(); FlushScenes(); }
        if (_directLoop != null) { CheckThread(); _directLoop = null; }
        if (_sceneReady || (_ready && _flushing) || _portableAssemblies.Count == 0 || ReferenceEquals(_replaying, processor)) return false;
        try
        {
            CheckThread();
            object? Field(string name) => processor.GetType().GetField(name,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(processor);
            if (Field("containerType") is not Type type || !_portableAssemblies.Contains(type.Assembly)) return false;
            if (Field("auxilaryMethods") is not Dictionary<Type, MethodInfo> methods) return false;
            var seen = new HashSet<MethodBase>();
            bool models = false, scene = false;
            void Inspect(MethodBase? method)
            {
                if (method == null || !seen.Add(method) || method.GetMethodBody()?.GetILAsByteArray() is not byte[] il) return;
                var module = method.Module;
                var typeArgs = method.DeclaringType is { IsGenericType: true } ownerType ? ownerType.GetGenericArguments() : null;
                var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
                // Tokens are only interchangeable within this exact generic context.
                var resolved = new HashSet<int>();
                foreach (var token in MemberTokens(il))
                {
                    MemberInfo? member;
                    if (!resolved.Add(token)) continue;
                    try { member = module.ResolveMember(token, typeArgs, methodArgs); }
                    catch (ArgumentException) { continue; }
                    var owner = member?.DeclaringType;
                    if (owner == null) continue;
                    if (owner.Assembly == _game)
                    {
                        if (owner.FullName == "MegaCrit.Sts2.Core.Models.ModelDb" &&
                            member!.Name is not ("Init" or "GetEntry" or "Register")) models = true;
                        if (owner.FullName == "MegaCrit.Sts2.Core.Nodes.NGame" && member!.Name == "get_Instance") scene = true;
                    }
                    if (owner.Assembly == typeof(Godot.Node).Assembly && owner == typeof(Godot.Node) &&
                        member!.Name == "GetTree") scene = true;
                    if (owner.Assembly == type.Assembly && member is MethodBase call && seen.Count < 64)
                        Inspect(call);
                }
                foreach (var attr in method.CustomAttributes)
                    if (attr.AttributeType == typeof(System.Runtime.CompilerServices.IteratorStateMachineAttribute) &&
                        attr.ConstructorArguments[0].Value is Type iterator)
                        Inspect(iterator.GetMethod("MoveNext", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance));
            }
            // Only explicit target factories may be postponed by a local rule.
            // Regular registration and save hooks keep their original timing.
            if (_factoryPhases.TryGetValue(type.Assembly, out var phase) &&
                methods.Keys.Any(k => k.Name is "HarmonyTargetMethod" or "HarmonyTargetMethods"))
            {
                models = phase == "models";
                scene = phase == "scene";
            }
            Inspect(type.TypeInitializer);
            foreach (var pair in methods)
                if (pair.Key.Name is "HarmonyPrepare" or "HarmonyTargetMethod" or "HarmonyTargetMethods") Inspect(pair.Value);
            if (!scene && (!models || _ready || _flushing)) return false;
            (scene ? _sceneJobs : _modelJobs).Enqueue(processor);
            _log?.Invoke($"DLL MOD processor deferred {type.FullName} phase={(scene ? "scene" : "models")}");
            return true;
        }
        catch (Exception e) { Refusal ??= e.GetType().Name; throw; }
    }

    // Read whole IL operands, including switch tables. Never treat arbitrary
    // bytes in constants or branch offsets as member references.
    private static readonly Dictionary<ushort, OperandType> Operands = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.FieldType == typeof(OpCode)).Select(f => (OpCode)f.GetValue(null)!)
        .GroupBy(op => unchecked((ushort)op.Value)).ToDictionary(g => g.Key, g => g.First().OperandType);

    internal static IEnumerable<int> MemberTokens(byte[] il) =>
        Instructions(il).Where(i => i.Kind is OperandType.InlineMethod or OperandType.InlineField).Select(i => i.Operand);

    internal static IEnumerable<(ushort Op, OperandType Kind, int Operand)> Instructions(byte[] il)
    {
        for (int i = 0; i < il.Length;)
        {
            ushort op = il[i++];
            if (op == 0xfe) op = (ushort)(0xfe00 | il[i++]);
            var kind = Operands[op];
            int size = kind switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => checked(4 + 4 * BitConverter.ToInt32(il, i)),
                _ => 4
            };
            if ((kind == OperandType.InlineSwitch && size < 4) || size > il.Length - i) throw new BadImageFormatException("Invalid IL operand");
            yield return (op, kind, size == 4 ? BitConverter.ToInt32(il, i) : 0);
            i += size;
        }
    }

    private void Replay(Queue<object> queue)
    {
        while (queue.TryDequeue(out var processor))
        {
            _replaying = processor;
            try { processor.GetType().GetMethod("Patch", Type.EmptyTypes)!.Invoke(processor, null); }
            finally { _replaying = null; }
            if (_batches != 0 || Refusal != null) throw new InvalidOperationException("Incomplete processor replay");
        }
    }

    internal void SceneReady()
    {
        CheckThread();
        if (_sceneReady) return;
        if (!_ready || _flushing || _batches != 0 || Refusal != null) throw new InvalidOperationException("Unsafe scene replay");
        _flushing = true;
        try
        {
            Replay(_sceneJobs);
            _sceneReady = true;
            _releaseSerializationFilter = null;
            _factoryPhases.Clear();
            _portableAssemblies.Clear();
            _sceneJobs.TrimExcess();
            _wrapperTokens.Clear();
            _wrapperTokens.TrimExcess();
            _pending.TrimExcess();
        }
        catch (Exception e) { Refusal ??= e.GetBaseException().GetType().Name; throw; }
        finally { _flushing = false; }
    }


    internal void AfterModels(string name, Action run)
    {
        CheckThread();
        if (_ready || _flushing) throw new InvalidOperationException("Late model initializer");
        _initializers.Enqueue((name, run));
    }

    internal void AfterModels(MethodBase method)
    {
        CheckThread();
        if (_ready || _flushing || !_targets.ContainsKey(method.Module.Assembly))
            throw new InvalidOperationException("Invalid deferred target");
        _afterModels.Add(method);
    }

    internal bool ModelsApplied => _ready && Refusal == null;
    internal void ModelsReady()
    {
        CheckThread();
        if (_ready) return;
        if (_directDepth != 0) throw new InvalidOperationException("Open startup loop at model boundary.");
        FlushScenes();
        SceneRuns = null;
        _bulkAllowed.Clear();
        _bulkClass = null;
        FlushPackets();
        FinishPortable();
        FinishLoop();
        _loops.Clear();
        if (_flushing || _batches != 0 || Refusal != null)
            throw new InvalidOperationException("Unsafe deferred patch flush: " + Refusal);
        _flushing = true;
        try
        {
            _log?.Invoke($"DLL MOD deferred initializers={_initializers.Count} redirects={_deferred.Count}");
            while (_initializers.TryPeek(out var item))
            {
                _log?.Invoke("DLL MOD initializing " + item.Name);
                item.Run();
                _initializers.Dequeue();
            }
            if (_batches != 0 || Refusal != null) throw new InvalidOperationException("Incomplete initializer");
            Replay(_modelJobs);
            FlushPackets();
            VerifyPacketRollback();
            if (_deferred.Count != _afterModels.Count)
                throw new InvalidOperationException("Missing expected deferred UI patch");
            _afterModels.Clear();
            Batch(true);
            foreach (var entry in _deferred) _pending[entry.Key] = entry.Value;
            Batch(false);
            _deferred.Clear();
            _startupGroups = false;
            // Release startup-only queues before menu assets are requested.
            // Keep live target images and scene jobs for subsequent detours.
            _bulkAllowed.TrimExcess();
            _loops.TrimExcess();
            _modelJobs.TrimExcess();
            _initializers.TrimExcess();
            _deferred.TrimExcess();
            _afterModels.TrimExcess();
            _ready = true;
            _log?.Invoke("DLL MOD deferred complete");
        }
        catch (Exception e) { Refusal ??= e.GetBaseException().Message; throw; }
        finally { _flushing = false; }
    }

    private int _batches;
    private readonly Action<string>? _log;
    private int _redirects;
    private int _generated;
    private long _generatedBytes;
    private long _peakFootprint, _minAvailable = long.MaxValue, _initialFootprint;
    private int _lastGeneration;
    private long _lastDelta;
    private long _start;
    private Func<long>? _footprint, _available, _metal;
    private Action? _trimStartup;
    private long _metalPeak = -1, _managedPeak;
    private Action<string>? _boot;
    private bool _singlePointers;
    internal string? Refusal { get; private set; }

    internal HarmonyUpdates(Assembly harmony, MethodInfo? scenePostfix = null, Action<string>? log = null)
    {
        _log = log;
        if (!MetadataUpdater.IsSupported)
            throw new NotSupportedException("Mono metadata updates are unavailable.");
        _hooks = harmony.GetType("HarmonyLib.HostDetour", throwOnError: true)!;
        _scope = AssemblyLoadContext.GetLoadContext(harmony) ?? throw new InvalidOperationException("Missing Harmony load context.");
        if (scenePostfix != null) _scenePostfix = new PackedScenePostfix(scenePostfix);
        Bind("BulkBoundary", (Action<object?, bool>)BulkBoundary);
        Bind("DeferProcessor", (Func<object, bool>)DeferProcessor);
        Bind("Apply", (Action<MethodBase, MethodBase>)Apply);
        Bind("Batch", (Action<bool>)Batch);
        Bind("Identity", (Func<MethodBase, MethodBase>)(method => Original(method).Method));
        Bind("Body", (Func<MethodBase, MethodBody?>)(method => Original(method).Body));
        Bind("LoadGeneratedAssembly", (Func<Stream, Assembly>)LoadGeneratedAssembly);
        Bind("RouteCompiledPostfix", (Func<MethodBase, object, MethodInfo?>)RouteCompiledPostfix);
    }

    internal MetadataReader StageTarget(Assembly assembly, byte[] image)
    {
        CheckThread();
        if (assembly == PackedScenePostfix.Target.Module.Assembly)
            throw new NotSupportedException("Shared GodotSharp is outside the metadata update scope.");
        if (_targets.ContainsKey(assembly)) throw new InvalidOperationException("Duplicate method-update target.");
        var updates = new MethodDetour(assembly, image);
        _targets.Add(assembly, updates);
        return updates.Baseline;
    }

    // Keep the original metadata intact during Godot's script attribute scan.
    // Probe every staged image before instantiating the first game node.
    internal void ValidateTargets()
    {
        CheckThread();
        foreach (var target in _targets.Values)
        {
            if (target.Generation != 0) throw new InvalidOperationException("Unexpected early method update.");
            target.Redirect(Array.Empty<(MethodBase, IntPtr)>());
        }
        Trace("metadata-ready");
    }

    internal void RegisterFixture(Assembly assembly, MethodDetour updates)
    {
        CheckThread();
        if (assembly.GetName().Name != "AirspireHarmonyFixture")
            throw new InvalidDataException("Expected the synthetic fixture.");
        updates.Check(assembly.GetType("Airspire.HarmonyFixture.Arithmetic", true)!.GetMethod("MetadataProbe")!);
        _targets.Add(assembly, updates);
        _borrowedFixture = updates;
    }

    private void Bind(string name, Delegate? handler) =>
        (_hooks.GetField(name, BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingFieldException(_hooks.FullName, name)).SetValue(null, handler);

    private void CheckThread()
    {
        if (Environment.CurrentManagedThreadId != _thread)
            throw new InvalidOperationException("Method replacements must run on the setup thread.");
    }

    private Assembly LoadGeneratedAssembly(Stream stream)
    {
        CheckThread();
        if (!stream.CanSeek)
        {
            using var image = new MemoryStream();
            stream.CopyTo(image);
            image.Position = 0;
            return LoadGeneratedAssembly(image);
        }
        stream.Position = 0;
        _generatedBytes += stream.Length;
        _generated++;
        if (_generated is 1 or 4 or 8 || _generated % (_generated <= 128 ? 16 : 64) == 0) Trace("generating");
        return _scope.LoadFromStream(stream);
    }

    internal void Observe(Func<long> footprint, Func<long> available, Action<string>? boot = null, Func<long>? metal = null, Action? trim = null)
    {
        _boot = boot;
        _footprint = footprint;
        _available = available;
        _metal = metal;
        _trimStartup = trim;
        _start = Environment.TickCount64;
        Trace("registered");
    }

    internal void Trace(string phase)
    {
        if (_footprint == null || _log == null) return;
        int generations = 0;
        long bytes = 0;
        foreach (var target in _targets.Values)
        {
            generations += target.Generation;
            bytes += target.UpdateBytes;
        }
        if (phase is "pre-menu" or "models-ready" or "verified")
        {
            string summary = $"DLL MOD wrappers unresolved={_unresolved.Count} sceneSaved={_sceneSaved} bulkGroups={_bulkGroups} bulkSaved={_bulkSaved} bulkFallback={_bulkFallback} maxGroup={_maxGroup} rollbackOwners={_cancelledOwners.Count}";
            _log(summary);
            _boot?.Invoke(summary);
        }
        long footprint = _footprint(), available = _available!();
        if (phase == "registered") _initialFootprint = footprint;
        _peakFootprint = Math.Max(_peakFootprint, footprint);
        if (available >= 0) _minAvailable = Math.Min(_minAvailable, available);
        long heap = GC.GetTotalMemory(false), metal = _metal?.Invoke() ?? -1;
        _managedPeak = Math.Max(heap, _managedPeak);
        _metalPeak = Math.Max(metal, _metalPeak);
        string line = $"DLL MOD phase={phase} ms={Environment.TickCount64 - _start} generated={_generated} generatedBytes={_generatedBytes} pending={_pending.Count + _sceneBatch.Count + _packets.Count} redirects={_redirects} updates={generations} deltaBytes={bytes} managedBytes={heap} managedPeak={_managedPeak} metalBytes={metal} metalPeak={_metalPeak} allocatedBytes={GC.GetTotalAllocatedBytes(false)} majorGC={GC.CollectionCount(GC.MaxGeneration)} footprintBytes={footprint} availableBytes={available} updatesSince={generations - _lastGeneration} deltaSince={bytes - _lastDelta} footprintGrowth={footprint - _initialFootprint} peakBytes={_peakFootprint} minAvailableBytes={(_minAvailable == long.MaxValue ? -1 : _minAvailable)} bulkSaved={_bulkSaved} directSaved={_directSaved} directFallback={_directFallback}";
        _lastGeneration = generations;
        _lastDelta = bytes;
        _log(line);
        _boot?.Invoke(line);
        // Only after a successful publication or at an outer group boundary.
        // The host checks memory management settings and rate-limits relief.
        if (available is >= 0 and < 536870912 && phase is ("bulk-commit" or "direct-end"))
            _trimStartup?.Invoke();
        if (phase == "verified")
        {
            _boot = null;
            _footprint = _available = _metal = null;
            _trimStartup = null;
        }
    }

    internal Func<string>? MeasureScenes() => _scenePostfix?.Measure();

    internal void Reclaim()
    {
        CheckThread();
        FlushScenes();
        FlushPackets();
        // Desktop can reach this checkpoint before the first initializer.
        // Flush a partial run but leave unstarted sequences armed until ModelsReady.
        if (_portable.Pending) FinishPortable();
        FinishLoop();
        if (_batches != 0 || _pending.Count != 0)
            throw new InvalidOperationException("Unfinished Harmony batch at menu preload.");
        // One collection after the synchronous initializer has unwound. Never
        // wait for finalizers on the Godot thread or clear live method bodies.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        Trace("pre-menu");
    }

    // Packet transpilers can cache MethodInfo objects when their class is
    // initialized. A Mono update between consecutive readers/writers can
    // invalidate equality against the operands decoded for the next method.
    // Keep a single metadata generation through this synchronous group.
    private readonly Dictionary<MethodBase, MethodInfo> _packets = new();
    private (string Owner, Type Container)? _packetGroup;
    private MethodBase? _buildingPacket;
    private readonly Dictionary<string, Assembly> _cancelledOwners = new(StringComparer.Ordinal);
    internal IEnumerable<string> RolledBackMods => _cancelledOwners.Values.Select(a => a.GetName().Name!).Distinct();

    private void VerifyPacketRollback()
    {
        if (_cancelledOwners.Count == 0) return;
        var api = _hooks.Assembly.GetType("HarmonyLib.Harmony", true)!;
        var info = api.GetMethod("GetPatchInfo", BindingFlags.Public | BindingFlags.Static)!;
        var methods = (IEnumerable<MethodBase>)api.GetMethod("GetAllPatchedMethods", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        foreach (var method in methods)
        {
            var patches = info.Invoke(null, new object[] { method });
            if (patches == null) continue;
            var owners = (IEnumerable<string>)patches.GetType().GetProperty("Owners")!.GetValue(patches)!;
            if (owners.Any(_cancelledOwners.ContainsKey))
                throw new InvalidOperationException("Incomplete packet patch rollback. Disable the affected Mod.");
        }
        _log?.Invoke($"DLL MOD packet rollback verified owners={_cancelledOwners.Count}");
    }

    internal Dictionary<(Guid, string), string>? SceneRuns { get; set; }
    private readonly Dictionary<MethodBase, MethodInfo> _sceneBatch = new();
    private (string Owner, Type Container, string Next)? _expectedScene;
    private MethodBase? _buildingScene;
    private int _sceneSaved;
    private readonly HashSet<int> _unresolved = new();
    private readonly HashSet<int> _wrapperTokens = new();

    private readonly Dictionary<Assembly, bool> _bulkAllowed = new();
    private Type? _bulkClass;
    private Type? _directLoop;
    private int _directDepth, _directSaved, _directFallback;
    private bool _directBatch;
    private int _stageCount;

    // A caller may opt in only around a verified synchronous loop. Ordinary
    // Harmony.Patch must remain visible immediately after it returns.
    internal Action<string, bool> StartupObserver(Type marker)
    {
        return (phase, entering) =>
        {
            // Background audit events must neither inspect the engine nor
            // mutate the registration scope owned by the startup thread.
            if (Environment.CurrentManagedThreadId != _thread || _ready || _sceneReady ||
                !_bulkAllowed.ContainsKey(marker.Assembly)) return;
            if (phase != "direct")
            {
                if (++_stageCount <= 128 && phase is { Length: > 0 and <= 64 } &&
                    phase.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '(' or ')'))
                    Trace((entering ? "init-start-" : "init-end-") + phase);
                return;
            }
            FlushScenes();
            FlushPackets();
            if (entering)
            {
                _directDepth++;
                _directLoop = _directDepth == 1 && !_flushing && !_combine && _batches == 0 &&
                    _pending.Count == 0 && !_portable.Pending ? marker : null;
                if (_directDepth == 1) Trace("direct-start");
            }
            else
            {
                _directLoop = null;
                if (_directDepth <= 0) throw new InvalidOperationException("Unbalanced direct loop");
                if (--_directDepth == 0) Trace("direct-end");
            }
        };
    }

    private (string Owner, Type Container)? _bulkScope;
    private int _bulkSaved, _bulkGroups, _bulkFallback, _maxGroup, _lastBulkSample;
    internal void EnableBulk(Assembly assembly, bool auditedPrepare = false) =>
        _bulkAllowed.Add(assembly, auditedPrepare);

    // The bridge enters after TargetMethods has run and exits via finally,
    // before user code can observe the returned list or start another class.
    // Nested bulk calls end the outer optimization, never extend its lifetime.
    private void BulkBoundary(object? processor, bool unpatch)
    {
        if (_bulkAllowed.Count == 0) return;
        CheckThread();
        _bulkClass = null;
        _directLoop = null;
        if (_bulkScope != null) FlushScenes();
        if (processor == null || unpatch || _ready || _flushing || _startupGroups ||
            _portable.Pending || _pending.Count != 0 || _combine) return;
        object? Field(string name) => processor.GetType().GetField(name,
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(processor);
        if (Field("containerType") is not Type type || !_bulkAllowed.TryGetValue(type.Assembly, out bool audited) ||
            Field("auxilaryMethods") is not Dictionary<Type, MethodInfo> helpers ||
            !helpers.Keys.Any(k => k.Name == "HarmonyTargetMethods") ||
            helpers.Keys.Any(k => k.Name != "HarmonyTargetMethods" && !(audited && k.Name == "HarmonyPrepare")))
            return;
        _bulkClass = type;
    }

    private bool PrepareBulk(MethodBase method, object patches, Type container, bool direct = false)
    {
        if (method.Module.Assembly != _game || method is not MethodInfo { IsGenericMethod: false } ||
            method.DeclaringType?.IsGenericType != false || _afterModels.Contains(method)) return false;
        Array Read(string key) => (Array)patches.GetType().GetField(key)!.GetValue(patches)!;
        if (Read("innerprefixes").Length != 0 ||
            Read("innerpostfixes").Length != 0) return false;
        string? owner = null;
        bool Accept(Array list)
        {
            if (list.Length == 0) return true;
            if (!direct && list.Length != 1) return false;
            foreach (var patch in list)
            {
                if (patch.GetType().GetField("owner")?.GetValue(patch) is not string id ||
                    patch.GetType().GetProperty("PatchMethod")?.GetValue(patch) is not MethodInfo hook ||
                    (direct ? hook.DeclaringType?.Assembly != container.Assembly : hook.DeclaringType != container) ||
                    !hook.IsStatic || hook.ContainsGenericParameters ||
                    typeof(MethodBase).IsAssignableFrom(hook.ReturnType)) return false;
                owner ??= id;
                if (id != owner) return false;
            }
            return true;
        }
        // Only explicit registration loops can group transpilers. Harmony
        // still runs the entire chain immediately. Publish finished wrappers
        // together, never reorder the hooks or combine different owners.
        // The network bridge owns atomic packet cancellation and rollback.
        if (direct && method.Name is ("Serialize" or "Deserialize")) return false;
        var transforms = Read("transpilers");
        if (transforms.Length != 0 && (!direct || !Accept(transforms))) return false;
        if (!Accept(Read("prefixes")) || !Accept(Read("postfixes")) ||
            !Accept(Read("finalizers")) || owner == null) return false;
        var original = Original(method).Method;
        if (_sceneBatch.ContainsKey(original))
        {
            FlushScenes();
            if (direct) return false;
        }
        if (_bulkScope != (owner, container)) FlushScenes();
        _directBatch = direct;
        _bulkScope = (owner, container);
        _buildingScene = original;
        return true;
    }

    private void FlushScenes()
    {
        var bulk = _bulkScope;
        bool direct = _directBatch;
        _directBatch = false;
        _bulkScope = null;
        _expectedScene = null;
        _buildingScene = null;
        if (_sceneBatch.Count == 0) return;
        try
        {
            var redirects = ResolvePointers(_sceneBatch.ToArray());
            _targets[_game!].Redirect(redirects);
            _sceneBatch.Clear();
            Progress(redirects.Length);
            if (bulk is { } group)
            {
                _bulkGroups++;
                if (direct) _directSaved += redirects.Length - 1;
                _bulkSaved += redirects.Length - 1;
                _maxGroup = Math.Max(_maxGroup, redirects.Length);
                if (_bulkSaved - _lastBulkSample >= 48)
                {
                    _lastBulkSample = _bulkSaved;
                    Trace("bulk-commit");
                }
                _log?.Invoke($"DLL MOD batch bulk mod={group.Container.Assembly.GetName().Name} class={group.Container.Name} direct={direct} methods={redirects.Length} updates=1");
            }
            else
            {
                _sceneSaved += redirects.Length - 1;
                _log?.Invoke($"DLL MOD batch scene methods={redirects.Length} updates=1");
            }
        }
        catch (Exception ex) { Refusal ??= ex.GetType().Name; throw; }
        finally { _sceneBatch.Clear(); }
    }

    // Bulk jobs and linear scene registrations share a bounded queue.
    // An ineligible bulk job must never fall through into scene batching.
    private void PrepareScene(MethodBase method, object patches)
    {
        if (_buildingScene != null) FlushScenes();
        if (_directLoop != null)
        {
            if (_batches == 0 && PrepareBulk(method, patches, _directLoop, true)) return;
            _directFallback++;
            if (_bulkScope != null) FlushScenes();
            return;
        }
        if (_bulkClass != null)
        {
            if (PrepareBulk(method, patches, _bulkClass)) return;
            _bulkFallback++;
            if (_bulkScope != null) FlushScenes();
            return;
        }
        if (_bulkScope != null) FlushScenes();
        if (SceneRuns == null || SceneRuns.Count == 0) return;
        if (_batches == 0 && !_ready && !_flushing && method.Module.Assembly == _game &&
            method is MethodInfo { Name: "_Ready", IsStatic: false, IsGenericMethod: false } info &&
            info.ReturnType == typeof(void) && info.GetParameters().Length == 0 &&
            info.DeclaringType?.FullName is string name)
        {
            Array Read(string key) => (Array)patches.GetType().GetField(key)!.GetValue(patches)!;
            var posts = Read("postfixes");
            if (posts.Length == 1 && Read("prefixes").Length == 0 && Read("transpilers").Length == 0 &&
                Read("innerprefixes").Length == 0 && Read("innerpostfixes").Length == 0 && Read("finalizers").Length == 0)
            {
                var patch = posts.GetValue(0)!;
                if (patch.GetType().GetField("owner")?.GetValue(patch) is string owner &&
                    patch.GetType().GetProperty("PatchMethod")?.GetValue(patch) is MethodInfo { DeclaringType: Type container } &&
                    _portableAssemblies.Contains(container.Assembly))
                {
                    var original = Original(method).Method;
                    if (_expectedScene != (owner, container, name) || _sceneBatch.ContainsKey(original)) FlushScenes();
                    SceneRuns.TryGetValue((container.Module.ModuleVersionId, name), out var next);
                    _expectedScene = !string.IsNullOrEmpty(next) ? (owner, container, next) : null;
                    if (_expectedScene != null || _sceneBatch.Count != 0) _buildingScene = original;
                    return;
                }
            }
        }
        FlushScenes();
    }

    private void PreparePacketGroup(MethodBase method, object patches)
    {
        // A previous UpdateWrapper may have thrown before DetourMethod. Do not
        // publish a partial protocol while the mod is unwinding its owner.
        if (_buildingPacket != null) CancelPacketGroup();
        (string Owner, Type Container)? next = null;
        if (!_ready && _batches == 0 && method.Module.Assembly == _game &&
            method is MethodInfo { IsStatic: false, IsGenericMethod: false } info &&
            info.ReturnType == typeof(void) && info.Name is "Serialize" or "Deserialize" &&
            info.GetParameters() is [{ ParameterType: var packet }] && packet.Assembly == _game &&
            packet.FullName == "MegaCrit.Sts2.Core.Multiplayer.Serialization." +
                (info.Name == "Serialize" ? "PacketWriter" : "PacketReader"))
        {
            var type = patches.GetType();
            Array Read(string key) => (Array)type.GetField(key)!.GetValue(patches)!;
            var transpilers = Read("transpilers");
            if (transpilers.Length == 1 && Read("prefixes").Length == 0 && Read("postfixes").Length == 0 &&
                Read("innerprefixes").Length == 0 && Read("innerpostfixes").Length == 0 && Read("finalizers").Length == 0)
            {
                var patch = transpilers.GetValue(0)!;
                if (patch.GetType().GetField("owner")?.GetValue(patch) is string owner &&
                    patch.GetType().GetProperty("PatchMethod")?.GetValue(patch) is MethodInfo { DeclaringType: Type container } &&
                    _portableAssemblies.Contains(container.Assembly))
                    next = (owner, container);
            }
        }
        if (_packetGroup != next || (_packets.Count != 0 && _packets.ContainsKey(Original(method).Method))) FlushPackets();
        if (next == null) return;
        if (_cancelledOwners.ContainsKey(next.Value.Owner))
            throw new InvalidOperationException("Packet patch group cancelled; roll back the owner.");
        _packetGroup = next;
        _buildingPacket = Original(method).Method;
    }

    private void CancelPacketGroup()
    {
        if (_packetGroup is { } group) _cancelledOwners[group.Owner] = group.Container.Assembly;
        _log?.Invoke($"DLL MOD packet staging cancelled count={_packets.Count}");
        _packets.Clear();
        _buildingPacket = null;
        _packetGroup = null;
    }

    private void FlushPackets()
    {
        if (_buildingPacket != null) { CancelPacketGroup(); return; }
        if (_packets.Count == 0) return;
        try
        {
            var redirects = ResolvePointers(_packets.ToArray());
            _targets[_game!].Redirect(redirects);
            Progress(redirects.Length);
            string summary = $"DLL MOD packet methods={redirects.Length} updates=1";
            _log?.Invoke(summary);
            _boot?.Invoke(summary);
        }
        catch (Exception ex) { Refusal ??= ex.GetType().Name; throw; }
        finally { _packets.Clear(); _packetGroup = null; }
    }

    private MethodInfo? RouteCompiledPostfix(MethodBase method, object patches)
    {
        CheckThread();
        // Refuse an unsupported specialization before Harmony publishes its
        // patch table or we submit any delta. A caller may handle that refusal.
        // An error after publication remains fatal, including a failed flush.
        PrepareScene(method, patches);
        PreparePacketGroup(method, patches);
        if ((method.IsGenericMethod || method.DeclaringType?.IsGenericType == true) &&
            _targets.TryGetValue(method.Module.Assembly, out var updates))
        {
            try
            {
                if (!GenericEnabled) throw new NotSupportedException("Generic dispatch did not pass the device probe.");
                updates.Check(method);
            }
            catch (NotSupportedException)
            {
                _log?.Invoke($"DLL MOD preflight rejected generic token={method.MetadataToken:X8} published=false");
                throw;
            }
        }
        try { return _scenePostfix?.Route(method, patches); }
        catch (Exception e) { Refusal ??= e.Message; throw; }
    }

    private void Apply(MethodBase method, MethodBase replacement)
    {
        try { ApplyReplacement(method, replacement); }
        catch (Exception e) { Refusal ??= e.Message; throw; }
    }

    private Assembly? _portableGame;
    private readonly PortableStartup _portable = new();

    internal void EnablePortableBatches(Assembly game) => _portableGame = game;

    private void FinishPortable()
    {
        if (_portable.Stop()) FlushPending();
        _portableGame = null;
    }

    // BaseLib 3.4.10 performs two synchronous patch loops outside Harmony's
    // PatchAll batch. Only compact their first, exact sequence in the pinned game.
    private Assembly? _baseGame;
    private readonly Queue<string[]> _loops = new();
    private int _position;

    internal void EnableBaseLibBatches(Assembly game)
    {
        if (!_combine) return;
        _baseGame = game;
        _loops.Enqueue(new[] { "Card", "Relic", "Potion", "Reward", "Player", "Run" }
            .Select(n => "MegaCrit.Sts2.Core.Saves.MegaCritSerializerContext.Serializable" + n + "PropInit").ToArray());
        _loops.Enqueue((from act in new[] { "DeprecatedAct", "Glory", "Hive", "Overgrowth", "Underdocks" }
                        from name in new[] { "GenerateAllEncounters", "get_AllEvents" }
                        select "MegaCrit.Sts2.Core.Models.Acts." + act + "." + name).ToArray());
    }

    private void FinishLoop()
    {
        if (_position == 0) return;
        _loops.Dequeue();
        _position = 0;
        FlushPending();
    }

    private bool Compact(MethodBase method, MethodInfo target)
    {
        if (_batches != 0 || _loops.Count == 0) return false;
        string key = method.DeclaringType?.FullName + "." + method.Name;
        if (method.Module.Assembly != _baseGame || key != _loops.Peek()[_position])
        {
            FinishLoop();
            return false;
        }
        _pending.Add(method, target);
        if (++_position == _loops.Peek().Length) FinishLoop();
        return true;
    }

    // A transpiler or factory may introduce a member absent from the static
    // plan. Report exact protected game references without changing a loaded type.
    private void InspectWrapper(MethodInfo wrapper, byte[] body)
    {
        // Replacement runs on the setup thread. Reuse capacity, never
        // deduplicate across wrappers (the same token may mean another member).
        _wrapperTokens.Clear();
        foreach (var instruction in Instructions(body))
        {
            if (instruction.Kind is not (OperandType.InlineMethod or OperandType.InlineField)) continue;
            int token = instruction.Operand;
            if (!_wrapperTokens.Add(token)) continue;
            MemberInfo? member;
            try { member = wrapper.Module.ResolveMember(token); }
            catch (Exception e) when (e is ArgumentException or TypeLoadException or MissingMemberException) { continue; }
            if (member?.Module.Assembly != _game) continue;
            if ((member is FieldInfo { IsFamily: true } or MethodBase { IsFamily: true }) &&
                _unresolved.Add(member.MetadataToken))
                _log?.Invoke($"DLL MOD protected reference module={member.Module.ModuleVersionId} token={member.MetadataToken:X8}");
        }
    }

    private void ApplyReplacement(MethodBase method, MethodBase replacement)
    {
        CheckThread();
        if (!_targets.TryGetValue(method.Module.Assembly, out var updates))
            throw new NotSupportedException($"Method replacement target {method.DeclaringType?.FullName}.{method.Name} is in an unregistered assembly ({method.Module.Assembly.GetName().Name}).");
        if (replacement is not MethodInfo target)
            throw new NotSupportedException("Harmony did not provide a callable replacement method.");
        if (method.Module.Assembly == _game && method.DeclaringType?.FullName?.StartsWith(
            "MegaCrit.Sts2.Core.Multiplayer.Serialization.ModelIdSerializationCache", StringComparison.Ordinal) == true)
        {
            _log?.Invoke("DLL MOD serialization patch detected; keeping original property scan");
            _releaseSerializationFilter?.Invoke();
            _releaseSerializationFilter = null;
        }
        if (!_sceneReady && _portableAssemblies.Count != 0 && target is not DynamicMethod && target.GetMethodBody()?.GetILAsByteArray() is byte[] body)
            InspectWrapper(target, body);
        updates.Check(method);
        if (method is MethodInfo { IsGenericMethod: true } closed)
        {
            // The calli site is derived from the source. Never publish an
            // untyped pointer if the generated wrapper has a different ABI.
            var expected = closed.GetParameters().Select(p => p.ParameterType);
            if (!closed.IsStatic)
            {
                var receiver = closed.DeclaringType!;
                expected = expected.Prepend(receiver.IsValueType ? receiver.MakeByRefType() : receiver);
            }
            if (!target.IsStatic || target.ContainsGenericParameters || target.ReturnType != closed.ReturnType ||
                !expected.SequenceEqual(target.GetParameters().Select(p => p.ParameterType)))
                throw new NotSupportedException("Generic replacement signature mismatch.");
        }
        var original = Original(method).Method;
        if (_buildingScene == original)
        {
            _buildingScene = null;
            _sceneBatch.Add(original, target);
            if ((_expectedScene == null && _bulkScope == null) || _sceneBatch.Count >= (_directBatch ? 32 : 16)) FlushScenes();
            return;
        }
        if (_buildingPacket == original)
        {
            _packets.Add(original, target);
            _buildingPacket = null;
            return;
        }
        if (_portableGame != null && _batches == 0 && _position == 0)
        {
            var action = _portable.Accept(original.Module.Assembly == _portableGame ? original.MetadataToken : 0);
            if (action == PortableStartup.Step.Mismatch)
            {
                _log?.Invoke("DLL MOD portable order changed; restoring synchronous updates");
                FinishPortable();
            }
            else if (action is PortableStartup.Step.Queue or PortableStartup.Step.Commit)
            {
                _pending.Add(original, target);
                if (action == PortableStartup.Step.Commit) FlushPending();
                return;
            }
        }
        // Publish prior writes before an ungroupable call. Do not coalesce
        // repeated owners, generic instantiations or live gameplay patches.
        if (_startupGroups && !_ready && _batches > 0 && !_flushing)
        {
            if (_pending.Count != 0 && (_pending.Count >= 12 || original.IsGenericMethod || original.Module.Assembly != _game ||
                _pending.ContainsKey(original))) FlushPending();
            if (!original.IsGenericMethod && original.Module.Assembly == _game && !_afterModels.Contains(original))
            {
                _pending.Add(original, target);
                return;
            }
        }
        if (Compact(original, target)) return;
        if (_afterModels.Contains(original)) _deferred[original] = target;
        else if (_combine && _batches != 0 && !original.IsGenericMethod)
        {
            // Harmony supplies a complete replacement with all owners already
            // composed. Commit it now on repeat, before returning to the caller.
            if (_pending.ContainsKey(original))
            {
                _pending[original] = target;
                FlushPending();
                return;
            }
            if (_pending.Count != 0 && _pending.First().Key.Module.Assembly != original.Module.Assembly)
                FlushPending();
            _pending.Add(original, target);
        }
        else
        {
            updates.Redirect(new[] { (original, MethodDetour.FunctionPointer(target)) });
            Progress(1);
        }
    }

    // Redirects include re-patches. Only Harmony's final owner counts certify the pair.
    private void Progress(int count)
    {
        int previous = _redirects;
        _redirects += count;
        if (previous == 0 || previous / 64 != _redirects / 64)
            _log?.Invoke($"DLL MOD redirects applied={_redirects}");
    }

    private void Batch(bool start)
    {
        CheckThread();
        if (start)
        {
            FlushScenes();
            FlushPackets();
            if (_portable.Pending) FinishPortable();
            FinishLoop();
            if (++_batches == 1) Trace("batch-start");
            return;
        }
        if (_batches == 0) throw new InvalidOperationException("Unbalanced Harmony update batch.");
        if (--_batches != 0 || _pending.Count == 0) return;
        FlushPending();
    }

    // A large PatchAll used to allocate a DynamicMethod and delegate per
    // redirect. Keep Mono's interpreter ldftn contract and check each chunk
    // against the known single-target path before publishing any update.
    private (MethodBase, IntPtr)[] ResolvePointers(KeyValuePair<MethodBase, MethodInfo>[] entries)
    {
        var result = new (MethodBase, IntPtr)[entries.Length];
        const int size = 32;
        var values = new IntPtr[size];
        for (int start = 0; start < entries.Length; start += size)
        {
            int count = Math.Min(size, entries.Length - start);
            var first = MethodDetour.FunctionPointer(entries[start].Value);
            bool grouped = false;
            if (!_singlePointers && count > 1)
            {
                try
                {
                    var load = new DynamicMethod("BatchPointers", typeof(void), new[] { typeof(IntPtr[]) },
                        typeof(MethodDetour).Module, skipVisibility: true);
                    var il = load.GetILGenerator();
                    for (int i = 0; i < count; i++)
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldc_I4, i);
                        il.Emit(OpCodes.Ldftn, entries[start + i].Value);
                        il.Emit(OpCodes.Stelem_I);
                    }
                    il.Emit(OpCodes.Ret);
                    load.CreateDelegate<Action<IntPtr[]>>()(values);
                    grouped = values[0] == first && Array.IndexOf(values, IntPtr.Zero, 0, count) < 0;
                }
                catch (Exception ex) when (ex is NotSupportedException or InvalidProgramException or
                    ArgumentException or MemberAccessException or TypeLoadException)
                { grouped = false; }
                if (!grouped)
                {
                    _singlePointers = true;
                    _log?.Invoke("DLL MOD falling back to single ldftn");
                }
            }
            for (int i = 0; i < count; i++)
            {
                var entry = entries[start + i];
                result[start + i] = (entry.Key, i == 0 ? first :
                    grouped ? values[i] : MethodDetour.FunctionPointer(entry.Value));
            }
        }
        return result;
    }

    private void FlushPending()
    {
        Trace("batch-flush");
        try
        {
            foreach (var group in _pending.GroupBy(pair => pair.Key.Module.Assembly))
            {
                var redirects = ResolvePointers(group.ToArray());
                _targets[group.Key].Redirect(redirects);
                Progress(redirects.Length);
            }
        }
        catch (Exception e)
        {
            Refusal ??= e.Message;
            _log?.Invoke("DLL MOD batch failed " + e.GetType().Name);
            throw;
        }
        finally { _pending.Clear(); }
        Trace("batch-end");
    }

    private (MethodBase Method, MethodBody? Body) Original(MethodBase method)
    {
        CheckThread();
        if (method is DynamicMethod || !_targets.ContainsKey(method.Module.Assembly))
            return (method, method is DynamicMethod ? null : method.GetMethodBody());
        if (method.IsGenericMethod && method.GetGenericArguments().Length != 1)
            throw new NotSupportedException("Only single-argument method instantiations are supported.");
        var key = (method.Module, method.MetadataToken, method.DeclaringType,
            method.IsGenericMethod ? method.GetGenericArguments()[0] : null);
        if (!_originals.TryGetValue(key, out var original))
            _originals.Add(key, original = (method, method is MethodInfo { IsConstructedGenericMethod: true } closed
                ? Original(closed.GetGenericMethodDefinition()).Body : method.GetMethodBody()));
        return original;
    }

    public void Dispose()
    {
        _scenePostfix?.Dispose();
        foreach (string name in new[] { "BulkBoundary", "DeferProcessor", "Apply", "Batch", "Identity", "Body", "LoadGeneratedAssembly", "RouteCompiledPostfix" }) Bind(name, null);
        foreach (var target in _targets.Values)
            if (target != _borrowedFixture) target.Dispose();
        _targets.Clear();
        _pending.Clear();
        _originals.Clear();
        _afterModels.Clear();
        _initializers.Clear();
        _modelJobs.Clear();
        _sceneJobs.Clear();
        _factoryPhases.Clear();
        _portableAssemblies.Clear();
        _releaseSerializationFilter = null;
        _deferred.Clear();
        _packets.Clear();
        _sceneBatch.Clear();
        SceneRuns = null;
        _bulkAllowed.Clear();
        _bulkClass = null;
        _cancelledOwners.Clear();
    }
}
