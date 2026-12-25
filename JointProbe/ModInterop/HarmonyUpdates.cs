using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;

namespace Airspire.ModInterop;

// Replacement IL is handed to the runtime's metadata updater. Only assemblies
// explicitly registered by the caller may be changed.
internal sealed class HarmonyUpdates : IDisposable
{
    private readonly Type _hooks;
    private readonly Dictionary<Assembly, MethodDetour> _targets = new();
    private readonly Dictionary<(Module, int, Type?), (MethodBase Method, MethodBody? Body)> _originals = new();
    private readonly Dictionary<MethodBase, MethodInfo> _pending = new();
    private readonly int _thread = Environment.CurrentManagedThreadId;
    private int _batches;

    internal HarmonyUpdates(Assembly harmony)
    {
        if (!MetadataUpdater.IsSupported)
            throw new NotSupportedException("Mono metadata updates are unavailable.");
        _hooks = harmony.GetType("HarmonyLib.HostDetour", throwOnError: true)!;
        Bind("Apply", (Action<MethodBase, MethodBase>)Apply);
        Bind("Batch", (Action<bool>)Batch);
        Bind("Identity", (Func<MethodBase, MethodBase>)(method => Original(method).Method));
        Bind("Body", (Func<MethodBase, MethodBody?>)(method => Original(method).Body));
    }

    internal void Register(Assembly assembly, byte[] image)
    {
        CheckThread();
        if (_targets.ContainsKey(assembly)) throw new InvalidOperationException("Duplicate method-update target.");
        var updates = new MethodDetour(assembly, image);
        try
        {
            updates.Redirect(Array.Empty<(MethodBase, IntPtr)>());
            _targets.Add(assembly, updates);
        }
        catch { updates.Dispose(); throw; }
    }

    private void Bind(string name, Delegate? handler) =>
        (_hooks.GetField(name, BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingFieldException(_hooks.FullName, name)).SetValue(null, handler);

    private void CheckThread()
    {
        if (Environment.CurrentManagedThreadId != _thread)
            throw new InvalidOperationException("Method replacements must run on the setup thread.");
    }

    private void Apply(MethodBase method, MethodBase replacement)
    {
        CheckThread();
        if (!_targets.TryGetValue(method.Module.Assembly, out var updates) || replacement is not MethodInfo target)
            throw new NotSupportedException("Method replacement target is outside the registered assemblies.");
        updates.Check(method);
        var original = Original(method).Method;
        if (_batches != 0) _pending[original] = target;
        else updates.Redirect(new[] { (original, MethodDetour.FunctionPointer(target)) });
    }

    private void Batch(bool start)
    {
        CheckThread();
        if (start) { _batches++; return; }
        if (_batches == 0) throw new InvalidOperationException("Unbalanced Harmony update batch.");
        if (--_batches != 0 || _pending.Count == 0) return;
        var pending = _pending.ToArray();
        _pending.Clear();
        foreach (var group in pending.GroupBy(pair => pair.Key.Module.Assembly))
            _targets[group.Key].Redirect(group.Select(pair => (pair.Key, MethodDetour.FunctionPointer(pair.Value))).ToArray());
    }

    private (MethodBase Method, MethodBody? Body) Original(MethodBase method)
    {
        CheckThread();
        if (method is DynamicMethod || !_targets.ContainsKey(method.Module.Assembly))
            return (method, method is DynamicMethod ? null : method.GetMethodBody());
        var key = (method.Module, method.MetadataToken, method.DeclaringType);
        if (!_originals.TryGetValue(key, out var original))
            _originals.Add(key, original = (method, method.GetMethodBody()));
        return original;
    }

    public void Dispose()
    {
        foreach (string name in new[] { "Apply", "Batch", "Identity", "Body" }) Bind(name, null);
        foreach (var target in _targets.Values) target.Dispose();
        _targets.Clear();
        _pending.Clear();
        _originals.Clear();
    }
}
