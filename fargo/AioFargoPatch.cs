#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Pocket.Patches;

namespace Dimensity8300AIO.Fargo;

/// <summary>
/// AIO Module 5: Fargo's Souls Mod v2.0 + Daybreak (d8300.aio.uo:fargo).
/// Auto-detects FargowiltasSouls at runtime; silently skips with 0 hooks if not installed.
/// Plugs into core_uo's shared hub (with seamless standalone fallback).
/// ZERO Main.DoDraw detour, ZERO duplicate Dust hook, full CompanionMode yield to UltraOptimizer.
/// </summary>
public sealed class AioFargoPatch : IPocketPatch
{
    private readonly AioCompanion companion = new();
    private readonly AioPatchHealth patchHealth = new();
    private readonly AioHubClient hubClient = new();
    private readonly FargoMicroProfiler profiler = new();
    private readonly FargoThermalGovernor govProxy = new();
    private readonly FargoTrailAndGlowOptimizer trailOpt = new();
    private readonly FargoParticleAndMetaballOptimizer particleOpt = new();
    private readonly FargoBossVisualsOptimizer bossOpt = new();

    private FargoPerfConfig cfg = new();
    private bool installed;
    private bool yieldedToUO;
    private ulong lastLogTick;
    private bool lastLoggedBoss;

    public void Install(PatchContext context)
    {
        Assembly? fargoAsm = context.TargetMod ?? AioCompanion.TryFindModAssembly("FargowiltasSouls");
        if (fargoAsm is null)
        {
            Console.WriteLine("[AIO:fargo] FargowiltasSouls not loaded; module skipped cleanly (0 hooks).");
            return;
        }

        patchHealth.Reset();
        cfg = FargoPerfConfig.Load(context.Settings);
        companion.Detect(cfg.CompanionMode);
        yieldedToUO = companion.YieldOverlappingToUO;

        if (!yieldedToUO)
        {
            trailOpt.Initialize(fargoAsm, cfg, govProxy, profiler);
            particleOpt.Initialize(fargoAsm, cfg, govProxy, profiler);
            bossOpt.Initialize(fargoAsm, cfg, govProxy, profiler);

            if (trailOpt.HooksInstalled > 0) patchHealth.RecordActive("FargoTrails", trailOpt.HooksInstalled);
            if (particleOpt.HooksInstalled > 0) patchHealth.RecordActive("FargoParticles", particleOpt.HooksInstalled);
            if (bossOpt.HooksInstalled > 0) patchHealth.RecordActive("FargoBoss", bossOpt.HooksInstalled);
        }
        else
        {
            patchHealth.RecordYielded("FargoAll", "UO");
        }

        int totalHooks = trailOpt.HooksInstalled + particleOpt.HooksInstalled + bossOpt.HooksInstalled;
        string bootTag = yieldedToUO ? "yielded(UO)" : $"h={totalHooks},p={cfg.Preset}";

        hubClient.Attach("fargo", bootTag, cfg.TargetFps, OnWorldTick, null);
        installed = true;

        var missed = new List<string>();
        missed.AddRange(trailOpt.MissedHooks);
        missed.AddRange(particleOpt.MissedHooks);
        missed.AddRange(bossOpt.MissedHooks);
        string missedStr = missed.Count > 0 ? $" missed=[{string.Join(",", missed)}]" : string.Empty;

        Console.WriteLine(
            $"[AIO:fargo] AIO 4 v2.0.0 ready (hub={hubClient.ConnectedToHub}, preset={cfg.Preset}" +
            $"{(cfg.InheritedPreset ? "[core]" : "")}, yieldedUO={yieldedToUO}, hooks={totalHooks}) | " +
            $"directTrail={trailOpt.DirectTrailReady}({cfg.DirectTrailsMode}), maxPrt={cfg.MaxFargoParticles}, " +
            $"mb={cfg.MetaballMode}/{cfg.MaxMetaballParticles}(pools={particleOpt.MetaballCapHooks}), " +
            $"skies={bossOpt.SkyHooksInstalled}{missedStr}");
        Console.WriteLine($"[AIO:fargo] {patchHealth.BuildSummary()}");
    }

    private void OnWorldTick(int state, bool bossActive, ulong tick)
    {
        if (!installed || yieldedToUO)
            return;

        govProxy.UpdateFromHub(state, bossActive, hubClient.HostileProjectileCount, hubClient.EstimatedFps, hubClient.SmoothedFrameMs, tick);
        bossOpt.TickMainThread(tick);

        if (cfg.LogStatus && (bossActive != lastLoggedBoss || ((bossActive || state != FargoThermalGovernor.StateCool) && tick - lastLogTick >= 1800UL)))
        {
            lastLogTick = tick;
            lastLoggedBoss = bossActive;
            Console.WriteLine(
                $"[AIO:fargo] state={FargoThermalGovernor.StateName(state)} boss={bossActive}(fargo={govProxy.IsFargoBossActive}) | " +
                $"{profiler.BuildSummaryAndReset()}");
        }
    }

    public void Dispose()
    {
        installed = false;
        hubClient.Dispose();
        bossOpt.Dispose();
        particleOpt.Dispose();
        trailOpt.Dispose();
        patchHealth.Reset();
        govProxy.Reset();
        companion.Reset();
        lastLogTick = 0;
        lastLoggedBoss = false;
    }
}
