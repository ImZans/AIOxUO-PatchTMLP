#nullable enable
using System;
using System.Text.Json;
using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Catalyst;

internal sealed class CatalystModuleConfig
{
    internal string Preset { get; private set; } = "balanced";
    internal bool InheritedPreset { get; private set; }
    internal bool CompanionMode { get; private set; } = true;
    internal int TargetFps { get; private set; } = 56;

    internal bool NebulaIdleSkip { get; private set; } = true;
    internal string BossSkyMode { get; private set; } = "adaptive";
    internal string FilterMode { get; private set; } = "adaptive";
    internal int CatalystDustPercent { get; private set; } = 60;
    internal int MaxCatalystParticles { get; private set; } = 220;
    internal string IntergelacticRingMode { get; private set; } = "light";
    internal bool FixRenderTargetLeak { get; private set; } = true;
    internal bool OptimizeModConfig { get; private set; } = true;
    internal bool LogStatus { get; private set; }

    internal bool IsPerformance => Preset == "performance";
    internal bool IsUltra => Preset is "ultra" or "low_end";
    internal bool IsLowEnd => Preset == "low_end";
    internal float CullMarginPx => IsLowEnd ? 120f : (IsUltra ? 150f : (IsPerformance ? 180f : 220f));

    internal static CatalystModuleConfig Load(JsonElement settings)
    {
        var cfg = new CatalystModuleConfig();
        cfg.CompanionMode = AioHubSchema.ResolveCompanionMode(true);
        cfg.TargetFps = AioHubSchema.ResolveTargetFps(56);

        string rawPreset = AioSettings.ReadChoice(settings, "preset", "follow_core", "follow_core", "balanced", "performance", "ultra", "low_end");
        cfg.Preset = AioHubSchema.ResolveEffectivePreset(rawPreset, out bool inherited);
        cfg.InheritedPreset = inherited;

        cfg.NebulaIdleSkip = AioSettings.ReadBool(settings, "nebulaIdleSkip", true);
        cfg.BossSkyMode = AioSettings.ReadChoice(settings, "bossSkyMode", "adaptive", "adaptive", "off", "full");
        cfg.FilterMode = AioSettings.ReadChoice(settings, "filterMode", "adaptive", "adaptive", "off", "full");
        cfg.CatalystDustPercent = AioSettings.ReadInt(settings, "catalystDustPercent", 60, 10, 100);
        cfg.MaxCatalystParticles = AioSettings.ReadInt(settings, "maxCatalystParticles", 220, 40, 1000);
        cfg.IntergelacticRingMode = AioSettings.ReadChoice(settings, "intergelacticRingMode", "light", "light", "hide_visual", "keep");
        cfg.FixRenderTargetLeak = AioSettings.ReadBool(settings, "fixRenderTargetLeak", true);
        cfg.OptimizeModConfig = AioSettings.ReadBool(settings, "optimizeModConfig", true);
        cfg.LogStatus = AioSettings.ReadBool(settings, "logStatus", false);

        if (cfg.IsLowEnd)
        {
            cfg.CatalystDustPercent = Math.Min(cfg.CatalystDustPercent, 28);
            cfg.MaxCatalystParticles = Math.Min(cfg.MaxCatalystParticles, 90);
        }
        else if (cfg.IsUltra)
        {
            cfg.CatalystDustPercent = Math.Min(cfg.CatalystDustPercent, 35);
            cfg.MaxCatalystParticles = Math.Min(cfg.MaxCatalystParticles, 120);
        }
        else if (cfg.IsPerformance)
        {
            cfg.CatalystDustPercent = Math.Min(cfg.CatalystDustPercent, 48);
            cfg.MaxCatalystParticles = Math.Min(cfg.MaxCatalystParticles, 170);
        }

        return cfg;
    }

    internal int EffectiveParticleBudget(int state, bool astra)
    {
        int cap = MaxCatalystParticles;
        if (state == AioThermalGovernor.StateHot)
            cap = Math.Max(40, (int)(cap * (IsLowEnd ? 0.35 : 0.48)));
        else if (state == AioThermalGovernor.StateWarm || astra)
            cap = Math.Max(60, (int)(cap * 0.72));
        return cap;
    }
}
