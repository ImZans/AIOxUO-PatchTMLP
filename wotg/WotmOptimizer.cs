#nullable enable
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework.Graphics;
using Terraria;

namespace Dimensity8300AIO.Wotg;

/// <summary>
/// Weak-referenced optimizer for Wrath of the Machines (WoTM) inside AIO 3 (zero hard dependency,
/// 0 hooks when WoTM is absent or yielded to UltraOptimizer / AIO LEW):
/// 1. HeatDistortionSystem.PostUpdateEverything: suppresses full-screen WoTM.HeatDistortionFilter
///    during WARM/HOT, minimal, low_end, or LEW-stacked play.
/// 2. CustomExoMechsSky.Draw: adaptive/minimal sky shader bypass while keeping Exo Mechs 100% visible.
/// 3. HadesPostProcessingSystem.RenderHadesToTarget, AresRenderTargetSystem.RenderToTargetWrapper,
///    ExoTwinsRenderTargetSystem.RenderToTargetWrapper: 30 Hz (or 20 Hz minimal/low_end) RT cadence
///    preserving the last valid RenderTarget2D with guaranteed first-frame warmup.
/// 4. AresPostProcessingSystem.DrawAresSilhouetteWrapper: preserves 100% of On_Main.DrawProjectiles
///    while skipping the 12-tap Gaussian WoTM.MotionBlurShader + per-frame float[12] allocation
///    under WARM/HOT, minimal, or low_end.
/// Uses strictly closed static generic delegates (100% MonoMod v25.4 &amp; Android AOT safe).
/// </summary>
internal sealed class WotmOptimizer
{
    private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static WotmOptimizer? activeInstance;

    private readonly List<IDisposable> hooks = new();

    private Action<object, Main>? invokeDrawProjOrig;
    private bool active;
    private bool wotmDetected;
    private bool yieldedToCompanion;
    private string fxMode = "adaptive"; // adaptive, minimal, off
    private bool isLowEndOrUltra;
    private bool lewStacked;
    private int liveThermalState = AioThermalGovernor.StateCool;
    private bool liveBossActive;

    private uint hadesCalls;
    private uint aresRtCalls;
    private uint twinsRtCalls;

    internal bool WotmDetected => wotmDetected;
    internal bool YieldedToCompanion => yieldedToCompanion;
    internal int HookCount => hooks.Count;

    internal int HeatDistortSkips { get; private set; }
    internal int ExoSkySkips { get; private set; }
    internal int RtCadenceSkips { get; private set; }
    internal int AresBlurSkips { get; private set; }

    internal void Bind(Assembly? wotmAsm, WotgPerfConfig cfg, AioCompanion companion, AioPatchHealth health)
    {
        Reset();
        fxMode = cfg.WotmFxMode;
        isLowEndOrUltra = cfg.IsLowEnd || cfg.IsUltra;

        if (wotmAsm is null)
        {
            wotmDetected = false;
            return;
        }

        wotmDetected = true;
        if (companion.YieldOverlappingToUO)
        {
            yieldedToCompanion = true;
            health.RecordYielded("WotmOpt", "UO");
            return;
        }

        if (fxMode == "off")
        {
            health.RecordAutoDisabled("WotmOpt", "cfg=off");
            return;
        }

        activeInstance = this;
        active = true;

        int heat = AttachHeatDistortionGuard(wotmAsm);
        int sky = AttachExoMechsSkyGuard(wotmAsm);
        int rts = AttachExoRtCadence(wotmAsm);
        int ares = AttachAresPostProcessGuard(wotmAsm);

        int total = hooks.Count;
        if (total > 0)
            health.RecordActive("WotmOpt", total, $"mode={fxMode},heat={heat},sky={sky},rt={rts},ares={ares}");
        else
            health.RecordAutoDisabled("WotmOpt", "no_targets");
    }

    internal void SyncState(int thermalState, bool bossActive, bool isLewStacked)
    {
        liveThermalState = thermalState;
        liveBossActive = bossActive;
        lewStacked = isLewStacked;
    }

    internal string BuildBootSummary()
    {
        if (!wotmDetected)
            return "wotm=absent";
        if (yieldedToCompanion)
            return "wotm=yielded(UO)";
        if (fxMode == "off")
            return "wotm=off";
        return $"wotm={hooks.Count}h(mode={fxMode})";
    }

    internal string BuildTelemetrySummary()
    {
        if (!wotmDetected || !active)
            return string.Empty;
        return $"wotm[heat={HeatDistortSkips},sky={ExoSkySkips},rt={RtCadenceSkips},blur={AresBlurSkips}]";
    }

    private bool IsAggressiveStripNow =>
        fxMode == "minimal" || isLowEndOrUltra || lewStacked;

    private bool ShouldSkipHeatDistortionNow()
    {
        if (!active || Main.gameMenu || Main.dedServ)
            return false;
        return IsAggressiveStripNow || liveThermalState >= AioThermalGovernor.StateWarm;
    }

    private bool ShouldSkipExoSkyNow()
    {
        if (!active || Main.gameMenu || Main.dedServ)
            return false;
        return IsAggressiveStripNow || liveThermalState == AioThermalGovernor.StateHot;
    }

    private bool ShouldSkipAresMotionBlurNow()
    {
        if (!active || Main.gameMenu || Main.dedServ)
            return false;
        return IsAggressiveStripNow || liveThermalState >= AioThermalGovernor.StateWarm;
    }

    private bool ShouldThrottleExoRtNow(ref uint callCounter)
    {
        if (!active || Main.gameMenu || Main.dedServ)
            return false;

        // Always allow the first call through so the RenderTarget2D is populated before any skip.
        uint seq = callCounter++;
        if (seq == 0u)
            return false;

        if (IsAggressiveStripNow)
            return (seq % 3u) != 0u; // 20 Hz cadence

        if (liveThermalState >= AioThermalGovernor.StateWarm || liveBossActive)
            return (seq & 1u) != 0u; // 30 Hz cadence

        return false;
    }

    // =========================================================================
    // 1. HeatDistortionSystem.PostUpdateEverything
    // =========================================================================
    private int AttachHeatDistortionGuard(Assembly wotmAsm)
    {
        try
        {
            Type? t = wotmAsm.GetType("WoTM.Core.Graphics.EffectManagers.HeatDistortionSystem", throwOnError: false);
            MethodInfo? m = t?.GetMethod("PostUpdateEverything", InstanceAny | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
            if (t is null || m is null || m.ReturnType != typeof(void))
                return 0;

            MethodInfo closed = typeof(WotmOptimizer)
                .GetMethod(nameof(OnHeatDistortionPostUpdate), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(t);
            Type origType = typeof(Action<>).MakeGenericType(t);
            Type hookType = typeof(Action<,>).MakeGenericType(origType, t);
            hooks.Add(RuntimeHookHelper.Create(m, Delegate.CreateDelegate(hookType, closed)));
            return 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:wotg] WoTM HeatDistortionSystem hook skipped: {ex.Message}");
            return 0;
        }
    }

    private static void OnHeatDistortionPostUpdate<TSelf>(Action<TSelf> orig, TSelf self)
        where TSelf : class
    {
        WotmOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldSkipHeatDistortionNow())
        {
            opt.HeatDistortSkips++;
            return;
        }
        orig(self);
    }

    // =========================================================================
    // 2. CustomExoMechsSky.Draw(SpriteBatch, float, float)
    // =========================================================================
    private int AttachExoMechsSkyGuard(Assembly wotmAsm)
    {
        try
        {
            Type? t = wotmAsm.GetType("WoTM.Content.NPCs.ExoMechs.SpecificManagers.CustomExoMechsSky", throwOnError: false);
            MethodInfo? m = t?.GetMethod(
                "Draw",
                InstanceAny | BindingFlags.DeclaredOnly,
                null,
                new[] { typeof(SpriteBatch), typeof(float), typeof(float) },
                null);
            if (t is null || m is null || m.ReturnType != typeof(void))
                return 0;

            MethodInfo closed = typeof(WotmOptimizer)
                .GetMethod(nameof(OnExoMechsSkyDraw), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(t);
            Type origType = typeof(Action<,,,>).MakeGenericType(t, typeof(SpriteBatch), typeof(float), typeof(float));
            Type hookType = typeof(Action<,,,,>).MakeGenericType(origType, t, typeof(SpriteBatch), typeof(float), typeof(float));
            hooks.Add(RuntimeHookHelper.Create(m, Delegate.CreateDelegate(hookType, closed)));
            return 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:wotg] WoTM CustomExoMechsSky hook skipped: {ex.Message}");
            return 0;
        }
    }

    private static void OnExoMechsSkyDraw<TSelf>(
        Action<TSelf, SpriteBatch, float, float> orig,
        TSelf self,
        SpriteBatch spriteBatch,
        float minDepth,
        float maxDepth)
        where TSelf : class
    {
        WotmOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldSkipExoSkyNow())
        {
            opt.ExoSkySkips++;
            return;
        }
        orig(self, spriteBatch, minDepth, maxDepth);
    }

    // =========================================================================
    // 3. Hades / Ares / ExoTwins RenderTarget Cadence (3 static void() hooks)
    // =========================================================================
    private int AttachExoRtCadence(Assembly wotmAsm)
    {
        int hooked = 0;

        hooked += TryHookStaticVoid(
            wotmAsm,
            "WoTM.Content.NPCs.ExoMechs.SpecificManagers.HadesPostProcessingSystem",
            "RenderHadesToTarget",
            OnRenderHadesToTarget);

        hooked += TryHookStaticVoid(
            wotmAsm,
            "WoTM.Content.NPCs.ExoMechs.Ares.AresRenderTargetSystem",
            "RenderToTargetWrapper",
            OnRenderAresToTarget);

        hooked += TryHookStaticVoid(
            wotmAsm,
            "WoTM.Content.NPCs.ExoMechs.ArtemisAndApollo.ExoTwinsRenderTargetSystem",
            "RenderToTargetWrapper",
            OnRenderExoTwinsToTarget);

        return hooked;
    }

    private int TryHookStaticVoid(Assembly asm, string typeName, string methodName, Action<Action> handler)
    {
        try
        {
            Type? t = asm.GetType(typeName, throwOnError: false);
            MethodInfo? m = t?.GetMethod(methodName, StaticAny, null, Type.EmptyTypes, null);
            if (m is null || m.ReturnType != typeof(void))
                return 0;

            hooks.Add(RuntimeHookHelper.Create(m, handler));
            return 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:wotg] WoTM {typeName}.{methodName} hook skipped: {ex.Message}");
            return 0;
        }
    }

    private static void OnRenderHadesToTarget(Action orig)
    {
        WotmOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldThrottleExoRtNow(ref opt.hadesCalls))
        {
            opt.RtCadenceSkips++;
            return;
        }
        orig();
    }

    private static void OnRenderAresToTarget(Action orig)
    {
        WotmOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldThrottleExoRtNow(ref opt.aresRtCalls))
        {
            opt.RtCadenceSkips++;
            return;
        }
        orig();
    }

    private static void OnRenderExoTwinsToTarget(Action orig)
    {
        WotmOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldThrottleExoRtNow(ref opt.twinsRtCalls))
        {
            opt.RtCadenceSkips++;
            return;
        }
        orig();
    }

    // =========================================================================
    // 4. AresPostProcessingSystem.DrawAresSilhouetteWrapper (12-tap MotionBlur)
    // =========================================================================
    private int AttachAresPostProcessGuard(Assembly wotmAsm)
    {
        try
        {
            Type? t = wotmAsm.GetType("WoTM.Content.NPCs.ExoMechs.Ares.AresPostProcessingSystem", throwOnError: false);
            if (t is null)
                return 0;

            MethodInfo[] methods = t.GetMethods(StaticAny);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.Name != "DrawAresSilhouetteWrapper" || m.ReturnType != typeof(void))
                    continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 2 &&
                    typeof(Delegate).IsAssignableFrom(ps[0].ParameterType) &&
                    ps[1].ParameterType == typeof(Main))
                {
                    Type origDelType = ps[0].ParameterType;
                    ParameterExpression dP = Expression.Parameter(typeof(object), "d");
                    ParameterExpression mP = Expression.Parameter(typeof(Main), "m");
                    invokeDrawProjOrig = Expression.Lambda<Action<object, Main>>(
                        Expression.Invoke(Expression.Convert(dP, origDelType), mP), dP, mP)
                        .Compile(preferInterpretation: true);

                    MethodInfo closed = typeof(WotmOptimizer)
                        .GetMethod(nameof(OnDrawAresSilhouette), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(origDelType);
                    Type origType = typeof(Action<,>).MakeGenericType(origDelType, typeof(Main));
                    Type hookType = typeof(Action<,,>).MakeGenericType(origType, origDelType, typeof(Main));
                    hooks.Add(RuntimeHookHelper.Create(m, Delegate.CreateDelegate(hookType, closed)));
                    return 1;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:wotg] WoTM AresPostProcessingSystem hook skipped: {ex.Message}");
            invokeDrawProjOrig = null;
        }
        return 0;
    }

    private static void OnDrawAresSilhouette<TOrig>(
        Action<TOrig, Main> origHook,
        TOrig origDrawProjectiles,
        Main main)
        where TOrig : Delegate
    {
        WotmOptimizer? opt = activeInstance;
        if (opt is not null && opt.invokeDrawProjOrig is not null && opt.ShouldSkipAresMotionBlurNow())
        {
            // ALWAYS invoke origDrawProjectiles(main) first so 100% of projectiles render untouched!
            opt.AresBlurSkips++;
            opt.invokeDrawProjOrig(origDrawProjectiles, main);
            return;
        }

        origHook(origDrawProjectiles, main);
    }

    internal void Reset()
    {
        active = false;
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        for (int i = hooks.Count - 1; i >= 0; i--)
        {
            try { hooks[i].Dispose(); } catch { }
        }
        hooks.Clear();

        invokeDrawProjOrig = null;
        wotmDetected = false;
        yieldedToCompanion = false;
        lewStacked = false;
        hadesCalls = 0u;
        aresRtCalls = 0u;
        twinsRtCalls = 0u;
        HeatDistortSkips = 0;
        ExoSkySkips = 0;
        RtCadenceSkips = 0;
        AresBlurSkips = 0;
    }
}
