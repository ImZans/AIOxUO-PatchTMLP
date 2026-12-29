#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.Graphics.Effects;
using Terraria.ModLoader;

using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Wotg;

/// <summary>
/// Tier 2 Resilient NoxusBoss (Wrath of the Gods) Optimizers.
/// Every hook and reflection target is isolated in its own try/catch so version drift
/// between public v1.2.24 and live Steam Workshop v1.2.31+ never causes crashes:
/// 1. CosmicBackgroundSystem VRAM/RAM Downscaler (3072x3072 Single MSAA 2x -> 512/1024).
/// 2. TileTargetManagers (RecordTiles + RecordLiquids) smart/off skip.
/// 3. FastParticleSystem static index buffer cache, empty-skip, vertex cadence, spawn thinning.
/// 4. MistRenderingSystem 20-step raymarcher cadence/off guard.
/// 5. ArbitraryScreenDistortionSystem 2x RT guard with leak-free queue draining.
/// 6. ItemPreRenderer DoDraw RT cadence guard with zero-alloc orig_DoDraw invoker.
/// 7. NamelessDeitySkyTargetManager DownscaleFactor + Dimension/Code sky RT cadence.
/// 8. Auto-discovered NoxusBoss CustomSky adaptive/off bypass.
/// 9. WoTGConfig auto-tuning (VisualOverlayIntensity, ScreenShatterEffects) + clean restore.
/// 10. 4-tick GPU-fence RenderTarget2D leak guard across NoxusBoss static RT fields.
/// </summary>
internal sealed class WotgSystemsOptimizer
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class FastSysState
    {
        internal object? LastIndexBuffer;
        internal object? LastVertexBuffer;
        internal int FrameCounter;
    }

    private sealed class TrackedRtField
    {
        internal readonly FieldInfo Field;
        internal RenderTarget2D? LastSeen;

        internal TrackedRtField(FieldInfo field, RenderTarget2D? initial)
        {
            Field = field;
            LastSeen = initial;
        }
    }

    private readonly struct PendingDisposeRt
    {
        internal readonly RenderTarget2D Target;
        internal readonly ulong DisposeAtTick;

        internal PendingDisposeRt(RenderTarget2D target, ulong disposeAtTick)
        {
            Target = target;
            DisposeAtTick = disposeAtTick;
        }
    }

    private static WotgSystemsOptimizer? active;
    private static float[]? downscaledFractalData;
    private static int downscaledFractalSize;

    private readonly List<IDisposable> hooks = new();
    private WotgPerfConfig cfg = null!;
    private WotgThermalGovernor gov = null!;
    private WotgMicroProfiler prof = null!;
    private LuminanceCoreOptimizer lumOpt = null!;

    // Diagnostics
    internal int HooksAttempted { get; private set; }
    internal int HooksInstalled { get; private set; }
    internal int SkyHooksInstalled { get; private set; }
    internal bool CosmicDownscaled { get; private set; }
    internal string CosmicStatus { get; private set; } = "pending";
    internal int LeakedRtDisposed { get; private set; }
    internal List<string> MissedHooks { get; } = new();

    // 1. CosmicBackgroundSystem VRAM/RAM downscaler state
    private Type? cosmicBgType;
    private PropertyInfo? cosmicHasLoadedProp;
    private PropertyInfo? cosmicFractalProp;
    private FieldInfo? cosmicDataField;
    private PropertyInfo? mrtInitActionProp;
    private FieldInfo? mrtRawTargetField;
    private PropertyInfo? mrtWaitingInitProp;
    private PropertyInfo? mrtIsDisposedProp;
    private PropertyInfo? mrtTimeSinceUsageProp;
    private MethodInfo? mrtRecreateMethod;
    private int cosmicReadyTicks;
    private bool cosmicAttempted;

    // 2. TileTargetManagers consumer checks
    private PropertyInfo? tileDistortInUseProp;
    private PropertyInfo? genesisEffectActiveProp;
    private PropertyInfo? permafrostImpactsProp;
    private Func<Array, bool>? permafrostHasActiveImpact;
    private int tileTargetFrameCounter;
    private int liquidTargetFrameCounter;

    // 3. FastParticleSystem state
    private readonly ConditionalWeakTable<object, FastSysState> fastSysStates = new();
    private FieldInfo? fastParticlesField;
    private FieldInfo? fastIndexDataField;
    private FieldInfo? fastVertexDataField;
    private FieldInfo? fastMaxParticlesField;
    private Func<Array, bool>? fastHasAnyActive;
    private int fastSpawnSeq;

    // 4. MistRenderingSystem state
    private int mistFrameCounter;

    // 5. ArbitraryScreenDistortionSystem queues
    private FieldInfo? distortQueueField;
    private FieldInfo? distortExclQueueField;
    private MethodInfo? queueClearMethod;

    // 6. ItemPreRenderer state
    private Action<object, Main, object>? mainDoDrawOrigInvoker;
    private int itemPreFrameCounter;

    // 7. Nameless Deity / Code sky RTs
    private PropertyInfo? namelessSkyTargetProp;
    private PropertyInfo? namelessDimTargetProp;
    private bool skyTargetsResizedOnce;
    private int skyRtFrameCounter;
    private int dimRtFrameCounter;
    private int codeRtFrameCounter;

    // 9. WoTGConfig restore state
    private object? wotgConfigInstance;
    private PropertyInfo? wotgOverlayProp;
    private PropertyInfo? wotgShatterProp;
    private bool wotgConfigModified;
    private float origWotgOverlay;
    private bool origWotgShatter;

    // 10. Static RenderTarget2D leak guard
    private readonly List<TrackedRtField> trackedRtFields = new();
    private readonly Queue<PendingDisposeRt> pendingRtDisposals = new();

    internal void Initialize(
        Assembly? wotgAsm,
        WotgPerfConfig config,
        WotgThermalGovernor governor,
        WotgMicroProfiler profiler,
        LuminanceCoreOptimizer luminanceOptimizer)
    {
        cfg = config;
        gov = governor;
        prof = profiler;
        lumOpt = luminanceOptimizer;
        active = this;

        if (wotgAsm is null)
            return;

        ResolveCosmicBackground(wotgAsm);
        InstallTileTargetHooks(wotgAsm);
        InstallFastParticleHooks(wotgAsm);
        InstallMistHooks(wotgAsm);
        InstallScreenDistortionHooks(wotgAsm);
        InstallItemPreRendererHook(wotgAsm);
        InstallBossSkyRtHooks(wotgAsm);
        InstallCustomSkyHooks(wotgAsm);
        ApplyWotgConfig(wotgAsm);

        if (cfg.FixRenderTargetLeak)
            DiscoverStaticRenderTargets(wotgAsm);
    }

    internal void TickMainThread(ulong tickCounter)
    {
        if (!cosmicAttempted && cfg.CosmicFractalSize > 0 && cfg.CosmicFractalSize < 3072)
            TryDownscaleCosmicFractal();

        if (!skyTargetsResizedOnce && cfg.NamelessSkyScale < 0.55f && tickCounter > 60UL && !Main.gameMenu)
            TryResizeNamelessSkyTargetsOnce();

        if (cfg.FixRenderTargetLeak && (tickCounter % 15UL) == 0UL)
            StepRenderTargetLeakGuard(tickCounter);
    }

    internal void ResetWorldState()
    {
        tileTargetFrameCounter = 0;
        liquidTargetFrameCounter = 0;
        mistFrameCounter = 0;
        itemPreFrameCounter = 0;
        skyRtFrameCounter = 0;
        dimRtFrameCounter = 0;
        codeRtFrameCounter = 0;
        fastSpawnSeq = 0;
    }

    internal void Dispose()
    {
        active = null;
        for (int i = hooks.Count - 1; i >= 0; i--)
        {
            try { hooks[i].Dispose(); } catch { }
        }
        hooks.Clear();

        RestoreWotgConfig();

        while (pendingRtDisposals.Count > 0)
        {
            PendingDisposeRt item = pendingRtDisposals.Dequeue();
            try
            {
                if (!item.Target.IsDisposed)
                    item.Target.Dispose();
            }
            catch { }
        }
        trackedRtFields.Clear();
    }

    // ==================== 1. COSMIC BACKGROUND VRAM/RAM DOWNSCALER ====================

    private void ResolveCosmicBackground(Assembly wotgAsm)
    {
        if (cfg.CosmicFractalSize <= 0 || cfg.CosmicFractalSize >= 3072)
        {
            CosmicStatus = "native(3072)";
            cosmicAttempted = true;
            return;
        }

        cosmicBgType = FindTypeBySuffix(wotgAsm, "CosmicBackgroundSystem");
        if (cosmicBgType is null)
        {
            CosmicStatus = "not_found";
            cosmicAttempted = true;
            return;
        }

        cosmicHasLoadedProp = cosmicBgType.GetProperty("HasLoaded", AnyFlags);
        cosmicFractalProp = cosmicBgType.GetProperty("KalisetFractal", AnyFlags);
        cosmicDataField = cosmicBgType.GetField("kalisetData", AnyFlags);

        Type? mrtType = cosmicFractalProp?.PropertyType;
        if (mrtType is not null)
        {
            mrtInitActionProp = mrtType.GetProperty("InitializationAction", AnyFlags);
            mrtRawTargetField = mrtType.GetField("target", AnyFlags);
            mrtWaitingInitProp = mrtType.GetProperty("WaitingForFirstInitialization", AnyFlags);
            mrtIsDisposedProp = mrtType.GetProperty("IsDisposed", AnyFlags);
            mrtTimeSinceUsageProp = mrtType.GetProperty("TimeSinceLastUsage", AnyFlags);
            mrtRecreateMethod = mrtType.GetMethod("Recreate", AnyFlags, null, new[] { typeof(int), typeof(int) }, null);
        }
    }

    private void TryDownscaleCosmicFractal()
    {
        if (cosmicHasLoadedProp is null || cosmicFractalProp is null || cosmicDataField is null || mrtRawTargetField is null)
        {
            cosmicAttempted = true;
            CosmicStatus = "missing_members";
            return;
        }

        try
        {
            bool loaded = (bool)(cosmicHasLoadedProp.GetValue(null) ?? false);
            if (!loaded)
                return;

            // Wait 30 ticks (~0.5s) after HasLoaded so CosmicBackgroundSystem's queued
            // main-thread SetData(kalisetData) finishes cleanly before we swap.
            cosmicReadyTicks++;
            if (cosmicReadyTicks < 30)
                return;

            cosmicAttempted = true;

            object? mrt = cosmicFractalProp.GetValue(null);
            if (mrt is null || Main.instance?.GraphicsDevice is null)
            {
                CosmicStatus = "null_rt_or_gd";
                return;
            }

            if (cosmicDataField.GetValue(null) is not float[] srcData || srcData.Length < 4)
            {
                CosmicStatus = "no_data";
                return;
            }

            int srcSide = (int)Math.Round(Math.Sqrt(srcData.Length));
            int dstSide = Math.Clamp(cfg.CosmicFractalSize, 256, 2048);
            if (srcSide * srcSide != srcData.Length || dstSide >= srcSide)
            {
                CosmicStatus = $"skip({srcSide}->{dstSide})";
                return;
            }

            // Stride-sample 3072x3072 float fractal down to dstSide x dstSide (e.g. 512 or 1024).
            float[] smallData = new float[dstSide * dstSide];
            for (int y = 0; y < dstSide; y++)
            {
                int sy = (int)((long)y * srcSide / dstSide);
                int srcRow = sy * srcSide;
                int dstRow = y * dstSide;
                for (int x = 0; x < dstSide; x++)
                {
                    int sx = (int)((long)x * srcSide / dstSide);
                    smallData[dstRow + x] = srcData[srcRow + sx];
                }
            }

            // Allocate and test-upload the new lightweight RT FIRST before touching/disposing old RT.
            RenderTarget2D smallRt = new(
                Main.instance.GraphicsDevice,
                dstSide,
                dstSide,
                false,
                SurfaceFormat.Single,
                DepthFormat.None,
                0,
                RenderTargetUsage.PreserveContents);

            try
            {
                smallRt.SetData(smallData);
            }
            catch
            {
                smallRt.Dispose();
                throw;
            }

            downscaledFractalData = smallData;
            downscaledFractalSize = dstSide;

            // Swap InitializationAction so any future GraphicsDevice reset recreates the downscaled RT.
            if (mrtInitActionProp is not null)
            {
                MethodInfo? initSetter = mrtInitActionProp.GetSetMethod(true);
                if (initSetter is not null)
                {
                    MethodInfo factory = typeof(WotgSystemsOptimizer)
                        .GetMethod(nameof(CreateDownscaledFractalTarget), BindingFlags.Static | BindingFlags.NonPublic)!;
                    Delegate initDel = Delegate.CreateDelegate(mrtInitActionProp.PropertyType, factory);
                    initSetter.Invoke(mrt, new object[] { initDel });
                }
            }

            // Replace static kalisetData array (frees ~33-36 MB managed RAM).
            cosmicDataField.SetValue(null, smallData);

            // Swap raw RenderTarget2D inside ManagedRenderTarget and safely dispose the old 3072x3072 2x MSAA RT (~100 MB VRAM!).
            RenderTarget2D? oldRt = mrtRawTargetField.GetValue(mrt) as RenderTarget2D;
            mrtRawTargetField.SetValue(mrt, smallRt);
            mrtWaitingInitProp?.GetSetMethod(true)?.Invoke(mrt, new object[] { false });
            mrtIsDisposedProp?.GetSetMethod(true)?.Invoke(mrt, new object[] { false });
            mrtTimeSinceUsageProp?.GetSetMethod(true)?.Invoke(mrt, new object[] { 0 });

            if (oldRt is not null && !ReferenceEquals(oldRt, smallRt) && !oldRt.IsDisposed)
                oldRt.Dispose();

            CosmicDownscaled = true;
            double ramSavedMb = (srcData.Length - smallData.Length) * 4.0 / (1024.0 * 1024.0);
            CosmicStatus = $"{srcSide}->{dstSide}(RAM-{ramSavedMb:F1}MB,VRAM~-95MB)";
        }
        catch (Exception ex)
        {
            CosmicStatus = $"fallback({ex.GetType().Name})";
        }
    }

    private static RenderTarget2D CreateDownscaledFractalTarget(int screenWidth, int screenHeight)
    {
        int size = downscaledFractalSize > 0 ? downscaledFractalSize : 512;
        RenderTarget2D rt = new(
            Main.instance.GraphicsDevice,
            size,
            size,
            false,
            SurfaceFormat.Single,
            DepthFormat.None,
            0,
            RenderTargetUsage.PreserveContents);

        float[]? data = downscaledFractalData;
        if (data is not null && data.Length == size * size)
            rt.SetData(data);

        return rt;
    }

    // ==================== 2. TILE TARGET MANAGERS ====================

    private void InstallTileTargetHooks(Assembly wotgAsm)
    {
        Type? tileMgrType = FindTypeBySuffix(wotgAsm, "TileTargetManagers");
        if (tileMgrType is null)
            return;

        Type? tileDistortType = FindTypeBySuffix(wotgAsm, "TileDistortionSystem");
        tileDistortInUseProp = tileDistortType?.GetProperty("EffectInUse", AnyFlags);

        Type? genesisType = FindTypeBySuffix(wotgAsm, "GenesisVisualsSystem");
        genesisEffectActiveProp = genesisType?.GetProperty("EffectActive", AnyFlags);

        Type? permafrostType = FindTypeBySuffix(wotgAsm, "PermafrostTileProtectionVisualSystem");
        permafrostImpactsProp = permafrostType?.GetProperty("Impacts", AnyFlags);
        if (permafrostImpactsProp is not null && permafrostImpactsProp.PropertyType.IsArray)
        {
            Type? elemType = permafrostImpactsProp.PropertyType.GetElementType();
            FieldInfo? lifeRatioField = elemType?.GetField("LifetimeRatio", AnyFlags);
            if (elemType is not null && lifeRatioField is not null && lifeRatioField.FieldType == typeof(float))
                permafrostHasActiveImpact = CompilePermafrostImpactScanner(elemType, lifeRatioField);
        }

        InstallVoidInstanceHook(tileMgrType, "RecordTiles", nameof(OnRecordTiles), "TileTargetManagers.RecordTiles");
        InstallVoidInstanceHook(tileMgrType, "RecordLiquids", nameof(OnRecordLiquids), "TileTargetManagers.RecordLiquids");
    }

    // ==================== 3. FAST PARTICLE SYSTEM ====================

    private void InstallFastParticleHooks(Assembly wotgAsm)
    {
        Type? fastType = FindTypeBySuffix(wotgAsm, "FastParticleSystem");
        if (fastType is null)
            return;

        fastParticlesField = fastType.GetField("particles", AnyFlags);
        fastIndexDataField = fastType.GetField("indexData", AnyFlags);
        fastVertexDataField = fastType.GetField("vertexData", AnyFlags);
        fastMaxParticlesField = fastType.GetField("MaxParticles", AnyFlags);

        if (fastParticlesField is not null && fastParticlesField.FieldType.IsArray)
        {
            Type? elemType = fastParticlesField.FieldType.GetElementType();
            FieldInfo? activeField = elemType?.GetField("Active", AnyFlags);
            if (elemType is not null && activeField is not null && activeField.FieldType == typeof(bool))
                fastHasAnyActive = CompileBoolFieldArrayScanner(elemType, activeField);
        }

        InstallVoidInstanceHook(fastType, "PopulateIndexBuffer", nameof(OnFastPopulateIndexBuffer), "FastParticleSystem.PopulateIndexBuffer");
        InstallVoidInstanceHook(fastType, "PopulateVertexBuffer", nameof(OnFastPopulateVertexBuffer), "FastParticleSystem.PopulateVertexBuffer");
        InstallVoidInstanceHook(fastType, "RenderAll", nameof(OnFastRenderAll), "FastParticleSystem.RenderAll");

        // Hook 5-arg CreateNew(Vector2, Vector2, Vector2, Color, float) — 4-arg forwards to it.
        HooksAttempted++;
        try
        {
            MethodInfo? createNew5 = fastType.GetMethod(
                "CreateNew",
                AnyFlags,
                null,
                new[] { typeof(Vector2), typeof(Vector2), typeof(Vector2), typeof(Color), typeof(float) },
                null);
            if (createNew5 is not null && !createNew5.IsStatic)
            {
                MethodInfo closed = typeof(WotgSystemsOptimizer)
                    .GetMethod(nameof(OnFastCreateNew), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(fastType);
                Type origType = typeof(Action<,,,,,>).MakeGenericType(
                    fastType, typeof(Vector2), typeof(Vector2), typeof(Vector2), typeof(Color), typeof(float));
                Type hookType = typeof(Action<,,,,,,>).MakeGenericType(
                    origType, fastType, typeof(Vector2), typeof(Vector2), typeof(Vector2), typeof(Color), typeof(float));
                Delegate detour = Delegate.CreateDelegate(hookType, closed);
                hooks.Add(RuntimeHookHelper.Create(createNew5, detour));
                HooksInstalled++;
            }
            else
            {
                MissedHooks.Add("FastParticleSystem.CreateNew(5)");
            }
        }
        catch (Exception ex)
        {
            MissedHooks.Add($"FastParticleSystem.CreateNew({ex.GetType().Name})");
        }
    }

    // ==================== 4. MIST RAYMARCHING SYSTEM ====================

    private void InstallMistHooks(Assembly wotgAsm)
    {
        Type? mistType = FindTypeBySuffix(wotgAsm, "MistRenderingSystem");
        if (mistType is null)
            return;

        InstallVoidInstanceHook(mistType, "UpdateMistTargetWrapper", nameof(OnUpdateMistTarget), "MistRenderingSystem.UpdateMistTargetWrapper");

        HooksAttempted++;
        try
        {
            MethodInfo? drawMist = mistType.GetMethod("DrawMistTargetToScreen", AnyFlags);
            if (drawMist is not null && !drawMist.IsStatic && drawMist.GetParameters().Length == 1)
            {
                Type gtType = drawMist.GetParameters()[0].ParameterType;
                MethodInfo closed = typeof(WotgSystemsOptimizer)
                    .GetMethod(nameof(OnDrawMistTarget), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(mistType, gtType);
                Type origType = typeof(Action<,>).MakeGenericType(mistType, gtType);
                Type hookType = typeof(Action<,,>).MakeGenericType(origType, mistType, gtType);
                Delegate detour = Delegate.CreateDelegate(hookType, closed);
                hooks.Add(RuntimeHookHelper.Create(drawMist, detour));
                HooksInstalled++;
            }
            else
            {
                MissedHooks.Add("MistRenderingSystem.DrawMistTargetToScreen");
            }
        }
        catch (Exception ex)
        {
            MissedHooks.Add($"MistRenderingSystem.Draw({ex.GetType().Name})");
        }
    }

    // ==================== 5. ARBITRARY SCREEN DISTORTION ====================

    private void InstallScreenDistortionHooks(Assembly wotgAsm)
    {
        Type? distType = FindTypeBySuffix(wotgAsm, "ArbitraryScreenDistortionSystem");
        if (distType is null)
            return;

        distortQueueField = distType.GetField("distortionActionQueue", AnyFlags);
        distortExclQueueField = distType.GetField("distortionExclusionActionQueue", AnyFlags);
        queueClearMethod = distortQueueField?.FieldType.GetMethod("Clear", AnyFlags, null, Type.EmptyTypes, null);

        InstallVoidInstanceHook(distType, "UpdateTargets", nameof(OnUpdateDistortionTargets), "ArbitraryScreenDistortionSystem.UpdateTargets");
    }

    // ==================== 6. ITEM PRE-RENDERER (ON MAIN.DODRAW) ====================

    private void InstallItemPreRendererHook(Assembly wotgAsm)
    {
        Type? itemPreType = FindTypeBySuffix(wotgAsm, "ItemPreRenderer");
        if (itemPreType is null)
            return;

        HooksAttempted++;
        try
        {
            MethodInfo? upd = itemPreType.GetMethod("UpdateItemRenders", AnyFlags);
            if (upd is not null && upd.IsStatic)
            {
                ParameterInfo[] ps = upd.GetParameters();
                if (ps.Length == 3 && typeof(Delegate).IsAssignableFrom(ps[0].ParameterType) && ps[1].ParameterType == typeof(Main))
                {
                    Type origDrawType = ps[0].ParameterType;
                    Type gtType = ps[2].ParameterType;
                    mainDoDrawOrigInvoker = CompileDoDrawOrigInvoker(origDrawType, gtType);
                    if (mainDoDrawOrigInvoker is not null)
                    {
                        MethodInfo closed = typeof(WotgSystemsOptimizer)
                            .GetMethod(nameof(OnUpdateItemRenders), BindingFlags.Static | BindingFlags.NonPublic)!
                            .MakeGenericMethod(origDrawType, gtType);
                        Type origType = typeof(Action<,,>).MakeGenericType(origDrawType, typeof(Main), gtType);
                        Type hookType = typeof(Action<,,,>).MakeGenericType(origType, origDrawType, typeof(Main), gtType);
                        Delegate detour = Delegate.CreateDelegate(hookType, closed);
                        hooks.Add(RuntimeHookHelper.Create(upd, detour));
                        HooksInstalled++;
                    }
                    else
                    {
                        MissedHooks.Add("ItemPreRenderer.UpdateItemRenders(invoker)");
                    }
                }
                else
                {
                    MissedHooks.Add("ItemPreRenderer.UpdateItemRenders(sig)");
                }
            }
            else
            {
                MissedHooks.Add("ItemPreRenderer.UpdateItemRenders");
            }
        }
        catch (Exception ex)
        {
            MissedHooks.Add($"ItemPreRenderer({ex.GetType().Name})");
        }
    }

    // ==================== 7. NAMELESS DEITY & CODE SKY TARGETS ====================

    private void InstallBossSkyRtHooks(Assembly wotgAsm)
    {
        Type? skyMgrType = FindTypeBySuffix(wotgAsm, "NamelessDeitySkyTargetManager");
        if (skyMgrType is not null)
        {
            namelessSkyTargetProp = skyMgrType.GetProperty("SkyTarget", AnyFlags);

            HooksAttempted++;
            try
            {
                PropertyInfo? downscaleProp = skyMgrType.GetProperty("DownscaleFactor", AnyFlags);
                MethodInfo? getter = downscaleProp?.GetGetMethod(true);
                if (getter is not null && getter.IsStatic && getter.ReturnType == typeof(float))
                {
                    Delegate detour = (Func<Func<float>, float>)OnGetNamelessDownscaleFactor;
                    hooks.Add(RuntimeHookHelper.Create(getter, detour));
                    HooksInstalled++;
                }
                else
                {
                    MissedHooks.Add("NamelessDeitySkyTargetManager.DownscaleFactor");
                }
            }
            catch (Exception ex)
            {
                MissedHooks.Add($"NamelessDownscale({ex.GetType().Name})");
            }

            InstallVoidInstanceHook(skyMgrType, "UpdateSkyTargetWrapper", nameof(OnUpdateNamelessSkyTarget), "NamelessDeitySkyTargetManager.UpdateSkyTargetWrapper");
        }

        Type? dimGenType = FindTypeBySuffix(wotgAsm, "NamelessDeityDimensionSkyGenerator");
        if (dimGenType is not null)
        {
            namelessDimTargetProp = dimGenType.GetProperty("NamelessDeityDimensionTarget", AnyFlags);
            InstallVoidInstanceHook(dimGenType, "PrepareDimensionTarget", nameof(OnPrepareDimensionTarget), "NamelessDeityDimensionSkyGenerator.PrepareDimensionTarget");
        }

        Type? codeBgType = FindTypeBySuffix(wotgAsm, "CodeBackgroundManager");
        if (codeBgType is not null)
            InstallVoidInstanceHook(codeBgType, "UpdateCodeTarget", nameof(OnUpdateCodeTarget), "CodeBackgroundManager.UpdateCodeTarget");
    }

    private void TryResizeNamelessSkyTargetsOnce()
    {
        skyTargetsResizedOnce = true;
        if (mrtRecreateMethod is null || Main.screenWidth <= 0 || Main.screenHeight <= 0)
            return;

        int desiredW = (int)(Main.screenWidth * cfg.NamelessSkyScale) + 12;
        TryRecreateIfOversized(namelessSkyTargetProp?.GetValue(null), desiredW);
        TryRecreateIfOversized(namelessDimTargetProp?.GetValue(null), desiredW);
    }

    private void TryRecreateIfOversized(object? mrt, int maxExpectedW)
    {
        if (mrt is null || mrtRawTargetField is null || mrtRecreateMethod is null)
            return;

        try
        {
            if (mrtRawTargetField.GetValue(mrt) is RenderTarget2D raw && !raw.IsDisposed && raw.Width > maxExpectedW)
                mrtRecreateMethod.Invoke(mrt, new object[] { Main.screenWidth, Main.screenHeight });
        }
        catch { }
    }

    // ==================== 8. AUTO-DISCOVERED NOXUSBOSS CUSTOM SKIES ====================

    private void InstallCustomSkyHooks(Assembly wotgAsm)
    {
        Type[] types;
        try { types = wotgAsm.GetTypes(); }
        catch (ReflectionTypeLoadException rtle)
        {
            types = Array.FindAll(rtle.Types, t => t is not null)!;
        }
        catch { return; }

        Type[] drawSig = { typeof(SpriteBatch), typeof(float), typeof(float) };
        for (int i = 0; i < types.Length; i++)
        {
            Type t = types[i];
            if (t.IsAbstract || !typeof(CustomSky).IsAssignableFrom(t))
                continue;
            string ns = t.Namespace ?? string.Empty;
            if (!ns.StartsWith("NoxusBoss", StringComparison.Ordinal))
                continue;

            MethodInfo? draw = t.GetMethod("Draw", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly, null, drawSig, null);
            if (draw is null)
                continue;

            HooksAttempted++;
            try
            {
                MethodInfo closed = typeof(WotgSystemsOptimizer)
                    .GetMethod(nameof(OnCustomSkyDraw), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(t);
                Type origType = typeof(Action<,,,>).MakeGenericType(t, typeof(SpriteBatch), typeof(float), typeof(float));
                Type hookType = typeof(Action<,,,,>).MakeGenericType(origType, t, typeof(SpriteBatch), typeof(float), typeof(float));
                Delegate detour = Delegate.CreateDelegate(hookType, closed);
                hooks.Add(RuntimeHookHelper.Create(draw, detour));
                HooksInstalled++;
                SkyHooksInstalled++;
            }
            catch (Exception ex)
            {
                MissedHooks.Add($"CustomSky.{t.Name}({ex.GetType().Name})");
            }
        }
    }

    // ==================== 9. WOTG CONFIG AUTO-TUNING ====================

    private void ApplyWotgConfig(Assembly wotgAsm)
    {
        if (!cfg.OptimizeModConfigs || cfg.IsQuality)
            return;

        try
        {
            Type? wotgCfgType = FindTypeBySuffix(wotgAsm, "WoTGConfig");
            if (wotgCfgType is null)
                return;

            PropertyInfo? instProp = wotgCfgType.GetProperty("Instance", AnyFlags);
            object? inst = instProp?.GetValue(null);
            if (inst is null)
            {
                MethodInfo? getInst = typeof(ModContent).GetMethod(nameof(ModContent.GetInstance), BindingFlags.Public | BindingFlags.Static);
                if (getInst is not null && getInst.IsGenericMethodDefinition)
                    inst = getInst.MakeGenericMethod(wotgCfgType).Invoke(null, null);
            }
            if (inst is null)
                return;

            PropertyInfo? overlayProp = wotgCfgType.GetProperty("VisualOverlayIntensity", AnyFlags);
            PropertyInfo? shatterProp = wotgCfgType.GetProperty("ScreenShatterEffects", AnyFlags);

            wotgConfigInstance = inst;
            wotgOverlayProp = overlayProp;
            wotgShatterProp = shatterProp;

            if (overlayProp is not null && overlayProp.CanRead && overlayProp.CanWrite)
            {
                origWotgOverlay = (float)(overlayProp.GetValue(inst) ?? 0.5f);
                float desiredOverlay = cfg.IsUltra ? 0f : Math.Min(origWotgOverlay, 0.15f);
                overlayProp.SetValue(inst, desiredOverlay);
                wotgConfigModified = true;
            }

            if (shatterProp is not null && shatterProp.CanRead && shatterProp.CanWrite)
            {
                origWotgShatter = (bool)(shatterProp.GetValue(inst) ?? true);
                if (cfg.IsUltra && origWotgShatter)
                {
                    shatterProp.SetValue(inst, false);
                    wotgConfigModified = true;
                }
            }
        }
        catch { }
    }

    private void RestoreWotgConfig()
    {
        if (!wotgConfigModified || wotgConfigInstance is null)
            return;

        try
        {
            if (wotgOverlayProp is not null && wotgOverlayProp.CanWrite)
                wotgOverlayProp.SetValue(wotgConfigInstance, origWotgOverlay);
            if (wotgShatterProp is not null && wotgShatterProp.CanWrite)
                wotgShatterProp.SetValue(wotgConfigInstance, origWotgShatter);
        }
        catch { }

        wotgConfigModified = false;
    }

    // ==================== 10. 4-TICK RENDER TARGET LEAK GUARD ====================

    private void DiscoverStaticRenderTargets(Assembly wotgAsm)
    {
        Type[] types;
        try { types = wotgAsm.GetTypes(); }
        catch (ReflectionTypeLoadException rtle)
        {
            types = Array.FindAll(rtle.Types, t => t is not null)!;
        }
        catch { return; }

        for (int i = 0; i < types.Length; i++)
        {
            FieldInfo[] fields;
            try { fields = types[i].GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic); }
            catch { continue; }

            for (int f = 0; f < fields.Length; f++)
            {
                if (fields[f].FieldType != typeof(RenderTarget2D))
                    continue;

                try
                {
                    RenderTarget2D? current = fields[f].GetValue(null) as RenderTarget2D;
                    trackedRtFields.Add(new TrackedRtField(fields[f], current));
                }
                catch { }
            }
        }
    }

    private void StepRenderTargetLeakGuard(ulong tickCounter)
    {
        while (pendingRtDisposals.Count > 0 && pendingRtDisposals.Peek().DisposeAtTick <= tickCounter)
        {
            PendingDisposeRt item = pendingRtDisposals.Dequeue();
            try
            {
                if (!item.Target.IsDisposed)
                {
                    item.Target.Dispose();
                    LeakedRtDisposed++;
                }
            }
            catch { }
        }

        for (int i = 0; i < trackedRtFields.Count; i++)
        {
            TrackedRtField tr = trackedRtFields[i];
            try
            {
                RenderTarget2D? now = tr.Field.GetValue(null) as RenderTarget2D;
                if (!ReferenceEquals(now, tr.LastSeen))
                {
                    if (tr.LastSeen is not null && !tr.LastSeen.IsDisposed)
                        pendingRtDisposals.Enqueue(new PendingDisposeRt(tr.LastSeen, tickCounter + 4UL));
                    tr.LastSeen = now;
                }
            }
            catch { }
        }
    }

    // ==================== DETOURS (CLOSED STATIC GENERICS: Target == null) ====================

    private static void OnRecordTiles<T>(Action<T> orig, T self)
    {
        WotgSystemsOptimizer? opt = active;
        if (opt is null || Main.gameMenu || string.Equals(opt.cfg.TileTargetMode, "full", StringComparison.OrdinalIgnoreCase))
        {
            orig(self);
            return;
        }

        bool genesisActive = opt.IsGenesisActive();
        if (string.Equals(opt.cfg.TileTargetMode, "off", StringComparison.OrdinalIgnoreCase))
        {
            if (!genesisActive)
            {
                opt.prof.RecordTileTargetSkipped();
                return;
            }
            orig(self);
            return;
        }

        // smart mode: only capture TileTarget when an actual consumer is active!
        if (!genesisActive && !opt.IsTileDistortionActive() && !opt.HasPermafrostImpact())
        {
            opt.prof.RecordTileTargetSkipped();
            return;
        }

        if (opt.gov.State >= WotgThermalGovernor.StateWarm && (unchecked(++opt.tileTargetFrameCounter) & 1) != 0)
        {
            opt.prof.RecordTileTargetSkipped();
            return;
        }

        orig(self);
    }

    private static void OnRecordLiquids<T>(Action<T> orig, T self)
    {
        WotgSystemsOptimizer? opt = active;
        if (opt is null || Main.gameMenu || string.Equals(opt.cfg.TileTargetMode, "full", StringComparison.OrdinalIgnoreCase))
        {
            orig(self);
            return;
        }

        if (string.Equals(opt.cfg.TileTargetMode, "off", StringComparison.OrdinalIgnoreCase))
        {
            opt.prof.RecordTileTargetSkipped();
            return;
        }

        // smart mode: only capture LiquidTarget when CosmicWater or Permafrost Keep impact is active!
        if (!opt.lumOpt.IsCosmicWaterActive() && !opt.HasPermafrostImpact())
        {
            opt.prof.RecordTileTargetSkipped();
            return;
        }

        if (opt.gov.State >= WotgThermalGovernor.StateWarm && (unchecked(++opt.liquidTargetFrameCounter) & 1) != 0)
        {
            opt.prof.RecordTileTargetSkipped();
            return;
        }

        orig(self);
    }

    private static void OnFastPopulateIndexBuffer<T>(Action<T> orig, T self)
    {
        WotgSystemsOptimizer? opt = active;
        if (opt is null || self is null || opt.fastIndexDataField is null)
        {
            orig(self);
            return;
        }

        object? idxBuf = opt.fastIndexDataField.GetValue(self);
        if (idxBuf is not null)
        {
            bool disposed = (idxBuf as GraphicsResource)?.IsDisposed ?? false;
            FastSysState st = opt.fastSysStates.GetOrCreateValue(self);
            if (!disposed && ReferenceEquals(st.LastIndexBuffer, idxBuf))
            {
                opt.prof.RecordFastIndexCached();
                return;
            }

            orig(self);
            st.LastIndexBuffer = opt.fastIndexDataField.GetValue(self);
            return;
        }

        orig(self);
    }

    private static void OnFastRenderAll<T>(Action<T> orig, T self)
    {
        WotgSystemsOptimizer? opt = active;
        if (opt is null || self is null)
        {
            orig(self);
            return;
        }

        if (opt.fastParticlesField is not null && opt.fastHasAnyActive is not null)
        {
            if (opt.fastParticlesField.GetValue(self) is Array arr && !opt.fastHasAnyActive(arr))
            {
                opt.prof.RecordFastVertexSkipped();
                return;
            }
        }

        orig(self);
    }

    private static void OnFastPopulateVertexBuffer<T>(Action<T> orig, T self)
    {
        WotgSystemsOptimizer? opt = active;
        if (opt is null || self is null || string.Equals(opt.cfg.FastParticleMode, "cache_only", StringComparison.OrdinalIgnoreCase))
        {
            orig(self);
            return;
        }

        object? vtxBuf = opt.fastVertexDataField?.GetValue(self);
        bool vtxDisposed = (vtxBuf as GraphicsResource)?.IsDisposed ?? false;
        FastSysState st = opt.fastSysStates.GetOrCreateValue(self);
        if (vtxBuf is null || vtxDisposed || !ReferenceEquals(st.LastVertexBuffer, vtxBuf))
        {
            orig(self);
            object? afterBuf = opt.fastVertexDataField?.GetValue(self);
            if (afterBuf is not null && !((afterBuf as GraphicsResource)?.IsDisposed ?? false))
                st.LastVertexBuffer = afterBuf;
            return;
        }

        int stride = opt.GetFastVertexStride(self);
        if (stride > 1)
        {
            int c = unchecked(++st.FrameCounter);
            if (c % stride != 0)
            {
                opt.prof.RecordFastVertexSkipped();
                return;
            }
        }

        orig(self);
    }

    private static void OnFastCreateNew<T>(
        Action<T, Vector2, Vector2, Vector2, Color, float> orig,
        T self,
        Vector2 spawnPosition,
        Vector2 velocity,
        Vector2 size,
        Color color,
        float extraData)
    {
        WotgSystemsOptimizer? opt = active;
        if (opt is not null && self is not null && opt.ShouldThinFastParticleSpawn(self))
        {
            opt.prof.RecordFastSpawnThinned();
            return;
        }

        orig(self, spawnPosition, velocity, size, color, extraData);
    }

    private static void OnUpdateMistTarget<T>(Action<T> orig, T self)
    {
        WotgSystemsOptimizer? opt = active;
        if (opt is null || Main.gameMenu || string.Equals(opt.cfg.MistRaymarchMode, "full", StringComparison.OrdinalIgnoreCase))
        {
            orig(self);
            return;
        }

        if (opt.ShouldDisableMist())
        {
            opt.prof.RecordMistSkipped();
            return;
        }

        int stride = opt.gov.State >= WotgThermalGovernor.StateWarm ? 3 : 2;
        if (unchecked(++opt.mistFrameCounter) % stride != 0)
        {
            opt.prof.RecordMistSkipped();
            return;
        }

        orig(self);
    }

    private static void OnDrawMistTarget<T, TGameTime>(Action<T, TGameTime> orig, T self, TGameTime gameTime)
    {
        WotgSystemsOptimizer? opt = active;
        if (opt is not null && !Main.gameMenu && opt.ShouldDisableMist())
        {
            opt.prof.RecordMistSkipped();
            return;
        }

        orig(self, gameTime);
    }

    private static void OnUpdateDistortionTargets<T>(Action<T> orig, T self)
    {
        WotgSystemsOptimizer? opt = active;
        if (opt is null || Main.gameMenu || string.Equals(opt.cfg.ScreenDistortionMode, "full", StringComparison.OrdinalIgnoreCase))
        {
            orig(self);
            return;
        }

        bool skip = string.Equals(opt.cfg.ScreenDistortionMode, "off", StringComparison.OrdinalIgnoreCase)
            || opt.gov.State >= WotgThermalGovernor.StateHot
            || (opt.cfg.IsUltra && opt.gov.State >= WotgThermalGovernor.StateWarm);

        if (skip)
        {
            opt.DrainDistortionQueues();
            opt.prof.RecordDistortSkipped();
            return;
        }

        orig(self);
    }

    private static void OnUpdateItemRenders<TOrigDraw, TGameTime>(
        Action<TOrigDraw, Main, TGameTime> orig,
        TOrigDraw mainOrig,
        Main self,
        TGameTime gameTime)
    {
        WotgSystemsOptimizer? opt = active;
        if (opt is null || opt.mainDoDrawOrigInvoker is null)
        {
            orig(mainOrig, self, gameTime);
            return;
        }

        int stride = (opt.cfg.IsUltra || opt.gov.IsBossActive || opt.gov.State >= WotgThermalGovernor.StateWarm) ? 10 : 6;
        if ((unchecked(opt.itemPreFrameCounter++) % stride) != 0)
        {
            opt.prof.RecordItemPreSkip();
            opt.mainDoDrawOrigInvoker(mainOrig!, self, gameTime!);
            return;
        }

        orig(mainOrig, self, gameTime);
    }

    private static float OnGetNamelessDownscaleFactor(Func<float> orig)
    {
        WotgSystemsOptimizer? opt = active;
        if (opt is null)
            return orig();

        return opt.cfg.NamelessSkyScale;
    }

    private static void OnUpdateNamelessSkyTarget<T>(Action<T> orig, T self)
    {
        WotgSystemsOptimizer? opt = active;
        if (opt is null || opt.cfg.IsQuality)
        {
            orig(self);
            return;
        }

        int stride = opt.GetSkyRtStride();
        if (stride > 1 && (unchecked(++opt.skyRtFrameCounter) % stride) != 0)
        {
            opt.prof.RecordSkySkipped();
            return;
        }

        orig(self);
    }

    private static void OnPrepareDimensionTarget<T>(Action<T> orig, T self)
    {
        WotgSystemsOptimizer? opt = active;
        if (opt is null || opt.cfg.IsQuality)
        {
            orig(self);
            return;
        }

        int stride = opt.GetSkyRtStride();
        if (stride > 1 && (unchecked(++opt.dimRtFrameCounter) % stride) != 0)
        {
            opt.prof.RecordSkySkipped();
            return;
        }

        orig(self);
    }

    private static void OnUpdateCodeTarget<T>(Action<T> orig, T self)
    {
        WotgSystemsOptimizer? opt = active;
        if (opt is null || opt.cfg.IsQuality)
        {
            orig(self);
            return;
        }

        int stride = opt.GetSkyRtStride();
        if (stride > 1 && (unchecked(++opt.codeRtFrameCounter) % stride) != 0)
        {
            opt.prof.RecordSkySkipped();
            return;
        }

        orig(self);
    }

    private static void OnCustomSkyDraw<TSky>(
        Action<TSky, SpriteBatch, float, float> orig,
        TSky self,
        SpriteBatch spriteBatch,
        float minDepth,
        float maxDepth)
    {
        WotgSystemsOptimizer? opt = active;
        if (opt is not null && !Main.gameMenu)
        {
            string mode = opt.cfg.BossSkyMode;
            if (string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase))
            {
                opt.prof.RecordSkySkipped();
                return;
            }

            if (string.Equals(mode, "adaptive", StringComparison.OrdinalIgnoreCase))
            {
                int thermal = opt.gov.State;
                if (thermal >= WotgThermalGovernor.StateHot || (thermal >= WotgThermalGovernor.StateWarm && opt.gov.IsBulletHell))
                {
                    opt.prof.RecordSkySkipped();
                    return;
                }
            }
        }

        orig(self, spriteBatch, minDepth, maxDepth);
    }

    // ==================== INTERNAL HELPERS ====================

    private int GetFastVertexStride(object fastSystem)
    {
        int maxP = 0;
        if (fastMaxParticlesField is not null)
        {
            try { maxP = (int)(fastMaxParticlesField.GetValue(fastSystem) ?? 0); } catch { }
        }

        int thermal = gov.State;
        if (string.Equals(cfg.FastParticleMode, "aggressive", StringComparison.OrdinalIgnoreCase))
        {
            if (maxP >= 4096 || thermal >= WotgThermalGovernor.StateHot)
                return 3;
            return 2;
        }

        if (thermal >= WotgThermalGovernor.StateHot)
            return 3;
        if (thermal >= WotgThermalGovernor.StateWarm || maxP >= 4096)
            return 2;
        return 1;
    }

    private bool ShouldThinFastParticleSpawn(object fastSystem)
    {
        if (string.Equals(cfg.FastParticleMode, "cache_only", StringComparison.OrdinalIgnoreCase))
            return false;

        int maxP = 0;
        if (fastMaxParticlesField is not null)
        {
            try { maxP = (int)(fastMaxParticlesField.GetValue(fastSystem) ?? 0); } catch { }
        }

        int seq = Interlocked.Increment(ref fastSpawnSeq);
        int thermal = gov.State;

        if (string.Equals(cfg.FastParticleMode, "aggressive", StringComparison.OrdinalIgnoreCase))
        {
            if (maxP >= 4096 || thermal >= WotgThermalGovernor.StateHot || gov.IsBossActive)
                return (seq & 3) != 0; // keep 25%
            return (seq & 1) != 0;     // keep 50%
        }

        // adaptive
        if (thermal >= WotgThermalGovernor.StateHot)
            return (seq % 3) != 0;     // keep 33%
        if (thermal >= WotgThermalGovernor.StateWarm || maxP >= 4096 || gov.IsBossActive)
            return (seq & 1) != 0;     // keep 50%

        return false;
    }

    private bool ShouldDisableMist()
    {
        if (string.Equals(cfg.MistRaymarchMode, "off", StringComparison.OrdinalIgnoreCase))
            return true;

        return string.Equals(cfg.MistRaymarchMode, "half", StringComparison.OrdinalIgnoreCase)
            && gov.State >= WotgThermalGovernor.StateHot;
    }

    private int GetSkyRtStride()
    {
        int thermal = gov.State;
        if (cfg.IsUltra || thermal >= WotgThermalGovernor.StateHot)
            return 3; // 20 Hz
        if (thermal >= WotgThermalGovernor.StateWarm || gov.IsBossActive)
            return 2; // 30 Hz
        return 1;
    }

    private void DrainDistortionQueues()
    {
        if (queueClearMethod is null)
            return;

        try
        {
            object? q1 = distortQueueField?.GetValue(null);
            if (q1 is not null)
                queueClearMethod.Invoke(q1, null);

            object? q2 = distortExclQueueField?.GetValue(null);
            if (q2 is not null)
                queueClearMethod.Invoke(q2, null);
        }
        catch { }
    }

    private bool IsTileDistortionActive()
    {
        if (tileDistortInUseProp is null)
            return false;
        try { return (bool)(tileDistortInUseProp.GetValue(null) ?? false); }
        catch { return false; }
    }

    private bool IsGenesisActive()
    {
        if (genesisEffectActiveProp is null)
            return false;
        try { return (bool)(genesisEffectActiveProp.GetValue(null) ?? false); }
        catch { return false; }
    }

    private bool HasPermafrostImpact()
    {
        if (permafrostImpactsProp is null || permafrostHasActiveImpact is null)
            return false;
        try
        {
            return permafrostImpactsProp.GetValue(null) is Array arr && permafrostHasActiveImpact(arr);
        }
        catch { return false; }
    }

    private void InstallVoidInstanceHook(Type targetType, string methodName, string detourMethodName, string label)
    {
        HooksAttempted++;
        try
        {
            MethodInfo? m = targetType.GetMethod(methodName, AnyFlags, null, Type.EmptyTypes, null);
            if (m is not null && !m.IsStatic)
            {
                MethodInfo closed = typeof(WotgSystemsOptimizer)
                    .GetMethod(detourMethodName, BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(targetType);
                Type origType = typeof(Action<>).MakeGenericType(targetType);
                Type hookType = typeof(Action<,>).MakeGenericType(origType, targetType);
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

    private static Type? FindTypeBySuffix(Assembly asm, string typeName)
    {
        Type[] types;
        try { types = asm.GetTypes(); }
        catch (ReflectionTypeLoadException rtle)
        {
            types = Array.FindAll(rtle.Types, t => t is not null)!;
        }
        catch { return null; }

        for (int i = 0; i < types.Length; i++)
        {
            if (string.Equals(types[i].Name, typeName, StringComparison.Ordinal))
                return types[i];
        }
        return null;
    }

    private static Func<Array, bool> CompileBoolFieldArrayScanner(Type elemType, FieldInfo boolField)
    {
        ParameterExpression arrObj = Expression.Parameter(typeof(Array), "arr");
        ParameterExpression typedArr = Expression.Variable(elemType.MakeArrayType(), "a");
        ParameterExpression idx = Expression.Variable(typeof(int), "i");
        ParameterExpression len = Expression.Variable(typeof(int), "len");
        LabelTarget breakLabel = Expression.Label(typeof(bool));

        BlockExpression body = Expression.Block(
            new[] { typedArr, idx, len },
            Expression.Assign(typedArr, Expression.Convert(arrObj, elemType.MakeArrayType())),
            Expression.Assign(len, Expression.ArrayLength(typedArr)),
            Expression.Assign(idx, Expression.Constant(0)),
            Expression.Loop(
                Expression.Block(
                    Expression.IfThen(
                        Expression.GreaterThanOrEqual(idx, len),
                        Expression.Break(breakLabel, Expression.Constant(false))),
                    Expression.IfThen(
                        Expression.Field(Expression.ArrayIndex(typedArr, idx), boolField),
                        Expression.Break(breakLabel, Expression.Constant(true))),
                    Expression.PreIncrementAssign(idx)),
                breakLabel));

        return Expression.Lambda<Func<Array, bool>>(body, arrObj).Compile();
    }

    private static Func<Array, bool> CompilePermafrostImpactScanner(Type elemType, FieldInfo ratioField)
    {
        ParameterExpression arrObj = Expression.Parameter(typeof(Array), "arr");
        ParameterExpression typedArr = Expression.Variable(elemType.MakeArrayType(), "a");
        ParameterExpression idx = Expression.Variable(typeof(int), "i");
        ParameterExpression len = Expression.Variable(typeof(int), "len");
        ParameterExpression ratio = Expression.Variable(typeof(float), "r");
        LabelTarget breakLabel = Expression.Label(typeof(bool));

        BlockExpression body = Expression.Block(
            new[] { typedArr, idx, len, ratio },
            Expression.Assign(typedArr, Expression.Convert(arrObj, elemType.MakeArrayType())),
            Expression.Assign(len, Expression.ArrayLength(typedArr)),
            Expression.Assign(idx, Expression.Constant(0)),
            Expression.Loop(
                Expression.Block(
                    Expression.IfThen(
                        Expression.GreaterThanOrEqual(idx, len),
                        Expression.Break(breakLabel, Expression.Constant(false))),
                    Expression.Assign(ratio, Expression.Field(Expression.ArrayIndex(typedArr, idx), ratioField)),
                    Expression.IfThen(
                        Expression.AndAlso(
                            Expression.GreaterThan(ratio, Expression.Constant(0f)),
                            Expression.LessThan(ratio, Expression.Constant(1f))),
                        Expression.Break(breakLabel, Expression.Constant(true))),
                    Expression.PreIncrementAssign(idx)),
                breakLabel));

        return Expression.Lambda<Func<Array, bool>>(body, arrObj).Compile();
    }

    private static Action<object, Main, object>? CompileDoDrawOrigInvoker(Type origDelegateType, Type gameTimeType)
    {
        MethodInfo? invoke = origDelegateType.GetMethod("Invoke");
        if (invoke is null || invoke.ReturnType != typeof(void))
            return null;

        ParameterInfo[] ps = invoke.GetParameters();
        if (ps.Length != 2)
            return null;

        ParameterExpression pDel = Expression.Parameter(typeof(object), "d");
        ParameterExpression pMain = Expression.Parameter(typeof(Main), "m");
        ParameterExpression pGt = Expression.Parameter(typeof(object), "gt");

        MethodCallExpression call = Expression.Call(
            Expression.Convert(pDel, origDelegateType),
            invoke,
            pMain,
            Expression.Convert(pGt, gameTimeType));

        return Expression.Lambda<Action<object, Main, object>>(call, pDel, pMain, pGt).Compile();
    }
}
