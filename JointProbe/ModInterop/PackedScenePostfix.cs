using System;
using System.Reflection;
using Godot;

namespace Airspire.ModInterop;

// Only a caller-approved postfix can use the compiled PackedScene dispatch point.
internal sealed class PackedScenePostfix : IDisposable
{
    internal static readonly MethodInfo Target = typeof(PackedScene).GetMethod("Instantiate",
        genericParameterCount: 0, new[] { typeof(PackedScene.GenEditState) })!;
    private delegate void Postfix(PackedScene scene, ref Node result);

    private readonly FieldInfo _slot = typeof(PackedScene).GetField("AirspireInstantiatePostfix", BindingFlags.Public | BindingFlags.Static)
        ?? throw new MissingFieldException("GodotSharp has no compiled scene postfix hook.");
    private readonly MethodInfo _approved;
    private readonly Func<PackedScene, Node, Node> _callback;

    private int _measureThread;
    private long _calls, _ticks, _longest;

    internal Func<string> Measure()
    {
        _measureThread = System.Environment.CurrentManagedThreadId;
        return () =>
        {
            long Micros(long ticks) => (long)(ticks * (1000000d / System.Diagnostics.Stopwatch.Frequency));
            string report = $"PATCH BaseLib.SceneConversion mainCalls={_calls} totalUs={Micros(_ticks)} maxUs={Micros(_longest)}";
            _calls = _ticks = _longest = 0;
            return report;
        };
    }

    internal PackedScenePostfix(MethodInfo approved)
    {
        _approved = approved;
        var postfix = approved.CreateDelegate<Postfix>();
        _callback = (scene, result) =>
        {
            if (_measureThread == 0 || _measureThread != System.Environment.CurrentManagedThreadId) { postfix(scene, ref result); return result; }
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            postfix(scene, ref result);
            long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - start;
            _calls++;
            _ticks += elapsed;
            _longest = Math.Max(_longest, elapsed);
            return result;
        };
        if (_slot.GetValue(null) != null) throw new InvalidOperationException("PackedScene postfix hook is already in use.");
    }

    // Mono can materialize distinct reflection objects for the same MethodDef.
    // A token alone is local to a module. Never accept a different load context.
    internal static bool SameDefinition(MethodInfo expected, MethodBase candidate)
    {
        if (ReferenceEquals(expected, candidate)) return true;
        return candidate is MethodInfo actual && !actual.IsGenericMethod && !expected.IsGenericMethod &&
            expected.DeclaringType != null && actual.DeclaringType == expected.DeclaringType &&
            actual.IsStatic == expected.IsStatic && actual.Name == expected.Name &&
            ReferenceEquals(actual.Module.Assembly, expected.Module.Assembly) &&
            actual.Module.ModuleVersionId == expected.Module.ModuleVersionId &&
            (expected.MetadataToken >> 24) == 6 && actual.MetadataToken == expected.MetadataToken;
    }

    private static string Describe(MethodInfo method) =>
        $"{method.DeclaringType?.FullName}.{method.Name} module={method.Module.ModuleVersionId} token={method.MetadataToken:X8}";

    internal MethodInfo? Route(MethodBase method, object patchInfo)
    {
        if (!SameDefinition(Target, method)) return null;
        var info = patchInfo.GetType();
        Array Read(string name) => (Array)info.GetField(name)!.GetValue(patchInfo)!;
        foreach (string group in new[] { "prefixes", "transpilers", "finalizers", "innerprefixes", "innerpostfixes" })
            if (Read(group).Length != 0) throw new NotSupportedException("PackedScene supports only the approved postfix.");
        var postfixes = Read("postfixes");
        if (postfixes.Length == 0) { Dispose(); return Target; }
        if (postfixes.Length != 1)
            throw new NotSupportedException($"Expected one PackedScene postfix, got {postfixes.Length}.");
        var patch = postfixes.GetValue(0);
        if (patch?.GetType().GetProperty("PatchMethod")?.GetValue(patch) is not MethodInfo actual)
            throw new NotSupportedException($"Missing PackedScene PatchMethod. Expected {Describe(_approved)}.");
        if (!SameDefinition(_approved, actual))
            throw new NotSupportedException($"PackedScene postfix mismatch. Expected {Describe(_approved)}, got {Describe(actual)}.");
        _slot.SetValue(null, _callback);
        return Target;
    }

    public void Dispose()
    {
        if (ReferenceEquals(_slot.GetValue(null), _callback)) _slot.SetValue(null, null);
    }
}
