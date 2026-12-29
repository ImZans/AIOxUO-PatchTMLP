#nullable enable
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;

using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Overhaul;

/// <summary>
/// Deep v5.0.0 GPU/CPU optimizer targeting every standalone RenderTarget pipeline and custom
/// particle pool discovered across CalamityOverhaul (7,353 files):
/// 1. RenderQualitySafety.ScreenTargetUnavailable() master switch: routes 24 full-screen RT
///    pipelines (Onikiri Domain/Omokage/Dismember, 5x Kikasa, SHPC Cyberspace, Halibut Reset,
///    Sandevistan, HackTime, Longinus, Kiame, OldNet) through author-built zero-RT fallbacks
///    and eliminates 22 per-frame GetRenderTargets() array allocations.
/// 2. Weapon full-screen impact/bloom RT guards: OnikiriImpactRender (9x RT/swing!),
///    SakuraBloomRenderer (3x 64-bit HdrBlendable RT), SakuraFinaleBlurRender,
///    HeartcarverImpactRender (2x RT/hit), OniMacheteGripRender (2x RT/hit),
///    WarpEffectRender (3x RT/frame), and PrimeScreenEffectRender.
/// 3. Onikiri SakuraParticleWorld.EmitBurst 3D petal scaler (zero-boxing readonly record struct).
/// 4. KikasaLakeHighlight.CaptureMask guard (DrawNPCsOverTiles RT) plus Kikasa/Onikiri standalone
///    domain decoration pool throttlers (KikasaInkFX, KikasaDomainDeco, OniDomainDeco).
/// 5. BrutalMobs AmbientFogDraw guard during boss fights, HOT state, or ultra preset.
/// </summary>
internal sealed class WeaponAndScreenRtOptimizer
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static class SettingsAccessor<TSettings>
    {
        internal static readonly Func<TSettings, int>? GetFine;
        internal static readonly Func<TSettings, int>? GetSimple;
        internal static readonly Func<TSettings, int, int, TSettings>? WithCounts;

        static SettingsAccessor()
        {
            Type t = typeof(TSettings);
            PropertyInfo? fineProp = t.GetProperty("FineCount", AnyFlags);
            PropertyInfo? simpleProp = t.GetProperty("SimpleCount", AnyFlags);

            if (fineProp is not null && fineProp.CanRead && fineProp.PropertyType == typeof(int))
            {
                ParameterExpression p = Expression.Parameter(t, "s");
                GetFine = Expression.Lambda<Func<TSettings, int>>(Expression.Property(p, fineProp), p).Compile();
            }

            if (simpleProp is not null && simpleProp.CanRead && simpleProp.PropertyType == typeof(int))
            {
                ParameterExpression p = Expression.Parameter(t, "s");
                GetSimple = Expression.Lambda<Func<TSettings, int>>(Expression.Property(p, simpleProp), p).Compile();
            }

            if (fineProp?.SetMethod is not null && simpleProp?.SetMethod is not null &&
                fineProp.PropertyType == typeof(int) && simpleProp.PropertyType == typeof(int))
            {
                try
                {
                    ParameterExpression sParam = Expression.Parameter(t, "s");
                    ParameterExpression fineParam = Expression.Parameter(typeof(int), "f");
                    ParameterExpression simpleParam = Expression.Parameter(typeof(int), "sm");
                    ParameterExpression copyVar = Expression.Variable(t, "copy");

                    BlockExpression body = Expression.Block(
                        new[] { copyVar },
                        Expression.Assign(copyVar, sParam),
                        Expression.Call(copyVar, fineProp.SetMethod, fineParam),
                        Expression.Call(copyVar, simpleProp.SetMethod, simpleParam),
                        copyVar);

                    WithCounts = Expression.Lambda<Func<TSettings, int, int, TSettings>>(
                        body, sParam, fineParam, simpleParam).Compile();
                }
                catch
                {
                    WithCounts = null;
                }
            }
        }
    }

    private delegate bool BoolOrig();
    private delegate bool BoolHook(BoolOrig orig);
    private delegate void PrepareBloomOrig<TRenderer, TWorld>(TRenderer renderer, TWorld world, Vector2 camera, int width, int height);
    private delegate void PrepareBloomHook<TRenderer, TWorld>(PrepareBloomOrig<TRenderer, TWorld> orig, TRenderer renderer, TWorld world, Vector2 camera, int width, int height);
    private delegate int EmitBurstOrig<TWorld, TSettings>(TWorld world, Vector2 origin, Vector2 direction, TSettings settings);
    private delegate int EmitBurstHook<TWorld, TSettings>(EmitBurstOrig<TWorld, TSettings> orig, TWorld world, Vector2 origin, Vector2 direction, TSettings settings);
    private delegate void EndCaptureOrig<TRender>(TRender self, SpriteBatch spriteBatch, GraphicsDevice graphicsDevice, RenderTarget2D screenSwap);
    private delegate void EndCaptureHook<TRender>(EndCaptureOrig<TRender> orig, TRender self, SpriteBatch spriteBatch, GraphicsDevice graphicsDevice, RenderTarget2D screenSwap);
    private delegate void InSpecOrig<TSpec>(in TSpec spec);
    private delegate void InSpecHook<TSpec>(InSpecOrig<TSpec> orig, in TSpec spec);

    private static WeaponAndScreenRtOptimizer? activeInstance;

    private readonly List<IDisposable> hooks = new();
    private Func<object, int>? getSakuraCount;
    private Action? clearCrimsonImpact;
    private Action<int>? setHeartcarverAge;
    private Action? updatePrimeEffects;
    private Action<bool>? setKikasaMaskValid;

    // Live control state updated from main thread
    private volatile bool active;
    private string bloomMode = "off";
    private int basePetalScalePct = 40;
    private string weaponScreenFxMode = "off";
    private string mobileScreenSafe = "adaptive";
    private string preset = "balanced";
    private float cullMarginPx = 220f;
    private int thermalState;
    private bool bossActive;

    private int petalCredit;
    private int kikasaInkCredit;

    internal bool ScreenSafeHooked { get; private set; }
    internal bool SakuraBloomHooked { get; private set; }
    internal bool SakuraEmitHooked { get; private set; }
    internal int WeaponImpactHooks { get; private set; }
    internal bool WarpHooked { get; private set; }
    internal bool KikasaMaskHooked { get; private set; }
    internal int DecoPoolHooks { get; private set; }
    internal int FogHooks { get; private set; }
    internal int HookCount => hooks.Count;

    internal int ScreenSafeHits { get; private set; }
    internal int SakuraBloomSkipped { get; private set; }
    internal int SakuraPetalsBlocked { get; private set; }
    internal int ImpactRtSkipped { get; private set; }
    internal int WarpSkipped { get; private set; }
    internal int KikasaSkipped { get; private set; }
    internal int FogSkipped { get; private set; }

    internal void Install(
        Assembly? overhaulAsm,
        string onikiriBloomMode,
        int onikiriPetalScale,
        string weaponFxMode,
        string screenSafeMode,
        string activePreset,
        float marginPx)
    {
        bloomMode = onikiriBloomMode;
        basePetalScalePct = Math.Clamp(onikiriPetalScale, 10, 100);
        weaponScreenFxMode = weaponFxMode;
        mobileScreenSafe = screenSafeMode;
        preset = activePreset;
        cullMarginPx = marginPx;

        if (overhaulAsm is null)
            return;

        activeInstance = this;
        active = true;

        HookRenderQualitySafety(overhaulAsm);
        HookSakuraBloom(overhaulAsm);
        HookSakuraEmitBurst(overhaulAsm);
        HookWeaponAndScreenRenders(overhaulAsm);
        HookKikasaLakeHighlight(overhaulAsm);
        HookStandaloneDecoPools(overhaulAsm);
        HookAmbientFogDraw(overhaulAsm);
    }

    internal void UpdateState(int state, bool isBossActive, float marginPx)
    {
        thermalState = state;
        bossActive = isBossActive;
        cullMarginPx = marginPx;
    }

    // ==================== 1. RenderQualitySafety Master Switch ====================

    private void HookRenderQualitySafety(Assembly asm)
    {
        if (mobileScreenSafe == "off")
            return;

        try
        {
            Type? rqs = asm.GetType("CalamityOverhaul.Common.RenderQualitySafety", throwOnError: false);
            MethodInfo? m = rqs?.GetMethod("ScreenTargetUnavailable", AnyFlags, null, Type.EmptyTypes, null);
            if (m is null || !m.IsStatic || m.ReturnType != typeof(bool))
                return;

            hooks.Add(RuntimeHookHelper.Create(m, (BoolHook)OnScreenTargetUnavailable));
            ScreenSafeHooked = true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] RenderQualitySafety hook skipped: {ex.Message}");
        }
    }

    private static bool OnScreenTargetUnavailable(BoolOrig orig)
    {
        WeaponAndScreenRtOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldForceScreenSafe())
        {
            opt.ScreenSafeHits++;
            return true;
        }
        return orig();
    }

    internal bool ShouldForceScreenSafe()
    {
        if (!active || Main.gameMenu || Main.dedServ)
            return false;

        if (mobileScreenSafe == "always")
            return true;

        if (mobileScreenSafe == "adaptive")
            return thermalState >= AioThermalGovernor.StateWarm || bossActive || preset == "ultra";

        return false;
    }

    // ==================== 2. Onikiri Sakura 64-bit HDR Bloom & 3D Petals ====================

    private void HookSakuraBloom(Assembly asm)
    {
        if (bloomMode == "on")
            return;

        try
        {
            Type? rendererType = asm.GetType(
                "CalamityOverhaul.Content.LegendWeapon.OnikiriLegend.OnikiriRebuild.SakuraParticleRenderer",
                throwOnError: false);
            Type? worldType = asm.GetType(
                "CalamityOverhaul.Content.LegendWeapon.OnikiriLegend.OnikiriRebuild.SakuraParticleWorld",
                throwOnError: false);
            if (rendererType is null || worldType is null)
                return;

            MethodInfo? prep = rendererType.GetMethod(
                "PrepareBloom",
                AnyFlags,
                null,
                new[] { worldType, typeof(Vector2), typeof(int), typeof(int) },
                null);
            if (prep is null || prep.IsStatic || prep.ReturnType != typeof(void))
                return;

            MethodInfo closed = typeof(WeaponAndScreenRtOptimizer)
                .GetMethod(nameof(OnSakuraPrepareBloom), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(rendererType, worldType);
            Type hookType = typeof(PrepareBloomHook<,>).MakeGenericType(rendererType, worldType);
            Delegate detour = Delegate.CreateDelegate(hookType, closed);
            hooks.Add(RuntimeHookHelper.Create(prep, detour));
            SakuraBloomHooked = true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] Onikiri PrepareBloom hook skipped: {ex.Message}");
        }
    }

    private static void OnSakuraPrepareBloom<TRenderer, TWorld>(
        PrepareBloomOrig<TRenderer, TWorld> orig,
        TRenderer renderer,
        TWorld world,
        Vector2 camera,
        int width,
        int height)
        where TRenderer : class
        where TWorld : class
    {
        WeaponAndScreenRtOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldSkipSakuraBloom())
        {
            opt.SakuraBloomSkipped++;
            return;
        }
        orig(renderer, world, camera, width, height);
    }

    internal bool ShouldSkipSakuraBloom()
    {
        if (!active || Main.gameMenu || Main.dedServ)
            return false;

        if (bloomMode == "off")
            return true;

        if (bloomMode == "adaptive")
            return thermalState >= AioThermalGovernor.StateWarm || bossActive || preset == "ultra";

        return false;
    }

    private void HookSakuraEmitBurst(Assembly asm)
    {
        try
        {
            Type? worldType = asm.GetType(
                "CalamityOverhaul.Content.LegendWeapon.OnikiriLegend.OnikiriRebuild.SakuraParticleWorld",
                throwOnError: false);
            Type? settingsType = asm.GetType(
                "CalamityOverhaul.Content.LegendWeapon.OnikiriLegend.OnikiriRebuild.SakuraEmissionSettings",
                throwOnError: false);
            if (worldType is null || settingsType is null)
                return;

            PropertyInfo? countProp = worldType.GetProperty("Count", AnyFlags);
            if (countProp is not null && countProp.CanRead && countProp.PropertyType == typeof(int))
            {
                ParameterExpression p = Expression.Parameter(typeof(object), "w");
                Expression access = Expression.Property(Expression.Convert(p, worldType), countProp);
                getSakuraCount = Expression.Lambda<Func<object, int>>(access, p).Compile();
            }

            MethodInfo? emit = worldType.GetMethod(
                "EmitBurst",
                AnyFlags,
                null,
                new[] { typeof(Vector2), typeof(Vector2), settingsType },
                null);
            if (emit is null || emit.IsStatic || emit.ReturnType != typeof(int))
                return;

            MethodInfo closed = typeof(WeaponAndScreenRtOptimizer)
                .GetMethod(nameof(OnSakuraEmitBurst), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(worldType, settingsType);
            Type hookType = typeof(EmitBurstHook<,>).MakeGenericType(worldType, settingsType);
            Delegate detour = Delegate.CreateDelegate(hookType, closed);
            hooks.Add(RuntimeHookHelper.Create(emit, detour));
            SakuraEmitHooked = true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] Onikiri EmitBurst hook skipped: {ex.Message}");
        }
    }

    private static int OnSakuraEmitBurst<TWorld, TSettings>(
        EmitBurstOrig<TWorld, TSettings> orig,
        TWorld world,
        Vector2 origin,
        Vector2 direction,
        TSettings settings)
        where TWorld : class
    {
        WeaponAndScreenRtOptimizer? opt = activeInstance;
        if (opt is null || !opt.active || world is null || Main.gameMenu || Main.dedServ)
            return orig(world!, origin, direction, settings);

        int fine = SettingsAccessor<TSettings>.GetFine is not null ? Math.Max(0, SettingsAccessor<TSettings>.GetFine(settings)) : 0;
        int simple = SettingsAccessor<TSettings>.GetSimple is not null ? Math.Max(0, SettingsAccessor<TSettings>.GetSimple(settings)) : 1;
        int totalRequested = fine + simple;
        if (totalRequested <= 0)
            return 0;

        if (opt.IsOffScreen(origin, 120f))
        {
            opt.SakuraPetalsBlocked += totalRequested;
            return 0;
        }

        int cap = opt.EffectiveSakuraCap();
        int currentCount = opt.getSakuraCount is not null ? opt.getSakuraCount(world) : 0;
        if (currentCount >= cap)
        {
            opt.SakuraPetalsBlocked += totalRequested;
            return 0;
        }

        int scalePct = opt.EffectivePetalScalePercent();
        if (scalePct >= 100 && currentCount + totalRequested <= cap)
            return orig(world, origin, direction, settings);

        if (totalRequested <= 2)
        {
            opt.petalCredit += scalePct;
            if (opt.petalCredit < 100)
            {
                opt.SakuraPetalsBlocked += totalRequested;
                return 0;
            }
            opt.petalCredit -= 100;
            return orig(world, origin, direction, settings);
        }

        var withCounts = SettingsAccessor<TSettings>.WithCounts;
        if (withCounts is not null)
        {
            int scaledFine = (fine * scalePct + 50) / 100;
            if (fine > 0 && scaledFine == 0 && scalePct >= 25)
                scaledFine = 1;
            int scaledSimple = (simple * scalePct + 50) / 100;

            int remaining = cap - currentCount;
            if (scaledFine + scaledSimple > remaining)
            {
                scaledFine = Math.Min(scaledFine, remaining);
                scaledSimple = Math.Max(0, remaining - scaledFine);
            }

            int kept = scaledFine + scaledSimple;
            if (kept <= 0)
            {
                opt.SakuraPetalsBlocked += totalRequested;
                return 0;
            }

            opt.SakuraPetalsBlocked += Math.Max(0, totalRequested - kept);
            TSettings scaledSettings = withCounts(settings, scaledFine, scaledSimple);
            return orig(world, origin, direction, scaledSettings);
        }

        opt.petalCredit += scalePct;
        if (opt.petalCredit < 100)
        {
            opt.SakuraPetalsBlocked += totalRequested;
            return 0;
        }
        opt.petalCredit -= 100;
        return orig(world, origin, direction, settings);
    }

    private int EffectiveSakuraCap()
    {
        int baseCap = preset switch
        {
            "ultra" => 56,
            "quality" => 220,
            _ => 120,
        };

        int cap = thermalState switch
        {
            AioThermalGovernor.StateHot => (baseCap * 35) / 100,
            AioThermalGovernor.StateWarm => (baseCap * 65) / 100,
            _ => baseCap,
        };

        return Math.Max(16, cap);
    }

    private int EffectivePetalScalePercent()
    {
        int pct = basePetalScalePct;
        if (thermalState == AioThermalGovernor.StateHot)
            pct = (pct * 45) / 100;
        else if (thermalState == AioThermalGovernor.StateWarm)
            pct = (pct * 70) / 100;
        else if (bossActive && preset != "quality")
            pct = (pct * 80) / 100;

        return Math.Clamp(pct, 10, 100);
    }

    // ==================== 3. Weapon & Screen Full-RT EndCaptureDraw Guards ====================

    private void HookWeaponAndScreenRenders(Assembly asm)
    {
        // 3a. OnikiriImpactRender (CrimsonImpactFX.cs — up to 9x full-screen SetRenderTarget per swing!)
        if (weaponScreenFxMode != "on")
        {
            Type? fxState = asm.GetType("CalamityOverhaul.Content.LegendWeapon.OnikiriLegend.CrimsonRendSlashs.CrimsonImpactFX", throwOnError: false);
            MethodInfo? clearM = fxState?.GetMethod("Clear", AnyFlags, null, Type.EmptyTypes, null);
            if (clearM is not null && clearM.IsStatic && clearM.ReturnType == typeof(void))
                clearCrimsonImpact = (Action)Delegate.CreateDelegate(typeof(Action), clearM);

            if (HookEndCaptureMethod(
                asm,
                "CalamityOverhaul.Content.LegendWeapon.OnikiriLegend.CrimsonRendSlashs.OnikiriImpactRender",
                nameof(OnOnikiriImpactEndCapture)))
            {
                WeaponImpactHooks++;
            }

            // 3b. SakuraFinaleBlurRender
            if (HookEndCaptureMethod(
                asm,
                "CalamityOverhaul.Content.LegendWeapon.OnikiriLegend.OnikiriRebuild.SakuraFinaleBlurRender",
                nameof(OnGenericWeaponFxEndCapture)))
            {
                WeaponImpactHooks++;
            }

            // 3c. HeartcarverImpactRender (2x full-screen RT per hit)
            Type? heartType = asm.GetType("CalamityOverhaul.Content.Items.Melee.HeartcarverImpactRender", throwOnError: false);
            if (heartType is not null)
            {
                FieldInfo? ageField = heartType.GetField("impactAge", AnyFlags);
                if (ageField is not null && ageField.IsStatic && ageField.FieldType == typeof(int))
                {
                    ParameterExpression v = Expression.Parameter(typeof(int), "v");
                    setHeartcarverAge = Expression.Lambda<Action<int>>(Expression.Assign(Expression.Field(null, ageField), v), v).Compile();
                }

                if (HookEndCaptureType(heartType, nameof(OnHeartcarverEndCapture)))
                    WeaponImpactHooks++;
            }

            // 3d. OniMacheteGripRender (2x full-screen RT per hit)
            if (HookEndCaptureMethod(
                asm,
                "CalamityOverhaul.Content.Items.Melee.OniMacheteGripRender",
                nameof(OnGenericWeaponFxEndCapture)))
            {
                WeaponImpactHooks++;
            }
        }

        // 3e. WarpEffectRender (3x full-screen RT per frame)
        if (HookEndCaptureMethod(
            asm,
            "CalamityOverhaul.Content.Renders.WarpEffectRender",
            nameof(OnWarpEndCapture)))
        {
            WarpHooked = true;
        }

        // 3f. PrimeScreenEffectRender (2-6x full-screen RT during Skeletron Prime)
        Type? primeEffects = asm.GetType("CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalSkeletronPrime.Core.PrimeScreenEffects", throwOnError: false);
        MethodInfo? primeUpd = primeEffects?.GetMethod("Update", AnyFlags, null, Type.EmptyTypes, null);
        if (primeUpd is not null && primeUpd.IsStatic && primeUpd.ReturnType == typeof(void))
            updatePrimeEffects = (Action)Delegate.CreateDelegate(typeof(Action), primeUpd);

        if (HookEndCaptureMethod(
            asm,
            "CalamityOverhaul.Content.Renders.PrimeScreenEffectRender",
            nameof(OnPrimeEndCapture)))
        {
            WeaponImpactHooks++;
        }
    }

    private bool HookEndCaptureMethod(Assembly asm, string fullTypeName, string handlerName)
    {
        Type? t = asm.GetType(fullTypeName, throwOnError: false);
        return t is not null && HookEndCaptureType(t, handlerName);
    }

    private bool HookEndCaptureType(Type renderType, string handlerName)
    {
        try
        {
            MethodInfo? m = renderType.GetMethod(
                "EndCaptureDraw",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                null,
                new[] { typeof(SpriteBatch), typeof(GraphicsDevice), typeof(RenderTarget2D) },
                null);
            if (m is null || m.ReturnType != typeof(void))
                return false;

            MethodInfo closed = typeof(WeaponAndScreenRtOptimizer)
                .GetMethod(handlerName, BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(renderType);
            Type hookType = typeof(EndCaptureHook<>).MakeGenericType(renderType);
            Delegate detour = Delegate.CreateDelegate(hookType, closed);
            hooks.Add(RuntimeHookHelper.Create(m, detour));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] {renderType.Name}.EndCaptureDraw hook skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnOnikiriImpactEndCapture<TRender>(
        EndCaptureOrig<TRender> orig, TRender self, SpriteBatch sb, GraphicsDevice gd, RenderTarget2D screenSwap)
        where TRender : class
    {
        WeaponAndScreenRtOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldSkipWeaponScreenFx())
        {
            opt.clearCrimsonImpact?.Invoke();
            opt.ImpactRtSkipped++;
            return;
        }
        orig(self, sb, gd, screenSwap);
    }

    private static void OnHeartcarverEndCapture<TRender>(
        EndCaptureOrig<TRender> orig, TRender self, SpriteBatch sb, GraphicsDevice gd, RenderTarget2D screenSwap)
        where TRender : class
    {
        WeaponAndScreenRtOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldSkipWeaponScreenFx())
        {
            opt.setHeartcarverAge?.Invoke(10);
            opt.ImpactRtSkipped++;
            return;
        }
        orig(self, sb, gd, screenSwap);
    }

    private static void OnGenericWeaponFxEndCapture<TRender>(
        EndCaptureOrig<TRender> orig, TRender self, SpriteBatch sb, GraphicsDevice gd, RenderTarget2D screenSwap)
        where TRender : class
    {
        WeaponAndScreenRtOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldSkipWeaponScreenFx())
        {
            opt.ImpactRtSkipped++;
            return;
        }
        orig(self, sb, gd, screenSwap);
    }

    private static void OnWarpEndCapture<TRender>(
        EndCaptureOrig<TRender> orig, TRender self, SpriteBatch sb, GraphicsDevice gd, RenderTarget2D screenSwap)
        where TRender : class
    {
        WeaponAndScreenRtOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldSkipHeavyScreenRt())
        {
            opt.WarpSkipped++;
            return;
        }
        orig(self, sb, gd, screenSwap);
    }

    private static void OnPrimeEndCapture<TRender>(
        EndCaptureOrig<TRender> orig, TRender self, SpriteBatch sb, GraphicsDevice gd, RenderTarget2D screenSwap)
        where TRender : class
    {
        WeaponAndScreenRtOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldSkipHeavyScreenRt())
        {
            opt.updatePrimeEffects?.Invoke();
            opt.ImpactRtSkipped++;
            return;
        }
        orig(self, sb, gd, screenSwap);
    }

    internal bool ShouldSkipWeaponScreenFx()
    {
        if (!active || Main.gameMenu || Main.dedServ)
            return false;

        if (weaponScreenFxMode == "off")
            return true;

        if (weaponScreenFxMode == "adaptive")
            return thermalState >= AioThermalGovernor.StateWarm || bossActive || preset == "ultra";

        return false;
    }

    internal bool ShouldSkipHeavyScreenRt()
    {
        if (!active || Main.gameMenu || Main.dedServ)
            return false;

        return thermalState >= AioThermalGovernor.StateWarm || bossActive || preset == "ultra";
    }

    // ==================== 4. KikasaLakeHighlight.CaptureMask (DrawNPCsOverTiles RT) ====================

    private void HookKikasaLakeHighlight(Assembly asm)
    {
        try
        {
            Type? hlType = asm.GetType(
                "CalamityOverhaul.Content.LegendWeapon.KikasaLegend.KikasaDomains.KikasaLakeHighlight",
                throwOnError: false);
            if (hlType is null)
                return;

            FieldInfo? validField = hlType.GetField("maskValid", AnyFlags);
            if (validField is not null && validField.IsStatic && validField.FieldType == typeof(bool))
            {
                ParameterExpression v = Expression.Parameter(typeof(bool), "v");
                setKikasaMaskValid = Expression.Lambda<Action<bool>>(Expression.Assign(Expression.Field(null, validField), v), v).Compile();
            }

            MethodInfo[] methods = hlType.GetMethods(AnyFlags);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (!m.IsStatic || m.Name != "CaptureMask" || m.ReturnType != typeof(void))
                    continue;

                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 3 &&
                    ps[0].ParameterType == typeof(SpriteBatch) &&
                    ps[1].ParameterType == typeof(GraphicsDevice) &&
                    !ps[2].ParameterType.IsValueType)
                {
                    Type kdpType = ps[2].ParameterType;
                    MethodInfo closed = typeof(WeaponAndScreenRtOptimizer)
                        .GetMethod(nameof(OnKikasaCaptureMask), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(kdpType);
                    Type origType = typeof(Action<,,>).MakeGenericType(typeof(SpriteBatch), typeof(GraphicsDevice), kdpType);
                    Type hookType = typeof(Action<,,,>).MakeGenericType(origType, typeof(SpriteBatch), typeof(GraphicsDevice), kdpType);
                    Delegate detour = Delegate.CreateDelegate(hookType, closed);
                    hooks.Add(RuntimeHookHelper.Create(m, detour));
                    KikasaMaskHooked = true;
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] KikasaLakeHighlight hook skipped: {ex.Message}");
        }
    }

    private static void OnKikasaCaptureMask<TKdp>(
        Action<SpriteBatch, GraphicsDevice, TKdp> orig,
        SpriteBatch sb,
        GraphicsDevice gd,
        TKdp kdp)
        where TKdp : class
    {
        WeaponAndScreenRtOptimizer? opt = activeInstance;
        if (opt is not null && (opt.ShouldForceScreenSafe() || opt.ShouldSkipHeavyScreenRt()))
        {
            opt.setKikasaMaskValid?.Invoke(false);
            opt.KikasaSkipped++;
            return;
        }
        orig(sb, gd, kdp);
    }

    // ==================== 5. Standalone Domain Particle Pool Throttlers ====================

    private void HookStandaloneDecoPools(Assembly asm)
    {
        // KikasaInkFX.AddGroundSplat(Vector2, Vector2, float) & AddNpcSplat(NPC, Vector2, Vector2, float)
        try
        {
            Type? inkType = asm.GetType("CalamityOverhaul.Content.LegendWeapon.KikasaLegend.KikasaRains.KikasaInkFX", throwOnError: false);
            if (inkType is not null)
            {
                MethodInfo? addGround = inkType.GetMethod(
                    "AddGroundSplat", AnyFlags, null, new[] { typeof(Vector2), typeof(Vector2), typeof(float) }, null);
                if (addGround is not null && addGround.IsStatic && addGround.ReturnType == typeof(void))
                {
                    hooks.Add(RuntimeHookHelper.Create(addGround,
                        (Action<Action<Vector2, Vector2, float>, Vector2, Vector2, float>)OnKikasaGroundSplat));
                    DecoPoolHooks++;
                }

                MethodInfo? addNpc = inkType.GetMethod(
                    "AddNpcSplat", AnyFlags, null, new[] { typeof(NPC), typeof(Vector2), typeof(Vector2), typeof(float) }, null);
                if (addNpc is not null && addNpc.IsStatic && addNpc.ReturnType == typeof(void))
                {
                    hooks.Add(RuntimeHookHelper.Create(addNpc,
                        (Action<Action<NPC, Vector2, Vector2, float>, NPC, Vector2, Vector2, float>)OnKikasaNpcSplat));
                    DecoPoolHooks++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] KikasaInkFX hook skipped: {ex.Message}");
        }

        // KikasaDomainDeco.SplashAt(Vector2, int) & BloodBurst(Vector2, int, float)
        try
        {
            Type? kDeco = asm.GetType("CalamityOverhaul.Content.LegendWeapon.KikasaLegend.KikasaDomains.KikasaDomainDeco", throwOnError: false);
            if (kDeco is not null)
            {
                MethodInfo? splash = kDeco.GetMethod("SplashAt", AnyFlags, null, new[] { typeof(Vector2), typeof(int) }, null);
                if (splash is not null && splash.IsStatic && splash.ReturnType == typeof(void))
                {
                    hooks.Add(RuntimeHookHelper.Create(splash,
                        (Action<Action<Vector2, int>, Vector2, int>)OnDecoCountSpawn));
                    DecoPoolHooks++;
                }

                MethodInfo? burst = kDeco.GetMethod("BloodBurst", AnyFlags, null, new[] { typeof(Vector2), typeof(int), typeof(float) }, null);
                if (burst is not null && burst.IsStatic && burst.ReturnType == typeof(void))
                {
                    hooks.Add(RuntimeHookHelper.Create(burst,
                        (Action<Action<Vector2, int, float>, Vector2, int, float>)OnKikasaBloodBurst));
                    DecoPoolHooks++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] KikasaDomainDeco hook skipped: {ex.Message}");
        }

        // OniDomainDeco.SpawnEyeConverge(Vector2, int) & SpawnEyeScatter(Vector2, int)
        try
        {
            Type? oDeco = asm.GetType("CalamityOverhaul.Content.LegendWeapon.OnikiriLegend.OniDomains.OniDomainDeco", throwOnError: false);
            if (oDeco is not null)
            {
                MethodInfo? conv = oDeco.GetMethod("SpawnEyeConverge", AnyFlags, null, new[] { typeof(Vector2), typeof(int) }, null);
                if (conv is not null && conv.IsStatic && conv.ReturnType == typeof(void))
                {
                    hooks.Add(RuntimeHookHelper.Create(conv,
                        (Action<Action<Vector2, int>, Vector2, int>)OnDecoCountSpawn));
                    DecoPoolHooks++;
                }

                MethodInfo? scat = oDeco.GetMethod("SpawnEyeScatter", AnyFlags, null, new[] { typeof(Vector2), typeof(int) }, null);
                if (scat is not null && scat.IsStatic && scat.ReturnType == typeof(void))
                {
                    hooks.Add(RuntimeHookHelper.Create(scat,
                        (Action<Action<Vector2, int>, Vector2, int>)OnDecoCountSpawn));
                    DecoPoolHooks++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] OniDomainDeco hook skipped: {ex.Message}");
        }
    }

    private static void OnKikasaGroundSplat(Action<Vector2, Vector2, float> orig, Vector2 pos, Vector2 vel, float size)
    {
        WeaponAndScreenRtOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldBlockDecoSplat(pos))
            return;
        orig(pos, vel, size);
    }

    private static void OnKikasaNpcSplat(Action<NPC, Vector2, Vector2, float> orig, NPC npc, Vector2 pos, Vector2 vel, float size)
    {
        WeaponAndScreenRtOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldBlockDecoSplat(pos))
            return;
        orig(npc, pos, vel, size);
    }

    private bool ShouldBlockDecoSplat(Vector2 pos)
    {
        if (!active || Main.gameMenu || Main.dedServ)
            return false;

        if (IsOffScreen(pos, 120f))
        {
            KikasaSkipped++;
            return true;
        }

        int keepPct = thermalState switch
        {
            AioThermalGovernor.StateHot => 25,
            AioThermalGovernor.StateWarm => 50,
            _ => preset == "ultra" ? 45 : 100,
        };

        if (keepPct < 100)
        {
            kikasaInkCredit += keepPct;
            if (kikasaInkCredit < 100)
            {
                KikasaSkipped++;
                return true;
            }
            kikasaInkCredit -= 100;
        }

        return false;
    }

    private static void OnDecoCountSpawn(Action<Vector2, int> orig, Vector2 pos, int count)
    {
        WeaponAndScreenRtOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu && !Main.dedServ)
        {
            if (opt.IsOffScreen(pos, 120f))
            {
                opt.KikasaSkipped += Math.Max(1, count);
                return;
            }
            int scaled = opt.ScaleDecoCount(count);
            if (scaled <= 0)
            {
                opt.KikasaSkipped += Math.Max(1, count);
                return;
            }
            opt.KikasaSkipped += Math.Max(0, count - scaled);
            orig(pos, scaled);
            return;
        }
        orig(pos, count);
    }

    private static void OnKikasaBloodBurst(Action<Vector2, int, float> orig, Vector2 pos, int count, float power)
    {
        WeaponAndScreenRtOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu && !Main.dedServ)
        {
            if (opt.IsOffScreen(pos, 120f))
            {
                opt.KikasaSkipped += Math.Max(1, count);
                return;
            }
            int scaled = opt.ScaleDecoCount(count);
            if (scaled <= 0)
            {
                opt.KikasaSkipped += Math.Max(1, count);
                return;
            }
            opt.KikasaSkipped += Math.Max(0, count - scaled);
            orig(pos, scaled, power);
            return;
        }
        orig(pos, count, power);
    }

    private int ScaleDecoCount(int count)
    {
        if (count <= 0)
            return 0;

        int pct = thermalState switch
        {
            AioThermalGovernor.StateHot => 30,
            AioThermalGovernor.StateWarm => 50,
            _ => preset == "ultra" ? 50 : (bossActive ? 75 : 100),
        };

        if (pct >= 100)
            return count;

        int scaled = (count * pct + 50) / 100;
        return thermalState == AioThermalGovernor.StateHot ? scaled : Math.Max(1, scaled);
    }

    // ==================== 6. BrutalMobs AmbientFogDraw Guard (in WallSpec / in PoolSpec) ====================

    private void HookAmbientFogDraw(Assembly asm)
    {
        try
        {
            Type? fogType = asm.GetType(
                "CalamityOverhaul.Content.GameModes.BrutalMobs.Ambience.AmbientFogDraw",
                throwOnError: false);
            if (fogType is null)
                return;

            MethodInfo[] methods = fogType.GetMethods(AnyFlags);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (!m.IsStatic || m.ReturnType != typeof(void))
                    continue;

                if (m.Name != "DrawWallInEntityBatch" &&
                    m.Name != "DrawPoolInEntityBatch" &&
                    m.Name != "DrawWallDirect" &&
                    m.Name != "DrawPoolDirect")
                {
                    continue;
                }

                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length != 1 || !ps[0].ParameterType.IsByRef)
                    continue;

                Type? specType = ps[0].ParameterType.GetElementType();
                if (specType is null)
                    continue;

                MethodInfo closed = typeof(WeaponAndScreenRtOptimizer)
                    .GetMethod(nameof(OnAmbientFogDraw), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(specType);
                Type hookType = typeof(InSpecHook<>).MakeGenericType(specType);
                Delegate detour = Delegate.CreateDelegate(hookType, closed);
                hooks.Add(RuntimeHookHelper.Create(m, detour));
                FogHooks++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] AmbientFogDraw hook skipped: {ex.Message}");
        }
    }

    private static void OnAmbientFogDraw<TSpec>(InSpecOrig<TSpec> orig, in TSpec spec)
    {
        WeaponAndScreenRtOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldSkipAmbientFog())
        {
            opt.FogSkipped++;
            return;
        }
        orig(in spec);
    }

    internal bool ShouldSkipAmbientFog()
    {
        if (!active || Main.gameMenu || Main.dedServ)
            return false;

        return bossActive || thermalState == AioThermalGovernor.StateHot || preset == "ultra";
    }

    private bool IsOffScreen(Vector2 pos, float extraMargin)
    {
        float margin = cullMarginPx + extraMargin;
        return pos.X < Main.screenPosition.X - margin ||
               pos.X > Main.screenPosition.X + Main.screenWidth + margin ||
               pos.Y < Main.screenPosition.Y - margin ||
               pos.Y > Main.screenPosition.Y + Main.screenHeight + margin;
    }

    internal void Dispose()
    {
        active = false;
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        for (int i = 0; i < hooks.Count; i++)
        {
            try { hooks[i].Dispose(); }
            catch (Exception ex) { Console.WriteLine($"[D8300-AIO:overhaul] Weapon/RT hook dispose warning: {ex.Message}"); }
        }
        hooks.Clear();

        getSakuraCount = null;
        clearCrimsonImpact = null;
        setHeartcarverAge = null;
        updatePrimeEffects = null;
        setKikasaMaskValid = null;

        ScreenSafeHooked = false;
        SakuraBloomHooked = false;
        SakuraEmitHooked = false;
        WeaponImpactHooks = 0;
        WarpHooked = false;
        KikasaMaskHooked = false;
        DecoPoolHooks = 0;
        FogHooks = 0;
    }
}
