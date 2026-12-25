using System.Runtime.CompilerServices;

namespace Airspire.HarmonyFixture;

public static class Arithmetic
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Sum(int value) => value + 4;
}
