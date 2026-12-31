#nullable enable
using System;
using System.Text.Json;
using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.FargoLe;

/// <summary>
/// Configuration for AIO LEF: Low-End Fargo's Survival Module (3-4 GB RAM) (d8300.aio.uo:fargo_lef).
/// Engineered for 3-4 GB RAM Android phones running Fargo's Souls + Calamity-Fargo DLC (FargowiltasCrossmod):
/// - 3 survival profiles: extreme_3gb, ultra_4gb, balanced_le.
/// - Publishes FlagLowEndFargoActive &amp; FlagDisablePreload so AIO SUB-CORE never pre-bloats RAM.
/// - Atomically coordinates LowRamGuard ownership with AIO LEC (zero double GC trims when both are ON!).
/// </summary>
internal sealed class FargoLeConfig
{
    internal string LeProfile { get; private set; } = "ultra_4gb"; // extreme_3gb, ultra_4gb, balanced_le
    internal bool CompanionMode { get; private set; } = true;
    internal int TargetFps { get; private set; } = 50;

    internal bool RamGuard { get; private set; } = true;
    internal int RamGuardThresholdMb { get; private set; } = 850;
    internal bool LockFargoClientConfig { get; private set; } = true;
    internal bool DirectRenderTrail { get; private set; } = true;
    internal bool CutTilesGuard { get; private set; } = true;
    internal string FargoSkyMode { get; private set; } = "off"; // off, boss_only, keep
    internal bool FargoDlcStrip { get; private set; } = true;
    internal int MaxFargoParticles { get; private set; } = 80;
    internal int MaxFargoMetaballs { get; private set; } = 32;
    internal bool LogStatus { get; private set; } = true;

    internal bool IsExtreme3Gb => LeProfile == "extreme_3gb";
    internal bool IsBalancedLe => LeProfile == "balanced_le";
    internal int ProfileCode => IsExtreme3Gb ? 3 : (IsBalancedLe ? 1 : 2);
    internal float CullMarginPx => IsExtreme3Gb ? 85f : (IsBalancedLe ? 140f : 110f);
    internal int MaxCutTilesPerTick => IsExtreme3Gb ? 3 : 4;
    internal int LowEndGoreCap => IsExtreme3Gb ? 12 : (IsBalancedLe ? 30 : 20);

    internal static FargoLeConfig Load(JsonElement settings)
    {
        var cfg = new FargoLeConfig();
        cfg.CompanionMode = AioHubSchema.ResolveCompanionMode(true);
        cfg.TargetFps = AioHubSchema.ResolveTargetFps(50);

        if (settings.ValueKind != JsonValueKind.Object)
            return cfg;

        cfg.LeProfile = AioSettings.ReadChoice(settings, "leProfile", "ultra_4gb", "extreme_3gb", "ultra_4gb", "balanced_le");

        int defThr = cfg.IsExtreme3Gb ? 720 : (cfg.IsBalancedLe ? 950 : 850);
        int defPrt = cfg.IsExtreme3Gb ? 40 : (cfg.IsBalancedLe ? 140 : 80);
        int defMb = cfg.IsExtreme3Gb ? 18 : (cfg.IsBalancedLe ? 50 : 32);
        string defSky = cfg.IsBalancedLe ? "boss_only" : "off";

        cfg.RamGuard = AioSettings.ReadBool(settings, "ramGuard", true);
        cfg.RamGuardThresholdMb = AioSettings.ReadInt(settings, "gcThresholdMb", defThr, 500, 1800);
        cfg.LockFargoClientConfig = AioSettings.ReadBool(settings, "lockFargoClientConfig", true);
        cfg.DirectRenderTrail = AioSettings.ReadBool(settings, "directRenderTrail", true);
        cfg.CutTilesGuard = AioSettings.ReadBool(settings, "cutTilesGuard", true);
        cfg.FargoSkyMode = AioSettings.ReadChoice(settings, "fargoSkyMode", defSky, "off", "boss_only", "keep");
        cfg.FargoDlcStrip = AioSettings.ReadBool(settings, "fargoDlcStrip", true);
        cfg.MaxFargoParticles = AioSettings.ReadInt(settings, "fargoParticleCap", defPrt, 20, 400);
        cfg.MaxFargoMetaballs = AioSettings.ReadInt(settings, "fargoMetaballCap", defMb, 8, 120);
        cfg.LogStatus = AioSettings.ReadBool(settings, "logStatus", true);

        return cfg;
    }

    internal int EffectiveParticleCap(int state)
    {
        if (state == AioThermalGovernor.StateHot)
            return Math.Max(16, (int)(MaxFargoParticles * 0.50));
        if (state == AioThermalGovernor.StateWarm)
            return Math.Max(24, (int)(MaxFargoParticles * 0.72));
        return MaxFargoParticles;
    }

    internal int EffectiveMetaballCap(int state)
    {
        if (state == AioThermalGovernor.StateHot)
            return Math.Max(8, (int)(MaxFargoMetaballs * 0.50));
        if (state == AioThermalGovernor.StateWarm)
            return Math.Max(12, (int)(MaxFargoMetaballs * 0.72));
        return MaxFargoMetaballs;
    }
}
