#nullable enable
using System;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace Dimensity8300AIO.Core;

/// <summary>
/// Global UO NPC Debuff &amp; Off-Screen Worm-Segment Optimizer:
/// 1. Throttles purely visual NPCLoader.DrawEffects(NPC, ref Color) on non-boss enemies AND
///    multi-segment worm body/tail segments (DoG, Thanatos, Destroyer) without affecting
///    debuff damage or boss heads.
/// 2. Culls strictly off-screen worm body/tail segments in NPCLoader.PreDraw and skips
///    their NPCLoader.PostDraw glowmasks (keeping heads, cannons, limbs, and all on-screen
///    segments 100% visible).
/// Under MobilePerfSuite, defers NPCLoader hooks to the first Main Thread world tick and
/// installs them with DetourConfig priority 950 so EntityHookDispatchPatch (priority 903)
/// keeps its flattened NPC dispatch tables intact. Yields completely if UltraOptimizer is loaded.
/// </summary>
internal sealed class NpcDebuffAndWormCullOptimizer
{
    private delegate void OrigNpcDrawEffects(NPC npc, ref Color drawColor);
    private delegate void HookNpcDrawEffects(OrigNpcDrawEffects orig, NPC npc, ref Color drawColor);
    private delegate bool OrigNpcPreDraw(NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor);
    private delegate bool HookNpcPreDraw(OrigNpcPreDraw orig, NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor);
    private delegate void OrigNpcPostDraw(NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor);
    private delegate void HookNpcPostDraw(OrigNpcPostDraw orig, NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor);

    private const int DebuffOff = 0;
    private const int DebuffReduced = 1;
    private const int DebuffMinimal = 2;

    private static readonly string[] WormBodyIncludeTokens = { "Body", "Tail", "Segment" };
    private static readonly string[] WormBodyExcludeTokens =
    {
        "Head", "Hand", "Claw", "Arm", "Cannon", "Laser", "Flamethrower",
        "Nuke", "Tesla", "Turret", "Tentacle", "Hook", "Chain", "Probe",
        "Eye", "Core", "Wing", "Foot", "Leg", "Shield", "Portal"
    };

    private static NpcDebuffAndWormCullOptimizer? activeInstance;

    private IDisposable? npcDrawEffectsHook;
    private IDisposable? npcWormPreDrawHook;
    private IDisposable? npcWormPostDrawHook;

    private volatile bool active;
    private bool yieldedToUO;
    private bool pendingNpcDeferredAttach;
    private bool wantDebuffThrottle;
    private bool wantWormSegmentCull;
    private bool usedPriority950;

    private string debuffThrottleMode = "adaptive";
    private bool isUltraPreset;
    private int liveThermalState = AioThermalGovernor.StateCool;
    private bool liveBossActive;
    private int liveTargetedDebuffDelta;
    private AioCompanion? liveCompanion;

    private byte[] wormSegmentCullCache = Array.Empty<byte>();
    private uint[] npcWormCulledFrame = Array.Empty<uint>();
    private uint npcDrawFrameId = 1u;

    internal bool HasNpcDebuffHook => npcDrawEffectsHook is not null;
    internal bool HasWormCullHooks => npcWormPreDrawHook is not null;
    internal bool IsNpcAttachDeferred => pendingNpcDeferredAttach;
    internal bool UsedPriority950 => usedPriority950;
    internal bool YieldedToUO => yieldedToUO;
    internal int HookCount =>
        (npcDrawEffectsHook is not null ? 1 : 0) +
        (npcWormPreDrawHook is not null ? 1 : 0) +
        (npcWormPostDrawHook is not null ? 1 : 0);

    internal int DebuffEffectsSkipped { get; private set; }
    internal int WormSegmentsCulled { get; private set; }

    internal void Bind(CoreConfig cfg, AioCompanion companion)
    {
        liveCompanion = companion;
        debuffThrottleMode = cfg.DebuffThrottleMode;
        isUltraPreset = cfg.IsUltra;
        wantDebuffThrottle = debuffThrottleMode != "off";
        wantWormSegmentCull = cfg.WormSegmentCull;
        yieldedToUO = companion.YieldOverlappingToUO;
        activeInstance = this;

        if (yieldedToUO)
        {
            active = false;
            return;
        }

        int npcCount = 0;
        try { npcCount = NPCLoader.NPCCount; } catch { npcCount = 0; }
        wormSegmentCullCache = npcCount > 0 ? new byte[npcCount] : new byte[2048];
        npcWormCulledFrame = new uint[Math.Max(Main.maxNPCs + 1, 201)];
        npcDrawFrameId = 1u;

        if (wantDebuffThrottle || wantWormSegmentCull)
        {
            if (companion.DeferNpcHooksPriority950)
            {
                pendingNpcDeferredAttach = true;
            }
            else
            {
                pendingNpcDeferredAttach = false;
                AttachNpcHooks(usePriority950: false);
            }
        }

        active = true;
    }

    internal void SyncState(int thermalState, bool bossActive, int targetedDelta = 0)
    {
        liveThermalState = thermalState;
        liveBossActive = bossActive;
        liveTargetedDebuffDelta = targetedDelta;
    }

    internal void TryAttachDeferredNpcHooks()
    {
        if (pendingNpcDeferredAttach && active && !Main.gameMenu)
        {
            pendingNpcDeferredAttach = false;
            AttachNpcHooks(usePriority950: true);
        }
    }

    internal void BeginDrawFrame()
    {
        if (!active)
            return;

        unchecked
        {
            npcDrawFrameId++;
            if (npcDrawFrameId == 0u)
            {
                if (npcWormCulledFrame.Length > 0)
                    Array.Clear(npcWormCulledFrame, 0, npcWormCulledFrame.Length);
                npcDrawFrameId = 1u;
            }
        }
    }

    internal string BuildBootSummary()
    {
        if (yieldedToUO)
            return "npcOpt=yielded(UO)";

        string npcDesc = pendingNpcDeferredAttach
            ? "deferred(prio950)"
            : $"debuff={HasNpcDebuffHook},wormCull={HasWormCullHooks}(prio950={usedPriority950})";
        return $"npc=[{npcDesc}]";
    }

    private void AttachNpcHooks(bool usePriority950)
    {
        if (wantDebuffThrottle && npcDrawEffectsHook is null)
        {
            try
            {
                MethodInfo? drawEffects = typeof(NPCLoader).GetMethod(
                    "DrawEffects",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { typeof(NPC), typeof(Color).MakeByRefType() },
                    null);
                if (drawEffects is not null && drawEffects.ReturnType == typeof(void))
                {
                    if (usePriority950)
                    {
                        npcDrawEffectsHook = RuntimeHookHelper.CreateWithPriority(
                            drawEffects, (HookNpcDrawEffects)OnNpcDrawEffects,
                            "D8300AIO.NpcDebuffThrottle", 950, out bool pUsed);
                        if (pUsed) usedPriority950 = true;
                    }
                    else
                    {
                        npcDrawEffectsHook = RuntimeHookHelper.Create(drawEffects, (HookNpcDrawEffects)OnNpcDrawEffects);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[D8300-AIO:core] NPCLoader.DrawEffects hook skipped: {ex.Message}");
                npcDrawEffectsHook = null;
            }
        }

        if (wantWormSegmentCull && npcWormPreDrawHook is null)
        {
            try
            {
                MethodInfo? preDraw = typeof(NPCLoader).GetMethod(
                    "PreDraw",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { typeof(NPC), typeof(SpriteBatch), typeof(Vector2), typeof(Color) },
                    null);
                if (preDraw is not null && preDraw.ReturnType == typeof(bool))
                {
                    if (usePriority950)
                    {
                        npcWormPreDrawHook = RuntimeHookHelper.CreateWithPriority(
                            preDraw, (HookNpcPreDraw)OnNpcPreDrawWormCull,
                            "D8300AIO.OffscreenWormSegmentCull", 950, out bool pUsed);
                        if (pUsed) usedPriority950 = true;
                    }
                    else
                    {
                        npcWormPreDrawHook = RuntimeHookHelper.Create(preDraw, (HookNpcPreDraw)OnNpcPreDrawWormCull);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[D8300-AIO:core] NPCLoader.PreDraw worm-cull hook skipped: {ex.Message}");
                npcWormPreDrawHook = null;
            }
        }

        if (wantWormSegmentCull && npcWormPostDrawHook is null)
        {
            try
            {
                MethodInfo? postDraw = typeof(NPCLoader).GetMethod(
                    "PostDraw",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { typeof(NPC), typeof(SpriteBatch), typeof(Vector2), typeof(Color) },
                    null);
                if (postDraw is not null && postDraw.ReturnType == typeof(void))
                {
                    if (usePriority950)
                    {
                        npcWormPostDrawHook = RuntimeHookHelper.CreateWithPriority(
                            postDraw, (HookNpcPostDraw)OnNpcPostDrawWormSkip,
                            "D8300AIO.OffscreenWormSegmentPostSkip", 950, out bool pUsed);
                        if (pUsed) usedPriority950 = true;
                    }
                    else
                    {
                        npcWormPostDrawHook = RuntimeHookHelper.Create(postDraw, (HookNpcPostDraw)OnNpcPostDrawWormSkip);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[D8300-AIO:core] NPCLoader.PostDraw worm-skip hook skipped: {ex.Message}");
                npcWormPostDrawHook = null;
            }
        }
    }

    private int GetEffectiveDebuffLevel()
    {
        switch (debuffThrottleMode)
        {
            case "off": return DebuffOff;
            case "reduced": return DebuffReduced;
            case "minimal": return DebuffMinimal;
        }

        int level;
        if (isUltraPreset)
            level = (liveBossActive || liveThermalState >= AioThermalGovernor.StateWarm) ? DebuffMinimal : DebuffReduced;
        else if (liveThermalState == AioThermalGovernor.StateHot)
            level = DebuffMinimal;
        else if (liveBossActive || liveThermalState >= AioThermalGovernor.StateWarm)
            level = DebuffReduced;
        else
            level = DebuffOff;

        if (liveTargetedDebuffDelta != 0)
            level = Math.Clamp(level + liveTargetedDebuffDelta, DebuffOff, DebuffMinimal);

        return level;
    }

    private static void OnNpcDrawEffects(OrigNpcDrawEffects orig, NPC npc, ref Color drawColor)
    {
        NpcDebuffAndWormCullOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && npc is not null && !Main.gameMenu && !npc.boss)
        {
            bool isWormSegment = npc.realLife >= 0 && npc.realLife != npc.whoAmI;
            bool isRegularEnemy = npc.realLife < 0;

            if (isRegularEnemy || isWormSegment)
            {
                int level = opt.GetEffectiveDebuffLevel();
                if (level == DebuffMinimal)
                {
                    if (((Main.GameUpdateCount + (uint)npc.whoAmI) & 3u) != 0u)
                    {
                        opt.DebuffEffectsSkipped++;
                        return;
                    }
                }
                else if (level == DebuffReduced)
                {
                    if (((Main.GameUpdateCount + (uint)npc.whoAmI) & 1u) != 0u)
                    {
                        opt.DebuffEffectsSkipped++;
                        return;
                    }
                }
            }
        }

        orig(npc!, ref drawColor);
    }

    internal bool IsOffscreenCullableWormBody(NPC? npc)
    {
        if (npc is null || npc.boss || npc.IsABestiaryIconDummy)
            return false;

        int type = npc.type;
        if (type == NPCID.EaterofWorldsBody ||
            type == NPCID.EaterofWorldsTail ||
            type == NPCID.TheDestroyerBody ||
            type == NPCID.TheDestroyerTail)
        {
            return true;
        }

        if (npc.realLife < 0 || npc.realLife == npc.whoAmI)
            return false;

        byte[] cache = wormSegmentCullCache;
        if ((uint)type < (uint)cache.Length)
        {
            byte cached = cache[type];
            if (cached == 1) return true;
            if (cached == 2) return false;
        }

        bool isWormBody = npc.aiStyle == 6;
        if (!isWormBody && npc.ModNPC is not null)
        {
            string name = npc.ModNPC.Name ?? string.Empty;
            bool hasInc = false;
            for (int i = 0; i < WormBodyIncludeTokens.Length; i++)
            {
                if (name.Contains(WormBodyIncludeTokens[i], StringComparison.OrdinalIgnoreCase))
                {
                    hasInc = true;
                    break;
                }
            }

            if (hasInc)
            {
                bool hasExc = false;
                for (int i = 0; i < WormBodyExcludeTokens.Length; i++)
                {
                    if (name.Contains(WormBodyExcludeTokens[i], StringComparison.OrdinalIgnoreCase))
                    {
                        hasExc = true;
                        break;
                    }
                }
                isWormBody = !hasExc;
            }
        }

        if ((uint)type < (uint)cache.Length)
            cache[type] = isWormBody ? (byte)1 : (byte)2;

        return isWormBody;
    }

    private static bool OnNpcPreDrawWormCull(OrigNpcPreDraw orig, NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor)
    {
        NpcDebuffAndWormCullOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && opt.wantWormSegmentCull && !Main.gameMenu &&
            opt.liveCompanion is not null && opt.liveCompanion.NpcMaxX > opt.liveCompanion.NpcMinX &&
            opt.IsOffscreenCullableWormBody(npc))
        {
            float x = npc.position.X;
            float y = npc.position.Y;
            if (x + npc.width < opt.liveCompanion.NpcMinX ||
                x > opt.liveCompanion.NpcMaxX ||
                y + npc.height < opt.liveCompanion.NpcMinY ||
                y > opt.liveCompanion.NpcMaxY)
            {
                int who = npc.whoAmI;
                uint[] culled = opt.npcWormCulledFrame;
                if ((uint)who < (uint)culled.Length)
                    culled[who] = opt.npcDrawFrameId;
                opt.WormSegmentsCulled++;
                return false;
            }
        }

        return orig(npc, spriteBatch, screenPos, drawColor);
    }

    private static void OnNpcPostDrawWormSkip(OrigNpcPostDraw orig, NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor)
    {
        NpcDebuffAndWormCullOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && opt.wantWormSegmentCull && npc is not null && !Main.gameMenu)
        {
            int who = npc.whoAmI;
            uint[] culled = opt.npcWormCulledFrame;
            if ((uint)who < (uint)culled.Length && culled[who] == opt.npcDrawFrameId)
                return;
        }

        orig(npc!, spriteBatch, screenPos, drawColor);
    }

    internal void Reset()
    {
        active = false;
        pendingNpcDeferredAttach = false;
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        DisposeHook(ref npcDrawEffectsHook);
        DisposeHook(ref npcWormPreDrawHook);
        DisposeHook(ref npcWormPostDrawHook);

        wormSegmentCullCache = Array.Empty<byte>();
        npcWormCulledFrame = Array.Empty<uint>();
        npcDrawFrameId = 1u;
        liveCompanion = null;
        liveTargetedDebuffDelta = 0;
        yieldedToUO = false;
        usedPriority950 = false;
    }

    private static void DisposeHook(ref IDisposable? hook)
    {
        if (hook is null)
            return;
        try { hook.Dispose(); } catch { }
        hook = null;
    }
}
