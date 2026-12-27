#nullable enable
using System;

// Measure actual process-frame intervals, not Godot's smoothed delta.
// Fixed storage; no file I/O, reflection or allocations on normal frames.
internal sealed class FrameRecorder
{
    private readonly int[] samples = new int[1024];
    private int count, slow, g0, g1, g2;
    private ulong start, last;
    private readonly string mode;
    private readonly Action<string> log;
    private readonly Func<long> footprint, available;
    private bool inCombat, started;
    private long allocated, priorAllocation, peakAllocation;
    private int peakFloor;
    private bool peakCombat;
    private int peakUs, priorGen0, peakGc;
    private readonly Action<string>? spike;

    internal FrameRecorder(string mode, Action<string> log, Func<long> footprint, Func<long> available, Action<string>? spike = null)
    {
        this.spike = spike;
        this.mode = mode;
        this.log = log;
        this.footprint = footprint;
        this.available = available;
    }

    internal void Suspend()
    {
        if (started && count > 0) Publish();
        started = false;
    }

    private void Begin(ulong now, bool combat)
    {
        started = true;
        start = last = now;
        count = slow = 0;
        inCombat = combat;
        peakUs = 0;
        allocated = priorAllocation = GC.GetAllocatedBytesForCurrentThread();
        g0 = priorGen0 = GC.CollectionCount(0);
        g1 = GC.CollectionCount(1);
        g2 = GC.CollectionCount(2);
    }

    internal void Tick(ulong now, bool combat, int floor = -1)
    {
        if (!started || now < last) { Begin(now, combat); return; }
        if (now == last) return;
        int us = (int)Math.Min((ulong)int.MaxValue, now - last);
        if (spike != null)
        {
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            int gen0 = GC.CollectionCount(0);
            if (us > peakUs)
            {
                peakUs = us;
                peakFloor = floor;
                peakCombat = combat;
                peakAllocation = Math.Max(0, bytes - priorAllocation);
                peakGc = gen0 - priorGen0;
            }
            priorAllocation = bytes;
            priorGen0 = gen0;
        }
        samples[count++] = us;
        if (us >= 50000) slow++;
        last = now;
        if (now - start < 5000000 && count < samples.Length && inCombat == combat) return;
        Publish();
        Begin(now, combat);
    }

    private void Publish()
    {
        if (peakUs >= 250000)
            spike?.Invoke($"floor={peakFloor} combat={peakCombat} us={peakUs} mainBytes={peakAllocation} gc0={peakGc}");
        Array.Sort(samples, 0, count);
        int p95 = samples[(count * 95 - 1) / 100], p99 = samples[(count * 99 - 1) / 100];
        int gen0 = GC.CollectionCount(0) - g0, gen1 = GC.CollectionCount(1) - g1, gen2 = GC.CollectionCount(2) - g2;
        log(FormattableString.Invariant($"PERF mode={mode} combat={inCombat} frames={count} elapsedUs={last-start} fps={count*1000000.0/(last-start):F1} p95Us={p95} p99Us={p99} maxUs={samples[count-1]} slow50={slow} gc={gen0},{gen1},{gen2} managed={GC.GetTotalMemory(false)} footprint={footprint()} available={available()} mainAllocated={GC.GetAllocatedBytesForCurrentThread()-allocated}"));
    }
}
