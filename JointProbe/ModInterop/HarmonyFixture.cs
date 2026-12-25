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
    public static int Sum(int value, Offset offset) => value + offset.Value;
}

public sealed class Offset
{
    public int Value => 4;
}
