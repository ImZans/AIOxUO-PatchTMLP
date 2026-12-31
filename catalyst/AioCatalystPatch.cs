#nullable enable
using System;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework;
using Pocket.Patches;
using Terraria;
using Terraria.ModLoader;

namespace Dimensity8300AIO.Catalyst;

/// <summary>
/// AIO Module 6: Catalyst Mod + UO Nebula Idle Skip (d8300.aio.uo:catalyst).
/// Auto-detects CatalystMod at runtime; silently skips with 0 hooks if not installed.
/// Combines v1.1.0 Astrageldon Sky/Filter/Particle/Intergelactic/RenderTargetLeakGuard
/// WITH UO's 100% lossless NebulaManager idle skip (eliminating 4 RT swaps + 3 full-screen
/// shaders every frame when Nebula foam/particles are empty).
/// ZERO Main.DoDraw detour, yields Dust.NewDust to MobilePerfSuite &amp; UltraOptimizer cleanly.
/// </summary>
public sealed class AioCatalystPatch : IPocketPatch
{
    private delegate int NewDustOrig(Vector2 position, int width, int height, int type, float speedX, float speedY, int alpha, Color newColor, float scale);
    private delegate int NewDustHook(NewDustOrig orig, Vector2 position, int width, int height, int type, float speedX, float speedY, int alpha, Color newColor, float scale);

    private readonly AioCompanion companion = new();
    private readonly AioPatchHealth patchHealth = new();
    private readonly AioHubClient hubClient = new();
    private readonly RenderTargetLeakGuard rtGuard = new();
    private readonly CatalystVisualOptimizer visuals = new();
    private readonly CatalystNebulaOptimizer nebulaOpt = new();
    private readonly CalamityHuntOptimizer huntOpt = new();

    private CatalystModuleConfig cfg = new();
    private IDisposable? catalystDustHook;
    private bool installed;
    private int liveState = AioThermalGovernor.StateCool;
    private bool liveAstraActive;
    private int liveHostileCount;
    private ulong lastAstraSampleTick;
    private ulong lastLogTick;
    private int lastLoggedState = -1;

    private int catalystDustCredit;
    private int astraExtraDustCredit;
    private int ringDustCredit;
    private int dustSkipped;
    private const float RingSuppressRadiusSq = 112f * 112f;

    private static AioCatalystPatch? instance;

    public void Install(PatchContext context)
    {
        Mod? catMod = AioCompanion.TryFindMod("CatalystMod");
        Assembly? catAsm = context.TargetMod ?? catMod?.Code ?? AioCompanion.TryFindModAssembly("CatalystMod");
        Assembly? huntAsm = AioCompanion.TryFindModAssembly("CalamityHunt");
        if (catAsm is null && huntAsm is null)
        {
            Console.WriteLine("[AIO:catalyst] CatalystMod/CalamityHunt not loaded; module skipped cleanly (0 hooks).");
            return;
        }

        patchHealth.Reset();
        cfg = CatalystModuleConfig.Load(context.Settings);
        companion.Detect(cfg.CompanionMode);
        instance = this;

        if (catAsm is not null)
        {
            if (cfg.FixRenderTargetLeak)
                rtGuard.Bind(catAsm, catMod);

            if (!companion.YieldOverlappingToUO)
            {
                visuals.Install(
                    catAsm,
                    catMod,
                    cfg.OptimizeModConfig,
                    hookBossSky: cfg.BossSkyMode != "full",
                    hookRingPreDraw: cfg.IntergelacticRingMode == "hide_visual",
                    skipSkyPredicate: ShouldSkipCatalystSky,
                    hideRingPredicate: ShouldHideRingVisual);
            }

            nebulaOpt.Install(catMod, catAsm, cfg.NebulaIdleSkip, companion);

            if (!companion.YieldDustToMobilePerf && (cfg.CatalystDustPercent < 100 || cfg.IntergelacticRingMode != "keep"))
            {
                try
                {
                    MethodInfo? newDust = typeof(Dust).GetMethod(
                        nameof(Dust.NewDust),
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                        null,
                        new[] { typeof(Vector2), typeof(int), typeof(int), typeof(int), typeof(float), typeof(float), typeof(int), typeof(Color), typeof(float) },
                        null);
                    if (newDust is not null)
                        catalystDustHook = RuntimeHookHelper.Create(newDust, (NewDustHook)OnNewDust);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[AIO:catalyst] Standalone Catalyst Dust hook skipped: {ex.Message}");
                }
            }

            if (companion.YieldOverlappingToUO) patchHealth.RecordYielded("CatVisuals", "UO");
            else if (visuals.HookCount > 0) patchHealth.RecordActive("CatVisuals", visuals.HookCount);
            if (nebulaOpt.Hooked) patchHealth.RecordActive("NebulaIdle", nebulaOpt.HookCount);
            else if (companion.YieldOverlappingToUO) patchHealth.RecordYielded("NebulaIdle", "UO");
            if (companion.YieldDustToMobilePerf) patchHealth.RecordYielded("CatDust", companion.YieldOverlappingToUO ? "UO" : "MPS");
            else if (catalystDustHook is not null) patchHealth.RecordActive("CatDust", 1);
        }

        if (huntAsm is not null)
            huntOpt.Install(huntAsm, cfg.IsLowEnd ? 70 : (cfg.IsUltra ? 100 : 140), companion, patchHealth);

        int totalHooks = visuals.HookCount + nebulaOpt.HookCount + huntOpt.HookCount + (catalystDustHook is not null ? 1 : 0);
        string bootTag = $"h={totalHooks},p={cfg.Preset}";

        hubClient.Attach("catalyst", bootTag, cfg.TargetFps, OnWorldTick, null, companion.LauncherFrameRateCap);
        installed = true;

        Console.WriteLine(
            $"[AIO:catalyst] AIO 5 v3.1.0 ready (hub={hubClient.ConnectedToHub}, preset={cfg.Preset}" +
            $"{(cfg.InheritedPreset ? "[core]" : "")}, hooks={totalHooks}) | " +
            $"nebulaIdle={nebulaOpt.Hooked}, sky={cfg.BossSkyMode}(h={visuals.HookedSkyCount}), " +
            $"hunt={huntOpt.DetectedMode}(h={huntOpt.HookCount},sludge={huntOpt.DarkSludgeIdleActive}), rtGuard={cfg.FixRenderTargetLeak}(slots={rtGuard.WatchedFieldCount}), " +
            $"dustHook={catalystDustHook is not null}(yielded={companion.YieldDustToMobilePerf})");
        Console.WriteLine($"[AIO:catalyst] {patchHealth.BuildSummary()}");
    }

    private bool ShouldSkipCatalystSky()
    {
        if (!installed || Main.gameMenu || Main.dedServ)
            return false;
        if (cfg.BossSkyMode == "off")
            return true;
        if (cfg.BossSkyMode != "adaptive")
            return false;
        if (liveState == AioThermalGovernor.StateHot)
            return true;
        return liveState >= AioThermalGovernor.StateWarm &&
               (liveAstraActive || liveHostileCount >= 35 || cfg.IsUltra);
    }

    private bool ShouldHideRingVisual()
        => installed && cfg.IntergelacticRingMode == "hide_visual";

    private void SampleAstrageldon(ulong tick, bool anyBossActive)
    {
        if (!anyBossActive)
        {
            liveAstraActive = false;
            return;
        }
        if (tick - lastAstraSampleTick < 15UL)
            return;
        lastAstraSampleTick = tick;

        int astraId = visuals.AstrageldonNpcType;
        bool found = false;
        NPC[]? npcs = Main.npc;
        if (npcs is not null && astraId > 0)
        {
            int lim = Math.Min(Main.maxNPCs, npcs.Length);
            for (int i = 0; i < lim; i++)
            {
                NPC? n = npcs[i];
                if (n is not null && n.active && n.type == astraId)
                {
                    found = true;
                    break;
                }
            }
        }
        liveAstraActive = found;
    }

    private void OnWorldTick(int state, bool bossActive, ulong tick)
    {
        if (!installed)
            return;

        liveState = state;
        liveHostileCount = hubClient.HostileProjectileCount;
        SampleAstrageldon(tick, bossActive);

        if (cfg.IntergelacticRingMode != "keep" && (tick & 1UL) == 0UL)
            visuals.RefreshIntergelacticRingPositions();

        if (cfg.FixRenderTargetLeak && (tick % 15UL) == 0UL)
            rtGuard.Step(cfg.LogStatus);

        if (state != lastLoggedState || (tick % 6UL) == 0UL)
            visuals.StepFilters(cfg.FilterMode, state, liveAstraActive);

        ulong partInterval = (liveAstraActive || state >= AioThermalGovernor.StateWarm) ? 2UL : 3UL;
        if ((tick % partInterval) == 0UL)
            visuals.StepParticles(cfg.EffectiveParticleBudget(state, liveAstraActive), cfg.CullMarginPx, state, liveAstraActive);

        if (cfg.LogStatus && (liveAstraActive || state != AioThermalGovernor.StateCool) && tick - lastLogTick >= 1800UL)
        {
            lastLogTick = tick;
            lastLoggedState = state;
            Console.WriteLine(
                $"[D8300-AIO:catalyst] state={state} astra={liveAstraActive} | nebulaSkip={nebulaOpt.IdleFramesSkipped} " +
                $"partTrim={visuals.ParticlesTrimmed} skySkip={visuals.SkyDrawsSkipped} " +
                $"filterOff={visuals.FiltersSuppressed} rtDisposed={rtGuard.LeakedTargetsDisposed} dustSkip={dustSkipped}");
        }
    }

    private static int OnNewDust(
        NewDustOrig orig,
        Vector2 position,
        int width,
        int height,
        int type,
        float speedX,
        float speedY,
        int alpha,
        Color newColor,
        float scale)
    {
        AioCatalystPatch? self = instance;
        if (self is not null && self.installed && !Main.gameMenu && !Main.dedServ)
        {
            bool isCatDust = self.visuals.IsCatalystDust(type);
            if (isCatDust)
            {
                int keep = self.cfg.CatalystDustPercent;
                if (self.liveState == AioThermalGovernor.StateHot)
                    keep = Math.Max(15, keep / 2);
                else if (self.liveState == AioThermalGovernor.StateWarm)
                    keep = Math.Max(25, (keep * 3) / 4);

                self.catalystDustCredit += keep;
                if (self.catalystDustCredit < 100)
                {
                    self.dustSkipped++;
                    return Main.maxDust;
                }
                self.catalystDustCredit -= 100;
            }
            else if (self.cfg.IntergelacticRingMode != "keep" && self.visuals.IsNearIntergelacticRing(position.X, position.Y, RingSuppressRadiusSq))
            {
                int keep = self.cfg.IntergelacticRingMode == "hide_visual" ? 15 : 35;
                self.ringDustCredit += keep;
                if (self.ringDustCredit < 100)
                {
                    self.dustSkipped++;
                    return Main.maxDust;
                }
                self.ringDustCredit -= 100;
            }
            else if (self.liveAstraActive && self.liveState >= AioThermalGovernor.StateWarm)
            {
                int keep = self.liveState == AioThermalGovernor.StateHot ? 45 : 70;
                self.astraExtraDustCredit += keep;
                if (self.astraExtraDustCredit < 100)
                {
                    self.dustSkipped++;
                    return Main.maxDust;
                }
                self.astraExtraDustCredit -= 100;
            }
        }

        return orig(position, width, height, type, speedX, speedY, alpha, newColor, scale);
    }

    public void Dispose()
    {
        installed = false;
        if (ReferenceEquals(instance, this))
            instance = null;

        hubClient.Dispose();

        try { catalystDustHook?.Dispose(); }
        catch { }
        catalystDustHook = null;

        huntOpt.Dispose();
        nebulaOpt.Dispose();
        visuals.Dispose();
        rtGuard.Dispose();
        patchHealth.Reset();
        companion.Reset();

        liveState = AioThermalGovernor.StateCool;
        liveAstraActive = false;
        liveHostileCount = 0;
        lastAstraSampleTick = 0;
        lastLogTick = 0;
        lastLoggedState = -1;
        catalystDustCredit = 0;
        astraExtraDustCredit = 0;
        ringDustCredit = 0;
        dustSkipped = 0;
    }
}
