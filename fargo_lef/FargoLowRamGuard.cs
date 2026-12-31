#nullable enable
using System;
using System.Runtime;
using Dimensity8300AIO.Shared;
using Terraria;

namespace Dimensity8300AIO.FargoLe;

/// <summary>
/// Zero-hook Low-RAM Survival Watchdog for 3-4 GB RAM phones running Fargo's Souls + Calamity DLC.
/// Uses atomic FlagLowRamGuardOwner CAS so if BOTH AIO LEC and AIO LEF are enabled simultaneously,
/// only ONE performs Gen2/LOH GC trims (preventing duplicate GC pauses), while AIO LEF still clears
/// Fargo metaball/particle pools cleanly on world unload!
/// </summary>
internal sealed class FargoLowRamGuard
{
    private const ulong MonitorIntervalTicks = 300UL;
    private const ulong GcCooldownTicks = 2700UL; // 45s minimum between soft Gen2 trims
    private const long CriticalOffsetMb = 220L;

    private FargoLeConfig cfg = new();
    private AioCompanion? companion;
    private Action? trimFargoPoolsCallback;
    private Action? clearPoolsOnUnloadCallback;

    private ulong lastGcTick;
    private bool sawInWorld;
    private bool active;
    private bool ownsRamGuard;

    internal bool OwnsRamGuard => ownsRamGuard;
    internal long LastHeapMb { get; private set; }
    internal int SoftPressureTrims { get; private set; }
    internal int NonBlockingGcRuns { get; private set; }
    internal int MenuLohCompactions { get; private set; }

    internal void Bind(
        FargoLeConfig config,
        AioCompanion comp,
        Action? trimPoolsCallback,
        Action? clearOnUnloadCallback,
        AioPatchHealth health)
    {
        cfg = config;
        companion = comp;
        trimFargoPoolsCallback = trimPoolsCallback;
        clearPoolsOnUnloadCallback = clearOnUnloadCallback;
        lastGcTick = 0UL;
        sawInWorld = false;
        LastHeapMb = GC.GetTotalMemory(false) / (1024L * 1024L);

        if (!cfg.RamGuard)
        {
            ownsRamGuard = false;
            active = false;
            health.RecordAutoDisabled("FargoRamGuard", "cfg=off");
            return;
        }

        ownsRamGuard = AioHubSchema.TryClaimLowRamGuardOwner(AioHubSchema.RamOwnerLef);
        active = true;

        if (!ownsRamGuard)
        {
            health.RecordYielded("FargoRamGuard", "AIO_LEC");
            return;
        }

        health.RecordActive("FargoRamGuard", 0, $"thr={cfg.RamGuardThresholdMb}MiB");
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
                try { clearPoolsOnUnloadCallback?.Invoke(); }
                catch { }
                if (ownsRamGuard && !AioHubSchema.IsOcSuppressGcTrim)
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
        try { trimFargoPoolsCallback?.Invoke(); }
        catch { }

        if (!ownsRamGuard)
            return;

        TrimOffscreenDustAndExcessGore();

        if (AioHubSchema.IsOcSuppressGcTrim)
            return;

        bool critical = heapMb >= threshold + CriticalOffsetMb;
        bool cooldownElapsed = lastGcTick == 0UL || (tick - lastGcTick) >= GcCooldownTicks;

        if (cooldownElapsed && (!bossActive || critical))
        {
            lastGcTick = tick;
            NonBlockingGcRuns++;
            try { GC.Collect(2, GCCollectionMode.Optimized, blocking: false); }
            catch { }
        }
    }

    internal void OnPreDrawMenuCheck()
    {
        if (!active || Main.dedServ)
            return;

        if (Main.gameMenu && sawInWorld)
        {
            sawInWorld = false;
            try { clearPoolsOnUnloadCallback?.Invoke(); }
            catch { }
            if (ownsRamGuard && !AioHubSchema.IsOcSuppressGcTrim)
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
        catch { }
    }

    private void TrimOffscreenDustAndExcessGore()
    {
        float minX = companion is not null && companion.DustMaxX > companion.DustMinX ? companion.DustMinX : Main.screenPosition.X - cfg.CullMarginPx;
        float maxX = companion is not null && companion.DustMaxX > companion.DustMinX ? companion.DustMaxX : Main.screenPosition.X + Main.screenWidth + cfg.CullMarginPx;
        float minY = companion is not null && companion.DustMaxY > companion.DustMinY ? companion.DustMinY : Main.screenPosition.Y - cfg.CullMarginPx;
        float maxY = companion is not null && companion.DustMaxY > companion.DustMinY ? companion.DustMaxY : Main.screenPosition.Y + Main.screenHeight + cfg.CullMarginPx;

        Dust[]? dusts = Main.dust;
        if (dusts is not null)
        {
            int limit = Math.Min(Main.maxDust, dusts.Length);
            for (int i = 0; i < limit; i++)
            {
                Dust? d = dusts[i];
                if (d is null || !d.active) continue;
                if (d.position.X < minX || d.position.X > maxX || d.position.Y < minY || d.position.Y > maxY)
                    d.active = false;
            }
        }

        Gore[]? gores = Main.gore;
        if (gores is not null)
        {
            int limit = Math.Min(Main.maxGore, gores.Length);
            int activeCount = 0;
            for (int i = 0; i < limit; i++)
            {
                Gore? g = gores[i];
                if (g is null || !g.active) continue;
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
        => !cfg.RamGuard ? "ramGuard=off" : (ownsRamGuard ? $"ramGuard=on(thr={cfg.RamGuardThresholdMb}MiB, heap={LastHeapMb}MiB)" : "ramGuard=yielded(AIO_LEC)");

    internal void Reset()
    {
        active = false;
        if (ownsRamGuard)
        {
            ownsRamGuard = false;
            AioHubSchema.ReleaseLowRamGuardOwner(AioHubSchema.RamOwnerLef);
        }
        sawInWorld = false;
        lastGcTick = 0UL;
        companion = null;
        trimFargoPoolsCallback = null;
        clearPoolsOnUnloadCallback = null;
    }
}
