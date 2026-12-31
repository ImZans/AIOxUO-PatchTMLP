#nullable enable
using System;
using System.Text.Json;
using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.WotgLe;

/// <summary>
/// Configuration for Card #11 — AIO LEW: Low-End WOTG &amp; WoTM (d8300.aio.uo:wotg_lew).
/// Engineered for 4-8 GB RAM low-end / low-mid Android SoCs (Helio G85/G99, SD 460/680/720G,
/// Unisoc, Mali-G57, Adreno 610/618) playing Wrath of the Gods (NoxusBoss) and/or
/// Wrath of the Machines (WoTM) + Luminance.
/// </summary>
internal sealed class WotgLeConfig
{
    internal string LeProfile { get; private set; } = "ultra_low_mid"; // ultra_low_mid, extreme_4gb, balanced_le
    internal bool CompanionMode { get; private set; } = true;
    internal int TargetFps { get; private set; } = 45;

    internal bool RamGuard { get; private set; } = true;
    internal int GcThresholdMb { get; private set; } = 1150;
    internal bool LockModConfigs { get; private set; } = true;
    internal bool StripWotgShaders { get; private set; } = true;
    internal bool StripWotmFx { get; private set; } = true;
    internal int CosmicFractalSize { get; private set; } = 256;
    internal string BossSkyMode { get; private set; } = "off"; // off, adaptive, keep
    internal int LumParticleCap { get; private set; } = 180;
    internal int LumMetaballCap { get; private set; } = 48;
    internal bool LogStatus { get; private set; } = true;

    internal bool IsExtreme4Gb => LeProfile == "extreme_4gb";
    internal bool IsBalancedLe => LeProfile == "balanced_le";

    internal float CullMarginPx => IsExtreme4Gb ? 85f : (IsBalancedLe ? 140f : 110f);
    internal int LowEndGoreCap => IsExtreme4Gb ? 16 : (IsBalancedLe ? 40 : 28);

    internal static WotgLeConfig Load(JsonElement settings)
    {
        var cfg = new WotgLeConfig();
        cfg.CompanionMode = AioHubSchema.ResolveCompanionMode(true);
        cfg.TargetFps = AioHubSchema.ResolveTargetFps(45);

        if (settings.ValueKind != JsonValueKind.Object)
            return cfg;

        cfg.LeProfile = AioSettings.ReadChoice(settings, "leProfile", "ultra_low_mid", "ultra_low_mid", "extreme_4gb", "balanced_le");

        int defGc = cfg.IsExtreme4Gb ? 900 : (cfg.IsBalancedLe ? 1300 : 1150);
        int defCosmic = cfg.IsExtreme4Gb ? 128 : (cfg.IsBalancedLe ? 512 : 256);
        int defPrt = cfg.IsExtreme4Gb ? 110 : (cfg.IsBalancedLe ? 260 : 180);
        int defMb = cfg.IsExtreme4Gb ? 32 : (cfg.IsBalancedLe ? 72 : 48);
        string defSky = cfg.IsBalancedLe ? "adaptive" : "off";

        cfg.RamGuard = AioSettings.ReadBool(settings, "ramGuard", true);
        cfg.GcThresholdMb = ReadIntWithProfileDefault(settings, "gcThresholdMb", defGc, 1150, cfg.LeProfile, 700, 1800);
        cfg.LockModConfigs = AioSettings.ReadBool(settings, "lockModConfigs", true);
        cfg.StripWotgShaders = AioSettings.ReadBool(settings, "stripWotgShaders", true);
        cfg.StripWotmFx = AioSettings.ReadBool(settings, "stripWotmFx", true);
        cfg.CosmicFractalSize = ReadIntWithProfileDefault(settings, "cosmicFractalSize", defCosmic, 256, cfg.LeProfile, 0, 512);
        cfg.BossSkyMode = ReadChoiceWithProfileDefault(settings, "bossSkyMode", defSky, "off", cfg.LeProfile, "off", "adaptive", "keep");
        cfg.LumParticleCap = ReadIntWithProfileDefault(settings, "lumParticleCap", defPrt, 180, cfg.LeProfile, 40, 500);
        cfg.LumMetaballCap = ReadIntWithProfileDefault(settings, "lumMetaballCap", defMb, 48, cfg.LeProfile, 16, 160);
        cfg.LogStatus = AioSettings.ReadBool(settings, "logStatus", true);

        return cfg;
    }

    internal int EffectiveParticleCap(int thermalState)
    {
        int cap = LumParticleCap;
        if (thermalState == AioThermalGovernor.StateHot)
            return Math.Max(36, (int)(cap * 0.55));
        if (thermalState == AioThermalGovernor.StateWarm)
            return Math.Max(48, (int)(cap * 0.75));
        return cap;
    }

    internal int EffectiveMetaballCap(int thermalState)
    {
        int cap = LumMetaballCap;
        if (thermalState == AioThermalGovernor.StateHot)
            return Math.Max(14, (int)(cap * 0.55));
        if (thermalState == AioThermalGovernor.StateWarm)
            return Math.Max(20, (int)(cap * 0.75));
        return cap;
    }

    private static int ReadIntWithProfileDefault(
        JsonElement settings, string key, int profileDefault, int manifestDefault, string profile, int min, int max)
    {
        int raw = AioSettings.ReadInt(settings, key, profileDefault, min, max);
        if (profile != "ultra_low_mid" && raw == manifestDefault)
            return Math.Clamp(profileDefault, min, max);
        return raw;
    }

    private static string ReadChoiceWithProfileDefault(
        JsonElement settings, string key, string profileDefault, string manifestDefault, string profile, params string[] allowed)
    {
        string raw = AioSettings.ReadChoice(settings, key, profileDefault, allowed);
        if (profile != "ultra_low_mid" && string.Equals(raw, manifestDefault, StringComparison.OrdinalIgnoreCase))
            return profileDefault;
        return raw;
    }
}
