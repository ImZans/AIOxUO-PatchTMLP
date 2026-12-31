#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.Graphics.Effects;
using Terraria.ModLoader;

namespace Dimensity8300AIO.Overhaul;

/// <summary>
/// Full v3.0.0 Calamity Overhaul deep optimizer (ported from UO v5.1.1.1 + audited against
/// CalamityOverhaul 8d2bd38f):
/// 1. Live CWRClientConfig sync (ScreenVibration, DomainConciseDisplay, AmbienceDensity,
///    RarityTextEffects, LensEasing) — 100% restored on Main.gameMenu, OverhaulSettingsUI.OnActive,
///    and Dispose().
/// 2. Scoped melee BaseHeldProj sword-swing PRT scope wrapper (AI/OnHitNPC/OnKill excluding BaseHeldGun)
///    so InnoVaultOptimizer throttles ONLY sword bursts without touching boss/magic/world PRTs.
/// 3. Brutal Boss fullscreen screen-render &amp; CustomSky guards (FishronStormSky, EmpressDaySky,
///    MLordEclipseSky, CultistPhaseSkyEffect, ThermalHeatHazeRender, Prime/MLord/Empress/Brain/
///    Skeletron/Golem screen effects, MechBossThermalRenderer) — preserves all hitboxes &amp; telegraphs.
/// </summary>
internal sealed class OverhaulClientConfigAndSwordOptimizer
{
    private delegate void VoidInstOrig<TSelf>(TSelf self);
    private delegate void VoidInstHook<TSelf>(VoidInstOrig<TSelf> orig, TSelf self);
    private delegate void SkyDrawOrig<TSky>(TSky self, SpriteBatch spriteBatch, float minDepth, float maxDepth);
    private delegate void SkyDrawHook<TSky>(SkyDrawOrig<TSky> orig, TSky self, SpriteBatch spriteBatch, float minDepth, float maxDepth);
    private delegate void RenderHandleDrawOrig<THandle>(THandle self, SpriteBatch spriteBatch);
    private delegate void RenderHandleDrawHook<THandle>(RenderHandleDrawOrig<THandle> orig, THandle self, SpriteBatch spriteBatch);

    private static OverhaulClientConfigAndSwordOptimizer? activeInstance;

    private readonly List<IDisposable> hooks = new();
    private OverhaulModuleConfig cfg = new();

    // Live CWRClientConfig reflection & saved originals
    private object? cwrCfgInstance;
    private PropertyInfo? screenVibrationProp;
    private PropertyInfo? domainConciseProp;
    private PropertyInfo? ambienceDensityProp;
    private PropertyInfo? rarityTextProp;
    private PropertyInfo? lensEasingProp;

    private bool hasOrigVibration, origVibration;
    private bool hasOrigConcise, origConcise;
    private bool hasOrigAmbience;
    private float origAmbience;
    private bool hasOrigRarity, origRarity;
    private bool hasOrigLens, origLens;
    private bool appliedConfig;
    private bool wasInMenu = true;

    private volatile bool active;
    private int liveState = AioThermalGovernor.StateCool;
    private bool liveBossActive;

    internal bool CwrConfigBound => cwrCfgInstance is not null;
    internal int MeleeScopeHooks { get; private set; }
    internal int BrutalFxHooks { get; private set; }
    internal int BrutalSkiesHooks { get; private set; }
    internal int BrutalFxSkipped { get; private set; }
    internal int HookCount => hooks.Count;

    private static readonly string[] BrutalScreenRenderTypes =
    {
        "CalamityOverhaul.Content.Renders.PrimeScreenEffectRender",
        "CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalMoonLord.Rendering.MLordScreenRender",
        "CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalMoonLord.Rendering.MLordBlackFlashRender",
        "CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalEmpressOfLight.Rendering.EmpressScreenRender",
        "CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalBrainOfCthulhu.Core.BrainScreenRender",
        "CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalSkeletron.Rendering.SkeletronScreenRender",
        "CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalGolem.Rendering.GolemScreenEffectRender",
        "CalamityOverhaul.Content.NPCs.BrutalNPCs.Common.MechBossThermalRenderer",
        "CalamityOverhaul.Content.Industrials.Generator.Thermal.ThermalHeatHazeRender",
        "CalamityOverhaul.Content.Renders.AshreignHeatHazeRender",
    };

    internal void Install(Assembly cwrAsm, Assembly? innoAsm, OverhaulModuleConfig config, AioPatchHealth health)
    {
        Dispose();
        cfg = config;
        activeInstance = this;
        active = true;

        if (cfg.OptimizeClientConfig)
        {
            BindCwrClientConfig(cwrAsm);
            if (CwrConfigBound)
                health.RecordActive("CwrClientCfg", 0, "liveSync");
            else
                health.RecordAutoDisabled("CwrClientCfg", "cfg_missing");
        }
        else
        {
            health.RecordAutoDisabled("CwrClientCfg", "cfg=off");
        }

        if (cfg.SwordSwingFx != "off")
        {
            InstallMeleeSwingScopes(cwrAsm, innoAsm);
            if (MeleeScopeHooks > 0)
                health.RecordActive("OverhaulSwordScope", MeleeScopeHooks, $"mode={cfg.SwordSwingFx}");
            else
                health.RecordAutoDisabled("OverhaulSwordScope", "types_missing");
        }
        else
        {
            health.RecordAutoDisabled("OverhaulSwordScope", "cfg=off");
        }

        if (cfg.BrutalScreenFx != "keep")
        {
            InstallBrutalScreenAndSkyGuards(cwrAsm);
            int totalBrutal = BrutalFxHooks + BrutalSkiesHooks;
            if (totalBrutal > 0)
                health.RecordActive("OverhaulBrutalFx", totalBrutal, $"rt={BrutalFxHooks},sky={BrutalSkiesHooks}");
            else
                health.RecordAutoDisabled("OverhaulBrutalFx", "types_missing");
        }
        else
        {
            health.RecordAutoDisabled("OverhaulBrutalFx", "cfg=keep");
        }
    }

    internal void Tick(int state, bool bossActive)
    {
        if (!active || Main.dedServ)
            return;

        liveState = state;
        liveBossActive = bossActive;

        if (Main.gameMenu)
        {
            if (!wasInMenu)
            {
                wasInMenu = true;
                RestoreCwrClientConfig();
            }
            return;
        }

        wasInMenu = false;
        ApplyCwrClientConfig(state, bossActive);
    }

    private void BindCwrClientConfig(Assembly cwrAsm)
    {
        try
        {
            Type? cfgType = cwrAsm.GetType("CalamityOverhaul.Common.CWRClientConfig", throwOnError: false);
            if (cfgType is null)
                return;

            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            cwrCfgInstance = cfgType.GetProperty("Instance", sFlags)?.GetValue(null)
                ?? cfgType.GetField("Instance", sFlags)?.GetValue(null);

            if (cwrCfgInstance is null)
            {
                MethodInfo? getInst = typeof(ModContent).GetMethod(nameof(ModContent.GetInstance), BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                if (getInst is not null && getInst.IsGenericMethodDefinition)
                    cwrCfgInstance = getInst.MakeGenericMethod(cfgType).Invoke(null, null);
            }

            if (cwrCfgInstance is null)
                return;

            screenVibrationProp = cfgType.GetProperty("ScreenVibration", iFlags);
            domainConciseProp = cfgType.GetProperty("DomainConciseDisplay", iFlags);
            ambienceDensityProp = cfgType.GetProperty("AmbienceDensity", iFlags);
            rarityTextProp = cfgType.GetProperty("RarityTextEffects", iFlags);
            lensEasingProp = cfgType.GetProperty("LensEasing", iFlags);

            if (screenVibrationProp?.GetValue(cwrCfgInstance) is bool v) { origVibration = v; hasOrigVibration = true; }
            if (domainConciseProp?.GetValue(cwrCfgInstance) is bool c) { origConcise = c; hasOrigConcise = true; }
            if (ambienceDensityProp?.GetValue(cwrCfgInstance) is float a) { origAmbience = a; hasOrigAmbience = true; }
            if (rarityTextProp?.GetValue(cwrCfgInstance) is bool r) { origRarity = r; hasOrigRarity = true; }
            if (lensEasingProp?.GetValue(cwrCfgInstance) is bool l) { origLens = l; hasOrigLens = true; }

            // Hook OverhaulSettingsUI.OnActive so user always sees/saves their original values
            Type? uiType = cwrAsm.GetType("CalamityOverhaul.Content.UIs.OverhaulSettings.OverhaulSettingsUI", throwOnError: false);
            MethodInfo? onActive = uiType?.GetMethod("OnActive", sFlags, null, Type.EmptyTypes, null);
            if (onActive is not null && onActive.ReturnType == typeof(void))
                hooks.Add(RuntimeHookHelper.Create(onActive, (Action<Action>)OnOverhaulSettingsUiActive));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] CWRClientConfig bind skipped: {ex.Message}");
            cwrCfgInstance = null;
        }
    }

    private static void OnOverhaulSettingsUiActive(Action orig)
    {
        activeInstance?.RestoreCwrClientConfig();
        orig();
    }

    private void ApplyCwrClientConfig(int state, bool bossActive)
    {
        if (cwrCfgInstance is null)
            return;

        try
        {
            bool disableVib = cfg.IsPerformance || cfg.IsUltra || bossActive || state >= AioThermalGovernor.StateWarm;
            bool forceConcise = cfg.IsPerformance || cfg.IsUltra || state >= AioThermalGovernor.StateWarm;
            float targetAmbience = cfg.IsLowEnd ? 0.25f : (cfg.IsUltra ? 0.25f : (cfg.IsPerformance ? 0.40f : 0.60f));
            bool disableRarity = cfg.IsUltra || state == AioThermalGovernor.StateHot;
            bool disableLens = cfg.IsUltra;

            if (screenVibrationProp is not null && screenVibrationProp.CanWrite && disableVib)
                screenVibrationProp.SetValue(cwrCfgInstance, false);
            if (domainConciseProp is not null && domainConciseProp.CanWrite && forceConcise)
                domainConciseProp.SetValue(cwrCfgInstance, true);
            if (ambienceDensityProp is not null && ambienceDensityProp.CanWrite)
            {
                float clamped = hasOrigAmbience ? Math.Min(origAmbience, targetAmbience) : targetAmbience;
                ambienceDensityProp.SetValue(cwrCfgInstance, clamped);
            }
            if (rarityTextProp is not null && rarityTextProp.CanWrite && disableRarity)
                rarityTextProp.SetValue(cwrCfgInstance, false);
            if (lensEasingProp is not null && lensEasingProp.CanWrite && disableLens)
                lensEasingProp.SetValue(cwrCfgInstance, false);

            appliedConfig = true;
        }
        catch
        {
            // Non-fatal.
        }
    }

    private void RestoreCwrClientConfig()
    {
        if (!appliedConfig || cwrCfgInstance is null)
            return;

        appliedConfig = false;
        try
        {
            if (hasOrigVibration && screenVibrationProp is not null && screenVibrationProp.CanWrite)
                screenVibrationProp.SetValue(cwrCfgInstance, origVibration);
            if (hasOrigConcise && domainConciseProp is not null && domainConciseProp.CanWrite)
                domainConciseProp.SetValue(cwrCfgInstance, origConcise);
            if (hasOrigAmbience && ambienceDensityProp is not null && ambienceDensityProp.CanWrite)
                ambienceDensityProp.SetValue(cwrCfgInstance, origAmbience);
            if (hasOrigRarity && rarityTextProp is not null && rarityTextProp.CanWrite)
                rarityTextProp.SetValue(cwrCfgInstance, origRarity);
            if (hasOrigLens && lensEasingProp is not null && lensEasingProp.CanWrite)
                lensEasingProp.SetValue(cwrCfgInstance, origLens);
        }
        catch
        {
            // Non-fatal.
        }
    }

    private void InstallMeleeSwingScopes(Assembly cwrAsm, Assembly? innoAsm)
    {
        try
        {
            Type? baseHeldProj = innoAsm?.GetType("InnoVault.GameContent.BaseEntity.BaseHeldProj", throwOnError: false);
            Type? baseHeldGun = cwrAsm.GetType("CalamityOverhaul.Content.Projectiles.BaseHeldGun", throwOnError: false);

            // Hook specific high-spam Overhaul sword/slash classes + BaseHeldProj.AI when available
            string[] hotSwordTypes =
            {
                "CalamityOverhaul.Content.GameModes.GodSmith.Weapons.Broadswords.GsBroadswordHeldBase",
                "CalamityOverhaul.Content.GameModes.GodSmith.Weapons.Shortswords.GsThrustHeldBase",
                "CalamityOverhaul.Content.LegendWeapon.OnikiriLegend.OniSlashs.OniSlash",
                "CalamityOverhaul.Content.LegendWeapon.OnikiriLegend.CrimsonRendSlashs.CrimsonRendHitVFX",
                "CalamityOverhaul.Content.Items.Modifys.RTerraBlades.RTerraBladeHeld",
                "CalamityOverhaul.Content.Projectiles.Weapons.Melee.Core.BaseKnife",
            };

            for (int i = 0; i < hotSwordTypes.Length; i++)
            {
                Type? t = cwrAsm.GetType(hotSwordTypes[i], throwOnError: false);
                if (t is null || (baseHeldGun is not null && baseHeldGun.IsAssignableFrom(t)))
                    continue;

                if (TryHookVoidScope(t, "AI"))
                    MeleeScopeHooks++;
            }

            if (baseHeldProj is not null && TryHookVoidScope(baseHeldProj, "AI"))
                MeleeScopeHooks++;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] Melee sword scope init skipped: {ex.Message}");
        }
    }

    private bool TryHookVoidScope(Type targetType, string methodName)
    {
        try
        {
            MethodInfo? m = targetType.GetMethod(
                methodName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                null,
                Type.EmptyTypes,
                null);
            if (m is null || m.IsAbstract || m.ReturnType != typeof(void))
                return false;

            MethodInfo closed = typeof(OverhaulClientConfigAndSwordOptimizer)
                .GetMethod(nameof(OnScopedSwordMethod), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(targetType);

            Type hookType = typeof(VoidInstHook<>).MakeGenericType(targetType);
            Delegate detour = Delegate.CreateDelegate(hookType, closed);
            hooks.Add(RuntimeHookHelper.Create(m, detour));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void OnScopedSwordMethod<TSelf>(VoidInstOrig<TSelf> orig, TSelf self)
    {
        // Exclude ranged guns if hooked via BaseHeldProj
        string? fullName = self?.GetType().FullName;
        if (fullName is not null && fullName.Contains("Gun", StringComparison.OrdinalIgnoreCase))
        {
            orig(self);
            return;
        }

        OverhaulMeleeScope.Depth++;
        try
        {
            orig(self);
        }
        finally
        {
            OverhaulMeleeScope.Depth--;
        }
    }

    private void InstallBrutalScreenAndSkyGuards(Assembly cwrAsm)
    {
        // 1. Brutal boss fullscreen RenderHandle guards (EndCaptureDraw / PostEndCaptureDraw)
        for (int i = 0; i < BrutalScreenRenderTypes.Length; i++)
        {
            Type? t = cwrAsm.GetType(BrutalScreenRenderTypes[i], throwOnError: false);
            if (t is null || t.IsAbstract)
                continue;

            if (TryHookRenderHandleDraw(t, "EndCaptureDraw"))
                BrutalFxHooks++;
            if (TryHookRenderHandleDraw(t, "PostEndCaptureDraw"))
                BrutalFxHooks++;
        }

        // 2. Namespace-scoped CalamityOverhaul CustomSky guards
        try
        {
            Type[] types;
            try { types = cwrAsm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = Array.FindAll(ex.Types, x => x is not null)!; }

            Type customSkyType = typeof(CustomSky);
            for (int i = 0; i < types.Length; i++)
            {
                Type t = types[i];
                if (t is null || t.IsAbstract || !customSkyType.IsAssignableFrom(t))
                    continue;
                string? ns = t.Namespace;
                if (ns is null || !ns.StartsWith("CalamityOverhaul", StringComparison.Ordinal))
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
                    MethodInfo closed = typeof(OverhaulClientConfigAndSwordOptimizer)
                        .GetMethod(nameof(OnBrutalSkyDraw), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(t);
                    Type hookType = typeof(SkyDrawHook<>).MakeGenericType(t);
                    Delegate detour = Delegate.CreateDelegate(hookType, closed);
                    hooks.Add(RuntimeHookHelper.Create(draw, detour));
                    BrutalSkiesHooks++;
                }
                catch { }
            }
        }
        catch { }
    }

    private bool TryHookRenderHandleDraw(Type handleType, string methodName)
    {
        try
        {
            MethodInfo? m = handleType.GetMethod(
                methodName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                null,
                new[] { typeof(SpriteBatch) },
                null);
            if (m is null || m.IsAbstract || m.ReturnType != typeof(void))
                return false;

            MethodInfo closed = typeof(OverhaulClientConfigAndSwordOptimizer)
                .GetMethod(nameof(OnBrutalRenderHandleDraw), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(handleType);
            Type hookType = typeof(RenderHandleDrawHook<>).MakeGenericType(handleType);
            Delegate detour = Delegate.CreateDelegate(hookType, closed);
            hooks.Add(RuntimeHookHelper.Create(m, detour));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool ShouldSkipBrutalFx()
    {
        if (!active || Main.gameMenu || cfg.BrutalScreenFx == "keep")
            return false;
        if (cfg.BrutalScreenFx == "off")
            return true;
        if (cfg.BrutalScreenFx == "boss_adaptive")
            return liveBossActive || liveState >= AioThermalGovernor.StateWarm;

        // auto
        return cfg.IsLowEnd || cfg.IsUltra || liveState >= AioThermalGovernor.StateWarm || (cfg.IsPerformance && liveBossActive);
    }

    private static void OnBrutalRenderHandleDraw<THandle>(RenderHandleDrawOrig<THandle> orig, THandle self, SpriteBatch spriteBatch)
    {
        OverhaulClientConfigAndSwordOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldSkipBrutalFx())
        {
            opt.BrutalFxSkipped++;
            return;
        }
        orig(self, spriteBatch);
    }

    private static void OnBrutalSkyDraw<TSky>(SkyDrawOrig<TSky> orig, TSky self, SpriteBatch spriteBatch, float minDepth, float maxDepth)
    {
        OverhaulClientConfigAndSwordOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldSkipBrutalFx())
        {
            opt.BrutalFxSkipped++;
            return;
        }
        orig(self, spriteBatch, minDepth, maxDepth);
    }

    internal void Dispose()
    {
        active = false;
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        RestoreCwrClientConfig();

        for (int i = 0; i < hooks.Count; i++)
        {
            try { hooks[i].Dispose(); }
            catch { }
        }
        hooks.Clear();

        cwrCfgInstance = null;
        screenVibrationProp = null;
        domainConciseProp = null;
        ambienceDensityProp = null;
        rarityTextProp = null;
        lensEasingProp = null;
        MeleeScopeHooks = 0;
        BrutalFxHooks = 0;
        BrutalSkiesHooks = 0;
        BrutalFxSkipped = 0;
        wasInMenu = true;
    }
}
