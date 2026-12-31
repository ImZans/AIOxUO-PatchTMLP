#nullable enable
using System;
using System.Diagnostics;
using System.Threading;
using Terraria;
using Terraria.ID;

namespace Dimensity8300AIO.Shared;

/// <summary>
/// Unified frame-pacing thermal governor and multi-segment-aware active-boss detector.
/// Measures real rendered frame intervals via Main.OnPreDraw (ZERO MonoMod detour on
/// Terraria.Main.DoDraw so MobilePerfSuite's DoDrawEmptyUiBatches stays 100% active)
/// combined with simulation tick pacing fallback.
/// v3.0.0:
/// - PR #34 Sub-60 FPS Cap Anchor: when LauncherFrameRateCap is 30..59, anchors target
///   ceiling to cap - 2 FPS so intentional battery/heat caps never falsely trip WARM/HOT.
/// - AIO OC DEBUG interop: when FlagOcIgnoreThermal is active, holds governor at COOL
///   for clean unthrottled push testing.
/// </summary>
internal sealed class AioThermalGovernor
{
    internal const int StateCool = 0;
    internal const int StateWarm = 1;
    internal const int StateHot = 2;

    private readonly int effectiveTargetFps;
    private readonly double targetFrameMs;
    private readonly double warmEnterMs;
    private readonly double warmExitMs;
    private readonly double hotEnterMs;
    private readonly double hotExitMs;

    private long lastTickTimestamp;
    private double smoothedTickMs;
    private bool tickInitialized;

    private long lastDrawTimestamp;
    private long lastDrawSeenTimestamp;
    private double smoothedDrawMs;
    private bool drawInitialized;

    private double effectiveFrameMs;
    private int state;
    private int cooldownTicks;

    private ulong lastBossSampleTick;
    private bool bossSampled;
    private bool bossActive;
    private int activeHostileProjectiles;

    internal int EffectiveTargetFps => effectiveTargetFps;
    internal int State => Volatile.Read(ref state);
    internal double SmoothedFrameMs => effectiveFrameMs;
    internal double SmoothedDrawMs => smoothedDrawMs;
    internal double EstimatedFps => effectiveFrameMs > 0.001 ? Math.Min(240.0, 1000.0 / effectiveFrameMs) : 60.0;
    internal bool IsBossActive => bossActive;
    internal int ActiveHostileProjectiles => activeHostileProjectiles;
    internal bool UsingRenderFps => drawInitialized;

    internal AioThermalGovernor(int targetFps, int launcherFpsCap = 60)
    {
        int clamped = Math.Clamp(targetFps, 30, 120);
        // PR #34 Sub-60 cap anchor: never falsely trigger Stress Mode under intentional 30-59 FPS cap
        if (launcherFpsCap >= 30 && launcherFpsCap < 60)
        {
            int anchored = Math.Max(26, launcherFpsCap - 2);
            if (clamped > anchored)
                clamped = anchored;
        }

        effectiveTargetFps = clamped;
        targetFrameMs = 1000.0 / clamped;
        warmEnterMs = targetFrameMs * 1.12;
        warmExitMs = targetFrameMs * 0.99;
        hotEnterMs = targetFrameMs * 1.38;
        hotExitMs = targetFrameMs * 1.18;
        smoothedTickMs = targetFrameMs;
        smoothedDrawMs = targetFrameMs;
        effectiveFrameMs = targetFrameMs;
    }

    internal void Reset()
    {
        tickInitialized = false;
        lastTickTimestamp = 0;
        smoothedTickMs = targetFrameMs;

        drawInitialized = false;
        lastDrawTimestamp = 0;
        lastDrawSeenTimestamp = 0;
        smoothedDrawMs = targetFrameMs;

        effectiveFrameMs = targetFrameMs;
        Volatile.Write(ref state, StateCool);
        cooldownTicks = 0;
        bossSampled = false;
        lastBossSampleTick = 0;
        bossActive = false;
        activeHostileProjectiles = 0;
    }

    internal void SampleRenderFrame()
    {
        long now = Stopwatch.GetTimestamp();
        if (!drawInitialized)
        {
            drawInitialized = true;
            lastDrawTimestamp = now;
            lastDrawSeenTimestamp = now;
            return;
        }

        double deltaMs = (now - lastDrawTimestamp) * 1000.0 / Stopwatch.Frequency;
        lastDrawTimestamp = now;
        lastDrawSeenTimestamp = now;

        if (deltaMs <= 0.5 || deltaMs > 300.0)
            return;

        smoothedDrawMs = (smoothedDrawMs * 0.85) + (deltaMs * 0.15);
    }

    internal bool Step(ulong tickCounter)
    {
        SampleCombatPresence(tickCounter);

        long now = Stopwatch.GetTimestamp();
        if (!tickInitialized)
        {
            tickInitialized = true;
            lastTickTimestamp = now;
            return false;
        }

        double tickDeltaMs = (now - lastTickTimestamp) * 1000.0 / Stopwatch.Frequency;
        lastTickTimestamp = now;

        if (tickDeltaMs > 0.5 && tickDeltaMs <= 250.0)
            smoothedTickMs = (smoothedTickMs * 0.88) + (tickDeltaMs * 0.12);

        bool freshDraw = drawInitialized &&
                         ((now - lastDrawSeenTimestamp) * 1000.0 / Stopwatch.Frequency) < 600.0;
        effectiveFrameMs = freshDraw
            ? Math.Max(smoothedDrawMs, smoothedTickMs)
            : smoothedTickMs;

        // AIO OC DEBUG override: ignore thermal/frame-budget downstep when tester forces unthrottled push
        if (AioHubSchema.IsOcIgnoreThermal)
        {
            int prev = Volatile.Read(ref state);
            if (prev != StateCool)
            {
                Volatile.Write(ref state, StateCool);
                cooldownTicks = 0;
                return true;
            }
            return false;
        }

        if (cooldownTicks > 0)
        {
            cooldownTicks--;
            return false;
        }

        int current = Volatile.Read(ref state);
        int next = current;

        switch (current)
        {
            case StateCool:
                if (effectiveFrameMs >= hotEnterMs) next = StateHot;
                else if (effectiveFrameMs >= warmEnterMs) next = StateWarm;
                break;

            case StateWarm:
                if (effectiveFrameMs >= hotEnterMs) next = StateHot;
                else if (effectiveFrameMs <= warmExitMs) next = StateCool;
                break;

            case StateHot:
                if (effectiveFrameMs <= warmExitMs) next = StateCool;
                else if (effectiveFrameMs <= hotExitMs) next = StateWarm;
                break;
        }

        if (next == current)
            return false;

        Volatile.Write(ref state, next);
        cooldownTicks = next > current ? 24 : 120;
        return true;
    }

    private void SampleCombatPresence(ulong tickCounter)
    {
        if (bossSampled && tickCounter - lastBossSampleTick < 12UL)
            return;

        bossSampled = true;
        lastBossSampleTick = tickCounter;

        bool found = false;
        NPC[]? npcs = Main.npc;
        bool[]? countedAsBoss = NPCID.Sets.ShouldBeCountedAsBoss;
        if (npcs is not null)
        {
            int limit = Math.Min(Main.maxNPCs, npcs.Length);
            for (int i = 0; i < limit; i++)
            {
                NPC? n = npcs[i];
                if (n is null || !n.active)
                    continue;

                if (n.boss || (countedAsBoss is not null && (uint)n.type < (uint)countedAsBoss.Length && countedAsBoss[n.type]))
                {
                    found = true;
                    break;
                }
            }
        }

        bossActive = found;

        int hostileCount = 0;
        Projectile[]? projs = Main.projectile;
        if (projs is not null)
        {
            int limit = Math.Min(Main.maxProjectiles, projs.Length);
            for (int i = 0; i < limit; i++)
            {
                Projectile? p = projs[i];
                if (p is not null && p.active && p.hostile)
                    hostileCount++;
            }
        }

        activeHostileProjectiles = hostileCount;
    }
}
