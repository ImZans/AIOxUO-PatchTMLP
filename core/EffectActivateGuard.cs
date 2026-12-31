#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Graphics.Effects;

namespace Dimensity8300AIO.Core;

/// <summary>
/// Global UO Filter / Overlay / Sky OnActivate Guard covering Vanilla + Calamity +
/// Catalyst + CalamityOverhaul + WOTG cosmetic filters while ALWAYS preserving boss
/// CustomSkies (DoG, SCal, Yharon, Exo, Astrageldon, Nameless Deity) and
/// EffectPriority.VeryHigh gameplay effects.
/// Also handles static HeatDistortion/WaveQuality overrides and standalone Main.maxDustToDraw cap.
/// Automatically yields OnActivate hooks when UltraOptimizer is installed alongside.
/// </summary>
internal sealed class EffectActivateGuard
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceDecl =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private static readonly string[] CosmeticFilterKeys =
    {
        "HeatDistortion", "WaterDistortion", "Blizzard", "Sandstorm",
        "Graveyard", "Sepia", "CrystalVortex", "MoonLordShake",
        "CalamityMod:RadialBlurShader", "CalamityMod:LightBurst", "CalamityMod:DrunkCrabulon",
        "CatalystMod:RadialBlurThing",
        "CWRMod:SeaShrimpAbyss", "CWRMod:ScrapSiege",
        "CalamityOverhaul:BssSandstorm", "CalamityOverhaul:FssFesterStorm",
        "CalamityOverhaul:EowMiasma", "CWRWofBloodline"
    };

    private static readonly string[] HeavyFilterKeywords =
    {
        "heat", "distortion", "mirage", "bloom", "shockwave", "aberration",
        "vignette", "fog", "sandstorm", "blizzard", "graveyard", "water",
        "sulphur", "abyss", "astral", "brimstone", "crag", "aurora",
        "glitch", "blur", "ripple", "wave", "static", "acid"
    };

    private static readonly string[] WeatherOverlayKeys = { "Blizzard", "Sandstorm", "Slime" };

    private static EffectActivateGuard? activeInstance;

    private readonly List<IDisposable> hooks = new();
    private readonly HashSet<Filter> blockedCosmeticFilters = new();
    private readonly HashSet<Filter> blockedAggressiveFilters = new();
    private readonly HashSet<Overlay> blockedWeatherOverlays = new();
    private readonly List<Filter> cachedCosmeticList = new();
    private readonly List<Filter> cachedAggressiveList = new();
    private readonly List<Overlay> cachedOverlayList = new();
    private readonly List<(string Key, Overlay Overlay)> cachedOverlayEntries = new();

    private CustomSky? ambienceSky;
    private CustomSky? lanternSky;

    private FieldInfo? filterDictField;
    private FieldInfo? waveQualityField;
    private PropertyInfo? waveQualityProp;

    private volatile bool active;
    private bool yieldedToUO;
    private bool effectsCached;
    private string filterMode = "adaptive";
    private bool isUltraPreset;
    private bool liveBossActive;
    private int liveThermalState = AioThermalGovernor.StateCool;
    private bool wasBlockingCosmetic;
    private bool wasBlockingAggressive;
    private bool wasBlockingOverlays;
    private bool wasBlockingAmbientSky;

    private bool savedGraphics;
    private bool prevUseHeatDistortion;
    private object? prevWaveQuality;
    private int savedMaxDustToDraw;
    private int lastAppliedDustCap;
    private bool waveFieldUnavailable;

    internal int ActivateHooksCount => hooks.Count;
    internal bool YieldedToUO => yieldedToUO;
    internal int FiltersBlocked { get; private set; }
    internal int OverlaysBlocked { get; private set; }
    internal int AmbientSkiesBlocked { get; private set; }

    internal void Bind(CoreConfig cfg, AioCompanion companion)
    {
        filterMode = cfg.FilterMode;
        isUltraPreset = cfg.IsUltra;
        yieldedToUO = companion.YieldOverlappingToUO;
        activeInstance = this;

        ResolveWaveAndFilterFields();
        CacheEffects();

        if (!yieldedToUO && filterMode != "off")
            AttachActivateHooks();

        active = true;
    }

    internal string BuildBootSummary()
    {
        if (yieldedToUO)
            return "onActivate=yielded(UO)";
        return $"onActivate={hooks.Count}/3(mode={filterMode}, filters={blockedCosmeticFilters.Count}/{blockedAggressiveFilters.Count}, overlays={blockedWeatherOverlays.Count})";
    }

    private void ResolveWaveAndFilterFields()
    {
        try
        {
            Type? baseType = typeof(FilterManager).BaseType;
            while (baseType is not null && filterDictField is null)
            {
                filterDictField = baseType.GetField("_effects", AnyFlags);
                baseType = baseType.BaseType;
            }

            waveQualityField = typeof(Main).GetField("WaveQuality", AnyFlags);
            if (waveQualityField is null)
                waveQualityProp = typeof(Main).GetProperty("WaveQuality", AnyFlags);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:core] EffectActivateGuard reflection init skipped: {ex.Message}");
        }
    }

    private void CacheEffects()
    {
        blockedCosmeticFilters.Clear();
        blockedAggressiveFilters.Clear();
        blockedWeatherOverlays.Clear();
        cachedCosmeticList.Clear();
        cachedAggressiveList.Clear();
        cachedOverlayList.Clear();
        cachedOverlayEntries.Clear();

        if (Filters.Scene is not null)
        {
            for (int i = 0; i < CosmeticFilterKeys.Length; i++)
            {
                try
                {
                    Filter? f = Filters.Scene[CosmeticFilterKeys[i]];
                    if (f is not null && blockedCosmeticFilters.Add(f))
                        cachedCosmeticList.Add(f);
                }
                catch { }
            }

            try
            {
                if (filterDictField?.GetValue(Filters.Scene) is Dictionary<string, Filter> dict)
                {
                    foreach (var pair in dict)
                    {
                        Filter? f = pair.Value;
                        if (f is null)
                            continue;

                        if (IsHeavyKeywordMatch(pair.Key) && blockedCosmeticFilters.Add(f))
                            cachedCosmeticList.Add(f);

                        if (f.Priority < EffectPriority.VeryHigh && blockedAggressiveFilters.Add(f))
                            cachedAggressiveList.Add(f);
                    }
                }
            }
            catch { }
        }

        RefreshWeatherOverlayCache();

        ambienceSky = null;
        lanternSky = null;
        if (SkyManager.Instance is not null)
        {
            try { ambienceSky = SkyManager.Instance["Ambience"]; } catch { }
            try { lanternSky = SkyManager.Instance["Lantern"]; } catch { }
        }

        effectsCached = blockedCosmeticFilters.Count > 0 || blockedWeatherOverlays.Count > 0 || ambienceSky is not null;
    }

    private void RefreshWeatherOverlayCache()
    {
        if (Overlays.Scene is null)
            return;

        for (int i = 0; i < WeatherOverlayKeys.Length; i++)
        {
            string key = WeatherOverlayKeys[i];
            try
            {
                Overlay? o = Overlays.Scene[key];
                if (o is not null && blockedWeatherOverlays.Add(o))
                {
                    cachedOverlayList.Add(o);
                    cachedOverlayEntries.Add((key, o));
                }
            }
            catch { }
        }
    }

    private void AttachActivateHooks()
    {
        try
        {
            MethodInfo? filterOnAct = typeof(FilterManager).GetMethod(
                "OnActivate", InstanceDecl, null, new[] { typeof(Filter), typeof(Vector2) }, null);
            if (filterOnAct is not null && filterOnAct.ReturnType == typeof(void))
            {
                hooks.Add(RuntimeHookHelper.Create(
                    filterOnAct,
                    (Action<Action<FilterManager, Filter, Vector2>, FilterManager, Filter, Vector2>)OnFilterManagerActivate));
            }

            MethodInfo? overlayOnAct = typeof(OverlayManager).GetMethod(
                "OnActivate", InstanceDecl, null, new[] { typeof(Overlay), typeof(Vector2) }, null);
            if (overlayOnAct is not null && overlayOnAct.ReturnType == typeof(void))
            {
                hooks.Add(RuntimeHookHelper.Create(
                    overlayOnAct,
                    (Action<Action<OverlayManager, Overlay, Vector2>, OverlayManager, Overlay, Vector2>)OnOverlayManagerActivate));
            }

            MethodInfo? skyAct = typeof(SkyManager).GetMethod(
                "Activate", InstanceDecl, null, new[] { typeof(string), typeof(Vector2), typeof(object[]) }, null);
            if (skyAct is not null && skyAct.ReturnType == typeof(void))
            {
                hooks.Add(RuntimeHookHelper.Create(
                    skyAct,
                    (Action<Action<SkyManager, string, Vector2, object[]>, SkyManager, string, Vector2, object[]>)OnSkyManagerActivateByName));
            }
            else
            {
                MethodInfo? skyOnAct = typeof(SkyManager).GetMethod(
                    "OnActivate", InstanceDecl, null, new[] { typeof(CustomSky), typeof(Vector2) }, null);
                if (skyOnAct is not null && skyOnAct.ReturnType == typeof(void))
                {
                    hooks.Add(RuntimeHookHelper.Create(
                        skyOnAct,
                        (Action<Action<SkyManager, CustomSky, Vector2>, SkyManager, CustomSky, Vector2>)OnSkyManagerOnActivate));
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:core] EffectActivateGuard hooks skipped: {ex.Message}");
        }
    }

    private bool ShouldBlockCosmeticFiltersNow()
    {
        if (!active || filterMode == "off")
            return false;

        return filterMode switch
        {
            "aggressive" => true,
            "heavy_only" => true,
            "adaptive" => liveBossActive || liveThermalState >= AioThermalGovernor.StateWarm || isUltraPreset,
            _ => false,
        };
    }

    private bool ShouldBlockAggressiveFiltersNow()
    {
        if (!active || filterMode == "off")
            return false;

        return filterMode switch
        {
            "aggressive" => true,
            "adaptive" => liveThermalState == AioThermalGovernor.StateHot,
            _ => false,
        };
    }

    private bool ShouldBlockWeatherOverlaysNow()
        => ShouldBlockCosmeticFiltersNow();

    private bool ShouldBlockAmbientSkyNow(bool isLantern)
    {
        if (!active || filterMode == "off")
            return false;

        if (!isLantern)
            return liveBossActive || liveThermalState >= AioThermalGovernor.StateWarm || isUltraPreset || filterMode == "aggressive";

        return liveBossActive || liveThermalState == AioThermalGovernor.StateHot || isUltraPreset;
    }

    private static void OnFilterManagerActivate(
        Action<FilterManager, Filter, Vector2> orig,
        FilterManager self,
        Filter effect,
        Vector2 position)
    {
        EffectActivateGuard? guard = activeInstance;
        if (guard is not null && guard.active && effect is not null && !Main.gameMenu)
        {
            if (guard.ShouldBlockCosmeticFiltersNow() && guard.blockedCosmeticFilters.Contains(effect))
            {
                guard.FiltersBlocked++;
                return;
            }
            if (guard.ShouldBlockAggressiveFiltersNow() &&
                (guard.blockedAggressiveFilters.Contains(effect) || effect.Priority < EffectPriority.VeryHigh))
            {
                guard.FiltersBlocked++;
                return;
            }
        }

        orig(self, effect!, position);
    }

    private static void OnOverlayManagerActivate(
        Action<OverlayManager, Overlay, Vector2> orig,
        OverlayManager self,
        Overlay overlay,
        Vector2 position)
    {
        EffectActivateGuard? guard = activeInstance;
        if (guard is not null && guard.active && overlay is not null && !Main.gameMenu)
        {
            if (guard.ShouldBlockWeatherOverlaysNow() && guard.blockedWeatherOverlays.Contains(overlay))
            {
                guard.OverlaysBlocked++;
                return;
            }
        }

        orig(self, overlay!, position);
    }

    private static void OnSkyManagerActivateByName(
        Action<SkyManager, string, Vector2, object[]> orig,
        SkyManager self,
        string name,
        Vector2 position,
        object[] args)
    {
        EffectActivateGuard? guard = activeInstance;
        if (guard is not null && guard.active && !string.IsNullOrEmpty(name) && !Main.gameMenu)
        {
            if (string.Equals(name, "Ambience", StringComparison.OrdinalIgnoreCase) && guard.ShouldBlockAmbientSkyNow(isLantern: false))
            {
                guard.AmbientSkiesBlocked++;
                return;
            }
            if (string.Equals(name, "Lantern", StringComparison.OrdinalIgnoreCase) && guard.ShouldBlockAmbientSkyNow(isLantern: true))
            {
                guard.AmbientSkiesBlocked++;
                return;
            }
        }

        orig(self, name, position, args);
    }

    private static void OnSkyManagerOnActivate(
        Action<SkyManager, CustomSky, Vector2> orig,
        SkyManager self,
        CustomSky effect,
        Vector2 position)
    {
        EffectActivateGuard? guard = activeInstance;
        if (guard is not null && guard.active && effect is not null && !Main.gameMenu)
        {
            if (ReferenceEquals(effect, guard.ambienceSky) && guard.ShouldBlockAmbientSkyNow(isLantern: false))
            {
                guard.AmbientSkiesBlocked++;
                return;
            }
            if (ReferenceEquals(effect, guard.lanternSky) && guard.ShouldBlockAmbientSkyNow(isLantern: true))
            {
                guard.AmbientSkiesBlocked++;
                return;
            }
        }

        orig(self, effect!, position);
    }

    internal void SyncState(int thermalState, bool bossActive)
    {
        liveThermalState = thermalState;
        liveBossActive = bossActive;

        if (!active || yieldedToUO || filterMode == "off")
            return;

        if (!effectsCached)
            CacheEffects();
        else if (cachedOverlayEntries.Count < WeatherOverlayKeys.Length)
            RefreshWeatherOverlayCache();

        bool blockCosmetic = ShouldBlockCosmeticFiltersNow();
        bool blockAggressive = ShouldBlockAggressiveFiltersNow();
        bool blockOverlays = ShouldBlockWeatherOverlaysNow();
        bool blockAmbient = ShouldBlockAmbientSkyNow(isLantern: false);

        bool changed = blockCosmetic != wasBlockingCosmetic ||
                       blockAggressive != wasBlockingAggressive ||
                       blockOverlays != wasBlockingOverlays ||
                       blockAmbient != wasBlockingAmbientSky;

        if (!changed)
        {
            // Continuously catch Sandstorm/Blizzard overlays that bypass OverlayManager.OnActivate
            // (e.g. direct weather state updates during boss combat). Stops immediately once combat ends.
            if (blockOverlays && cachedOverlayEntries.Count > 0)
                DeactivateOverlayList();
            return;
        }

        wasBlockingCosmetic = blockCosmetic;
        wasBlockingAggressive = blockAggressive;
        wasBlockingOverlays = blockOverlays;
        wasBlockingAmbientSky = blockAmbient;

        if (blockCosmetic)
            DeactivateFilterList(cachedCosmeticList);
        if (blockAggressive)
            DeactivateFilterList(cachedAggressiveList);
        if (blockOverlays)
            DeactivateOverlayList();
        if (blockAmbient)
        {
            try
            {
                if (ambienceSky is not null && ambienceSky.IsActive())
                {
                    ambienceSky.Deactivate();
                    AmbientSkiesBlocked++;
                }
            }
            catch { }
        }
    }

    private void DeactivateFilterList(List<Filter> list)
    {
        for (int i = 0; i < list.Count; i++)
        {
            Filter f = list[i];
            try
            {
                if (f.IsActive())
                {
                    f.Deactivate();
                    if (f.Opacity > 0.01f)
                        f.Opacity = 0f;
                    FiltersBlocked++;
                }
            }
            catch { }
        }
    }

    private void DeactivateOverlayList()
    {
        OverlayManager? scene = Overlays.Scene;
        for (int i = 0; i < cachedOverlayEntries.Count; i++)
        {
            (string key, Overlay o) = cachedOverlayEntries[i];
            try
            {
                if (o.IsVisible())
                {
                    if (scene is not null)
                    {
                        try { scene.Deactivate(key); } catch { }
                    }
                    o.Deactivate();
                    if (o.Opacity > 0.01f)
                        o.Opacity = 0f;
                    OverlaysBlocked++;
                }
            }
            catch { }
        }
    }

    private static bool IsHeavyKeywordMatch(string? key)
    {
        if (string.IsNullOrEmpty(key))
            return false;

        string lower = key.ToLowerInvariant();
        for (int i = 0; i < HeavyFilterKeywords.Length; i++)
        {
            if (lower.Contains(HeavyFilterKeywords[i], StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal void ApplyStaticGraphics(bool disableHeatAndWaves)
    {
        if (!disableHeatAndWaves || yieldedToUO)
            return;

        try
        {
            if (!savedGraphics)
            {
                prevUseHeatDistortion = Main.UseHeatDistortion;
                if (waveQualityField is not null)
                    prevWaveQuality = waveQualityField.GetValue(null);
                else if (waveQualityProp is not null && waveQualityProp.CanRead)
                    prevWaveQuality = waveQualityProp.GetValue(null);
                savedGraphics = true;
            }

            if (Main.UseHeatDistortion)
                Main.UseHeatDistortion = false;

            if (!waveFieldUnavailable)
            {
                if (waveQualityField is not null && waveQualityField.FieldType == typeof(int))
                {
                    if ((int)(waveQualityField.GetValue(null) ?? 0) != 0)
                        waveQualityField.SetValue(null, 0);
                }
                else if (waveQualityProp is not null && waveQualityProp.CanWrite && waveQualityProp.PropertyType == typeof(int))
                {
                    if ((int)(waveQualityProp.GetValue(null) ?? 0) != 0)
                        waveQualityProp.SetValue(null, 0);
                }
                else
                {
                    waveFieldUnavailable = true;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:core] Heat/Wave override skipped: {ex.Message}");
            waveFieldUnavailable = true;
        }
    }

    internal void ApplyDustCap(int targetCap)
    {
        if (yieldedToUO)
            return;

        int clamped = Math.Clamp(targetCap, 100, Main.maxDust);
        if (savedMaxDustToDraw <= 0 || Main.maxDustToDraw != lastAppliedDustCap)
            savedMaxDustToDraw = Main.maxDustToDraw;

        if (Main.maxDustToDraw > clamped)
        {
            Main.maxDustToDraw = clamped;
            lastAppliedDustCap = clamped;
        }
    }

    internal void RestoreAndReset()
    {
        active = false;
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        for (int i = 0; i < hooks.Count; i++)
        {
            try { hooks[i].Dispose(); }
            catch (Exception ex) { Console.WriteLine($"[D8300-AIO:core] EffectActivateGuard dispose warning: {ex.Message}"); }
        }
        hooks.Clear();

        try
        {
            if (savedGraphics)
            {
                Main.UseHeatDistortion = prevUseHeatDistortion;
                if (prevWaveQuality is not null)
                {
                    if (waveQualityField is not null)
                        waveQualityField.SetValue(null, prevWaveQuality);
                    else if (waveQualityProp is not null && waveQualityProp.CanWrite)
                        waveQualityProp.SetValue(null, prevWaveQuality);
                }
                savedGraphics = false;
            }

            if (savedMaxDustToDraw > 0 && Main.maxDustToDraw == lastAppliedDustCap)
                Main.maxDustToDraw = savedMaxDustToDraw;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:core] Restore graphics warning: {ex.Message}");
        }

        blockedCosmeticFilters.Clear();
        blockedAggressiveFilters.Clear();
        blockedWeatherOverlays.Clear();
        cachedCosmeticList.Clear();
        cachedAggressiveList.Clear();
        cachedOverlayList.Clear();
        cachedOverlayEntries.Clear();
        ambienceSky = null;
        lanternSky = null;
        effectsCached = false;
        wasBlockingCosmetic = false;
        wasBlockingAggressive = false;
        wasBlockingOverlays = false;
        wasBlockingAmbientSky = false;
        yieldedToUO = false;
    }
}
