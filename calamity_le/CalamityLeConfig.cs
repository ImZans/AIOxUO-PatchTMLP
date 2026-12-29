#nullable enable
using System;
using System.Text.Json;
using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.CalamityLE;

internal sealed class CalamityLeConfig
{
    internal string LeProfile { get; private set; } = "ultra_4gb";
    internal int RamGuardThresholdMb { get; private set; } = 850;
    internal int MaxCalamityParticles { get; private set; } = 90;
    internal int MaxMetaballs { get; private set; } = 80;
    internal bool ForceAfterimagesOff { get; private set; } = true;
    internal string BossSkyMode { get; private set; } = "off";
    internal bool SkipForegroundHaze { get; private set; } = true;
    internal bool OptimizeCalamityConfig { get; private set; } = true;
    internal int LowEndGoreCap { get; private set; } = 20;
    internal bool LogStatus { get; private set; }

    internal bool CompanionMode { get; private set; } = true;
    internal int TargetFps { get; private set; } = 50;

    internal bool IsExtreme3Gb => LeProfile == "extreme_3gb";
    internal bool IsBalancedLe => LeProfile == "balanced_le";

    internal float CullMarginPx => IsExtreme3Gb ? 96f : (IsBalancedLe ? 150f : 120f);

    internal static CalamityLeConfig Load(JsonElement settings)
    {
        var cfg = new CalamityLeConfig();
        cfg.CompanionMode = AioHubSchema.ResolveCompanionMode(true);
        cfg.TargetFps = AioHubSchema.ResolveTargetFps(50);

        if (settings.ValueKind != JsonValueKind.Object)
            return cfg;

        cfg.LeProfile = AioSettings.ReadChoice(settings, "leProfile", "ultra_4gb", "ultra_4gb", "extreme_3gb", "balanced_le");

        int defRam = cfg.IsExtreme3Gb ? 720 : (cfg.IsBalancedLe ? 980 : 850);
        int defPrt = cfg.IsExtreme3Gb ? 55 : (cfg.IsBalancedLe ? 130 : 90);
        int defMb = cfg.IsExtreme3Gb ? 45 : (cfg.IsBalancedLe ? 120 : 80);
        int defGore = cfg.IsExtreme3Gb ? 10 : (cfg.IsBalancedLe ? 35 : 20);

        cfg.RamGuardThresholdMb = ReadIntWithLeDefault(settings, "ramGuardThresholdMb", defRam, 850, cfg.LeProfile, 600, 1400);
        cfg.MaxCalamityParticles = ReadIntWithLeDefault(settings, "maxCalamityParticles", defPrt, 90, cfg.LeProfile, 30, 250);
        cfg.MaxMetaballs = ReadIntWithLeDefault(settings, "maxMetaballs", defMb, 80, cfg.LeProfile, 20, 200);
        cfg.ForceAfterimagesOff = AioSettings.ReadBool(settings, "forceAfterimagesOff", true);
        cfg.BossSkyMode = AioSettings.ReadChoice(settings, "bossSkyMode", cfg.IsBalancedLe ? "adaptive" : "off", "off", "adaptive", "keep");
        cfg.SkipForegroundHaze = AioSettings.ReadBool(settings, "skipForegroundHaze", true);
        cfg.OptimizeCalamityConfig = AioSettings.ReadBool(settings, "optimizeCalamityConfig", true);
        cfg.LowEndGoreCap = ReadIntWithLeDefault(settings, "lowEndGoreCap", defGore, 20, cfg.LeProfile, 0, 80);
        cfg.LogStatus = AioSettings.ReadBool(settings, "logStatus", false);

        return cfg;
    }

    internal int EffectiveParticleBudget(int state)
    {
        int cap = MaxCalamityParticles;
        if (state == AioThermalGovernor.StateHot)
            cap = Math.Max(24, (int)(cap * (IsExtreme3Gb ? 0.45 : 0.55)));
        else if (state == AioThermalGovernor.StateWarm)
            cap = Math.Max(36, (int)(cap * (IsExtreme3Gb ? 0.65 : 0.75)));
        return cap;
    }

    internal int EffectiveParticleKeepPercent(int state)
    {
        if (IsExtreme3Gb)
        {
            return state switch
            {
                AioThermalGovernor.StateHot => 20,
                AioThermalGovernor.StateWarm => 35,
                _ => 50,
            };
        }

        if (IsBalancedLe)
        {
            return state switch
            {
                AioThermalGovernor.StateHot => 32,
                AioThermalGovernor.StateWarm => 55,
                _ => 75,
            };
        }

        // ultra_4gb
        return state switch
        {
            AioThermalGovernor.StateHot => 24,
            AioThermalGovernor.StateWarm => 42,
            _ => 60,
        };
    }

    internal int EffectiveMetaballCap(int state)
    {
        int cap = MaxMetaballs;
        if (state == AioThermalGovernor.StateHot)
            cap = Math.Max(16, (int)(cap * 0.45));
        else if (state == AioThermalGovernor.StateWarm)
            cap = Math.Max(24, (int)(cap * 0.70));
        return cap;
    }

    private static int ReadIntWithLeDefault(
        JsonElement settings,
        string key,
        int profileDefault,
        int manifestDefault,
        string profile,
        int min,
        int max)
    {
        int val = AioSettings.ReadInt(settings, key, profileDefault, min, max);
        if (profile != "ultra_4gb" && val == manifestDefault)
            return Math.Clamp(profileDefault, min, max);
        return val;
    }
}
