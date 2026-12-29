#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using Terraria;
using Terraria.ModLoader;

using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Overhaul;

/// <summary>
/// CPU main-thread optimizer and lightweight micro-profiler for InnoVault (v3.0):
/// 1. Boss-time TileProcessor throttler: hooks TileProcessorLoader.UpdateInWorldProcessors()
///    (leaving loading/network watchdogs untouched at 60 Hz) and steps world machines down to
///    15 Hz (every 4th tick) while a boss is active or governor is HOT.
/// 2. RenderHandleLoader.DrawBatch cosmetic-stage throttler: skips non-essential background
///    and full-screen post-process stages (EndCaptureDraw, PostEndCaptureDraw, DrawBeforeWalls,
///    DrawBeforeTiles, DrawSky) under HOT or boss+load without touching SpriteBatch state or
///    entity/boss/weapon draw layers.
/// 3. Built-in zero-alloc Stopwatch micro-profiler reporting average ms/tick for TileProcessors,
///    RenderHandles, and PRTLoader.PostUpdateEverything directly in the status log.
/// </summary>
internal sealed class InnoVaultCpuOptimizer
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void VoidOrig();
    private delegate void VoidHook(VoidOrig orig);

    private delegate void DrawBatchOrig<TPass, THandle>(
        string stage,
        bool activeOnExit,
        TPass pass,
        List<THandle> instances,
        bool verifySpriteBatch,
        Action<THandle> drawAction);

    private delegate void DrawBatchHook<TPass, THandle>(
        DrawBatchOrig<TPass, THandle> orig,
        string stage,
        bool activeOnExit,
        TPass pass,
        List<THandle> instances,
        bool verifySpriteBatch,
        Action<THandle> drawAction);

    private static InnoVaultCpuOptimizer? activeInstance;

    private readonly List<IDisposable> hooks = new();

    // Live control state updated from main thread
    private volatile bool active;
    private bool throttleTileProcessors = true;
    private string renderHandleMode = "adaptive";
    private string preset = "balanced";
    private int thermalState;
    private bool bossActive;
    private uint tpTickCounter;

    // Micro-profiler accumulators (reset after each status sample window)
    private long tpTicksAccum;
    private int tpCallsAccum;
    private long rhTicksAccum;
    private int rhCallsAccum;
    private long prtTicksAccum;
    private int prtCallsAccum;

    internal bool TileProcessorHooked { get; private set; }
    internal bool RenderHandleHooked { get; private set; }
    internal bool PrtProfilerHooked { get; private set; }
    internal int HookCount => hooks.Count;

    internal int TileProcessorSkips { get; private set; }
    internal int RenderHandleSkips { get; private set; }

    internal void Install(bool enableTpThrottle, string rhMode, string activePreset)
    {
        throttleTileProcessors = enableTpThrottle;
        renderHandleMode = rhMode;
        preset = activePreset;

        Assembly? innoAsm = FindInnoVaultAssembly();
        if (innoAsm is null)
            return;

        activeInstance = this;
        active = true;

        HookTileProcessorUpdate(innoAsm);
        HookRenderHandleDrawBatch(innoAsm);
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
            Type? rhType = innoAsm.GetType("InnoVault.RenderHandles.RenderHandle", throwOnError: false);
            Type? passType = innoAsm.GetType("InnoVault.RenderHandles.PlayerDrawPass", throwOnError: false);
            if (rhLoader is null || rhType is null || passType is null)
                return;

            Type listRhType = typeof(List<>).MakeGenericType(rhType);
            Type actionRhType = typeof(Action<>).MakeGenericType(rhType);
            Type[] sig = { typeof(string), typeof(bool), passType, listRhType, typeof(bool), actionRhType };

            MethodInfo? drawBatch = rhLoader.GetMethod("DrawBatch", AnyFlags, null, sig, null);
            if (drawBatch is null || !drawBatch.IsStatic || drawBatch.ReturnType != typeof(void))
                return;

            MethodInfo closedHook = typeof(InnoVaultCpuOptimizer)
                .GetMethod(nameof(OnDrawBatch), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(passType, rhType);

            Type hookDelType = typeof(DrawBatchHook<,>).MakeGenericType(passType, rhType);
            Delegate detour = Delegate.CreateDelegate(hookDelType, closedHook);
            hooks.Add(RuntimeHookHelper.Create(drawBatch, detour));
            RenderHandleHooked = true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] RenderHandle DrawBatch hook skipped: {ex.Message}");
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
            // Run at 15 Hz (every 4th tick) while boss is active or thermal state is HOT.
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

    private static void OnDrawBatch<TPass, THandle>(
        DrawBatchOrig<TPass, THandle> orig,
        string stage,
        bool activeOnExit,
        TPass pass,
        List<THandle> instances,
        bool verifySpriteBatch,
        Action<THandle> drawAction)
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

        long t0 = Stopwatch.GetTimestamp();
        orig(stage, activeOnExit, pass, instances, verifySpriteBatch, drawAction);
        opt.rhTicksAccum += Stopwatch.GetTimestamp() - t0;
        opt.rhCallsAccum++;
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

        // Proactively skip expensive full-screen RT capture post-process passes during boss fights,
        // WARM/HOT render load, or ultra preset (eliminates 2-3x full-screen SetRenderTarget stalls).
        if (stage == "EndCaptureDraw" || stage == "PostEndCaptureDraw")
            return thermalState >= AioThermalGovernor.StateWarm || bossActive || preset == "ultra";

        bool underHeavyLoad = thermalState == AioThermalGovernor.StateHot ||
                              (bossActive && (thermalState >= AioThermalGovernor.StateWarm || preset == "ultra"));
        if (!underHeavyLoad)
            return false;

        // Skip only non-essential background stages under heavy load;
        // always keep player, NPC, boss, and weapon entity draw stages intact.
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
        TileProcessorHooked = false;
        RenderHandleHooked = false;
        PrtProfilerHooked = false;
    }
}
