#nullable enable
using System;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Pocket.Patches;

namespace Dimensity8300AIO.WotgLe;

/// <summary>
/// Card #11 — AIO LEW: Low-End WOTG &amp; WoTM Survival Module (d8300.aio.uo:wotg_lew) — AIO by SunKing, UO by Kindest.
/// Completes the Low-End Survival Trilogy (AIO LEC + AIO LEF + AIO LEW) for 4-8 GB RAM low-end / low-mid
/// Android phones playing Wrath of the Gods (NoxusBoss) and/or Wrath of the Machines (WoTM) + Luminance:
/// - Publishes FlagLowEndWotgActive &amp; FlagDisablePreload so AIO SUB-CORE never pre-bloats RAM.
/// - Atomic LowRamGuard ownership (RamOwnerLew = 3) yields cleanly to AIO LEC (1) or AIO LEF (2)
///   when stacked so only ONE card ever triggers Gen2/LOH GC trims.
/// - Standalone mode (AIO CORE + AIO LEW, AIO 3 OFF): runs WotgLowRamGuard + WotgLeStripper
///   (downscaled Cosmic fractal, GenesisGrass/TileTarget/Mist/ScreenDistortion/CustomSky strip,
///   WoTM HeatDistortion/Ares blur/20 Hz Exo RT cadence, Luminance particle/metaball caps).
/// - Stacked mode (with AIO 3 ON): 0 duplicate hooks regardless of load order! Tightens AIO 3
///   via Hub v3 while running WotgLowRamGuard pool trims exclusively.
/// - UltraOptimizer mode: yields all visual hooks cleanly, keeps zero-hook WotgLowRamGuard active.
/// </summary>
public sealed class AioWotgLewPatch : IPocketPatch
{
    private readonly AioCompanion companion = new();
    private readonly AioPatchHealth patchHealth = new();
    private readonly AioHubClient hubClient = new();
    private readonly WotgLowRamGuard ramGuard = new();
    private readonly WotgLeStripper stripper = new();

    private WotgLeConfig cfg = new();
    private bool installed;
    private bool publishedFlags;
    private bool ownsSharedHooks;
    private bool stackedWithAio3;
    private bool yieldedToUO;
    private ulong lastLogTick;

    public void Install(PatchContext context)
    {
        Assembly? wotgAsm = context.TargetMod ?? AioCompanion.TryFindModAssembly("NoxusBoss");
        Assembly? wotmAsm = AioCompanion.TryFindModAssembly("WoTM");
        Assembly? lumAsm = AioCompanion.TryFindModAssembly("Luminance");

        if (wotgAsm is null && wotmAsm is null && lumAsm is null)
        {
            Console.WriteLine("[AIO:wotg_lew] NoxusBoss/WoTM/Luminance not loaded; module skipped cleanly (0 hooks).");
            return;
        }

        patchHealth.Reset();
        cfg = WotgLeConfig.Load(context.Settings);
        companion.Detect(cfg.CompanionMode);
        companion.UpdateViewportBounds(ultraPreset: true, cfg.CullMarginPx);

        AioHubSchema.SetCrossFlag(AioHubSchema.FlagLowEndWotgActive, true);
        AioHubSchema.SetCrossFlag(AioHubSchema.FlagDisablePreload, true);
        publishedFlags = true;

        yieldedToUO = companion.YieldOverlappingToUO;
        stackedWithAio3 = AioHubSchema.IsWotgBaseActive;

        ramGuard.Bind(cfg, companion, stripper.TrimPoolsUnderRamPressure, stripper.ClearPoolsOnWorldUnload, patchHealth);

        if (!yieldedToUO && !stackedWithAio3)
        {
            AioHubSchema.SetCrossFlag(AioHubSchema.FlagWotgLewOwnsSharedHooks, true);
            ownsSharedHooks = true;
        }

        stripper.Bind(wotgAsm, wotmAsm, lumAsm, cfg, companion, stackedWithAio3, yieldedToUO, patchHealth);

        int totalHooks = stripper.HookCount;
        string modeTag = yieldedToUO ? "uo-ramOnly" : (stackedWithAio3 ? "stacked-AIO3" : "standalone-LEW");
        string bootTag = $"h={totalHooks},{cfg.LeProfile},{modeTag}";

        hubClient.Attach("wotg_lew", bootTag, cfg.TargetFps, OnWorldTick, OnPreDraw, companion.LauncherFrameRateCap);
        installed = true;

        Console.WriteLine(
            $"[AIO:wotg_lew] AIO LEW v3.1.0 ready (hub={hubClient.ConnectedToHub}, profile={cfg.LeProfile}, mode={modeTag}, hooks={totalHooks}) | " +
            $"{ramGuard.BuildBootSummary()} | {stripper.BuildBootSummary()} | " +
            $"caps=[part={cfg.LumParticleCap},mb={cfg.LumMetaballCap},fractal={cfg.CosmicFractalSize},sky={cfg.BossSkyMode}]");
        Console.WriteLine($"[AIO:wotg_lew] {patchHealth.BuildSummary()}");
    }

    private void OnPreDraw(uint drawFrame)
    {
        if (!installed)
            return;
        companion.UpdateViewportBounds(ultraPreset: true, cfg.CullMarginPx);
        ramGuard.OnPreDrawMenuCheck();
    }

    private void OnWorldTick(int state, bool bossActive, ulong tick)
    {
        if (!installed)
            return;

        companion.UpdateViewportBounds(ultraPreset: true, cfg.CullMarginPx);

        stripper.SyncState(state, bossActive, tick);
        ramGuard.Tick(bossActive, tick);

        if (cfg.LogStatus && (bossActive || state != AioThermalGovernor.StateCool) && tick - lastLogTick >= 1800UL)
        {
            lastLogTick = tick;
            Console.WriteLine(
                $"[AIO:wotg_lew] state={state} boss={bossActive} | heap~{ramGuard.LastHeapMb}MiB " +
                $"(owner={ramGuard.OwnsRamGuard}, trims={ramGuard.SoftPressureTrims}, bgGC={ramGuard.NonBlockingGcRuns}) | " +
                $"lumPrt={stripper.LumParticlesBlocked}/{stripper.LumParticlesTrimmed} wotgStrip={stripper.WotgShadersStripped} " +
                $"wotmStrip={stripper.WotmFxStripped} skySkip={stripper.SkiesSkipped} thornSkip={stripper.AvatarThornSkips}");
        }
    }

    public void Dispose()
    {
        installed = false;

        if (ownsSharedHooks)
        {
            ownsSharedHooks = false;
            AioHubSchema.SetCrossFlag(AioHubSchema.FlagWotgLewOwnsSharedHooks, false);
        }

        if (publishedFlags)
        {
            publishedFlags = false;
            AioHubSchema.SetCrossFlag(AioHubSchema.FlagLowEndWotgActive, false);
            if (!AioHubSchema.IsLowEndCalamityActive && !AioHubSchema.IsLowEndFargoActive)
                AioHubSchema.SetCrossFlag(AioHubSchema.FlagDisablePreload, false);
        }

        hubClient.Dispose();
        stripper.Reset();
        ramGuard.Reset();
        patchHealth.Reset();
        companion.Reset();
        lastLogTick = 0;
    }
}
