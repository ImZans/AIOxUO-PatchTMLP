#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.Graphics.Renderers;
using Terraria.ModLoader;

using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Fargo;

/// <summary>
/// Eliminates Fargo's Souls v2.0 particle and metaball idle RT storms and memory leaks:
/// 1. GlobalParticleSystem: lossless empty-layer skip, Regular particle direct-draw bypass
///    (eliminates up to 9 full-screen RTs / ~65 MB VRAM), pre-spawn budget/off-screen gate,
///    and 26-pool IPooledParticle.RestInPool() leak fix.
/// 2. ManualParticleHandlers (BlendingSmokeParticleHandler, SandParticleRenderer,
///    ScreamParticleRenderer): lossless empty-layer skip (eliminates 22 idle RT switches,
///    11 idle full-screen blits, and 22 idle SpriteBatch flushes every single frame).
/// 3. MetaballSystem: lossless empty-layer skip (fixes MutantEyeMetaball ShouldRender => true
///    idle bug), PlanteraMetaballParticle.Draw per-particle SpriteBatch flush fix, and
///    unified particle caps across all 8 Fargo Metaball pools.
/// </summary>
internal sealed class FargoParticleAndMetaballOptimizer
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void ManualDrawOrig<THandler, TLayer, TSettings>(THandler self, SpriteBatch spriteBatch, TLayer layer, ref TSettings settings);
    private delegate void ManualDrawHook<THandler, TLayer, TSettings>(ManualDrawOrig<THandler, TLayer, TSettings> orig, THandler self, SpriteBatch spriteBatch, TLayer layer, ref TSettings settings);

    private static FargoParticleAndMetaballOptimizer? active;

    private readonly List<IDisposable> hooks = new();
    private FargoPerfConfig cfg = null!;
    private FargoThermalGovernor gov = null!;
    private FargoMicroProfiler prof = null!;

    internal int HooksAttempted { get; private set; }
    internal int HooksInstalled { get; private set; }
    internal int MetaballCapHooks { get; private set; }
    internal List<string> MissedHooks { get; } = new();

    // GlobalParticleSystem reflection handles
    private FieldInfo? regularRenderersField;
    private FieldInfo? pixelatedRenderersField;
    private FieldInfo? totalActiveCountField;
    private Type? baseParticleType;
    private Type? screamParticleType;
    private Func<object, Vector2>? baseParticlePosGetter;
    private bool regularTargetsDirty = true;
    private bool pixelatedTargetsDirty = true;
    private int prtSpawnSeq;

    // ManualParticleHandler reflection handles
    private readonly Dictionary<Type, FieldInfo> manualDictFields = new();

    // MetaballSystem reflection handles
    private FieldInfo? metaballsListField;
    private PropertyInfo? mbShouldRenderProp;
    private PropertyInfo? mbDrawLayersProp;
    private FieldInfo? mbFillCallsField;
    private FieldInfo? mbEdgeCallsField;
    private readonly Dictionary<Type, PropertyInfo> metaballParticleListProps = new();

    // PlanteraMetaballParticle direct enqueue (no SpriteBatch Begin/End per particle!)
    private bool planteraDirectReady;
    private Action<object>? planteraDirectEnqueue;

    private static readonly HashSet<string> DecorativeMetaballNames = new(StringComparer.Ordinal)
    {
        "PlanteraMetaball",
        "PlanteraMetaballPink",
        "GolemFlameMetaball",
        "CoffinMetaball",
        "SkeletronMetaball",
        "SpiritMetaball",
    };

    internal void Initialize(Assembly? fargoAsm, FargoPerfConfig config, FargoThermalGovernor governor, FargoMicroProfiler profiler)
    {
        cfg = config;
        gov = governor;
        prof = profiler;
        active = this;

        if (fargoAsm is null)
            return;

        InstallGlobalParticleHooks(fargoAsm);
        InstallManualParticleHandlerHooks(fargoAsm);
        InstallMetaballHooks(fargoAsm);
        InstallPlanteraFlushFix(fargoAsm);
    }

    internal void ResetWorldState()
    {
        regularTargetsDirty = true;
        pixelatedTargetsDirty = true;
        prtSpawnSeq = 0;
    }

    internal void Dispose()
    {
        active = null;
        for (int i = hooks.Count - 1; i >= 0; i--)
        {
            try { hooks[i].Dispose(); } catch { }
        }
        hooks.Clear();
    }

    // ==================== 1. GLOBAL PARTICLE SYSTEM ====================

    private void InstallGlobalParticleHooks(Assembly fargoAsm)
    {
        Type? gpsType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Particles.ParticleCore.GlobalParticleSystem", false);
        if (gpsType is null)
            return;

        regularRenderersField = gpsType.GetField("RegularParticleRenderersByLayer", AnyFlags);
        pixelatedRenderersField = gpsType.GetField("PixelatedParticleRenderersByLayer", AnyFlags);
        totalActiveCountField = gpsType.GetField("totalActiveParticleCount", AnyFlags);

        baseParticleType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Particles.ParticleCore.BaseParticle", false);
        screamParticleType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Particles.ScreamParticle", false);
        if (baseParticleType is not null)
        {
            FieldInfo? posField = baseParticleType.GetField("Position", AnyFlags);
            if (posField is not null && posField.FieldType == typeof(Vector2))
                baseParticlePosGetter = CompileFieldGetter<Vector2>(baseParticleType, posField);
        }

        // Hook AddParticleToSystem(IParticle, DrawLayer, bool[, bool]) — Fargo v2.0.0.17+ 4-arg + legacy 3-arg fallback
        HooksAttempted++;
        try
        {
            MethodInfo? addMethod4 = null;
            MethodInfo? addMethod3 = null;
            MethodInfo[] gpsMethods = gpsType.GetMethods(AnyFlags);
            for (int i = 0; i < gpsMethods.Length; i++)
            {
                MethodInfo m = gpsMethods[i];
                if (!m.IsStatic || m.Name != "AddParticleToSystem" || m.ReturnType != typeof(void))
                    continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 4 && ps[2].ParameterType == typeof(bool) && ps[3].ParameterType == typeof(bool))
                {
                    addMethod4 = m;
                    break;
                }
                if (ps.Length == 3 && ps[2].ParameterType == typeof(bool))
                    addMethod3 = m;
            }

            if (addMethod4 is not null)
            {
                ParameterInfo[] ps = addMethod4.GetParameters();
                Type p0 = ps[0].ParameterType;
                Type p1 = ps[1].ParameterType;
                MethodInfo closed = typeof(FargoParticleAndMetaballOptimizer)
                    .GetMethod(nameof(OnAddParticleToSystem4), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(p0, p1);
                Type origType = typeof(Action<,,,>).MakeGenericType(p0, p1, typeof(bool), typeof(bool));
                Type hookType = typeof(Action<,,,,>).MakeGenericType(origType, p0, p1, typeof(bool), typeof(bool));
                hooks.Add(RuntimeHookHelper.Create(addMethod4, Delegate.CreateDelegate(hookType, closed)));
                HooksInstalled++;
            }
            else if (addMethod3 is not null)
            {
                ParameterInfo[] ps = addMethod3.GetParameters();
                Type p0 = ps[0].ParameterType;
                Type p1 = ps[1].ParameterType;
                MethodInfo closed = typeof(FargoParticleAndMetaballOptimizer)
                    .GetMethod(nameof(OnAddParticleToSystem), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(p0, p1);
                Type origType = typeof(Action<,,>).MakeGenericType(p0, p1, typeof(bool));
                Type hookType = typeof(Action<,,,>).MakeGenericType(origType, p0, p1, typeof(bool));
                hooks.Add(RuntimeHookHelper.Create(addMethod3, Delegate.CreateDelegate(hookType, closed)));
                HooksInstalled++;
            }
            else
            {
                MissedHooks.Add("GlobalParticleSystem.AddParticleToSystem");
            }
        }
        catch (Exception ex)
        {
            MissedHooks.Add($"GlobalParticleSystem.Add({ex.GetType().Name})");
        }

        // Hook DrawParticlesToTargets(SpriteBatch, bool)
        HooksAttempted++;
        try
        {
            MethodInfo? drawToTargets = gpsType.GetMethod("DrawParticlesToTargets", AnyFlags, null, new[] { typeof(SpriteBatch), typeof(bool) }, null);
            if (drawToTargets is not null && drawToTargets.IsStatic)
            {
                Delegate detour = (Action<Action<SpriteBatch, bool>, SpriteBatch, bool>)OnDrawParticlesToTargets;
                hooks.Add(RuntimeHookHelper.Create(drawToTargets, detour));
                HooksInstalled++;
            }
            else
            {
                MissedHooks.Add("GlobalParticleSystem.DrawParticlesToTargets");
            }
        }
        catch (Exception ex)
        {
            MissedHooks.Add($"GlobalParticleSystem.DrawToTargets({ex.GetType().Name})");
        }

        // Hook DrawTargetAtLayer(DrawLayer, SpriteBatch, bool)
        HooksAttempted++;
        try
        {
            MethodInfo? drawAtLayer = gpsType.GetMethod("DrawTargetAtLayer", AnyFlags);
            if (drawAtLayer is not null && drawAtLayer.IsStatic)
            {
                ParameterInfo[] ps = drawAtLayer.GetParameters();
                if (ps.Length == 3 && ps[1].ParameterType == typeof(SpriteBatch) && ps[2].ParameterType == typeof(bool))
                {
                    Type layerType = ps[0].ParameterType;
                    MethodInfo closed = typeof(FargoParticleAndMetaballOptimizer)
                        .GetMethod(nameof(OnDrawTargetAtLayer), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(layerType);
                    Type origType = typeof(Action<,,>).MakeGenericType(layerType, typeof(SpriteBatch), typeof(bool));
                    Type hookType = typeof(Action<,,,>).MakeGenericType(origType, layerType, typeof(SpriteBatch), typeof(bool));
                    Delegate detour = Delegate.CreateDelegate(hookType, closed);
                    hooks.Add(RuntimeHookHelper.Create(drawAtLayer, detour));
                    HooksInstalled++;
                }
                else
                {
                    MissedHooks.Add("GlobalParticleSystem.DrawTargetAtLayer(sig)");
                }
            }
            else
            {
                MissedHooks.Add("GlobalParticleSystem.DrawTargetAtLayer");
            }
        }
        catch (Exception ex)
        {
            MissedHooks.Add($"GlobalParticleSystem.DrawAtLayer({ex.GetType().Name})");
        }
    }

    // ==================== 2. MANUAL PARTICLE HANDLERS (22 IDLE RT/FLUSH KILLER) ====================

    private void InstallManualParticleHandlerHooks(Assembly fargoAsm)
    {
        HookManualHandlerDraw(fargoAsm, "FargowiltasSouls.Common.Graphics.Particles.ParticleTypes.BlendingSmokeParticleHandler", "BlendingSmokeParticleHandler.DrawParticles");
        HookManualHandlerDraw(fargoAsm, "FargowiltasSouls.Common.Graphics.Particles.ParticleTypes.SandParticleRenderer", "SandParticleRenderer.DrawParticles");
        HookManualHandlerDraw(fargoAsm, "FargowiltasSouls.Common.Graphics.Particles.ScreamParticleRenderer", "ScreamParticleRenderer.DrawParticles");
    }

    private void HookManualHandlerDraw(Assembly fargoAsm, string fullName, string label)
    {
        Type? t = fargoAsm.GetType(fullName, false);
        if (t is null)
            return;

        FieldInfo? dictField = FindFieldInHierarchy(t, "_particlesByDrawLayer");
        if (dictField is not null)
            manualDictFields[t] = dictField;

        HooksAttempted++;
        try
        {
            MethodInfo? m = null;
            MethodInfo[] methods = t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
            for (int i = 0; i < methods.Length; i++)
            {
                if (methods[i].Name != "DrawParticles") continue;
                ParameterInfo[] ps = methods[i].GetParameters();
                if (ps.Length == 3 && ps[0].ParameterType == typeof(SpriteBatch) && ps[2].ParameterType.IsByRef)
                {
                    m = methods[i];
                    break;
                }
            }

            if (m is not null)
            {
                ParameterInfo[] ps = m.GetParameters();
                Type layerType = ps[1].ParameterType;
                Type settingsType = ps[2].ParameterType.GetElementType()!;
                MethodInfo closed = typeof(FargoParticleAndMetaballOptimizer)
                    .GetMethod(nameof(OnManualHandlerDraw), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(t, layerType, settingsType);
                Type hookType = typeof(ManualDrawHook<,,>).MakeGenericType(t, layerType, settingsType);
                Delegate detour = Delegate.CreateDelegate(hookType, closed);
                hooks.Add(RuntimeHookHelper.Create(m, detour));
                HooksInstalled++;
            }
            else
            {
                MissedHooks.Add(label);
            }
        }
        catch (Exception ex)
        {
            MissedHooks.Add($"{label}({ex.GetType().Name})");
        }
    }

    // ==================== 3. METABALL SYSTEM + 8 POOL CAPS ====================

    private void InstallMetaballHooks(Assembly fargoAsm)
    {
        Type? mbSysType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Metaballs.MetaballSystem", false);
        Type? mbBaseType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Metaballs.Metaball", false);
        if (mbSysType is not null && mbBaseType is not null)
        {
            metaballsListField = mbSysType.GetField("metaballs", AnyFlags);
            mbShouldRenderProp = mbBaseType.GetProperty("ShouldRender", AnyFlags);
            mbDrawLayersProp = mbBaseType.GetProperty("DrawLayers", AnyFlags);
            mbFillCallsField = mbBaseType.GetField("FillDrawCalls", AnyFlags);
            mbEdgeCallsField = mbBaseType.GetField("EdgeDrawCalls", AnyFlags);

            HooksAttempted++;
            try
            {
                MethodInfo? drawMb = mbSysType.GetMethod("DrawMetaballs", AnyFlags);
                if (drawMb is not null && drawMb.IsStatic && drawMb.GetParameters().Length == 1)
                {
                    Type layerType = drawMb.GetParameters()[0].ParameterType;
                    MethodInfo closed = typeof(FargoParticleAndMetaballOptimizer)
                        .GetMethod(nameof(OnDrawMetaballs), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(layerType);
                    Type origType = typeof(Action<>).MakeGenericType(layerType);
                    Type hookType = typeof(Action<,>).MakeGenericType(origType, layerType);
                    Delegate detour = Delegate.CreateDelegate(hookType, closed);
                    hooks.Add(RuntimeHookHelper.Create(drawMb, detour));
                    HooksInstalled++;
                }
                else
                {
                    MissedHooks.Add("MetaballSystem.DrawMetaballs");
                }
            }
            catch (Exception ex)
            {
                MissedHooks.Add($"MetaballSystem.DrawMetaballs({ex.GetType().Name})");
            }
        }

        // Auto-discover all 8 Fargo *MetaballParticle classes and hook SpawnParticle caps
        Type[] types;
        try { types = fargoAsm.GetTypes(); }
        catch (ReflectionTypeLoadException rtle) { types = Array.FindAll(rtle.Types, t => t is not null)!; }
        catch { return; }

        for (int i = 0; i < types.Length; i++)
        {
            Type t = types[i];
            if (t.Namespace != "FargowiltasSouls.Common.Graphics.Metaballs" || !t.Name.EndsWith("MetaballParticle", StringComparison.Ordinal))
                continue;

            PropertyInfo? listProp = null;
            PropertyInfo[] props = t.GetProperties(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            for (int p = 0; p < props.Length; p++)
            {
                if (typeof(ICollection).IsAssignableFrom(props[p].PropertyType))
                {
                    listProp = props[p];
                    break;
                }
            }
            if (listProp is null)
                continue;

            MethodInfo? spawnMethod = t.GetMethod("SpawnParticle", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (spawnMethod is null)
                continue;

            ParameterInfo[] ps = spawnMethod.GetParameters();
            metaballParticleListProps[t] = listProp;

            HooksAttempted++;
            try
            {
                Delegate? detour = null;
                if (ps.Length == 3)
                {
                    MethodInfo closed = typeof(FargoParticleAndMetaballOptimizer)
                        .GetMethod(nameof(OnMbSpawn3), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(t, ps[0].ParameterType, ps[1].ParameterType, ps[2].ParameterType);
                    Type origType = typeof(Action<,,>).MakeGenericType(ps[0].ParameterType, ps[1].ParameterType, ps[2].ParameterType);
                    Type hookType = typeof(Action<,,,>).MakeGenericType(origType, ps[0].ParameterType, ps[1].ParameterType, ps[2].ParameterType);
                    detour = Delegate.CreateDelegate(hookType, closed);
                }
                else if (ps.Length == 4)
                {
                    MethodInfo closed = typeof(FargoParticleAndMetaballOptimizer)
                        .GetMethod(nameof(OnMbSpawn4), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(t, ps[0].ParameterType, ps[1].ParameterType, ps[2].ParameterType, ps[3].ParameterType);
                    Type origType = typeof(Action<,,,>).MakeGenericType(ps[0].ParameterType, ps[1].ParameterType, ps[2].ParameterType, ps[3].ParameterType);
                    Type hookType = typeof(Action<,,,,>).MakeGenericType(origType, ps[0].ParameterType, ps[1].ParameterType, ps[2].ParameterType, ps[3].ParameterType);
                    detour = Delegate.CreateDelegate(hookType, closed);
                }
                else if (ps.Length == 5)
                {
                    MethodInfo closed = typeof(FargoParticleAndMetaballOptimizer)
                        .GetMethod(nameof(OnMbSpawn5), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(t, ps[0].ParameterType, ps[1].ParameterType, ps[2].ParameterType, ps[3].ParameterType, ps[4].ParameterType);
                    Type origType = typeof(Action<,,,,>).MakeGenericType(ps[0].ParameterType, ps[1].ParameterType, ps[2].ParameterType, ps[3].ParameterType, ps[4].ParameterType);
                    Type hookType = typeof(Action<,,,,,>).MakeGenericType(origType, ps[0].ParameterType, ps[1].ParameterType, ps[2].ParameterType, ps[3].ParameterType, ps[4].ParameterType);
                    detour = Delegate.CreateDelegate(hookType, closed);
                }

                if (detour is not null)
                {
                    hooks.Add(RuntimeHookHelper.Create(spawnMethod, detour));
                    HooksInstalled++;
                    MetaballCapHooks++;
                }
                else
                {
                    MissedHooks.Add($"{t.Name}.SpawnParticle({ps.Length})");
                }
            }
            catch (Exception ex)
            {
                MissedHooks.Add($"{t.Name}.SpawnParticle({ex.GetType().Name})");
            }
        }
    }

    // ==================== 4. PLANTERA METABALL PER-PARTICLE FLUSH FIX ====================

    private void InstallPlanteraFlushFix(Assembly fargoAsm)
    {
        Type? planteraPartType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Metaballs.PlanteraMetaballParticle", false);
        Type? planteraMbType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Metaballs.PlanteraMetaball", false);
        Type? planteraPinkType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Metaballs.PlanteraMetaballPink", false);
        Type? cmdType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Metaballs.MetaballDrawCommand", false);
        Type? mbBaseType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Metaballs.Metaball", false);

        if (planteraPartType is null || planteraMbType is null || planteraPinkType is null || cmdType is null || mbBaseType is null)
            return;

        // Build direct enqueuer that mirrors PlanteraMetaballParticle.Draw() WITHOUT SpriteBatch.Begin/End!
        try
        {
            FieldInfo? centerField = planteraPartType.GetField("Center", AnyFlags);
            FieldInfo? sizeField = planteraPartType.GetField("Size", AnyFlags);
            FieldInfo? pinkField = planteraPartType.GetField("BePink", AnyFlags);
            ConstructorInfo? cmdCtor = cmdType.GetConstructor(
                AnyFlags,
                null,
                new[] { typeof(Texture2D), typeof(Vector2), typeof(Rectangle?), typeof(float), typeof(Vector2), typeof(float), typeof(SpriteEffects) },
                null);
            MethodInfo? addFill = mbBaseType.GetMethod("AddMetaballFill", AnyFlags, null, new[] { cmdType, typeof(int) }, null);
            MethodInfo? getInstDef = typeof(ModContent).GetMethod(nameof(ModContent.GetInstance), BindingFlags.Public | BindingFlags.Static);

            // Resolve FargoTexture.Metaballs.BasicCircle.Asset
            Type? basicCircleType = fargoAsm.GetType("FargowiltasSouls.Core.AssetReferences+Assets+Textures+Metaballs+BasicCircle", false);
            PropertyInfo? assetProp = basicCircleType?.GetProperty("Asset", AnyFlags);

            if (centerField is not null && sizeField is not null && pinkField is not null &&
                cmdCtor is not null && addFill is not null && getInstDef is not null && assetProp is not null)
            {
                MethodInfo getGreen = getInstDef.MakeGenericMethod(planteraMbType);
                MethodInfo getPink = getInstDef.MakeGenericMethod(planteraPinkType);
                PropertyInfo? assetValueProp = assetProp.PropertyType.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
                if (assetValueProp is not null)
                {
                    planteraDirectEnqueue = obj =>
                    {
                        object? asset = assetProp.GetValue(null);
                        if (asset is null) return;
                        if (assetValueProp.GetValue(asset) is not Texture2D baseTex) return;

                        Vector2 center = (Vector2)centerField.GetValue(obj)!;
                        float size = (float)sizeField.GetValue(obj)!;
                        bool pink = (bool)pinkField.GetValue(obj)!;

                        Vector2 origin = new(baseTex.Width * 0.5f, baseTex.Height * 0.5f);
                        object cmd = cmdCtor.Invoke(new object?[] { baseTex, center - Main.screenPosition, null, 0f, origin, size, SpriteEffects.None });
                        object? targetMb = pink ? getPink.Invoke(null, null) : getGreen.Invoke(null, null);
                        if (targetMb is not null)
                            addFill.Invoke(targetMb, new[] { cmd, (object)1 });
                    };
                    planteraDirectReady = true;
                }
            }
        }
        catch
        {
            planteraDirectReady = false;
        }

        HooksAttempted++;
        try
        {
            MethodInfo? drawMethod = planteraPartType.GetMethod("Draw", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
            if (drawMethod is not null)
            {
                MethodInfo closed = typeof(FargoParticleAndMetaballOptimizer)
                    .GetMethod(nameof(OnPlanteraParticleDraw), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(planteraPartType);
                Type origType = typeof(Action<>).MakeGenericType(planteraPartType);
                Type hookType = typeof(Action<,>).MakeGenericType(origType, planteraPartType);
                Delegate detour = Delegate.CreateDelegate(hookType, closed);
                hooks.Add(RuntimeHookHelper.Create(drawMethod, detour));
                HooksInstalled++;
            }
            else
            {
                MissedHooks.Add("PlanteraMetaballParticle.Draw");
            }
        }
        catch (Exception ex)
        {
            MissedHooks.Add($"PlanteraMetaballParticle.Draw({ex.GetType().Name})");
        }
    }

    // ==================== DETOURS (CLOSED STATIC GENERICS: Target == null) ====================

    private static void OnAddParticleToSystem<TParticle, TLayer>(
        Action<TParticle, TLayer, bool> orig,
        TParticle particle,
        TLayer drawLayer,
        bool pixelated)
    {
        FargoParticleAndMetaballOptimizer? opt = active;
        if (opt is null || particle is null)
        {
            orig(particle, drawLayer, pixelated);
            return;
        }

        if (Main.dedServ || Main.gameMenu || Main.gamePaused || opt.ShouldBlockParticle(particle))
        {
            // Pool-leak fix: ALWAYS return rejected pooled particles back to their GlobalParticlePool!
            if (particle is IPooledParticle pooled)
            {
                pooled.RestInPool();
                opt.prof.RecordPrtPoolFixed();
            }
            opt.prof.RecordPrtBlocked();
            return;
        }

        orig(particle, drawLayer, pixelated);
    }

    private static void OnAddParticleToSystem4<TParticle, TLayer>(
        Action<TParticle, TLayer, bool, bool> orig,
        TParticle particle,
        TLayer drawLayer,
        bool pixelated,
        bool extraFlag)
    {
        FargoParticleAndMetaballOptimizer? opt = active;
        if (opt is null || particle is null)
        {
            orig(particle, drawLayer, pixelated, extraFlag);
            return;
        }

        // Respect v2.0.0.17+ 4th bool flag (ignoreLimit/important) while preserving menu/pause pool-leak fix.
        bool block = Main.dedServ || Main.gameMenu || Main.gamePaused || (!extraFlag && opt.ShouldBlockParticle(particle));
        if (block)
        {
            if (particle is IPooledParticle pooled)
            {
                pooled.RestInPool();
                opt.prof.RecordPrtPoolFixed();
            }
            opt.prof.RecordPrtBlocked();
            return;
        }

        orig(particle, drawLayer, pixelated, extraFlag);
    }

    private static void OnDrawParticlesToTargets(Action<SpriteBatch, bool> orig, SpriteBatch spriteBatch, bool pixelated)
    {
        FargoParticleAndMetaballOptimizer? opt = active;
        if (opt is null || Main.dedServ)
        {
            orig(spriteBatch, pixelated);
            return;
        }

        // Bypass full-screen Regular RT targets completely when RegularParticleDirectDraw is enabled!
        if (!pixelated && opt.cfg.RegularParticleDirectDraw)
        {
            opt.prof.RecordIdleRtSkipped();
            return;
        }

        IDictionary? dict = (pixelated ? opt.pixelatedRenderersField : opt.regularRenderersField)?.GetValue(null) as IDictionary;
        if (dict is not null && !HasAnyActiveRendererParticles(dict))
        {
            ref bool dirty = ref (pixelated ? ref opt.pixelatedTargetsDirty : ref opt.regularTargetsDirty);
            if (!dirty)
            {
                opt.prof.RecordIdleRtSkipped();
                return;
            }

            // Transition non-empty -> empty: clear once then mark clean
            orig(spriteBatch, pixelated);
            dirty = false;
            return;
        }

        if (pixelated) opt.pixelatedTargetsDirty = true;
        else opt.regularTargetsDirty = true;
        orig(spriteBatch, pixelated);
    }

    private static void OnDrawTargetAtLayer<TLayer>(Action<TLayer, SpriteBatch, bool> orig, TLayer drawLayer, SpriteBatch spriteBatch, bool pixelated)
    {
        FargoParticleAndMetaballOptimizer? opt = active;
        if (opt is null || Main.dedServ)
        {
            orig(drawLayer, spriteBatch, pixelated);
            return;
        }

        IDictionary? dict = (pixelated ? opt.pixelatedRenderersField : opt.regularRenderersField)?.GetValue(null) as IDictionary;
        if (dict is null || !dict.Contains(drawLayer!))
        {
            opt.prof.RecordIdleRtSkipped();
            return;
        }

        if (dict[drawLayer!] is not ParticleRenderer renderer || renderer.Particles is null || renderer.Particles.Count == 0)
        {
            opt.prof.RecordIdleRtSkipped();
            return;
        }

        if (!pixelated && opt.cfg.RegularParticleDirectDraw)
        {
            // Direct-draw non-pixelated Fargo particles straight to screen (saves up to 9 full-screen RTs / ~65 MB VRAM!)
            spriteBatch.Begin(
                SpriteSortMode.Deferred,
                BlendState.AlphaBlend,
                SamplerState.PointClamp,
                DepthStencilState.None,
                Main.Rasterizer,
                null,
                Main.GameViewMatrix.TransformationMatrix);
            renderer.Settings.AnchorPosition = -Main.screenPosition;
            renderer.Draw(spriteBatch);
            spriteBatch.End();
            opt.prof.RecordPrtDirectDrawn();
            return;
        }

        orig(drawLayer, spriteBatch, pixelated);
    }

    private static void OnManualHandlerDraw<THandler, TLayer, TSettings>(
        ManualDrawOrig<THandler, TLayer, TSettings> orig,
        THandler self,
        SpriteBatch spriteBatch,
        TLayer layer,
        ref TSettings settings)
    {
        FargoParticleAndMetaballOptimizer? opt = active;
        if (opt is not null && self is not null && opt.manualDictFields.TryGetValue(typeof(THandler), out FieldInfo? dictField))
        {
            if (dictField.GetValue(self) is IDictionary dict)
            {
                if (!dict.Contains(layer!) || dict[layer!] is not ICollection col || col.Count == 0)
                {
                    opt.prof.RecordIdleRtSkipped();
                    return;
                }
            }
        }

        orig(self, spriteBatch, layer, ref settings);
    }

    private static void OnDrawMetaballs<TLayer>(Action<TLayer> orig, TLayer targetLayer)
    {
        FargoParticleAndMetaballOptimizer? opt = active;
        if (opt is null || Main.gameMenu || opt.metaballsListField is null)
        {
            orig(targetLayer);
            return;
        }

        if (opt.metaballsListField.GetValue(null) is not IList metaballs || metaballs.Count == 0)
            return;

        bool skipDecorative = string.Equals(opt.cfg.MetaballMode, "minimal", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(opt.cfg.MetaballMode, "adaptive", StringComparison.OrdinalIgnoreCase) && opt.gov.State >= FargoThermalGovernor.StateHot);

        bool anyCommandsForLayer = false;
        for (int m = 0; m < metaballs.Count; m++)
        {
            object? mb = metaballs[m];
            if (mb is null)
                continue;

            bool shouldRender = opt.mbShouldRenderProp is null || (bool)(opt.mbShouldRenderProp.GetValue(mb) ?? false);
            if (!shouldRender)
                continue;

            if (opt.mbDrawLayersProp?.GetValue(mb) is not Array layers)
                continue;

            Array? fillArr = opt.mbFillCallsField?.GetValue(mb) as Array;
            Array? edgeArr = opt.mbEdgeCallsField?.GetValue(mb) as Array;
            bool isDeco = skipDecorative && DecorativeMetaballNames.Contains(mb.GetType().Name);

            for (int i = 0; i < layers.Length; i++)
            {
                object? layerVal = layers.GetValue(i);
                if (layerVal is null || !layerVal.Equals(targetLayer))
                    continue;

                IList? fillList = (fillArr is not null && i < fillArr.Length) ? fillArr.GetValue(i) as IList : null;
                IList? edgeList = (edgeArr is not null && i < edgeArr.Length) ? edgeArr.GetValue(i) as IList : null;

                int fillCount = fillList?.Count ?? 0;
                int edgeCount = edgeList?.Count ?? 0;
                if (fillCount == 0 && edgeCount == 0)
                    continue;

                if (isDeco)
                {
                    // Drain commands cleanly so zero draw commands leak when skipping decorative metaballs
                    fillList?.Clear();
                    edgeList?.Clear();
                    continue;
                }

                anyCommandsForLayer = true;
            }
        }

        // Lossless idle bypass: kills MutantEyeMetaball (ShouldRender => true) empty RT switches + Masking/MaskEdge shaders!
        if (!anyCommandsForLayer)
        {
            opt.prof.RecordMbIdleSkipped();
            return;
        }

        orig(targetLayer);
    }

    private static void OnPlanteraParticleDraw<TPart>(Action<TPart> orig, TPart self)
    {
        FargoParticleAndMetaballOptimizer? opt = active;
        if (opt is not null && opt.planteraDirectReady && opt.planteraDirectEnqueue is not null && self is not null)
        {
            try
            {
                opt.planteraDirectEnqueue(self);
                opt.prof.RecordPlanteraFixed();
                return;
            }
            catch { }
        }

        orig(self);
    }

    private static void OnMbSpawn3<TPart, T0, T1, T2>(Action<T0, T1, T2> orig, T0 a0, T1 a1, T2 a2)
    {
        FargoParticleAndMetaballOptimizer? opt = active;
        if (opt is not null && opt.ShouldCapMetaballParticle(typeof(TPart)))
        {
            opt.prof.RecordMbSpawnCapped();
            return;
        }
        orig(a0, a1, a2);
    }

    private static void OnMbSpawn4<TPart, T0, T1, T2, T3>(Action<T0, T1, T2, T3> orig, T0 a0, T1 a1, T2 a2, T3 a3)
    {
        FargoParticleAndMetaballOptimizer? opt = active;
        if (opt is not null && opt.ShouldCapMetaballParticle(typeof(TPart)))
        {
            opt.prof.RecordMbSpawnCapped();
            return;
        }
        orig(a0, a1, a2, a3);
    }

    private static void OnMbSpawn5<TPart, T0, T1, T2, T3, T4>(Action<T0, T1, T2, T3, T4> orig, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4)
    {
        FargoParticleAndMetaballOptimizer? opt = active;
        if (opt is not null && opt.ShouldCapMetaballParticle(typeof(TPart)))
        {
            opt.prof.RecordMbSpawnCapped();
            return;
        }
        orig(a0, a1, a2, a3, a4);
    }

    // ==================== HELPERS ====================

    private bool ShouldBlockParticle(object particle)
    {
        // Suppress Boss Scream particles when boss FX RTs are disabled
        if (screamParticleType is not null && screamParticleType.IsInstanceOfType(particle))
        {
            if (string.Equals(cfg.BossFxRtMode, "off", StringComparison.OrdinalIgnoreCase) ||
                (string.Equals(cfg.BossFxRtMode, "adaptive", StringComparison.OrdinalIgnoreCase) && gov.State >= FargoThermalGovernor.StateHot))
                return true;
        }

        int thermal = gov.State;
        int cap = cfg.MaxFargoParticles;
        if (thermal >= FargoThermalGovernor.StateHot)
            cap = Math.Max(80, (int)(cap * 0.42f));
        else if (thermal == FargoThermalGovernor.StateWarm)
            cap = Math.Max(120, (int)(cap * 0.65f));
        else if (gov.IsBossActive && !cfg.IsQuality)
            cap = Math.Max(150, (int)(cap * 0.80f));

        if (totalActiveCountField is not null)
        {
            int cur = (int)(totalActiveCountField.GetValue(null) ?? 0);
            if (cur >= cap)
                return true;
        }

        // Off-screen pre-spawn cull for BaseParticle subclasses
        if (baseParticleType is not null && baseParticlePosGetter is not null && baseParticleType.IsInstanceOfType(particle))
        {
            Vector2 pos = baseParticlePosGetter(particle);
            if (pos.X != 0f || pos.Y != 0f)
            {
                float margin = (cfg.IsUltra || thermal >= FargoThermalGovernor.StateHot) ? 160f : 260f;
                if (pos.X < Main.screenPosition.X - margin ||
                    pos.X > Main.screenPosition.X + Main.screenWidth + margin ||
                    pos.Y < Main.screenPosition.Y - margin ||
                    pos.Y > Main.screenPosition.Y + Main.screenHeight + margin)
                    return true;
            }
        }

        // Deterministic stride thinning under load or ultra low-tier preset
        int seq = Interlocked.Increment(ref prtSpawnSeq);
        if (cfg.IsUltra && (thermal >= FargoThermalGovernor.StateWarm || gov.IsBossActive))
            return (seq % 3) != 0;

        if (thermal >= FargoThermalGovernor.StateHot || (thermal == FargoThermalGovernor.StateWarm && gov.IsBossActive))
            return (seq & 1) != 0;

        if (thermal == FargoThermalGovernor.StateWarm || (cfg.IsUltra && gov.IsBulletHell))
            return (seq % 3) == 0;

        return false;
    }

    private bool ShouldCapMetaballParticle(Type partType)
    {
        if (!metaballParticleListProps.TryGetValue(partType, out PropertyInfo? prop))
            return false;

        int cap = cfg.MaxMetaballParticles;
        int thermal = gov.State;
        if (thermal >= FargoThermalGovernor.StateHot)
            cap = Math.Max(20, cap / 2);
        else if (thermal == FargoThermalGovernor.StateWarm)
            cap = Math.Max(30, (cap * 3) / 4);

        try
        {
            if (prop.GetValue(null) is ICollection col && col.Count >= cap)
                return true;
        }
        catch { }

        return false;
    }

    private static bool HasAnyActiveRendererParticles(IDictionary dict)
    {
        if (dict.Count == 0)
            return false;

        foreach (object? val in dict.Values)
        {
            if (val is ParticleRenderer pr && pr.Particles is not null && pr.Particles.Count > 0)
                return true;
        }
        return false;
    }

    private static FieldInfo? FindFieldInHierarchy(Type t, string fieldName)
    {
        Type? cur = t;
        while (cur is not null)
        {
            FieldInfo? f = cur.GetField(fieldName, AnyFlags | BindingFlags.DeclaredOnly);
            if (f is not null)
                return f;
            cur = cur.BaseType;
        }
        return null;
    }

    private static Func<object, T> CompileFieldGetter<T>(Type ownerType, FieldInfo field)
    {
        ParameterExpression pObj = Expression.Parameter(typeof(object), "o");
        MemberExpression access = Expression.Field(Expression.Convert(pObj, ownerType), field);
        return Expression.Lambda<Func<object, T>>(access, pObj).Compile();
    }
}
