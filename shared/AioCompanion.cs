#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace Dimensity8300AIO.Shared;

/// <summary>
/// Shared CompanionMode detector and zoom-aware viewport calculator across all 10 AIO v3.0.0 modules.
/// Detects live MobilePerfSuite v0.2.2.1 configuration (including CalamityPerfPatch, LuminancePerfPatch,
/// OffscreenGoreCulling, ShaderWarmup, InterfaceListPerTick, TileBatching, Launcher render-scale env vars,
/// PR #34 custom TML_GAME_FRAME_RATE_CAP 30-240 &amp; native RTSS pacer), UltraOptimizer, PerformanceFixes,
/// and HighFPSSupport so every AIO module guarantees zero double-hooking and zero MobilePerfGuard degradation.
/// </summary>
internal sealed class AioCompanion
{
    internal bool CompanionModeEnabled { get; private set; } = true;
    internal bool IsMobileLauncher { get; private set; }
    internal bool IsDynamicResScaleEnabled { get; private set; }
    internal bool IsDecoupledWorldScaleEnabled { get; private set; }
    internal int LauncherRenderResolutionPercent { get; private set; } = 100;

    // tML Pocket Launcher v0.2.2.1 (PR #34) custom FPS cap & native RTSS pacer
    internal int LauncherFrameRateCap { get; private set; } = 60; // 0 = unlimited, 30..240 = explicit cap
    internal bool IsLauncherUncapped { get; private set; }
    internal bool IsSub60LauncherCap => IsMobileLauncher && LauncherFrameRateCap >= 30 && LauncherFrameRateCap < 60;
    internal bool HasNativeRtssPacer { get; private set; }

    // True when tML Pocket Launcher v0.2.2+ is already downscaling world rendering
    internal bool IsLauncherScalingResolution =>
        IsMobileLauncher &&
        (IsDynamicResScaleEnabled || IsDecoupledWorldScaleEnabled || LauncherRenderResolutionPercent < 100);

    // MobilePerfSuite live / config flags
    internal bool HasMobilePerfSuite { get; private set; }
    internal bool MobilePerfConfigLive { get; private set; }
    internal bool MobilePerfOffscreenDust { get; private set; } = true;
    internal bool MobilePerfOffscreenGore { get; private set; } = true;
    internal bool MobilePerfThermalStepDown { get; private set; } = true;
    internal bool MobilePerfHotLoopPooling { get; private set; } = true;
    internal bool MobilePerfTileBatching { get; private set; } = true;
    internal bool MobilePerfModPackFixes { get; private set; } = true;
    internal bool MobilePerfShaderWarmup { get; private set; } = true;
    internal bool MobilePerfInterfaceListPerTick { get; private set; } = true;
    internal bool MobilePerfHideOtherPlayersAttacks { get; private set; }
    internal int MobilePerfDustBudget { get; private set; } = 2000;

    // Launcher v0.2.2+ native mod performance patch detection (live reflection in MobileLauncher.Patches)
    internal bool HasLauncherCalamityPerfPatch { get; private set; }
    internal bool HasLauncherLuminancePerfPatch { get; private set; }

    // Legacy Pocket Launcher v0.2.1 built-in boss-effect patch flags (kept for backward compatibility)
    internal bool HasPocketCalamityBossPatch { get; private set; }
    internal bool HasPocketWrathBossPatch { get; private set; }
    internal bool HasPocketFargoBossPatch { get; private set; }

    // External optimizer mods (prevent any overlapping double-hook when installed together)
    internal bool HasUltraOptimizer { get; private set; }
    internal bool HasPerformanceFixes { get; private set; }
    internal bool HasHighFpsSupport { get; private set; }

    // Computed CompanionMode yield decisions
    internal bool CooperateWithMobilePerf => CompanionModeEnabled && HasMobilePerfSuite;
    internal bool YieldOverlappingToUO => CompanionModeEnabled && HasUltraOptimizer;

    internal bool YieldDustToMobilePerf =>
        YieldOverlappingToUO ||
        (CooperateWithMobilePerf &&
         (MobilePerfOffscreenDust || (MobilePerfDustBudget > 0 && MobilePerfDustBudget < 6000) || MobilePerfThermalStepDown));

    internal bool YieldGoreToMobilePerf =>
        YieldOverlappingToUO ||
        (CooperateWithMobilePerf && MobilePerfOffscreenGore);

    internal bool YieldTileLightToMobilePerf =>
        YieldOverlappingToUO || CooperateWithMobilePerf;

    internal bool YieldShaderWarmupToMobilePerf =>
        YieldOverlappingToUO ||
        (CooperateWithMobilePerf && MobilePerfShaderWarmup);

    internal bool YieldHalfResEffectRtToCompanion =>
        YieldOverlappingToUO ||
        (CompanionModeEnabled && IsLauncherScalingResolution);

    internal bool YieldFrameSkipToCompanion =>
        YieldOverlappingToUO ||
        (CompanionModeEnabled && (HasHighFpsSupport || HasNativeRtssPacer || IsLauncherUncapped));

    internal bool YieldUiLayerPaceToCompanion =>
        YieldOverlappingToUO ||
        (CompanionModeEnabled && (HasPerformanceFixes || HasHighFpsSupport)) ||
        (CooperateWithMobilePerf && MobilePerfInterfaceListPerTick);

    internal bool YieldPlainTextToCompanion =>
        YieldOverlappingToUO ||
        (CompanionModeEnabled && HasPerformanceFixes) ||
        (CooperateWithMobilePerf && (MobilePerfHotLoopPooling || MobilePerfTileBatching));

    internal bool YieldEngineNpcCacheToCompanion =>
        YieldOverlappingToUO || CooperateWithMobilePerf;

    internal bool YieldInnoVaultTileRebuildFlushToCompanion =>
        YieldOverlappingToUO ||
        (CooperateWithMobilePerf && MobilePerfModPackFixes);

    internal bool DeferNpcHooksPriority950 =>
        CooperateWithMobilePerf && !YieldOverlappingToUO;

    internal bool YieldMetaballRtToCompanion =>
        YieldOverlappingToUO ||
        (CompanionModeEnabled && HasPerformanceFixes) ||
        (CooperateWithMobilePerf && (HasLauncherCalamityPerfPatch || MobilePerfHotLoopPooling || MobilePerfModPackFixes));

    internal bool YieldForegroundRtToCompanion =>
        YieldOverlappingToUO ||
        (CompanionModeEnabled && HasPerformanceFixes) ||
        (CooperateWithMobilePerf && MobilePerfModPackFixes);

    internal bool YieldLuminancePixelationToCompanion =>
        YieldOverlappingToUO ||
        (CompanionModeEnabled && HasPerformanceFixes) ||
        (CooperateWithMobilePerf && (HasLauncherLuminancePerfPatch || MobilePerfHotLoopPooling || MobilePerfModPackFixes));

    internal bool YieldLuminanceParticleAndMetaballToLauncher =>
        YieldOverlappingToUO ||
        (CompanionModeEnabled && HasPerformanceFixes) ||
        (CooperateWithMobilePerf && (HasLauncherLuminancePerfPatch || MobilePerfHotLoopPooling || MobilePerfModPackFixes));

    internal bool YieldLuminanceScreenFiltersToCompanion =>
        YieldOverlappingToUO ||
        (CooperateWithMobilePerf && (HasLauncherLuminancePerfPatch || MobilePerfHotLoopPooling || MobilePerfModPackFixes));

    internal bool YieldPocketCalamityBossMetaballs =>
        CooperateWithMobilePerf && (HasPocketCalamityBossPatch || HasLauncherCalamityPerfPatch);

    internal bool YieldPocketWrathBossEffects =>
        CooperateWithMobilePerf && HasPocketWrathBossPatch;

    internal bool YieldPocketFargoBossEffects =>
        CooperateWithMobilePerf && HasPocketFargoBossPatch;

    // Shared zoom-aware viewport bounds (updated once per render frame and tick)
    internal float DustMinX { get; private set; }
    internal float DustMaxX { get; private set; }
    internal float DustMinY { get; private set; }
    internal float DustMaxY { get; private set; }

    internal float NpcMinX { get; private set; }
    internal float NpcMaxX { get; private set; }
    internal float NpcMinY { get; private set; }
    internal float NpcMaxY { get; private set; }

    internal float HostileProjMinX { get; private set; }
    internal float HostileProjMaxX { get; private set; }
    internal float HostileProjMinY { get; private set; }
    internal float HostileProjMaxY { get; private set; }

    internal int LightMinTileX { get; private set; }
    internal int LightMaxTileX { get; private set; }
    internal int LightMinTileY { get; private set; }
    internal int LightMaxTileY { get; private set; }

    private bool boundsValid;
    private float lastScreenX;
    private float lastScreenY;
    private int lastScreenW;
    private int lastScreenH;
    private float lastZoomX;
    private float lastZoomY;
    private int lastPadKey;

    internal void Detect(bool companionModeEnabled)
    {
        CompanionModeEnabled = companionModeEnabled;
        HasMobilePerfSuite = false;
        MobilePerfConfigLive = false;
        MobilePerfOffscreenDust = true;
        MobilePerfOffscreenGore = true;
        MobilePerfThermalStepDown = true;
        MobilePerfHotLoopPooling = true;
        MobilePerfTileBatching = true;
        MobilePerfModPackFixes = true;
        MobilePerfShaderWarmup = true;
        MobilePerfInterfaceListPerTick = true;
        MobilePerfHideOtherPlayersAttacks = false;
        MobilePerfDustBudget = 2000;
        LauncherRenderResolutionPercent = 100;
        LauncherFrameRateCap = 60;
        IsLauncherUncapped = false;
        HasNativeRtssPacer = false;
        IsDecoupledWorldScaleEnabled = false;
        IsDynamicResScaleEnabled = false;
        HasLauncherCalamityPerfPatch = false;
        HasLauncherLuminancePerfPatch = false;
        HasPocketCalamityBossPatch = false;
        HasPocketWrathBossPatch = false;
        HasPocketFargoBossPatch = false;
        HasUltraOptimizer = false;
        HasPerformanceFixes = false;
        HasHighFpsSupport = false;

        Assembly? mobilePatchesAsm = null;
        bool hasMobileLauncherAsm = false;

        try
        {
            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < loaded.Length; i++)
            {
                string? asmName = loaded[i].GetName().Name;
                if (string.IsNullOrEmpty(asmName))
                    continue;

                if (asmName.StartsWith("MobileLauncher", StringComparison.OrdinalIgnoreCase))
                    hasMobileLauncherAsm = true;

                if (string.Equals(asmName, "MobileLauncher.Patches", StringComparison.OrdinalIgnoreCase))
                    mobilePatchesAsm = loaded[i];

                if (string.Equals(asmName, "UltraOptimizer", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(asmName, "UltraOptimizerPreview", StringComparison.OrdinalIgnoreCase))
                {
                    HasUltraOptimizer = true;
                }

                if (string.Equals(asmName, "PerformanceFixes", StringComparison.OrdinalIgnoreCase))
                    HasPerformanceFixes = true;

                if (string.Equals(asmName, "HighFPSSupport", StringComparison.OrdinalIgnoreCase))
                    HasHighFpsSupport = true;
            }
        }
        catch
        {
            // Defensive assembly scan.
        }

        try
        {
            if (ModLoader.HasMod("UltraOptimizer") || ModLoader.HasMod("UltraOptimizerPreview"))
                HasUltraOptimizer = true;
            if (ModLoader.HasMod("PerformanceFixes"))
                HasPerformanceFixes = true;
            if (ModLoader.HasMod("HighFPSSupport"))
                HasHighFpsSupport = true;
        }
        catch
        {
            // Safe fallback when ModLoader is not initialized in offline tests.
        }

        bool isAndroid = OperatingSystem.IsAndroid();
        bool isIOS = OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst();
        try
        {
            string baseDir = AppContext.BaseDirectory ?? string.Empty;
            if (!hasMobileLauncherAsm &&
                (baseDir.Contains("tmlpocket", StringComparison.OrdinalIgnoreCase) ||
                 baseDir.Contains("/data/user/", StringComparison.OrdinalIgnoreCase)))
            {
                hasMobileLauncherAsm = true;
            }
        }
        catch
        {
            // Safe fallback.
        }

        IsMobileLauncher = isAndroid || isIOS || hasMobileLauncherAsm;

        try
        {
            if (IsMobileLauncher)
            {
                string mobilePatchesEnv = Environment.GetEnvironmentVariable("TML_MOBILE_PATCHES") ?? string.Empty;
                string? capEnv = Environment.GetEnvironmentVariable("TML_GAME_FRAME_RATE_CAP");
                int resolvedCap = 60;
                if (!string.IsNullOrWhiteSpace(capEnv) &&
                    int.TryParse(capEnv.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCap))
                {
                    resolvedCap = parsedCap <= 0 ? 0 : Math.Clamp(parsedCap, 30, 240);
                }
                else if (mobilePatchesEnv.Contains("mobile-framerate", StringComparison.OrdinalIgnoreCase))
                {
                    resolvedCap = 120;
                }
                LauncherFrameRateCap = resolvedCap;
                IsLauncherUncapped = resolvedCap == 0 || resolvedCap > 60;

                // PR #34 native RTSS FramePacer detection
                HasNativeRtssPacer = DetectLauncherRtssPacer(mobilePatchesAsm);

                IsDynamicResScaleEnabled =
                    string.Equals(Environment.GetEnvironmentVariable("TML_DYNAMIC_RES_SCALE"), "1", StringComparison.Ordinal);
                IsDecoupledWorldScaleEnabled =
                    string.Equals(Environment.GetEnvironmentVariable("TML_DECOUPLED_WORLD_SCALE"), "1", StringComparison.Ordinal);

                string? rawPct = Environment.GetEnvironmentVariable("TML_RENDER_RESOLUTION_PERCENT");
                if (!string.IsNullOrWhiteSpace(rawPct) &&
                    int.TryParse(rawPct.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPct) &&
                    parsedPct >= 25 && parsedPct <= 100)
                {
                    LauncherRenderResolutionPercent = parsedPct;
                }
            }

            bool? liveActive = TryReadLiveMobilePerfActive(mobilePatchesAsm);
            if (liveActive.HasValue)
            {
                HasMobilePerfSuite = liveActive.Value;
            }
            else
            {
                string mobilePatches = Environment.GetEnvironmentVariable("TML_MOBILE_PATCHES") ?? string.Empty;
                string perfSuiteEnv = Environment.GetEnvironmentVariable("TML_PERF_SUITE") ?? string.Empty;
                bool perfSuiteTruthy = string.Equals(perfSuiteEnv, "1", StringComparison.Ordinal) ||
                    string.Equals(perfSuiteEnv, "true", StringComparison.OrdinalIgnoreCase);
                HasMobilePerfSuite = IsMobileLauncher &&
                    (mobilePatches.Contains("mobile-perf", StringComparison.OrdinalIgnoreCase) || perfSuiteTruthy);
            }

            string patchPlanPath = Environment.GetEnvironmentVariable("TML_EXTERNAL_PATCH_PLAN") ?? string.Empty;
            if (IsMobileLauncher && !string.IsNullOrWhiteSpace(patchPlanPath) && File.Exists(patchPlanPath))
            {
                string planJson = File.ReadAllText(patchPlanPath);
                HasPocketCalamityBossPatch = planJson.Contains("pocket.bosseffects.calamity", StringComparison.OrdinalIgnoreCase);
                HasPocketWrathBossPatch =
                    planJson.Contains("pocket.bosseffects.wrath", StringComparison.OrdinalIgnoreCase) ||
                    planJson.Contains("pocket.bosseffects.wotg", StringComparison.OrdinalIgnoreCase);
                HasPocketFargoBossPatch = planJson.Contains("pocket.bosseffects.fargo", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch
        {
            IsDynamicResScaleEnabled = false;
            IsDecoupledWorldScaleEnabled = false;
            LauncherRenderResolutionPercent = 100;
            LauncherFrameRateCap = 60;
            IsLauncherUncapped = false;
            HasNativeRtssPacer = false;
            HasPocketCalamityBossPatch = false;
            HasPocketWrathBossPatch = false;
            HasPocketFargoBossPatch = false;
        }

        if (HasMobilePerfSuite)
        {
            LoadMobilePerfConfig(mobilePatchesAsm);
            DetectLauncherV022ModPerfPatches(mobilePatchesAsm);
        }
    }

    internal static Mod? TryFindMod(string modName)
    {
        try
        {
            if (ModLoader.TryGetMod(modName, out Mod? found) && found is not null)
                return found;
        }
        catch
        {
            // Safe fallback.
        }
        return null;
    }

    internal static Assembly? TryFindModAssembly(string modName)
    {
        Mod? mod = TryFindMod(modName);
        if (mod?.Code is not null)
            return mod.Code;

        try
        {
            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < loaded.Length; i++)
            {
                if (string.Equals(loaded[i].GetName().Name, modName, StringComparison.OrdinalIgnoreCase))
                    return loaded[i];
            }
        }
        catch
        {
            // Safe fallback.
        }

        return null;
    }

    internal void UpdateViewportBounds(bool ultraPreset, float dustPadPx)
    {
        Vector2 zoom = Vector2.One;
        try
        {
            if (Main.GameViewMatrix is not null)
                zoom = Main.GameViewMatrix.Zoom;
        }
        catch
        {
            zoom = Vector2.One;
        }

        float zx = zoom.X > 0.05f ? Math.Min(zoom.X, 1f) : 1f;
        float zy = zoom.Y > 0.05f ? Math.Min(zoom.Y, 1f) : 1f;

        float sx = Main.screenPosition.X;
        float sy = Main.screenPosition.Y;
        int sw = Main.screenWidth > 0 ? Main.screenWidth : 1920;
        int sh = Main.screenHeight > 0 ? Main.screenHeight : 1080;
        int padKey = (ultraPreset ? 1 : 0) | ((int)dustPadPx << 2);

        if (boundsValid &&
            sx == lastScreenX &&
            sy == lastScreenY &&
            sw == lastScreenW &&
            sh == lastScreenH &&
            zx == lastZoomX &&
            zy == lastZoomY &&
            padKey == lastPadKey)
        {
            return;
        }

        boundsValid = true;
        lastScreenX = sx;
        lastScreenY = sy;
        lastScreenW = sw;
        lastScreenH = sh;
        lastZoomX = zx;
        lastZoomY = zy;
        lastPadKey = padKey;

        float halfW = (sw * 0.5f) / zx;
        float halfH = (sh * 0.5f) / zy;
        float cx = sx + sw * 0.5f;
        float cy = sy + sh * 0.5f;

        float left = cx - halfW;
        float right = cx + halfW;
        float top = cy - halfH;
        float bottom = cy + halfH;

        DustMinX = left - dustPadPx;
        DustMaxX = right + dustPadPx;
        DustMinY = top - dustPadPx;
        DustMaxY = bottom + dustPadPx;

        float npcPad = ultraPreset ? 120f : 200f;
        NpcMinX = left - npcPad;
        NpcMaxX = right + npcPad;
        NpcMinY = top - npcPad;
        NpcMaxY = bottom + npcPad;

        const float hostilePad = 320f;
        HostileProjMinX = left - hostilePad;
        HostileProjMaxX = right + hostilePad;
        HostileProjMinY = top - hostilePad;
        HostileProjMaxY = bottom + hostilePad;

        const float lightPad = 288f;
        LightMinTileX = (int)MathF.Floor((left - lightPad) * (1f / 16f));
        LightMaxTileX = (int)MathF.Ceiling((right + lightPad) * (1f / 16f));
        LightMinTileY = (int)MathF.Floor((top - lightPad) * (1f / 16f));
        LightMaxTileY = (int)MathF.Ceiling((bottom + lightPad) * (1f / 16f));
    }

    internal string BuildSummary()
    {
        var partners = new List<string>(4);
        if (HasMobilePerfSuite) partners.Add(MobilePerfConfigLive ? "MobilePerfSuite(live)" : "MobilePerfSuite");
        if (HasUltraOptimizer) partners.Add("UltraOptimizer");
        if (HasPerformanceFixes) partners.Add("PerformanceFixes");
        if (HasHighFpsSupport) partners.Add("HighFPSSupport");

        string partnerText = partners.Count > 0 ? string.Join("+", partners) : "standalone";
        var yields = new List<string>(12);
        if (YieldOverlappingToUO)
        {
            yields.Add("allUOOverlap");
        }
        else
        {
            if (YieldDustToMobilePerf) yields.Add("Dust");
            if (YieldGoreToMobilePerf) yields.Add("Gore");
            if (YieldTileLightToMobilePerf) yields.Add("TileLight");
            if (YieldHalfResEffectRtToCompanion) yields.Add($"HalfRes(res={LauncherRenderResolutionPercent}%)");
            if (HasNativeRtssPacer) yields.Add("RtssPacer");
            if (YieldMetaballRtToCompanion) yields.Add("MetaballRT");
            if (YieldLuminanceParticleAndMetaballToLauncher) yields.Add("LumV022");
            if (HasLauncherCalamityPerfPatch) yields.Add("CalV022");
            if (YieldPocketCalamityBossMetaballs && !HasLauncherCalamityPerfPatch) yields.Add("PocketCal");
            if (YieldPocketWrathBossEffects) yields.Add("PocketWotg");
            if (YieldPocketFargoBossEffects) yields.Add("PocketFargo");
            if (DeferNpcHooksPriority950) yields.Add("NpcPrio950");
        }

        string capStr = LauncherFrameRateCap == 0 ? "unlim" : $"{LauncherFrameRateCap}fps";
        string yieldText = yields.Count > 0 ? string.Join(",", yields) : "none";
        return $"companion={partnerText} (mode={(CompanionModeEnabled ? "on" : "off")}, cap={capStr}, rtss={HasNativeRtssPacer}, renderRes={LauncherRenderResolutionPercent}%, drs={IsDynamicResScaleEnabled}, yield=[{yieldText}])";
    }

    private static bool DetectLauncherRtssPacer(Assembly? mobilePatchesAsm)
    {
        if (mobilePatchesAsm is null)
            return false;

        try
        {
            Type? fp = mobilePatchesAsm.GetType("MobileLauncher.Patches.Game.FrameRate.FramePacer", throwOnError: false)
                ?? mobilePatchesAsm.GetType("MobileLauncher.Patches.FrameRate.FramePacer", throwOnError: false);
            if (fp is not null)
                return true;

            Type? patcher = mobilePatchesAsm.GetType("MobileLauncher.Patches.Game.FrameRate.Patcher", throwOnError: false)
                ?? mobilePatchesAsm.GetType("MobileLauncher.Patches.FrameRate.Patcher", throwOnError: false);
            if (patcher is not null)
            {
                PropertyInfo? prop = patcher.GetProperty("ActiveTargetFps", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                return prop is not null;
            }
        }
        catch
        {
            // Ignore reflection errors.
        }

        return false;
    }

    private void DetectLauncherV022ModPerfPatches(Assembly? mobilePatchesAsm)
    {
        if (mobilePatchesAsm is null)
            return;

        const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        try
        {
            Type? calPerf = mobilePatchesAsm.GetType("MobileLauncher.Patches.Performance.CalamityPerfPatch", throwOnError: false);
            if (calPerf is not null)
            {
                PropertyInfo? activeProp = calPerf.GetProperty("IsPixelationHookActive", sFlags);
                if (activeProp is not null && activeProp.PropertyType == typeof(bool) && activeProp.GetValue(null) is bool calActive)
                    HasLauncherCalamityPerfPatch = calActive;
                else
                    HasLauncherCalamityPerfPatch = MobilePerfHotLoopPooling;
            }
        }
        catch
        {
            HasLauncherCalamityPerfPatch = false;
        }

        try
        {
            Type? lumPerf = mobilePatchesAsm.GetType("MobileLauncher.Patches.Performance.LuminancePerfPatch", throwOnError: false);
            if (lumPerf is not null)
            {
                PropertyInfo? activeProp = lumPerf.GetProperty("IsPixelationHookActive", sFlags);
                if (activeProp is not null && activeProp.PropertyType == typeof(bool) && activeProp.GetValue(null) is bool lumActive)
                    HasLauncherLuminancePerfPatch = lumActive;
                else
                    HasLauncherLuminancePerfPatch = MobilePerfHotLoopPooling;
            }
        }
        catch
        {
            HasLauncherLuminancePerfPatch = false;
        }
    }

    private static bool? TryReadLiveMobilePerfActive(Assembly? mobilePatchesAsm)
    {
        if (mobilePatchesAsm is null)
            return null;

        try
        {
            Type? mgrType = mobilePatchesAsm.GetType("MobileLauncher.Patches.Performance.PerfPatchManager", throwOnError: false);
            PropertyInfo? activeProp = mgrType?.GetProperty("IsSuiteActive", BindingFlags.Static | BindingFlags.Public);
            if (activeProp is not null && activeProp.PropertyType == typeof(bool) && activeProp.GetValue(null) is bool active)
                return active;
        }
        catch
        {
            // Ignore reflection errors.
        }

        return null;
    }

    private void LoadMobilePerfConfig(Assembly? mobilePatchesAsm)
    {
        if (TryReadLiveMobilePerfConfig(mobilePatchesAsm))
            return;

        try
        {
            var candidates = new List<string>(4);
            string? envPath = Environment.GetEnvironmentVariable("TML_PERF_CONFIG");
            if (!string.IsNullOrWhiteSpace(envPath))
                candidates.Add(envPath);

            string? xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (!string.IsNullOrWhiteSpace(xdgConfig))
                candidates.Add(Path.Combine(xdgConfig, "PerfConfig.json"));

            string? homeDir = Environment.GetEnvironmentVariable("HOME");
            if (!string.IsNullOrWhiteSpace(homeDir))
                candidates.Add(Path.Combine(homeDir, "PerfConfig.json"));

            for (int i = 0; i < candidates.Count; i++)
            {
                string path = candidates[i];
                if (!File.Exists(path))
                    continue;

                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    continue;

                if (TryGetPropIgnoreCase(root, "OffscreenDustCulling", out JsonElement pDust) &&
                    (pDust.ValueKind == JsonValueKind.True || pDust.ValueKind == JsonValueKind.False))
                    MobilePerfOffscreenDust = pDust.GetBoolean();
                if (TryGetPropIgnoreCase(root, "OffscreenGoreCulling", out JsonElement pGore) &&
                    (pGore.ValueKind == JsonValueKind.True || pGore.ValueKind == JsonValueKind.False))
                    MobilePerfOffscreenGore = pGore.GetBoolean();
                if (TryGetPropIgnoreCase(root, "HotLoopPooling", out JsonElement pHot) &&
                    (pHot.ValueKind == JsonValueKind.True || pHot.ValueKind == JsonValueKind.False))
                    MobilePerfHotLoopPooling = pHot.GetBoolean();
                if (TryGetPropIgnoreCase(root, "TileBatching", out JsonElement pTile) &&
                    (pTile.ValueKind == JsonValueKind.True || pTile.ValueKind == JsonValueKind.False))
                    MobilePerfTileBatching = pTile.GetBoolean();
                if (TryGetPropIgnoreCase(root, "ModPackFixes", out JsonElement pModPack) &&
                    (pModPack.ValueKind == JsonValueKind.True || pModPack.ValueKind == JsonValueKind.False))
                    MobilePerfModPackFixes = pModPack.GetBoolean();
                if (TryGetPropIgnoreCase(root, "ShaderWarmup", out JsonElement pWarmup) &&
                    (pWarmup.ValueKind == JsonValueKind.True || pWarmup.ValueKind == JsonValueKind.False))
                    MobilePerfShaderWarmup = pWarmup.GetBoolean();
                if (TryGetPropIgnoreCase(root, "InterfaceListPerTick", out JsonElement pUi) &&
                    (pUi.ValueKind == JsonValueKind.True || pUi.ValueKind == JsonValueKind.False))
                    MobilePerfInterfaceListPerTick = pUi.GetBoolean();
                if (TryGetPropIgnoreCase(root, "HideOtherPlayersAttacks", out JsonElement pOther) &&
                    (pOther.ValueKind == JsonValueKind.True || pOther.ValueKind == JsonValueKind.False))
                    MobilePerfHideOtherPlayersAttacks = pOther.GetBoolean();
                if (TryGetPropIgnoreCase(root, "MaxActiveDustBudget", out JsonElement pBudget) &&
                    pBudget.TryGetInt32(out int budgetVal))
                    MobilePerfDustBudget = budgetVal < 0 ? 0 : budgetVal;
                if (TryGetPropIgnoreCase(root, "ThermalAutoStepDown", out JsonElement pThermal) &&
                    (pThermal.ValueKind == JsonValueKind.True || pThermal.ValueKind == JsonValueKind.False))
                    MobilePerfThermalStepDown = pThermal.GetBoolean();
                return;
            }
        }
        catch
        {
            // Keep conservative defaults.
        }
    }

    private bool TryReadLiveMobilePerfConfig(Assembly? mobilePatchesAsm)
    {
        if (mobilePatchesAsm is null)
            return false;

        try
        {
            Type? mgrType = mobilePatchesAsm.GetType("MobileLauncher.Patches.Performance.PerfPatchManager", throwOnError: false);
            PropertyInfo? cfgProp = mgrType?.GetProperty("CurrentConfig", BindingFlags.Static | BindingFlags.Public);
            object? cfg = cfgProp?.GetValue(null);
            if (cfg is null)
                return false;

            Type cfgType = cfg.GetType();
            const BindingFlags pFlags = BindingFlags.Instance | BindingFlags.Public;

            if (cfgType.GetProperty("OffscreenDustCulling", pFlags)?.GetValue(cfg) is bool dustCull)
                MobilePerfOffscreenDust = dustCull;
            if (cfgType.GetProperty("OffscreenGoreCulling", pFlags)?.GetValue(cfg) is bool goreCull)
                MobilePerfOffscreenGore = goreCull;
            if (cfgType.GetProperty("HotLoopPooling", pFlags)?.GetValue(cfg) is bool hotLoop)
                MobilePerfHotLoopPooling = hotLoop;
            if (cfgType.GetProperty("TileBatching", pFlags)?.GetValue(cfg) is bool tileBatch)
                MobilePerfTileBatching = tileBatch;
            if (cfgType.GetProperty("ModPackFixes", pFlags)?.GetValue(cfg) is bool modPack)
                MobilePerfModPackFixes = modPack;
            if (cfgType.GetProperty("ShaderWarmup", pFlags)?.GetValue(cfg) is bool shaderWarmup)
                MobilePerfShaderWarmup = shaderWarmup;
            if (cfgType.GetProperty("InterfaceListPerTick", pFlags)?.GetValue(cfg) is bool uiList)
                MobilePerfInterfaceListPerTick = uiList;
            if (cfgType.GetProperty("HideOtherPlayersAttacks", pFlags)?.GetValue(cfg) is bool hideOther)
                MobilePerfHideOtherPlayersAttacks = hideOther;
            if (cfgType.GetProperty("MaxActiveDustBudget", pFlags)?.GetValue(cfg) is int dustBudget)
                MobilePerfDustBudget = dustBudget;

            if (cfgType.GetProperty("EffectiveThermalStepDownMode", pFlags)?.GetValue(cfg) is string effThermal)
                MobilePerfThermalStepDown = IsThermalStepEnabled(effThermal);
            else if (cfgType.GetProperty("ThermalStepDownMode", pFlags)?.GetValue(cfg) is string rawThermal)
                MobilePerfThermalStepDown = IsThermalStepEnabled(rawThermal);
            else if (cfgType.GetProperty("ThermalAutoStepDown", pFlags)?.GetValue(cfg) is bool legacyThermal)
                MobilePerfThermalStepDown = legacyThermal;

            MobilePerfConfigLive = true;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsThermalStepEnabled(string mode)
    {
        string trimmed = (mode ?? string.Empty).Trim();
        return !string.Equals(trimmed, "off", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetPropIgnoreCase(JsonElement root, string name, out JsonElement value)
    {
        if (root.TryGetProperty(name, out value))
            return true;

        foreach (JsonProperty prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    internal void Reset()
    {
        boundsValid = false;
    }
}
