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
using Terraria.ModLoader;

using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Wotg;

/// <summary>
/// Tier 1 Engine Anchor targeting Luminance (the graphics/particle/metaball/shader
/// framework shared across WOTG v1.2.24 through v1.2.31+):
/// 1. PrimitivePixelationSystem lossless dirty-clear and empty-blit skip (eliminates up to
///    5 RT switches, 4 clears, 4 full-screen alpha-blended draws, and 4 List allocations/frame).
/// 2. Particle.Spawn() pre-spawn gate (zero-NRE budget cap, off-screen cull, adaptive thinning).
/// 3. MetaballManager.PrepareMetaballTargets() 20-30 Hz cadence + MetaballType particle cap.
/// 4. ShaderManager.ApplyScreenFilters() gameplay-safe filter suppression + zero-alloc empty skip.
/// 5. Luminance.Core.Config auto-tuning with guaranteed original-value restore on unload.
/// </summary>
internal sealed class LuminanceCoreOptimizer
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class FilterEntry
    {
        internal readonly string Key;
        internal readonly object Filter;
        internal readonly bool IsNoxusBoss;
        internal readonly bool IsGameplayEssential;
        internal readonly bool IsHeavyWarm;

        internal FilterEntry(string key, object filter, bool isNoxusBoss, bool isGameplayEssential, bool isHeavyWarm)
        {
            Key = key;
            Filter = filter;
            IsNoxusBoss = isNoxusBoss;
            IsGameplayEssential = isGameplayEssential;
            IsHeavyWarm = isHeavyWarm;
        }
    }

    // Gameplay-essential WOTG screen filters that must NEVER be suppressed because they communicate
    // boss safe zones, telegraph zones, or interior UI clarity.
    private static readonly string[] EssentialFilterKeywords =
    {
        "ClockDeathZone",
        "LightSlashesOverlay",
        "SolynTentInterior",
    };

    // Heaviest WOTG distortion/fog/blur shaders suppressed even during WARM in adaptive mode.
    private static readonly string[] HeavyWarmFilterKeywords =
    {
        "Distortion",
        "Fog",
        "Smoke",
        "Blur",
        "ChromaticAberration",
        "Spaghettification",
        "Psychedelic",
        "BloodDroplet",
        "BloodWhirlpool",
        "CosmicWater",
        "MotionBlur",
    };

    private static LuminanceCoreOptimizer? active;

    private readonly List<IDisposable> hooks = new();
    private WotgPerfConfig cfg = null!;
    private WotgThermalGovernor gov = null!;
    private WotgMicroProfiler prof = null!;

    // Hook diagnostics
    internal int HooksAttempted { get; private set; }
    internal int HooksInstalled { get; private set; }
    internal bool LuminanceFound { get; private set; }
    internal bool YieldedParticleSpawnToLauncher { get; private set; }
    internal bool YieldedMetaballPrepareToLauncher { get; private set; }
    internal List<string> MissedHooks { get; } = new();

    // 1. PrimitivePixelationSystem state
    private Type? pixelRendererInterface;
    private FieldInfo? pixTargetBeforeNpcsField;
    private FieldInfo? pixTargetAfterNpcsField;
    private FieldInfo? pixTargetBeforeProjsField;
    private FieldInfo? pixTargetAfterProjsField;
    private FieldInfo? pixCustomActionsField;
    private PropertyInfo? managedRtIsUninitializedProp;
    private FieldInfo? managedRtRawField;
    private Action<object>? checkMonolithsOrigInvoker;
    private bool pixDrawToTargetsHooked;
    private bool pixDrawPrimsHooked;
    private bool anyPixLayerDirty = true;
    private readonly bool[] pixLayerDirty = { true, true, true, true };
    private readonly bool[] pixLayerHasContent = { true, true, true, true };

    // 2. Luminance Particle.Spawn() state
    private IList? activeParticlesList;
    private Func<object, Vector2>? particlePositionGetter;
    private int prtSpawnCounter;

    // 3. Luminance MetaballManager + MetaballType state
    private Func<object, int>? metaballActiveCountGetter;
    private int metaballFrameCounter;

    // 4. Luminance ShaderManager.ApplyScreenFilters state
    private FieldInfo? shaderFiltersDictField;
    private PropertyInfo? shaderHasLoadedProp;
    private Func<object, float>? filterOpacityGetter;
    private Action<object, float>? filterOpacitySetter;
    private Action<object, bool>? filterIsActiveSetter;
    private List<FilterEntry>? cachedFilters;
    private int cachedFilterSourceCount = -1;
    private object? cachedCosmicWaterFilter;

    // 5. Luminance.Core.Config restore state
    private object? lumConfigInstance;
    private PropertyInfo? lumMaxParticlesProp;
    private PropertyInfo? lumScreenshakeProp;
    private bool lumConfigModified;
    private int origLumMaxParticles;
    private int origLumScreenshake;

    internal void Initialize(WotgPerfConfig config, WotgThermalGovernor governor, WotgMicroProfiler profiler, AioCompanion companion)
    {
        cfg = config;
        gov = governor;
        prof = profiler;
        active = this;
        YieldedParticleSpawnToLauncher = false;
        YieldedMetaballPrepareToLauncher = false;

        Assembly? lumAsm = AioCompanion.TryFindModAssembly("Luminance");
        if (lumAsm is null)
        {
            LuminanceFound = false;
            return;
        }

        LuminanceFound = true;
        if (companion.YieldOverlappingToUO)
            return;

        ResolveManagedRenderTargetMeta(lumAsm);
        if (!companion.YieldLuminancePixelationToCompanion)
            InstallPrimitivePixelationHooks(lumAsm);

        // Launcher v0.2.2 LuminancePerfPatch natively hooks Particle.Spawn and MetaballManager.PrepareMetaballTargets.
        bool yieldLumV022 = companion.YieldLuminanceParticleAndMetaballToLauncher;
        if (yieldLumV022)
        {
            YieldedParticleSpawnToLauncher = true;
            YieldedMetaballPrepareToLauncher = true;
        }
        else
        {
            InstallParticleSpawnHook(lumAsm);
        }

        InstallMetaballHooks(lumAsm, yieldPrepareToLauncher: yieldLumV022);

        if (!companion.YieldLuminanceScreenFiltersToCompanion)
            InstallScreenFilterHooks(lumAsm);
        ApplyLuminanceConfig(lumAsm);
    }

    internal bool IsCosmicWaterActive()
    {
        if (filterOpacityGetter is null)
            return false;

        EnsureFilterCache();
        object? f = cachedCosmicWaterFilter;
        if (f is null)
            return false;

        try
        {
            return filterOpacityGetter(f) > 0.001f;
        }
        catch
        {
            return false;
        }
    }

    internal void ResetWorldState()
    {
        anyPixLayerDirty = true;
        for (int i = 0; i < 4; i++)
        {
            pixLayerDirty[i] = true;
            pixLayerHasContent[i] = true;
        }
        metaballFrameCounter = 0;
        prtSpawnCounter = 0;
    }

    internal void Dispose()
    {
        active = null;
        for (int i = hooks.Count - 1; i >= 0; i--)
        {
            try { hooks[i].Dispose(); } catch { }
        }
        hooks.Clear();
        RestoreLuminanceConfig();
    }

    private void ResolveManagedRenderTargetMeta(Assembly lumAsm)
    {
        Type? mrtType = lumAsm.GetType("Luminance.Core.Graphics.ManagedRenderTarget", false);
        if (mrtType is null)
            return;

        managedRtIsUninitializedProp = mrtType.GetProperty("IsUninitialized", AnyFlags);
        managedRtRawField = mrtType.GetField("target", AnyFlags);
    }

    private void InstallPrimitivePixelationHooks(Assembly lumAsm)
    {
        Type? pixSys = lumAsm.GetType("Luminance.Core.Graphics.PrimitivePixelationSystem", false);
        pixelRendererInterface = lumAsm.GetType("Luminance.Core.Graphics.IPixelatedPrimitiveRenderer", false);
        if (pixSys is null)
            return;

        pixTargetBeforeNpcsField = pixSys.GetField("PixelationTarget_BeforeNPCs", AnyFlags);
        pixTargetAfterNpcsField = pixSys.GetField("PixelationTarget_AfterNPCs", AnyFlags);
        pixTargetBeforeProjsField = pixSys.GetField("PixelationTarget_BeforeProjectiles", AnyFlags);
        pixTargetAfterProjsField = pixSys.GetField("PixelationTarget_AfterProjectiles", AnyFlags);
        pixCustomActionsField = pixSys.GetField("CustomDrawActionsByLayer", AnyFlags);

        // Hook 1a: PrimitivePixelationSystem.DrawToTargets(On_Main.orig_CheckMonoliths)
        HooksAttempted++;
        try
        {
            MethodInfo? drawToTargets = pixSys.GetMethod("DrawToTargets", AnyFlags);
            if (drawToTargets is not null && !drawToTargets.IsStatic)
            {
                ParameterInfo[] ps = drawToTargets.GetParameters();
                if (ps.Length == 1 && typeof(Delegate).IsAssignableFrom(ps[0].ParameterType))
                {
                    Type origCheckType = ps[0].ParameterType;
                    checkMonolithsOrigInvoker = CompileVoidZeroArgDelegateInvoker(origCheckType);
                    if (checkMonolithsOrigInvoker is not null)
                    {
                        MethodInfo closed = typeof(LuminanceCoreOptimizer)
                            .GetMethod(nameof(OnPixDrawToTargets), BindingFlags.Static | BindingFlags.NonPublic)!
                            .MakeGenericMethod(pixSys, origCheckType);
                        Type origType = typeof(Action<,>).MakeGenericType(pixSys, origCheckType);
                        Type hookType = typeof(Action<,,>).MakeGenericType(origType, pixSys, origCheckType);
                        Delegate detour = Delegate.CreateDelegate(hookType, closed);
                        hooks.Add(RuntimeHookHelper.Create(drawToTargets, detour));
                        pixDrawToTargetsHooked = true;
                        HooksInstalled++;
                    }
                    else
                    {
                        MissedHooks.Add("Pix.DrawToTargets(invoker)");
                    }
                }
                else
                {
                    MissedHooks.Add("Pix.DrawToTargets(sig)");
                }
            }
            else
            {
                MissedHooks.Add("Pix.DrawToTargets");
            }
        }
        catch (Exception ex)
        {
            MissedHooks.Add($"Pix.DrawToTargets({ex.GetType().Name})");
        }

        // Hook 1b: PrimitivePixelationSystem.DrawPrimsToRenderTarget(RenderTarget2D, List<IPixelatedPrimitiveRenderer>, Queue<Action>)
        HooksAttempted++;
        try
        {
            MethodInfo? drawPrims = pixSys.GetMethod("DrawPrimsToRenderTarget", AnyFlags);
            if (drawPrims is not null && drawPrims.IsStatic)
            {
                ParameterInfo[] ps = drawPrims.GetParameters();
                if (ps.Length == 3)
                {
                    Type t0 = ps[0].ParameterType;
                    Type t1 = ps[1].ParameterType;
                    Type t2 = ps[2].ParameterType;
                    MethodInfo closed = typeof(LuminanceCoreOptimizer)
                        .GetMethod(nameof(OnPixDrawPrimsToRt), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(t0, t1, t2);
                    Type origType = typeof(Action<,,>).MakeGenericType(t0, t1, t2);
                    Type hookType = typeof(Action<,,,>).MakeGenericType(origType, t0, t1, t2);
                    Delegate detour = Delegate.CreateDelegate(hookType, closed);
                    hooks.Add(RuntimeHookHelper.Create(drawPrims, detour));
                    pixDrawPrimsHooked = true;
                    HooksInstalled++;
                }
                else
                {
                    MissedHooks.Add("Pix.DrawPrimsToRT(sig)");
                }
            }
            else
            {
                MissedHooks.Add("Pix.DrawPrimsToRT");
            }
        }
        catch (Exception ex)
        {
            MissedHooks.Add($"Pix.DrawPrimsToRT({ex.GetType().Name})");
        }

        // Hook 1c: PrimitivePixelationSystem.DrawTargetScaled(ManagedRenderTarget)
        HooksAttempted++;
        try
        {
            MethodInfo? drawScaled = pixSys.GetMethod("DrawTargetScaled", AnyFlags);
            if (drawScaled is not null && drawScaled.IsStatic)
            {
                ParameterInfo[] ps = drawScaled.GetParameters();
                if (ps.Length == 1)
                {
                    Type mrtType = ps[0].ParameterType;
                    MethodInfo closed = typeof(LuminanceCoreOptimizer)
                        .GetMethod(nameof(OnPixDrawTargetScaled), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(mrtType);
                    Type origType = typeof(Action<>).MakeGenericType(mrtType);
                    Type hookType = typeof(Action<,>).MakeGenericType(origType, mrtType);
                    Delegate detour = Delegate.CreateDelegate(hookType, closed);
                    hooks.Add(RuntimeHookHelper.Create(drawScaled, detour));
                    HooksInstalled++;
                }
                else
                {
                    MissedHooks.Add("Pix.DrawTargetScaled(sig)");
                }
            }
            else
            {
                MissedHooks.Add("Pix.DrawTargetScaled");
            }
        }
        catch (Exception ex)
        {
            MissedHooks.Add($"Pix.DrawTargetScaled({ex.GetType().Name})");
        }
    }

    private void InstallParticleSpawnHook(Assembly lumAsm)
    {
        Type? particleType = lumAsm.GetType("Luminance.Core.Graphics.Particle", false);
        Type? particleMgrType = lumAsm.GetType("Luminance.Core.Graphics.ParticleManager", false);
        if (particleType is null || particleMgrType is null)
            return;

        FieldInfo? activeField = particleMgrType.GetField("ActiveParticles", AnyFlags);
        activeParticlesList = activeField?.GetValue(null) as IList;

        FieldInfo? posField = particleType.GetField("Position", AnyFlags);
        if (posField is not null && posField.FieldType == typeof(Vector2))
            particlePositionGetter = CompileFieldGetter<Vector2>(particleType, posField);

        HooksAttempted++;
        try
        {
            MethodInfo? spawnMethod = particleType.GetMethod("Spawn", AnyFlags, null, Type.EmptyTypes, null);
            if (spawnMethod is not null && !spawnMethod.IsStatic && spawnMethod.ReturnType == particleType)
            {
                MethodInfo closed = typeof(LuminanceCoreOptimizer)
                    .GetMethod(nameof(OnParticleSpawn), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(particleType);
                Type origType = typeof(Func<,>).MakeGenericType(particleType, particleType);
                Type hookType = typeof(Func<,,>).MakeGenericType(origType, particleType, particleType);
                Delegate detour = Delegate.CreateDelegate(hookType, closed);
                hooks.Add(RuntimeHookHelper.Create(spawnMethod, detour));
                HooksInstalled++;
            }
            else
            {
                MissedHooks.Add("Luminance.Particle.Spawn");
            }
        }
        catch (Exception ex)
        {
            MissedHooks.Add($"Luminance.Particle.Spawn({ex.GetType().Name})");
        }
    }

    private void InstallMetaballHooks(Assembly lumAsm, bool yieldPrepareToLauncher)
    {
        Type? mbMgrType = lumAsm.GetType("Luminance.Core.Graphics.MetaballManager", false);
        Type? mbType = lumAsm.GetType("Luminance.Core.Graphics.MetaballType", false);

        if (mbMgrType is not null && !yieldPrepareToLauncher)
        {
            HooksAttempted++;
            try
            {
                MethodInfo? prepMethod = mbMgrType.GetMethod("PrepareMetaballTargets", AnyFlags, null, Type.EmptyTypes, null);
                if (prepMethod is not null && !prepMethod.IsStatic)
                {
                    MethodInfo closed = typeof(LuminanceCoreOptimizer)
                        .GetMethod(nameof(OnPrepareMetaballTargets), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(mbMgrType);
                    Type origType = typeof(Action<>).MakeGenericType(mbMgrType);
                    Type hookType = typeof(Action<,>).MakeGenericType(origType, mbMgrType);
                    Delegate detour = Delegate.CreateDelegate(hookType, closed);
                    hooks.Add(RuntimeHookHelper.Create(prepMethod, detour));
                    HooksInstalled++;
                }
                else
                {
                    MissedHooks.Add("MetaballManager.PrepareMetaballTargets");
                }
            }
            catch (Exception ex)
            {
                MissedHooks.Add($"MetaballManager.Prepare({ex.GetType().Name})");
            }
        }

        if (mbType is not null)
        {
            PropertyInfo? activeCountProp = mbType.GetProperty("ActiveParticleCount", AnyFlags);
            if (activeCountProp is not null && activeCountProp.PropertyType == typeof(int) && activeCountProp.GetGetMethod(true) is not null)
            {
                metaballActiveCountGetter = CompilePropertyGetter<int>(mbType, activeCountProp);
            }
            else
            {
                FieldInfo? particlesField = mbType.GetField("Particles", AnyFlags);
                if (particlesField is not null)
                    metaballActiveCountGetter = obj => (particlesField.GetValue(obj) as ICollection)?.Count ?? 0;
            }

            // Hook 7-parameter CreateParticle(Vector2, Vector2, float, float, float, float, float)
            HooksAttempted++;
            try
            {
                MethodInfo? create7 = mbType.GetMethod(
                    "CreateParticle",
                    AnyFlags,
                    null,
                    new[] { typeof(Vector2), typeof(Vector2), typeof(float), typeof(float), typeof(float), typeof(float), typeof(float) },
                    null);
                if (create7 is not null && !create7.IsStatic)
                {
                    MethodInfo closed = typeof(LuminanceCoreOptimizer)
                        .GetMethod(nameof(OnMetaballCreate7), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(mbType);
                    Type origType = typeof(Action<,,,,,,,>).MakeGenericType(
                        mbType, typeof(Vector2), typeof(Vector2), typeof(float), typeof(float), typeof(float), typeof(float), typeof(float));
                    Type hookType = typeof(Action<,,,,,,,,>).MakeGenericType(
                        origType, mbType, typeof(Vector2), typeof(Vector2), typeof(float), typeof(float), typeof(float), typeof(float), typeof(float));
                    Delegate detour = Delegate.CreateDelegate(hookType, closed);
                    hooks.Add(RuntimeHookHelper.Create(create7, detour));
                    HooksInstalled++;
                }
                else
                {
                    MissedHooks.Add("MetaballType.CreateParticle(7)");
                }
            }
            catch (Exception ex)
            {
                MissedHooks.Add($"MetaballType.CreateParticle7({ex.GetType().Name})");
            }

            // Hook 1-parameter CreateParticle(MetaballInstance)
            Type? mbInstType = lumAsm.GetType("Luminance.Core.Graphics.MetaballInstance", false);
            if (mbInstType is not null)
            {
                HooksAttempted++;
                try
                {
                    MethodInfo? create1 = mbType.GetMethod("CreateParticle", AnyFlags, null, new[] { mbInstType }, null);
                    if (create1 is not null && !create1.IsStatic)
                    {
                        MethodInfo closed = typeof(LuminanceCoreOptimizer)
                            .GetMethod(nameof(OnMetaballCreate1), BindingFlags.Static | BindingFlags.NonPublic)!
                            .MakeGenericMethod(mbType, mbInstType);
                        Type origType = typeof(Action<,>).MakeGenericType(mbType, mbInstType);
                        Type hookType = typeof(Action<,,>).MakeGenericType(origType, mbType, mbInstType);
                        Delegate detour = Delegate.CreateDelegate(hookType, closed);
                        hooks.Add(RuntimeHookHelper.Create(create1, detour));
                        HooksInstalled++;
                    }
                    else
                    {
                        MissedHooks.Add("MetaballType.CreateParticle(1)");
                    }
                }
                catch (Exception ex)
                {
                    MissedHooks.Add($"MetaballType.CreateParticle1({ex.GetType().Name})");
                }
            }
        }
    }

    private void InstallScreenFilterHooks(Assembly lumAsm)
    {
        Type? shaderMgrType = lumAsm.GetType("Luminance.Core.Graphics.ShaderManager", false);
        Type? filterType = lumAsm.GetType("Luminance.Core.Graphics.ManagedScreenFilter", false);
        if (shaderMgrType is null || filterType is null)
            return;

        shaderFiltersDictField = shaderMgrType.GetField("filters", AnyFlags);
        shaderHasLoadedProp = shaderMgrType.GetProperty("HasFinishedLoading", AnyFlags);

        PropertyInfo? opacityProp = filterType.GetProperty("Opacity", AnyFlags);
        if (opacityProp is not null && opacityProp.PropertyType == typeof(float))
        {
            filterOpacityGetter = CompilePropertyGetter<float>(filterType, opacityProp);
            filterOpacitySetter = CompilePropertySetter<float>(filterType, opacityProp);
        }

        PropertyInfo? isActiveProp = filterType.GetProperty("IsActive", AnyFlags);
        if (isActiveProp is not null && isActiveProp.PropertyType == typeof(bool))
            filterIsActiveSetter = CompilePropertySetter<bool>(filterType, isActiveProp);

        HooksAttempted++;
        try
        {
            MethodInfo? applyMethod = shaderMgrType.GetMethod(
                "ApplyScreenFilters",
                AnyFlags,
                null,
                new[] { typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(Color) },
                null);
            if (applyMethod is not null && applyMethod.IsStatic)
            {
                Delegate detour = (Action<Action<RenderTarget2D, RenderTarget2D, RenderTarget2D, Color>, RenderTarget2D, RenderTarget2D, RenderTarget2D, Color>)OnApplyScreenFilters;
                hooks.Add(RuntimeHookHelper.Create(applyMethod, detour));
                HooksInstalled++;
            }
            else
            {
                MissedHooks.Add("ShaderManager.ApplyScreenFilters");
            }
        }
        catch (Exception ex)
        {
            MissedHooks.Add($"ShaderManager.ApplyScreenFilters({ex.GetType().Name})");
        }
    }

    private void ApplyLuminanceConfig(Assembly lumAsm)
    {
        if (!cfg.OptimizeModConfigs)
            return;

        try
        {
            Type? configType = lumAsm.GetType("Luminance.Core.Config", false);
            if (configType is null)
                return;

            MethodInfo? getInst = typeof(ModContent).GetMethod(nameof(ModContent.GetInstance), BindingFlags.Public | BindingFlags.Static);
            if (getInst is null || !getInst.IsGenericMethodDefinition)
                return;

            object? inst = getInst.MakeGenericMethod(configType).Invoke(null, null);
            if (inst is null)
                return;

            PropertyInfo? maxPrtProp = configType.GetProperty("MaxParticles", AnyFlags);
            PropertyInfo? shakeProp = configType.GetProperty("ScreenshakeModifier", AnyFlags);
            if (maxPrtProp is null || !maxPrtProp.CanRead || !maxPrtProp.CanWrite)
                return;

            lumConfigInstance = inst;
            lumMaxParticlesProp = maxPrtProp;
            lumScreenshakeProp = shakeProp;
            origLumMaxParticles = (int)(maxPrtProp.GetValue(inst) ?? 2500);
            origLumScreenshake = shakeProp is not null && shakeProp.CanRead ? (int)(shakeProp.GetValue(inst) ?? 100) : 100;

            int desiredMax = Math.Clamp(cfg.MaxLuminanceParticles, 100, 5000);
            if (desiredMax < origLumMaxParticles)
                maxPrtProp.SetValue(inst, desiredMax);

            if (cfg.IsUltra && shakeProp is not null && shakeProp.CanWrite && origLumScreenshake > 35)
                shakeProp.SetValue(inst, 35);

            lumConfigModified = true;
        }
        catch
        {
            // Optional config auto-tune; safe to skip if version differs.
        }
    }

    private void RestoreLuminanceConfig()
    {
        if (!lumConfigModified || lumConfigInstance is null)
            return;

        try
        {
            lumMaxParticlesProp?.SetValue(lumConfigInstance, origLumMaxParticles);
            if (lumScreenshakeProp is not null && lumScreenshakeProp.CanWrite)
                lumScreenshakeProp.SetValue(lumConfigInstance, origLumScreenshake);
        }
        catch { }

        lumConfigModified = false;
    }

    // ==================== DETOURS (CLOSED STATIC GENERICS: Target == null) ====================

    private static void OnPixDrawToTargets<TSys, TOrigCheck>(Action<TSys, TOrigCheck> orig, TSys self, TOrigCheck mainOrig)
    {
        LuminanceCoreOptimizer? opt = active;
        if (opt is null || Main.gameMenu || opt.checkMonolithsOrigInvoker is null || opt.pixelRendererInterface is null)
        {
            orig(self, mainOrig);
            return;
        }

        if (!opt.HasAnyPixelatedPrimitives())
        {
            if (!opt.anyPixLayerDirty)
            {
                opt.pixLayerHasContent[0] = false;
                opt.pixLayerHasContent[1] = false;
                opt.pixLayerHasContent[2] = false;
                opt.pixLayerHasContent[3] = false;
                opt.prof.RecordPixSkipRt();
                opt.checkMonolithsOrigInvoker(mainOrig!);
                return;
            }

            // Transitioning from non-empty to empty: let orig run once to clear dirty targets,
            // then mark clean so future idle frames skip all 5 RT switches + 4 clears.
            orig(self, mainOrig);
            opt.anyPixLayerDirty = false;
            opt.pixLayerDirty[0] = false;
            opt.pixLayerDirty[1] = false;
            opt.pixLayerDirty[2] = false;
            opt.pixLayerDirty[3] = false;
            opt.pixLayerHasContent[0] = false;
            opt.pixLayerHasContent[1] = false;
            opt.pixLayerHasContent[2] = false;
            opt.pixLayerHasContent[3] = false;
            return;
        }

        opt.anyPixLayerDirty = true;
        if (opt.pixDrawPrimsHooked)
        {
            opt.pixLayerHasContent[0] = false;
            opt.pixLayerHasContent[1] = false;
            opt.pixLayerHasContent[2] = false;
            opt.pixLayerHasContent[3] = false;
        }
        else
        {
            opt.pixLayerHasContent[0] = true;
            opt.pixLayerHasContent[1] = true;
            opt.pixLayerHasContent[2] = true;
            opt.pixLayerHasContent[3] = true;
        }

        orig(self, mainOrig);
    }

    private static void OnPixDrawPrimsToRt<TRt, TList, TQueue>(
        Action<TRt, TList, TQueue> orig,
        TRt renderTarget,
        TList pixelPrimitives,
        TQueue manualDrawActions)
    {
        LuminanceCoreOptimizer? opt = active;
        if (opt is null)
        {
            orig(renderTarget, pixelPrimitives, manualDrawActions);
            return;
        }

        int layerIdx = opt.IdentifyPixLayerByRawTarget(renderTarget);
        int primCount = (pixelPrimitives as ICollection)?.Count ?? 1;
        int queueCount = (manualDrawActions as ICollection)?.Count ?? 1;
        bool hasItems = primCount > 0 || queueCount > 0;

        if (layerIdx >= 0)
        {
            if (hasItems)
            {
                opt.pixLayerHasContent[layerIdx] = true;
                opt.pixLayerDirty[layerIdx] = true;
                orig(renderTarget, pixelPrimitives, manualDrawActions);
                return;
            }

            if (!opt.pixLayerDirty[layerIdx])
            {
                opt.pixLayerHasContent[layerIdx] = false;
                opt.prof.RecordPixSkipRt();
                return;
            }

            // One-time clear for this layer only
            orig(renderTarget, pixelPrimitives, manualDrawActions);
            opt.pixLayerDirty[layerIdx] = false;
            opt.pixLayerHasContent[layerIdx] = false;
            return;
        }

        orig(renderTarget, pixelPrimitives, manualDrawActions);
    }

    private static void OnPixDrawTargetScaled<TMrt>(Action<TMrt> orig, TMrt target)
    {
        LuminanceCoreOptimizer? opt = active;
        if (opt is null || !opt.pixDrawToTargetsHooked)
        {
            orig(target);
            return;
        }

        int layerIdx = opt.IdentifyPixLayerByManagedTarget(target);
        if (layerIdx >= 0 && !opt.pixLayerHasContent[layerIdx])
        {
            opt.prof.RecordPixSkipBlit();
            return;
        }

        orig(target);
    }

    private static TParticle OnParticleSpawn<TParticle>(Func<TParticle, TParticle> orig, TParticle self)
    {
        LuminanceCoreOptimizer? opt = active;
        if (opt is null || self is null || Main.dedServ)
            return orig(self);

        if (opt.ShouldBlockLuminanceParticle(self))
        {
            opt.prof.RecordPrtBlocked();
            return self;
        }

        return orig(self);
    }

    private static void OnPrepareMetaballTargets<TMgr>(Action<TMgr> orig, TMgr self)
    {
        LuminanceCoreOptimizer? opt = active;
        if (opt is null || Main.gameMenu)
        {
            orig(self);
            return;
        }

        int stride = opt.GetMetaballFrameStride();
        if (stride > 1)
        {
            int c = unchecked(++opt.metaballFrameCounter);
            if (c % stride != 0)
            {
                opt.prof.RecordMbSkipPrepare();
                return;
            }
        }

        orig(self);
    }

    private static void OnMetaballCreate7<TMb>(
        Action<TMb, Vector2, Vector2, float, float, float, float, float> orig,
        TMb self,
        Vector2 spawnPosition,
        Vector2 velocity,
        float size,
        float extra0,
        float extra1,
        float extra2,
        float extra3)
    {
        LuminanceCoreOptimizer? opt = active;
        if (opt is not null && self is not null && opt.ShouldBlockMetaballSpawn(self))
        {
            opt.prof.RecordMbBlocked();
            return;
        }

        orig(self, spawnPosition, velocity, size, extra0, extra1, extra2, extra3);
    }

    private static void OnMetaballCreate1<TMb, TInst>(
        Action<TMb, TInst> orig,
        TMb self,
        TInst instance)
    {
        LuminanceCoreOptimizer? opt = active;
        if (opt is not null && self is not null && opt.ShouldBlockMetaballSpawn(self))
        {
            opt.prof.RecordMbBlocked();
            return;
        }

        orig(self, instance);
    }

    private static void OnApplyScreenFilters(
        Action<RenderTarget2D, RenderTarget2D, RenderTarget2D, Color> orig,
        RenderTarget2D finalTexture,
        RenderTarget2D screenTarget1,
        RenderTarget2D screenTarget2,
        Color clearColor)
    {
        LuminanceCoreOptimizer? opt = active;
        if (opt is null)
        {
            orig(finalTexture, screenTarget1, screenTarget2, clearColor);
            return;
        }

        if (opt.PreprocessAndCheckSkipFilters())
            return;

        orig(finalTexture, screenTarget1, screenTarget2, clearColor);
    }

    // ==================== HELPERS ====================

    private bool HasAnyPixelatedPrimitives()
    {
        Type? iface = pixelRendererInterface;
        if (iface is null)
            return true;

        Projectile[]? projs = Main.projectile;
        if (projs is not null)
        {
            int limit = Math.Min(Main.maxProjectiles, projs.Length);
            for (int i = 0; i < limit; i++)
            {
                Projectile? p = projs[i];
                if (p is not null && p.active)
                {
                    object? mp = p.ModProjectile;
                    if (mp is not null && iface.IsInstanceOfType(mp))
                        return true;
                }
            }
        }

        NPC[]? npcs = Main.npc;
        if (npcs is not null)
        {
            int limit = Math.Min(Main.maxNPCs, npcs.Length);
            for (int i = 0; i < limit; i++)
            {
                NPC? n = npcs[i];
                if (n is not null && n.active)
                {
                    object? mn = n.ModNPC;
                    if (mn is not null && iface.IsInstanceOfType(mn))
                        return true;
                }
            }
        }

        if (pixCustomActionsField?.GetValue(null) is IDictionary dict && dict.Count > 0)
        {
            foreach (object? val in dict.Values)
            {
                if (val is ICollection q && q.Count > 0)
                    return true;
            }
        }

        return false;
    }

    private int IdentifyPixLayerByManagedTarget(object? mrt)
    {
        if (mrt is null)
            return -1;

        if (ReferenceEquals(mrt, pixTargetBeforeNpcsField?.GetValue(null))) return 0;
        if (ReferenceEquals(mrt, pixTargetAfterNpcsField?.GetValue(null))) return 1;
        if (ReferenceEquals(mrt, pixTargetBeforeProjsField?.GetValue(null))) return 2;
        if (ReferenceEquals(mrt, pixTargetAfterProjsField?.GetValue(null))) return 3;
        return -1;
    }

    private int IdentifyPixLayerByRawTarget(object? rawRt)
    {
        if (rawRt is null || managedRtRawField is null)
            return -1;

        if (MatchesRawTarget(pixTargetBeforeNpcsField, rawRt)) return 0;
        if (MatchesRawTarget(pixTargetAfterNpcsField, rawRt)) return 1;
        if (MatchesRawTarget(pixTargetBeforeProjsField, rawRt)) return 2;
        if (MatchesRawTarget(pixTargetAfterProjsField, rawRt)) return 3;
        return -1;
    }

    private bool MatchesRawTarget(FieldInfo? mrtField, object rawRt)
    {
        object? mrt = mrtField?.GetValue(null);
        if (mrt is null)
            return false;

        if (managedRtIsUninitializedProp is not null && (bool)(managedRtIsUninitializedProp.GetValue(mrt) ?? true))
            return false;

        return ReferenceEquals(managedRtRawField!.GetValue(mrt), rawRt);
    }

    private bool ShouldBlockLuminanceParticle(object particle)
    {
        int thermal = gov.State;
        int cap = cfg.MaxLuminanceParticles;

        if (thermal >= WotgThermalGovernor.StateHot)
            cap = Math.Max(80, (int)(cap * 0.42f));
        else if (thermal == WotgThermalGovernor.StateWarm)
            cap = Math.Max(110, (int)(cap * 0.65f));
        else if (gov.IsBossActive && !cfg.IsQuality)
            cap = Math.Max(140, (int)(cap * 0.80f));

        if (activeParticlesList is not null && activeParticlesList.Count >= cap)
            return true;

        // Off-screen pre-spawn cull (zero-alloc via compiled getter)
        if (particlePositionGetter is not null && !Main.gameMenu)
        {
            Vector2 pos = particlePositionGetter(particle);
            float margin = (cfg.IsUltra || thermal >= WotgThermalGovernor.StateHot) ? 160f : 260f;
            float left = Main.screenPosition.X - margin;
            float top = Main.screenPosition.Y - margin;
            float right = Main.screenPosition.X + Main.screenWidth + margin;
            float bottom = Main.screenPosition.Y + Main.screenHeight + margin;

            if (pos.X < left || pos.X > right || pos.Y < top || pos.Y > bottom)
                return true;
        }

        // Deterministic stride thinning under load or ultra low-tier preset
        int seq = Interlocked.Increment(ref prtSpawnCounter);
        if (cfg.IsUltra && (thermal >= WotgThermalGovernor.StateWarm || gov.IsBossActive))
            return (seq % 3) != 0;

        if (thermal >= WotgThermalGovernor.StateHot || (thermal == WotgThermalGovernor.StateWarm && gov.IsBossActive))
            return (seq & 1) != 0;

        if (thermal == WotgThermalGovernor.StateWarm || (cfg.IsUltra && gov.IsBulletHell))
            return (seq % 3) == 0;

        return false;
    }

    private int GetMetaballFrameStride()
    {
        int thermal = gov.State;
        if (cfg.MetaballHz <= 20)
            return 3;

        if (cfg.MetaballHz <= 30)
        {
            if (cfg.IsUltra && thermal >= WotgThermalGovernor.StateHot)
                return 3;
            return 2;
        }

        // 60 Hz quality mode still steps down to 30 Hz only if device actually hits HOT
        return thermal >= WotgThermalGovernor.StateHot ? 2 : 1;
    }

    private bool ShouldBlockMetaballSpawn(object metaball)
    {
        if (metaballActiveCountGetter is null)
            return false;

        int cap = cfg.MaxMetaballParticles;
        int thermal = gov.State;
        if (thermal >= WotgThermalGovernor.StateHot)
            cap = Math.Max(24, cap / 2);
        else if (thermal == WotgThermalGovernor.StateWarm)
            cap = Math.Max(36, (cap * 3) / 4);

        try
        {
            return metaballActiveCountGetter(metaball) >= cap;
        }
        catch
        {
            return false;
        }
    }

    private bool PreprocessAndCheckSkipFilters()
    {
        if (filterOpacityGetter is null)
            return false;

        EnsureFilterCache();
        List<FilterEntry>? list = cachedFilters;
        if (list is null || list.Count == 0)
            return false;

        int thermal = gov.State;
        string mode = cfg.ScreenFilterMode;
        bool suppressMinimal = string.Equals(mode, "minimal", StringComparison.OrdinalIgnoreCase)
            || (!string.Equals(mode, "full", StringComparison.OrdinalIgnoreCase) && thermal >= WotgThermalGovernor.StateHot);
        bool suppressWarm = !string.Equals(mode, "full", StringComparison.OrdinalIgnoreCase)
            && (thermal >= WotgThermalGovernor.StateWarm || (cfg.IsUltra && gov.IsBossActive));

        bool anyActiveOpacity = false;
        for (int i = 0; i < list.Count; i++)
        {
            FilterEntry e = list[i];
            float op = filterOpacityGetter(e.Filter);
            if (op <= 0f)
                continue;

            if (e.IsNoxusBoss && !e.IsGameplayEssential && (suppressMinimal || (suppressWarm && e.IsHeavyWarm)))
            {
                filterOpacitySetter?.Invoke(e.Filter, 0f);
                filterIsActiveSetter?.Invoke(e.Filter, false);
                prof.RecordFilterSuppressed();
                continue;
            }

            anyActiveOpacity = true;
        }

        if (anyActiveOpacity)
            return false;

        // Only skip orig if player gravity is normal (gravDir == -1f flips screen inside ApplyScreenFilters).
        Player[]? players = Main.player;
        int my = Main.myPlayer;
        if (players is not null && my >= 0 && my < players.Length && players[my] is not null && players[my].gravDir == -1f)
            return false;

        return true;
    }

    private void EnsureFilterCache()
    {
        if (shaderFiltersDictField is null)
            return;

        if (shaderHasLoadedProp is not null && !(bool)(shaderHasLoadedProp.GetValue(null) ?? false))
            return;

        if (shaderFiltersDictField.GetValue(null) is not IDictionary dict)
            return;

        if (cachedFilters is not null && dict.Count == cachedFilterSourceCount)
            return;

        List<FilterEntry> built = new(dict.Count);
        object? cosmicWater = null;
        foreach (DictionaryEntry de in dict)
        {
            if (de.Key is not string key || de.Value is null)
                continue;

            bool isNoxus = key.StartsWith("NoxusBoss.", StringComparison.OrdinalIgnoreCase);
            bool isEssential = isNoxus && ContainsAnyKeyword(key, EssentialFilterKeywords);
            bool isHeavyWarm = isNoxus && ContainsAnyKeyword(key, HeavyWarmFilterKeywords);

            built.Add(new FilterEntry(key, de.Value, isNoxus, isEssential, isHeavyWarm));
            if (string.Equals(key, "NoxusBoss.CosmicWaterShader", StringComparison.OrdinalIgnoreCase))
                cosmicWater = de.Value;
        }

        cachedFilters = built;
        cachedFilterSourceCount = dict.Count;
        cachedCosmicWaterFilter = cosmicWater;
    }

    private static bool ContainsAnyKeyword(string text, string[] keywords)
    {
        for (int i = 0; i < keywords.Length; i++)
        {
            if (text.IndexOf(keywords[i], StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    private static Assembly? FindAssembly(string simpleName)
    {
        Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < assemblies.Length; i++)
        {
            if (string.Equals(assemblies[i].GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                return assemblies[i];
        }
        return null;
    }

    private static Action<object>? CompileVoidZeroArgDelegateInvoker(Type delegateType)
    {
        MethodInfo? invoke = delegateType.GetMethod("Invoke");
        if (invoke is null || invoke.ReturnType != typeof(void) || invoke.GetParameters().Length != 0)
            return null;

        ParameterExpression pObj = Expression.Parameter(typeof(object), "d");
        UnaryExpression cast = Expression.Convert(pObj, delegateType);
        MethodCallExpression call = Expression.Call(cast, invoke);
        return Expression.Lambda<Action<object>>(call, pObj).Compile();
    }

    private static Func<object, T>? CompileFieldGetter<T>(Type ownerType, FieldInfo field)
    {
        ParameterExpression pObj = Expression.Parameter(typeof(object), "o");
        MemberExpression access = Expression.Field(Expression.Convert(pObj, ownerType), field);
        return Expression.Lambda<Func<object, T>>(access, pObj).Compile();
    }

    private static Func<object, T>? CompilePropertyGetter<T>(Type ownerType, PropertyInfo prop)
    {
        MethodInfo? getter = prop.GetGetMethod(true);
        if (getter is null)
            return null;

        ParameterExpression pObj = Expression.Parameter(typeof(object), "o");
        MethodCallExpression call = Expression.Call(Expression.Convert(pObj, ownerType), getter);
        return Expression.Lambda<Func<object, T>>(call, pObj).Compile();
    }

    private static Action<object, T>? CompilePropertySetter<T>(Type ownerType, PropertyInfo prop)
    {
        MethodInfo? setter = prop.GetSetMethod(true);
        if (setter is null)
            return null;

        ParameterExpression pObj = Expression.Parameter(typeof(object), "o");
        ParameterExpression pVal = Expression.Parameter(typeof(T), "v");
        MethodCallExpression call = Expression.Call(Expression.Convert(pObj, ownerType), setter, pVal);
        return Expression.Lambda<Action<object, T>>(call, pObj, pVal).Compile();
    }
}
