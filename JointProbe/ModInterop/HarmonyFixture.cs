using System.Runtime.CompilerServices;

namespace Airspire.HarmonyFixture;

public static class Arithmetic
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Sum(int value, Offset offset) => value + offset.Value;
}

public sealed class Offset
{
    public int Value => 4;
}
