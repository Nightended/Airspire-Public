using System;
using Godot;
using System.Runtime.CompilerServices;

namespace AirspireSyntheticEntry;

public static class Bindings
{
    public static int Run(int input, Action<int> progress, Func<int,int> move, Action<string> log)
    {
        RuntimeChecks.Check(input, progress, log);
        // Report independent diagnostics without blocking the established scene path.
        Probe("TEXT", TextPrimitives, log);
        Probe("TYPE", NodeIdentity, log);
        int offset = Position(input);
        progress(14);
        int actual = move(offset);
        if (actual != offset) throw new InvalidOperationException("Scene readback");
        return actual;
    }

    private static void Probe(string name, Func<bool> check, Action<string> log)
    {
        try { log(name + (check() ? " OK" : " FAIL")); }
        catch (Exception ex) { log(name + " FAIL " + ex); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TextPrimitives()
    {
        int value = 123;
        ref byte start = ref Unsafe.As<int, byte>(ref value);
        return Unsafe.SizeOf<int>() == 4 && Unsafe.ReadUnaligned<int>(ref start) == value &&
            Unsafe.AddByteOffset(ref start, (IntPtr)1) == 0 && BitConverter.IsLittleEndian;
    }

    // Load the external subtype, never create a second Godot runtime.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool NodeIdentity() =>
        typeof(ExternalNode).BaseType == typeof(Node) &&
        typeof(ExternalNode).Assembly == typeof(Bindings).Assembly &&
        typeof(Node).Assembly == typeof(Vector2I).Assembly;

    // No second initialization of Godot's native API inside Mono.
    private static int Position(int input)
    {
        var api = typeof(Vector2I).Assembly;
        if (typeof(Label).Assembly != api || !typeof(Control).IsAssignableFrom(typeof(Label)) ||
            api.GetName().Name != "GodotSharp" || api.GetName().Version != new Version(4, 5, 1, 0))
            throw new TypeLoadException("GodotSharp");
        var delta = new Vector2I(input - 8, 0) * 64;
        return (new Vector2I(32, 14) + delta).X;
    }
}

public partial class ExternalNode : Node { }
