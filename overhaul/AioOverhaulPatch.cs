#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Pocket.Patches;
using Terraria;
using Terraria.ModLoader;

namespace Dimensity8300AIO.Overhaul;

/// <summary>
/// AIO Module 3: Calamity Overhaul + InnoVault + UO (d8300.aio.uo:overhaul).
/// Auto-detects CalamityOverhaul / InnoVault at runtime; silently skips with 0 hooks if absent.
/// Combines v5.0.0 RenderQualitySafety, Weapon/Screen RT guards, InnoVault pre-spawn PRT gate,
/// 15 Hz TileProcessors, and RenderTarget leak guard WITH UO's CollectDrawables tick-caching
/// (eliminates redundant 1,000-slot projectile scans on 90-120 Hz sub-tick frames).
/// ZERO Main.DoDraw detour, ZERO duplicate Dust hook, full CompanionMode yield to UltraOptimizer.
/// </summary>
public sealed class AioOverhaulPatch : IPocketPatch
{
    private readonly AioCompanion companion = new();
    private readonly AioPatchHealth patchHealth = new();
    private readonly AioHubClient hubClient = new();
    private readonly InnoVaultOptimizer innoVault = new();
    private readonly InnoVaultCpuOptimizer cpuOpt = new();
    private readonly WeaponAndScreenRtOptimizer weaponRt = new();
    private readonly OverhaulVisualOptimizer visuals = new();
    private readonly List<IDisposable> collectHooks = new();

    private OverhaulModuleConfig cfg = new();
    private bool installed;
    private bool yieldedToUO;
    private ulong lastLogTick;
    private int lastState = -1;
    private bool lastBoss;

    // UO CollectDrawables tick-cache state (eliminates redundant sub-tick 1000-proj scans)
    private static AioOverhaulPatch? instance;
    private uint lastProjLayerTick = uint.MaxValue;
    private uint lastWarpCollectTick = uint.MaxValue;
    private int collectCacheSkips;

    public void Install(PatchContext context)
    {
        Mod? overhaulMod = AioCompanion.TryFindMod("CalamityOverhaul");
        Assembly? overhaulAsm = context.TargetMod ?? overhaulMod?.Code ?? AioCompanion.TryFindModAssembly("CalamityOverhaul");
        Assembly? innoAsm = AioCompanion.TryFindModAssembly("InnoVault");

        if (overhaulAsm is null && innoAsm is null)
        {
            Console.WriteLine("[AIO:overhaul] CalamityOverhaul/InnoVault not loaded; module skipped cleanly (0 hooks).");
            return;
        }

        patchHealth.Reset();
        cfg = OverhaulModuleConfig.Load(context.Settings);
        companion.Detect(cfg.CompanionMode);
        yieldedToUO = companion.YieldOverlappingToUO;
        instance = this;

        if (!yieldedToUO)
        {
            innoVault.Bind();
            innoVault.UpdateGateState(cfg.MaxInnoVaultParticles, 100, cfg.PrtSpawnKeepPercent, cfg.OffscreenPrtCull, cfg.CullMarginPx);
            if (cfg.ScreenCaptureMode == "off")
                innoVault.StepScreenCapture(cfg.ScreenCaptureMode, AioThermalGovernor.StateCool, false, false, cfg.EffectiveLegacyPreset, 0UL);

            cpuOpt.Install(cfg.ThrottleTileProcessors, cfg.ThrottleRenderHandles, cfg.EffectiveLegacyPreset);

            if (overhaulAsm is not null)
            {
                weaponRt.Install(
                    overhaulAsm,
                    cfg.OnikiriBloomMode,
                    cfg.OnikiriPetalScale,
                    cfg.WeaponScreenFxMode,
                    cfg.MobileScreenSafe,
                    cfg.EffectiveLegacyPreset,
                    cfg.CullMarginPx);

                visuals.Install(overhaulAsm, overhaulMod, cfg.OptimizeClientConfig, cfg.FixRenderTargetLeak, cfg.EffectiveLegacyPreset);

                if (cfg.CollectDrawablesCache)
                    InstallCollectDrawablesCache(overhaulAsm);
            }

            if (innoVault.PrtHookCount > 0) patchHealth.RecordActive("InnoVaultPRT", innoVault.PrtHookCount);
            if (cpuOpt.HookCount > 0) patchHealth.RecordActive("InnoVaultCPU", cpuOpt.HookCount);
            if (weaponRt.HookCount > 0) patchHealth.RecordActive("OverhaulWeaponRT", weaponRt.HookCount);
            if (collectHooks.Count > 0) patchHealth.RecordActive("CollectCache", collectHooks.Count);
        }
        else
        {
            patchHealth.RecordYielded("OverhaulAll", "UO");
        }

        int totalHooks = innoVault.PrtHookCount + cpuOpt.HookCount + weaponRt.HookCount + collectHooks.Count;
        string bootTag = yieldedToUO ? "yielded(UO)" : $"h={totalHooks},p={cfg.Preset}";

        hubClient.Attach("overhaul", bootTag, cfg.TargetFps, OnWorldTick, null);
        installed = true;

        Console.WriteLine(
            $"[AIO:overhaul] AIO 2 v2.0.0 ready (hub={hubClient.ConnectedToHub}, preset={cfg.Preset}" +
            $"{(cfg.InheritedPreset ? "[core]" : "")}, yieldedUO={yieldedToUO}, hooks={totalHooks}) | " +
            $"prt={cfg.MaxInnoVaultParticles}(hooks={innoVault.PrtHookCount}), rtSafe={weaponRt.ScreenSafeHooked}/{cfg.MobileScreenSafe}, " +
            $"weaponFx=(bloom:{weaponRt.SakuraBloomHooked},impact:{weaponRt.WeaponImpactHooks},warp:{weaponRt.WarpHooked}), " +
            $"collectCache={collectHooks.Count}/2, cpu=(tp:{cpuOpt.TileProcessorHooked},rh:{cpuOpt.RenderHandleHooked})");
        Console.WriteLine($"[AIO:overhaul] {patchHealth.BuildSummary()}");
    }

    private void InstallCollectDrawablesCache(Assembly overhaulAsm)
    {
        const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        try
        {
            Type? projLayer = overhaulAsm.GetType("CalamityOverhaul.Content.Renders.ProjectileLayerRender", throwOnError: false);
            MethodInfo? collectProj = projLayer?.GetMethod("CollectDrawables", sFlags, null, Type.EmptyTypes, null);
            if (collectProj is not null && collectProj.ReturnType == typeof(void))
                collectHooks.Add(RuntimeHookHelper.Create(collectProj, (Action<Action>)OnProjLayerCollectDrawables));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] ProjectileLayerRender.CollectDrawables cache skipped: {ex.Message}");
        }

        try
        {
            Type? warpRender = overhaulAsm.GetType("CalamityOverhaul.Content.Renders.WarpEffectRender", throwOnError: false);
            MethodInfo? collectWarp = warpRender?.GetMethod("CollectDrawables", sFlags, null, Type.EmptyTypes, null);
            if (collectWarp is not null && collectWarp.ReturnType == typeof(void))
                collectHooks.Add(RuntimeHookHelper.Create(collectWarp, (Action<Action>)OnWarpCollectDrawables));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] WarpEffectRender.CollectDrawables cache skipped: {ex.Message}");
        }
    }

    private static void OnProjLayerCollectDrawables(Action orig)
    {
        AioOverhaulPatch? self = instance;
        if (self is not null && self.installed && !Main.gameMenu)
        {
            uint tick = Main.GameUpdateCount;
            if (tick == self.lastProjLayerTick)
            {
                self.collectCacheSkips++;
                return;
            }
            self.lastProjLayerTick = tick;
        }
        orig();
    }

    private static void OnWarpCollectDrawables(Action orig)
    {
        AioOverhaulPatch? self = instance;
        if (self is not null && self.installed && !Main.gameMenu)
        {
            uint tick = Main.GameUpdateCount;
            if (tick == self.lastWarpCollectTick)
            {
                self.collectCacheSkips++;
                return;
            }
            self.lastWarpCollectTick = tick;
        }
        orig();
    }

    private void OnWorldTick(int state, bool bossActive, ulong tick)
    {
        if (!installed || yieldedToUO)
            return;

        bool bulletHell = hubClient.HostileProjectileCount >= 35;
        int effectiveBudget = cfg.EffectivePrtBudget(state, bossActive, bulletHell);
        int effectiveKeepPct = cfg.EffectivePrtKeepPercent(state, bossActive, bulletHell);

        innoVault.UpdateGateState(effectiveBudget, effectiveKeepPct, cfg.PrtSpawnKeepPercent, cfg.OffscreenPrtCull, cfg.CullMarginPx);
        cpuOpt.UpdateState(state, bossActive);
        weaponRt.UpdateState(state, bossActive, cfg.CullMarginPx);

        if (state != lastState || bossActive != lastBoss || (tick % 6UL) == 0UL)
        {
            lastState = state;
            lastBoss = bossActive;
            innoVault.StepScreenCapture(cfg.ScreenCaptureMode, state, bossActive, bulletHell, cfg.EffectiveLegacyPreset, tick);
            visuals.StepFilters(cfg.FilterMode, state, bossActive, bulletHell);
        }

        ulong sweepInterval = innoVault.PrtHookCount > 0 ? 15UL : 3UL;
        if ((tick % sweepInterval) == 0UL)
            innoVault.SweepParticles(effectiveBudget, cfg.OffscreenPrtCull, cfg.CullMarginPx, state);

        if (cfg.FixRenderTargetLeak && (tick % 15UL) == 0UL)
            visuals.StepRenderTargetGuard(cfg.LogStatus);

        if (cfg.LogStatus && (bossActive || state != AioThermalGovernor.StateCool) && tick - lastLogTick >= 1800UL)
        {
            lastLogTick = tick;
            var prof = cpuOpt.ConsumeProfilerAverages();
            Console.WriteLine(
                $"[D8300-AIO:overhaul] state={state} boss={bossActive} | prtBlk={innoVault.PrtBlocked} capOff={innoVault.ScreenCaptureOffCount} " +
                $"rtSafe={weaponRt.ScreenSafeHits} impactSkip={weaponRt.ImpactRtSkipped} warpSkip={weaponRt.WarpSkipped} " +
                $"collectSkip={collectCacheSkips} tpSkip={cpuOpt.TileProcessorSkips} rhSkip={cpuOpt.RenderHandleSkips} " +
                $"prof(tp={prof.TpAvgMs:F2}ms,rh={prof.RhAvgMs:F2}ms,prt={prof.PrtAvgMs:F2}ms)");
        }
    }

    public void Dispose()
    {
        installed = false;
        if (ReferenceEquals(instance, this))
            instance = null;

        hubClient.Dispose();

        for (int i = 0; i < collectHooks.Count; i++)
        {
            try { collectHooks[i].Dispose(); }
            catch { }
        }
        collectHooks.Clear();

        weaponRt.Dispose();
        cpuOpt.Dispose();
        visuals.Dispose();
        innoVault.Dispose();
        patchHealth.Reset();
        companion.Reset();

        lastProjLayerTick = uint.MaxValue;
        lastWarpCollectTick = uint.MaxValue;
        collectCacheSkips = 0;
        lastLogTick = 0;
        lastState = -1;
        lastBoss = false;
    }
}
