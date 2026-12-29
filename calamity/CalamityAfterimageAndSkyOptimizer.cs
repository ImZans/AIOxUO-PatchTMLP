#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;

namespace Dimensity8300AIO.Calamity;

/// <summary>
/// Calamity-specific UO Afterimage thinning &amp; decorative biome sky optimizer:
/// 1. Hooks CalamityUtils.DrawAfterimagesCentered and DrawAfterimagesFromEdge to thin ghost
///    copies during boss fights / WARM / HOT while ALWAYS keeping the main projectile sprite
///    100% visible (mode = -1 draws main sprite only).
/// 2. Optionally skips purely decorative Calamity biome skies (AstralSky, BrimstoneCragSky,
///    SulphurSeaSky) during boss fights / HOT / always_off while NEVER touching boss skies
///    (DoG, SCal, Yharon, Exo).
/// Automatically yields completely when UltraOptimizer is installed alongside.
/// </summary>
internal sealed class CalamityAfterimageAndSkyOptimizer
{
    private delegate void OrigDrawAfterimagesCentered(
        Projectile proj, int mode, Color lightColor, int typeOneIncrement,
        Texture2D texture, bool drawCentered, bool shrink, int armorShaderToUse);
    private delegate void HookDrawAfterimagesCentered(
        OrigDrawAfterimagesCentered orig,
        Projectile proj, int mode, Color lightColor, int typeOneIncrement,
        Texture2D texture, bool drawCentered, bool shrink, int armorShaderToUse);

    private delegate void OrigDrawAfterimagesFromEdge(
        Projectile proj, int mode, Color lightColor, Texture2D texture);
    private delegate void HookDrawAfterimagesFromEdge(
        OrigDrawAfterimagesFromEdge orig,
        Projectile proj, int mode, Color lightColor, Texture2D texture);

    private const int AfterimageVanilla = 0;
    private const int AfterimageHalf = 1;
    private const int AfterimageMinimal = 2;
    private const int AfterimageOff = 3;

    private static readonly string[] DecorativeBiomeSkyTypes =
    {
        "CalamityMod.Skies.AstralSky",
        "CalamityMod.Skies.BrimstoneCragSky",
        "CalamityMod.Skies.SulphurSeaSky"
    };

    private static CalamityAfterimageAndSkyOptimizer? activeInstance;

    private readonly List<IDisposable> hooks = new();
    private volatile bool active;
    private bool yieldedToUO;
    private string afterimageMode = "adaptive";
    private string decorativeSkyMode = "adaptive";
    private bool isUltraPreset;
    private int liveThermalState = AioThermalGovernor.StateCool;
    private bool liveBossActive;
    private int liveTargetedDelta;
    private bool liveLowEndStacked;

    internal int AfterimageHooks { get; private set; }
    internal int BiomeSkyHooks { get; private set; }
    internal int HookCount => hooks.Count;
    internal int AfterimagesThinned { get; private set; }
    internal int BiomeSkiesSkipped { get; private set; }
    internal bool IsEffectivelyOff => GetEffectiveAfterimageLevel() == AfterimageOff;

    internal void Bind(Assembly calAsm, CalamityModuleConfig cfg, AioCompanion companion)
    {
        afterimageMode = cfg.AfterimageMode;
        decorativeSkyMode = cfg.DecorativeSkyMode;
        isUltraPreset = cfg.IsUltra;
        yieldedToUO = companion.YieldOverlappingToUO;
        activeInstance = this;

        if (yieldedToUO)
        {
            active = false;
            return;
        }

        if (afterimageMode != "vanilla")
            AfterimageHooks = SetupAfterimages(calAsm);

        if (decorativeSkyMode != "keep")
            BiomeSkyHooks = SetupDecorativeBiomeSkies(calAsm);

        active = true;
    }

    internal void SyncState(int thermalState, bool bossActive, int targetedDelta = 0, bool lowEndStacked = false)
    {
        liveThermalState = thermalState;
        liveBossActive = bossActive;
        liveTargetedDelta = targetedDelta;
        liveLowEndStacked = lowEndStacked;
    }

    internal string BuildBootSummary()
    {
        if (yieldedToUO)
            return "afterimage+bSky=yielded(UO)";
        return $"afterimages={AfterimageHooks}({afterimageMode}), bSky={BiomeSkyHooks}({decorativeSkyMode})";
    }

    private int SetupAfterimages(Assembly calAsm)
    {
        int hooked = 0;
        try
        {
            Type? utilsType = calAsm.GetType("CalamityMod.CalamityUtils", throwOnError: false);
            if (utilsType is null)
                return 0;

            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            MethodInfo? centered = utilsType.GetMethod(
                "DrawAfterimagesCentered",
                sFlags,
                null,
                new[]
                {
                    typeof(Projectile), typeof(int), typeof(Color), typeof(int),
                    typeof(Texture2D), typeof(bool), typeof(bool), typeof(int)
                },
                null);
            if (centered is not null && centered.ReturnType == typeof(void))
            {
                hooks.Add(RuntimeHookHelper.Create(centered, (HookDrawAfterimagesCentered)OnDrawAfterimagesCentered));
                hooked++;
            }

            MethodInfo? fromEdge = utilsType.GetMethod(
                "DrawAfterimagesFromEdge",
                sFlags,
                null,
                new[] { typeof(Projectile), typeof(int), typeof(Color), typeof(Texture2D) },
                null);
            if (fromEdge is not null && fromEdge.ReturnType == typeof(void))
            {
                hooks.Add(RuntimeHookHelper.Create(fromEdge, (HookDrawAfterimagesFromEdge)OnDrawAfterimagesFromEdge));
                hooked++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] Afterimage hooks skipped: {ex.Message}");
        }

        return hooked;
    }

    private int SetupDecorativeBiomeSkies(Assembly calAsm)
    {
        int hooked = 0;
        const BindingFlags iDecl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        Type[] drawSig = { typeof(SpriteBatch), typeof(float), typeof(float) };

        for (int i = 0; i < DecorativeBiomeSkyTypes.Length; i++)
        {
            try
            {
                Type? skyType = calAsm.GetType(DecorativeBiomeSkyTypes[i], throwOnError: false);
                MethodInfo? drawM = skyType?.GetMethod("Draw", iDecl, null, drawSig, null);
                if (skyType is not null && drawM is not null && drawM.ReturnType == typeof(void))
                {
                    MethodInfo closed = typeof(CalamityAfterimageAndSkyOptimizer)
                        .GetMethod(nameof(OnDecorativeBiomeSkyDraw), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(skyType);
                    Type origType = typeof(Action<,,,>).MakeGenericType(skyType, typeof(SpriteBatch), typeof(float), typeof(float));
                    Type hookType = typeof(Action<,,,,>).MakeGenericType(origType, skyType, typeof(SpriteBatch), typeof(float), typeof(float));
                    hooks.Add(RuntimeHookHelper.Create(drawM, Delegate.CreateDelegate(hookType, closed)));
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[D8300-AIO:calamity] Biome sky hook skipped ({DecorativeBiomeSkyTypes[i]}): {ex.Message}");
            }
        }

        return hooked;
    }

    private int GetEffectiveAfterimageLevel()
    {
        if (liveLowEndStacked)
            return AfterimageOff;

        switch (afterimageMode)
        {
            case "vanilla": return AfterimageVanilla;
            case "half": return AfterimageHalf;
            case "minimal": return AfterimageMinimal;
            case "off": return AfterimageOff;
        }

        int level;
        if (isUltraPreset)
        {
            if (liveThermalState == AioThermalGovernor.StateHot) level = AfterimageOff;
            else if (liveBossActive || liveThermalState >= AioThermalGovernor.StateWarm) level = AfterimageMinimal;
            else level = AfterimageHalf;
        }
        else
        {
            if (liveThermalState == AioThermalGovernor.StateHot) level = AfterimageMinimal;
            else if (liveBossActive || liveThermalState >= AioThermalGovernor.StateWarm) level = AfterimageHalf;
            else level = AfterimageVanilla;
        }

        if (liveTargetedDelta != 0)
            level = Math.Clamp(level + liveTargetedDelta, AfterimageVanilla, AfterimageOff);

        return level;
    }

    private bool ShouldSkipBiomeSky()
    {
        if (!active || Main.gameMenu || decorativeSkyMode == "keep")
            return false;
        if (decorativeSkyMode == "always_off")
            return true;
        return liveThermalState == AioThermalGovernor.StateHot || (isUltraPreset && liveBossActive);
    }

    private static void OnDrawAfterimagesCentered(
        OrigDrawAfterimagesCentered orig,
        Projectile proj,
        int mode,
        Color lightColor,
        int typeOneIncrement,
        Texture2D texture,
        bool drawCentered,
        bool shrink,
        int armorShaderToUse)
    {
        CalamityAfterimageAndSkyOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && proj is not null && !Main.gameMenu)
        {
            int level = opt.GetEffectiveAfterimageLevel();
            if (level == AfterimageOff)
            {
                opt.AfterimagesThinned++;
                orig(proj, -1, lightColor, typeOneIncrement, texture, drawCentered, shrink, armorShaderToUse);
                return;
            }
            if (level == AfterimageMinimal && (mode == 0 || mode == 1 || mode == 2))
            {
                opt.AfterimagesThinned++;
                int inc = Math.Max(3, typeOneIncrement * 3);
                orig(proj, 1, lightColor, inc, texture, drawCentered, shrink, armorShaderToUse);
                return;
            }
            if (level == AfterimageHalf && (mode == 0 || mode == 1 || mode == 2))
            {
                opt.AfterimagesThinned++;
                int inc = Math.Max(2, typeOneIncrement * 2);
                orig(proj, 1, lightColor, inc, texture, drawCentered, shrink, armorShaderToUse);
                return;
            }
        }

        orig(proj!, mode, lightColor, typeOneIncrement, texture, drawCentered, shrink, armorShaderToUse);
    }

    private static void OnDrawAfterimagesFromEdge(
        OrigDrawAfterimagesFromEdge orig,
        Projectile proj,
        int mode,
        Color lightColor,
        Texture2D texture)
    {
        CalamityAfterimageAndSkyOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && proj is not null && !Main.gameMenu)
        {
            int level = opt.GetEffectiveAfterimageLevel();
            if (level == AfterimageOff ||
                (level == AfterimageMinimal && (opt.liveBossActive || opt.liveThermalState == AioThermalGovernor.StateHot)))
            {
                opt.AfterimagesThinned++;
                orig(proj, -1, lightColor, texture);
                return;
            }
        }

        orig(proj!, mode, lightColor, texture);
    }

    private static void OnDecorativeBiomeSkyDraw<TSky>(
        Action<TSky, SpriteBatch, float, float> orig,
        TSky self, SpriteBatch spriteBatch, float minDepth, float maxDepth)
        where TSky : class
    {
        CalamityAfterimageAndSkyOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldSkipBiomeSky())
        {
            opt.BiomeSkiesSkipped++;
            return;
        }

        orig(self, spriteBatch, minDepth, maxDepth);
    }

    internal void Reset()
    {
        active = false;
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        for (int i = 0; i < hooks.Count; i++)
        {
            try { hooks[i].Dispose(); }
            catch (Exception ex) { Console.WriteLine($"[D8300-AIO:calamity] Afterimage/Sky dispose warning: {ex.Message}"); }
        }
        hooks.Clear();
        AfterimageHooks = 0;
        BiomeSkyHooks = 0;
        liveTargetedDelta = 0;
        liveLowEndStacked = false;
        yieldedToUO = false;
    }
}
