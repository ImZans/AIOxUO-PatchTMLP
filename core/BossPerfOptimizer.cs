#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework;
using ReLogic.Utilities;
using Terraria;
using Terraria.Audio;

namespace Dimensity8300AIO.Core;

/// <summary>
/// Global UO BossPerf optimizer:
/// 1. Guards Lighting.AddLight(Vector2, ...) during boss fights / thermal load (yields tile
///    overload completely to MobilePerfSuite).
/// 2. Throttles SoundPlayer.Play_Inner burst spam during boss fights via an O(1) 32-slot
///    tick-stamped hash table while preserving looped, callback, menu, and paused audio.
/// Automatically yields completely when UltraOptimizer is installed alongside.
/// </summary>
internal sealed class BossPerfOptimizer
{
    private delegate SlotId OrigPlayInnerDelegate(SoundPlayer self, in SoundStyle style, Vector2? position, SoundUpdateCallback? updateCallback);
    private delegate SlotId HookPlayInnerDelegate(OrigPlayInnerDelegate orig, SoundPlayer self, in SoundStyle style, Vector2? position, SoundUpdateCallback? updateCallback);

    private const int SoundDedupMask = 31;

    private static BossPerfOptimizer? activeInstance;

    private readonly List<IDisposable> hooks = new();
    private readonly string?[] recentSoundPaths = new string?[32];
    private readonly uint[] recentSoundTicks = new uint[32];
    private readonly byte[] recentSoundCounts = new byte[32];

    private volatile bool active;
    private bool yieldedToUO;
    private bool tileLightYieldedToMPS;
    private bool wantLightGuard;
    private bool wantSoundThrottle;
    private bool isUltraPreset;
    private int liveThermalState = AioThermalGovernor.StateCool;
    private bool liveBossActive;
    private AioCompanion? liveCompanion;

    private uint lastLightTick;
    private int bossOnscreenLightsThisTick;
    private uint lastSoundTick;
    private int bossPosSoundsThisTick;
    private int bossGlobalSoundsThisTick;

    internal int LightHooks { get; private set; }
    internal bool TileLightYielded => tileLightYieldedToMPS;
    internal bool SoundHooked { get; private set; }
    internal bool YieldedToUO => yieldedToUO;
    internal int HookCount => hooks.Count;

    internal int BossLightsSkipped { get; private set; }
    internal int BossSoundsThrottled { get; private set; }

    internal void Bind(CoreConfig cfg, AioCompanion companion)
    {
        liveCompanion = companion;
        wantLightGuard = cfg.BossLightGuard;
        wantSoundThrottle = cfg.BossSoundThrottle;
        isUltraPreset = cfg.IsUltra;
        yieldedToUO = companion.YieldOverlappingToUO;
        tileLightYieldedToMPS = companion.YieldTileLightToMobilePerf;
        activeInstance = this;

        if (yieldedToUO)
        {
            active = false;
            return;
        }

        if (wantLightGuard)
            LightHooks = SetupBossLightingGuards(companion);

        if (wantSoundThrottle)
            SoundHooked = SetupBossSoundThrottle();

        active = true;
    }

    internal void SyncState(int thermalState, bool bossActive)
    {
        liveThermalState = thermalState;
        liveBossActive = bossActive;
    }

    internal string BuildBootSummary()
    {
        if (yieldedToUO)
            return "bossPerf=yielded(UO)";

        string lightDesc = tileLightYieldedToMPS
            ? $"vec2={LightHooks}(tileYielded)"
            : $"tile+vec2={LightHooks}";
        return $"bossLight=[{lightDesc}], bossSound={SoundHooked}";
    }

    private int SetupBossLightingGuards(AioCompanion companion)
    {
        int hooked = 0;

        try
        {
            if (companion.YieldTileLightToMobilePerf)
            {
                MethodInfo? addVecFloats = typeof(Lighting).GetMethod(
                    "AddLight",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { typeof(Vector2), typeof(float), typeof(float), typeof(float) },
                    null);
                if (addVecFloats is not null && addVecFloats.ReturnType == typeof(void))
                {
                    hooks.Add(RuntimeHookHelper.Create(
                        addVecFloats,
                        (Action<Action<Vector2, float, float, float>, Vector2, float, float, float>)OnAddLightVec2Floats));
                    hooked++;
                }

                MethodInfo? addVecRgb = typeof(Lighting).GetMethod(
                    "AddLight",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { typeof(Vector2), typeof(Vector3) },
                    null);
                if (addVecRgb is not null && addVecRgb.ReturnType == typeof(void))
                {
                    hooks.Add(RuntimeHookHelper.Create(
                        addVecRgb,
                        (Action<Action<Vector2, Vector3>, Vector2, Vector3>)OnAddLightVec2Rgb));
                    hooked++;
                }
            }
            else
            {
                MethodInfo? addTile = typeof(Lighting).GetMethod(
                    "AddLight",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { typeof(int), typeof(int), typeof(float), typeof(float), typeof(float) },
                    null);
                if (addTile is not null && addTile.ReturnType == typeof(void))
                {
                    hooks.Add(RuntimeHookHelper.Create(
                        addTile,
                        (Action<Action<int, int, float, float, float>, int, int, float, float, float>)OnAddLightTile));
                    hooked++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:core] Boss Lighting.AddLight hook skipped: {ex.Message}");
        }

        return hooked;
    }

    private bool SetupBossSoundThrottle()
    {
        try
        {
            MethodInfo? playInner = typeof(SoundPlayer).GetMethod(
                "Play_Inner",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                null,
                new[] { typeof(SoundStyle).MakeByRefType(), typeof(Vector2?), typeof(SoundUpdateCallback) },
                null);

            if (playInner is not null && playInner.ReturnType == typeof(SlotId))
            {
                hooks.Add(RuntimeHookHelper.Create(playInner, (HookPlayInnerDelegate)OnPlayInner));
                return true;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:core] Boss SoundPlayer.Play_Inner hook skipped: {ex.Message}");
        }

        return false;
    }

    private bool ShouldSkipBossLight(int tileX, int tileY, bool isTileOverload)
    {
        if (!active || !wantLightGuard || Main.gameMenu || Main.gamePaused)
            return false;

        bool inBoss = liveBossActive;
        bool underStress = liveThermalState >= AioThermalGovernor.StateWarm;
        if (!inBoss && !(isUltraPreset && underStress))
            return false;

        AioCompanion? c = liveCompanion;
        if (c is not null && c.LightMaxTileX > c.LightMinTileX &&
            (tileX < c.LightMinTileX || tileX > c.LightMaxTileX ||
             tileY < c.LightMinTileY || tileY > c.LightMaxTileY))
        {
            BossLightsSkipped++;
            return true;
        }

        if (inBoss || (!isTileOverload && underStress))
        {
            uint tick = Main.GameUpdateCount;
            if (tick != lastLightTick)
            {
                lastLightTick = tick;
                bossOnscreenLightsThisTick = 0;
            }

            int maxOnscreenPerTick = (isUltraPreset || liveThermalState == AioThermalGovernor.StateHot)
                ? 180
                : (liveThermalState >= AioThermalGovernor.StateWarm ? 260 : 360);

            if (bossOnscreenLightsThisTick >= maxOnscreenPerTick)
            {
                BossLightsSkipped++;
                return true;
            }

            bossOnscreenLightsThisTick++;
        }

        return false;
    }

    private static void OnAddLightTile(
        Action<int, int, float, float, float> orig,
        int i, int j, float r, float g, float b)
    {
        BossPerfOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldSkipBossLight(i, j, isTileOverload: true))
            return;

        orig(i, j, r, g, b);
    }

    private static void OnAddLightVec2Floats(
        Action<Vector2, float, float, float> orig,
        Vector2 position, float r, float g, float b)
    {
        BossPerfOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldSkipBossLight((int)(position.X * (1f / 16f)), (int)(position.Y * (1f / 16f)), isTileOverload: false))
            return;

        orig(position, r, g, b);
    }

    private static void OnAddLightVec2Rgb(
        Action<Vector2, Vector3> orig,
        Vector2 position, Vector3 rgb)
    {
        BossPerfOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldSkipBossLight((int)(position.X * (1f / 16f)), (int)(position.Y * (1f / 16f)), isTileOverload: false))
            return;

        orig(position, rgb);
    }

    private static SlotId OnPlayInner(
        OrigPlayInnerDelegate orig,
        SoundPlayer self,
        in SoundStyle style,
        Vector2? position,
        SoundUpdateCallback? updateCallback)
    {
        BossPerfOptimizer? opt = activeInstance;
        if (opt is null || !opt.active || !opt.wantSoundThrottle ||
            !opt.liveBossActive || style.IsLooped || updateCallback is not null ||
            Main.gameMenu || Main.gamePaused)
        {
            return orig(self, in style, position, updateCallback);
        }

        uint tick = Main.GameUpdateCount;
        uint stamp = tick == 0u ? 1u : tick;
        if (tick != opt.lastSoundTick)
        {
            opt.lastSoundTick = tick;
            opt.bossPosSoundsThisTick = 0;
            opt.bossGlobalSoundsThisTick = 0;
        }

        string? path = style.SoundPath;
        int targetSlot = -1;
        bool slotMatched = false;
        if (!string.IsNullOrEmpty(path))
        {
            int bucket = path.GetHashCode() & SoundDedupMask;
            for (int probe = 0; probe < 4; probe++)
            {
                int idx = (bucket + probe) & SoundDedupMask;
                if (opt.recentSoundTicks[idx] != stamp)
                {
                    targetSlot = idx;
                    break;
                }

                string? existing = opt.recentSoundPaths[idx];
                if (ReferenceEquals(existing, path) || string.Equals(existing, path, StringComparison.Ordinal))
                {
                    if (opt.recentSoundCounts[idx] >= 2)
                    {
                        opt.BossSoundsThrottled++;
                        return SlotId.Invalid;
                    }
                    targetSlot = idx;
                    slotMatched = true;
                    break;
                }
            }
        }

        if (!position.HasValue)
        {
            if (opt.bossGlobalSoundsThisTick >= 4)
            {
                opt.BossSoundsThrottled++;
                return SlotId.Invalid;
            }
            opt.bossGlobalSoundsThisTick++;
        }
        else
        {
            AioCompanion? c = opt.liveCompanion;
            if (c is not null && c.HostileProjMaxX > c.HostileProjMinX)
            {
                Vector2 pos = position.Value;
                bool farOffscreen = pos.X < c.HostileProjMinX || pos.X > c.HostileProjMaxX ||
                                    pos.Y < c.HostileProjMinY || pos.Y > c.HostileProjMaxY;
                if (farOffscreen && opt.bossPosSoundsThisTick >= 1)
                {
                    opt.BossSoundsThrottled++;
                    return SlotId.Invalid;
                }
            }

            int maxPerTick = (opt.isUltraPreset || opt.liveThermalState == AioThermalGovernor.StateHot) ? 3 : 4;
            if (opt.bossPosSoundsThisTick >= maxPerTick)
            {
                opt.BossSoundsThrottled++;
                return SlotId.Invalid;
            }
            opt.bossPosSoundsThisTick++;
        }

        if (targetSlot >= 0)
        {
            if (slotMatched)
            {
                opt.recentSoundCounts[targetSlot]++;
            }
            else
            {
                opt.recentSoundPaths[targetSlot] = path;
                opt.recentSoundTicks[targetSlot] = stamp;
                opt.recentSoundCounts[targetSlot] = 1;
            }
        }

        return orig(self, in style, position, updateCallback);
    }

    internal void Reset()
    {
        active = false;
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        for (int i = 0; i < hooks.Count; i++)
        {
            try { hooks[i].Dispose(); }
            catch (Exception ex) { Console.WriteLine($"[D8300-AIO:core] BossPerf hook dispose warning: {ex.Message}"); }
        }
        hooks.Clear();

        Array.Clear(recentSoundPaths, 0, recentSoundPaths.Length);
        Array.Clear(recentSoundTicks, 0, recentSoundTicks.Length);
        Array.Clear(recentSoundCounts, 0, recentSoundCounts.Length);
        lastLightTick = 0;
        bossOnscreenLightsThisTick = 0;
        lastSoundTick = 0;
        bossPosSoundsThisTick = 0;
        bossGlobalSoundsThisTick = 0;
        liveCompanion = null;
        yieldedToUO = false;
        SoundHooked = false;
        LightHooks = 0;
    }
}
