#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Overhaul;

/// <summary>
/// High-efficiency v2.0 optimizer for InnoVault (used by Calamity Overhaul) on Mali-G615 MC6:
/// 1. Pre-spawn gates InnoVault.PRT.PRTLoader.AddParticle(BasePRT) and AddParticle(BasePRT, bool)
///    using closed static generic delegates (OnAddParticle1&lt;BasePRT&gt; / OnAddParticle2&lt;BasePRT&gt;)
///    + compiled zero-boxing field accessors. Rejected particles never enter PRT_InGame_World_Inds
///    (zero update/draw/reflection churn, exact MonoMod v25.4 signature match, zero Closure target).
/// 2. Boss-aware and cooldown-locked RenderHandleLoader.AutoScreenCapture guard:
///    disables full-screen capture cleanly during boss fights or WARM/HOT states and holds it
///    off for 600 ticks (10s) after recovery to eliminate GPU Mali-G615 ping-pong heating.
/// </summary>
internal sealed class InnoVaultOptimizer
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    // Hold AutoScreenCapture off for 10 seconds (600 ticks @ 60 TPS) after boss/thermal recovery.
    private const ulong ScreenCaptureHoldTicks = 600UL;

    private static InnoVaultOptimizer? activeInstance;

    private readonly List<IDisposable> hooks = new();

    // InnoVault.RenderHandles.RenderHandleLoader
    private PropertyInfo? autoScreenCaptureProp;
    private PropertyInfo? forceScreenCaptureProp;
    private bool savedAutoCapture;
    private bool origAutoCapture = true;
    private bool lastAppliedCapture = true;
    private ulong captureHoldUntilTick;

    // Compiled zero-boxing InnoVault PRTLoader + BasePRT delegates
    private Func<IList?>? getPrtList;
    private Func<object, Vector2>? getPrtPosition;
    private Func<object, bool>? getPrtActive;
    private Action<object, bool>? setPrtActive;
    private Func<object, int>? getPrtLifetime;
    private Action<object, int>? setPrtTime;

    // Live gate state updated every tick from OverhaulPerfPatch (main thread)
    private volatile bool gateActive;
    private int liveEffectiveBudget = 220;
    private int liveKeepPercent = 100;
    private int liveBurstKeepPercent = 70;
    private bool liveOffscreenCull = true;
    private float liveCullMarginPx = 220f;
    private int prtCredit;

    internal bool ScreenCaptureBound => autoScreenCaptureProp is not null;
    internal bool PrtBound => getPrtList is not null;
    internal int PrtHookCount => hooks.Count;
    internal int PrtBlocked { get; private set; }
    internal int PrtTrimmed { get; private set; }
    internal int ScreenCaptureOffCount { get; private set; }

    internal void Bind()
    {
        Assembly? innoAsm = FindInnoVaultAssembly();
        if (innoAsm is null)
            return;

        activeInstance = this;
        BindScreenCapture(innoAsm);
        BindPrtLoader(innoAsm);
        gateActive = true;
    }

    internal void UpdateGateState(int effectiveBudget, int keepPercent, int burstKeepPercent, bool offscreenCull, float cullMarginPx)
    {
        liveEffectiveBudget = effectiveBudget;
        liveKeepPercent = keepPercent;
        liveBurstKeepPercent = Math.Clamp(burstKeepPercent, 15, 100);
        liveOffscreenCull = offscreenCull;
        liveCullMarginPx = cullMarginPx;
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

    private void BindScreenCapture(Assembly innoAsm)
    {
        try
        {
            Type? loader = innoAsm.GetType("InnoVault.RenderHandles.RenderHandleLoader", throwOnError: false);
            if (loader is null)
                return;

            PropertyInfo? autoProp = loader.GetProperty("AutoScreenCapture", AnyFlags);
            if (autoProp is not null && autoProp.CanRead && autoProp.CanWrite && autoProp.PropertyType == typeof(bool))
            {
                autoScreenCaptureProp = autoProp;
                origAutoCapture = (bool)(autoProp.GetValue(null) ?? true);
                lastAppliedCapture = origAutoCapture;
                savedAutoCapture = true;
            }

            PropertyInfo? forceProp = loader.GetProperty("ForceScreenCapture", AnyFlags);
            if (forceProp is not null && forceProp.CanRead && forceProp.CanWrite && forceProp.PropertyType == typeof(bool))
                forceScreenCaptureProp = forceProp;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] InnoVault ScreenCapture bind skipped: {ex.Message}");
        }
    }

    private void BindPrtLoader(Assembly innoAsm)
    {
        try
        {
            Type? prtLoader = innoAsm.GetType("InnoVault.PRT.PRTLoader", throwOnError: false);
            Type? basePrt = innoAsm.GetType("InnoVault.PRT.BasePRT", throwOnError: false);
            if (prtLoader is null || basePrt is null)
                return;

            // Compile static getter for PRT_InGame_World_Inds (handles world-load list recreation cleanly).
            FieldInfo? listField = prtLoader.GetField("PRT_InGame_World_Inds", AnyFlags);
            PropertyInfo? listProp = listField is null ? prtLoader.GetProperty("PRT_InGame_World_Inds", AnyFlags) : null;
            if (listField is not null)
            {
                Expression read = Expression.TypeAs(Expression.Field(null, listField), typeof(IList));
                getPrtList = Expression.Lambda<Func<IList?>>(read).Compile();
            }
            else if (listProp is not null && listProp.CanRead)
            {
                Expression read = Expression.TypeAs(Expression.Property(null, listProp), typeof(IList));
                getPrtList = Expression.Lambda<Func<IList?>>(read).Compile();
            }

            // Compile zero-boxing instance field delegates on BasePRT.
            getPrtPosition = CompileFieldGetter<Vector2>(basePrt, "Position");
            getPrtActive = CompileFieldGetter<bool>(basePrt, "active");
            setPrtActive = CompileFieldSetter<bool>(basePrt, "active");
            getPrtLifetime = CompileFieldGetter<int>(basePrt, "Lifetime");
            setPrtTime = CompileFieldSetter<int>(basePrt, "Time");

            HookAddParticleMethods(prtLoader, basePrt);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] InnoVault PRTLoader bind skipped: {ex.Message}");
        }
    }

    private void HookAddParticleMethods(Type prtLoader, Type basePrt)
    {
        // 1. Hook PRTLoader.AddParticle(BasePRT) using closed static generic method (Target == null, exact BasePRT type)
        try
        {
            MethodInfo? add1 = prtLoader.GetMethod("AddParticle", AnyFlags, null, new[] { basePrt }, null);
            if (add1 is not null && add1.ReturnType == typeof(void))
            {
                MethodInfo closed1 = typeof(InnoVaultOptimizer)
                    .GetMethod(nameof(OnAddParticle1), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(basePrt);
                Type origType = typeof(Action<>).MakeGenericType(basePrt);
                Type hookType = typeof(Action<,>).MakeGenericType(origType, basePrt);
                Delegate detour = Delegate.CreateDelegate(hookType, closed1);
                hooks.Add(RuntimeHookHelper.Create(add1, detour));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] PRTLoader.AddParticle(BasePRT) hook skipped: {ex.Message}");
        }

        // 2. Hook PRTLoader.AddParticle(BasePRT, bool)
        try
        {
            MethodInfo? add2 = prtLoader.GetMethod("AddParticle", AnyFlags, null, new[] { basePrt, typeof(bool) }, null);
            if (add2 is not null && add2.ReturnType == typeof(void))
            {
                MethodInfo closed2 = typeof(InnoVaultOptimizer)
                    .GetMethod(nameof(OnAddParticle2), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(basePrt);
                Type origType = typeof(Action<,>).MakeGenericType(basePrt, typeof(bool));
                Type hookType = typeof(Action<,,>).MakeGenericType(origType, basePrt, typeof(bool));
                Delegate detour = Delegate.CreateDelegate(hookType, closed2);
                hooks.Add(RuntimeHookHelper.Create(add2, detour));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] PRTLoader.AddParticle(BasePRT, bool) hook skipped: {ex.Message}");
        }
    }

    private static void OnAddParticle1<TPrt>(Action<TPrt> orig, TPrt particle) where TPrt : class
    {
        InnoVaultOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldBlockAddParticle(particle))
            return;
        orig(particle);
    }

    private static void OnAddParticle2<TPrt>(Action<TPrt, bool> orig, TPrt particle, bool setProperty) where TPrt : class
    {
        InnoVaultOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldBlockAddParticle(particle))
            return;
        orig(particle, setProperty);
    }

    /// <summary>
    /// Pre-spawn gate executed directly inside PRTLoader.AddParticle before particle enters
    /// PRT_InGame_World_Inds. Returning true skips orig() cleanly (same contract as InnoVault's
    /// built-in MaxPRTCount overflow return, safe for chained .Configure(...) calls).
    /// </summary>
    internal bool ShouldBlockAddParticle(object? particle)
    {
        if (!gateActive || particle is null || Main.gameMenu || Main.dedServ)
            return false;

        // 1. Hard budget check (O(1) List.Count read, zero reflection)
        IList? list = getPrtList?.Invoke();
        int currentCount = list is not null ? list.Count : 0;
        if (currentCount >= liveEffectiveBudget)
        {
            PrtBlocked++;
            return true;
        }

        // 2. Off-screen pre-spawn culling (zero boxing via compiled Vector2 getter)
        if (liveOffscreenCull && getPrtPosition is not null)
        {
            Vector2 pos = getPrtPosition(particle);
            float margin = liveCullMarginPx;
            if (pos.X < Main.screenPosition.X - margin ||
                pos.X > Main.screenPosition.X + Main.screenWidth + margin ||
                pos.Y < Main.screenPosition.Y - margin ||
                pos.Y > Main.screenPosition.Y + Main.screenHeight + margin)
            {
                PrtBlocked++;
                return true;
            }
        }

        // 3. Smooth cadence thinning during boss/WARM/HOT OR heavy weapon-swing bursts (>50% budget)
        int keepPct = liveKeepPercent;
        if (keepPct >= 100 && currentCount > (liveEffectiveBudget / 2))
            keepPct = liveBurstKeepPercent;

        if (keepPct < 100)
        {
            prtCredit += keepPct;
            if (prtCredit < 100)
            {
                PrtBlocked++;
                return true;
            }
            prtCredit -= 100;
        }

        return false;
    }

    internal void StepScreenCapture(
        string mode,
        int thermalState,
        bool bossActive,
        bool bulletHell,
        string preset,
        ulong tickCounter)
    {
        if (autoScreenCaptureProp is null || mode == "full")
            return;

        bool shouldSuppressNow = mode == "off" ||
                                 (mode == "adaptive" &&
                                  (bossActive ||
                                   thermalState >= AioThermalGovernor.StateWarm ||
                                   (bulletHell && preset == "ultra")));

        if (shouldSuppressNow)
            captureHoldUntilTick = tickCounter + ScreenCaptureHoldTicks;

        // Keep AutoScreenCapture off until both trigger clears AND 10s hold cooldown expires.
        bool disableCapture = shouldSuppressNow || (mode == "adaptive" && tickCounter < captureHoldUntilTick);
        bool desiredAuto = !disableCapture;
        if (desiredAuto == lastAppliedCapture)
            return;

        try
        {
            autoScreenCaptureProp.SetValue(null, desiredAuto);
            if (!desiredAuto && forceScreenCaptureProp is not null)
            {
                if (forceScreenCaptureProp.GetValue(null) is bool forced && forced)
                    forceScreenCaptureProp.SetValue(null, false);
            }

            lastAppliedCapture = desiredAuto;
            if (!desiredAuto)
                ScreenCaptureOffCount++;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] ScreenCapture toggle skipped: {ex.Message}");
        }
    }

    /// <summary>
    /// Lightweight periodic safety sweep (run every 15 ticks when AddParticle hooks are active,
    /// or every 3 ticks as fallback if hooks could not attach). Handles particles that drifted
    /// off-screen after spawning or when budget shrinks on COOL -> WARM/HOT transitions.
    /// </summary>
    internal void SweepParticles(int budget, bool offscreenCull, float marginPx, int thermalState)
    {
        IList? list = getPrtList?.Invoke();
        if (list is null)
            return;

        int count = list.Count;
        if (count <= 0)
            return;

        if (count <= budget && (!offscreenCull || count < 48) && thermalState == AioThermalGovernor.StateCool)
            return;

        float left = Main.screenPosition.X - marginPx;
        float right = Main.screenPosition.X + Main.screenWidth + marginPx;
        float top = Main.screenPosition.Y - marginPx;
        float bottom = Main.screenPosition.Y + Main.screenHeight + marginPx;

        int aliveCount = 0;

        for (int i = count - 1; i >= 0; i--)
        {
            object? p = list[i];
            if (p is null || (getPrtActive is not null && !getPrtActive(p)))
                continue;

            if (offscreenCull && getPrtPosition is not null)
            {
                Vector2 pos = getPrtPosition(p);
                if (pos.X < left || pos.X > right || pos.Y < top || pos.Y > bottom)
                {
                    if (ExpirePrt(p))
                    {
                        PrtTrimmed++;
                        continue;
                    }
                }
            }

            aliveCount++;
        }

        int excess = aliveCount - budget;
        if (excess <= 0)
            return;

        for (int i = 0; i < count && excess > 0; i++)
        {
            object? p = list[i];
            if (p is null || (getPrtActive is not null && !getPrtActive(p)))
                continue;

            if (ExpirePrt(p))
            {
                excess--;
                PrtTrimmed++;
            }
        }
    }

    private bool ExpirePrt(object prt)
    {
        bool changed = false;
        if (setPrtActive is not null)
        {
            setPrtActive(prt, false);
            changed = true;
        }
        if (getPrtLifetime is not null && setPrtTime is not null)
        {
            int life = getPrtLifetime(prt);
            if (life > 0)
            {
                setPrtTime(prt, life);
                changed = true;
            }
        }
        return changed;
    }

    private static Func<object, T>? CompileFieldGetter<T>(Type ownerType, string fieldName)
    {
        FieldInfo? field = ownerType.GetField(fieldName, AnyFlags);
        if (field is null || field.FieldType != typeof(T))
            return null;

        ParameterExpression obj = Expression.Parameter(typeof(object), "obj");
        Expression cast = Expression.Convert(obj, ownerType);
        Expression access = Expression.Field(cast, field);
        return Expression.Lambda<Func<object, T>>(access, obj).Compile();
    }

    private static Action<object, T>? CompileFieldSetter<T>(Type ownerType, string fieldName)
    {
        FieldInfo? field = ownerType.GetField(fieldName, AnyFlags);
        if (field is null || field.IsInitOnly || field.FieldType != typeof(T))
            return null;

        ParameterExpression obj = Expression.Parameter(typeof(object), "obj");
        ParameterExpression val = Expression.Parameter(typeof(T), "val");
        Expression cast = Expression.Convert(obj, ownerType);
        Expression assign = Expression.Assign(Expression.Field(cast, field), val);
        return Expression.Lambda<Action<object, T>>(assign, obj, val).Compile();
    }

    internal void Dispose()
    {
        gateActive = false;
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        for (int i = 0; i < hooks.Count; i++)
        {
            try { hooks[i].Dispose(); }
            catch (Exception ex) { Console.WriteLine($"[D8300-AIO:overhaul] PRT hook dispose warning: {ex.Message}"); }
        }
        hooks.Clear();

        try
        {
            if (savedAutoCapture && autoScreenCaptureProp is not null)
            {
                autoScreenCaptureProp.SetValue(null, origAutoCapture);
                savedAutoCapture = false;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] Restore AutoScreenCapture warning: {ex.Message}");
        }

        autoScreenCaptureProp = null;
        forceScreenCaptureProp = null;
        getPrtList = null;
        getPrtPosition = null;
        getPrtActive = null;
        setPrtActive = null;
        getPrtLifetime = null;
        setPrtTime = null;
    }
}
