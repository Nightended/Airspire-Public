using System;

// Pure policy shared with desktop smoke tests. A negative budget means unavailable.
internal sealed class RoomPolicy
{
    internal const long MiB = 1L << 20;
    private static readonly int[] Limits = { 350, 200, 100, 50 };
    internal int Level { get; private set; }
    private int rooms, major = -1;
    private long baseline;
    private ulong retryAt;
    private bool inTransition;
    internal static bool TightStartup(int dllCount, long available) =>
        dllCount >= 2 && available >= 0 && available < 256 * MiB;

    internal bool AtMenu(ulong now, int dllCount, long available)
    {
        if (!TightStartup(dllCount, available) || now < retryAt) return false;
        // Share a short cooldown with room transitions. Never force a second
        // collection on the frame the user taps Continue.
        retryAt = now + 10000;
        return true;
    }

    internal static bool TurnStopped(string line) =>
        line.Contains("turn loop died while its combat is in progress", StringComparison.Ordinal);

    // Built-in restart signals this boundary after CleanUp and before SetUp.
    // It can be shorter than the polling interval. Share the transition cooldown.
    internal bool AfterCleanup(ulong now, long available)
    {
        if (available < 0 || available >= 100 * MiB || now < retryAt) return false;
        retryAt = now + 30000;
        rooms = 0;
        return true;
    }

    internal bool Observe(ulong now, long available, long heap, int collections,
        bool entered, bool changing, bool safe, bool multiMod = false)
    {
        if (available >= 0)
        {
            while (Level < Limits.Length && available < Limits[Level] * MiB) Level++;
            while (Level > 0 && available >= (Limits[Level - 1] + 32) * MiB) Level--;
        }
        if (major != collections)
        {
            major = collections;
            baseline = heap;
            rooms = 0;
        }
        if (entered) rooms++;
        if (!changing) inTransition = false;
        if (!changing || !safe || inTransition || now < retryAt) return false;
        bool growth = heap - baseline >= 28 * MiB;
        if (!(multiMod && Level >= 2) && Level < 3 && !growth && rooms < (Level >= 2 ? 2 : 4)) return false;
        inTransition = true;
        retryAt = now + (Level == 4 ? 10000UL : 30000UL);
        rooms = 0;
        baseline = heap;
        return true;
    }
}
