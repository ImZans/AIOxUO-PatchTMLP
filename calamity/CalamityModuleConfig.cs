#nullable enable
using System;
using System.Text.Json;
using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Calamity;

internal sealed class CalamityModuleConfig
{
    internal string Preset { get; private set; } = "balanced";
    internal bool InheritedPreset { get; private set; }
    internal bool CompanionMode { get; private set; } = true;
    internal int TargetFps { get; private set; } = 58;

    internal bool DogZeroLinq { get; private set; } = true;
    internal bool CalamityEngineOpt { get; private set; } = true;
    internal bool SyncClientConfig { get; private set; } = true;
    internal string AfterimageMode { get; private set; } = "adaptive";
    internal int MaxCalamityParticles { get; private set; } = 320;
    internal bool OffscreenParticleCull { get; private set; } = true;
    internal int MetaballCap { get; private set; } = 400;
    internal bool MetaballHalfRate { get; private set; } = true;
    internal bool WormSmokeOptimize { get; private set; } = true;
    internal string DecorativeSkyMode { get; private set; } = "adaptive";
    internal string InfernumOptMode { get; private set; } = "auto"; // auto, aggressive, off
    internal bool LogStatus { get; private set; }

    internal bool IsQuality => false;
    internal bool IsPerformance => Preset == "performance";
    internal bool IsUltra => Preset is "ultra" or "low_end";
    internal bool IsLowEnd => Preset == "low_end";

    internal float ParticleCullMargin => IsLowEnd ? 110f : (IsUltra ? 140f : (IsPerformance ? 180f : 220f));
    internal float DustCullMargin => ParticleCullMargin;

    internal static CalamityModuleConfig Load(JsonElement settings)
    {
        var cfg = new CalamityModuleConfig();
        cfg.CompanionMode = AioHubSchema.ResolveCompanionMode(true);
        cfg.TargetFps = AioHubSchema.ResolveTargetFps(58);

        string rawPreset = AioSettings.ReadChoice(settings, "preset", "follow_core", "follow_core", "balanced", "performance", "ultra", "low_end");
        cfg.Preset = AioHubSchema.ResolveEffectivePreset(rawPreset, out bool inherited);
        cfg.InheritedPreset = inherited;

        cfg.DogZeroLinq = AioSettings.ReadBool(settings, "dogZeroLinq", true);
        cfg.CalamityEngineOpt = AioSettings.ReadBool(settings, "calamityEngineOpt", true);
        cfg.SyncClientConfig = AioSettings.ReadBool(settings, "syncClientConfig", true);
        cfg.AfterimageMode = AioSettings.ReadChoice(settings, "afterimageMode", "adaptive", "adaptive", "half", "minimal", "off", "vanilla");
        cfg.MaxCalamityParticles = AioSettings.ReadInt(settings, "maxCalamityParticles", 320, 60, 1000);
        cfg.OffscreenParticleCull = AioSettings.ReadBool(settings, "offscreenParticleCull", true);
        cfg.MetaballCap = AioSettings.ReadInt(settings, "metaballCap", 400, 60, 800);
        cfg.MetaballHalfRate = AioSettings.ReadBool(settings, "metaballHalfRate", true);
        cfg.WormSmokeOptimize = AioSettings.ReadBool(settings, "wormSmokeOptimize", true);
        cfg.DecorativeSkyMode = AioSettings.ReadChoice(settings, "decorativeSkyMode", "adaptive", "adaptive", "always_off", "keep");
        cfg.InfernumOptMode = AioSettings.ReadChoice(settings, "infernumOptMode", "auto", "auto", "aggressive", "off");
        cfg.LogStatus = AioSettings.ReadBool(settings, "logStatus", false);

        if (cfg.IsLowEnd)
        {
            cfg.MaxCalamityParticles = Math.Min(cfg.MaxCalamityParticles, 140);
            cfg.MetaballCap = Math.Min(cfg.MetaballCap, 160);
        }
        else if (cfg.IsUltra)
        {
            cfg.MaxCalamityParticles = Math.Min(cfg.MaxCalamityParticles, 200);
            cfg.MetaballCap = Math.Min(cfg.MetaballCap, 240);
        }
        else if (cfg.IsPerformance)
        {
            cfg.MaxCalamityParticles = Math.Min(cfg.MaxCalamityParticles, 260);
            cfg.MetaballCap = Math.Min(cfg.MetaballCap, 320);
        }

        return cfg;
    }

    internal int EffectiveParticleBudget(int state, int targetedDelta = 0, bool lowEndStacked = false)
    {
        int cap = lowEndStacked ? Math.Min(MaxCalamityParticles, 90) : MaxCalamityParticles;
        if (state == AioThermalGovernor.StateHot)
            cap = Math.Max(45, (int)(cap * (IsLowEnd || lowEndStacked ? 0.42 : 0.52)));
        else if (state == AioThermalGovernor.StateWarm)
            cap = Math.Max(65, (int)(cap * (IsLowEnd || lowEndStacked ? 0.65 : 0.75)));

        if (targetedDelta > 0)
            cap = Math.Max(45, (int)(cap * (targetedDelta >= 2 ? 0.75 : 0.86)));
        else if (targetedDelta < 0 && !lowEndStacked)
            cap = Math.Min(MaxCalamityParticles, (int)(cap * 1.12));

        return cap;
    }

    internal int EffectiveMetaballBudget(bool lowEndStacked)
        => lowEndStacked ? Math.Min(MetaballCap, 80) : MetaballCap;

    internal int EffectiveParticleKeepPercent(int state, int targetedDelta = 0, bool lowEndStacked = false)
    {
        int keep;
        if (IsLowEnd || lowEndStacked)
        {
            keep = state switch
            {
                AioThermalGovernor.StateHot => 28,
                AioThermalGovernor.StateWarm => 48,
                _ => 65,
            };
        }
        else if (IsUltra)
        {
            keep = state switch
            {
                AioThermalGovernor.StateHot => 35,
                AioThermalGovernor.StateWarm => 58,
                _ => 80,
            };
        }
        else if (IsPerformance)
        {
            keep = state switch
            {
                AioThermalGovernor.StateHot => 45,
                AioThermalGovernor.StateWarm => 68,
                _ => 90,
            };
        }
        else
        {
            keep = state switch
            {
                AioThermalGovernor.StateHot => 55,
                AioThermalGovernor.StateWarm => 78,
                _ => 100,
            };
        }

        if (targetedDelta > 0)
            keep = Math.Max(20, keep - targetedDelta * 12);
        else if (targetedDelta < 0 && !lowEndStacked)
            keep = Math.Min(100, keep + 10);

        return keep;
    }
}
