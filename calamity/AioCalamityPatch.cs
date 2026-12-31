#nullable enable
using System;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Pocket.Patches;

namespace Dimensity8300AIO.Calamity;

/// <summary>
/// AIO 1: Calamity Mod + UO Engine (d8300.aio.uo:calamity) — AIO by SunKing, UO by Kindest.
/// Auto-detects CalamityMod at runtime via ModLoader.TryGetMod; silently skips with 0 hooks
/// if CalamityMod is not installed. Plugs into AIO CORE's shared hub (with seamless standalone
/// fallback). Includes UO v5.1.1.0 SeaPrismShaderDrawing viewport-cached idle skip,
/// CalamityClientConfig live sync, TargetedThrottleEngine consumption, and cross-ALC
/// zero-double-hook coordination with AIO LE (calamity_le), MobilePerfSuite v0.2.2, and UO.
/// </summary>
public sealed class AioCalamityPatch : IPocketPatch
{
    private readonly AioCompanion companion = new();
    private readonly AioPatchHealth patchHealth = new();
    private readonly AioHubClient hubClient = new();
    private readonly CalamityCoreOptimizer core = new();
    private readonly CalamityEngineOptimizer engine = new();
    private readonly CalamityAfterimageAndSkyOptimizer afterimageSky = new();
    private readonly CalamityClientConfigSync clientCfgSync = new();
    private readonly InfernumOptimizer infernumOpt = new();

    private CalamityModuleConfig cfg = new();
    private bool installed;
    private bool publishedBaseFlag;
    private ulong lastLogTick;
    private int lastState = -1;

    public void Install(PatchContext context)
    {
        Assembly? calAsm = context.TargetMod ?? AioCompanion.TryFindModAssembly("CalamityMod");
        if (calAsm is null)
        {
            Console.WriteLine("[AIO:calamity] CalamityMod not loaded; module skipped cleanly (0 hooks).");
            return;
        }

        patchHealth.Reset();
        cfg = CalamityModuleConfig.Load(context.Settings);
        companion.Detect(cfg.CompanionMode);
        companion.UpdateViewportBounds(cfg.IsUltra, cfg.DustCullMargin);

        // Claim ownership of Calamity base hooks so AIO LEC yields overlapping hooks if stacked!
        AioHubSchema.SetCrossFlag(AioHubSchema.FlagCalamityBaseActive, true);
        publishedBaseFlag = true;

        bool leAlreadyOwnsShared = AioHubSchema.DoesCalamityLeOwnSharedHooks;
        if (!leAlreadyOwnsShared)
        {
            core.Bind(calAsm, cfg, companion);
            engine.Bind(calAsm, cfg, companion);
            afterimageSky.Bind(calAsm, cfg, companion);
            clientCfgSync.Bind(calAsm, cfg, companion, patchHealth);
            infernumOpt.Bind(cfg, companion, patchHealth);
        }
        else
        {
            patchHealth.RecordYielded("CalSharedHooks", "AIO_LEC");
        }

        RecordHealth();

        SyncAll(AioThermalGovernor.StateCool, bossActive: false);

        int totalHooks = core.HookCount + engine.HookCount + afterimageSky.HookCount + infernumOpt.HookCount;
        string bootTag = $"h={totalHooks},p={cfg.Preset}";

        hubClient.Attach("calamity", bootTag, cfg.TargetFps, OnWorldTick, OnPreDraw, companion.LauncherFrameRateCap);
        installed = true;

        Console.WriteLine(
            $"[AIO:calamity] AIO 1 v3.1.0 ready (hub={hubClient.ConnectedToHub}, preset={cfg.Preset}" +
            $"{(cfg.InheritedPreset ? "[core]" : "")}, hooks={totalHooks}, lecStacked={AioHubSchema.IsLowEndCalamityActive}) | " +
            $"core=[part={cfg.MaxCalamityParticles}(preGate={core.HasParticleSpawnGate}), mb={core.MetaballListCount}(cap={cfg.MetaballCap},half={core.HasMetaballHalfRateHook}), worm={core.HasWormSmokeHook}] | " +
            $"{engine.BuildBootSummary()} | {afterimageSky.BuildBootSummary()} | {clientCfgSync.BuildBootSummary()} | {infernumOpt.BuildBootSummary()}");
        Console.WriteLine($"[AIO:calamity] {patchHealth.BuildSummary()}");
    }

    private void RecordHealth()
    {
        if (companion.YieldOverlappingToUO)
        {
            patchHealth.RecordYielded("CalCore", "UO");
            patchHealth.RecordYielded("CalEngine", "UO");
            patchHealth.RecordYielded("CalAfterimage", "UO");
            return;
        }

        if (core.HookCount > 0) patchHealth.RecordActive("CalCore", core.HookCount);
        else patchHealth.RecordAutoDisabled("CalCore", "no_hooks");

        if (engine.HookCount > 0) patchHealth.RecordActive("CalEngine", engine.HookCount, $"seaPrism={engine.SeaPrismHooks}");
        else patchHealth.RecordAutoDisabled("CalEngine", "no_hooks");

        if (afterimageSky.HookCount > 0) patchHealth.RecordActive("CalAfterimage", afterimageSky.HookCount);
        else patchHealth.RecordAutoDisabled("CalAfterimage", "off");
    }

    private void OnPreDraw(uint drawFrame)
    {
        if (!installed)
            return;
        companion.UpdateViewportBounds(cfg.IsUltra, cfg.DustCullMargin);
    }

    private void SyncAll(int state, bool bossActive)
    {
        bool leStacked = AioHubSchema.IsLowEndCalamityActive;
        int pDelta = hubClient.TargetedParticleDelta;
        int aiDelta = hubClient.TargetedAfterimageDelta;

        int effParticles = cfg.EffectiveParticleBudget(state, pDelta, leStacked);
        int effKeepPct = cfg.EffectiveParticleKeepPercent(state, pDelta, leStacked);
        int effMbCap = cfg.EffectiveMetaballBudget(leStacked);

        core.UpdateGateState(
            effParticles,
            effKeepPct,
            cfg.OffscreenParticleCull,
            cfg.ParticleCullMargin,
            effMbCap,
            cfg.MetaballHalfRate,
            cfg.WormSmokeOptimize,
            state,
            bossActive,
            cfg.IsUltra || leStacked);

        engine.SyncState(state, bossActive);
        afterimageSky.SyncState(state, bossActive, aiDelta, leStacked);
        infernumOpt.SyncState(state, bossActive, leStacked);
    }

    private void OnWorldTick(int state, bool bossActive, ulong tick)
    {
        if (!installed)
            return;

        companion.UpdateViewportBounds(cfg.IsUltra, cfg.DustCullMargin);
        bool leStacked = AioHubSchema.IsLowEndCalamityActive;
        int pDelta = hubClient.TargetedParticleDelta;

        if (state != lastState || (tick % 6UL) == 0UL)
        {
            lastState = state;
            SyncAll(state, bossActive);
        }

        if ((tick % 30UL) == 11UL)
        {
            clientCfgSync.SyncTick(
                cfg,
                state,
                bossActive,
                cfg.EffectiveParticleBudget(state, pDelta, leStacked),
                afterimageSky.IsEffectivelyOff,
                leStacked);
            infernumOpt.SyncConfigTick();
        }

        ulong interval = state >= AioThermalGovernor.StateWarm ? 2UL : 3UL;
        if ((tick % interval) == 0UL)
        {
            core.EnforceBudgets(
                cfg.EffectiveParticleBudget(state, pDelta, leStacked),
                cfg.OffscreenParticleCull,
                cfg.ParticleCullMargin,
                cfg.EffectiveMetaballBudget(leStacked),
                state);
        }

        if (cfg.LogStatus && (state != AioThermalGovernor.StateCool || bossActive) && tick - lastLogTick >= 1800UL)
        {
            lastLogTick = tick;
            string prof = core.ConsumeProfileSummary();
            string infTag = infernumOpt.BuildTelemetrySummary();
            Console.WriteLine(
                $"[AIO:calamity] state={state} boss={bossActive} | {prof} | " +
                $"partSkip={core.TotalParticlesBlocked}/{core.TotalTrimmed}, mbHalf={core.MetaballHalfSkips}, " +
                $"dogO1={engine.DogZeroLinqCalls}, lavaCache={engine.LavaRtSkips}, sunkenRt={engine.SunkenRtSkips}, " +
                $"seaPrism={engine.SeaPrismSkips}, afterImg={afterimageSky.AfterimagesThinned}" +
                (string.IsNullOrEmpty(infTag) ? string.Empty : $" | {infTag}"));
        }
    }

    public void Dispose()
    {
        installed = false;
        if (publishedBaseFlag)
        {
            publishedBaseFlag = false;
            AioHubSchema.SetCrossFlag(AioHubSchema.FlagCalamityBaseActive, false);
        }
        hubClient.Dispose();
        infernumOpt.Reset();
        clientCfgSync.Reset();
        afterimageSky.Reset();
        engine.Reset();
        core.Reset();
        patchHealth.Reset();
        companion.Reset();
        lastState = -1;
        lastLogTick = 0;
    }
}
