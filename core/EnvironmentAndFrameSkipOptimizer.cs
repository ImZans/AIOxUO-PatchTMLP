#nullable enable
using System;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Terraria;

namespace Dimensity8300AIO.Core;

/// <summary>
/// Hook-free UO Environment Detail &amp; FrameSkip Anti-Spiral optimizer:
/// - Caps WaterfallManager.maxWaterfallCount, Main.maxClouds, Main.maxRain, and Main.numStars
///   dynamically under boss fights / thermal load (zero MonoMod hooks, cleanly restored on unload).
/// - Opt-in FrameSkip Anti-Spiral (default OFF): switches FrameSkipMode.On -&gt; Subtle only while
///   severe FPS drops happen and restores the player's original setting on recovery/unload.
/// Automatically yields completely when UltraOptimizer is installed alongside.
/// </summary>
internal sealed class EnvironmentAndFrameSkipOptimizer
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private bool yieldedToUO;
    private string envMode = "auto";
    private bool isUltraPreset;
    private bool isLowEndPreset;
    private bool frameSkipAntiSpiral;

    // Reflection bindings (version-safe across tML builds)
    private FieldInfo? waterfallManagerField;
    private FieldInfo? maxWaterfallCountField;
    private FieldInfo? currentMaxWaterfallField;
    private FieldInfo? maxCloudsField;
    private FieldInfo? maxRainField;
    private FieldInfo? numStarsField;
    private PropertyInfo? frameSkipModeProp;
    private object? frameSkipOnValue;
    private object? frameSkipSubtleValue;

    // Saved originals for guaranteed restore on unload
    private bool savedWaterfalls;
    private int origMaxWaterfalls;
    private bool savedClouds;
    private int origMaxClouds;
    private bool savedRain;
    private int origMaxRain;
    private bool savedStars;
    private int origNumStars;

    private bool savedFrameSkip;
    private object? origFrameSkipMode;
    private bool antiSpiralEngaged;
    private int hotTicksStreak;
    private int coolTicksStreak;

    internal bool EnvActive => !yieldedToUO && envMode != "keep";
    internal bool AntiSpiralActive => antiSpiralEngaged;

    internal void Bind(CoreConfig cfg, AioCompanion companion)
    {
        yieldedToUO = companion.YieldOverlappingToUO;
        envMode = cfg.EnvironmentDetail;
        isUltraPreset = cfg.IsUltra;
        isLowEndPreset = cfg.IsLowEnd;
        frameSkipAntiSpiral = cfg.FrameSkipAntiSpiral;

        if (yieldedToUO)
            return;

        ResolveFields();
    }

    internal string BuildBootSummary()
    {
        if (yieldedToUO)
            return "envCaps=yielded(UO)";
        return $"envCaps={envMode}, antiSpiral={(frameSkipAntiSpiral ? "opt-in" : "off")}";
    }

    private static FieldInfo? GetWritableIntField(Type type, string name)
    {
        FieldInfo? field = type.GetField(name, AnyFlags);
        if (field is null || field.IsLiteral || field.IsInitOnly || field.FieldType != typeof(int))
            return null;
        return field;
    }

    private void ResolveFields()
    {
        try
        {
            Type mainType = typeof(Main);
            waterfallManagerField = mainType.GetField("waterfallManager", AnyFlags);
            if (waterfallManagerField is not null)
            {
                Type wfType = waterfallManagerField.FieldType;
                maxWaterfallCountField = GetWritableIntField(wfType, "maxWaterfallCount");
                currentMaxWaterfallField = GetWritableIntField(wfType, "currentMax");
            }

            maxCloudsField = GetWritableIntField(mainType, "maxClouds");
            maxRainField = GetWritableIntField(mainType, "maxRain");
            numStarsField = GetWritableIntField(mainType, "numStars");

            frameSkipModeProp = mainType.GetProperty("FrameSkipMode", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (frameSkipModeProp is not null && frameSkipModeProp.PropertyType.IsEnum)
            {
                try { frameSkipOnValue = Enum.Parse(frameSkipModeProp.PropertyType, "On", ignoreCase: true); } catch { }
                try { frameSkipSubtleValue = Enum.Parse(frameSkipModeProp.PropertyType, "Subtle", ignoreCase: true); } catch { }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:core] Environment reflection init skipped: {ex.Message}");
        }
    }

    internal void Tick(int thermalState, bool bossActive, ulong tickCounter)
    {
        if (yieldedToUO || Main.gameMenu || Main.dedServ)
            return;

        if (envMode != "keep" && (tickCounter % 30UL) == 0UL)
            ApplyEnvironmentCaps(thermalState, bossActive);

        if (frameSkipAntiSpiral && (tickCounter % 12UL) == 0UL)
            UpdateFrameSkipAntiSpiral(thermalState, bossActive);
    }

    private void ApplyEnvironmentCaps(int thermalState, bool bossActive)
    {
        int tier;
        switch (envMode)
        {
            case "minimal":
                tier = 2;
                break;
            case "low":
                tier = (bossActive || thermalState == AioThermalGovernor.StateHot) ? 2 : 1;
                break;
            default: // auto
                if (isLowEndPreset)
                    tier = (bossActive || thermalState >= AioThermalGovernor.StateWarm) ? 2 : 1;
                else if (isUltraPreset)
                    tier = (thermalState == AioThermalGovernor.StateHot) ? 2 : ((bossActive || thermalState >= AioThermalGovernor.StateWarm) ? 1 : 0);
                else
                    tier = (bossActive && thermalState == AioThermalGovernor.StateHot) ? 2 : ((bossActive || thermalState >= AioThermalGovernor.StateWarm) ? 1 : 0);
                break;
        }

        if (tier == 0)
        {
            RestoreEnvironmentOnly();
            return;
        }

        int wfCap = tier >= 2 ? 12 : 40;
        int cloudCap = tier >= 2 ? 8 : 28;
        int rainCap = tier >= 2 ? 18 : 60;
        int starCap = tier >= 2 ? 24 : 70;

        try
        {
            if (waterfallManagerField is not null && maxWaterfallCountField is not null && Main.instance is not null)
            {
                object? wf = waterfallManagerField.GetValue(Main.instance);
                if (wf is not null && maxWaterfallCountField.GetValue(wf) is int curMax)
                {
                    if (!savedWaterfalls)
                    {
                        origMaxWaterfalls = curMax;
                        savedWaterfalls = true;
                    }

                    int clamped = Math.Clamp(wfCap, 0, Math.Max(0, origMaxWaterfalls));
                    if (curMax != clamped)
                        maxWaterfallCountField.SetValue(wf, clamped);

                    if (currentMaxWaterfallField is not null &&
                        currentMaxWaterfallField.GetValue(wf) is int curActive &&
                        curActive > clamped)
                    {
                        currentMaxWaterfallField.SetValue(wf, clamped);
                    }
                }
            }
        }
        catch { }

        try
        {
            if (maxCloudsField is not null && maxCloudsField.GetValue(null) is int curClouds)
            {
                if (!savedClouds)
                {
                    origMaxClouds = curClouds;
                    savedClouds = true;
                }

                int clamped = Math.Clamp(cloudCap, 0, Math.Max(0, origMaxClouds));
                if (curClouds != clamped)
                    maxCloudsField.SetValue(null, clamped);
            }
        }
        catch { }

        try
        {
            if (maxRainField is not null && maxRainField.GetValue(null) is int curRain)
            {
                if (!savedRain)
                {
                    origMaxRain = curRain;
                    savedRain = true;
                }

                int clamped = Math.Clamp(rainCap, 0, Math.Max(0, origMaxRain));
                if (curRain != clamped)
                    maxRainField.SetValue(null, clamped);
            }
        }
        catch { }

        try
        {
            if (numStarsField is not null && numStarsField.GetValue(null) is int curStars)
            {
                if (!savedStars)
                {
                    origNumStars = curStars;
                    savedStars = true;
                }

                int clamped = Math.Clamp(starCap, 0, Math.Max(0, origNumStars));
                if (curStars != clamped)
                    numStarsField.SetValue(null, clamped);
            }
        }
        catch { }
    }

    private void UpdateFrameSkipAntiSpiral(int thermalState, bool bossActive)
    {
        if (frameSkipModeProp is null || !frameSkipModeProp.CanRead || !frameSkipModeProp.CanWrite ||
            frameSkipOnValue is null || frameSkipSubtleValue is null)
        {
            return;
        }

        try
        {
            if (thermalState == AioThermalGovernor.StateHot && bossActive)
            {
                hotTicksStreak++;
                coolTicksStreak = 0;
            }
            else if (thermalState == AioThermalGovernor.StateCool)
            {
                coolTicksStreak++;
                hotTicksStreak = 0;
            }
            else
            {
                hotTicksStreak = Math.Max(0, hotTicksStreak - 1);
            }

            if (!antiSpiralEngaged && hotTicksStreak >= 5)
            {
                object? current = frameSkipModeProp.GetValue(null);
                if (Equals(current, frameSkipOnValue))
                {
                    if (!savedFrameSkip)
                    {
                        origFrameSkipMode = current;
                        savedFrameSkip = true;
                    }
                    frameSkipModeProp.SetValue(null, frameSkipSubtleValue);
                    antiSpiralEngaged = true;
                }
            }
            else if (antiSpiralEngaged && coolTicksStreak >= 15)
            {
                RestoreFrameSkipOnly();
            }
        }
        catch { }
    }

    private void RestoreEnvironmentOnly()
    {
        try
        {
            if (savedWaterfalls && waterfallManagerField is not null && maxWaterfallCountField is not null && Main.instance is not null)
            {
                object? wf = waterfallManagerField.GetValue(Main.instance);
                if (wf is not null)
                    maxWaterfallCountField.SetValue(wf, origMaxWaterfalls);
                savedWaterfalls = false;
            }
        }
        catch { }

        try
        {
            if (savedClouds && maxCloudsField is not null)
            {
                maxCloudsField.SetValue(null, origMaxClouds);
                savedClouds = false;
            }
        }
        catch { }

        try
        {
            if (savedRain && maxRainField is not null)
            {
                maxRainField.SetValue(null, origMaxRain);
                savedRain = false;
            }
        }
        catch { }

        try
        {
            if (savedStars && numStarsField is not null)
            {
                numStarsField.SetValue(null, origNumStars);
                savedStars = false;
            }
        }
        catch { }
    }

    private void RestoreFrameSkipOnly()
    {
        try
        {
            if (savedFrameSkip && frameSkipModeProp is not null && frameSkipModeProp.CanWrite && origFrameSkipMode is not null)
            {
                frameSkipModeProp.SetValue(null, origFrameSkipMode);
                savedFrameSkip = false;
            }
        }
        catch { }

        antiSpiralEngaged = false;
        hotTicksStreak = 0;
        coolTicksStreak = 0;
    }

    internal void RestoreAndReset()
    {
        RestoreEnvironmentOnly();
        RestoreFrameSkipOnly();
        yieldedToUO = false;
    }
}
