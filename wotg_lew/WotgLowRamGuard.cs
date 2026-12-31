#nullable enable
using System;
using System.Runtime;
using Dimensity8300AIO.Shared;
using Terraria;

namespace Dimensity8300AIO.WotgLe;

/// <summary>
/// Zero-hook Low-RAM Survival Watchdog for 4-8 GB RAM devices running Calamity + WOTG / WoTM.
/// Uses atomic FlagLowRamGuardOwner CAS (RamOwnerLew = 3) so if AIO LEC (1) or AIO LEF (2)
/// already claimed GC ownership, only ONE card triggers Gen2/LOH GC trims (zero competing GCs),
/// while AIO LEW still trims Luminance particle/metaball pools on pressure &amp; world unload.
/// Respects AIO OC DEBUG's IsOcSuppressGcTrim flag.
/// </summary>
internal sealed class WotgLowRamGuard
{
    private const ulong MonitorIntervalTicks = 300UL;
    private const ulong GcCooldownTicks = 2700UL; // 45s minimum between soft Gen2 trims
    private const long CriticalOffsetMb = 240L;

    private WotgLeConfig cfg = new();
    private AioCompanion? companion;
    private Action? trimLumPoolsCallback;
    private Action? clearPoolsOnUnloadCallback;

    private ulong lastGcTick;
    private bool sawInWorld;
    private bool active;
    private bool ownsRamGuard;
    private string yieldedToOwner = string.Empty;

    internal bool OwnsRamGuard => ownsRamGuard;
    internal long LastHeapMb { get; private set; }
    internal int SoftPressureTrims { get; private set; }
    internal int NonBlockingGcRuns { get; private set; }
    internal int MenuLohCompactions { get; private set; }

    internal void Bind(
        WotgLeConfig config,
        AioCompanion comp,
        Action? trimPoolsCallback,
        Action? clearOnUnloadCallback,
        AioPatchHealth health)
    {
        cfg = config;
        companion = comp;
        trimLumPoolsCallback = trimPoolsCallback;
        clearPoolsOnUnloadCallback = clearOnUnloadCallback;
        lastGcTick = 0UL;
        sawInWorld = false;
        yieldedToOwner = string.Empty;
        LastHeapMb = GC.GetTotalMemory(false) / (1024L * 1024L);

        if (!cfg.RamGuard)
        {
            ownsRamGuard = false;
            active = false;
            health.RecordAutoDisabled("WotgRamGuard", "cfg=off");
            return;
        }

        ownsRamGuard = AioHubSchema.TryClaimLowRamGuardOwner(AioHubSchema.RamOwnerLew);
        active = true;

        if (!ownsRamGuard)
        {
            int owner = AioHubSchema.ReadLowRamGuardOwner();
            yieldedToOwner = owner switch
            {
                AioHubSchema.RamOwnerLec => "AIO_LEC",
                AioHubSchema.RamOwnerLef => "AIO_LEF",
                _ => "OTHER_LE",
            };
            health.RecordYielded("WotgRamGuard", yieldedToOwner);
            return;
        }

        health.RecordActive("WotgRamGuard", 0, $"thr={cfg.GcThresholdMb}MiB");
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
                try { clearPoolsOnUnloadCallback?.Invoke(); } catch { }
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

        long threshold = cfg.GcThresholdMb;
        if (heapMb < threshold)
            return;

        SoftPressureTrims++;
        try { trimLumPoolsCallback?.Invoke(); } catch { }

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
            try { GC.Collect(2, GCCollectionMode.Optimized, blocking: false); } catch { }
        }
    }

    internal void OnPreDrawMenuCheck()
    {
        if (!active || Main.dedServ)
            return;

        if (Main.gameMenu && sawInWorld)
        {
            sawInWorld = false;
            try { clearPoolsOnUnloadCallback?.Invoke(); } catch { }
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
        => !cfg.RamGuard
            ? "ramGuard=off"
            : (ownsRamGuard
                ? $"ramGuard=on(thr={cfg.GcThresholdMb}MiB,heap={LastHeapMb}MiB)"
                : $"ramGuard=yielded({yieldedToOwner})");

    internal void Reset()
    {
        active = false;
        if (ownsRamGuard)
        {
            ownsRamGuard = false;
            AioHubSchema.ReleaseLowRamGuardOwner(AioHubSchema.RamOwnerLew);
        }
        sawInWorld = false;
        lastGcTick = 0UL;
        yieldedToOwner = string.Empty;
        companion = null;
        trimLumPoolsCallback = null;
        clearPoolsOnUnloadCallback = null;
    }
}
