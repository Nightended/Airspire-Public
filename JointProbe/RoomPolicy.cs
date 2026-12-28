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
        mods >= 1 && footprint > 0 && footprint <= 2304 * MiB &&
        available > 0 && available <= 2304 * MiB - footprint;

    internal static (int X, int Y) RenderTarget(int width, int height, bool lateAct = false)
    {
        int cap = lateAct ? 1152 : 1440;
        if (height < 1 || width <= cap) return (width, height);
        return (cap, (int)Math.Round((double)cap * height / width));
    }

    // Count consecutive two-second combat windows. Clamp single travel/GC
    // stalls so one blocked load cannot select a smaller surface for the run.
    private int windowFrames, slowWindows;
    private ulong windowUs, lastUs;
    internal bool SlowCombat { get; private set; }
    internal void Frame(ulong nowUs, bool combat)
    {
        ulong gap = nowUs > lastUs ? nowUs - lastUs : 0;
        if (!combat || lastUs == 0 || gap == 0 || gap > 1000000)
        {
            windowUs = 0;
            windowFrames = slowWindows = 0;
            lastUs = combat ? nowUs : 0;
            return;
        }
        lastUs = nowUs;
        windowUs += Math.Min(gap, 125000UL);
        windowFrames++;
        if (windowUs < 2000000) return;
        slowWindows = (ulong)windowFrames * 1000000 < 26 * windowUs ? slowWindows + 1 : 0;
        SlowCombat = slowWindows >= 3;
        windowUs = 0;
        windowFrames = 0;
    }

    internal bool ScaleDown(int act, long available, bool quiet, bool playerIdle) =>
        available >= 96 * MiB && (quiet && available < (act >= 2 ? 384 : 200) * MiB ||
            (quiet || playerIdle) && SlowCombat && available < 640 * MiB);

    internal static bool MayWarm(long available, long startAvailable, ulong now, ulong blockedUntil) =>
        now >= blockedUntil && available >= 384 * MiB &&
        (startAvailable < 0 || startAvailable - available < 24 * MiB);

    private ulong majorAt, exitUntil, idleSince, combatRetry;
    private bool mapServiced;
    internal void ResetRun()
    {
        Frame(0, false);
        SlowCombat = false;
        major = -1;
        rooms = Level = 0;
        baseline = 0;
        exitUntil = idleSince = boundaryUntil = eventRetry = combatRetry = retryAt = majorAt = 0;
        mapServiced = inTransition = false;
    }
    internal void RoomExited(ulong now) => exitUntil = now + 3500;
    internal bool ExitPending(ulong now) => exitUntil != 0 && now <= exitUntil;

    // Cover the case where the travel task outlasts the fade. Never run
    // inside RoomExited or while the executor owns a running action.
    internal string? BetweenRooms(ulong now, long available, long heap, bool emptyIdle, bool mapIdle)
    {
        bool exited = emptyIdle && ExitPending(now);
        if (!exited && (!mapIdle || mapServiced)) return null;
        if (available < 0 || available >= 200 * MiB || now < retryAt || now < majorAt + 2000) return null;
        if (available >= 96 * MiB && heap - baseline < 12 * MiB && rooms < 2) return null;
        exitUntil = 0;
        mapServiced = true;
        retryAt = now + 10000;
        baseline = heap;
        rooms = 0;
        return exited ? "exit" : "map";
    }

    // Require two nearby observations of an idle player turn. Drop a stale
    // sample after a stalled frame. Reset growth on an intervening major GC.
    internal bool CombatPressure(ulong now, long available, long heap, bool idle)
    {
        if (!idle || available < 0 || available >= 112 * MiB || now < retryAt ||
            now < combatRetry || major < 0 || now < majorAt + 2500 ||
            heap - baseline < (available < 48 * MiB ? 6 : 16) * MiB)
        {
            idleSince = 0;
            return false;
        }
        if (idleSince == 0 || now - idleSince > 850) { idleSince = now; return false; }
        if (now - idleSince < 120) return false;
        idleSince = 0;
        combatRetry = now + (available < 48 * MiB ? 10000UL : 16000UL);
        retryAt = now + 6000;
        baseline = heap;
        return true;
    }
    internal bool ConfirmingIdle => idleSince != 0;

    // A negative Godot counter can wrap to a huge unsigned value on iOS.
    internal static long TextureBytes(ulong raw) => raw > long.MaxValue ? -1 : (long)raw;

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

    // Skip optional atlas staging during a large mod startup. Keep the
    // lower forced-collection threshold separate to avoid repeated full GCs.
    internal static bool DeferAtlases(int dllCount, long available) =>
        dllCount > 0 && available >= 0 && available < 512 * MiB;

    internal static bool TightStartup(int dllCount, long available) =>
        dllCount >= 1 && available >= 0 && available < 256 * MiB;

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
            majorAt = now;
            idleSince = 0;
            baseline = heap;
            rooms = 0;
        }
        if (entered)
        {
            rooms++;
            mapServiced = false;
            exitUntil = idleSince = 0;
        }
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
