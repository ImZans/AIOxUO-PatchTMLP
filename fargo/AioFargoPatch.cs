#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework.Graphics;
using Pocket.Patches;
using Terraria;
using Terraria.Graphics.Effects;
using Terraria.ModLoader;

namespace Dimensity8300AIO.Fargo;

/// <summary>
/// AIO 4: Fargo's Souls Mod v2.0 + Daybreak + Calamity-Fargo DLC (d8300.aio.uo:fargo).
/// v3.0.0 upgrades:
/// - Publishes FlagFargoBaseActive on Hub v3 so AIO LEF stacks cleanly with ZERO double-hooks!
/// - Live FargowiltasSouls.Core.ClientConfig sync (ParticleLimit, ScreenshakeStrength, AllowCameraEffects;
///   cleanly restored on menu/Dispose, automatically yielded to AIO LEF &amp; UltraOptimizer).
/// - Adaptive CustomSky gating for Fargo DLC (FargowiltasCrossmod: Permafrost, HiveMind, MutantDLC, ExoMechs, OldDuke).
/// ZERO Main.DoDraw detour, ZERO duplicate Dust hook, full CompanionMode yield to UltraOptimizer.
/// </summary>
public sealed class AioFargoPatch : IPocketPatch
{
    private delegate void SkyDrawOrig<TSky>(TSky self, SpriteBatch spriteBatch, float minDepth, float maxDepth);
    private delegate void SkyDrawHook<TSky>(SkyDrawOrig<TSky> orig, TSky self, SpriteBatch spriteBatch, float minDepth, float maxDepth);

    private static AioFargoPatch? instance;

    private readonly AioCompanion companion = new();
    private readonly AioPatchHealth patchHealth = new();
    private readonly AioHubClient hubClient = new();
    private readonly FargoMicroProfiler profiler = new();
    private readonly FargoThermalGovernor govProxy = new();
    private readonly FargoTrailAndGlowOptimizer trailOpt = new();
    private readonly FargoParticleAndMetaballOptimizer particleOpt = new();
    private readonly FargoBossVisualsOptimizer bossOpt = new();
    private readonly List<IDisposable> dlcSkyHooks = new();

    // Live FargowiltasSouls.Core.ClientConfig sync (cleanly restored on menu & Dispose)
    private object? fargoCfgInstance;
    private FieldInfo? cfgPrtLimitField;
    private FieldInfo? cfgShakeField;
    private bool hasOrigPrtLimit, hasOrigShake;
    private int origPrtLimit;
    private float origShake;
    private bool appliedCfg;
    private bool wasInMenu = true;

    private FargoPerfConfig cfg = new();
    private bool installed;
    private bool yieldedToUO;
    private bool yieldedToLef;
    private bool publishedBaseFlag;
    private int liveState = AioThermalGovernor.StateCool;
    private bool liveBossActive;
    private ulong lastLogTick;
    private bool lastLoggedBoss;

    public void Install(PatchContext context)
    {
        Assembly? fargoAsm = context.TargetMod ?? AioCompanion.TryFindModAssembly("FargowiltasSouls");
        Assembly? dlcAsm = AioCompanion.TryFindModAssembly("FargowiltasCrossmod");
        if (fargoAsm is null && dlcAsm is null)
        {
            Console.WriteLine("[AIO:fargo] FargowiltasSouls/FargowiltasCrossmod not loaded; module skipped cleanly (0 hooks).");
            return;
        }

        patchHealth.Reset();
        cfg = FargoPerfConfig.Load(context.Settings);
        companion.Detect(cfg.CompanionMode);
        yieldedToUO = companion.YieldOverlappingToUO;
        yieldedToLef = !yieldedToUO && AioHubSchema.DoesFargoLefOwnSharedHooks;
        instance = this;

        if (!yieldedToUO && !yieldedToLef)
        {
            AioHubSchema.SetCrossFlag(AioHubSchema.FlagFargoBaseActive, true);
            publishedBaseFlag = true;

            if (fargoAsm is not null)
            {
                trailOpt.Initialize(fargoAsm, cfg, govProxy, profiler);
                particleOpt.Initialize(fargoAsm, cfg, govProxy, profiler);
                bossOpt.Initialize(fargoAsm, cfg, govProxy, profiler);
                BindFargoClientConfig(fargoAsm);

                if (trailOpt.HooksInstalled > 0) patchHealth.RecordActive("FargoTrails", trailOpt.HooksInstalled);
                if (particleOpt.HooksInstalled > 0) patchHealth.RecordActive("FargoParticles", particleOpt.HooksInstalled);
                if (bossOpt.HooksInstalled > 0) patchHealth.RecordActive("FargoBoss", bossOpt.HooksInstalled);
                if (fargoCfgInstance is not null) patchHealth.RecordActive("FargoClientCfg", 0, "liveSync");
            }

            if (dlcAsm is not null && cfg.BossSkyMode != "keep")
            {
                InstallFargoDlcSkyHooks(dlcAsm);
                if (dlcSkyHooks.Count > 0)
                    patchHealth.RecordActive("FargoDlcSkies", dlcSkyHooks.Count);
            }
        }
        else if (yieldedToUO)
        {
            patchHealth.RecordYielded("FargoAll", "UO");
        }
        else
        {
            patchHealth.RecordYielded("FargoAll", "AIO_LEF");
        }

        int totalHooks = trailOpt.HooksInstalled + particleOpt.HooksInstalled + bossOpt.HooksInstalled + dlcSkyHooks.Count;
        string bootTag = yieldedToUO ? "yielded(UO)" : (yieldedToLef ? "yielded(LEF)" : $"h={totalHooks},p={cfg.Preset}");

        hubClient.Attach("fargo", bootTag, cfg.TargetFps, OnWorldTick, null, companion.LauncherFrameRateCap);
        installed = true;

        var missed = new List<string>();
        missed.AddRange(trailOpt.MissedHooks);
        missed.AddRange(particleOpt.MissedHooks);
        missed.AddRange(bossOpt.MissedHooks);
        string missedStr = missed.Count > 0 ? $" missed=[{string.Join(",", missed)}]" : string.Empty;

        Console.WriteLine(
            $"[AIO:fargo] AIO 4 v3.1.0 ready (hub={hubClient.ConnectedToHub}, preset={cfg.Preset}" +
            $"{(cfg.InheritedPreset ? "[core]" : "")}, yieldedUO={yieldedToUO}, lefStacked={AioHubSchema.IsLowEndFargoActive}, hooks={totalHooks}) | " +
            $"directTrail={trailOpt.DirectTrailReady}({cfg.DirectTrailsMode}), maxPrt={cfg.MaxFargoParticles}, " +
            $"mb={cfg.MetaballMode}/{cfg.MaxMetaballParticles}(pools={particleOpt.MetaballCapHooks}), " +
            $"skies={bossOpt.SkyHooksInstalled}+dlc:{dlcSkyHooks.Count}, clientCfg={fargoCfgInstance is not null}{missedStr}");
        Console.WriteLine($"[AIO:fargo] {patchHealth.BuildSummary()}");
    }

    private void BindFargoClientConfig(Assembly fargoAsm)
    {
        try
        {
            Type? cfgType = fargoAsm.GetType("FargowiltasSouls.Core.ClientConfig", false);
            if (cfgType is null)
                return;

            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            fargoCfgInstance = cfgType.GetField("Instance", sFlags)?.GetValue(null)
                ?? cfgType.GetProperty("Instance", sFlags)?.GetValue(null);
            if (fargoCfgInstance is null)
            {
                MethodInfo? getInst = typeof(ModContent).GetMethod(nameof(ModContent.GetInstance), BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                if (getInst is not null && getInst.IsGenericMethodDefinition)
                    fargoCfgInstance = getInst.MakeGenericMethod(cfgType).Invoke(null, null);
            }
            if (fargoCfgInstance is null)
                return;

            cfgPrtLimitField = cfgType.GetField("ParticleLimit", iFlags);
            cfgShakeField = cfgType.GetField("ScreenshakeStrength", iFlags);

            if (cfgPrtLimitField?.GetValue(fargoCfgInstance) is int pl) { origPrtLimit = pl; hasOrigPrtLimit = true; }
            if (cfgShakeField?.GetValue(fargoCfgInstance) is float sh) { origShake = sh; hasOrigShake = true; }
        }
        catch
        {
            fargoCfgInstance = null;
        }
    }

    private void SyncFargoClientConfig(int state, bool bossActive)
    {
        if (fargoCfgInstance is null || AioHubSchema.IsLowEndFargoActive)
        {
            if (appliedCfg)
                RestoreFargoClientConfig();
            return;
        }

        if (Main.gameMenu)
        {
            if (!wasInMenu)
            {
                wasInMenu = true;
                RestoreFargoClientConfig();
            }
            return;
        }

        wasInMenu = false;
        try
        {
            if (cfgPrtLimitField is not null && !cfgPrtLimitField.IsInitOnly)
            {
                int cap = cfg.MaxFargoParticles;
                if (state == AioThermalGovernor.StateHot) cap = Math.Max(60, cap / 2);
                else if (state == AioThermalGovernor.StateWarm || bossActive) cap = Math.Max(90, (cap * 3) / 4);
                int clamped = hasOrigPrtLimit ? Math.Min(origPrtLimit, cap) : cap;
                cfgPrtLimitField.SetValue(fargoCfgInstance, clamped);
            }
            if (cfgShakeField is not null && !cfgShakeField.IsInitOnly && (cfg.IsUltra || bossActive))
                cfgShakeField.SetValue(fargoCfgInstance, 0f);
            appliedCfg = true;
        }
        catch { }
    }

    private void RestoreFargoClientConfig()
    {
        if (!appliedCfg || fargoCfgInstance is null)
            return;

        appliedCfg = false;
        try
        {
            if (hasOrigPrtLimit && cfgPrtLimitField is not null && !cfgPrtLimitField.IsInitOnly)
                cfgPrtLimitField.SetValue(fargoCfgInstance, origPrtLimit);
            if (hasOrigShake && cfgShakeField is not null && !cfgShakeField.IsInitOnly)
                cfgShakeField.SetValue(fargoCfgInstance, origShake);
        }
        catch { }
    }

    private void InstallFargoDlcSkyHooks(Assembly dlcAsm)
    {
        try
        {
            Type[] types;
            try { types = dlcAsm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = Array.FindAll(ex.Types, x => x is not null)!; }

            Type customSkyType = typeof(CustomSky);
            for (int i = 0; i < types.Length; i++)
            {
                Type t = types[i];
                if (t is null || t.IsAbstract || !customSkyType.IsAssignableFrom(t))
                    continue;
                string? ns = t.Namespace;
                if (ns is null || !ns.StartsWith("FargowiltasCrossmod", StringComparison.Ordinal))
                    continue;

                MethodInfo? draw = t.GetMethod(
                    "Draw",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(SpriteBatch), typeof(float), typeof(float) },
                    null);
                if (draw is null || draw.IsAbstract || draw.ReturnType != typeof(void))
                    continue;

                try
                {
                    MethodInfo closed = typeof(AioFargoPatch)
                        .GetMethod(nameof(OnDlcSkyDraw), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(t);
                    Type hookType = typeof(SkyDrawHook<>).MakeGenericType(t);
                    dlcSkyHooks.Add(RuntimeHookHelper.Create(draw, Delegate.CreateDelegate(hookType, closed)));
                }
                catch { }
            }
        }
        catch { }
    }

    private static void OnDlcSkyDraw<TSky>(SkyDrawOrig<TSky> orig, TSky self, SpriteBatch spriteBatch, float minDepth, float maxDepth)
    {
        AioFargoPatch? opt = instance;
        if (opt is not null && opt.installed && !Main.gameMenu)
        {
            bool strip = opt.cfg.BossSkyMode == "off" ||
                         AioHubSchema.IsLowEndFargoActive ||
                         (opt.cfg.BossSkyMode == "adaptive" && (opt.liveState >= AioThermalGovernor.StateWarm || (opt.cfg.IsUltra && opt.liveBossActive)));
            if (strip)
                return;
        }
        orig(self, spriteBatch, minDepth, maxDepth);
    }

    private void OnWorldTick(int state, bool bossActive, ulong tick)
    {
        if (!installed || yieldedToUO || yieldedToLef)
            return;

        liveState = state;
        liveBossActive = bossActive;

        // If AIO LEF is stacked alongside AIO 4, promote thermal signal to at least WARM during boss fights for tighter survival caps
        int effectiveState = (AioHubSchema.IsLowEndFargoActive && bossActive && state < AioThermalGovernor.StateWarm)
            ? AioThermalGovernor.StateWarm
            : state;

        govProxy.UpdateFromHub(effectiveState, bossActive, hubClient.HostileProjectileCount, hubClient.EstimatedFps, hubClient.SmoothedFrameMs, tick);
        bossOpt.TickMainThread(tick);

        if ((tick % 30UL) == 9UL)
            SyncFargoClientConfig(effectiveState, bossActive);

        if (cfg.LogStatus && (bossActive != lastLoggedBoss || ((bossActive || state != FargoThermalGovernor.StateCool) && tick - lastLogTick >= 1800UL)))
        {
            lastLogTick = tick;
            lastLoggedBoss = bossActive;
            Console.WriteLine(
                $"[AIO:fargo] state={FargoThermalGovernor.StateName(effectiveState)} boss={bossActive}(fargo={govProxy.IsFargoBossActive}, lef={AioHubSchema.IsLowEndFargoActive}) | " +
                $"{profiler.BuildSummaryAndReset()}");
        }
    }

    public void Dispose()
    {
        installed = false;
        if (ReferenceEquals(instance, this))
            instance = null;

        if (publishedBaseFlag)
        {
            publishedBaseFlag = false;
            AioHubSchema.SetCrossFlag(AioHubSchema.FlagFargoBaseActive, false);
        }

        RestoreFargoClientConfig();

        for (int i = dlcSkyHooks.Count - 1; i >= 0; i--)
        {
            try { dlcSkyHooks[i].Dispose(); }
            catch { }
        }
        dlcSkyHooks.Clear();

        hubClient.Dispose();
        bossOpt.Dispose();
        particleOpt.Dispose();
        trailOpt.Dispose();
        patchHealth.Reset();
        govProxy.Reset();
        companion.Reset();

        fargoCfgInstance = null;
        cfgPrtLimitField = null;
        cfgShakeField = null;
        wasInMenu = true;
        lastLogTick = 0;
        lastLoggedBoss = false;
    }
}
