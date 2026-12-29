#nullable enable
using System;
using Dimensity8300AIO.Shared;
using Terraria;
using Terraria.ID;

namespace Dimensity8300AIO.Core;

/// <summary>
/// Port of UltraOptimizer v5.1.0.0 TargetedThrottleSystem (zero MonoMod hooks, zero per-tick allocations):
/// - Evaluates 5 cosmetic load buckets at 4 Hz (Dust, ModParticles, Parallax, Afterimages, DebuffFx).
/// - Under WARM/HOT or boss pressure, boosts throttling on the #1/#2 hottest cosmetic buckets (+1/+2)
///   while shielding cool/idle buckets (-1) with 2-second (120-tick) hysteresis to prevent flapping.
/// - Broadcasts live deltas to AIO CORE and all downstream AIO 1-5 modules via AioHubHost.
/// </summary>
internal sealed class TargetedThrottleEngine
{
    private const int BucketDust = 0;
    private const int BucketModParticles = 1;
    private const int BucketParallax = 2;
    private const int BucketAfterimages = 3;
    private const int BucketDebuffFx = 4;
    private const int BucketCount = 5;

    private const ulong RebalanceHoldTicks = 120UL;

    private readonly float[] bucketEma = new float[BucketCount];
    private readonly int[] deltas = new int[BucketCount];
    private readonly int[] proposed = new int[BucketCount];

    private bool enabled;
    private bool yieldedToUO;
    private ulong lastCommitTick;

    internal int DustDelta => deltas[BucketDust];
    internal int ParticleDelta => deltas[BucketModParticles];
    internal int ParallaxDelta => deltas[BucketParallax];
    internal int AfterimageDelta => deltas[BucketAfterimages];
    internal int DebuffDelta => deltas[BucketDebuffFx];

    internal void Bind(CoreConfig cfg, AioCompanion companion, AioPatchHealth health)
    {
        yieldedToUO = companion.YieldOverlappingToUO;
        enabled = cfg.TargetedThrottling && !yieldedToUO;
        ClearState();

        if (yieldedToUO)
            health.RecordYielded("TargetedThrottle", "UO");
        else if (!cfg.TargetedThrottling)
            health.RecordAutoDisabled("TargetedThrottle", "cfg=off");
        else
            health.RecordActive("TargetedThrottle", 0, "4Hz,5b");
    }

    internal void Tick(int thermalState, bool bossActive, ulong tick, AioHubHost hubHost)
    {
        if (!enabled || Main.gameMenu || Main.dedServ)
            return;

        if ((tick % 15UL) != 9UL)
            return;

        SampleBuckets(bossActive);

        bool underStress = thermalState >= AioThermalGovernor.StateWarm || bossActive;
        if (!underStress)
        {
            ClearDeltas(hubHost);
            return;
        }

        RecomputeDeltas(thermalState == AioThermalGovernor.StateHot, tick, hubHost);
    }

    internal string BuildBootSummary()
    {
        if (yieldedToUO)
            return "targetedThrottle=yielded(UO)";
        return enabled ? "targetedThrottle=on(4Hz,5buckets)" : "targetedThrottle=off";
    }

    internal string BuildDeltaTag()
    {
        return $"d={deltas[0]},p={deltas[1]},bg={deltas[2]},ai={deltas[3]},db={deltas[4]}";
    }

    private void SampleBuckets(bool bossActive)
    {
        // 0: Dust & dynamic dust lighting load
        float dustScore = 0f;
        Dust[]? dusts = Main.dust;
        if (dusts is not null)
        {
            int limit = Math.Min(Main.maxDust, dusts.Length);
            int step = limit > 600 ? 2 : 1;
            int activeDust = 0;
            int litDust = 0;
            for (int i = 0; i < limit; i += step)
            {
                Dust? d = dusts[i];
                if (d is not null && d.active)
                {
                    activeDust += step;
                    if (!d.noLight && !d.noLightEmittence)
                        litDust += step;
                }
            }
            dustScore = activeDust * 0.16f + litDust * 0.24f;
        }

        // 1: Mod particle / combat VFX load proxy (zero allocations)
        float modPScore = bossActive ? 26f : 4f;
        Projectile[]? projs = Main.projectile;
        int[]? trailModes = ProjectileID.Sets.TrailingMode;
        int[]? trailLens = ProjectileID.Sets.TrailCacheLength;

        float trailScore = 0f;
        if (projs is not null)
        {
            int limit = Math.Min(Main.maxProjectiles, projs.Length);
            int activeProjs = 0;
            for (int i = 0; i < limit; i++)
            {
                Projectile? p = projs[i];
                if (p is null || !p.active)
                    continue;
                activeProjs++;
                int t = p.type;
                if (trailModes is not null && (uint)t < (uint)trailModes.Length && trailModes[t] >= 0)
                {
                    int len = (trailLens is not null && (uint)t < (uint)trailLens.Length)
                        ? Math.Clamp(trailLens[t], 1, 20)
                        : 6;
                    trailScore += len * 0.45f;
                }
                else
                {
                    trailScore += 0.35f;
                }
            }
            modPScore += activeProjs * 0.45f;
        }
        trailScore *= 1.25f; // Mobile tile-based GPUs pay extra overdraw cost for layered afterimages

        // 2: Surface background parallax fill-rate load
        float parallaxScore = 0f;
        if (Main.BackgroundEnabled && Main.screenPosition.Y < Main.worldSurface * 16.0 + 400.0)
        {
            float megapixels = (Main.screenWidth * (float)Main.screenHeight) / 1000000f;
            parallaxScore = 24f * Math.Clamp(megapixels, 0.5f, 4.0f) * 1.4f;
        }

        // 4: Non-boss NPC debuff FX load
        float debuffScore = 0f;
        NPC[]? npcs = Main.npc;
        if (npcs is not null)
        {
            int limit = Math.Min(Main.maxNPCs, npcs.Length);
            int activeNpcs = 0;
            int debuffed = 0;
            for (int i = 0; i < limit; i++)
            {
                NPC? n = npcs[i];
                if (n is null || !n.active)
                    continue;
                activeNpcs++;
                if (!n.boss && !n.townNPC && !n.friendly && n.buffType is not null && n.buffType.Length > 0 && n.buffType[0] > 0)
                    debuffed++;
            }
            debuffScore = debuffed * 2.4f + activeNpcs * 0.3f;
        }

        UpdateEma(BucketDust, dustScore);
        UpdateEma(BucketModParticles, modPScore);
        UpdateEma(BucketParallax, parallaxScore);
        UpdateEma(BucketAfterimages, trailScore);
        UpdateEma(BucketDebuffFx, debuffScore);
    }

    private void UpdateEma(int bucket, float sample)
    {
        float prev = bucketEma[bucket];
        float alpha = sample > prev ? 0.45f : 0.25f;
        bucketEma[bucket] = prev * (1f - alpha) + sample * alpha;
    }

    private void RecomputeDeltas(bool heavy, ulong tick, AioHubHost hubHost)
    {
        if (lastCommitTick != 0UL && tick - lastCommitTick < RebalanceHoldTicks)
            return;

        float total = 0f;
        int top1 = -1;
        int top2 = -1;
        float top1Val = -1f;
        float top2Val = -1f;

        for (int i = 0; i < BucketCount; i++)
        {
            float v = bucketEma[i];
            total += v;
            if (v > top1Val)
            {
                top2 = top1;
                top2Val = top1Val;
                top1 = i;
                top1Val = v;
            }
            else if (v > top2Val)
            {
                top2 = i;
                top2Val = v;
            }
        }

        if (total < 15f)
        {
            ClearDeltas(hubHost);
            return;
        }

        for (int i = 0; i < BucketCount; i++)
        {
            float share = bucketEma[i] / total;
            if (i == top1 && share >= 0.22f)
                proposed[i] = heavy ? 2 : 1;
            else if (i == top2 && share >= 0.24f)
                proposed[i] = 1;
            else if (share < 0.11f)
                proposed[i] = -1;
            else
                proposed[i] = 0;
        }

        bool changed = false;
        for (int i = 0; i < BucketCount; i++)
        {
            if (deltas[i] != proposed[i])
            {
                deltas[i] = proposed[i];
                changed = true;
            }
        }

        if (changed)
        {
            lastCommitTick = tick;
            hubHost.UpdateTargetedDeltas(
                deltas[BucketDust],
                deltas[BucketModParticles],
                deltas[BucketParallax],
                deltas[BucketAfterimages],
                deltas[BucketDebuffFx]);
        }
    }

    private void ClearDeltas(AioHubHost hubHost)
    {
        bool any = false;
        for (int i = 0; i < BucketCount; i++)
        {
            if (deltas[i] != 0)
            {
                deltas[i] = 0;
                any = true;
            }
        }

        if (any)
            hubHost.UpdateTargetedDeltas(0, 0, 0, 0, 0);
    }

    private void ClearState()
    {
        Array.Clear(bucketEma, 0, bucketEma.Length);
        Array.Clear(deltas, 0, deltas.Length);
        Array.Clear(proposed, 0, proposed.Length);
        lastCommitTick = 0UL;
    }

    internal void Reset()
    {
        enabled = false;
        yieldedToUO = false;
        ClearState();
    }
}
