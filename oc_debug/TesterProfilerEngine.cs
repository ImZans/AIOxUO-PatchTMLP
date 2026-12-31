#nullable enable
using System;
using System.Diagnostics;
using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.OcDebug;

/// <summary>
/// Zero-allocation Tester Telemetry Profiler for AIO OC DEBUG:
/// - Pre-allocated 2048-slot ring buffer + scratch sort buffer (ZERO per-frame GC allocations).
/// - Computes Avg FPS, 1% Low FPS, 0.1% Low FPS, P95 ms, P99 ms, Max Spike ms.
/// - Tracks Alloc MB/s (GC.GetTotalAllocatedBytes delta), Gen0/1/2 deltas, Managed Heap MiB,
///   Thermal Headroom/Pressure, and attached AIO suite modules.
/// </summary>
internal sealed class TesterProfilerEngine
{
    private const int RingCapacity = 2048;

    private readonly float[] frameRing = new float[RingCapacity];
    private readonly float[] sortScratch = new float[RingCapacity];

    private int ringCount;
    private int ringCursor;
    private long lastFrameTimestamp;
    private long windowStartTimestamp;

    private long prevAllocBytes;
    private int prevGen0;
    private int prevGen1;
    private int prevGen2;

    internal int ProbesEmitted { get; private set; }

    internal void Reset()
    {
        ringCount = 0;
        ringCursor = 0;
        lastFrameTimestamp = 0;
        windowStartTimestamp = Stopwatch.GetTimestamp();
        prevAllocBytes = SafeTotalAllocatedBytes();
        prevGen0 = GC.CollectionCount(0);
        prevGen1 = GC.CollectionCount(1);
        prevGen2 = GC.CollectionCount(2);
        ProbesEmitted = 0;
    }

    internal void SampleFrame()
    {
        long now = Stopwatch.GetTimestamp();
        if (lastFrameTimestamp == 0)
        {
            lastFrameTimestamp = now;
            if (windowStartTimestamp == 0)
                windowStartTimestamp = now;
            return;
        }

        double dtMs = (now - lastFrameTimestamp) * 1000.0 / Stopwatch.Frequency;
        lastFrameTimestamp = now;

        if (dtMs <= 0.25 || dtMs > 500.0)
            return;

        frameRing[ringCursor] = (float)dtMs;
        ringCursor = (ringCursor + 1) % RingCapacity;
        if (ringCount < RingCapacity)
            ringCount++;
    }

    internal string? TryEmitProbe(
        int intervalSec,
        bool bossActive,
        int state,
        bool logAllocAndGc,
        float thermalHeadroom,
        int thermalPressure,
        long adpfHints)
    {
        long now = Stopwatch.GetTimestamp();
        if (windowStartTimestamp == 0)
        {
            windowStartTimestamp = now;
            return null;
        }

        double elapsedSec = (now - windowStartTimestamp) / (double)Stopwatch.Frequency;
        if (elapsedSec < intervalSec)
            return null;

        int n = ringCount;
        windowStartTimestamp = now;
        ringCount = 0;
        ringCursor = 0;

        double avgMs = 16.67;
        double p95Ms = 16.67;
        double p99Ms = 16.67;
        double maxMs = 16.67;
        double low1Fps = 60.0;
        double low01Fps = 60.0;

        if (n > 0)
        {
            Array.Copy(frameRing, 0, sortScratch, 0, n);
            Array.Sort(sortScratch, 0, n);

            double sum = 0.0;
            for (int i = 0; i < n; i++)
                sum += sortScratch[i];

            avgMs = sum / n;
            p95Ms = sortScratch[Math.Clamp((int)(n * 0.95), 0, n - 1)];
            p99Ms = sortScratch[Math.Clamp((int)(n * 0.99), 0, n - 1)];
            maxMs = sortScratch[n - 1];

            int tail1 = Math.Max(1, n / 100);
            double tail1Sum = 0.0;
            for (int i = n - tail1; i < n; i++)
                tail1Sum += sortScratch[i];
            double tail1Avg = tail1Sum / tail1;
            low1Fps = tail1Avg > 0.01 ? Math.Min(240.0, 1000.0 / tail1Avg) : 60.0;

            int tail01 = Math.Max(1, n / 1000);
            double tail01Sum = 0.0;
            for (int i = n - tail01; i < n; i++)
                tail01Sum += sortScratch[i];
            double tail01Avg = tail01Sum / tail01;
            low01Fps = tail01Avg > 0.01 ? Math.Min(240.0, 1000.0 / tail01Avg) : 60.0;
        }

        double avgFps = avgMs > 0.01 ? Math.Min(240.0, 1000.0 / avgMs) : 60.0;
        long heapMb = GC.GetTotalMemory(false) / (1024L * 1024L);

        string allocText = string.Empty;
        if (logAllocAndGc)
        {
            long curAlloc = SafeTotalAllocatedBytes();
            int g0 = GC.CollectionCount(0);
            int g1 = GC.CollectionCount(1);
            int g2 = GC.CollectionCount(2);

            double allocMbPerSec = elapsedSec > 0.1
                ? Math.Max(0.0, (curAlloc - prevAllocBytes) / (1024.0 * 1024.0) / elapsedSec)
                : 0.0;
            allocText = $" | alloc={allocMbPerSec:F1}MB/s gc=+{g0 - prevGen0}/+{g1 - prevGen1}/+{g2 - prevGen2}";

            prevAllocBytes = curAlloc;
            prevGen0 = g0;
            prevGen1 = g1;
            prevGen2 = g2;
        }

        string thermStr = float.IsNaN(thermalHeadroom)
            ? $"p={thermalPressure}"
            : $"hr={thermalHeadroom:F2},p={thermalPressure}";

        ProbesEmitted++;
        return $"[AIO:oc_debug] PROBE#{ProbesEmitted} | frames={n} fps={avgFps:F1} (avg={avgMs:F1}ms p95={p95Ms:F1}ms p99={p99Ms:F1}ms max={maxMs:F1}ms) | " +
               $"1%low={low1Fps:F1} 0.1%low={low01Fps:F1} | heap={heapMb}MiB{allocText} | therm=({thermStr}) adpfHints={adpfHints} | boss={bossActive} st={state}";
    }

    private static long SafeTotalAllocatedBytes()
    {
        try { return GC.GetTotalAllocatedBytes(precise: false); }
        catch { return 0L; }
    }
}
