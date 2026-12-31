#nullable enable
using System;
using System.Runtime;
using Dimensity8300AIO.Shared;
using Terraria;

namespace Dimensity8300AIO.CalamityLE;

/// <summary>
/// Zero-hook Low-RAM Survival Watchdog engineered for 3-4 GB RAM Android phones running Calamity:
/// - Monitors GC.GetTotalMemory(false) every 300 ticks (5s) against RamGuardThresholdMb.
/// - Under soft memory pressure: trims off-screen vanilla dust &amp; excess gore, invokes optional
///   Calamity particle/metaball trim callback, and runs non-blocking Gen2 GC ONLY when calm
///   (!bossActive) or at critical ceiling (threshold + 220 MiB) so boss dodging never stutters.
/// - On world-exit / menu transition after gameplay: performs one clean LOH compaction
///   (GCSettings.LargeObjectHeapCompactionMode = CompactOnce) so Android LMK doesn't kill the
///   process on the next world reload.
/// - Zero MonoMod hooks: safely runs even alongside AIO 1 or UltraOptimizer.
/// </summary>
internal sealed class LowRamMemoryGuard
{
    private const ulong MonitorIntervalTicks = 300UL;   // 5 seconds
    private const ulong GcCooldownTicks = 1800UL;       // 30 seconds minimum between soft Gen2 nudges
    private const long CriticalOffsetMb = 220L;

    private CalamityLeConfig cfg = new();
    private AioCompanion? companion;
    private Action? trimCalamityPoolsCallback;

    private ulong lastGcTick;
    private bool sawInWorld;
    private bool active;

    private bool ownsRamGuard;

    internal bool OwnsRamGuard => ownsRamGuard;
    internal long LastHeapMb { get; private set; }
    internal int SoftPressureTrims { get; private set; }
    internal int NonBlockingGcRuns { get; private set; }
    internal int MenuLohCompactions { get; private set; }

    internal void Bind(CalamityLeConfig config, AioCompanion comp, Action? trimPoolsCallback, AioPatchHealth health)
    {
        cfg = config;
        companion = comp;
        trimCalamityPoolsCallback = trimPoolsCallback;
        lastGcTick = 0UL;
        sawInWorld = false;
        LastHeapMb = GC.GetTotalMemory(false) / (1024L * 1024L);

        ownsRamGuard = AioHubSchema.TryClaimLowRamGuardOwner(AioHubSchema.RamOwnerLec);
        if (!ownsRamGuard)
        {
            active = false;
            health.RecordYielded("LowRamGuard", "AIO_LEF");
            return;
        }

        active = true;
        health.RecordActive("LowRamGuard", 0, $"thr={cfg.RamGuardThresholdMb}MiB");
    }

    internal void Tick(bool bossActive, ulong tick)
    {
        if (!active || Main.dedServ)
            return;

        if (Main.gameMenu)
        {
            if (sawInWorld)
            {
                sawInWorld = false;
                if (!AioHubSchema.IsOcSuppressGcTrim)
                    PerformMenuLohCompaction();
            }
            return;
        }

        sawInWorld = true;

        if ((tick % MonitorIntervalTicks) != 0UL)
            return;

        long heapMb = GC.GetTotalMemory(false) / (1024L * 1024L);
        LastHeapMb = heapMb;

        long threshold = cfg.RamGuardThresholdMb;
        if (heapMb < threshold)
            return;

        SoftPressureTrims++;
        TrimOffscreenDustAndExcessGore();
        try { trimCalamityPoolsCallback?.Invoke(); }
        catch { }

        if (AioHubSchema.IsOcSuppressGcTrim)
            return;

        bool critical = heapMb >= threshold + CriticalOffsetMb;
        bool cooldownElapsed = lastGcTick == 0UL || (tick - lastGcTick) >= GcCooldownTicks;

        if (cooldownElapsed && (!bossActive || critical))
        {
            lastGcTick = tick;
            NonBlockingGcRuns++;
            try
            {
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            }
            catch
            {
                // Ignore if runtime rejects background GC.
            }
        }
    }

    internal void OnPreDrawMenuCheck()
    {
        if (!active || Main.dedServ)
            return;

        if (Main.gameMenu && sawInWorld)
        {
            sawInWorld = false;
            PerformMenuLohCompaction();
        }
    }

    private void PerformMenuLohCompaction()
    {
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            MenuLohCompactions++;
            LastHeapMb = GC.GetTotalMemory(false) / (1024L * 1024L);
        }
        catch
        {
            // Safe fallback.
        }
    }

    private void TrimOffscreenDustAndExcessGore()
    {
        float minX = companion is not null && companion.DustMaxX > companion.DustMinX
            ? companion.DustMinX
            : Main.screenPosition.X - cfg.CullMarginPx;
        float maxX = companion is not null && companion.DustMaxX > companion.DustMinX
            ? companion.DustMaxX
            : Main.screenPosition.X + Main.screenWidth + cfg.CullMarginPx;
        float minY = companion is not null && companion.DustMaxY > companion.DustMinY
            ? companion.DustMinY
            : Main.screenPosition.Y - cfg.CullMarginPx;
        float maxY = companion is not null && companion.DustMaxY > companion.DustMinY
            ? companion.DustMaxY
            : Main.screenPosition.Y + Main.screenHeight + cfg.CullMarginPx;

        // 1. Deactivate strictly off-screen vanilla dust under RAM pressure
        Dust[]? dusts = Main.dust;
        if (dusts is not null)
        {
            int limit = Math.Min(Main.maxDust, dusts.Length);
            for (int i = 0; i < limit; i++)
            {
                Dust? d = dusts[i];
                if (d is null || !d.active)
                    continue;
                if (d.position.X < minX || d.position.X > maxX || d.position.Y < minY || d.position.Y > maxY)
                    d.active = false;
            }
        }

        // 2. Trim excess gore above LowEndGoreCap (off-screen first, then excess)
        Gore[]? gores = Main.gore;
        if (gores is not null)
        {
            int limit = Math.Min(Main.maxGore, gores.Length);
            int activeCount = 0;
            for (int i = 0; i < limit; i++)
            {
                Gore? g = gores[i];
                if (g is null || !g.active)
                    continue;

                if (g.position.X < minX || g.position.X > maxX || g.position.Y < minY || g.position.Y > maxY)
                {
                    g.active = false;
                    continue;
                }

                activeCount++;
                if (activeCount > cfg.LowEndGoreCap)
                    g.active = false;
            }
        }
    }

    internal string BuildBootSummary()
        => ownsRamGuard ? $"ramGuard=on(thr={cfg.RamGuardThresholdMb}MiB, heap={LastHeapMb}MiB)" : "ramGuard=yielded(AIO_LEF)";

    internal void Reset()
    {
        active = false;
        if (ownsRamGuard)
        {
            ownsRamGuard = false;
            AioHubSchema.ReleaseLowRamGuardOwner(AioHubSchema.RamOwnerLec);
        }
        sawInWorld = false;
        lastGcTick = 0UL;
        companion = null;
        trimCalamityPoolsCallback = null;
    }
}
