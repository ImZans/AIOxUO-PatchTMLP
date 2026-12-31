#nullable enable
using System;
using System.Text.Json;
using System.Threading;
using Dimensity8300AIO.Shared;
using Terraria;
using Terraria.ModLoader;

namespace Dimensity8300AIO.Wotg;

/// <summary>
/// Configuration container for AIO Module 4 (Wrath of the Gods + Luminance).
/// Supports master preset inheritance ("follow_core") as well as per-module overrides.
/// </summary>
internal sealed class WotgPerfConfig
{
    internal string Preset { get; private set; } = "balanced";
    internal bool InheritedPreset { get; private set; }
    internal bool CompanionMode { get; private set; } = true;

    internal bool IsUltra => Preset is "ultra" or "low_end";
    internal bool IsLowEnd => Preset == "low_end";
    internal bool IsQuality => false;

    internal int CosmicFractalSize { get; private set; } = 1024;
    internal string TileTargetMode { get; private set; } = "smart";
    internal string FastParticleMode { get; private set; } = "adaptive";
    internal string MistRaymarchMode { get; private set; } = "half";
    internal string ScreenDistortionMode { get; private set; } = "adaptive";
    internal string ScreenFilterMode { get; private set; } = "adaptive";
    internal int MaxLuminanceParticles { get; private set; } = 700;
    internal int MetaballHz { get; private set; } = 30;
    internal int MaxMetaballParticles { get; private set; } = 140;
    internal string BossSkyMode { get; private set; } = "adaptive";
    internal float NamelessSkyScale { get; private set; } = 0.45f;
    internal string WotmFxMode { get; private set; } = "adaptive"; // adaptive, minimal, off
    internal bool OptimizeModConfigs { get; private set; } = true;
    internal bool FixRenderTargetLeak { get; private set; } = true;
    internal bool TerminusCrashGuard { get; private set; } = true;
    internal int TargetFps { get; private set; } = 56;
    internal bool LogStatus { get; private set; }

    internal static WotgPerfConfig Load(JsonElement settings)
    {
        var cfg = new WotgPerfConfig();
        cfg.CompanionMode = AioHubSchema.ResolveCompanionMode(true);
        cfg.TargetFps = AioHubSchema.ResolveTargetFps(56);

        string rawPreset = AioSettings.ReadChoice(settings, "preset", "follow_core", "follow_core", "balanced", "performance", "ultra", "low_end");
        cfg.Preset = AioHubSchema.ResolveEffectivePreset(rawPreset, out bool inherited);
        cfg.InheritedPreset = inherited;

        int defCosmic = 1024;
        string defTile = "smart";
        string defFast = "adaptive";
        string defMist = "half";
        string defDistort = "adaptive";
        string defFilter = "adaptive";
        int defMaxPrt = 700;
        int defMbHz = 30;
        int defMaxMb = 140;
        string defSky = "adaptive";
        int defSkyScalePct = 45;
        string defWotm = "adaptive";

        if (cfg.IsLowEnd)
        {
            defCosmic = 512;
            defTile = "off";
            defFast = "aggressive";
            defMist = "off";
            defDistort = "off";
            defFilter = "minimal";
            defMaxPrt = 220;
            defMbHz = 20;
            defMaxMb = 50;
            defSky = "off";
            defSkyScalePct = 30;
            defWotm = "minimal";
        }
        else if (cfg.IsUltra)
        {
            defCosmic = 512;
            defTile = "off";
            defFast = "aggressive";
            defMist = "off";
            defDistort = "off";
            defFilter = "minimal";
            defMaxPrt = 280;
            defMbHz = 20;
            defMaxMb = 60;
            defSky = "off";
            defSkyScalePct = 35;
            defWotm = "minimal";
        }
        else if (cfg.Preset == "performance")
        {
            defCosmic = 768;
            defTile = "smart";
            defFast = "adaptive";
            defMist = "half";
            defDistort = "adaptive";
            defFilter = "adaptive";
            defMaxPrt = 480;
            defMbHz = 20;
            defMaxMb = 100;
            defSky = "adaptive";
            defSkyScalePct = 40;
            defWotm = "adaptive";
        }

        cfg.CosmicFractalSize = AioSettings.ReadIntWithPresetDefault(settings, "cosmicFractalSize", defCosmic, 1024, cfg.Preset, 0, 3072);
        cfg.TileTargetMode = AioSettings.ReadChoiceWithPresetDefault(settings, "tileTargetMode", defTile, "smart", cfg.Preset, "smart", "off", "full");
        cfg.FastParticleMode = AioSettings.ReadChoiceWithPresetDefault(settings, "fastParticleMode", defFast, "adaptive", cfg.Preset, "adaptive", "aggressive", "cache_only");
        cfg.MistRaymarchMode = AioSettings.ReadChoiceWithPresetDefault(settings, "mistRaymarchMode", defMist, "half", cfg.Preset, "half", "off", "full");
        cfg.ScreenDistortionMode = AioSettings.ReadChoiceWithPresetDefault(settings, "screenDistortionMode", defDistort, "adaptive", cfg.Preset, "adaptive", "off", "full");
        cfg.ScreenFilterMode = AioSettings.ReadChoiceWithPresetDefault(settings, "screenFilterMode", defFilter, "adaptive", cfg.Preset, "adaptive", "minimal", "full");
        cfg.MaxLuminanceParticles = AioSettings.ReadIntWithPresetDefault(settings, "maxLuminanceParticles", defMaxPrt, 700, cfg.Preset, 100, 2500);
        cfg.MetaballHz = AioSettings.ReadIntWithPresetDefault(settings, "metaballHz", defMbHz, 30, cfg.Preset, 15, 60);
        cfg.MaxMetaballParticles = AioSettings.ReadIntWithPresetDefault(settings, "maxMetaballParticles", defMaxMb, 140, cfg.Preset, 30, 500);
        cfg.BossSkyMode = AioSettings.ReadChoiceWithPresetDefault(settings, "bossSkyMode", defSky, "adaptive", cfg.Preset, "adaptive", "off", "full");
        cfg.WotmFxMode = AioSettings.ReadChoiceWithPresetDefault(settings, "wotmFxMode", defWotm, "adaptive", cfg.Preset, "adaptive", "minimal", "off");

        int skyPct = AioSettings.ReadIntWithPresetDefault(settings, "namelessSkyScalePercent", defSkyScalePct, 45, cfg.Preset, 25, 56);
        cfg.NamelessSkyScale = Math.Clamp(skyPct / 100f, 0.25f, 0.56f);

        cfg.OptimizeModConfigs = AioSettings.ReadBool(settings, "optimizeModConfigs", true);
        cfg.FixRenderTargetLeak = AioSettings.ReadBool(settings, "fixRenderTargetLeak", true);
        cfg.TerminusCrashGuard = AioSettings.ReadBool(settings, "terminusCrashGuard", true);
        cfg.LogStatus = AioSettings.ReadBool(settings, "logStatus", false);

        return cfg;
    }

    internal void ApplyLewTightening()
    {
        CosmicFractalSize = Math.Min(CosmicFractalSize, 256);
        TileTargetMode = "off";
        FastParticleMode = "aggressive";
        MistRaymarchMode = "off";
        ScreenDistortionMode = "off";
        ScreenFilterMode = "minimal";
        MaxLuminanceParticles = Math.Min(MaxLuminanceParticles, 180);
        MetaballHz = Math.Min(MetaballHz, 20);
        MaxMetaballParticles = Math.Min(MaxMetaballParticles, 48);
        BossSkyMode = "off";
        NamelessSkyScale = Math.Min(NamelessSkyScale, 0.25f);
        if (WotmFxMode != "off")
            WotmFxMode = "minimal";
    }
}

/// <summary>
/// Lightweight zero-hook thermal &amp; WOTG-boss state proxy fed directly from AioHubClient
/// (ZERO Main.DoDraw detour and ZERO duplicate Main.DoUpdateInWorld hook).
/// </summary>
internal sealed class WotgThermalGovernor
{
    internal const int StateCool = AioThermalGovernor.StateCool;
    internal const int StateWarm = AioThermalGovernor.StateWarm;
    internal const int StateHot = AioThermalGovernor.StateHot;

    private int state;
    private bool bossActive;
    private bool wotgBossActive;
    private int hostileProjectiles;
    private double estimatedFps = 60.0;
    private double smoothedFrameMs = 16.67;
    private ulong lastWotgSampleTick;
    private bool sampled;

    internal int State => Volatile.Read(ref state);
    internal double SmoothedFrameMs => smoothedFrameMs;
    internal double EstimatedFps => estimatedFps;
    internal bool IsBossActive => bossActive;
    internal bool IsWotgBossActive => wotgBossActive;
    internal int HostileProjectileCount => hostileProjectiles;
    internal bool IsBulletHell => hostileProjectiles >= 36;
    internal bool UsingRenderFps => true;

    internal void UpdateFromHub(int hubState, bool hubBoss, int hubHostile, double fps, double frameMs, ulong tick)
    {
        Volatile.Write(ref state, hubState);
        bossActive = hubBoss;
        hostileProjectiles = hubHostile;
        estimatedFps = fps;
        smoothedFrameMs = frameMs;

        if (!hubBoss)
        {
            wotgBossActive = false;
            return;
        }

        if (sampled && tick - lastWotgSampleTick < 15UL)
            return;

        sampled = true;
        lastWotgSampleTick = tick;

        bool foundWotg = false;
        NPC[]? npcs = Main.npc;
        if (npcs is not null)
        {
            int limit = Math.Min(Main.maxNPCs, npcs.Length);
            for (int i = 0; i < limit; i++)
            {
                NPC? n = npcs[i];
                if (n is null || !n.active || n.ModNPC is null)
                    continue;
                if (string.Equals(n.ModNPC.Mod?.Name, "NoxusBoss", StringComparison.OrdinalIgnoreCase) && n.boss)
                {
                    foundWotg = true;
                    break;
                }
            }
        }
        wotgBossActive = foundWotg;
    }

    internal void Reset()
    {
        Volatile.Write(ref state, StateCool);
        bossActive = false;
        wotgBossActive = false;
        hostileProjectiles = 0;
        estimatedFps = 60.0;
        smoothedFrameMs = 16.67;
        sampled = false;
        lastWotgSampleTick = 0;
    }
}
