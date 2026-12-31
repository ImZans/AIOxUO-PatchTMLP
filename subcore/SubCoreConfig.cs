#nullable enable
using System;
using System.Text.Json;
using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.SubCore;

/// <summary>
/// Configuration for optional AIO SUB-CORE (d8300.aio.uo:sub_core).
/// Hosts secondary global optimizers separated out of AIO CORE (HalfResRT, BossPreload,
/// FrameSkipAntiSpiral) plus 5 optional UltraOptimizer v5.1.1.1 global engines.
/// Works seamlessly with AIO CORE or completely standalone.
/// </summary>
internal sealed class SubCoreConfig
{
    internal string Preset { get; private set; } = "balanced";
    internal bool PresetInheritedFromCore { get; private set; }
    internal bool CompanionMode { get; private set; } = true;
    internal string EffectResolution { get; private set; } = "auto"; // auto, off, 75, 50
    internal bool BossPreload { get; private set; } = true;
    internal bool CombatJitWarmup { get; private set; } = true;
    internal bool FrameSkipAntiSpiral { get; private set; }
    internal string VanillaParticleCap { get; private set; } = "auto"; // auto, off, balanced, low, minimal
    internal string HideDustMode { get; private set; } = "off"; // off, boss_only, always
    internal bool HideCombatText { get; private set; }
    internal bool FastPlainText { get; private set; } = true;
    internal bool EngineNpcLookupCache { get; private set; } = true;
    internal bool InterfaceLayerPace { get; private set; } = true;
    internal string OwnWeaponVisibility { get; private set; } = "full"; // full, reduced, minimal
    internal string MinionVisibility { get; private set; } = "full"; // full, reduced, minimal
    internal bool HideOtherPlayerProj { get; private set; }
    internal bool LogStatus { get; private set; } = true;

    internal bool IsPerformance => Preset == "performance";
    internal bool IsUltra => Preset is "ultra" or "low_end";
    internal bool IsLowEnd => Preset == "low_end";

    internal static SubCoreConfig Load(JsonElement settings)
    {
        var cfg = new SubCoreConfig();
        if (settings.ValueKind != JsonValueKind.Object)
        {
            cfg.Preset = AioHubSchema.ResolveEffectivePreset("follow_core", out bool inh);
            cfg.PresetInheritedFromCore = inh;
            cfg.CompanionMode = AioHubSchema.ResolveCompanionMode(true);
            if (cfg.IsLowEnd)
            {
                cfg.BossPreload = false;
                cfg.CombatJitWarmup = false;
            }
            return cfg;
        }

        string rawPreset = AioSettings.ReadChoice(settings, "preset", "follow_core", "follow_core", "balanced", "performance", "ultra", "low_end");
        cfg.Preset = AioHubSchema.ResolveEffectivePreset(rawPreset, out bool inherited);
        cfg.PresetInheritedFromCore = inherited;
        cfg.CompanionMode = AioHubSchema.ResolveCompanionMode(true);

        cfg.EffectResolution = AioSettings.ReadChoice(settings, "effectResolution", "auto", "auto", "off", "75", "50");
        cfg.BossPreload = AioSettings.ReadBool(settings, "bossPreload", !cfg.IsLowEnd);
        cfg.CombatJitWarmup = AioSettings.ReadBool(settings, "combatJitWarmup", !cfg.IsLowEnd);
        cfg.FrameSkipAntiSpiral = AioSettings.ReadBool(settings, "frameSkipAntiSpiral", false);
        cfg.VanillaParticleCap = AioSettings.ReadChoice(settings, "vanillaParticleCap", "auto", "auto", "off", "balanced", "low", "minimal");
        cfg.HideDustMode = AioSettings.ReadChoice(settings, "hideDustMode", "off", "off", "boss_only", "always");
        cfg.HideCombatText = AioSettings.ReadBool(settings, "hideCombatText", false);
        cfg.FastPlainText = AioSettings.ReadBool(settings, "fastPlainText", true);
        cfg.EngineNpcLookupCache = AioSettings.ReadBool(settings, "engineNpcLookupCache", true);
        cfg.InterfaceLayerPace = AioSettings.ReadBool(settings, "interfaceLayerPace", true);
        cfg.OwnWeaponVisibility = AioSettings.ReadChoice(settings, "ownWeaponVisibility", "full", "full", "reduced", "minimal");
        cfg.MinionVisibility = AioSettings.ReadChoice(settings, "minionVisibility", "full", "full", "reduced", "minimal");
        cfg.HideOtherPlayerProj = AioSettings.ReadBool(settings, "hideOtherPlayerProj", false);
        cfg.LogStatus = AioSettings.ReadBool(settings, "logStatus", true);

        if (cfg.IsLowEnd)
        {
            cfg.BossPreload = false;
            cfg.CombatJitWarmup = false;
        }

        return cfg;
    }

    internal int EffectiveVanillaParticleCap(int state, bool bossActive)
    {
        int baseCap = VanillaParticleCap switch
        {
            "off" => 0,
            "balanced" => 120,
            "low" => 65,
            "minimal" => 35,
            _ => IsLowEnd ? 40 : (IsUltra ? 65 : (IsPerformance ? 95 : 135)),
        };

        if (baseCap <= 0)
            return 0;

        if (state == AioThermalGovernor.StateHot)
            return Math.Max(20, (int)(baseCap * 0.55));
        if (state == AioThermalGovernor.StateWarm || bossActive)
            return Math.Max(28, (int)(baseCap * 0.75));
        return baseCap;
    }
}
