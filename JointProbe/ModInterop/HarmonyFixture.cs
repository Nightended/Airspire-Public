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

public struct FirstPacket { public long Id; }
public struct SecondPacket { public int Size; }
public struct OtherPacket { public byte Value; }

public sealed class Bus
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int Send<T>(int value, T message, out int length) =>
        Copy(typeof(T) == typeof(FirstPacket) ? value : value + 1, out length);

    private static int Copy(int value, out int length) => length = value;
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
