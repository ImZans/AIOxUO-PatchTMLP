#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework;
using Pocket.Patches;
using Terraria;

namespace Dimensity8300AIO.Core;

/// <summary>
/// AIO CORE (d8300.aio.uo:core_uo) — AIO by SunKing, UO by Kindest.
/// Hosts the unified cross-ALC thermal governor + Main.OnPreDraw + Main.DoUpdateInWorld hub
/// shared by all 6 downstream modules (AIO 1-5 &amp; AIO LE), plus UltraOptimizer v5.1.1.0 core engines:
/// - Boss Lighting.AddLight(Vector2) &amp; SoundPlayer.Play_Inner spam guards
/// - Deferred Priority-950 NPC Debuff throttling &amp; Off-Screen Worm-Segment culling
/// - Filter / Overlay / Sky concrete OnActivate guards + HeatDistortion/WaveQuality override
/// - 16 safe inner Background Parallax hooks (UO v5.1.0.3 glitch fix: zero Step1/Step2 hooks)
/// - Scoped Scaled Full-Screen Effect Shader Pass (HalfResEffectRtOptimizer, prio -500, yields to Launcher v0.2.2)
/// - Zero-hook 4 Hz TargetedThrottleEngine (5 cosmetic buckets with 2s hysteresis)
/// - Zero-hook Budgeted Boss Texture Preloader (auto-disabled on low_end / AIO LE)
/// - Fail-safe AioPatchHealth registry &amp; zero Main.DoDraw detours across the entire suite.
/// </summary>
public sealed class AioCorePatch : IPocketPatch
{
    private delegate void DoUpdateInWorldOrig(Main main, Stopwatch sw);
    private delegate void DoUpdateInWorldHook(DoUpdateInWorldOrig orig, Main main, Stopwatch sw);
    private delegate int NewDustOrig(Vector2 position, int width, int height, int type, float speedX, float speedY, int alpha, Color newColor, float scale);
    private delegate int NewDustHook(NewDustOrig orig, Vector2 position, int width, int height, int type, float speedX, float speedY, int alpha, Color newColor, float scale);

    private readonly List<IDisposable> hooks = new();
    private readonly AioCompanion companion = new();
    private readonly AioPatchHealth patchHealth = new();
    private readonly AioHubHost hubHost = new();
    private readonly BossPerfOptimizer bossPerf = new();
    private readonly EffectActivateGuard effectGuard = new();
    private readonly BackgroundParallaxOptimizer bgParallax = new();
    private readonly NpcDebuffAndWormCullOptimizer npcOpt = new();
    private readonly EnvironmentAndFrameSkipOptimizer envOpt = new();
    private readonly HalfResEffectRtOptimizer halfResRt = new();
    private readonly TargetedThrottleEngine targetedThrottle = new();
    private readonly BossPreloadOptimizer bossPreload = new();

    private CoreConfig cfg = new();
    private AioThermalGovernor? governor;

    private ulong tickCounter;
    private ulong lastLogTick;
    private int lastLog = -1;
    private bool lastLoggedBoss;
    private int dustCredit;
    private int dustSkipped;
    private bool dustHooked;
    private bool preDrawSubscribed;
    private bool activeInstance;

    private static AioCorePatch? instance;

    public void Install(PatchContext context)
    {
        cfg = CoreConfig.Load(context.Settings);
        patchHealth.Reset();
        companion.Detect(cfg.CompanionMode);
        companion.UpdateViewportBounds(cfg.IsUltra, cfg.DustCullMargin);

        governor = new AioThermalGovernor(cfg.TargetFps);

        // Publish cross-ALC hub BEFORE downstream modules load so AIO 1-5 & AIO LE attach cleanly
        hubHost.Publish(cfg.Preset, cfg.TargetFps, cfg.CompanionMode, disablePreload: cfg.IsLowEnd || !cfg.BossPreload);

        bossPerf.Bind(cfg, companion);
        RecordSubPatchHealth("BossPerf", bossPerf.YieldedToUO, bossPerf.HookCount, cfg.BossLightGuard || cfg.BossSoundThrottle);

        effectGuard.Bind(cfg, companion);
        RecordSubPatchHealth("EffectGuard", effectGuard.YieldedToUO, effectGuard.ActivateHooksCount, cfg.FilterMode != "off");

        bgParallax.Bind(cfg, companion);
        RecordSubPatchHealth("BgParallax", bgParallax.YieldedToUO, bgParallax.HookCount, cfg.BgParallaxMode != "off");

        npcOpt.Bind(cfg, companion);
        if (npcOpt.YieldedToUO)
            patchHealth.RecordYielded("NpcOpt", "UO");
        else if (npcOpt.IsNpcAttachDeferred)
            patchHealth.RecordActive("NpcOpt", 0, "deferred-p950");
        else if (npcOpt.HookCount > 0)
            patchHealth.RecordActive("NpcOpt", npcOpt.HookCount);
        else
            patchHealth.RecordAutoDisabled("NpcOpt", "off");

        envOpt.Bind(cfg, companion);
        halfResRt.Bind(cfg, companion, patchHealth);
        targetedThrottle.Bind(cfg, companion, patchHealth);
        bossPreload.Bind(cfg, companion, patchHealth);

        SyncCoreModules(AioThermalGovernor.StateCool, bossActive: false);

        instance = this;
        activeInstance = true;

        if (cfg.DisableHeatAndWaves)
            effectGuard.ApplyStaticGraphics(true);

        if (!companion.YieldDustToMobilePerf)
            effectGuard.ApplyDustCap(cfg.MaxActiveDust);

        TryInstallDriverAndDust();

        if (companion.YieldDustToMobilePerf)
            patchHealth.RecordYielded("DustCap", companion.YieldOverlappingToUO ? "UO" : "MPS");
        else if (dustHooked)
            patchHealth.RecordActive("DustCap", 1);

        if (cfg.LogStatus)
        {
            int coreHooks = hooks.Count + bossPerf.HookCount + effectGuard.ActivateHooksCount +
                            bgParallax.HookCount + npcOpt.HookCount + halfResRt.HookCount;

            Console.WriteLine(
                $"[AIO x UO] AIO CORE v2.0.0 ready (AIO by SunKing, UO by Kindest | doDrawDetour=false, preDrawEvent={preDrawSubscribed}, hub=v2) " +
                $"preset={cfg.Preset}, targetFps={cfg.TargetFps}, {companion.BuildSummary()}");
            Console.WriteLine(
                $"[AIO x UO] CORE engines: {bossPerf.BuildBootSummary()} | {npcOpt.BuildBootSummary()} | " +
                $"{effectGuard.BuildBootSummary()} | {bgParallax.BuildBootSummary()} | {halfResRt.BuildBootSummary()} | " +
                $"{targetedThrottle.BuildBootSummary()} | {bossPreload.BuildBootSummary()} | {envOpt.BuildBootSummary()} | " +
                $"dustHook={dustHooked}(yielded={companion.YieldDustToMobilePerf}) | coreHooks={coreHooks}");
            Console.WriteLine($"[AIO x UO] CORE {patchHealth.BuildSummary()}");
        }
    }

    private void RecordSubPatchHealth(string id, bool yielded, int hookCount, bool requested)
    {
        if (yielded)
            patchHealth.RecordYielded(id, "UO");
        else if (!requested)
            patchHealth.RecordAutoDisabled(id, "cfg=off");
        else if (hookCount > 0)
            patchHealth.RecordActive(id, hookCount);
        else
            patchHealth.RecordAutoDisabled(id, "no_hooks");
    }

    private void TryInstallDriverAndDust()
    {
        const BindingFlags AnyFlags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        try
        {
            Main.OnPreDraw += OnPreDrawFrame;
            preDrawSubscribed = true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:core] Main.OnPreDraw subscribe skipped: {ex.Message}");
            preDrawSubscribed = false;
        }

        try
        {
            MethodInfo? doUpdate = typeof(Main).GetMethod(
                "DoUpdateInWorld", AnyFlags, null, new[] { typeof(Stopwatch) }, null);
            if (doUpdate is not null)
                hooks.Add(RuntimeHookHelper.Create(doUpdate, (DoUpdateInWorldHook)OnDoUpdateInWorld));
            else
                Console.WriteLine("[AIO:core] Main.DoUpdateInWorld not found.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:core] DoUpdateInWorld hook skipped: {ex.Message}");
        }

        if (!companion.YieldDustToMobilePerf)
        {
            try
            {
                MethodInfo? newDust = typeof(Dust).GetMethod(
                    nameof(Dust.NewDust),
                    AnyFlags,
                    null,
                    new[] { typeof(Vector2), typeof(int), typeof(int), typeof(int), typeof(float), typeof(float), typeof(int), typeof(Color), typeof(float) },
                    null);
                if (newDust is not null)
                {
                    hooks.Add(RuntimeHookHelper.Create(newDust, (NewDustHook)OnNewDust));
                    dustHooked = true;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AIO:core] Dust.NewDust hook skipped: {ex.Message}");
                dustHooked = false;
            }
        }
    }

    private static void OnPreDrawFrame(GameTime gameTime)
    {
        AioCorePatch? self = instance;
        if (self is null || !self.activeInstance || Main.gameMenu || Main.dedServ)
            return;

        self.governor?.SampleRenderFrame();
        self.companion.UpdateViewportBounds(self.cfg.IsUltra, self.cfg.DustCullMargin);
        self.npcOpt.BeginDrawFrame();
        self.hubHost.BroadcastPreDraw();
    }

    private void SyncCoreModules(int state, bool bossActive)
    {
        bossPerf.SyncState(state, bossActive);
        effectGuard.SyncState(state, bossActive);
        bgParallax.SyncState(state, bossActive, targetedThrottle.ParallaxDelta);
        npcOpt.SyncState(state, bossActive, targetedThrottle.DebuffDelta);
        halfResRt.SyncState(state, bossActive);
    }

    private static void OnDoUpdateInWorld(DoUpdateInWorldOrig orig, Main main, Stopwatch sw)
    {
        orig(main, sw);

        AioCorePatch? self = instance;
        if (self is null || !self.activeInstance || Main.gameMenu || Main.dedServ || !Program.IsMainThread)
            return;

        self.tickCounter++;
        AioThermalGovernor? gov = self.governor;
        if (gov is null)
            return;

        self.companion.UpdateViewportBounds(self.cfg.IsUltra, self.cfg.DustCullMargin);

        bool changed = gov.Step(self.tickCounter);
        int state = gov.State;
        bool bossActive = gov.IsBossActive;

        // First world tick triggers deferred priority-950 NPC hooks under MobilePerfSuite immediately.
        if (self.npcOpt.IsNpcAttachDeferred)
        {
            self.npcOpt.TryAttachDeferredNpcHooks();
            if (self.npcOpt.HookCount > 0)
                self.patchHealth.RecordActive("NpcOpt", self.npcOpt.HookCount, $"prio950={self.npcOpt.UsedPriority950}");
        }

        self.targetedThrottle.Tick(state, bossActive, self.tickCounter, self.hubHost);
        self.hubHost.UpdateMetrics(state, bossActive, gov.ActiveHostileProjectiles, gov.EstimatedFps, gov.SmoothedFrameMs, self.tickCounter);

        if (changed || (self.tickCounter % 6UL) == 0UL)
        {
            self.SyncCoreModules(state, bossActive);

            if (!self.companion.YieldDustToMobilePerf)
                self.effectGuard.ApplyDustCap(self.cfg.EffectiveDustCap(state));

            if (self.cfg.DisableHeatAndWaves && (self.tickCounter % 120UL) == 0UL)
                self.effectGuard.ApplyStaticGraphics(true);
        }

        if ((self.tickCounter % 30UL) == 0UL)
            self.halfResRt.TickMaintenance();

        self.bossPreload.Tick(bossActive, self.tickCounter, self.hubHost);
        self.envOpt.Tick(state, bossActive, self.tickCounter);

        // Broadcast single unified world tick to all attached downstream modules (AIO 1-5 & AIO LE)
        self.hubHost.BroadcastWorldTick(state, bossActive, self.tickCounter);

        bool periodicDue = (state != AioThermalGovernor.StateCool || bossActive) &&
                           (self.tickCounter - self.lastLogTick >= 1800UL);
        bool bossFlipped = bossActive != self.lastLoggedBoss && (self.tickCounter - self.lastLogTick >= 300UL);

        if (self.cfg.LogStatus && (changed || periodicDue || bossFlipped))
        {
            if (state != self.lastLog || bossActive != self.lastLoggedBoss || self.tickCounter - self.lastLogTick >= 1800UL)
            {
                self.lastLog = state;
                self.lastLoggedBoss = bossActive;
                self.lastLogTick = self.tickCounter;
                string label = state switch
                {
                    AioThermalGovernor.StateHot => "HOT",
                    AioThermalGovernor.StateWarm => "WARM",
                    _ => "COOL",
                };
                Console.WriteLine(
                    $"[AIO x UO] {label} | fps~{gov.EstimatedFps:F1} ({gov.SmoothedFrameMs:F1}ms, render={gov.UsingRenderFps}) | " +
                    $"boss={bossActive}(proj={gov.ActiveHostileProjectiles}) | " +
                    $"lightSkip={self.bossPerf.BossLightsSkipped}, sndSkip={self.bossPerf.BossSoundsThrottled}, " +
                    $"debuffSkip={self.npcOpt.DebuffEffectsSkipped}, wormCull={self.npcOpt.WormSegmentsCulled}, " +
                    $"fltBlk={self.effectGuard.FiltersBlocked}, bgSkip={self.bgParallax.ParallaxLayersSkipped}, " +
                    $"halfRt={self.halfResRt.ScaledFramesRendered}, preload={self.bossPreload.PreloadedTexturesCount}, " +
                    $"dustSkip={self.dustSkipped} | delta=[{self.targetedThrottle.BuildDeltaTag()}] | " +
                    $"mods=[{self.hubHost.BuildAttachedModulesSummary()}]");
            }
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
        AioCorePatch? self = instance;
        if (self is null || !self.activeInstance || Main.gameMenu || Main.dedServ)
            return orig(position, width, height, type, speedX, speedY, alpha, newColor, scale);

        if (position.X + width < self.companion.DustMinX ||
            position.X > self.companion.DustMaxX ||
            position.Y + height < self.companion.DustMinY ||
            position.Y > self.companion.DustMaxY)
        {
            self.dustSkipped++;
            return Main.maxDust;
        }

        int state = self.governor?.State ?? AioThermalGovernor.StateCool;
        int keepPct = self.cfg.EffectiveDustKeepPercent(state, self.targetedThrottle.DustDelta);
        if (keepPct < 100)
        {
            int credit = self.dustCredit + keepPct;
            if (credit < 100)
            {
                self.dustCredit = credit;
                self.dustSkipped++;
                return Main.maxDust;
            }
            self.dustCredit = credit - 100;
        }

        return orig(position, width, height, type, speedX, speedY, alpha, newColor, scale);
    }

    public void Dispose()
    {
        activeInstance = false;
        if (ReferenceEquals(instance, this))
            instance = null;

        if (preDrawSubscribed)
        {
            preDrawSubscribed = false;
            try { Main.OnPreDraw -= OnPreDrawFrame; }
            catch { }
        }

        for (int i = 0; i < hooks.Count; i++)
        {
            try { hooks[i].Dispose(); }
            catch (Exception ex) { Console.WriteLine($"[AIO:core] Hook dispose warning: {ex.Message}"); }
        }
        hooks.Clear();

        halfResRt.Reset();
        targetedThrottle.Reset();
        bossPreload.Reset();
        bossPerf.Reset();
        npcOpt.Reset();
        bgParallax.Reset();
        effectGuard.RestoreAndReset();
        envOpt.RestoreAndReset();
        patchHealth.Reset();
        companion.Reset();
        governor?.Reset();
        governor = null;
        hubHost.Dispose();

        dustHooked = false;
        dustCredit = 0;
        dustSkipped = 0;
        tickCounter = 0;
        lastLogTick = 0;
        lastLog = -1;
        lastLoggedBoss = false;
    }
}
