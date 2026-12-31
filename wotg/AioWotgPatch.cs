#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Pocket.Patches;

namespace Dimensity8300AIO.Wotg;

/// <summary>
/// AIO 3: Wrath of the Gods (NoxusBoss) + WoTM (Wrath of the Machines) + Luminance + UO (d8300.aio.uo:wotg).
/// Auto-detects NoxusBoss, WoTM, and Luminance at runtime; silently skips with 0 hooks if none
/// are installed. Plugs into AIO CORE's shared hub (with seamless standalone fallback).
/// Launcher v0.2.2+ compliant: yields Particle.Spawn &amp; MetaballManager.PrepareMetaballTargets
/// to LuminancePerfPatch when active, adds UO v5.1.1.0-v5.1.1.5 GenesisGrass 8x MSAA RT skip,
/// PetBlackHole O(1) skip, AvatarOtherworldyThornRenderManager idle skip, WoTM Exo Mechs GPU/RT
/// optimizer, Terminus crash guard, and zero-double-hook cross-ALC coordination with AIO LEW.
/// </summary>
public sealed class AioWotgPatch : IPocketPatch
{
    private readonly AioCompanion companion = new();
    private readonly AioPatchHealth patchHealth = new();
    private readonly AioHubClient hubClient = new();
    private readonly WotgMicroProfiler profiler = new();
    private readonly WotgThermalGovernor govProxy = new();
    private readonly LuminanceCoreOptimizer lumOpt = new();
    private readonly WotgSystemsOptimizer wotgOpt = new();
    private readonly WotgSafetyAndIdleOptimizer safetyOpt = new();
    private readonly WotmOptimizer wotmOpt = new();

    private WotgPerfConfig cfg = new();
    private bool installed;
    private bool publishedBaseFlag;
    private bool yieldedToUO;
    private bool yieldedToLew;
    private ulong lastLogTick;
    private bool lastLoggedBoss;

    public void Install(PatchContext context)
    {
        Assembly? wotgAsm = context.TargetMod ?? AioCompanion.TryFindModAssembly("NoxusBoss");
        Assembly? wotmAsm = AioCompanion.TryFindModAssembly("WoTM");
        Assembly? lumAsm = AioCompanion.TryFindModAssembly("Luminance");

        if (wotgAsm is null && wotmAsm is null && lumAsm is null)
        {
            Console.WriteLine("[AIO:wotg] NoxusBoss/WoTM/Luminance not loaded; module skipped cleanly (0 hooks).");
            return;
        }

        patchHealth.Reset();
        cfg = WotgPerfConfig.Load(context.Settings);
        companion.Detect(cfg.CompanionMode);
        yieldedToUO = companion.YieldOverlappingToUO;

        // Publish FlagWotgBaseActive so AIO LEW yields overlapping hooks when stacked (0 double-hooks).
        AioHubSchema.SetCrossFlag(AioHubSchema.FlagWotgBaseActive, true);
        publishedBaseFlag = true;

        bool lewAlreadyOwns = AioHubSchema.DoesWotgLewOwnSharedHooks;
        if (AioHubSchema.IsLowEndWotgActive && !lewAlreadyOwns)
            cfg.ApplyLewTightening();

        if (yieldedToUO)
        {
            patchHealth.RecordYielded("WotgAll", "UO");
        }
        else if (lewAlreadyOwns)
        {
            yieldedToLew = true;
            patchHealth.RecordYielded("WotgSharedHooks", "AIO_LEW");
        }
        else
        {
            lumOpt.Initialize(cfg, govProxy, profiler, companion);
            wotgOpt.Initialize(wotgAsm, cfg, govProxy, profiler, lumOpt);
            safetyOpt.Install(wotgAsm, lumAsm, cfg.TerminusCrashGuard, companion);
            wotmOpt.Bind(wotmAsm, cfg, companion, patchHealth);
            RecordHealth();
        }

        int totalHooks = lumOpt.HooksInstalled + wotgOpt.HooksInstalled + safetyOpt.HookCount + wotmOpt.HookCount;
        string bootTag = yieldedToUO
            ? "yielded(UO)"
            : (yieldedToLew ? "yielded(LEW)" : $"h={totalHooks},p={cfg.Preset}");

        hubClient.Attach("wotg", bootTag, cfg.TargetFps, OnWorldTick, null, companion.LauncherFrameRateCap);
        installed = true;

        var missed = new List<string>();
        missed.AddRange(lumOpt.MissedHooks);
        missed.AddRange(wotgOpt.MissedHooks);
        string missedStr = missed.Count > 0 ? $" missed=[{string.Join(",", missed)}]" : string.Empty;

        Console.WriteLine(
            $"[AIO:wotg] AIO 3 v3.1.0 ready (hub={hubClient.ConnectedToHub}, preset={cfg.Preset}" +
            $"{(cfg.InheritedPreset ? "[core]" : "")}, yieldedUO={yieldedToUO}, lewStacked={AioHubSchema.IsLowEndWotgActive}, hooks={totalHooks}) | " +
            $"lum={lumOpt.LuminanceFound}(v022Yield=prt:{lumOpt.YieldedParticleSpawnToLauncher},mbPrep:{lumOpt.YieldedMetaballPrepareToLauncher}), " +
            $"wotg={wotgAsm is not null}, skies={wotgOpt.SkyHooksInstalled}, {wotmOpt.BuildBootSummary()}, " +
            $"terminus={safetyOpt.TerminusGuardActive}, genesisGrass={safetyOpt.GenesisGrassIdleActive}, " +
            $"petBH={safetyOpt.PetBlackHoleIdleActive}, avatarThorn={safetyOpt.AvatarThornIdleActive}, " +
            $"lumIdle=(shake:{safetyOpt.ScreenShakeIdleActive},blk:{safetyOpt.BlockerIdleActive}){missedStr}");
        Console.WriteLine($"[AIO:wotg] {patchHealth.BuildSummary()}");
    }

    private void RecordHealth()
    {
        if (lumOpt.YieldedParticleSpawnToLauncher)
            patchHealth.RecordYielded("LumV022Overlap", "LauncherV022");
        if (lumOpt.HooksInstalled > 0)
            patchHealth.RecordActive("Luminance", lumOpt.HooksInstalled);
        if (wotgOpt.HooksInstalled > 0)
            patchHealth.RecordActive("WotgSystems", wotgOpt.HooksInstalled);
        if (safetyOpt.GenesisGrassIdleActive)
            patchHealth.RecordActive("GenesisGrassRT", 1);
        if (safetyOpt.PetBlackHoleIdleActive)
            patchHealth.RecordActive("PetBlackHole", 1);
        if (safetyOpt.AvatarThornIdleActive)
            patchHealth.RecordActive("AvatarThorn", 1);
        if (safetyOpt.TerminusGuardActive)
            patchHealth.RecordActive("TerminusGuard", 1);
    }

    private void OnWorldTick(int state, bool bossActive, ulong tick)
    {
        if (!installed || yieldedToUO || yieldedToLew)
            return;

        bool lewStacked = AioHubSchema.IsLowEndWotgActive;
        govProxy.UpdateFromHub(state, bossActive, hubClient.HostileProjectileCount, hubClient.EstimatedFps, hubClient.SmoothedFrameMs, tick);
        wotgOpt.TickMainThread(tick);
        wotmOpt.SyncState(state, bossActive, lewStacked);

        if (cfg.LogStatus && (bossActive != lastLoggedBoss || ((bossActive || state != WotgThermalGovernor.StateCool) && tick - lastLogTick >= 1800UL)))
        {
            lastLogTick = tick;
            lastLoggedBoss = bossActive;
            string wotmTag = wotmOpt.BuildTelemetrySummary();
            Console.WriteLine(
                $"[AIO:wotg] state={state} boss={bossActive}(wotg={govProxy.IsWotgBossActive}) | " +
                $"termGuard={safetyOpt.TerminusCatches} genesisSkip={safetyOpt.GenesisGrassSkips} " +
                $"petBHSkip={safetyOpt.PetBlackHoleSkips} thornSkip={safetyOpt.AvatarThornSkips} " +
                $"lumIdle={safetyOpt.IdleSkips}" +
                (string.IsNullOrEmpty(wotmTag) ? string.Empty : $" | {wotmTag}") +
                $" | {profiler.BuildSummaryAndReset()}");
        }
    }

    public void Dispose()
    {
        installed = false;
        if (publishedBaseFlag)
        {
            publishedBaseFlag = false;
            AioHubSchema.SetCrossFlag(AioHubSchema.FlagWotgBaseActive, false);
        }
        hubClient.Dispose();
        wotmOpt.Reset();
        safetyOpt.Dispose();
        wotgOpt.Dispose();
        lumOpt.Dispose();
        patchHealth.Reset();
        govProxy.Reset();
        companion.Reset();
        yieldedToUO = false;
        yieldedToLew = false;
        lastLogTick = 0;
        lastLoggedBoss = false;
    }
}
