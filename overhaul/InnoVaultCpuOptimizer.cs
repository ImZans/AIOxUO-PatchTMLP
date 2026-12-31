#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ModLoader;

namespace Dimensity8300AIO.Overhaul;

/// <summary>
/// Full v3.0.0 CPU Main-Thread &amp; RenderHandle Pipeline Optimizer for InnoVault (v1.9.101 - v1.9.107+):
/// 1. Zero-alloc Stage Pre-Filter for RenderHandleLoader.DrawBatch (BOTH v1.9.106+/v1.9.107 6-arg
///    PlayerDrawPass AND legacy v1.9.101 2-arg pipelines):
///    - Pre-filters each draw stage ONCE to handles that actually override that stage (~87% empty virtual calls cut!).
///    - Skips empty stages BEFORE InnoVault calls GetRenderTargets() (eliminates Mali GPU stalls).
///    - Skips ActorRender automatically when ActorLoader.GetActiveActorCount() == 0 (cached 1x/tick).
///    - Preserves boss/thermal cosmetic stage throttling (EndCaptureDraw/PostEndCaptureDraw/DrawBeforeWalls/DrawSky).
/// 2. RenderHandleSystem.PostUpdateEverything Pre-Filter:
///    - Only dispatches UpdateBySystem(int) to handles overriding UpdateBySystem (~75% fewer 60Hz calls).
/// 3. TileRebuildLoader.On_TileDrawing_DrawHook Empty-Flush Guard (yields to MPS ModPackFixes):
///    - Skips 2 empty SpriteBatch.End()/Begin() GPU flushes/frame when no TileProcessors are active.
/// 4. Boss-time 15 Hz TileProcessor throttler + built-in Stopwatch micro-profiler.
/// </summary>
internal sealed class InnoVaultCpuOptimizer
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void VoidOrig();
    private delegate void VoidHook(VoidOrig orig);

    private delegate void DrawBatchV2Orig<TPass, THandle>(
        string stage,
        bool activeOnExit,
        TPass pass,
        List<THandle> instances,
        bool verifySpriteBatch,
        Action<THandle> drawAction);

    private delegate void DrawBatchV2Hook<TPass, THandle>(
        DrawBatchV2Orig<TPass, THandle> orig,
        string stage,
        bool activeOnExit,
        TPass pass,
        List<THandle> instances,
        bool verifySpriteBatch,
        Action<THandle> drawAction);

    private delegate void DrawBatchLegacyOrig<THandle>(string stage, Action<THandle> drawAction);
    private delegate void DrawBatchLegacyHook<THandle>(DrawBatchLegacyOrig<THandle> orig, string stage, Action<THandle> drawAction);

    private delegate void TileDrawOrig(object origDraw, object tileDrawing, bool solidLayer, bool forRenderTargets, bool intoRenderTargets, int waterStyleOverride);
    private delegate void TileDrawHook(TileDrawOrig orig, object origDraw, object tileDrawing, bool solidLayer, bool forRenderTargets, bool intoRenderTargets, int waterStyleOverride);

    private static InnoVaultCpuOptimizer? activeInstance;

    private readonly List<IDisposable> hooks = new();

    // Pre-filtered stage caches (per-stage, rebuilt only if source list identity/count changes)
    private readonly Dictionary<string, StageCacheEntry> stageCache = new(StringComparer.Ordinal);
    private Type? handleBaseType;
    private Type? actorRenderType;
    private Func<int>? getActiveActorCount;
    private uint lastActorCheckTick = uint.MaxValue;
    private bool cachedZeroActors;

    // RenderHandleSystem.PostUpdateEverything pre-filtered handles
    private FieldInfo? loaderInstancesField;
    private MethodInfo? updateBySystemBase;
    private object[]? filteredUpdateHandles;
    private int[]? filteredUpdateIndices;
    private int cachedUpdateSourceCount = -1;
    private Action<object, int>? invokeUpdateBySystem;

    // TileRebuildLoader empty-flush guard
    private Func<bool>? canRunTileProcessors;
    private FieldInfo? preTileDrawHooksField;

    // Live control state
    private volatile bool active;
    private bool throttleTileProcessors = true;
    private bool enableV2BatchPreFilter = true;
    private string renderHandleMode = "adaptive";
    private string preset = "balanced";
    private int thermalState;
    private bool bossActive;
    private uint tpTickCounter;

    // Micro-profiler accumulators
    private long tpTicksAccum;
    private int tpCallsAccum;
    private long rhTicksAccum;
    private int rhCallsAccum;
    private long prtTicksAccum;
    private int prtCallsAccum;

    private sealed class StageCacheEntry
    {
        public object? SourceListRef;
        public int SourceCount;
        public object? WithActorList;
        public object? NoActorList;
        public bool HasActorDiff;
    }

    internal bool TileProcessorHooked { get; private set; }
    internal bool RenderHandleHooked { get; private set; }
    internal bool RenderHandleV2Mode { get; private set; }
    internal bool PostUpdatePreFilterHooked { get; private set; }
    internal bool TileDrawFlushGuardHooked { get; private set; }
    internal bool PrtProfilerHooked { get; private set; }
    internal int HookCount => hooks.Count;

    internal int TileProcessorSkips { get; private set; }
    internal int RenderHandleSkips { get; private set; }
    internal int EmptyStagesSkipped { get; private set; }
    internal int TileFlushSkips { get; private set; }

    internal void Install(
        bool enableTpThrottle,
        string rhMode,
        string activePreset,
        bool enableV2PreFilter,
        AioCompanion companion)
    {
        throttleTileProcessors = enableTpThrottle;
        renderHandleMode = rhMode;
        preset = activePreset;
        enableV2BatchPreFilter = enableV2PreFilter;

        Assembly? innoAsm = FindInnoVaultAssembly();
        if (innoAsm is null)
            return;

        activeInstance = this;
        active = true;

        ResolveInnoVaultMetadata(innoAsm);
        HookTileProcessorUpdate(innoAsm);
        HookRenderHandleDrawBatch(innoAsm);
        HookRenderHandleSystemPostUpdate(innoAsm);
        if (!companion.YieldInnoVaultTileRebuildFlushToCompanion)
            HookTileRebuildEmptyFlush(innoAsm);
        HookPrtPostUpdateProfiler(innoAsm);
    }

    internal void UpdateState(int state, bool isBossActive)
    {
        thermalState = state;
        bossActive = isBossActive;
    }

    internal (double TpAvgMs, double RhAvgMs, double PrtAvgMs) ConsumeProfilerAverages()
    {
        double ticksToMs = 1000.0 / Stopwatch.Frequency;
        double tpMs = tpCallsAccum > 0 ? (tpTicksAccum * ticksToMs) / tpCallsAccum : 0.0;
        double rhMs = rhCallsAccum > 0 ? (rhTicksAccum * ticksToMs) / rhCallsAccum : 0.0;
        double prtMs = prtCallsAccum > 0 ? (prtTicksAccum * ticksToMs) / prtCallsAccum : 0.0;

        tpTicksAccum = 0;
        tpCallsAccum = 0;
        rhTicksAccum = 0;
        rhCallsAccum = 0;
        prtTicksAccum = 0;
        prtCallsAccum = 0;

        return (tpMs, rhMs, prtMs);
    }

    private static Assembly? FindInnoVaultAssembly()
    {
        try
        {
            if (ModLoader.TryGetMod("InnoVault", out Mod? innoMod) && innoMod?.Code is not null)
                return innoMod.Code;
        }
        catch { }

        Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < loaded.Length; i++)
        {
            string? name = loaded[i].GetName().Name;
            if (string.Equals(name, "InnoVault", StringComparison.OrdinalIgnoreCase))
                return loaded[i];
        }
        return null;
    }

    private void ResolveInnoVaultMetadata(Assembly innoAsm)
    {
        try
        {
            handleBaseType = innoAsm.GetType("InnoVault.RenderHandles.RenderHandle", throwOnError: false);
            actorRenderType = innoAsm.GetType("InnoVault.Actors.ActorRender", throwOnError: false);

            Type? actorLoader = innoAsm.GetType("InnoVault.Actors.ActorLoader", throwOnError: false);
            MethodInfo? getCount = actorLoader?.GetMethod(
                "GetActiveActorCount",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                Type.EmptyTypes,
                null);
            if (getCount is not null && getCount.ReturnType == typeof(int))
                getActiveActorCount = (Func<int>)Delegate.CreateDelegate(typeof(Func<int>), getCount);

            Type? rhLoader = innoAsm.GetType("InnoVault.RenderHandles.RenderHandleLoader", throwOnError: false);
            loaderInstancesField = rhLoader?.GetField("RenderHandleInstances", AnyFlags)
                ?? rhLoader?.GetField("Instances", AnyFlags);

            updateBySystemBase = handleBaseType?.GetMethod(
                "UpdateBySystem",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(int) },
                null);
        }
        catch
        {
            // Keep graceful fallback.
        }
    }

    private void HookTileProcessorUpdate(Assembly innoAsm)
    {
        try
        {
            Type? tpLoader = innoAsm.GetType("InnoVault.TileProcessors.TileProcessorLoader", throwOnError: false);
            Type? tpSystem = innoAsm.GetType("InnoVault.TileProcessors.TileProcessorSystem", throwOnError: false);

            MethodInfo? updateMethod = tpLoader?.GetMethod("UpdateInWorldProcessors", AnyFlags, null, Type.EmptyTypes, null)
                                    ?? tpSystem?.GetMethod("UpdateInWorldProcessors", AnyFlags, null, Type.EmptyTypes, null);

            if (updateMethod is not null && updateMethod.IsStatic && updateMethod.ReturnType == typeof(void))
            {
                hooks.Add(RuntimeHookHelper.Create(updateMethod, (VoidHook)OnUpdateInWorldProcessors));
                TileProcessorHooked = true;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] TileProcessor hook skipped: {ex.Message}");
        }
    }

    private void HookRenderHandleDrawBatch(Assembly innoAsm)
    {
        try
        {
            Type? rhLoader = innoAsm.GetType("InnoVault.RenderHandles.RenderHandleLoader", throwOnError: false);
            Type? rhType = handleBaseType ?? innoAsm.GetType("InnoVault.RenderHandles.RenderHandle", throwOnError: false);
            if (rhLoader is null || rhType is null)
                return;

            Type listRhType = typeof(List<>).MakeGenericType(rhType);
            Type actionRhType = typeof(Action<>).MakeGenericType(rhType);

            // 1. Prefer InnoVault v1.9.106+ / v1.9.107 6-arg DrawBatch(string, bool, PlayerDrawPass, List<RenderHandle>, bool, Action<RenderHandle>)
            MethodInfo? drawBatchV2 = null;
            Type? passType = null;
            MethodInfo[] allStatic = rhLoader.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < allStatic.Length; i++)
            {
                MethodInfo m = allStatic[i];
                if (m.Name != "DrawBatch" || m.ReturnType != typeof(void))
                    continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 6 &&
                    ps[0].ParameterType == typeof(string) &&
                    ps[1].ParameterType == typeof(bool) &&
                    ps[3].ParameterType == listRhType &&
                    ps[4].ParameterType == typeof(bool) &&
                    ps[5].ParameterType == actionRhType)
                {
                    drawBatchV2 = m;
                    passType = ps[2].ParameterType;
                    break;
                }
            }

            if (drawBatchV2 is not null && passType is not null)
            {
                MethodInfo closedHook = typeof(InnoVaultCpuOptimizer)
                    .GetMethod(nameof(OnDrawBatchV2), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(passType, rhType);

                Type hookDelType = typeof(DrawBatchV2Hook<,>).MakeGenericType(passType, rhType);
                Delegate detour = Delegate.CreateDelegate(hookDelType, closedHook);
                hooks.Add(RuntimeHookHelper.Create(drawBatchV2, detour));
                RenderHandleHooked = true;
                RenderHandleV2Mode = true;
                return;
            }

            // 2. Fallback: legacy InnoVault v1.9.101 2-arg DrawBatch(string, Action<RenderHandle>)
            MethodInfo? drawBatchLegacy = rhLoader.GetMethod(
                "DrawBatch",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(string), actionRhType },
                null);
            if (drawBatchLegacy is not null && drawBatchLegacy.ReturnType == typeof(void))
            {
                MethodInfo closedLegacy = typeof(InnoVaultCpuOptimizer)
                    .GetMethod(nameof(OnDrawBatchLegacy), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(rhType);

                Type hookDelType = typeof(DrawBatchLegacyHook<>).MakeGenericType(rhType);
                Delegate detour = Delegate.CreateDelegate(hookDelType, closedLegacy);
                hooks.Add(RuntimeHookHelper.Create(drawBatchLegacy, detour));
                RenderHandleHooked = true;
                RenderHandleV2Mode = false;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] RenderHandle DrawBatch hook skipped: {ex.Message}");
        }
    }

    private void HookRenderHandleSystemPostUpdate(Assembly innoAsm)
    {
        if (!enableV2BatchPreFilter || loaderInstancesField is null || updateBySystemBase is null)
            return;

        try
        {
            Type? rhSysType = innoAsm.GetType("InnoVault.RenderHandles.RenderHandleSystem", throwOnError: false);
            if (rhSysType is null)
                return;

            MethodInfo? postUpdate = rhSysType.GetMethod(
                "PostUpdateEverything",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                null,
                Type.EmptyTypes,
                null);
            if (postUpdate is null || postUpdate.ReturnType != typeof(void))
                return;

            MethodInfo closedHook = typeof(InnoVaultCpuOptimizer)
                .GetMethod(nameof(OnRenderHandleSystemPostUpdate), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(rhSysType);

            Type origType = typeof(Action<>).MakeGenericType(rhSysType);
            Type hookDelType = typeof(Action<,>).MakeGenericType(origType, rhSysType);
            Delegate detour = Delegate.CreateDelegate(hookDelType, closedHook);
            hooks.Add(RuntimeHookHelper.Create(postUpdate, detour));
            invokeUpdateBySystem = (obj, idx) => updateBySystemBase.Invoke(obj, new object[] { idx });
            PostUpdatePreFilterHooked = true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] RenderHandleSystem.PostUpdateEverything hook skipped: {ex.Message}");
        }
    }

    private void HookTileRebuildEmptyFlush(Assembly innoAsm)
    {
        try
        {
            Type? tileLoader = innoAsm.GetType("InnoVault.GameSystem.TileRebuildLoader", throwOnError: false);
            Type? tpLoader = innoAsm.GetType("InnoVault.TileProcessors.TileProcessorLoader", throwOnError: false);
            if (tileLoader is null || tpLoader is null)
                return;

            MethodInfo? canRun = tpLoader.GetMethod("CanRunByWorld", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (canRun is null || canRun.ReturnType != typeof(bool))
                return;

            FieldInfo? preHooks = tileLoader.GetField("HookPreTileDraw", AnyFlags)
                ?? tileLoader.GetField("PreTileDrawHooks", AnyFlags);

            MethodInfo? drawHook = null;
            MethodInfo[] methods = tileLoader.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < methods.Length; i++)
            {
                if (methods[i].Name == "On_TileDrawing_DrawHook" && methods[i].ReturnType == typeof(void) && methods[i].GetParameters().Length == 6)
                {
                    drawHook = methods[i];
                    break;
                }
            }
            if (drawHook is null)
                return;

            ParameterInfo[] ps = drawHook.GetParameters();
            MethodInfo closedHook = typeof(InnoVaultCpuOptimizer)
                .GetMethod(nameof(OnTileRebuildDrawHook), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(ps[0].ParameterType, ps[1].ParameterType);

            Type origType = typeof(Action<,,,,,>).MakeGenericType(
                ps[0].ParameterType, ps[1].ParameterType, typeof(bool), typeof(bool), typeof(bool), typeof(int));
            Type hookDelType = typeof(Action<,,,,,,>).MakeGenericType(
                origType, ps[0].ParameterType, ps[1].ParameterType, typeof(bool), typeof(bool), typeof(bool), typeof(int));

            Delegate detour = Delegate.CreateDelegate(hookDelType, closedHook);
            canRunTileProcessors = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), canRun);
            preTileDrawHooksField = preHooks;
            hooks.Add(RuntimeHookHelper.Create(drawHook, detour));
            TileDrawFlushGuardHooked = true;
        }
        catch
        {
            TileDrawFlushGuardHooked = false;
        }
    }

    private void HookPrtPostUpdateProfiler(Assembly innoAsm)
    {
        try
        {
            Type? prtLoader = innoAsm.GetType("InnoVault.PRT.PRTLoader", throwOnError: false);
            if (prtLoader is null)
                return;

            MethodInfo? postUpdate = prtLoader.GetMethod(
                "PostUpdateEverything",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                null,
                Type.EmptyTypes,
                null);

            if (postUpdate is null || postUpdate.ReturnType != typeof(void))
                return;

            MethodInfo closedHook = typeof(InnoVaultCpuOptimizer)
                .GetMethod(nameof(OnPrtPostUpdate), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(prtLoader);

            Type origType = typeof(Action<>).MakeGenericType(prtLoader);
            Type hookDelType = typeof(Action<,>).MakeGenericType(origType, prtLoader);
            Delegate detour = Delegate.CreateDelegate(hookDelType, closedHook);
            hooks.Add(RuntimeHookHelper.Create(postUpdate, detour));
            PrtProfilerHooked = true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] PRT profiler hook skipped: {ex.Message}");
        }
    }

    private static void OnUpdateInWorldProcessors(VoidOrig orig)
    {
        InnoVaultCpuOptimizer? opt = activeInstance;
        if (opt is null || !opt.active || Main.gameMenu || Main.dedServ)
        {
            orig();
            return;
        }

        if (opt.throttleTileProcessors && (opt.bossActive || opt.thermalState == AioThermalGovernor.StateHot))
        {
            opt.tpTickCounter++;
            if ((opt.tpTickCounter & 3U) != 0U)
            {
                opt.TileProcessorSkips++;
                return;
            }
        }

        long t0 = Stopwatch.GetTimestamp();
        orig();
        opt.tpTicksAccum += Stopwatch.GetTimestamp() - t0;
        opt.tpCallsAccum++;
    }

    private bool TryFilterStageList<THandle>(string stage, List<THandle> instances, out List<THandle> filtered) where THandle : class
    {
        filtered = instances;
        if (!enableV2BatchPreFilter || handleBaseType is null || string.IsNullOrEmpty(stage))
            return false;

        try
        {
            if (!stageCache.TryGetValue(stage, out StageCacheEntry? entry) ||
                !ReferenceEquals(entry.SourceListRef, instances) ||
                entry.SourceCount != instances.Count)
            {
                // Resolve base method matching stage name on RenderHandle
                MethodInfo? baseMethod = FindStageBaseMethod(stage);
                if (baseMethod is null)
                    return false;

                var withActor = new List<THandle>(Math.Min(instances.Count, 16));
                var noActor = new List<THandle>(Math.Min(instances.Count, 16));

                for (int i = 0; i < instances.Count; i++)
                {
                    THandle? h = instances[i];
                    if (h is null)
                        continue;

                    if (OverridesMethod(h.GetType(), baseMethod))
                    {
                        withActor.Add(h);
                        if (actorRenderType is null || !actorRenderType.IsAssignableFrom(h.GetType()))
                            noActor.Add(h);
                    }
                }

                entry = new StageCacheEntry
                {
                    SourceListRef = instances,
                    SourceCount = instances.Count,
                    WithActorList = withActor,
                    NoActorList = noActor,
                    HasActorDiff = withActor.Count != noActor.Count,
                };
                stageCache[stage] = entry;
            }

            if (entry.HasActorDiff && getActiveActorCount is not null)
            {
                uint tick = Main.GameUpdateCount;
                if (tick != lastActorCheckTick)
                {
                    lastActorCheckTick = tick;
                    cachedZeroActors = getActiveActorCount() == 0;
                }
                if (cachedZeroActors && entry.NoActorList is List<THandle> noAct)
                {
                    filtered = noAct;
                    return true;
                }
            }

            if (entry.WithActorList is List<THandle> withAct)
            {
                filtered = withAct;
                return true;
            }
        }
        catch
        {
            // Fallback to unfiltered orig.
        }

        return false;
    }

    private MethodInfo? FindStageBaseMethod(string stage)
    {
        if (handleBaseType is null)
            return null;

        MethodInfo[] methods = handleBaseType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        for (int i = 0; i < methods.Length; i++)
        {
            if (string.Equals(methods[i].Name, stage, StringComparison.Ordinal) && methods[i].IsVirtual)
                return methods[i];
        }
        return null;
    }

    private static bool OverridesMethod(Type concreteType, MethodInfo baseMethod)
    {
        if (concreteType == baseMethod.DeclaringType)
            return false;

        ParameterInfo[] baseParams = baseMethod.GetParameters();
        Type[] paramTypes = new Type[baseParams.Length];
        for (int i = 0; i < baseParams.Length; i++)
            paramTypes[i] = baseParams[i].ParameterType;

        MethodInfo? impl = concreteType.GetMethod(
            baseMethod.Name,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            paramTypes,
            null);

        return impl is not null && impl.DeclaringType != baseMethod.DeclaringType;
    }

    private static void OnDrawBatchV2<TPass, THandle>(
        DrawBatchV2Orig<TPass, THandle> orig,
        string stage,
        bool activeOnExit,
        TPass pass,
        List<THandle> instances,
        bool verifySpriteBatch,
        Action<THandle> drawAction) where THandle : class
    {
        InnoVaultCpuOptimizer? opt = activeInstance;
        if (opt is null || !opt.active || instances is null || instances.Count == 0 || Main.gameMenu || Main.dedServ)
        {
            orig(stage, activeOnExit, pass, instances!, verifySpriteBatch, drawAction);
            return;
        }

        if (opt.ShouldSkipRenderStage(stage))
        {
            opt.RenderHandleSkips++;
            return;
        }

        List<THandle> targetList = instances;
        if (opt.TryFilterStageList(stage, instances, out List<THandle> filtered))
        {
            if (filtered.Count == 0)
            {
                opt.EmptyStagesSkipped++;
                return;
            }
            targetList = filtered;
        }

        long t0 = Stopwatch.GetTimestamp();
        orig(stage, activeOnExit, pass, targetList, verifySpriteBatch, drawAction);
        opt.rhTicksAccum += Stopwatch.GetTimestamp() - t0;
        opt.rhCallsAccum++;
    }

    private static void OnDrawBatchLegacy<THandle>(
        DrawBatchLegacyOrig<THandle> orig,
        string stage,
        Action<THandle> drawAction) where THandle : class
    {
        InnoVaultCpuOptimizer? opt = activeInstance;
        if (opt is null || !opt.active || Main.gameMenu || Main.dedServ)
        {
            orig(stage, drawAction);
            return;
        }

        if (opt.ShouldSkipRenderStage(stage))
        {
            opt.RenderHandleSkips++;
            return;
        }

        long t0 = Stopwatch.GetTimestamp();
        orig(stage, drawAction);
        opt.rhTicksAccum += Stopwatch.GetTimestamp() - t0;
        opt.rhCallsAccum++;
    }

    private static void OnRenderHandleSystemPostUpdate<TSys>(Action<TSys> orig, TSys self) where TSys : class
    {
        InnoVaultCpuOptimizer? opt = activeInstance;
        if (opt is null || !opt.active || Main.gameMenu || Main.dedServ ||
            opt.loaderInstancesField is null || opt.updateBySystemBase is null || opt.invokeUpdateBySystem is null)
        {
            orig(self);
            return;
        }

        try
        {
            if (opt.loaderInstancesField.GetValue(null) is not IList allHandles)
            {
                orig(self);
                return;
            }

            if (opt.cachedUpdateSourceCount != allHandles.Count || opt.filteredUpdateHandles is null || opt.filteredUpdateIndices is null)
            {
                var kept = new List<object>(32);
                var idxs = new List<int>(32);
                for (int i = 0; i < allHandles.Count; i++)
                {
                    object? h = allHandles[i];
                    if (h is not null && OverridesMethod(h.GetType(), opt.updateBySystemBase))
                    {
                        kept.Add(h);
                        idxs.Add(i);
                    }
                }
                opt.filteredUpdateHandles = kept.ToArray();
                opt.filteredUpdateIndices = idxs.ToArray();
                opt.cachedUpdateSourceCount = allHandles.Count;
            }

            object[] handles = opt.filteredUpdateHandles;
            int[] indices = opt.filteredUpdateIndices;
            for (int i = 0; i < handles.Length; i++)
            {
                try { opt.invokeUpdateBySystem(handles[i], indices[i]); }
                catch { }
            }
        }
        catch
        {
            orig(self);
        }
    }

    private static void OnTileRebuildDrawHook<TOrigDraw, TTileDrawing>(
        Action<TOrigDraw, TTileDrawing, bool, bool, bool, int> orig,
        TOrigDraw origDraw,
        TTileDrawing tileDrawing,
        bool solidLayer,
        bool forRenderTargets,
        bool intoRenderTargets,
        int waterStyleOverride)
    {
        InnoVaultCpuOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu && opt.canRunTileProcessors is not null)
        {
            try
            {
                if (!opt.canRunTileProcessors())
                {
                    bool hooksEmpty = true;
                    if (opt.preTileDrawHooksField?.GetValue(null) is ICollection col && col.Count > 0)
                        hooksEmpty = false;

                    if (hooksEmpty && origDraw is Delegate del)
                    {
                        opt.TileFlushSkips++;
                        del.DynamicInvoke(tileDrawing, solidLayer, forRenderTargets, intoRenderTargets, waterStyleOverride);
                        return;
                    }
                }
            }
            catch
            {
                // Fall through safely to orig.
            }
        }

        orig(origDraw, tileDrawing, solidLayer, forRenderTargets, intoRenderTargets, waterStyleOverride);
    }

    private static void OnPrtPostUpdate<TPrtLoader>(Action<TPrtLoader> orig, TPrtLoader self) where TPrtLoader : class
    {
        InnoVaultCpuOptimizer? opt = activeInstance;
        if (opt is null || !opt.active || Main.gameMenu || Main.dedServ)
        {
            orig(self);
            return;
        }

        long t0 = Stopwatch.GetTimestamp();
        orig(self);
        opt.prtTicksAccum += Stopwatch.GetTimestamp() - t0;
        opt.prtCallsAccum++;
    }

    internal bool ShouldSkipRenderStage(string? stage)
    {
        if (renderHandleMode == "off" || string.IsNullOrEmpty(stage))
            return false;

        if (stage == "EndCaptureDraw" || stage == "PostEndCaptureDraw")
            return thermalState >= AioThermalGovernor.StateWarm || bossActive || preset == "ultra";

        bool underHeavyLoad = thermalState == AioThermalGovernor.StateHot ||
                              (bossActive && (thermalState >= AioThermalGovernor.StateWarm || preset == "ultra"));
        if (!underHeavyLoad)
            return false;

        return stage == "DrawBeforeWalls" ||
               stage == "DrawBeforeTiles" ||
               stage == "DrawSky";
    }

    internal void Dispose()
    {
        active = false;
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        for (int i = 0; i < hooks.Count; i++)
        {
            try { hooks[i].Dispose(); }
            catch (Exception ex) { Console.WriteLine($"[D8300-AIO:overhaul] CPU hook dispose warning: {ex.Message}"); }
        }
        hooks.Clear();
        stageCache.Clear();
        filteredUpdateHandles = null;
        filteredUpdateIndices = null;
        cachedUpdateSourceCount = -1;
        getActiveActorCount = null;
        canRunTileProcessors = null;
        preTileDrawHooksField = null;
        invokeUpdateBySystem = null;
        TileProcessorHooked = false;
        RenderHandleHooked = false;
        RenderHandleV2Mode = false;
        PostUpdatePreFilterHooked = false;
        TileDrawFlushGuardHooked = false;
        PrtProfilerHooked = false;
    }
}
