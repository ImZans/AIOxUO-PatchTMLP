#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.GameContent.Ambience;
using Terraria.Graphics.Effects;
using Terraria.ModLoader;

namespace Dimensity8300AIO.Core;

/// <summary>
/// Global UO v5.1.1.0 BackgroundParallaxOptimizer:
/// Lightens or skips surface parallax layers during boss fights and thermal stress with
/// ZERO overlap with MobilePerfSuite's background patches and ZERO coordinate glitches:
/// - NEVER touches Main.DrawSurfaceBG, Main.RenderBackground, Main.DrawBackground,
///   Main.DrawUnderworldBackground, Main.DrawBackgroundBlackFill, OR BackMountainsStep1/Step2
///   (UO v5.1.0.3 fix: Step1/Step2 compute bgTopY, bgStartX, bgLoops, bgParallax, and
///   ColorOfSurfaceBackgroundsModified, so skipping only DrawBackMountainsLayer + DrawFarTexture
///   eliminates 100% of far-layer overdraw with zero glitches).
/// - Hooks 16 safe inner parallax helpers, preserves SkyManager.DrawToDepth(spriteBatch, 1f)
///   on vanilla biome surface skips, and consumes TargetedThrottleEngine parallax deltas.
/// </summary>
internal sealed class BackgroundParallaxOptimizer
{
    private delegate void OrigBackMountainsInt(Main self, int bgStyle);
    private delegate void HookBackMountainsInt(OrigBackMountainsInt orig, Main self, int bgStyle);

    private delegate void OrigBiomeSurfaceLayer(Main self, double bgTopY, float pushBGTopHack, int pushBGTopHack2, int[] textureSlotsToDraw);
    private delegate void HookBiomeSurfaceLayer(OrigBiomeSurfaceLayer orig, Main self, double bgTopY, float pushBGTopHack, int pushBGTopHack2, int[] textureSlotsToDraw);

    private delegate void OrigGoodEvilDesert(Main self, double bgTopY, float pushBGTopHack, int pushBGTopHack2);
    private delegate void HookGoodEvilDesert(OrigGoodEvilDesert orig, Main self, double bgTopY, float pushBGTopHack, int pushBGTopHack2);

    private delegate void OrigStaticVoid();
    private delegate void HookStaticVoid(OrigStaticVoid orig);

    private delegate void OrigSurfaceLoaderVoid(SurfaceBackgroundStylesLoader self);
    private delegate void HookSurfaceLoaderVoid(OrigSurfaceLoaderVoid orig, SurfaceBackgroundStylesLoader self);

    private delegate void OrigSurfaceLoaderInt(SurfaceBackgroundStylesLoader self, int style);
    private delegate void HookSurfaceLoaderInt(OrigSurfaceLoaderInt orig, SurfaceBackgroundStylesLoader self, int style);

    private delegate void OrigAmbienceUpdate(AmbienceServer self);
    private delegate void HookAmbienceUpdate(OrigAmbienceUpdate orig, AmbienceServer self);

    private const int ParallaxVanilla = 0;
    private const int ParallaxNoFar = 1;
    private const int ParallaxNoSurface = 2;
    private const int ParallaxMinimal = 3;

    private static readonly string[] VanillaBiomeLayerMethods =
    {
        "DrawSurfaceBG_Forest",
        "DrawSurfaceBG_Crimson",
        "DrawSurfaceBG_Corrupt",
        "DrawSurfaceBG_Snow",
        "DrawSurfaceBG_Hallow",
        "DrawSurfaceBG_Jungle",
        "DrawSurfaceBG_Desert",
        "DrawSurfaceBG_Mushroom"
    };

    private static BackgroundParallaxOptimizer? activeInstance;

    private readonly List<IDisposable> hooks = new();
    private volatile bool active;
    private bool yieldedToUO;
    private string bgMode = "auto";
    private bool isPerformancePreset;
    private bool isUltraPreset;
    private int liveThermalState = AioThermalGovernor.StateCool;
    private bool liveBossActive;
    private int liveTargetedDelta;

    internal int FarHooks { get; private set; }
    internal int MidCloseHooks { get; private set; }
    internal int MiscHooks { get; private set; }
    internal bool YieldedToUO => yieldedToUO;
    internal int HookCount => hooks.Count;
    internal int ParallaxLayersSkipped { get; private set; }

    internal void Bind(CoreConfig cfg, AioCompanion companion)
    {
        bgMode = cfg.BgParallaxMode;
        isPerformancePreset = cfg.IsPerformance;
        isUltraPreset = cfg.IsUltra;
        yieldedToUO = companion.YieldOverlappingToUO;
        activeInstance = this;

        if (yieldedToUO || bgMode == "off")
        {
            active = false;
            return;
        }

        const BindingFlags iDecl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        const BindingFlags sDecl = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        Type mainType = typeof(Main);
        Type sbslType = typeof(SurfaceBackgroundStylesLoader);

        // UO v5.1.0.3 fix: NEVER hook DrawSurfaceBG_BackMountainsStep1 or Step2!
        if (TryAdd(mainType.GetMethod("DrawSurfaceBG_DrawBackMountainsLayer", iDecl, null, new[] { typeof(int) }, null), (HookBackMountainsInt)OnDrawBackMountainsLayer))
            FarHooks++;
        if (TryAdd(sbslType.GetMethod("DrawFarTexture", iDecl, null, Type.EmptyTypes, null), (HookSurfaceLoaderVoid)OnDrawFarTexture))
            FarHooks++;

        if (TryAdd(sbslType.GetMethod("DrawMiddleTexture", iDecl, null, Type.EmptyTypes, null), (HookSurfaceLoaderVoid)OnDrawMiddleTexture))
            MidCloseHooks++;
        if (TryAdd(sbslType.GetMethod("DrawCloseBackground", iDecl, null, new[] { typeof(int) }, null), (HookSurfaceLoaderInt)OnDrawCloseBackground))
            MidCloseHooks++;

        Type[] biomeSig = { typeof(double), typeof(float), typeof(int), typeof(int[]) };
        for (int i = 0; i < VanillaBiomeLayerMethods.Length; i++)
        {
            if (TryAdd(mainType.GetMethod(VanillaBiomeLayerMethods[i], iDecl, null, biomeSig, null), (HookBiomeSurfaceLayer)OnVanillaBiomeSurfaceLayer))
                MidCloseHooks++;
        }

        if (TryAdd(mainType.GetMethod("DrawSurfaceBG_GoodEvilDesert", iDecl, null, new[] { typeof(double), typeof(float), typeof(int) }, null), (HookGoodEvilDesert)OnGoodEvilDesert))
            MidCloseHooks++;

        MethodInfo? drawSun = FindDrawSunAndMoon(mainType, iDecl);
        if (drawSun is not null)
        {
            try
            {
                Type sceneAreaType = drawSun.GetParameters()[0].ParameterType;
                MethodInfo closed = typeof(BackgroundParallaxOptimizer)
                    .GetMethod(nameof(OnDrawSunAndMoon), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(sceneAreaType);
                Type origType = typeof(Action<,,,,>).MakeGenericType(typeof(Main), sceneAreaType, typeof(Color), typeof(Color), typeof(float));
                Type hookType = typeof(Action<,,,,,>).MakeGenericType(origType, typeof(Main), sceneAreaType, typeof(Color), typeof(Color), typeof(float));
                hooks.Add(RuntimeHookHelper.Create(drawSun, Delegate.CreateDelegate(hookType, closed)));
                MiscHooks++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AIO:core] DrawSunAndMoon hook skipped: {ex.Message}");
            }
        }

        if (TryAdd(mainType.GetMethod("DoUpdate_AnimateBackgrounds", sDecl, null, Type.EmptyTypes, null), (HookStaticVoid)OnAnimateBackgrounds))
            MiscHooks++;
        if (TryAdd(typeof(AmbienceServer).GetMethod("Update", iDecl, null, Type.EmptyTypes, null), (HookAmbienceUpdate)OnAmbienceServerUpdate))
            MiscHooks++;

        active = true;
    }

    internal void SyncState(int thermalState, bool bossActive, int targetedDelta = 0)
    {
        liveThermalState = thermalState;
        liveBossActive = bossActive;
        liveTargetedDelta = targetedDelta;
    }

    internal string BuildBootSummary()
    {
        if (yieldedToUO)
            return "bgParallax=yielded(UO)";
        if (bgMode == "off")
            return "bgParallax=off";
        return $"bgParallax={hooks.Count}(mode={bgMode}, far={FarHooks}, mid={MidCloseHooks}, misc={MiscHooks})";
    }

    private bool TryAdd(MethodInfo? target, Delegate detour)
    {
        if (target is null || target.ReturnType != typeof(void))
            return false;

        try
        {
            hooks.Add(RuntimeHookHelper.Create(target, detour));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:core] BackgroundParallax hook skipped ({target.DeclaringType?.Name}.{target.Name}): {ex.Message}");
            return false;
        }
    }

    private static MethodInfo? FindDrawSunAndMoon(Type mainType, BindingFlags flags)
    {
        MethodInfo[] methods = mainType.GetMethods(flags);
        for (int i = 0; i < methods.Length; i++)
        {
            MethodInfo m = methods[i];
            if (m.Name != "DrawSunAndMoon" || m.ReturnType != typeof(void))
                continue;
            ParameterInfo[] ps = m.GetParameters();
            if (ps.Length == 4 &&
                ps[1].ParameterType == typeof(Color) &&
                ps[2].ParameterType == typeof(Color) &&
                ps[3].ParameterType == typeof(float))
            {
                return m;
            }
        }
        return null;
    }

    private int GetEffectiveParallaxLevel()
    {
        if (!active || Main.gameMenu)
            return ParallaxVanilla;

        switch (bgMode)
        {
            case "off":
                return ParallaxVanilla;

            case "boss_only":
                if (!liveBossActive) return ParallaxVanilla;
                return liveThermalState == AioThermalGovernor.StateHot ? ParallaxNoSurface : ParallaxNoFar;

            case "reduced":
                return (liveBossActive || liveThermalState >= AioThermalGovernor.StateHot) ? ParallaxNoSurface : ParallaxNoFar;

            case "minimal":
                return ParallaxMinimal;
        }

        int level;
        if (isUltraPreset)
        {
            if (liveThermalState == AioThermalGovernor.StateHot) level = ParallaxMinimal;
            else if (liveBossActive || liveThermalState >= AioThermalGovernor.StateWarm) level = ParallaxNoSurface;
            else level = ParallaxNoFar;
        }
        else if (isPerformancePreset)
        {
            if (liveBossActive || liveThermalState == AioThermalGovernor.StateHot) level = ParallaxNoSurface;
            else if (liveThermalState >= AioThermalGovernor.StateWarm) level = ParallaxNoFar;
            else level = ParallaxVanilla;
        }
        else
        {
            // balanced
            if (liveBossActive && liveThermalState == AioThermalGovernor.StateHot) level = ParallaxNoSurface;
            else if (liveBossActive || liveThermalState >= AioThermalGovernor.StateWarm) level = ParallaxNoFar;
            else level = ParallaxVanilla;
        }

        int delta = liveTargetedDelta;
        if (delta != 0)
        {
            int maxAllowed = (isUltraPreset || liveThermalState == AioThermalGovernor.StateHot) ? ParallaxMinimal : ParallaxNoSurface;
            level = Math.Clamp(level + delta, ParallaxVanilla, maxAllowed);
        }

        return level;
    }

    private static void OnDrawBackMountainsLayer(OrigBackMountainsInt orig, Main self, int bgStyle)
    {
        BackgroundParallaxOptimizer? opt = activeInstance;
        if (opt is not null && opt.GetEffectiveParallaxLevel() >= ParallaxNoFar)
        {
            opt.ParallaxLayersSkipped++;
            return;
        }

        orig(self, bgStyle);
    }

    private static void OnDrawFarTexture(OrigSurfaceLoaderVoid orig, SurfaceBackgroundStylesLoader self)
    {
        BackgroundParallaxOptimizer? opt = activeInstance;
        if (opt is not null && opt.GetEffectiveParallaxLevel() >= ParallaxNoFar)
        {
            opt.ParallaxLayersSkipped++;
            return;
        }

        orig(self);
    }

    private static void OnDrawMiddleTexture(OrigSurfaceLoaderVoid orig, SurfaceBackgroundStylesLoader self)
    {
        BackgroundParallaxOptimizer? opt = activeInstance;
        if (opt is not null && opt.GetEffectiveParallaxLevel() >= ParallaxNoSurface)
        {
            opt.ParallaxLayersSkipped++;
            return;
        }

        orig(self);
    }

    private static void OnDrawCloseBackground(OrigSurfaceLoaderInt orig, SurfaceBackgroundStylesLoader self, int style)
    {
        BackgroundParallaxOptimizer? opt = activeInstance;
        if (opt is not null && opt.GetEffectiveParallaxLevel() >= ParallaxNoSurface)
        {
            opt.ParallaxLayersSkipped++;
            return;
        }

        orig(self, style);
    }

    private static void OnVanillaBiomeSurfaceLayer(
        OrigBiomeSurfaceLayer orig, Main self,
        double bgTopY, float pushBGTopHack, int pushBGTopHack2, int[] textureSlotsToDraw)
    {
        BackgroundParallaxOptimizer? opt = activeInstance;
        if (opt is not null && opt.GetEffectiveParallaxLevel() >= ParallaxNoSurface)
        {
            opt.ParallaxLayersSkipped++;
            // UO v5.1.0.3 fix: preserve CustomSky mid-layer draw depth when skipping vanilla biome layers
            SkyManager.Instance?.DrawToDepth(Main.spriteBatch, 1f);
            return;
        }

        orig(self, bgTopY, pushBGTopHack, pushBGTopHack2, textureSlotsToDraw);
    }

    private static void OnGoodEvilDesert(OrigGoodEvilDesert orig, Main self, double bgTopY, float pushBGTopHack, int pushBGTopHack2)
    {
        BackgroundParallaxOptimizer? opt = activeInstance;
        if (opt is not null && opt.GetEffectiveParallaxLevel() >= ParallaxNoSurface)
        {
            opt.ParallaxLayersSkipped++;
            SkyManager.Instance?.DrawToDepth(Main.spriteBatch, 1f);
            return;
        }

        orig(self, bgTopY, pushBGTopHack, pushBGTopHack2);
    }

    private static void OnDrawSunAndMoon<TSceneArea>(
        Action<Main, TSceneArea, Color, Color, float> orig,
        Main self, TSceneArea sceneArea, Color moonColor, Color sunColor, float tempMushroomInfluence)
    {
        BackgroundParallaxOptimizer? opt = activeInstance;
        if (opt is not null && opt.GetEffectiveParallaxLevel() >= ParallaxMinimal &&
            !Main.eclipse && !Main.bloodMoon && !Main.pumpkinMoon && !Main.snowMoon)
        {
            opt.ParallaxLayersSkipped++;
            return;
        }

        orig(self, sceneArea, moonColor, sunColor, tempMushroomInfluence);
    }

    private static void OnAnimateBackgrounds(OrigStaticVoid orig)
    {
        BackgroundParallaxOptimizer? opt = activeInstance;
        if (opt is not null)
        {
            int level = opt.GetEffectiveParallaxLevel();
            if (level >= ParallaxNoSurface)
                return;
            if (level == ParallaxNoFar && (Main.GameUpdateCount & 1u) != 0u)
                return;
        }

        orig();
    }

    private static void OnAmbienceServerUpdate(OrigAmbienceUpdate orig, AmbienceServer self)
    {
        BackgroundParallaxOptimizer? opt = activeInstance;
        if (opt is not null && opt.GetEffectiveParallaxLevel() >= ParallaxNoFar)
            return;

        orig(self);
    }

    internal void Reset()
    {
        active = false;
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        for (int i = 0; i < hooks.Count; i++)
        {
            try { hooks[i].Dispose(); }
            catch (Exception ex) { Console.WriteLine($"[AIO:core] BackgroundParallax dispose warning: {ex.Message}"); }
        }
        hooks.Clear();
        FarHooks = 0;
        MidCloseHooks = 0;
        MiscHooks = 0;
        liveTargetedDelta = 0;
        yieldedToUO = false;
    }
}
