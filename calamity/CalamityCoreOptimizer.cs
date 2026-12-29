#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;

using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Calamity;

/// <summary>
/// Proven CalamityMod v2.0.x - v2.2.x+ core optimizer (carried forward from Calamity Perf v2.0.1
/// and upgraded with strict CompanionMode yielding for MobilePerfSuite and UltraOptimizer):
/// 1. Pre-spawn gate on GeneralParticleHandler.SpawnParticle (Important boss telegraphs always pass 100%).
/// 2. Full property and field detection for Calamity Metaball.Particles plus an arena-wall-safe
///    pre-spawn gate on ScalArenaMetaball.SpawnParticle (4 border wall bars size &lt;= 2f never blocked).
///    Auto-skips CalamitasMetaball and DoGDistortionMetaball if pocket.bosseffects.calamity is active.
/// 3. Standalone 30 Hz half-rate MetaballManager.PrepareMetaballTargets plus empty-target guard and
///    LoopingTextureForeground zero-intensity guard (auto-yielded when MobilePerfSuite HotLoop/ModPackFixes
///    or UltraOptimizer already own those RenderTargets).
/// 4. BaseParticleSet.DrawSet and Update optimizer for Thanatos (~100 segments) and Ares worm smoke.
/// </summary>
internal sealed class CalamityCoreOptimizer
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class MetaballEntry
    {
        internal readonly object Instance;
        internal readonly Func<IList?> GetList;
        internal readonly Func<object, bool>? GetAnythingToDraw;
        internal readonly bool IsScalArena;

        internal MetaballEntry(object instance, Func<IList?> getList, Func<object, bool>? getAnythingToDraw, bool isScalArena)
        {
            Instance = instance;
            GetList = getList;
            GetAnythingToDraw = getAnythingToDraw;
            IsScalArena = isScalArena;
        }
    }

    private static CalamityCoreOptimizer? activeInstance;

    private readonly List<IDisposable> hooks = new();
    private readonly List<MetaballEntry> metaballEntries = new();

    private Assembly? boundAssembly;
    private bool bound;
    private bool metaballsDiscovered;
    private bool yieldPocketBossMetaballs;
    private bool yieldedToUO;

    // Compiled GeneralParticleHandler & Particle delegates (zero boxing)
    private Func<IList?>? getActiveParticles;
    private Func<IList?>? getParticlesToKill;
    private Func<object, bool>? getParticleImportant;
    private Func<object, Vector2>? getParticlePosition;
    private Func<object, int>? getParticleTime;
    private Action<object, int>? setParticleTime;
    private Func<object, int>? getParticleLifetime;
    private Func<object, bool>? getParticleSetLifetime;
    private bool particleSpawnHooked;

    // ScalArenaMetaball arena-wall-safe pre-spawn gate
    private Func<IList?>? getScalArenaParticles;
    private Func<object, float>? getScalParticleSize;
    private object? dummyScalParticle;
    private bool scalArenaHooked;

    // Standalone MetaballManager RT & LoopingTextureForeground guards (yielded to MobilePerfSuite/UO)
    private bool metaballPrepareHooked;
    private bool foregroundGuardHooked;
    private Func<object, float>? getForegroundIntensity;
    private Func<object, bool>? getForegroundShows;
    private ulong lastActiveMetaballMask;
    private int lastScreenW;
    private int lastScreenH;
    private uint mbFrameParity;

    // BaseParticleSet (Thanatos / Ares worm smoke drawer) compiled delegates
    private Type? thanatosSmokeSetType;
    private Func<object, IList?>? getSetParticles;
    private Func<object, int>? getSetSpawnRate;
    private Action<object, int>? setSetSpawnRate;
    private Func<object, int>? getSetLifetime;
    private bool wormSmokeHooked;

    // Live gate state updated on main thread
    private volatile bool gateActive;
    private int liveParticleBudget = 320;
    private int liveParticleKeepPercent = 100;
    private bool liveOffscreenCull = true;
    private float liveParticleMarginPx = 260f;
    private int liveMetaballCap = 400;
    private bool liveMetaballHalfRate = true;
    private bool liveWormSmokeOptimize = true;
    private int liveThermalState = AioThermalGovernor.StateCool;
    private bool liveBossActive;
    private bool liveUltraPreset;

    private int particleCredit;
    private int scalFireCredit;

    // Counters
    private int particlesBlocked;
    private int particlesTrimmed;
    private int metaballsBlocked;
    private int metaballsTrimmed;
    private int metaballHalfSkips;
    private int foregroundSkips;
    private int smokeDrawSkipped;
    private int smokeUpdateSkipped;
    private int smokeSpawnCapped;

    // Micro-profiler accumulators
    private long mbPrepareTicks;
    private int mbPrepareCalls;
    private long smokeDrawTicks;
    private int smokeDrawCalls;

    internal bool HasParticleHook => getActiveParticles is not null;
    internal bool HasParticleSpawnGate => particleSpawnHooked;
    internal bool HasScalArenaGate => scalArenaHooked;
    internal bool HasMetaballHalfRateHook => metaballPrepareHooked;
    internal bool HasForegroundGuardHook => foregroundGuardHooked;
    internal bool HasWormSmokeHook => wormSmokeHooked;
    internal bool YieldedToUO => yieldedToUO;
    internal int MetaballListCount => metaballEntries.Count;
    internal int HookCount => hooks.Count;

    internal int TotalParticlesBlocked => particlesBlocked;
    internal int TotalTrimmed => particlesTrimmed;
    internal int TotalMetaballsBlocked => metaballsBlocked;
    internal int TotalMetaballsTrimmed => metaballsTrimmed;
    internal int MetaballHalfSkips => metaballHalfSkips;
    internal int ForegroundSkips => foregroundSkips;
    internal int SmokeDrawSkipped => smokeDrawSkipped;
    internal int SmokeUpdateSkipped => smokeUpdateSkipped;
    internal int SmokeSpawnCapped => smokeSpawnCapped;

    internal void Bind(Assembly? calamityAsm, CalamityModuleConfig cfg, AioCompanion companion)
    {
        if (bound || calamityAsm is null)
            return;

        bound = true;
        boundAssembly = calamityAsm;
        liveMetaballHalfRate = cfg.MetaballHalfRate;
        liveWormSmokeOptimize = cfg.WormSmokeOptimize;
        yieldPocketBossMetaballs = companion.YieldPocketCalamityBossMetaballs;
        yieldedToUO = companion.YieldOverlappingToUO;
        activeInstance = this;

        if (yieldedToUO)
        {
            // Zero double-hooking when UltraOptimizer is simultaneously active.
            gateActive = false;
            return;
        }

        BindParticles(calamityAsm);
        BindMetaballs(calamityAsm);
        BindScalArenaGate(calamityAsm);

        if (cfg.MetaballHalfRate && !companion.YieldMetaballRtToCompanion)
            BindMetaballHalfRate(calamityAsm);

        if (!companion.YieldForegroundRtToCompanion)
            BindLoopingForegroundGuard(calamityAsm);

        if (cfg.WormSmokeOptimize)
            BindWormSmokeOptimizer(calamityAsm);

        gateActive = true;
    }

    internal void UpdateGateState(
        int effectiveParticleBudget,
        int particleKeepPercent,
        bool offscreenCull,
        float particleMarginPx,
        int metaballCap,
        bool metaballHalfRate,
        bool wormSmokeOptimize,
        int thermalState,
        bool bossActive,
        bool ultraPreset)
    {
        liveParticleBudget = effectiveParticleBudget;
        liveParticleKeepPercent = particleKeepPercent;
        liveOffscreenCull = offscreenCull;
        liveParticleMarginPx = particleMarginPx;
        liveMetaballCap = metaballCap;
        liveMetaballHalfRate = metaballHalfRate;
        liveWormSmokeOptimize = wormSmokeOptimize;
        liveThermalState = thermalState;
        liveBossActive = bossActive;
        liveUltraPreset = ultraPreset;
    }

    internal string ConsumeProfileSummary()
    {
        double tickToMs = 1000.0 / Stopwatch.Frequency;
        double mbMs = mbPrepareCalls > 0 ? (mbPrepareTicks * tickToMs) / mbPrepareCalls : 0.0;
        double smMs = smokeDrawCalls > 0 ? (smokeDrawTicks * tickToMs) / smokeDrawCalls : 0.0;

        mbPrepareTicks = 0;
        mbPrepareCalls = 0;
        smokeDrawTicks = 0;
        smokeDrawCalls = 0;

        return $"prof(mbPrep={mbMs:F2}ms, smDraw={smMs:F2}ms)";
    }

    private void BindParticles(Assembly asm)
    {
        try
        {
            Type? handlerType = asm.GetType("CalamityMod.Particles.GeneralParticleHandler", throwOnError: false);
            Type? particleType = asm.GetType("CalamityMod.Particles.Particle", throwOnError: false);
            if (handlerType is null || particleType is null)
                return;

            getActiveParticles = CompileStaticListGetter(handlerType, "activeParticles")
                ?? CompileStaticListGetter(handlerType, "particles");
            getParticlesToKill = CompileStaticListGetter(handlerType, "particlesToKill");

            getParticleImportant = CompileMemberGetter<bool>(particleType, "Important");
            getParticlePosition = CompileMemberGetter<Vector2>(particleType, "Position");
            getParticleTime = CompileMemberGetter<int>(particleType, "Time");
            setParticleTime = CompileFieldSetter<int>(particleType, "Time");
            getParticleLifetime = CompileMemberGetter<int>(particleType, "Lifetime");
            getParticleSetLifetime = CompileMemberGetter<bool>(particleType, "SetLifetime");

            HookGeneralParticleSpawn(handlerType, particleType);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] Calamity particle bind skipped: {ex.Message}");
            getActiveParticles = null;
            getParticlesToKill = null;
        }
    }

    private void HookGeneralParticleSpawn(Type handlerType, Type particleType)
    {
        MethodInfo[] methods = handlerType.GetMethods(AnyFlags);
        for (int i = 0; i < methods.Length; i++)
        {
            MethodInfo m = methods[i];
            if (!m.IsStatic || m.ReturnType != typeof(void) || m.Name != "SpawnParticle")
                continue;

            ParameterInfo[] ps = m.GetParameters();
            if (ps.Length == 0 || !particleType.IsAssignableFrom(ps[0].ParameterType))
                continue;

            try
            {
                if (ps.Length == 3 && ps[1].ParameterType == typeof(bool))
                {
                    Type p0 = ps[0].ParameterType;
                    Type p2 = ps[2].ParameterType;
                    MethodInfo closed = typeof(CalamityCoreOptimizer)
                        .GetMethod(nameof(OnSpawnParticle3), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(p0, p2);
                    Type origType = typeof(Action<,,>).MakeGenericType(p0, typeof(bool), p2);
                    Type hookType = typeof(Action<,,,>).MakeGenericType(origType, p0, typeof(bool), p2);
                    Delegate detour = Delegate.CreateDelegate(hookType, closed);
                    hooks.Add(RuntimeHookHelper.Create(m, detour));
                    particleSpawnHooked = true;
                }
                else if (ps.Length == 2 && ps[1].ParameterType == typeof(bool))
                {
                    Type p0 = ps[0].ParameterType;
                    MethodInfo closed = typeof(CalamityCoreOptimizer)
                        .GetMethod(nameof(OnSpawnParticle2), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(p0);
                    Type origType = typeof(Action<,>).MakeGenericType(p0, typeof(bool));
                    Type hookType = typeof(Action<,,>).MakeGenericType(origType, p0, typeof(bool));
                    Delegate detour = Delegate.CreateDelegate(hookType, closed);
                    hooks.Add(RuntimeHookHelper.Create(m, detour));
                    particleSpawnHooked = true;
                }
                else if (ps.Length == 1)
                {
                    Type p0 = ps[0].ParameterType;
                    MethodInfo closed = typeof(CalamityCoreOptimizer)
                        .GetMethod(nameof(OnSpawnParticle1), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(p0);
                    Type origType = typeof(Action<>).MakeGenericType(p0);
                    Type hookType = typeof(Action<,>).MakeGenericType(origType, p0);
                    Delegate detour = Delegate.CreateDelegate(hookType, closed);
                    hooks.Add(RuntimeHookHelper.Create(m, detour));
                    particleSpawnHooked = true;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[D8300-AIO:calamity] SpawnParticle({ps.Length}) hook skipped: {ex.Message}");
            }
        }
    }

    private static void OnSpawnParticle3<TParticle, TLayer>(
        Action<TParticle, bool, TLayer> orig,
        TParticle particle,
        bool pixelate,
        TLayer manualDrawLayerOverride)
        where TParticle : class
    {
        CalamityCoreOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldBlockParticle(particle))
            return;
        orig(particle, pixelate, manualDrawLayerOverride);
    }

    private static void OnSpawnParticle2<TParticle>(
        Action<TParticle, bool> orig,
        TParticle particle,
        bool pixelate)
        where TParticle : class
    {
        CalamityCoreOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldBlockParticle(particle))
            return;
        orig(particle, pixelate);
    }

    private static void OnSpawnParticle1<TParticle>(
        Action<TParticle> orig,
        TParticle particle)
        where TParticle : class
    {
        CalamityCoreOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldBlockParticle(particle))
            return;
        orig(particle);
    }

    internal bool ShouldBlockParticle(object? particle)
    {
        if (!gateActive || particle is null || Main.gameMenu || Main.dedServ)
            return false;

        if (IsImportant(particle))
            return false;

        IList? list = getActiveParticles?.Invoke();
        if (list is not null && list.Count >= liveParticleBudget)
        {
            particlesBlocked++;
            return true;
        }

        if (liveOffscreenCull && getParticlePosition is not null)
        {
            Vector2 pos = getParticlePosition(particle);
            float margin = liveParticleMarginPx;
            if (pos.X < Main.screenPosition.X - margin ||
                pos.X > Main.screenPosition.X + Main.screenWidth + margin ||
                pos.Y < Main.screenPosition.Y - margin ||
                pos.Y > Main.screenPosition.Y + Main.screenHeight + margin)
            {
                particlesBlocked++;
                return true;
            }
        }

        int keep = liveParticleKeepPercent;
        if (keep < 100)
        {
            particleCredit += keep;
            if (particleCredit < 100)
            {
                particlesBlocked++;
                return true;
            }
            particleCredit -= 100;
        }

        return false;
    }

    private void BindMetaballs(Assembly asm)
    {
        try
        {
            Type? mgrType = asm.GetType("CalamityMod.Graphics.Metaballs.MetaballManager", throwOnError: false);
            IList? metaballs = mgrType?.GetField("metaballs", AnyFlags)?.GetValue(null) as IList;
            if (metaballs is null || metaballs.Count == 0)
                return;

            metaballsDiscovered = true;
            var seenLists = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var seenTypes = new HashSet<Type>();

            for (int i = 0; i < metaballs.Count; i++)
            {
                object? instance = metaballs[i];
                if (instance is null)
                    continue;

                Type mbType = instance.GetType();
                if (!seenTypes.Add(mbType))
                    continue;

                if (yieldPocketBossMetaballs &&
                    (mbType.Name == "CalamitasMetaball" || mbType.Name == "DoGDistortionMetaball"))
                {
                    continue;
                }

                Func<IList?>? listGetter = FindMetaballListGetter(mbType, instance);
                if (listGetter is null)
                    continue;

                IList? currentList = listGetter();
                if (currentList is not null && !seenLists.Add(currentList))
                    continue;

                Func<object, bool>? anythingGetter = CompileMemberGetter<bool>(mbType, "AnythingToDraw");
                bool isScalArena = string.Equals(
                    mbType.FullName,
                    "CalamityMod.Graphics.Metaballs.ScalArenaMetaball",
                    StringComparison.Ordinal);

                if (isScalArena)
                {
                    getScalArenaParticles = listGetter;
                    Type? nestedParticle = mbType.GetNestedType("Particle", AnyFlags);
                    if (nestedParticle is not null)
                        getScalParticleSize = CompileMemberGetter<float>(nestedParticle, "Size");
                }

                metaballEntries.Add(new MetaballEntry(instance, listGetter, anythingGetter, isScalArena));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] Calamity metaball bind skipped: {ex.Message}");
        }
    }

    private static Func<IList?>? FindMetaballListGetter(Type mbType, object instance)
    {
        PropertyInfo? prop = mbType.GetProperty("Particles", AnyFlags);
        if (prop is not null && prop.CanRead && typeof(IList).IsAssignableFrom(prop.PropertyType))
            return CompilePropertyListGetter(prop, instance);

        FieldInfo? field = mbType.GetField("Particles", AnyFlags);
        if (field is not null && typeof(IList).IsAssignableFrom(field.FieldType))
            return CompileFieldListGetter(field, instance);

        PropertyInfo[] props = mbType.GetProperties(AnyFlags);
        for (int i = 0; i < props.Length; i++)
        {
            PropertyInfo p = props[i];
            if (!p.CanRead || p.GetIndexParameters().Length != 0)
                continue;
            if (!typeof(IList).IsAssignableFrom(p.PropertyType))
                continue;
            if (p.Name == "LayerTargets" || p.Name == "LayerColors")
                continue;
            return CompilePropertyListGetter(p, instance);
        }

        FieldInfo[] fields = mbType.GetFields(AnyFlags);
        for (int i = 0; i < fields.Length; i++)
        {
            FieldInfo f = fields[i];
            if (!typeof(IList).IsAssignableFrom(f.FieldType))
                continue;
            if (f.Name == "LayerTargets" || f.Name == "LayerColors" || f.Name.Contains("BackingField", StringComparison.Ordinal))
                continue;
            return CompileFieldListGetter(f, instance);
        }

        return null;
    }

    private void BindScalArenaGate(Assembly asm)
    {
        try
        {
            Type? scalType = asm.GetType("CalamityMod.Graphics.Metaballs.ScalArenaMetaball", throwOnError: false);
            if (scalType is null)
                return;

            if (getScalArenaParticles is null)
                getScalArenaParticles = CompileStaticListGetter(scalType, "Particles");

            MethodInfo? spawn = scalType.GetMethod(
                "SpawnParticle",
                AnyFlags,
                null,
                new[] { typeof(Vector2), typeof(Vector2), typeof(float) },
                null);
            if (spawn is null || !spawn.IsStatic)
                return;

            Type retType = spawn.ReturnType;
            if (retType == typeof(void) || retType.IsValueType)
                return;

            if (getScalParticleSize is null)
                getScalParticleSize = CompileMemberGetter<float>(retType, "Size");

            ConstructorInfo? ctor3 = retType.GetConstructor(
                AnyFlags, null, new[] { typeof(Vector2), typeof(Vector2), typeof(float) }, null);
            if (ctor3 is not null)
                dummyScalParticle = ctor3.Invoke(new object[] { default(Vector2), default(Vector2), 0f });
            else
                dummyScalParticle = Activator.CreateInstance(retType, nonPublic: true);

            if (dummyScalParticle is null)
                return;

            MethodInfo closed = typeof(CalamityCoreOptimizer)
                .GetMethod(nameof(OnScalArenaSpawn), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(retType);
            Type origType = typeof(Func<,,,>).MakeGenericType(typeof(Vector2), typeof(Vector2), typeof(float), retType);
            Type hookType = typeof(Func<,,,,>).MakeGenericType(origType, typeof(Vector2), typeof(Vector2), typeof(float), retType);
            Delegate detour = Delegate.CreateDelegate(hookType, closed);
            hooks.Add(RuntimeHookHelper.Create(spawn, detour));
            scalArenaHooked = true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] ScalArenaMetaball gate skipped: {ex.Message}");
            dummyScalParticle = null;
            scalArenaHooked = false;
        }
    }

    private static TParticle OnScalArenaSpawn<TParticle>(
        Func<Vector2, Vector2, float, TParticle> orig,
        Vector2 position,
        Vector2 velocity,
        float size)
        where TParticle : class
    {
        CalamityCoreOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldBlockScalArenaFire(position, size) && opt.dummyScalParticle is TParticle scratch)
            return scratch;

        return orig(position, velocity, size);
    }

    internal bool ShouldBlockScalArenaFire(Vector2 position, float size)
    {
        if (!gateActive || Main.gameMenu || Main.dedServ)
            return false;

        // SCal's 4 solid arena border wall bars spawn with size <= 2f; never block walls.
        if (size <= 2.01f)
            return false;

        if (liveMetaballCap <= 0)
        {
            metaballsBlocked++;
            return true;
        }

        float margin = liveParticleMarginPx + 64f;
        if (position.X < Main.screenPosition.X - margin ||
            position.X > Main.screenPosition.X + Main.screenWidth + margin ||
            position.Y < Main.screenPosition.Y - margin ||
            position.Y > Main.screenPosition.Y + Main.screenHeight + margin)
        {
            metaballsBlocked++;
            return true;
        }

        int effectiveCap = EffectiveMetaballCap(liveMetaballCap, liveThermalState);
        IList? list = getScalArenaParticles?.Invoke();
        if (list is not null && list.Count >= effectiveCap)
        {
            metaballsBlocked++;
            return true;
        }

        if (liveThermalState >= AioThermalGovernor.StateWarm)
        {
            int keep = liveThermalState == AioThermalGovernor.StateHot
                ? (liveUltraPreset ? 18 : 32)
                : (liveUltraPreset ? 40 : 60);
            scalFireCredit += keep;
            if (scalFireCredit < 100)
            {
                metaballsBlocked++;
                return true;
            }
            scalFireCredit -= 100;
        }

        return false;
    }

    private void BindMetaballHalfRate(Assembly asm)
    {
        try
        {
            Type? mgrType = asm.GetType("CalamityMod.Graphics.Metaballs.MetaballManager", throwOnError: false);
            if (mgrType is null)
                return;

            MethodInfo? prep = mgrType.GetMethod("PrepareMetaballTargets", AnyFlags);
            if (prep is null || prep.ReturnType != typeof(void))
                return;

            ParameterInfo[] ps = prep.GetParameters();
            if (prep.IsStatic)
            {
                if (ps.Length == 0)
                {
                    MethodInfo closed = typeof(CalamityCoreOptimizer)
                        .GetMethod(nameof(OnPrepareMetaballTargetsStatic0), BindingFlags.Static | BindingFlags.NonPublic)!;
                    hooks.Add(RuntimeHookHelper.Create(prep, Delegate.CreateDelegate(typeof(Action<Action>), closed)));
                    metaballPrepareHooked = true;
                }
                else if (ps.Length == 1)
                {
                    Type p0 = ps[0].ParameterType;
                    MethodInfo closed = typeof(CalamityCoreOptimizer)
                        .GetMethod(nameof(OnPrepareMetaballTargetsStatic1), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(p0);
                    Type origType = typeof(Action<>).MakeGenericType(p0);
                    Type hookType = typeof(Action<,>).MakeGenericType(origType, p0);
                    hooks.Add(RuntimeHookHelper.Create(prep, Delegate.CreateDelegate(hookType, closed)));
                    metaballPrepareHooked = true;
                }
            }
            else if (ps.Length == 0)
            {
                MethodInfo closed = typeof(CalamityCoreOptimizer)
                    .GetMethod(nameof(OnPrepareMetaballTargetsInstance0), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(mgrType);
                Type origType = typeof(Action<>).MakeGenericType(mgrType);
                Type hookType = typeof(Action<,>).MakeGenericType(origType, mgrType);
                hooks.Add(RuntimeHookHelper.Create(prep, Delegate.CreateDelegate(hookType, closed)));
                metaballPrepareHooked = true;
            }
            else if (ps.Length == 1)
            {
                Type p0 = ps[0].ParameterType;
                MethodInfo closed = typeof(CalamityCoreOptimizer)
                    .GetMethod(nameof(OnPrepareMetaballTargetsInstance1), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(mgrType, p0);
                Type origType = typeof(Action<,>).MakeGenericType(mgrType, p0);
                Type hookType = typeof(Action<,,>).MakeGenericType(origType, mgrType, p0);
                hooks.Add(RuntimeHookHelper.Create(prep, Delegate.CreateDelegate(hookType, closed)));
                metaballPrepareHooked = true;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] PrepareMetaballTargets hook skipped: {ex.Message}");
            metaballPrepareHooked = false;
        }
    }

    private static void OnPrepareMetaballTargetsStatic0(Action orig)
    {
        CalamityCoreOptimizer? opt = activeInstance;
        if (opt is null || !opt.ShouldSkipMetaballPrepare())
        {
            long t0 = Stopwatch.GetTimestamp();
            orig();
            if (opt is not null)
            {
                opt.mbPrepareTicks += Stopwatch.GetTimestamp() - t0;
                opt.mbPrepareCalls++;
            }
        }
    }

    private static void OnPrepareMetaballTargetsStatic1<TArg>(Action<TArg> orig, TArg arg)
    {
        CalamityCoreOptimizer? opt = activeInstance;
        if (opt is null || !opt.ShouldSkipMetaballPrepare())
        {
            long t0 = Stopwatch.GetTimestamp();
            orig(arg);
            if (opt is not null)
            {
                opt.mbPrepareTicks += Stopwatch.GetTimestamp() - t0;
                opt.mbPrepareCalls++;
            }
        }
    }

    private static void OnPrepareMetaballTargetsInstance0<TMgr>(Action<TMgr> orig, TMgr mgr) where TMgr : class
    {
        CalamityCoreOptimizer? opt = activeInstance;
        if (opt is null || !opt.ShouldSkipMetaballPrepare())
        {
            long t0 = Stopwatch.GetTimestamp();
            orig(mgr);
            if (opt is not null)
            {
                opt.mbPrepareTicks += Stopwatch.GetTimestamp() - t0;
                opt.mbPrepareCalls++;
            }
        }
    }

    private static void OnPrepareMetaballTargetsInstance1<TMgr, TArg>(Action<TMgr, TArg> orig, TMgr mgr, TArg arg) where TMgr : class
    {
        CalamityCoreOptimizer? opt = activeInstance;
        if (opt is null || !opt.ShouldSkipMetaballPrepare())
        {
            long t0 = Stopwatch.GetTimestamp();
            orig(mgr, arg);
            if (opt is not null)
            {
                opt.mbPrepareTicks += Stopwatch.GetTimestamp() - t0;
                opt.mbPrepareCalls++;
            }
        }
    }

    internal bool ShouldSkipMetaballPrepare()
    {
        if (!gateActive || !liveMetaballHalfRate || Main.gameMenu || Main.dedServ)
            return false;

        if (!metaballsDiscovered && boundAssembly is not null)
            BindMetaballs(boundAssembly);

        ulong activeMask = ComputeActiveMetaballMask();
        if (activeMask == 0UL)
        {
            // Empty-target lossless skip when all discovered metaball pools are idle.
            if (metaballsDiscovered && metaballEntries.Count > 0 && lastActiveMetaballMask == 0UL)
            {
                metaballHalfSkips++;
                return true;
            }
            lastActiveMetaballMask = 0UL;
            return false;
        }

        if (activeMask != lastActiveMetaballMask ||
            lastScreenW != Main.screenWidth ||
            lastScreenH != Main.screenHeight)
        {
            lastActiveMetaballMask = activeMask;
            lastScreenW = Main.screenWidth;
            lastScreenH = Main.screenHeight;
            mbFrameParity = 0U;
            return false;
        }

        if (liveThermalState >= AioThermalGovernor.StateWarm || liveBossActive)
        {
            mbFrameParity++;
            if ((mbFrameParity & 1U) == 1U)
            {
                metaballHalfSkips++;
                return true;
            }
        }

        return false;
    }

    private void BindLoopingForegroundGuard(Assembly asm)
    {
        try
        {
            Type? fgType = asm.GetType("CalamityMod.ForegroundDrawing.LoopingTextures.LoopingTextureForeground", throwOnError: false);
            if (fgType is null)
                return;

            const BindingFlags instFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Func<object, float>? intGetter = CompileMemberGetter<float>(fgType, "Intensity");
            MethodInfo? showsMethod = fgType.GetMethod("DoesThisShow", instFlags, null, Type.EmptyTypes, null);
            MethodInfo? postDraw = fgType.GetMethod("PostDrawTiles", instFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);

            if (intGetter is null || showsMethod is null || showsMethod.IsAbstract || showsMethod.ReturnType != typeof(bool) ||
                postDraw is null || postDraw.IsAbstract || postDraw.ReturnType != typeof(void))
            {
                return;
            }

            ParameterExpression fgParam = Expression.Parameter(typeof(object), "fg");
            getForegroundIntensity = intGetter;
            getForegroundShows = Expression.Lambda<Func<object, bool>>(
                Expression.Call(Expression.Convert(fgParam, fgType), showsMethod), fgParam).Compile();

            MethodInfo closed = typeof(CalamityCoreOptimizer)
                .GetMethod(nameof(OnLoopingForegroundPostDraw), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(fgType);
            Type origType = typeof(Action<>).MakeGenericType(fgType);
            Type hookType = typeof(Action<,>).MakeGenericType(origType, fgType);
            hooks.Add(RuntimeHookHelper.Create(postDraw, Delegate.CreateDelegate(hookType, closed)));
            foregroundGuardHooked = true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] LoopingTextureForeground guard skipped: {ex.Message}");
            getForegroundIntensity = null;
            getForegroundShows = null;
        }
    }

    private static void OnLoopingForegroundPostDraw<TFg>(Action<TFg> orig, TFg self) where TFg : class
    {
        CalamityCoreOptimizer? opt = activeInstance;
        if (opt is not null && opt.gateActive && self is not null &&
            opt.getForegroundIntensity is not null && opt.getForegroundShows is not null)
        {
            try
            {
                if (opt.getForegroundIntensity(self) <= 0.001f && !opt.getForegroundShows(self))
                {
                    opt.foregroundSkips++;
                    return;
                }
            }
            catch
            {
                opt.getForegroundIntensity = null;
                opt.getForegroundShows = null;
            }
        }

        orig(self!);
    }

    private ulong ComputeActiveMetaballMask()
    {
        ulong mask = 0UL;
        int count = metaballEntries.Count;
        for (int i = 0; i < count; i++)
        {
            MetaballEntry entry = metaballEntries[i];
            bool active;
            if (entry.GetAnythingToDraw is not null)
            {
                active = entry.GetAnythingToDraw(entry.Instance);
            }
            else
            {
                IList? list = entry.GetList();
                active = list is not null && list.Count > 0;
            }

            if (active)
                mask |= 1UL << (i < 63 ? i : 63);
        }
        return mask;
    }

    private void BindWormSmokeOptimizer(Assembly asm)
    {
        try
        {
            Type? baseSetType = asm.GetType("CalamityMod.Particles.BaseParticleSet", throwOnError: false);
            if (baseSetType is null)
                return;

            thanatosSmokeSetType = asm.GetType("CalamityMod.Particles.ThanatosSmokeParticleSet", throwOnError: false);

            getSetParticles = CompileInstanceListGetter(baseSetType, "Particles");
            getSetSpawnRate = CompileMemberGetter<int>(baseSetType, "ParticleSpawnRate");
            setSetSpawnRate = CompileFieldSetter<int>(baseSetType, "ParticleSpawnRate");
            getSetLifetime = CompileMemberGetter<int>(baseSetType, "SetLifetime");

            MethodInfo? drawSet = baseSetType.GetMethod("DrawSet", AnyFlags, null, new[] { typeof(Vector2) }, null);
            if (drawSet is not null && !drawSet.IsStatic && drawSet.ReturnType == typeof(void))
            {
                MethodInfo closed = typeof(CalamityCoreOptimizer)
                    .GetMethod(nameof(OnBaseParticleSetDrawSet), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(baseSetType);
                Type origType = typeof(Action<,>).MakeGenericType(baseSetType, typeof(Vector2));
                Type hookType = typeof(Action<,,>).MakeGenericType(origType, baseSetType, typeof(Vector2));
                hooks.Add(RuntimeHookHelper.Create(drawSet, Delegate.CreateDelegate(hookType, closed)));
                wormSmokeHooked = true;
            }

            MethodInfo? update = baseSetType.GetMethod("Update", AnyFlags, null, Type.EmptyTypes, null);
            if (update is not null && !update.IsStatic && update.ReturnType == typeof(void))
            {
                MethodInfo closed = typeof(CalamityCoreOptimizer)
                    .GetMethod(nameof(OnBaseParticleSetUpdate), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(baseSetType);
                Type origType = typeof(Action<>).MakeGenericType(baseSetType);
                Type hookType = typeof(Action<,>).MakeGenericType(origType, baseSetType);
                hooks.Add(RuntimeHookHelper.Create(update, Delegate.CreateDelegate(hookType, closed)));
                wormSmokeHooked = true;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] BaseParticleSet optimizer skipped: {ex.Message}");
        }
    }

    private static void OnBaseParticleSetDrawSet<TSet>(Action<TSet, Vector2> orig, TSet set, Vector2 basePosition)
        where TSet : class
    {
        CalamityCoreOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldSkipBaseParticleSetDraw(set, basePosition))
            return;

        long t0 = Stopwatch.GetTimestamp();
        orig(set, basePosition);
        if (opt is not null)
        {
            opt.smokeDrawTicks += Stopwatch.GetTimestamp() - t0;
            opt.smokeDrawCalls++;
        }
    }

    internal bool ShouldSkipBaseParticleSetDraw(object? set, Vector2 basePosition)
    {
        if (!gateActive || !liveWormSmokeOptimize || set is null || Main.gameMenu || Main.dedServ)
            return false;

        IList? list = getSetParticles?.Invoke(set);
        if (list is not null && list.Count == 0)
        {
            smokeDrawSkipped++;
            return true;
        }

        float margin = liveParticleMarginPx + 140f;
        if (basePosition.X < Main.screenPosition.X - margin ||
            basePosition.X > Main.screenPosition.X + Main.screenWidth + margin ||
            basePosition.Y < Main.screenPosition.Y - margin ||
            basePosition.Y > Main.screenPosition.Y + Main.screenHeight + margin)
        {
            smokeDrawSkipped++;
            return true;
        }

        return false;
    }

    private static void OnBaseParticleSetUpdate<TSet>(Action<TSet> orig, TSet set)
        where TSet : class
    {
        if (set is null)
            return;

        CalamityCoreOptimizer? opt = activeInstance;
        if (opt is null || !opt.gateActive || !opt.liveWormSmokeOptimize || Main.gameMenu || Main.dedServ)
        {
            orig(set);
            return;
        }

        IList? list = opt.getSetParticles?.Invoke(set);
        int rate = opt.getSetSpawnRate is not null ? opt.getSetSpawnRate(set) : 0;

        if (list is not null && list.Count == 0 && rate > 10000)
        {
            opt.smokeUpdateSkipped++;
            return;
        }

        bool isAmbientWormSmoke =
            (opt.thanatosSmokeSetType is not null && set.GetType() == opt.thanatosSmokeSetType) ||
            (opt.getSetLifetime is not null && opt.getSetLifetime(set) < 0);

        if (isAmbientWormSmoke && list is not null)
        {
            int cap = opt.EffectiveWormSmokeCap();
            if (list.Count >= cap && opt.setSetSpawnRate is not null && rate < 9999999)
            {
                opt.setSetSpawnRate(set, 9999999);
                try
                {
                    orig(set);
                }
                finally
                {
                    opt.setSetSpawnRate(set, rate);
                }

                while (list.Count > cap)
                    list.RemoveAt(0);

                opt.smokeSpawnCapped++;
                return;
            }
        }

        orig(set);
    }

    private int EffectiveWormSmokeCap()
    {
        return liveThermalState switch
        {
            AioThermalGovernor.StateHot => liveUltraPreset ? 1 : 2,
            AioThermalGovernor.StateWarm => liveUltraPreset ? 2 : 4,
            _ => liveUltraPreset ? 4 : 6,
        };
    }

    internal void EnforceBudgets(
        int particleBudget,
        bool offscreenCull,
        float cullMarginPx,
        int metaballCap,
        int thermalState)
    {
        if (yieldedToUO || !gateActive)
            return;

        if (!metaballsDiscovered && boundAssembly is not null)
            BindMetaballs(boundAssembly);

        IList? active = getActiveParticles?.Invoke();
        if (active is not null && active.Count > 0)
        {
            if (!particleSpawnHooked || active.Count > particleBudget)
                TrimParticles(active, particleBudget, offscreenCull, cullMarginPx, thermalState);
        }

        if (metaballEntries.Count > 0 && metaballCap >= 0)
            TrimMetaballs(metaballCap, thermalState);
    }

    private void TrimParticles(IList list, int budget, bool offscreenCull, float margin, int thermalState)
    {
        int count = list.Count;
        if (count <= 0)
            return;

        if (count <= budget && (!offscreenCull || count < 48) && thermalState == AioThermalGovernor.StateCool)
            return;

        IList? killList = getParticlesToKill?.Invoke();
        bool canExpire = getParticleTime is not null && setParticleTime is not null && getParticleLifetime is not null;
        bool canKillList = killList is not null;

        float left = Main.screenPosition.X - margin;
        float right = Main.screenPosition.X + Main.screenWidth + margin;
        float top = Main.screenPosition.Y - margin;
        float bottom = Main.screenPosition.Y + Main.screenHeight + margin;

        int excess = count - budget;
        int aliveBudget = count;

        if (offscreenCull && getParticlePosition is not null)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                object? p = list[i];
                if (p is null || IsImportant(p) || IsAlreadyExpiring(p))
                    continue;

                Vector2 pos = getParticlePosition(p);
                if (pos.X < left || pos.X > right || pos.Y < top || pos.Y > bottom)
                {
                    if (ExpireParticle(list, killList, i, p, canExpire, canKillList))
                    {
                        aliveBudget--;
                        excess--;
                        particlesTrimmed++;
                    }
                }
            }
        }

        if (excess <= 0 || aliveBudget <= budget)
            return;

        int currentCount = list.Count;
        for (int i = 0; i < currentCount && excess > 0; i++)
        {
            object? p = list[i];
            if (p is null || IsImportant(p) || IsAlreadyExpiring(p))
                continue;

            if (ExpireParticle(list, killList, i, p, canExpire, canKillList))
            {
                excess--;
                particlesTrimmed++;
                if (!canExpire && !canKillList)
                {
                    i--;
                    currentCount--;
                }
            }
        }
    }

    private bool ExpireParticle(IList list, IList? killList, int index, object particle, bool canExpire, bool canKillList)
    {
        if (canExpire)
        {
            bool hasLifetime = getParticleSetLifetime is null || getParticleSetLifetime(particle);
            if (hasLifetime)
            {
                int lifetime = getParticleLifetime!(particle);
                if (lifetime <= 0) lifetime = 1;
                setParticleTime!(particle, lifetime);
                if (canKillList)
                    killList!.Add(particle);
                return true;
            }
        }

        if (canKillList)
        {
            killList!.Add(particle);
            return true;
        }

        if (index >= 0 && index < list.Count)
        {
            list.RemoveAt(index);
            return true;
        }

        return false;
    }

    private bool IsImportant(object particle)
        => getParticleImportant is not null && getParticleImportant(particle);

    private bool IsAlreadyExpiring(object particle)
    {
        if (getParticleTime is null || getParticleLifetime is null)
            return false;
        int lifetime = getParticleLifetime(particle);
        return lifetime > 0 && getParticleTime(particle) >= lifetime;
    }

    private static int EffectiveMetaballCap(int cap, int thermalState) => thermalState switch
    {
        AioThermalGovernor.StateHot => cap / 3,
        AioThermalGovernor.StateWarm => (cap * 2) / 3,
        _ => cap,
    };

    private void TrimMetaballs(int cap, int thermalState)
    {
        int effectiveCap = EffectiveMetaballCap(cap, thermalState);

        for (int i = 0; i < metaballEntries.Count; i++)
        {
            MetaballEntry entry = metaballEntries[i];
            IList? list = entry.GetList();
            if (list is null)
                continue;

            int count = list.Count;
            if (entry.IsScalArena)
            {
                int threshold = scalArenaHooked ? effectiveCap + 16 : effectiveCap;
                if (count <= threshold || getScalParticleSize is null)
                    continue;

                int toRemove = count - effectiveCap;
                for (int j = count - 1; j >= 0 && toRemove > 0; j--)
                {
                    object? item = list[j];
                    if (item is not null && getScalParticleSize(item) > 2.01f)
                    {
                        list.RemoveAt(j);
                        metaballsTrimmed++;
                        toRemove--;
                    }
                }
                continue;
            }

            if (count <= effectiveCap)
                continue;

            if (effectiveCap <= 0)
            {
                metaballsTrimmed += count;
                list.Clear();
                continue;
            }

            for (int j = count - 1; j >= effectiveCap; j--)
            {
                list.RemoveAt(j);
                metaballsTrimmed++;
            }
        }
    }

    private static Func<IList?>? CompileStaticListGetter(Type owner, string memberName)
    {
        FieldInfo? field = owner.GetField(memberName, AnyFlags);
        if (field is not null && field.IsStatic && typeof(IList).IsAssignableFrom(field.FieldType))
        {
            Expression read = Expression.TypeAs(Expression.Field(null, field), typeof(IList));
            return Expression.Lambda<Func<IList?>>(read).Compile();
        }

        PropertyInfo? prop = owner.GetProperty(memberName, AnyFlags);
        if (prop is not null && prop.CanRead && prop.GetMethod is not null && prop.GetMethod.IsStatic &&
            typeof(IList).IsAssignableFrom(prop.PropertyType))
        {
            Expression read = Expression.TypeAs(Expression.Property(null, prop), typeof(IList));
            return Expression.Lambda<Func<IList?>>(read).Compile();
        }

        return null;
    }

    private static Func<IList?> CompilePropertyListGetter(PropertyInfo prop, object instance)
    {
        bool isStatic = prop.GetMethod is not null && prop.GetMethod.IsStatic;
        Expression access = isStatic ? Expression.Property(null, prop) : Expression.Property(Expression.Constant(instance), prop);
        return Expression.Lambda<Func<IList?>>(Expression.TypeAs(access, typeof(IList))).Compile();
    }

    private static Func<IList?> CompileFieldListGetter(FieldInfo field, object instance)
    {
        Expression access = field.IsStatic
            ? Expression.Field(null, field)
            : Expression.Field(Expression.Constant(instance), field);
        return Expression.Lambda<Func<IList?>>(Expression.TypeAs(access, typeof(IList))).Compile();
    }

    private static Func<object, IList?>? CompileInstanceListGetter(Type owner, string memberName)
    {
        FieldInfo? field = owner.GetField(memberName, AnyFlags);
        if (field is not null && !field.IsStatic && typeof(IList).IsAssignableFrom(field.FieldType))
        {
            ParameterExpression p = Expression.Parameter(typeof(object), "o");
            Expression access = Expression.Field(Expression.Convert(p, owner), field);
            return Expression.Lambda<Func<object, IList?>>(Expression.TypeAs(access, typeof(IList)), p).Compile();
        }

        PropertyInfo? prop = owner.GetProperty(memberName, AnyFlags);
        if (prop is not null && prop.CanRead && prop.GetMethod is not null && !prop.GetMethod.IsStatic &&
            typeof(IList).IsAssignableFrom(prop.PropertyType))
        {
            ParameterExpression p = Expression.Parameter(typeof(object), "o");
            Expression access = Expression.Property(Expression.Convert(p, owner), prop);
            return Expression.Lambda<Func<object, IList?>>(Expression.TypeAs(access, typeof(IList)), p).Compile();
        }

        return null;
    }

    private static Func<object, T>? CompileMemberGetter<T>(Type owner, string memberName)
    {
        FieldInfo? field = owner.GetField(memberName, AnyFlags);
        if (field is not null && !field.IsStatic && field.FieldType == typeof(T))
        {
            ParameterExpression p = Expression.Parameter(typeof(object), "o");
            Expression access = Expression.Field(Expression.Convert(p, owner), field);
            return Expression.Lambda<Func<object, T>>(access, p).Compile();
        }

        PropertyInfo? prop = owner.GetProperty(memberName, AnyFlags);
        if (prop is not null && prop.CanRead && prop.GetMethod is not null && !prop.GetMethod.IsStatic &&
            prop.PropertyType == typeof(T))
        {
            ParameterExpression p = Expression.Parameter(typeof(object), "o");
            Expression access = Expression.Property(Expression.Convert(p, owner), prop);
            return Expression.Lambda<Func<object, T>>(access, p).Compile();
        }

        return null;
    }

    private static Action<object, T>? CompileFieldSetter<T>(Type owner, string fieldName)
    {
        FieldInfo? field = owner.GetField(fieldName, AnyFlags);
        if (field is null || field.IsStatic || field.IsInitOnly || field.FieldType != typeof(T))
            return null;

        ParameterExpression obj = Expression.Parameter(typeof(object), "o");
        ParameterExpression val = Expression.Parameter(typeof(T), "v");
        Expression assign = Expression.Assign(Expression.Field(Expression.Convert(obj, owner), field), val);
        return Expression.Lambda<Action<object, T>>(assign, obj, val).Compile();
    }

    internal void Reset()
    {
        gateActive = false;
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        for (int i = 0; i < hooks.Count; i++)
        {
            try { hooks[i].Dispose(); }
            catch (Exception ex) { Console.WriteLine($"[D8300-AIO:calamity] CalamityCore hook dispose warning: {ex.Message}"); }
        }
        hooks.Clear();

        metaballEntries.Clear();
        boundAssembly = null;
        bound = false;
        metaballsDiscovered = false;
        yieldedToUO = false;

        getActiveParticles = null;
        getParticlesToKill = null;
        getParticleImportant = null;
        getParticlePosition = null;
        getParticleTime = null;
        setParticleTime = null;
        getParticleLifetime = null;
        getParticleSetLifetime = null;
        particleSpawnHooked = false;

        getScalArenaParticles = null;
        getScalParticleSize = null;
        dummyScalParticle = null;
        scalArenaHooked = false;

        metaballPrepareHooked = false;
        foregroundGuardHooked = false;
        getForegroundIntensity = null;
        getForegroundShows = null;
        lastActiveMetaballMask = 0UL;
        lastScreenW = 0;
        lastScreenH = 0;
        mbFrameParity = 0U;

        thanatosSmokeSetType = null;
        getSetParticles = null;
        getSetSpawnRate = null;
        setSetSpawnRate = null;
        getSetLifetime = null;
        wormSmokeHooked = false;
    }
}
