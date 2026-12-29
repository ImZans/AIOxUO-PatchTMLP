#nullable enable
using System;
using System.Text.Json;
using System.Threading;
using Dimensity8300AIO.Shared;
using Terraria;
using Terraria.ModLoader;

namespace Dimensity8300AIO.Fargo;

/// <summary>
/// Configuration container for AIO Module 5 (Fargo's Souls + Daybreak).
/// Supports master preset inheritance ("follow_core") and independent per-module tuning.
/// </summary>
internal sealed class FargoPerfConfig
{
    internal string Preset { get; private set; } = "balanced";
    internal bool InheritedPreset { get; private set; }
    internal bool CompanionMode { get; private set; } = true;

    internal bool IsUltra => Preset is "ultra" or "low_end";
    internal bool IsLowEnd => Preset == "low_end";
    internal bool IsQuality => false;

    internal string DirectTrailsMode { get; private set; } = "direct";
    internal bool RegularParticleDirectDraw { get; private set; } = true;
    internal int MaxFargoParticles { get; private set; } = 600;
    internal string MetaballMode { get; private set; } = "adaptive";
    internal int MaxMetaballParticles { get; private set; } = 120;
    internal string CutTilesMode { get; private set; } = "adaptive";
    internal string BossFxRtMode { get; private set; } = "adaptive";
    internal string GlowOverdrawMode { get; private set; } = "adaptive";
    internal string BossSkyMode { get; private set; } = "adaptive";
    internal string ScreenFilterMode { get; private set; } = "adaptive";
    internal bool OptimizeClientConfig { get; private set; } = true;
    internal bool FixRenderTargetLeak { get; private set; } = true;
    internal int TargetFps { get; private set; } = 56;
    internal bool LogStatus { get; private set; }

    internal int MaxTrailSmoothingSegments => IsLowEnd ? 2 : (IsUltra ? 2 : (Preset == "performance" ? 3 : 4));

    internal static FargoPerfConfig Load(JsonElement settings)
    {
        var cfg = new FargoPerfConfig();
        cfg.CompanionMode = AioHubSchema.ResolveCompanionMode(true);
        cfg.TargetFps = AioHubSchema.ResolveTargetFps(56);

        string rawPreset = AioSettings.ReadChoice(settings, "preset", "follow_core", "follow_core", "balanced", "performance", "ultra", "low_end");
        cfg.Preset = AioHubSchema.ResolveEffectivePreset(rawPreset, out bool inherited);
        cfg.InheritedPreset = inherited;

        string defDirectTrails = "direct";
        bool defRegDirect = true;
        int defMaxPrt = 600;
        string defMbMode = "adaptive";
        int defMaxMb = 120;
        string defCut = "adaptive";
        string defFxRt = "adaptive";
        string defGlow = "adaptive";
        string defSky = "adaptive";
        string defFilter = "adaptive";

        if (cfg.IsLowEnd)
        {
            defMaxPrt = 200;
            defMbMode = "minimal";
            defMaxMb = 40;
            defCut = "off";
            defFxRt = "off";
            defGlow = "off";
            defSky = "off";
            defFilter = "minimal";
        }
        else if (cfg.IsUltra)
        {
            defMaxPrt = 250;
            defMbMode = "minimal";
            defMaxMb = 50;
            defCut = "off";
            defFxRt = "off";
            defGlow = "off";
            defSky = "off";
            defFilter = "minimal";
        }
        else if (cfg.Preset == "performance")
        {
            defMaxPrt = 420;
            defMbMode = "adaptive";
            defMaxMb = 90;
        }

        cfg.DirectTrailsMode = AioSettings.ReadChoiceWithPresetDefault(settings, "directTrailsMode", defDirectTrails, "direct", cfg.Preset, "direct", "native");
        cfg.RegularParticleDirectDraw = AioSettings.ReadBool(settings, "regularParticleDirectDraw", defRegDirect);
        cfg.MaxFargoParticles = AioSettings.ReadIntWithPresetDefault(settings, "maxFargoParticles", defMaxPrt, 600, cfg.Preset, 100, 5000);
        cfg.MetaballMode = AioSettings.ReadChoiceWithPresetDefault(settings, "metaballMode", defMbMode, "adaptive", cfg.Preset, "adaptive", "minimal", "full");
        cfg.MaxMetaballParticles = AioSettings.ReadIntWithPresetDefault(settings, "maxMetaballParticles", defMaxMb, 120, cfg.Preset, 25, 500);
        cfg.CutTilesMode = AioSettings.ReadChoiceWithPresetDefault(settings, "cutTilesMode", defCut, "adaptive", cfg.Preset, "adaptive", "off", "full");
        cfg.BossFxRtMode = AioSettings.ReadChoiceWithPresetDefault(settings, "bossFxRtMode", defFxRt, "adaptive", cfg.Preset, "adaptive", "off", "full");
        cfg.GlowOverdrawMode = AioSettings.ReadChoiceWithPresetDefault(settings, "glowOverdrawMode", defGlow, "adaptive", cfg.Preset, "adaptive", "off", "full");
        cfg.BossSkyMode = AioSettings.ReadChoiceWithPresetDefault(settings, "bossSkyMode", defSky, "adaptive", cfg.Preset, "adaptive", "off", "full");
        cfg.ScreenFilterMode = AioSettings.ReadChoiceWithPresetDefault(settings, "screenFilterMode", defFilter, "adaptive", cfg.Preset, "adaptive", "minimal", "full");

        cfg.OptimizeClientConfig = AioSettings.ReadBool(settings, "optimizeClientConfig", true);
        cfg.FixRenderTargetLeak = AioSettings.ReadBool(settings, "fixRenderTargetLeak", true);
        cfg.LogStatus = AioSettings.ReadBool(settings, "logStatus", false);

        return cfg;
    }
}

/// <summary>
/// Lightweight zero-hook thermal &amp; Fargo-boss state proxy fed directly from AioHubClient
/// (ZERO Main.DoDraw detour and ZERO duplicate Main.DoUpdateInWorld hook).
/// </summary>
internal sealed class FargoThermalGovernor
{
    internal const int StateCool = AioThermalGovernor.StateCool;
    internal const int StateWarm = AioThermalGovernor.StateWarm;
    internal const int StateHot = AioThermalGovernor.StateHot;

    private int state;
    private bool bossActive;
    private bool fargoBossActive;
    private int hostileProjectiles;
    private double estimatedFps = 60.0;
    private double smoothedFrameMs = 16.67;
    private ulong lastFargoSampleTick;
    private bool sampled;

    internal int State => Volatile.Read(ref state);
    internal double SmoothedFrameMs => smoothedFrameMs;
    internal double EstimatedFps => estimatedFps;
    internal bool IsBossActive => bossActive;
    internal bool IsFargoBossActive => fargoBossActive;
    internal int HostileProjectileCount => hostileProjectiles;
    internal bool IsBulletHell => hostileProjectiles >= 36;
    internal bool UsingRenderFps => true;

    internal static string StateName(int s) => s switch
    {
        StateHot => "HOT",
        StateWarm => "WARM",
        _ => "COOL",
    };

    internal void UpdateFromHub(int hubState, bool hubBoss, int hubHostile, double fps, double frameMs, ulong tick)
    {
        Volatile.Write(ref state, hubState);
        bossActive = hubBoss;
        hostileProjectiles = hubHostile;
        estimatedFps = fps;
        smoothedFrameMs = frameMs;

        if (!hubBoss)
        {
            fargoBossActive = false;
            return;
        }

        if (sampled && tick - lastFargoSampleTick < 15UL)
            return;

        sampled = true;
        lastFargoSampleTick = tick;

        bool foundFargo = false;
        NPC[]? npcs = Main.npc;
        if (npcs is not null)
        {
            int limit = Math.Min(Main.maxNPCs, npcs.Length);
            for (int i = 0; i < limit; i++)
            {
                NPC? n = npcs[i];
                if (n is null || !n.active || n.ModNPC is null)
                    continue;
                if (string.Equals(n.ModNPC.Mod?.Name, "FargowiltasSouls", StringComparison.OrdinalIgnoreCase) && n.boss)
                {
                    foundFargo = true;
                    break;
                }
            }
        }
        fargoBossActive = foundFargo;
    }

    internal void Reset()
    {
        Volatile.Write(ref state, StateCool);
        bossActive = false;
        fargoBossActive = false;
        hostileProjectiles = 0;
        estimatedFps = 60.0;
        smoothedFrameMs = 16.67;
        sampled = false;
        lastFargoSampleTick = 0;
    }
}
