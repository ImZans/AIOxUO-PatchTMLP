#nullable enable
using System;
using System.Text.Json;
using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Core;

internal sealed class CoreConfig
{
    internal string Preset { get; private set; } = "balanced";
    internal int TargetFps { get; private set; } = 58;
    internal bool CompanionMode { get; private set; } = true;
    internal bool BossLightGuard { get; private set; } = true;
    internal bool BossSoundThrottle { get; private set; } = true;
    internal string DebuffThrottleMode { get; private set; } = "adaptive";
    internal bool WormSegmentCull { get; private set; } = true;
    internal string FilterMode { get; private set; } = "adaptive";
    internal bool DisableHeatAndWaves { get; private set; } = true;
    internal string BgParallaxMode { get; private set; } = "auto";
    internal string EnvironmentDetail { get; private set; } = "auto";
    internal string EffectResolution { get; private set; } = "auto";
    internal bool TargetedThrottling { get; private set; } = true;
    internal bool BossPreload { get; private set; } = true;
    internal int MaxActiveDust { get; private set; } = 900;
    internal bool FrameSkipAntiSpiral { get; private set; }
    internal bool LogStatus { get; private set; } = true;

    internal bool IsPerformance => Preset == "performance";
    internal bool IsUltra => Preset is "ultra" or "low_end";
    internal bool IsLowEnd => Preset == "low_end";

    internal float DustCullMargin => IsLowEnd ? 110f : (IsUltra ? 140f : (IsPerformance ? 180f : 220f));

    internal static CoreConfig Load(JsonElement settings)
    {
        var cfg = new CoreConfig();
        if (settings.ValueKind != JsonValueKind.Object)
            return cfg;

        cfg.Preset = AioSettings.ReadChoice(settings, "preset", "balanced", "balanced", "performance", "ultra", "low_end");
        cfg.TargetFps = AioSettings.ReadIntWithPresetDefault(settings, "targetFps", cfg.IsLowEnd ? 50 : 58, 58, cfg.Preset, 30, 120);
        cfg.CompanionMode = AioSettings.ReadBool(settings, "companionMode", true);
        cfg.BossLightGuard = AioSettings.ReadBool(settings, "bossLightGuard", true);
        cfg.BossSoundThrottle = AioSettings.ReadBool(settings, "bossSoundThrottle", true);
        cfg.DebuffThrottleMode = AioSettings.ReadChoice(settings, "debuffThrottleMode", "adaptive", "adaptive", "reduced", "minimal", "off");
        cfg.WormSegmentCull = AioSettings.ReadBool(settings, "wormSegmentCull", true);
        cfg.FilterMode = AioSettings.ReadChoice(settings, "filterMode", "adaptive", "adaptive", "heavy_only", "aggressive", "off");
        cfg.DisableHeatAndWaves = AioSettings.ReadBool(settings, "disableHeatAndWaves", true);
        cfg.BgParallaxMode = AioSettings.ReadChoice(settings, "bgParallaxMode", "auto", "auto", "boss_only", "reduced", "minimal", "off");
        cfg.EnvironmentDetail = AioSettings.ReadChoice(settings, "environmentDetail", "auto", "auto", "low", "minimal", "keep");
        cfg.EffectResolution = AioSettings.ReadChoice(settings, "effectResolution", "auto", "auto", "off", "75", "50");
        cfg.TargetedThrottling = AioSettings.ReadBool(settings, "targetedThrottling", true);
        cfg.BossPreload = AioSettings.ReadBool(settings, "bossPreload", !cfg.IsLowEnd);
        cfg.MaxActiveDust = AioSettings.ReadInt(settings, "maxActiveDust", 900, 150, 2500);
        cfg.FrameSkipAntiSpiral = AioSettings.ReadBool(settings, "frameSkipAntiSpiral", false);
        cfg.LogStatus = AioSettings.ReadBool(settings, "logStatus", true);

        if (cfg.IsLowEnd)
        {
            cfg.MaxActiveDust = Math.Min(cfg.MaxActiveDust, 450);
            cfg.BossPreload = false; // Never pre-bloat RAM on 3-4 GB low-end preset
        }
        else if (cfg.IsUltra)
        {
            cfg.MaxActiveDust = Math.Min(cfg.MaxActiveDust, 600);
        }
        else if (cfg.IsPerformance)
        {
            cfg.MaxActiveDust = Math.Min(cfg.MaxActiveDust, 750);
        }

        return cfg;
    }

    internal int EffectiveDustCap(int state)
    {
        int cap = MaxActiveDust;
        if (state == AioThermalGovernor.StateHot)
            cap = Math.Max(150, (int)(cap * (IsLowEnd ? 0.40 : 0.55)));
        else if (state == AioThermalGovernor.StateWarm)
            cap = Math.Max(220, (int)(cap * (IsLowEnd ? 0.65 : 0.78)));
        return cap;
    }

    internal int EffectiveDustKeepPercent(int state, int targetedDelta = 0)
    {
        int keep;
        if (IsLowEnd)
        {
            keep = state switch
            {
                AioThermalGovernor.StateHot => 28,
                AioThermalGovernor.StateWarm => 45,
                _ => 65,
            };
        }
        else if (IsUltra)
        {
            keep = state switch
            {
                AioThermalGovernor.StateHot => 35,
                AioThermalGovernor.StateWarm => 55,
                _ => 75,
            };
        }
        else if (IsPerformance)
        {
            keep = state switch
            {
                AioThermalGovernor.StateHot => 45,
                AioThermalGovernor.StateWarm => 65,
                _ => 88,
            };
        }
        else
        {
            keep = state switch
            {
                AioThermalGovernor.StateHot => 55,
                AioThermalGovernor.StateWarm => 75,
                _ => 100,
            };
        }

        if (targetedDelta > 0)
            keep = Math.Max(20, keep - targetedDelta * 12);
        else if (targetedDelta < 0)
            keep = Math.Min(100, keep + 12);

        return keep;
    }
}
