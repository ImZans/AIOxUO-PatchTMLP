#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.Graphics.Effects;
using Terraria.ModLoader;

using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Catalyst;

/// <summary>
/// Runtime-discovered visual optimizer tailored specifically to CatalystMod on Arm Mali-G615 MC6:
/// 1. Hooks CatalystMod CustomSky.Draw (e.g. Astrageldon cosmic nebula sky) to bypass heavy
///    multi-layer sky shaders during thermal/bullet-hell spikes or when bossSkyMode == "off".
/// 2. Suppresses CatalystMod screen Filters in Filters.Scene so tML-Pocket-Launcher's built-in
///    GpuBandwidthFastPathPatch automatically skips full-screen screenTarget1 capture/resolve.
/// 3. Applies safe client-only visual tweaks to CatalystClientConfig (textSparkles,
///    SulphurousSeaCustomBG, ExtraFlashyExpertText) and restores them cleanly on Dispose().
/// 4. Trims Catalyst-owned particles in both Calamity's GeneralParticleHandler (safe Time=Lifetime
///    + particlesToKill path) and any discovered CatalystMod-internal particle/metaball lists.
/// 5. Optimizes Intergelactic armor's orbiting asteroid ring (light dust suppression or optional
///    hide_visual PreDraw bypass without removing contact damage or set bonus).
/// </summary>
internal sealed class CatalystVisualOptimizer
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate bool ModProjPreDrawOrig<in TProj>(TProj self, ref Color lightColor);
    private delegate bool ModProjPreDrawHook<TProj>(ModProjPreDrawOrig<TProj> orig, TProj self, ref Color lightColor);

    private static CatalystVisualOptimizer? active;

    private static readonly string[] CatalystFilterKeywords =
    {
        "catalyst", "astrageldon", "astral", "metanova", "intergelactic", "nova",
    };

    private static readonly string[] ConfigBoolKeys =
    {
        "textSparkles", "TextSparkles",
        "SulphurousSeaCustomBG", "sulphurousSeaCustomBG",
        "ExtraFlashyExpertText", "extraFlashyExpertText",
    };

    private readonly List<IDisposable> hooks = new();
    private readonly List<string> hookedSkyNames = new();
    private readonly List<IList> internalVisualLists = new();
    private readonly List<(object Target, FieldInfo? Field, PropertyInfo? Prop, bool Original)> savedConfigBools = new();

    private Assembly? catalystAsm;
    private FieldInfo? filterDictField;

    // Calamity GeneralParticleHandler (reflection-bound so we don't need CalamityMod.dll at compile time)
    private IList? calActiveParticles;
    private IList? calParticlesToKill;
    private FieldInfo? calImportantField;
    private PropertyInfo? calImportantProp;
    private FieldInfo? calTimeField;
    private FieldInfo? calLifetimeField;
    private PropertyInfo? calSetLifetimeProp;
    private FieldInfo? calPositionField;

    // Lookup flags indexed by type ID (O(1), zero GC per frame)
    private bool[] catalystDustMask = Array.Empty<bool>();
    private bool[] intergelacticRingMask = Array.Empty<bool>();

    // Cached active ring positions (refreshed every 2 ticks)
    private readonly Vector2[] ringCenters = new Vector2[16];
    private int ringCenterCount;

    // Live runtime control flags read by static hooked methods
    private Func<bool>? shouldSkipSkyDraw;
    private Func<bool>? shouldHideRingVisual;

    internal int AstrageldonNpcType { get; private set; } = -1;
    internal int CatalystDustCount { get; private set; }
    internal int IntergelacticRingTypeCount { get; private set; }
    internal int HookedSkyCount => hookedSkyNames.Count;
    internal int HookCount => hooks.Count;
    internal int InternalVisualListCount => internalVisualLists.Count;
    internal bool CalamityParticlesBound => calActiveParticles is not null;
    internal int ConfigTweaksApplied => savedConfigBools.Count;

    internal int SkyDrawsSkipped { get; private set; }
    internal int FiltersSuppressed { get; private set; }
    internal int ParticlesTrimmed { get; private set; }
    internal int RingDrawsSkipped { get; private set; }

    internal void Install(
        Assembly? asm,
        Mod? catalystMod,
        bool optimizeModConfig,
        bool hookBossSky,
        bool hookRingPreDraw,
        Func<bool> skipSkyPredicate,
        Func<bool> hideRingPredicate)
    {
        catalystAsm = asm;
        shouldSkipSkyDraw = skipSkyPredicate;
        shouldHideRingVisual = hideRingPredicate;
        active = this;

        InitFilterReflection();
        BuildEntityLookups(catalystMod);
        BindCalamityParticles();

        if (asm is not null)
        {
            DiscoverInternalVisualLists(asm);
            if (hookBossSky)
                HookCatalystSkies(asm);
            if (hookRingPreDraw)
                HookIntergelacticRingDraws(asm);
        }

        if (optimizeModConfig && catalystMod is not null)
            ApplyCatalystClientConfigTweaks(catalystMod);
    }

    internal bool IsCatalystDust(int dustType)
        => (uint)dustType < (uint)catalystDustMask.Length && catalystDustMask[dustType];

    internal void RefreshIntergelacticRingPositions()
    {
        ringCenterCount = 0;
        if (IntergelacticRingTypeCount == 0 || Main.projectile is null)
            return;

        Projectile[] projs = Main.projectile;
        int limit = Math.Min(Main.maxProjectiles, projs.Length);
        int maskLen = intergelacticRingMask.Length;

        for (int i = 0; i < limit && ringCenterCount < ringCenters.Length; i++)
        {
            Projectile? p = projs[i];
            if (p is not null && p.active && (uint)p.type < (uint)maskLen && intergelacticRingMask[p.type])
                ringCenters[ringCenterCount++] = p.Center;
        }
    }

    internal bool IsNearIntergelacticRing(float x, float y, float radiusSq)
    {
        for (int i = 0; i < ringCenterCount; i++)
        {
            float dx = x - ringCenters[i].X;
            float dy = y - ringCenters[i].Y;
            if ((dx * dx) + (dy * dy) <= radiusSq)
                return true;
        }
        return false;
    }

    private void InitFilterReflection()
    {
        try
        {
            Type? baseType = typeof(FilterManager).BaseType;
            while (baseType is not null && filterDictField is null)
            {
                filterDictField = baseType.GetField("_effects", AnyFlags);
                baseType = baseType.BaseType;
            }
        }
        catch { }
    }

    private void BuildEntityLookups(Mod? catalystMod)
    {
        if (catalystMod is null)
            return;

        try
        {
            if (ModContent.TryFind<ModNPC>("CatalystMod", "Astrageldon", out ModNPC astra))
                AstrageldonNpcType = astra.Type;
        }
        catch { }

        int maxDustId = 0;
        var dustIds = new List<int>();
        int maxProjId = 0;
        var ringIds = new List<int>();

        try
        {
            foreach (ILoadable loadable in catalystMod.GetContent())
            {
                if (loadable is ModDust md)
                {
                    int id = md.Type;
                    if (id > 0)
                    {
                        dustIds.Add(id);
                        if (id > maxDustId) maxDustId = id;
                    }
                }
                else if (loadable is ModNPC mn && AstrageldonNpcType < 0)
                {
                    if (mn.Name.Equals("Astrageldon", StringComparison.OrdinalIgnoreCase))
                        AstrageldonNpcType = mn.Type;
                }
                else if (loadable is ModProjectile mp)
                {
                    string name = mp.Name;
                    if (name.Contains("Intergelactic", StringComparison.OrdinalIgnoreCase) &&
                        (name.Contains("Orbit", StringComparison.OrdinalIgnoreCase) ||
                         name.Contains("Ring", StringComparison.OrdinalIgnoreCase) ||
                         name.Contains("Rock", StringComparison.OrdinalIgnoreCase)))
                    {
                        int id = mp.Type;
                        if (id > 0)
                        {
                            ringIds.Add(id);
                            if (id > maxProjId) maxProjId = id;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:catalyst] Entity lookup scan warning: {ex.Message}");
        }

        if (maxDustId > 0)
        {
            catalystDustMask = new bool[maxDustId + 1];
            for (int i = 0; i < dustIds.Count; i++)
                catalystDustMask[dustIds[i]] = true;
            CatalystDustCount = dustIds.Count;
        }

        if (maxProjId > 0)
        {
            intergelacticRingMask = new bool[maxProjId + 1];
            for (int i = 0; i < ringIds.Count; i++)
                intergelacticRingMask[ringIds[i]] = true;
            IntergelacticRingTypeCount = ringIds.Count;
        }
    }

    private void HookCatalystSkies(Assembly asm)
    {
        Type[] types = SafeGetTypes(asm);
        Type[] drawSig = { typeof(SpriteBatch), typeof(float), typeof(float) };

        for (int i = 0; i < types.Length; i++)
        {
            Type t = types[i];
            if (t.IsAbstract || t.IsGenericTypeDefinition || !typeof(CustomSky).IsAssignableFrom(t))
                continue;
            string ns = t.Namespace ?? string.Empty;
            if (!ns.StartsWith("CatalystMod", StringComparison.Ordinal))
                continue;

            MethodInfo? drawMethod = t.GetMethod("Draw", AnyFlags | BindingFlags.DeclaredOnly, null, drawSig, null);
            if (drawMethod is null)
                continue;

            try
            {
                MethodInfo closed = typeof(CatalystVisualOptimizer)
                    .GetMethod(nameof(OnCatalystSkyDraw), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(t);
                Type origType = typeof(Action<,,,>).MakeGenericType(t, typeof(SpriteBatch), typeof(float), typeof(float));
                Type hookType = typeof(Action<,,,,>).MakeGenericType(origType, t, typeof(SpriteBatch), typeof(float), typeof(float));
                hooks.Add(RuntimeHookHelper.Create(drawMethod, Delegate.CreateDelegate(hookType, closed)));
                hookedSkyNames.Add(t.Name);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AIO:catalyst] Sky hook {t.Name} skipped: {ex.Message}");
            }
        }
    }

    private static void OnCatalystSkyDraw<TSky>(Action<TSky, SpriteBatch, float, float> orig, TSky self, SpriteBatch spriteBatch, float minDepth, float maxDepth)
        where TSky : class
    {
        CatalystVisualOptimizer? opt = active;
        if (opt is not null && opt.shouldSkipSkyDraw is not null && opt.shouldSkipSkyDraw())
        {
            opt.SkyDrawsSkipped++;
            return;
        }
        orig(self, spriteBatch, minDepth, maxDepth);
    }

    private void HookIntergelacticRingDraws(Assembly asm)
    {
        Type[] types = SafeGetTypes(asm);
        Type[] preDrawSig = { typeof(Color).MakeByRefType() };
        Type[] postDrawSig = { typeof(Color) };

        for (int i = 0; i < types.Length; i++)
        {
            Type t = types[i];
            if (t.IsAbstract || t.IsGenericTypeDefinition || !typeof(ModProjectile).IsAssignableFrom(t))
                continue;
            string ns = t.Namespace ?? string.Empty;
            if (!ns.StartsWith("CatalystMod", StringComparison.Ordinal))
                continue;

            string name = t.Name;
            if (!name.Contains("Intergelactic", StringComparison.OrdinalIgnoreCase) ||
                (!name.Contains("Orbit", StringComparison.OrdinalIgnoreCase) &&
                 !name.Contains("Ring", StringComparison.OrdinalIgnoreCase) &&
                 !name.Contains("Rock", StringComparison.OrdinalIgnoreCase)))
                continue;

            MethodInfo? preDraw = t.GetMethod("PreDraw", AnyFlags | BindingFlags.DeclaredOnly, null, preDrawSig, null);
            if (preDraw is not null && preDraw.ReturnType == typeof(bool))
            {
                try
                {
                    MethodInfo closed = typeof(CatalystVisualOptimizer)
                        .GetMethod(nameof(OnIntergelacticRingPreDraw), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(t);
                    Type hookType = typeof(ModProjPreDrawHook<>).MakeGenericType(t);
                    hooks.Add(RuntimeHookHelper.Create(preDraw, Delegate.CreateDelegate(hookType, closed)));
                }
                catch (Exception ex) { Console.WriteLine($"[AIO:catalyst] Ring PreDraw hook {t.Name} skipped: {ex.Message}"); }
            }

            MethodInfo? postDraw = t.GetMethod("PostDraw", AnyFlags | BindingFlags.DeclaredOnly, null, postDrawSig, null);
            if (postDraw is not null && postDraw.ReturnType == typeof(void))
            {
                try
                {
                    MethodInfo closed = typeof(CatalystVisualOptimizer)
                        .GetMethod(nameof(OnIntergelacticRingPostDraw), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(t);
                    Type origType = typeof(Action<,>).MakeGenericType(t, typeof(Color));
                    Type hookType = typeof(Action<,,>).MakeGenericType(origType, t, typeof(Color));
                    hooks.Add(RuntimeHookHelper.Create(postDraw, Delegate.CreateDelegate(hookType, closed)));
                }
                catch (Exception ex) { Console.WriteLine($"[AIO:catalyst] Ring PostDraw hook {t.Name} skipped: {ex.Message}"); }
            }
        }
    }

    private static bool OnIntergelacticRingPreDraw<TProj>(ModProjPreDrawOrig<TProj> orig, TProj self, ref Color lightColor)
        where TProj : class
    {
        CatalystVisualOptimizer? opt = active;
        if (opt is not null && opt.shouldHideRingVisual is not null && opt.shouldHideRingVisual())
        {
            opt.RingDrawsSkipped++;
            return false;
        }
        return orig(self, ref lightColor);
    }

    private static void OnIntergelacticRingPostDraw<TProj>(Action<TProj, Color> orig, TProj self, Color lightColor)
        where TProj : class
    {
        CatalystVisualOptimizer? opt = active;
        if (opt is not null && opt.shouldHideRingVisual is not null && opt.shouldHideRingVisual())
            return;
        orig(self, lightColor);
    }

    private void BindCalamityParticles()
    {
        try
        {
            if (!ModLoader.TryGetMod("CalamityMod", out Mod? calamityMod) || calamityMod?.Code is null)
                return;

            Assembly calAsm = calamityMod.Code;
            Type? handlerType = calAsm.GetType("CalamityMod.Particles.GeneralParticleHandler");
            Type? particleType = calAsm.GetType("CalamityMod.Particles.Particle");
            if (handlerType is null || particleType is null)
                return;

            calActiveParticles = handlerType.GetField("activeParticles", AnyFlags)?.GetValue(null) as IList;
            calParticlesToKill = handlerType.GetField("particlesToKill", AnyFlags)?.GetValue(null) as IList;
            calImportantField = particleType.GetField("Important", AnyFlags);
            calImportantProp = particleType.GetProperty("Important", AnyFlags);
            calTimeField = particleType.GetField("Time", AnyFlags);
            calLifetimeField = particleType.GetField("Lifetime", AnyFlags);
            calSetLifetimeProp = particleType.GetProperty("SetLifetime", AnyFlags);
            calPositionField = particleType.GetField("Position", AnyFlags);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:catalyst] Calamity particle bridge skipped: {ex.Message}");
            calActiveParticles = null;
            calParticlesToKill = null;
        }
    }

    private void DiscoverInternalVisualLists(Assembly asm)
    {
        var seen = new HashSet<IList>(ReferenceEqualityComparer.Instance);
        Type[] types = SafeGetTypes(asm);

        for (int i = 0; i < types.Length; i++)
        {
            Type t = types[i];
            if (t.IsGenericTypeDefinition)
                continue;

            string fullName = t.FullName ?? t.Name;
            bool visualOwner =
                fullName.Contains("Particle", StringComparison.OrdinalIgnoreCase) ||
                fullName.Contains("Metaball", StringComparison.OrdinalIgnoreCase) ||
                fullName.Contains("Sparkle", StringComparison.OrdinalIgnoreCase) ||
                fullName.Contains("Vfx", StringComparison.OrdinalIgnoreCase);

            if (!visualOwner)
                continue;

            FieldInfo[] fields;
            try { fields = t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); }
            catch { continue; }

            for (int j = 0; j < fields.Length; j++)
            {
                FieldInfo f = fields[j];
                if (!typeof(IList).IsAssignableFrom(f.FieldType) || !f.FieldType.IsGenericType)
                    continue;

                string fname = f.Name;
                if (!fname.Contains("particle", StringComparison.OrdinalIgnoreCase) &&
                    !fname.Contains("sparkle", StringComparison.OrdinalIgnoreCase) &&
                    !fname.Contains("metaball", StringComparison.OrdinalIgnoreCase))
                    continue;

                Type elemType = f.FieldType.GetGenericArguments()[0];
                // Strict guard: never touch registries of ModTypes, Types, strings, or Terraria entities.
                if (elemType == typeof(string) || elemType == typeof(Type) ||
                    typeof(ILoadable).IsAssignableFrom(elemType) ||
                    typeof(Entity).IsAssignableFrom(elemType))
                    continue;

                bool hasVisualFields =
                    elemType.GetField("Time", AnyFlags) is not null ||
                    elemType.GetField("Lifetime", AnyFlags) is not null ||
                    elemType.GetField("timeLeft", AnyFlags) is not null ||
                    elemType.GetField("Scale", AnyFlags) is not null ||
                    elemType.GetField("Size", AnyFlags) is not null ||
                    elemType.GetField("Position", AnyFlags) is not null;

                if (!hasVisualFields)
                    continue;

                try
                {
                    if (f.GetValue(null) is IList list && !list.IsFixedSize && !list.IsReadOnly && seen.Add(list))
                        internalVisualLists.Add(list);
                }
                catch { }
            }
        }
    }

    private void ApplyCatalystClientConfigTweaks(Mod catalystMod)
    {
        try
        {
            Type? cfgMgr = typeof(ModLoader).Assembly.GetType("Terraria.ModLoader.Config.ConfigManager");
            FieldInfo? configsField = cfgMgr?.GetField("Configs", AnyFlags);
            if (configsField?.GetValue(null) is not IDictionary configsDict)
                return;

            if (!configsDict.Contains(catalystMod) || configsDict[catalystMod] is not IList modConfigs)
                return;

            for (int i = 0; i < modConfigs.Count; i++)
            {
                object? cfg = modConfigs[i];
                if (cfg is null)
                    continue;

                Type ct = cfg.GetType();
                for (int k = 0; k < ConfigBoolKeys.Length; k++)
                {
                    string key = ConfigBoolKeys[k];
                    FieldInfo? f = ct.GetField(key, AnyFlags);
                    if (f is not null && f.FieldType == typeof(bool))
                    {
                        bool origVal = (bool)(f.GetValue(cfg) ?? false);
                        if (origVal)
                        {
                            savedConfigBools.Add((cfg, f, null, origVal));
                            f.SetValue(cfg, false);
                        }
                        continue;
                    }

                    PropertyInfo? p = ct.GetProperty(key, AnyFlags);
                    if (p is not null && p.CanRead && p.CanWrite && p.PropertyType == typeof(bool))
                    {
                        bool origVal = (bool)(p.GetValue(cfg) ?? false);
                        if (origVal)
                        {
                            savedConfigBools.Add((cfg, null, p, origVal));
                            p.SetValue(cfg, false);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:catalyst] ClientConfig optimization skipped: {ex.Message}");
        }
    }

    internal void StepFilters(string filterMode, int thermalState, bool astrageldonActive)
    {
        if (filterMode == "off" || Filters.Scene is null)
            return;

        bool suppress = filterMode == "always" ||
                        (filterMode == "adaptive" && (thermalState >= AioThermalGovernor.StateWarm || astrageldonActive));
        if (!suppress)
            return;

        try
        {
            if (filterDictField?.GetValue(Filters.Scene) is not Dictionary<string, Filter> effects)
                return;

            foreach (var pair in effects)
            {
                Filter? f = pair.Value;
                if (f is null || !f.IsActive())
                    continue;

                bool ownedByCatalyst =
                    (catalystAsm is not null && f.GetType().Assembly == catalystAsm) ||
                    MatchesCatalystKey(pair.Key);

                if (!ownedByCatalyst)
                    continue;

                if (f.Priority < EffectPriority.VeryHigh || filterMode == "always")
                {
                    f.Deactivate();
                    if (f.Opacity > 0.01f)
                        f.Opacity = 0f;
                    FiltersSuppressed++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:catalyst] Filter step skipped: {ex.Message}");
        }
    }

    internal void StepParticles(int budget, float marginPx, int thermalState, bool astrageldonActive)
    {
        // 1. Trim CatalystMod-internal visual lists (if any were discovered).
        for (int i = 0; i < internalVisualLists.Count; i++)
        {
            IList list = internalVisualLists[i];
            int count = list.Count;
            if (count <= budget)
                continue;

            // Remove from tail (O(1) on List<T>) to prevent memory thrash and array shifting.
            for (int j = count - 1; j >= budget; j--)
            {
                list.RemoveAt(j);
                ParticlesTrimmed++;
            }
        }

        // 2. Trim CatalystMod-owned particles inside Calamity's GeneralParticleHandler.
        if (calActiveParticles is null || calActiveParticles.Count == 0)
            return;

        IList activeList = calActiveParticles;
        int total = activeList.Count;
        if (total < 32 && thermalState == AioThermalGovernor.StateCool)
            return;

        float left = Main.screenPosition.X - marginPx;
        float right = Main.screenPosition.X + Main.screenWidth + marginPx;
        float top = Main.screenPosition.Y - marginPx;
        float bottom = Main.screenPosition.Y + Main.screenHeight + marginPx;

        bool canExpire = calTimeField is not null && calLifetimeField is not null;
        bool canKill = calParticlesToKill is not null;

        bool trimAnyBossParticle = astrageldonActive && thermalState >= AioThermalGovernor.StateWarm;
        int countedAlive = 0;
        for (int i = total - 1; i >= 0; i--)
        {
            object? p = activeList[i];
            if (p is null)
                continue;

            bool isCatalystParticle = catalystAsm is not null && p.GetType().Assembly == catalystAsm;
            if (!isCatalystParticle && !trimAnyBossParticle)
                continue;

            if (IsCalImportant(p) || IsCalExpiring(p))
                continue;

            if (calPositionField is not null && calPositionField.GetValue(p) is Vector2 pos)
            {
                if (pos.X < left || pos.X > right || pos.Y < top || pos.Y > bottom)
                {
                    if (ExpireCalParticle(activeList, i, p, canExpire, canKill))
                    {
                        ParticlesTrimmed++;
                        continue;
                    }
                }
            }

            countedAlive++;
        }

        int excess = countedAlive - budget;
        if (excess <= 0)
            return;

        int curCount = activeList.Count;
        for (int i = 0; i < curCount && excess > 0; i++)
        {
            object? p = activeList[i];
            if (p is null)
                continue;

            bool isCatalystParticle = catalystAsm is not null && p.GetType().Assembly == catalystAsm;
            if (!isCatalystParticle && !trimAnyBossParticle)
                continue;

            if (IsCalImportant(p) || IsCalExpiring(p))
                continue;

            if (ExpireCalParticle(activeList, i, p, canExpire, canKill))
            {
                excess--;
                ParticlesTrimmed++;
                if (!canExpire && !canKill)
                {
                    i--;
                    curCount--;
                }
            }
        }
    }

    private bool ExpireCalParticle(IList list, int index, object particle, bool canExpire, bool canKill)
    {
        if (canExpire)
        {
            bool hasLifetime = true;
            if (calSetLifetimeProp is not null && calSetLifetimeProp.PropertyType == typeof(bool))
                hasLifetime = calSetLifetimeProp.GetValue(particle) is bool b && b;

            if (hasLifetime)
            {
                int lifetime = (int)(calLifetimeField!.GetValue(particle) ?? 0);
                if (lifetime <= 0) lifetime = 1;
                calTimeField!.SetValue(particle, lifetime);
                if (canKill)
                    calParticlesToKill!.Add(particle);
                return true;
            }
        }

        if (canKill)
        {
            calParticlesToKill!.Add(particle);
            return true;
        }

        if (index >= 0 && index < list.Count)
        {
            list.RemoveAt(index);
            return true;
        }

        return false;
    }

    private bool IsCalImportant(object particle)
    {
        if (calImportantField is not null && calImportantField.FieldType == typeof(bool))
            return calImportantField.GetValue(particle) is bool b && b;
        if (calImportantProp is not null && calImportantProp.PropertyType == typeof(bool))
            return calImportantProp.GetValue(particle) is bool b && b;
        return false;
    }

    private bool IsCalExpiring(object particle)
    {
        if (calTimeField is null || calLifetimeField is null)
            return false;
        if (calTimeField.FieldType != typeof(int) || calLifetimeField.FieldType != typeof(int))
            return false;

        int time = (int)(calTimeField.GetValue(particle) ?? 0);
        int lifetime = (int)(calLifetimeField.GetValue(particle) ?? 0);
        return lifetime > 0 && time >= lifetime;
    }

    private static bool MatchesCatalystKey(string key)
    {
        if (string.IsNullOrEmpty(key))
            return false;

        string lower = key.ToLowerInvariant();
        for (int i = 0; i < CatalystFilterKeywords.Length; i++)
        {
            if (lower.Contains(CatalystFilterKeywords[i], StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static Type[] SafeGetTypes(Assembly asm)
    {
        try { return asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex)
        {
            var list = new List<Type>(ex.Types.Length);
            for (int i = 0; i < ex.Types.Length; i++)
            {
                if (ex.Types[i] is not null)
                    list.Add(ex.Types[i]!);
            }
            return list.ToArray();
        }
        catch { return Array.Empty<Type>(); }
    }

    internal void Dispose()
    {
        if (ReferenceEquals(active, this))
            active = null;

        for (int i = 0; i < hooks.Count; i++)
        {
            try { hooks[i].Dispose(); }
            catch (Exception ex) { Console.WriteLine($"[D8300-AIO:catalyst] Hook dispose warning: {ex.Message}"); }
        }
        hooks.Clear();

        for (int i = 0; i < savedConfigBools.Count; i++)
        {
            var item = savedConfigBools[i];
            try
            {
                if (item.Field is not null) item.Field.SetValue(item.Target, item.Original);
                else if (item.Prop is not null && item.Prop.CanWrite) item.Prop.SetValue(item.Target, item.Original);
            }
            catch { }
        }
        savedConfigBools.Clear();
        hookedSkyNames.Clear();
        internalVisualLists.Clear();

        calActiveParticles = null;
        calParticlesToKill = null;
        catalystAsm = null;
        shouldSkipSkyDraw = null;
        shouldHideRingVisual = null;
    }
}
