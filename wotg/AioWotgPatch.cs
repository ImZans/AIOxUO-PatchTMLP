#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Pocket.Patches;

namespace Dimensity8300AIO.Wotg;

/// <summary>
/// AIO 3: Wrath of the Gods (NoxusBoss) + Luminance + UO (d8300.aio.uo:wotg).
/// Auto-detects NoxusBoss and Luminance at runtime; silently skips with 0 hooks if neither
/// is installed. Plugs into AIO CORE's shared hub (with seamless standalone fallback).
/// Launcher v0.2.2 compliant: yields Particle.Spawn &amp; MetaballManager.PrepareMetaballTargets
/// to LuminancePerfPatch when active, adds UO v5.1.1.0 GenesisGrassTargetManager 8x MSAA RT
/// skip &amp; PetBlackHoleRenderer O(1) skip, Terminus crash guard, and AioPatchHealth reporting.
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

    private WotgPerfConfig cfg = new();
    private bool installed;
    private bool yieldedToUO;
    private ulong lastLogTick;
    private bool lastLoggedBoss;

    public void Install(PatchContext context)
    {
        Assembly? wotgAsm = context.TargetMod ?? AioCompanion.TryFindModAssembly("NoxusBoss");
        Assembly? lumAsm = AioCompanion.TryFindModAssembly("Luminance");

        if (wotgAsm is null && lumAsm is null)
        {
            Console.WriteLine("[AIO:wotg] NoxusBoss/Luminance not loaded; module skipped cleanly (0 hooks).");
            return;
        }

        patchHealth.Reset();
        cfg = WotgPerfConfig.Load(context.Settings);
        companion.Detect(cfg.CompanionMode);
        yieldedToUO = companion.YieldOverlappingToUO;

        lumOpt.Initialize(cfg, govProxy, profiler, companion);
        if (!yieldedToUO)
            wotgOpt.Initialize(wotgAsm, cfg, govProxy, profiler, lumOpt);
        safetyOpt.Install(wotgAsm, lumAsm, cfg.TerminusCrashGuard, companion);

        RecordHealth();

        int totalHooks = lumOpt.HooksInstalled + wotgOpt.HooksInstalled + safetyOpt.HookCount;
        string bootTag = yieldedToUO ? "yielded(UO)" : $"h={totalHooks},p={cfg.Preset}";

        hubClient.Attach("wotg", bootTag, cfg.TargetFps, OnWorldTick, null);
        installed = true;

        var missed = new List<string>();
        missed.AddRange(lumOpt.MissedHooks);
        missed.AddRange(wotgOpt.MissedHooks);
        string missedStr = missed.Count > 0 ? $" missed=[{string.Join(",", missed)}]" : string.Empty;

        Console.WriteLine(
            $"[AIO:wotg] AIO 3 v2.0.0 ready (hub={hubClient.ConnectedToHub}, preset={cfg.Preset}" +
            $"{(cfg.InheritedPreset ? "[core]" : "")}, yieldedUO={yieldedToUO}, hooks={totalHooks}) | " +
            $"lum={lumOpt.LuminanceFound}(v022Yield=prt:{lumOpt.YieldedParticleSpawnToLauncher},mbPrep:{lumOpt.YieldedMetaballPrepareToLauncher}), " +
            $"wotg={wotgAsm is not null}, skies={wotgOpt.SkyHooksInstalled}, " +
            $"terminus={safetyOpt.TerminusGuardActive}, genesisGrass={safetyOpt.GenesisGrassIdleActive}, " +
            $"petBH={safetyOpt.PetBlackHoleIdleActive}, lumIdle=(shake:{safetyOpt.ScreenShakeIdleActive},blk:{safetyOpt.BlockerIdleActive}){missedStr}");
        Console.WriteLine($"[AIO:wotg] {patchHealth.BuildSummary()}");
    }

    private void RecordHealth()
    {
        if (yieldedToUO)
        {
            patchHealth.RecordYielded("WotgAll", "UO");
            return;
        }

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
        if (safetyOpt.TerminusGuardActive)
            patchHealth.RecordActive("TerminusGuard", 1);
    }

    private void OnWorldTick(int state, bool bossActive, ulong tick)
    {
        if (!installed || yieldedToUO)
            return;

        govProxy.UpdateFromHub(state, bossActive, hubClient.HostileProjectileCount, hubClient.EstimatedFps, hubClient.SmoothedFrameMs, tick);
        wotgOpt.TickMainThread(tick);

        if (cfg.LogStatus && (bossActive != lastLoggedBoss || ((bossActive || state != WotgThermalGovernor.StateCool) && tick - lastLogTick >= 1800UL)))
        {
            lastLogTick = tick;
            lastLoggedBoss = bossActive;
            Console.WriteLine(
                $"[AIO:wotg] state={state} boss={bossActive}(wotg={govProxy.IsWotgBossActive}) | " +
                $"termGuard={safetyOpt.TerminusCatches} genesisSkip={safetyOpt.GenesisGrassSkips} petBHSkip={safetyOpt.PetBlackHoleSkips} " +
                $"lumIdle={safetyOpt.IdleSkips} | {profiler.BuildSummaryAndReset()}");
        }
    }

    public void Dispose()
    {
        installed = false;
        hubClient.Dispose();
        safetyOpt.Dispose();
        wotgOpt.Dispose();
        lumOpt.Dispose();
        patchHealth.Reset();
        govProxy.Reset();
        companion.Reset();
        lastLogTick = 0;
        lastLoggedBoss = false;
    }
}
