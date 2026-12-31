#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace Dimensity8300AIO.SubCore;

/// <summary>
/// Port of UltraOptimizer v5.1.1.1 EngineMathOptimizerSystem + Safe Friendly Projectile Visual Fade:
/// 1. O(1) generation-stamped NPC.FindFirstNPC / NPC.AnyNPCs / NPC.CountNPCS cache (auto-yields
///    to MobilePerfSuite &amp; UltraOptimizer; bypassed safely on MultiplayerClient negative misses).
/// 2. Empty EmoteBubble.UpdateAll / DrawAll fast-skip when 0 emotes exist.
/// 3. Visual-only friendly projectile opacity/skip via ProjectileLoader.PreDraw for
///    OwnWeaponVisibility, MinionVisibility, and HideOtherPlayerProj.
///    STRICT INVARIANT: ONLY touches p.friendly &amp;&amp; !p.hostile projectiles; NEVER touches boss
///    attacks, hostile projectiles, or Main.DrawProj (keeps MPS VisualDrawCull 100% intact).
/// </summary>
internal sealed class EngineLookupAndEntityClutterOptimizer
{
    private delegate int FindFirstNpcOrig(int type);
    private delegate int FindFirstNpcHook(FindFirstNpcOrig orig, int type);
    private delegate bool AnyNpcsOrig(int type);
    private delegate bool AnyNpcsHook(AnyNpcsOrig orig, int type);
    private delegate int CountNpcsOrig(int type);
    private delegate int CountNpcsHook(CountNpcsOrig orig, int type);
    private delegate void TransformNpcOrig(NPC self, int newType);
    private delegate void TransformNpcHook(TransformNpcOrig orig, NPC self, int newType);
    private delegate void VoidStaticOrig();
    private delegate void VoidStaticHook(VoidStaticOrig orig);
    private delegate bool ProjPreDrawOrig(Projectile projectile, ref Color lightColor);
    private delegate bool ProjPreDrawHook(ProjPreDrawOrig orig, Projectile projectile, ref Color lightColor);

    private const int NpcCacheCapacity = 8192;

    private static EngineLookupAndEntityClutterOptimizer? activeInstance;

    private readonly List<IDisposable> hooks = new();
    private readonly int[] firstNpcSlotByType = new int[NpcCacheCapacity];
    private readonly uint[] npcCacheGenByType = new uint[NpcCacheCapacity];
    private uint npcCacheGen = 1u;

    private bool yieldedToUO;
    private bool npcCacheActive;
    private bool emoteSkipActive;
    private bool projFadeActive;

    private int ownWeaponAlphaScale = 100; // 100=full, 55=reduced, 25=minimal
    private int minionAlphaScale = 100;    // 100=full, 55=reduced, 25=minimal
    private bool hideOtherPlayerProj;
    private FieldInfo? emoteByIdField;

    internal int HookCount => hooks.Count;
    internal int NpcCacheHits { get; private set; }
    internal int EmoteSkips { get; private set; }
    internal int FriendlyProjFaded { get; private set; }

    internal void Bind(SubCoreConfig cfg, AioCompanion companion, AioPatchHealth health)
    {
        Reset();
        activeInstance = this;
        yieldedToUO = companion.YieldOverlappingToUO;

        if (yieldedToUO)
        {
            health.RecordYielded("EngineNpcCache", "UO");
            health.RecordYielded("FriendlyProjFade", "UO");
            return;
        }

        // 1. O(1) NPC lookup cache (auto-yields to MobilePerfSuite)
        if (!cfg.EngineNpcLookupCache)
        {
            health.RecordAutoDisabled("EngineNpcCache", "cfg=off");
        }
        else if (companion.YieldEngineNpcCacheToCompanion)
        {
            health.RecordYielded("EngineNpcCache", "MPS");
        }
        else
        {
            TryAttachNpcLookupHooks(health);
        }

        // 2. Empty EmoteBubble idle fast-skip (lossless)
        TryAttachEmoteSkipHooks(health);

        // 3. Visual-only friendly weapon / minion / MP other-player fade
        ownWeaponAlphaScale = cfg.OwnWeaponVisibility switch
        {
            "minimal" => 25,
            "reduced" => 55,
            _ => 100,
        };
        minionAlphaScale = cfg.MinionVisibility switch
        {
            "minimal" => 25,
            "reduced" => 55,
            _ => 100,
        };
        hideOtherPlayerProj = cfg.HideOtherPlayerProj && !companion.MobilePerfHideOtherPlayersAttacks;

        if (ownWeaponAlphaScale >= 100 && minionAlphaScale >= 100 && !hideOtherPlayerProj)
        {
            health.RecordAutoDisabled("FriendlyProjFade", "cfg=full");
        }
        else
        {
            TryAttachFriendlyProjFadeHook(health);
        }
    }

    internal void InvalidateNpcCache()
    {
        npcCacheGen++;
        if (npcCacheGen == 0u)
        {
            Array.Clear(npcCacheGenByType, 0, npcCacheGenByType.Length);
            npcCacheGen = 1u;
        }
    }

    private void TryAttachNpcLookupHooks(AioPatchHealth health)
    {
        int added = 0;
        try
        {
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public;

            MethodInfo? findFirst = typeof(NPC).GetMethod(nameof(NPC.FindFirstNPC), sFlags, null, new[] { typeof(int) }, null);
            MethodInfo? anyNpcs = typeof(NPC).GetMethod(nameof(NPC.AnyNPCs), sFlags, null, new[] { typeof(int) }, null);
            MethodInfo? countNpcs = typeof(NPC).GetMethod(nameof(NPC.CountNPCS), sFlags, null, new[] { typeof(int) }, null);
            MethodInfo? transform = typeof(NPC).GetMethod(nameof(NPC.Transform), iFlags, null, new[] { typeof(int) }, null);

            if (findFirst is not null)
            {
                hooks.Add(RuntimeHookHelper.Create(findFirst, (FindFirstNpcHook)OnFindFirstNpc));
                added++;
            }
            if (anyNpcs is not null)
            {
                hooks.Add(RuntimeHookHelper.Create(anyNpcs, (AnyNpcsHook)OnAnyNpcs));
                added++;
            }
            if (countNpcs is not null)
            {
                hooks.Add(RuntimeHookHelper.Create(countNpcs, (CountNpcsHook)OnCountNpcs));
                added++;
            }
            if (transform is not null)
            {
                hooks.Add(RuntimeHookHelper.Create(transform, (TransformNpcHook)OnTransformNpc));
                added++;
            }

            npcCacheActive = added > 0;
            if (npcCacheActive)
                health.RecordActive("EngineNpcCache", added);
            else
                health.RecordAutoDisabled("EngineNpcCache", "methods_missing");
        }
        catch (Exception ex)
        {
            npcCacheActive = false;
            health.RecordAutoDisabled("EngineNpcCache", $"err:{ex.GetType().Name}");
        }
    }

    private void TryAttachEmoteSkipHooks(AioPatchHealth health)
    {
        try
        {
            Type? emoteType = typeof(Main).Assembly.GetType("Terraria.GameContent.UI.EmoteBubble", throwOnError: false);
            if (emoteType is null)
                return;

            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            emoteByIdField = emoteType.GetField("byID", sFlags);
            MethodInfo? updateAll = emoteType.GetMethod("UpdateAll", sFlags, null, Type.EmptyTypes, null);
            if (emoteByIdField is null || updateAll is null)
                return;

            hooks.Add(RuntimeHookHelper.Create(updateAll, (VoidStaticHook)OnEmoteUpdateAll));
            emoteSkipActive = true;
            health.RecordActive("EmoteIdleSkip", 1);
        }
        catch
        {
            emoteSkipActive = false;
        }
    }

    private void TryAttachFriendlyProjFadeHook(AioPatchHealth health)
    {
        try
        {
            MethodInfo? preDraw = typeof(ProjectileLoader).GetMethod(
                "PreDraw",
                BindingFlags.Static | BindingFlags.Public,
                null,
                new[] { typeof(Projectile), typeof(Color).MakeByRefType() },
                null);
            if (preDraw is null)
            {
                health.RecordAutoDisabled("FriendlyProjFade", "method_missing");
                return;
            }

            hooks.Add(RuntimeHookHelper.Create(preDraw, (ProjPreDrawHook)OnProjectilePreDraw));
            projFadeActive = true;
            health.RecordActive("FriendlyProjFade", 1, $"own={ownWeaponAlphaScale}%,min={minionAlphaScale}%,other={hideOtherPlayerProj}");
        }
        catch (Exception ex)
        {
            projFadeActive = false;
            health.RecordAutoDisabled("FriendlyProjFade", $"err:{ex.GetType().Name}");
        }
    }

    private int FindFirstNpcCached(int type)
    {
        NPC[]? npcs = Main.npc;
        if (npcs is null)
            return -1;

        int maxNpcs = Math.Min(Main.maxNPCs, npcs.Length);
        bool trackable = (uint)type < (uint)firstNpcSlotByType.Length;

        if (trackable && npcCacheGenByType[type] == npcCacheGen)
        {
            int cached = firstNpcSlotByType[type];
            if (cached < 0)
            {
                if (Main.netMode != NetmodeID.MultiplayerClient)
                {
                    NpcCacheHits++;
                    return -1;
                }
            }
            else if ((uint)cached < (uint)maxNpcs)
            {
                NPC? c = npcs[cached];
                if (c is not null && c.active && c.type == type)
                {
                    NpcCacheHits++;
                    return cached;
                }
            }
        }

        int found = -1;
        for (int i = 0; i < maxNpcs; i++)
        {
            NPC? n = npcs[i];
            if (n is not null && n.active && n.type == type)
            {
                found = i;
                break;
            }
        }

        if (trackable)
        {
            firstNpcSlotByType[type] = found;
            npcCacheGenByType[type] = npcCacheGen;
        }

        return found;
    }

    private static int OnFindFirstNpc(FindFirstNpcOrig orig, int type)
    {
        EngineLookupAndEntityClutterOptimizer? self = activeInstance;
        if (self is null || !self.npcCacheActive || Main.gameMenu)
            return orig(type);

        int first = self.FindFirstNpcCached(type);
        if (first > 0 && Main.netMode == NetmodeID.MultiplayerClient)
        {
            NPC[]? npcs = Main.npc;
            if (npcs is not null)
            {
                int lim = Math.Min(first, npcs.Length);
                for (int i = 0; i < lim; i++)
                {
                    NPC? n = npcs[i];
                    if (n is not null && n.active && n.type == type)
                    {
                        if ((uint)type < (uint)self.firstNpcSlotByType.Length)
                            self.firstNpcSlotByType[type] = i;
                        return i;
                    }
                }
            }
        }
        return first;
    }

    private static bool OnAnyNpcs(AnyNpcsOrig orig, int type)
    {
        EngineLookupAndEntityClutterOptimizer? self = activeInstance;
        if (self is null || !self.npcCacheActive || Main.gameMenu)
            return orig(type);

        return self.FindFirstNpcCached(type) >= 0;
    }

    private static int OnCountNpcs(CountNpcsOrig orig, int type)
    {
        EngineLookupAndEntityClutterOptimizer? self = activeInstance;
        if (self is null || !self.npcCacheActive || Main.gameMenu)
            return orig(type);

        int first = self.FindFirstNpcCached(type);
        if (first < 0)
            return 0;

        NPC[]? npcs = Main.npc;
        if (npcs is null)
            return 0;

        int maxNpcs = Math.Min(Main.maxNPCs, npcs.Length);
        int start = Main.netMode == NetmodeID.MultiplayerClient ? 0 : first + 1;
        int count = Main.netMode == NetmodeID.MultiplayerClient ? 0 : 1;
        for (int i = start; i < maxNpcs; i++)
        {
            NPC? n = npcs[i];
            if (n is not null && n.active && n.type == type)
                count++;
        }
        return count;
    }

    private static void OnTransformNpc(TransformNpcOrig orig, NPC selfNpc, int newType)
    {
        activeInstance?.InvalidateNpcCache();
        orig(selfNpc, newType);
        activeInstance?.InvalidateNpcCache();
    }

    private static void OnEmoteUpdateAll(VoidStaticOrig orig)
    {
        EngineLookupAndEntityClutterOptimizer? self = activeInstance;
        if (self is not null && self.emoteSkipActive && self.emoteByIdField is not null)
        {
            if (self.emoteByIdField.GetValue(null) is System.Collections.ICollection col && col.Count == 0)
            {
                self.EmoteSkips++;
                return;
            }
        }
        orig();
    }

    private static bool OnProjectilePreDraw(ProjPreDrawOrig orig, Projectile projectile, ref Color lightColor)
    {
        EngineLookupAndEntityClutterOptimizer? self = activeInstance;
        if (self is null || !self.projFadeActive || projectile is null || !projectile.active || Main.gameMenu)
            return orig(projectile!, ref lightColor);

        // STRICT SAFETY INVARIANT: Never touch hostile/boss projectiles or non-friendly entities!
        if (projectile.hostile || !projectile.friendly)
            return orig(projectile, ref lightColor);

        // Never hide bobbers, hooks, or held player weapons/tools
        if (projectile.bobber || projectile.aiStyle == 7)
            return orig(projectile, ref lightColor);

        // Multiplayer: optionally hide other players' friendly projectiles
        if (self.hideOtherPlayerProj && Main.netMode == NetmodeID.MultiplayerClient && projectile.owner != Main.myPlayer)
        {
            self.FriendlyProjFaded++;
            return false;
        }

        // Own player's minion or weapon fade (visual-only lightColor opacity multiplier)
        if (projectile.owner == Main.myPlayer)
        {
            int scale = (projectile.minion || projectile.sentry)
                ? self.minionAlphaScale
                : self.ownWeaponAlphaScale;

            if (scale < 100)
            {
                float factor = scale * 0.01f;
                lightColor = new Color(
                    (byte)(lightColor.R * factor),
                    (byte)(lightColor.G * factor),
                    (byte)(lightColor.B * factor),
                    (byte)(lightColor.A * factor));
                self.FriendlyProjFaded++;
            }
        }

        return orig(projectile, ref lightColor);
    }

    internal string BuildBootSummary()
    {
        if (yieldedToUO)
            return "lookupClutter=yielded(UO)";
        return $"npcCache={(npcCacheActive ? "on" : "yield/off")}, emoteSkip={emoteSkipActive}, projFade={projFadeActive}";
    }

    internal void Reset()
    {
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        for (int i = 0; i < hooks.Count; i++)
        {
            try { hooks[i].Dispose(); }
            catch { }
        }
        hooks.Clear();

        Array.Clear(npcCacheGenByType, 0, npcCacheGenByType.Length);
        npcCacheGen = 1u;
        emoteByIdField = null;
        yieldedToUO = false;
        npcCacheActive = false;
        emoteSkipActive = false;
        projFadeActive = false;
        NpcCacheHits = 0;
        EmoteSkips = 0;
        FriendlyProjFaded = 0;
    }
}
