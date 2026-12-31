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
/// Thread-local melee sword-swing scope tracker shared between OverhaulClientConfigAndSwordOptimizer
/// and InnoVaultOptimizer so sword-swing PRT throttling NEVER affects boss telegraphs or magic/world PRTs.
/// </summary>
internal static class OverhaulMeleeScope
{
    [ThreadStatic]
    internal static int Depth;
}

/// <summary>
/// High-efficiency v3.0 optimizer for InnoVault (used by Calamity Overhaul):
/// 1. Pre-spawn gates InnoVault.PRT.PRTLoader.AddParticle(BasePRT) and AddParticle(BasePRT, bool)
///    using closed static generic delegates + AOT-safe interpreted compiled accessors.
/// 2. Always exempts BasePRT instances with ShouldKillWhenOffScreen == false so cutscenes,
///    talismans, and domain/beam anchors stay 100% intact during both spawn gating and sweeping.
/// 3. Applies dedicated scoped melee sword-swing stride throttling when OverhaulMeleeScope.Depth &gt; 0.
/// 4. Boss-aware and cooldown-locked RenderHandleLoader.AutoScreenCapture guard.
/// </summary>
internal sealed class InnoVaultOptimizer
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const ulong ScreenCaptureHoldTicks = 600UL;

    private static InnoVaultOptimizer? activeInstance;

    private readonly List<IDisposable> hooks = new();

    private PropertyInfo? autoScreenCaptureProp;
    private PropertyInfo? forceScreenCaptureProp;
    private bool savedAutoCapture;
    private bool origAutoCapture = true;
    private bool lastAppliedCapture = true;
    private ulong captureHoldUntilTick;

    // Compiled AOT-safe InnoVault PRTLoader + BasePRT delegates
    private Func<IList?>? getPrtList;
    private Func<object, Vector2>? getPrtPosition;
    private Func<object, bool>? getPrtActive;
    private Action<object, bool>? setPrtActive;
    private Func<object, int>? getPrtLifetime;
    private Action<object, int>? setPrtTime;
    private Func<object, bool>? getShouldKillOffScreen;

    // Live gate state updated every tick
    private volatile bool gateActive;
    private int liveEffectiveBudget = 220;
    private int liveKeepPercent = 100;
    private int liveBurstKeepPercent = 70;
    private int liveSwordKeepPercent = 100;
    private bool liveOffscreenCull = true;
    private float liveCullMarginPx = 220f;
    private int prtCredit;
    private int swordCredit;

    internal bool ScreenCaptureBound => autoScreenCaptureProp is not null;
    internal bool PrtBound => getPrtList is not null;
    internal int PrtHookCount => hooks.Count;
    internal int PrtBlocked { get; private set; }
    internal int SwordPrtBlocked { get; private set; }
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

    internal void UpdateGateState(
        int effectiveBudget,
        int keepPercent,
        int burstKeepPercent,
        int swordKeepPercent,
        bool offscreenCull,
        float cullMarginPx)
    {
        liveEffectiveBudget = effectiveBudget;
        liveKeepPercent = keepPercent;
        liveBurstKeepPercent = Math.Clamp(burstKeepPercent, 15, 100);
        liveSwordKeepPercent = Math.Clamp(swordKeepPercent, 15, 100);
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
                if (autoProp.GetValue(null) is bool current)
                {
                    origAutoCapture = current;
                    lastAppliedCapture = current;
                    savedAutoCapture = true;
                }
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

            FieldInfo? listField = prtLoader.GetField("PRT_InGame_World_Inds", AnyFlags);
            if (listField is not null && listField.IsStatic)
            {
                Expression access = Expression.Convert(Expression.Field(null, listField), typeof(IList));
                getPrtList = Expression.Lambda<Func<IList?>>(access).Compile(preferInterpretation: true);
            }

            getPrtPosition = CompileFieldGetter<Vector2>(basePrt, "Position");
            getPrtActive = CompileFieldGetter<bool>(basePrt, "active");
            setPrtActive = CompileFieldSetter<bool>(basePrt, "active");
            getPrtLifetime = CompileFieldGetter<int>(basePrt, "Lifetime");
            setPrtTime = CompileFieldSetter<int>(basePrt, "Time");
            getShouldKillOffScreen = CompileBoolMemberGetter(basePrt, "ShouldKillWhenOffScreen");

            HookAddParticleMethods(prtLoader, basePrt);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] InnoVault PRTLoader bind skipped: {ex.Message}");
        }
    }

    private void HookAddParticleMethods(Type prtLoader, Type basePrt)
    {
        try
        {
            MethodInfo? add1 = prtLoader.GetMethod("AddParticle", AnyFlags, null, new[] { basePrt }, null);
            if (add1 is not null && add1.IsStatic && add1.ReturnType == typeof(void))
            {
                MethodInfo closedHook = typeof(InnoVaultOptimizer)
                    .GetMethod(nameof(OnAddParticle1), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(basePrt);

                Type origType = typeof(Action<>).MakeGenericType(basePrt);
                Type hookType = typeof(Action<,>).MakeGenericType(origType, basePrt);
                Delegate detour = Delegate.CreateDelegate(hookType, closedHook);
                hooks.Add(RuntimeHookHelper.Create(add1, detour));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] PRTLoader.AddParticle(1) hook skipped: {ex.Message}");
        }

        try
        {
            MethodInfo? add2 = prtLoader.GetMethod("AddParticle", AnyFlags, null, new[] { basePrt, typeof(bool) }, null);
            if (add2 is not null && add2.IsStatic && add2.ReturnType == typeof(void))
            {
                MethodInfo closedHook = typeof(InnoVaultOptimizer)
                    .GetMethod(nameof(OnAddParticle2), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(basePrt);

                Type origType = typeof(Action<,>).MakeGenericType(basePrt, typeof(bool));
                Type hookType = typeof(Action<,,>).MakeGenericType(origType, basePrt, typeof(bool));
                Delegate detour = Delegate.CreateDelegate(hookType, closedHook);
                hooks.Add(RuntimeHookHelper.Create(add2, detour));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] PRTLoader.AddParticle(2) hook skipped: {ex.Message}");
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

    private bool IsExemptPersistentPrt(object particle)
    {
        if (getShouldKillOffScreen is null)
            return false;
        try
        {
            return !getShouldKillOffScreen(particle);
        }
        catch
        {
            return false;
        }
    }

    internal bool ShouldBlockAddParticle(object? particle)
    {
        if (!gateActive || particle is null || Main.gameMenu || Main.dedServ)
            return false;

        // Always exempt persistent cutscene/talisman/beam PRTs (ShouldKillWhenOffScreen == false)
        if (IsExemptPersistentPrt(particle))
            return false;

        // 1. Scoped melee sword-swing throttle (only active inside Overhaul BaseHeldProj melee frames)
        if (OverhaulMeleeScope.Depth > 0 && liveSwordKeepPercent < 100)
        {
            swordCredit += liveSwordKeepPercent;
            if (swordCredit < 100)
            {
                SwordPrtBlocked++;
                PrtBlocked++;
                return true;
            }
            swordCredit -= 100;
        }

        // 2. Hard budget check (O(1) List.Count read, zero reflection)
        IList? list = getPrtList?.Invoke();
        int currentCount = list is not null ? list.Count : 0;
        if (currentCount >= liveEffectiveBudget)
        {
            PrtBlocked++;
            return true;
        }

        // 3. Off-screen pre-spawn culling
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

        // 4. Smooth cadence thinning during boss/WARM/HOT OR heavy burst (>50% budget)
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
        if (autoScreenCaptureProp is null || mode == "keep" || mode == "full")
            return;

        bool shouldSuppressNow = mode == "off" ||
                                 (mode == "adaptive" &&
                                  (bossActive ||
                                   thermalState >= AioThermalGovernor.StateWarm ||
                                   (bulletHell && preset == "ultra")));

        if (shouldSuppressNow)
            captureHoldUntilTick = tickCounter + ScreenCaptureHoldTicks;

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

            if (IsExemptPersistentPrt(p))
            {
                aliveCount++;
                continue;
            }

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
            if (p is null || (getPrtActive is not null && !getPrtActive(p)) || IsExemptPersistentPrt(p))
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
        return Expression.Lambda<Func<object, T>>(access, obj).Compile(preferInterpretation: true);
    }

    private static Func<object, bool>? CompileBoolMemberGetter(Type ownerType, string memberName)
    {
        FieldInfo? field = ownerType.GetField(memberName, AnyFlags);
        if (field is not null && field.FieldType == typeof(bool))
        {
            ParameterExpression obj = Expression.Parameter(typeof(object), "obj");
            return Expression.Lambda<Func<object, bool>>(
                Expression.Field(Expression.Convert(obj, ownerType), field), obj).Compile(preferInterpretation: true);
        }

        PropertyInfo? prop = ownerType.GetProperty(memberName, AnyFlags);
        if (prop is not null && prop.CanRead && prop.PropertyType == typeof(bool))
        {
            ParameterExpression obj = Expression.Parameter(typeof(object), "obj");
            return Expression.Lambda<Func<object, bool>>(
                Expression.Property(Expression.Convert(obj, ownerType), prop), obj).Compile(preferInterpretation: true);
        }

        return null;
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
        return Expression.Lambda<Action<object, T>>(assign, obj, val).Compile(preferInterpretation: true);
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
        getShouldKillOffScreen = null;
        prtCredit = 0;
        swordCredit = 0;
    }
}
