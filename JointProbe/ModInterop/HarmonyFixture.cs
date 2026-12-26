using System.Runtime.CompilerServices;

namespace Airspire.HarmonyFixture;

public static class Arithmetic
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int MetadataProbe() => 3;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int BeforeUpdate() => 7;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int AfterUpdate() => 11;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int BatchBefore(int input) => input - 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int BatchAfter(int input) => input + 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Sum(int value, Offset offset) => value + offset.Value;
}

// Exercise the same visibility and virtual dispatch as the adapted Reward getter.
public abstract class OffsetBase
{
    protected internal abstract int Value { get; }
}

public sealed class Offset : OffsetBase
{
    protected internal override int Value => 4;
}
