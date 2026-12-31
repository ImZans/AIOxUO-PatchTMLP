#nullable enable
using System;
using System.Text.Json;
using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Overhaul;

internal sealed class OverhaulModuleConfig
{
    internal string Preset { get; private set; } = "balanced";
    internal bool InheritedPreset { get; private set; }
    internal bool CompanionMode { get; private set; } = true;
    internal int TargetFps { get; private set; } = 58;

    internal string MobileScreenSafe { get; private set; } = "adaptive";
    internal string WeaponScreenFxMode { get; private set; } = "off";
    internal string OnikiriBloomMode { get; private set; } = "off";
    internal int OnikiriPetalScale { get; private set; } = 40;
    internal string ScreenCaptureMode { get; private set; } = "adaptive";
    internal int MaxInnoVaultParticles { get; private set; } = 220;
    internal bool OffscreenPrtCull { get; private set; } = true;
    internal int PrtSpawnKeepPercent { get; private set; } = 70;
    internal bool ThrottleTileProcessors { get; private set; } = true;
    internal string ThrottleRenderHandles { get; private set; } = "adaptive";
    internal bool InnoVaultV2Batch { get; private set; } = true;
    internal string SwordSwingFx { get; private set; } = "auto"; // auto, off, reduced, minimal
    internal string BrutalScreenFx { get; private set; } = "auto"; // auto, keep, boss_adaptive, off
    internal string FilterMode { get; private set; } = "adaptive";
    internal bool OptimizeClientConfig { get; private set; } = true;
    internal bool FixRenderTargetLeak { get; private set; } = true;
    internal bool CollectDrawablesCache { get; private set; } = true;
    internal bool LogStatus { get; private set; }

    internal bool IsPerformance => Preset == "performance";
    internal bool IsUltra => Preset is "ultra" or "low_end";
    internal bool IsLowEnd => Preset == "low_end";
    internal string EffectiveLegacyPreset => IsUltra ? "ultra" : "balanced";
    internal float CullMarginPx => IsLowEnd ? 120f : (IsUltra ? 150f : (IsPerformance ? 180f : 220f));

    internal static OverhaulModuleConfig Load(JsonElement settings)
    {
        var cfg = new OverhaulModuleConfig();
        cfg.CompanionMode = AioHubSchema.ResolveCompanionMode(true);
        cfg.TargetFps = AioHubSchema.ResolveTargetFps(58);

        string rawPreset = AioSettings.ReadChoice(settings, "preset", "follow_core", "follow_core", "balanced", "performance", "ultra", "low_end");
        cfg.Preset = AioHubSchema.ResolveEffectivePreset(rawPreset, out bool inherited);
        cfg.InheritedPreset = inherited;

        cfg.MobileScreenSafe = AioSettings.ReadChoice(settings, "mobileScreenSafe", "adaptive", "adaptive", "always", "off");
        cfg.WeaponScreenFxMode = AioSettings.ReadChoice(settings, "weaponScreenFxMode", "off", "off", "adaptive", "keep");
        cfg.OnikiriBloomMode = AioSettings.ReadChoice(settings, "onikiriBloomMode", "off", "off", "adaptive", "keep");
        cfg.OnikiriPetalScale = AioSettings.ReadInt(settings, "onikiriPetalScale", 40, 10, 100);
        cfg.ScreenCaptureMode = AioSettings.ReadChoice(settings, "screenCaptureMode", "adaptive", "adaptive", "off", "keep");
        cfg.MaxInnoVaultParticles = AioSettings.ReadInt(settings, "maxInnoVaultParticles", 220, 40, 1500);
        cfg.OffscreenPrtCull = AioSettings.ReadBool(settings, "offscreenPrtCull", true);
        cfg.PrtSpawnKeepPercent = AioSettings.ReadInt(settings, "prtSpawnKeepPercent", 70, 15, 100);
        cfg.ThrottleTileProcessors = AioSettings.ReadBool(settings, "throttleTileProcessors", true);
        cfg.ThrottleRenderHandles = AioSettings.ReadChoice(settings, "throttleRenderHandles", "adaptive", "adaptive", "boss_only", "off");
        cfg.InnoVaultV2Batch = AioSettings.ReadBool(settings, "innoVaultV2Batch", true);
        cfg.SwordSwingFx = AioSettings.ReadChoice(settings, "swordSwingFx", "auto", "auto", "off", "reduced", "minimal");
        cfg.BrutalScreenFx = AioSettings.ReadChoice(settings, "brutalScreenFx", "auto", "auto", "keep", "boss_adaptive", "off");
        cfg.FilterMode = AioSettings.ReadChoice(settings, "filterMode", "adaptive", "adaptive", "off", "keep");
        cfg.OptimizeClientConfig = AioSettings.ReadBool(settings, "optimizeClientConfig", true);
        cfg.FixRenderTargetLeak = AioSettings.ReadBool(settings, "fixRenderTargetLeak", true);
        cfg.CollectDrawablesCache = AioSettings.ReadBool(settings, "collectDrawablesCache", true);
        cfg.LogStatus = AioSettings.ReadBool(settings, "logStatus", false);

        if (cfg.IsLowEnd)
        {
            cfg.MaxInnoVaultParticles = Math.Min(cfg.MaxInnoVaultParticles, 90);
            cfg.PrtSpawnKeepPercent = Math.Min(cfg.PrtSpawnKeepPercent, 32);
            cfg.OnikiriPetalScale = Math.Min(cfg.OnikiriPetalScale, 15);
            if (cfg.MobileScreenSafe == "adaptive")
                cfg.MobileScreenSafe = "always";
        }
        else if (cfg.IsUltra)
        {
            cfg.MaxInnoVaultParticles = Math.Min(cfg.MaxInnoVaultParticles, 125);
            cfg.PrtSpawnKeepPercent = Math.Min(cfg.PrtSpawnKeepPercent, 45);
            cfg.OnikiriPetalScale = Math.Min(cfg.OnikiriPetalScale, 25);
            if (cfg.MobileScreenSafe == "adaptive")
                cfg.MobileScreenSafe = "always";
        }
        else if (cfg.IsPerformance)
        {
            cfg.MaxInnoVaultParticles = Math.Min(cfg.MaxInnoVaultParticles, 165);
            cfg.PrtSpawnKeepPercent = Math.Min(cfg.PrtSpawnKeepPercent, 55);
        }

        return cfg;
    }

    internal int EffectiveSwordSwingKeepPercent(int state, bool bossActive)
    {
        string mode = SwordSwingFx;
        if (mode == "off")
            return 100;

        if (mode == "minimal")
            return bossActive || state >= AioThermalGovernor.StateWarm ? 20 : 30;
        if (mode == "reduced")
            return bossActive || state >= AioThermalGovernor.StateWarm ? 45 : 60;

        // auto: follows preset + combat load
        if (IsLowEnd)
            return bossActive || state >= AioThermalGovernor.StateWarm ? 20 : 35;
        if (IsUltra)
            return bossActive || state >= AioThermalGovernor.StateWarm ? 28 : 45;
        if (IsPerformance)
            return state == AioThermalGovernor.StateHot ? 35 : (bossActive || state == AioThermalGovernor.StateWarm ? 50 : 70);
        return state == AioThermalGovernor.StateHot ? 45 : (bossActive ? 65 : 85);
    }

    internal int EffectivePrtBudget(int state, bool bossActive, bool bulletHell, int targetedDelta = 0)
    {
        int cap = MaxInnoVaultParticles;
        if (state == AioThermalGovernor.StateHot)
            cap = Math.Max(40, (int)(cap * (IsLowEnd ? 0.35 : 0.45)));
        else if (state == AioThermalGovernor.StateWarm || bossActive)
            cap = Math.Max(55, (int)(cap * (IsLowEnd ? 0.55 : 0.68)));

        if (bulletHell)
            cap = Math.Max(40, (int)(cap * 0.80));

        if (targetedDelta > 0)
            cap = Math.Max(40, (int)(cap * (1.0 - targetedDelta * 0.14)));
        else if (targetedDelta < 0)
            cap = Math.Min(MaxInnoVaultParticles, (int)(cap * 1.15));

        return cap;
    }

    internal int EffectivePrtKeepPercent(int state, bool bossActive, bool bulletHell, int targetedDelta = 0)
    {
        int keep = state switch
        {
            AioThermalGovernor.StateHot => IsLowEnd ? 20 : (IsUltra ? 25 : 40),
            AioThermalGovernor.StateWarm => IsLowEnd ? 35 : (IsUltra ? 45 : 65),
            _ => bossActive ? (IsUltra ? 60 : 80) : 100,
        };

        if (bulletHell)
            keep = Math.Max(15, keep - 15);

        if (targetedDelta > 0)
            keep = Math.Max(15, keep - targetedDelta * 10);
        else if (targetedDelta < 0)
            keep = Math.Min(100, keep + 10);

        return keep;
    }
}
