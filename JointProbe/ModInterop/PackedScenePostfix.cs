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

    internal PackedScenePostfix(MethodInfo approved)
    {
        _approved = approved;
        var postfix = approved.CreateDelegate<Postfix>();
        _callback = (scene, result) => { postfix(scene, ref result); return result; };
        if (_slot.GetValue(null) != null) throw new InvalidOperationException("PackedScene postfix hook is already in use.");
    }

    internal MethodInfo? Route(MethodBase method, object patchInfo)
    {
        if (!Target.Equals(method)) return null;
        var info = patchInfo.GetType();
        Array Read(string name) => (Array)info.GetField(name)!.GetValue(patchInfo)!;
        foreach (string group in new[] { "prefixes", "transpilers", "finalizers", "innerprefixes", "innerpostfixes" })
            if (Read(group).Length != 0) throw new NotSupportedException("PackedScene supports only the approved postfix.");
        var postfixes = Read("postfixes");
        if (postfixes.Length == 0) { Dispose(); return Target; }
        var patch = postfixes.Length == 1 ? postfixes.GetValue(0) : null;
        if (patch == null || !_approved.Equals(patch.GetType().GetProperty("PatchMethod")!.GetValue(patch)))
            throw new NotSupportedException("Unapproved PackedScene postfix.");
        _slot.SetValue(null, _callback);
        return Target;
    }

    public void Dispose()
    {
        if (ReferenceEquals(_slot.GetValue(null), _callback)) _slot.SetValue(null, null);
    }
}
