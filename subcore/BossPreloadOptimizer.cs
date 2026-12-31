#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Content;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;

namespace Dimensity8300AIO.SubCore;

/// <summary>
/// BossPreload v2 (zero MonoMod hooks, &lt;= 1.2 ms/tick):
/// - Lazily indexes modded boss projectiles AND worm/boss segment NPCs (DoG, Exo Mechs, Infernum,
///   WoTM, WOTG, Fargo) on the first in-world tick after all mods load.
/// - Requests unloaded TextureAssets.Npc / TextureAssets.Projectile via non-blocking AssetRequestMode.AsyncLoad
///   when holding a boss-summon item or on the first tick a boss spawns, shrinking first-spawn I/O hitching.
/// - Optional Budgeted Combat JIT Warmup (combatJitWarmup, &lt;= 1.0 ms/tick, idle-only): warms key modded
///   boss AI() and PreDraw() methods via RuntimeHelpers.PrepareMethod before combat begins.
/// - Automatically disabled when preset == low_end, AIO LEC / AIO LEF / AIO LEW is active
///   (IsPreloadDisabledByHub), or UltraOptimizer is loaded, so 3-4 GB RAM devices never pre-bloat RAM.
/// - Leaves shader warmup strictly to MobilePerfSuite's ShaderWarmupPatch (zero scratch RTs).
/// </summary>
internal sealed class BossPreloadOptimizer
{
    private const int MaxTextureRequestsPerTick = 8;
    private const double MaxFrameBudgetMs = 1.2;
    private const int MaxJitMethodsPerTick = 3;
    private const double MaxJitBudgetMs = 1.0;
    private const int MaxJitQueueTotal = 64;

    private static readonly string[] BossModPrefixes =
    {
        "CalamityMod", "InfernumMode", "WoTM", "NoxusBoss",
        "FargowiltasSouls", "CatalystMod", "CalamityHunt"
    };

    private struct TexPreloadEntry
    {
        public string Path;
        public Asset<Texture2D>? Asset;
        public bool IsModded;
    }

    private readonly Dictionary<string, int[]> modBossProjTypes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int[]> modBossNpcTypes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> preloadedBossNpcTypes = new();
    private readonly HashSet<string> preloadedModNamespaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> preloadedSummonItemTypes = new();
    private readonly Queue<TexPreloadEntry> texQueue = new(160);
    private readonly Queue<MethodInfo> jitQueue = new(MaxJitQueueTotal);

    private bool enabled;
    private bool jitEnabled;
    private bool indexBuilt;
    private bool yieldedToUO;
    private bool disabledForLowRam;

    internal int PreloadedTexturesCount { get; private set; }
    internal int JitMethodsWarmed { get; private set; }
    internal bool IsEnabled => (enabled || jitEnabled) && !disabledForLowRam;

    internal void Bind(SubCoreConfig cfg, AioCompanion companion, AioPatchHealth health)
    {
        Reset();
        yieldedToUO = companion.YieldOverlappingToUO;

        if (yieldedToUO)
        {
            enabled = false;
            jitEnabled = false;
            health.RecordYielded("BossPreload", "UO");
            return;
        }

        if (cfg.IsLowEnd || AioHubSchema.IsPreloadDisabledByHub)
        {
            enabled = false;
            jitEnabled = false;
            disabledForLowRam = true;
            health.RecordAutoDisabled("BossPreload", "low_ram_guard");
            return;
        }

        enabled = cfg.BossPreload;
        jitEnabled = cfg.CombatJitWarmup;
        if (!enabled && !jitEnabled)
        {
            health.RecordAutoDisabled("BossPreload", "cfg=off");
            return;
        }

        string tag = (enabled, jitEnabled) switch
        {
            (true, true) => "async<=1.2ms+jit<=1ms",
            (true, false) => "async<=1.2ms",
            _ => "jit<=1ms",
        };
        health.RecordActive("BossPreload", 0, tag);
    }

    internal void Tick(bool bossActive, ulong tick)
    {
        if ((!enabled && !jitEnabled) || Main.dedServ || Main.gameMenu)
            return;

        // Dynamically disable if AIO LEC, AIO LEF, or AIO LEW loaded after AIO SUB-CORE.
        if (AioHubSchema.IsPreloadDisabledByHub)
        {
            disabledForLowRam = true;
            enabled = false;
            jitEnabled = false;
            texQueue.Clear();
            jitQueue.Clear();
            return;
        }

        if (!indexBuilt)
        {
            indexBuilt = true;
            BuildBossAssetIndex();
        }

        if (enabled && texQueue.Count > 0)
            DrainPreloadQueue();

        // Only run budgeted JIT warmup during idle exploration so combat frames stay 100% untouched.
        if (jitEnabled && !bossActive && jitQueue.Count > 0 && (tick % 4UL) == 2UL)
            DrainJitWarmupQueue();

        if (!enabled)
            return;

        if (bossActive && (tick % 15UL) == 4UL)
            ScanActiveBossesForPreload();
        else if (!bossActive && (tick % 30UL) == 11UL)
            CheckHeldBossSummonItem();
    }

    internal string BuildBootSummary()
    {
        if (yieldedToUO)
            return "bossPreload=yielded(UO)";
        if (disabledForLowRam)
            return "bossPreload=off(lowRamGuard)";
        if (!enabled && !jitEnabled)
            return "bossPreload=off";
        return $"bossPreload={(enabled ? "on(async+worm)" : "off")},jitWarm={(jitEnabled ? "on" : "off")}";
    }

    private void BuildBossAssetIndex()
    {
        modBossProjTypes.Clear();
        modBossNpcTypes.Clear();
        jitQueue.Clear();

        if (enabled)
            IndexBossProjectiles();

        IndexBossNpcsAndJitTargets();
    }

    private void IndexBossProjectiles()
    {
        try
        {
            var projByMod = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            int projCount = ProjectileLoader.ProjectileCount;
            for (int type = ProjectileID.Count; type < projCount; type++)
            {
                ModProjectile? mp = ProjectileLoader.GetProjectile(type);
                if (mp?.Mod is null)
                    continue;

                string ns = mp.GetType().Namespace ?? string.Empty;
                string name = mp.Name ?? string.Empty;
                bool isBossProj =
                    ns.Contains("Boss", StringComparison.OrdinalIgnoreCase) ||
                    ns.Contains("NPCs", StringComparison.OrdinalIgnoreCase) ||
                    ns.Contains("Infernum", StringComparison.OrdinalIgnoreCase) ||
                    ns.Contains("ExoMechs", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Boss", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Deathray", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Laser", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Telegraph", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Exo", StringComparison.OrdinalIgnoreCase);
                if (!isBossProj)
                    continue;

                string modName = mp.Mod.Name;
                if (!projByMod.TryGetValue(modName, out List<int>? list))
                {
                    list = new List<int>(64);
                    projByMod[modName] = list;
                }
                if (list.Count < 220)
                    list.Add(type);
            }

            foreach (KeyValuePair<string, List<int>> kv in projByMod)
                modBossProjTypes[kv.Key] = kv.Value.ToArray();
        }
        catch
        {
            // Defensive fallback if ProjectileLoader is unavailable in offline tests.
        }
    }

    private void IndexBossNpcsAndJitTargets()
    {
        try
        {
            MethodInfo? getNpcMethod = typeof(NPCLoader).GetMethod(
                "GetNPC",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(int) },
                null);
            if (getNpcMethod is null)
                return;

            var npcByMod = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            int npcCount = NPCLoader.NPCCount;
            int startType = 688; // Vanilla NPCID.Count in tML 1.4.4
            FieldInfo? countField = typeof(NPCID).GetField("Count", BindingFlags.Public | BindingFlags.Static);
            if (countField is not null && countField.GetValue(null) is IConvertible conv)
                startType = conv.ToInt32(null);

            for (int type = startType; type < npcCount; type++)
            {
                if (getNpcMethod.Invoke(null, new object[] { type }) is not ModNPC modNpc || modNpc.Mod is null)
                    continue;

                Type npcClrType = modNpc.GetType();
                string ns = npcClrType.Namespace ?? string.Empty;
                string name = modNpc.Name ?? npcClrType.Name;

                bool isBossOrSegment =
                    ns.Contains("Boss", StringComparison.OrdinalIgnoreCase) ||
                    ns.Contains("ExoMechs", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Boss", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Body", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Tail", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Head", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Segment", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Devourer", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Thanatos", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Ares", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Artemis", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Apollo", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Calamitas", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Yharon", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Nameless", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Avatar", StringComparison.OrdinalIgnoreCase);
                if (!isBossOrSegment)
                    continue;

                string modName = modNpc.Mod.Name;
                if (enabled)
                {
                    if (!npcByMod.TryGetValue(modName, out List<int>? list))
                    {
                        list = new List<int>(32);
                        npcByMod[modName] = list;
                    }
                    if (list.Count < 80)
                        list.Add(type);
                }

                if (jitEnabled && jitQueue.Count < MaxJitQueueTotal && IsPriorityBossMod(modName))
                {
                    TryEnqueueJitMethod(npcClrType, "AI");
                    if (jitQueue.Count < MaxJitQueueTotal)
                        TryEnqueueJitMethod(npcClrType, "PreDraw");
                }
            }

            foreach (KeyValuePair<string, List<int>> kv in npcByMod)
                modBossNpcTypes[kv.Key] = kv.Value.ToArray();
        }
        catch
        {
            // Defensive fallback.
        }
    }

    private static bool IsPriorityBossMod(string modName)
    {
        for (int i = 0; i < BossModPrefixes.Length; i++)
        {
            if (string.Equals(modName, BossModPrefixes[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void TryEnqueueJitMethod(Type clrType, string methodName)
    {
        if (clrType.IsGenericTypeDefinition || clrType.ContainsGenericParameters)
            return;

        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            MethodInfo[] methods = clrType.GetMethods(flags);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (!string.Equals(m.Name, methodName, StringComparison.Ordinal))
                    continue;
                if (m.IsAbstract || m.IsGenericMethod || m.ContainsGenericParameters)
                    continue;

                jitQueue.Enqueue(m);
                return;
            }
        }
        catch
        {
            // Ignore reflection anomalies.
        }
    }

    private void DrainJitWarmupQueue()
    {
        long startTs = Stopwatch.GetTimestamp();
        double freqMs = Stopwatch.Frequency / 1000.0;
        int warmed = 0;

        while (jitQueue.Count > 0 && warmed < MaxJitMethodsPerTick)
        {
            MethodInfo m = jitQueue.Dequeue();
            try
            {
                RuntimeHelpers.PrepareMethod(m.MethodHandle);
                JitMethodsWarmed++;
                warmed++;
            }
            catch
            {
                // Ignore unpreparable methods cleanly.
            }

            if ((Stopwatch.GetTimestamp() - startTs) / freqMs >= MaxJitBudgetMs)
                return;
        }
    }

    private void CheckHeldBossSummonItem()
    {
        try
        {
            Player? lp = Main.LocalPlayer;
            if (lp is null || !lp.active)
                return;

            Item? held = lp.HeldItem;
            if (held is null || held.IsAir)
                return;

            int type = held.type;
            if (preloadedSummonItemTypes.Contains(type))
                return;

            int[]? bossSort = ItemID.Sets.SortingPriorityBossSpawns;
            if (bossSort is null || (uint)type >= (uint)bossSort.Length || bossSort[type] < 0)
                return;

            preloadedSummonItemTypes.Add(type);
            ModItem? mi = held.ModItem;
            if (mi?.Mod is not null)
                EnqueueModBossAssets(mi.Mod.Name);
        }
        catch
        {
            // Safe fallback.
        }
    }

    private void ScanActiveBossesForPreload()
    {
        try
        {
            NPC[]? npcs = Main.npc;
            if (npcs is null)
                return;

            bool[]? countedAsBoss = NPCID.Sets.ShouldBeCountedAsBoss;
            int limit = Math.Min(Main.maxNPCs, npcs.Length);
            for (int i = 0; i < limit; i++)
            {
                NPC? npc = npcs[i];
                if (npc is null || !npc.active)
                    continue;

                bool isBoss = npc.boss || (countedAsBoss is not null && (uint)npc.type < (uint)countedAsBoss.Length && countedAsBoss[npc.type]);
                if (!isBoss)
                    continue;

                if (preloadedBossNpcTypes.Add(npc.type))
                {
                    EnqueueNpcTexture(npc);
                    ModNPC? modNpc = npc.ModNPC;
                    if (modNpc?.Mod is not null)
                        EnqueueModBossAssets(modNpc.Mod.Name);
                }
            }
        }
        catch
        {
            // Safe fallback.
        }
    }

    private void EnqueueNpcTexture(NPC npc)
    {
        int npcType = npc.type;
        Asset<Texture2D>[]? npcTex = TextureAssets.Npc;
        if (npcTex is null || (uint)npcType >= (uint)npcTex.Length)
            return;

        Asset<Texture2D>? asset = npcTex[npcType];
        if (asset is null || asset.IsLoaded || asset.State != AssetState.NotLoaded)
            return;

        ModNPC? modNpc = npc.ModNPC;
        if (modNpc is not null && !string.IsNullOrEmpty(modNpc.Texture))
        {
            texQueue.Enqueue(new TexPreloadEntry { Path = modNpc.Texture, Asset = asset, IsModded = true });
        }
        else if (!string.IsNullOrEmpty(asset.Name))
        {
            texQueue.Enqueue(new TexPreloadEntry { Path = asset.Name, Asset = asset, IsModded = false });
        }
    }

    private void EnqueueModBossAssets(string modName)
    {
        if (string.IsNullOrEmpty(modName) || !preloadedModNamespaces.Add(modName))
            return;

        // 1. Preload boss & worm-segment NPC textures first (stops worm-spawn hitching)
        if (modBossNpcTypes.TryGetValue(modName, out int[]? npcTypes))
        {
            Asset<Texture2D>[]? npcTex = TextureAssets.Npc;
            MethodInfo? getNpcMethod = typeof(NPCLoader).GetMethod("GetNPC", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(int) }, null);
            if (npcTex is not null && getNpcMethod is not null)
            {
                for (int i = 0; i < npcTypes.Length; i++)
                {
                    int nt = npcTypes[i];
                    if ((uint)nt < (uint)npcTex.Length)
                    {
                        Asset<Texture2D>? a = npcTex[nt];
                        if (a is not null && !a.IsLoaded && a.State == AssetState.NotLoaded)
                        {
                            if (getNpcMethod.Invoke(null, new object[] { nt }) is ModNPC mn && !string.IsNullOrEmpty(mn.Texture))
                                texQueue.Enqueue(new TexPreloadEntry { Path = mn.Texture, Asset = a, IsModded = true });
                        }
                    }
                }
            }
        }

        // 2. Preload boss projectile textures
        if (!modBossProjTypes.TryGetValue(modName, out int[]? projTypes))
            return;

        Asset<Texture2D>[]? projTex = TextureAssets.Projectile;
        if (projTex is null)
            return;

        for (int i = 0; i < projTypes.Length; i++)
        {
            int pt = projTypes[i];
            if ((uint)pt < (uint)projTex.Length)
            {
                Asset<Texture2D>? a = projTex[pt];
                if (a is not null && !a.IsLoaded && a.State == AssetState.NotLoaded)
                {
                    ModProjectile? mp = ProjectileLoader.GetProjectile(pt);
                    if (mp is not null && !string.IsNullOrEmpty(mp.Texture))
                        texQueue.Enqueue(new TexPreloadEntry { Path = mp.Texture, Asset = a, IsModded = true });
                }
            }
        }
    }

    private void DrainPreloadQueue()
    {
        long startTs = Stopwatch.GetTimestamp();
        double freqMs = Stopwatch.Frequency / 1000.0;
        int requested = 0;

        while (texQueue.Count > 0 && requested < MaxTextureRequestsPerTick)
        {
            TexPreloadEntry entry = texQueue.Dequeue();
            if (entry.Asset is not null && !entry.Asset.IsLoaded && entry.Asset.State == AssetState.NotLoaded && !string.IsNullOrEmpty(entry.Path))
            {
                try
                {
                    if (entry.IsModded)
                    {
                        if (ModContent.HasAsset(entry.Path))
                        {
                            ModContent.Request<Texture2D>(entry.Path, AssetRequestMode.AsyncLoad);
                            PreloadedTexturesCount++;
                            requested++;
                        }
                    }
                    else if (Main.Assets is not null)
                    {
                        Main.Assets.Request<Texture2D>(entry.Path, AssetRequestMode.AsyncLoad);
                        PreloadedTexturesCount++;
                        requested++;
                    }
                }
                catch
                {
                    // Never interrupt gameplay for speculative preload.
                }
            }

            if ((Stopwatch.GetTimestamp() - startTs) / freqMs >= MaxFrameBudgetMs)
                return;
        }
    }

    internal void Reset()
    {
        enabled = false;
        jitEnabled = false;
        indexBuilt = false;
        yieldedToUO = false;
        disabledForLowRam = false;
        texQueue.Clear();
        jitQueue.Clear();
        modBossProjTypes.Clear();
        modBossNpcTypes.Clear();
        preloadedBossNpcTypes.Clear();
        preloadedModNamespaces.Clear();
        preloadedSummonItemTypes.Clear();
        PreloadedTexturesCount = 0;
        JitMethodsWarmed = 0;
    }
}
