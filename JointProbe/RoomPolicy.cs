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
    // os_proc_available_memory is process headroom, not system free RAM.
    internal static bool Constrained(int mods, long footprint, long available) =>
        mods >= 2 && footprint > 0 && footprint <= 2304 * MiB &&
        available > 0 && available <= 2304 * MiB - footprint;

    internal static (int X, int Y) RenderTarget(int width, int height)
    {
        if (width < 1 || height < 1 || width <= 1440) return (width, height);
        return (1440, (int)Math.Round(1440.0 * height / width));
    }

    private ulong eventRetry;
    internal bool EventPressure(ulong now, long available, long heap, bool idleEvent)
    {
        if (!idleEvent || available < 0 || available >= 96 * MiB || now < retryAt ||
            now < eventRetry || major < 0 || heap - baseline < 8 * MiB) return false;
        eventRetry = now + 20000;
        retryAt = now + 10000;
        baseline = heap;
        return true;
    }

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

    // A scene signal can arrive while a subtree is being added. Consume only
    // at the next idle sample. Never save a request for an unrelated room.
    private ulong boundaryUntil;
    internal void QueueBoundary(ulong now) => boundaryUntil = now + 2000;
    internal enum EntryAction { None, Trim, Collect }
    internal EntryAction TakeBoundary(ulong now, long available, bool idle)
    {
        if (now > boundaryUntil) boundaryUntil = 0;
        if (boundaryUntil == 0 || !idle) return EntryAction.None;
        boundaryUntil = 0;
        if (available < 0 || available >= 200 * MiB) return EntryAction.None;
        if (now < retryAt) return available < 100 * MiB ? EntryAction.Trim : EntryAction.None;
        retryAt = now + 10000;
        return EntryAction.Collect;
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
