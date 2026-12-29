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
        cfg.FilterMode = AioSettings.ReadChoice(settings, "filterMode", "adaptive", "adaptive", "off", "keep");
        cfg.OptimizeClientConfig = AioSettings.ReadBool(settings, "optimizeClientConfig", true);
        cfg.FixRenderTargetLeak = AioSettings.ReadBool(settings, "fixRenderTargetLeak", true);
        cfg.CollectDrawablesCache = AioSettings.ReadBool(settings, "collectDrawablesCache", true);
        cfg.LogStatus = AioSettings.ReadBool(settings, "logStatus", false);

        if (cfg.IsLowEnd)
        {
            cfg.MaxInnoVaultParticles = Math.Min(cfg.MaxInnoVaultParticles, 95);
            cfg.PrtSpawnKeepPercent = Math.Min(cfg.PrtSpawnKeepPercent, 35);
            cfg.OnikiriPetalScale = Math.Min(cfg.OnikiriPetalScale, 15);
            if (cfg.MobileScreenSafe == "adaptive")
                cfg.MobileScreenSafe = "always";
        }
        else if (cfg.IsUltra)
        {
            cfg.MaxInnoVaultParticles = Math.Min(cfg.MaxInnoVaultParticles, 130);
            cfg.PrtSpawnKeepPercent = Math.Min(cfg.PrtSpawnKeepPercent, 45);
            cfg.OnikiriPetalScale = Math.Min(cfg.OnikiriPetalScale, 25);
            if (cfg.MobileScreenSafe == "adaptive")
                cfg.MobileScreenSafe = "always";
        }
        else if (cfg.IsPerformance)
        {
            cfg.MaxInnoVaultParticles = Math.Min(cfg.MaxInnoVaultParticles, 175);
            cfg.PrtSpawnKeepPercent = Math.Min(cfg.PrtSpawnKeepPercent, 58);
        }

        return cfg;
    }

    internal int EffectivePrtBudget(int state, bool bossActive, bool bulletHell)
    {
        int cap = MaxInnoVaultParticles;
        if (state == AioThermalGovernor.StateHot)
            cap = Math.Max(40, (int)(cap * (IsLowEnd ? 0.35 : 0.45)));
        else if (state == AioThermalGovernor.StateWarm || bossActive)
            cap = Math.Max(60, (int)(cap * (IsLowEnd ? 0.58 : 0.70)));

        if (bulletHell)
            cap = Math.Max(40, (int)(cap * 0.80));

        return cap;
    }

    internal int EffectivePrtKeepPercent(int state, bool bossActive, bool bulletHell)
    {
        int keep = state switch
        {
            AioThermalGovernor.StateHot => IsLowEnd ? 20 : (IsUltra ? 25 : 40),
            AioThermalGovernor.StateWarm => IsLowEnd ? 35 : (IsUltra ? 45 : 65),
            _ => bossActive ? (IsUltra ? 60 : 80) : 100,
        };

        if (bulletHell)
            keep = Math.Max(15, keep - 15);

        return keep;
    }
}
