#nullable enable
using System;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Pocket.Patches;

namespace Dimensity8300AIO.FargoLe;

/// <summary>
/// AIO LEF: Low-End Fargo's Survival Module (3-4 GB RAM) (d8300.aio.uo:fargo_lef) — AIO by SunKing, UO by Kindest.
/// Engineered specifically to keep Fargo's Souls + Calamity-Fargo DLC (FargowiltasCrossmod) smooth and
/// OOM-free on 3-4 GB RAM phones:
/// - Publishes FlagLowEndFargoActive &amp; FlagDisablePreload so BossPreload never pre-bloats RAM.
/// - Coordinates LowRamGuard ownership atomically with AIO LEC (zero double GC!).
/// - Standalone mode (AIO CORE + AIO LEF): installs direct-draw RenderTrail, CutTiles storm cap,
///   RestInPool particle gate, Metaball idle/spawn cap, Fargo + DLC CustomSky &amp; RT stripping.
/// - Stacked mode (if AIO 4 is also ON): yields duplicate FargoSouls hooks cleanly (0 double-hooks!)
///   while tightening AIO 4 budgets via Hub v3 and running FargoLowRamGuard + ClientConfig + DLC strip.
/// - UltraOptimizer mode: yields all visual hooks cleanly, keeps zero-hook FargoLowRamGuard active.
/// </summary>
public sealed class AioFargoLefPatch : IPocketPatch
{
    private readonly AioCompanion companion = new();
    private readonly AioPatchHealth patchHealth = new();
    private readonly AioHubClient hubClient = new();
    private readonly FargoLowRamGuard ramGuard = new();
    private readonly FargoLeStripper stripper = new();

    private FargoLeConfig cfg = new();
    private bool installed;
    private bool publishedFlags;
    private bool ownsSharedHooks;
    private bool stackedWithAio4;
    private bool yieldedToUO;
    private ulong lastLogTick;

    public void Install(PatchContext context)
    {
        Assembly? fargoAsm = context.TargetMod ?? AioCompanion.TryFindModAssembly("FargowiltasSouls");
        Assembly? dlcAsm = AioCompanion.TryFindModAssembly("FargowiltasCrossmod");

        if (fargoAsm is null && dlcAsm is null)
        {
            Console.WriteLine("[AIO:fargo_lef] FargowiltasSouls/FargowiltasCrossmod not loaded; module skipped cleanly (0 hooks).");
            return;
        }

        patchHealth.Reset();
        cfg = FargoLeConfig.Load(context.Settings);
        companion.Detect(cfg.CompanionMode);
        companion.UpdateViewportBounds(ultraPreset: true, cfg.CullMarginPx);

        AioHubSchema.SetCrossFlag(AioHubSchema.FlagLowEndFargoActive, true);
        AioHubSchema.SetCrossFlag(AioHubSchema.FlagDisablePreload, true);
        AioHubSchema.WriteHubInt(AioHubSchema.IntFargoLeProfile, cfg.ProfileCode);
        publishedFlags = true;

        yieldedToUO = companion.YieldOverlappingToUO;
        stackedWithAio4 = AioHubSchema.IsFargoBaseActive;

        ramGuard.Bind(cfg, companion, stripper.TrimPoolsUnderRamPressure, stripper.ClearPoolsOnWorldUnload, patchHealth);

        if (!yieldedToUO && !stackedWithAio4)
        {
            AioHubSchema.SetCrossFlag(AioHubSchema.FlagFargoLefOwnsSharedHooks, true);
            ownsSharedHooks = true;
        }

        stripper.Bind(fargoAsm, dlcAsm, cfg, companion, stackedWithAio4, yieldedToUO, patchHealth);

        int totalHooks = stripper.HookCount;
        AioHubSchema.WriteHubInt(AioHubSchema.IntFargoLeHooks, totalHooks);

        string modeTag = yieldedToUO ? "uo-ramOnly" : (stackedWithAio4 ? "stacked-AIO4" : "standalone-LEF");
        string bootTag = $"h={totalHooks},{cfg.LeProfile},{modeTag}";

        hubClient.Attach("fargo_lef", bootTag, cfg.TargetFps, OnWorldTick, OnPreDraw, companion.LauncherFrameRateCap);
        installed = true;

        Console.WriteLine(
            $"[AIO:fargo_lef] AIO LEF v3.1.0 ready (hub={hubClient.ConnectedToHub}, profile={cfg.LeProfile}, mode={modeTag}, hooks={totalHooks}) | " +
            $"{ramGuard.BuildBootSummary()} | {stripper.BuildBootSummary()} | caps=[part={cfg.MaxFargoParticles}, mb={cfg.MaxFargoMetaballs}]");
        Console.WriteLine($"[AIO:fargo_lef] {patchHealth.BuildSummary()}");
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

        if ((tick % 12UL) == 0UL)
            stripper.SyncState(state, bossActive);

        ramGuard.Tick(bossActive, tick);

        if (cfg.LogStatus && (bossActive || state != AioThermalGovernor.StateCool) && tick - lastLogTick >= 1800UL)
        {
            lastLogTick = tick;
            Console.WriteLine(
                $"[AIO:fargo_lef] state={state} boss={bossActive} | heap~{ramGuard.LastHeapMb}MiB " +
                $"(owner={ramGuard.OwnsRamGuard}, trims={ramGuard.SoftPressureTrims}, bgGC={ramGuard.NonBlockingGcRuns}) | " +
                $"trailDirect={stripper.TrailsDirectDrawn} cutSkip={stripper.CutTilesSkipped} " +
                $"prtBlk={stripper.ParticlesBlocked} mbBlk={stripper.MetaballsBlocked} " +
                $"skySkip={stripper.SkiesSkipped} dlcSkip={stripper.DlcFxSkipped}");
        }
    }

    public void Dispose()
    {
        installed = false;

        if (ownsSharedHooks)
        {
            ownsSharedHooks = false;
            AioHubSchema.SetCrossFlag(AioHubSchema.FlagFargoLefOwnsSharedHooks, false);
        }

        if (publishedFlags)
        {
            publishedFlags = false;
            AioHubSchema.SetCrossFlag(AioHubSchema.FlagLowEndFargoActive, false);
            AioHubSchema.WriteHubInt(AioHubSchema.IntFargoLeProfile, 0);
            AioHubSchema.WriteHubInt(AioHubSchema.IntFargoLeHooks, 0);
            if (!AioHubSchema.IsLowEndCalamityActive && !AioHubSchema.IsLowEndWotgActive)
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
