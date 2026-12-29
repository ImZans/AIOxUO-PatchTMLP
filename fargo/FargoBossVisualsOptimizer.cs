#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.Graphics.Effects;
using Terraria.ModLoader;

using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Fargo;

/// <summary>
/// Optimizes Fargo's Souls v2.0 boss full-screen RenderTarget pipelines, CustomSkies,
/// Filters.Scene screen shaders, ClientConfig, and static RenderTarget2D leaks:
/// 1. FlameFieldRenderer and EridanusDeathrayRenderer zero-alloc boss-active guards
///    (eliminates 3x per-frame LINQ scans of all 1000 projectiles across the entire game).
/// 2. ShockwaveRenderer zero-RT fallback (routes CanSpawn to false under load/ultra so
///    Fargo's official lightweight DrawRetroShockwaves runs with 0 RT switches) + cap.
/// 3. BlackHoleRenderer (2x RT + leak-free list clear) and BossScreamRenderer/ScreamParticleRenderer guards.
/// 4. Auto-discovered 11 CustomSky adaptive/off bypass (incl. MutantSky 4-shader sky).
/// 5. Fargo Filters.Scene suppression under load/minimal mode.
/// 6. ClientConfig auto-tuning with guaranteed original-value restore on Dispose().
/// 7. 4-tick GPU-fence static RenderTarget2D leak guard.
/// </summary>
internal sealed class FargoBossVisualsOptimizer
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly string[] HeavySceneFilterKeys =
    {
        "FargowiltasSouls:BlackHoleDistortion",
        "FargowiltasSouls:ShockwaveDistort",
        "FargowiltasSouls:Shockwave",
        "FargowiltasSouls:Scream",
        "FargowiltasSouls:FinalSpark",
        "FargowiltasSouls:Invert",
        "CrystalDestructionVortex2",
    };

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

    private static FargoBossVisualsOptimizer? active;

    private readonly List<IDisposable> hooks = new();
    private FargoPerfConfig cfg = null!;
    private FargoThermalGovernor gov = null!;
    private FargoMicroProfiler prof = null!;

    internal int HooksAttempted { get; private set; }
    internal int HooksInstalled { get; private set; }
    internal int SkyHooksInstalled { get; private set; }
    internal int LeakedRtDisposed { get; private set; }
    internal List<string> MissedHooks { get; } = new();

    // EModeGlobalNPC boss index fields
    private FieldInfo? abomBossField;
    private FieldInfo? championBossField;
    private PropertyInfo? eridanusActuallyDrawingProp;
    private Action<object, Main>? drawProjectilesOrigInvoker;

    // ShockwaveRenderer & BlackHoleRenderer fields
    private FieldInfo? activeShockwavesField;
    private FieldInfo? blackHolesListField;

    // ClientConfig restore state
    private object? clientConfigInst;
    private FieldInfo? cfgParticleLimitField;
    private FieldInfo? cfgScreenshakeField;
    private FieldInfo? cfgAllowCameraField;
    private bool clientConfigModified;
    private int origParticleLimit;
    private float origScreenshake;
    private bool origAllowCamera;

    // 4-tick static RT leak guard
    private readonly List<TrackedRtField> trackedRtFields = new();
    private readonly Queue<PendingDisposeRt> pendingRtDisposals = new();

    internal void Initialize(Assembly? fargoAsm, FargoPerfConfig config, FargoThermalGovernor governor, FargoMicroProfiler profiler)
    {
        cfg = config;
        gov = governor;
        prof = profiler;
        active = this;

        if (fargoAsm is null)
            return;

        ResolveBossIndexFields(fargoAsm);
        InstallFlameAndEridanusGuards(fargoAsm);
        InstallShockwaveBlackHoleScreamGuards(fargoAsm);
        InstallCustomSkyHooks(fargoAsm);
        ApplyClientConfig(fargoAsm);

        if (cfg.FixRenderTargetLeak)
            DiscoverStaticRenderTargets(fargoAsm);
    }

    internal void TickMainThread(ulong tickCounter)
    {
        if ((tickCounter % 6UL) == 0UL)
            StepSceneFilters();

        if (cfg.FixRenderTargetLeak && (tickCounter % 15UL) == 0UL)
            StepRenderTargetLeakGuard(tickCounter);
    }

    internal void Dispose()
    {
        active = null;
        for (int i = hooks.Count - 1; i >= 0; i--)
        {
            try { hooks[i].Dispose(); } catch { }
        }
        hooks.Clear();

        RestoreClientConfig();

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

    // ==================== 1. FLAMEFIELD & ERIDANUS ZERO-ALLOC BOSS GUARDS ====================

    private void ResolveBossIndexFields(Assembly fargoAsm)
    {
        Type? emodeNpc = fargoAsm.GetType("FargowiltasSouls.Core.Globals.EModeGlobalNPC", false);
        if (emodeNpc is null)
            return;

        abomBossField = emodeNpc.GetField("abomBoss", AnyFlags);
        championBossField = emodeNpc.GetField("championBoss", AnyFlags);
    }

    private void InstallFlameAndEridanusGuards(Assembly fargoAsm)
    {
        Type? flameType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Renderers.FlameFieldRenderer", false);
        if (flameType is not null && abomBossField is not null)
        {
            HookOneArgInstance(flameType, "PrepareTarget", nameof(OnFlamePrepareTarget), "FlameFieldRenderer.PrepareTarget");

            HooksAttempted++;
            try
            {
                MethodInfo? drawProj = flameType.GetMethod("DrawProjectiles", AnyFlags);
                if (drawProj is not null && !drawProj.IsStatic)
                {
                    ParameterInfo[] ps = drawProj.GetParameters();
                    if (ps.Length == 2 && typeof(Delegate).IsAssignableFrom(ps[0].ParameterType) && ps[1].ParameterType == typeof(Main))
                    {
                        Type origDrawProjType = ps[0].ParameterType;
                        drawProjectilesOrigInvoker = CompileOneMainArgDelegateInvoker(origDrawProjType);
                        if (drawProjectilesOrigInvoker is not null)
                        {
                            MethodInfo closed = typeof(FargoBossVisualsOptimizer)
                                .GetMethod(nameof(OnFlameDrawProjectiles), BindingFlags.Static | BindingFlags.NonPublic)!
                                .MakeGenericMethod(flameType, origDrawProjType);
                            Type origType = typeof(Action<,,>).MakeGenericType(flameType, origDrawProjType, typeof(Main));
                            Type hookType = typeof(Action<,,,>).MakeGenericType(origType, flameType, origDrawProjType, typeof(Main));
                            Delegate detour = Delegate.CreateDelegate(hookType, closed);
                            hooks.Add(RuntimeHookHelper.Create(drawProj, detour));
                            HooksInstalled++;
                        }
                        else
                        {
                            MissedHooks.Add("FlameFieldRenderer.DrawProjectiles(invoker)");
                        }
                    }
                    else
                    {
                        MissedHooks.Add("FlameFieldRenderer.DrawProjectiles(sig)");
                    }
                }
                else
                {
                    MissedHooks.Add("FlameFieldRenderer.DrawProjectiles");
                }
            }
            catch (Exception ex)
            {
                MissedHooks.Add($"FlameFieldRenderer.DrawProjectiles({ex.GetType().Name})");
            }
        }

        Type? eridanusType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Renderers.EridanusDeathrayRenderer", false);
        if (eridanusType is not null && championBossField is not null)
        {
            eridanusActuallyDrawingProp = eridanusType.GetProperty("ActuallyDrawing", AnyFlags);
            HookOneArgInstance(eridanusType, "PrepareDeathrayTarget", nameof(OnEridanusPrepareTarget), "EridanusDeathrayRenderer.PrepareDeathrayTarget");
        }
    }

    // ==================== 2. SHOCKWAVE, BLACKHOLE & BOSS SCREAM GUARDS ====================

    private void InstallShockwaveBlackHoleScreamGuards(Assembly fargoAsm)
    {
        Type? swType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Renderers.ShockwaveRenderer", false);
        if (swType is not null)
        {
            activeShockwavesField = swType.GetField("activeShockwaves", AnyFlags);

            // Hook get_CanSpawn -> returns false under ultra/HOT to route to zero-RT DrawRetroShockwaves!
            HooksAttempted++;
            try
            {
                MethodInfo? getter = swType.GetProperty("CanSpawn", AnyFlags)?.GetGetMethod(true);
                if (getter is not null && getter.IsStatic && getter.ReturnType == typeof(bool))
                {
                    Delegate detour = (Func<Func<bool>, bool>)OnShockwaveCanSpawn;
                    hooks.Add(RuntimeHookHelper.Create(getter, detour));
                    HooksInstalled++;
                }
                else
                {
                    MissedHooks.Add("ShockwaveRenderer.get_CanSpawn");
                }
            }
            catch (Exception ex)
            {
                MissedHooks.Add($"ShockwaveRenderer.CanSpawn({ex.GetType().Name})");
            }

            // Hook ShockwaveRenderer.Spawn(Shockwave) for tighter mobile cap
            HooksAttempted++;
            try
            {
                MethodInfo? spawn = swType.GetMethod("Spawn", AnyFlags);
                if (spawn is not null && spawn.IsStatic && spawn.GetParameters().Length == 1)
                {
                    Type swStructType = spawn.GetParameters()[0].ParameterType;
                    MethodInfo closed = typeof(FargoBossVisualsOptimizer)
                        .GetMethod(nameof(OnShockwaveSpawn), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(swStructType);
                    Type origType = typeof(Action<>).MakeGenericType(swStructType);
                    Type hookType = typeof(Action<,>).MakeGenericType(origType, swStructType);
                    Delegate detour = Delegate.CreateDelegate(hookType, closed);
                    hooks.Add(RuntimeHookHelper.Create(spawn, detour));
                    HooksInstalled++;
                }
                else
                {
                    MissedHooks.Add("ShockwaveRenderer.Spawn");
                }
            }
            catch (Exception ex)
            {
                MissedHooks.Add($"ShockwaveRenderer.Spawn({ex.GetType().Name})");
            }
        }

        Type? bhType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Renderers.BlackHoleRenderer", false);
        if (bhType is not null)
        {
            blackHolesListField = bhType.GetField("blackHoles", AnyFlags);
            HookOneArgInstance(bhType, "PrepareBlackHoleTarget", nameof(OnBlackHolePrepareTarget), "BlackHoleRenderer.PrepareBlackHoleTarget");
            HookOneArgInstance(bhType, "PrepareOverHoleTarget", nameof(OnBlackHolePrepareOverTarget), "BlackHoleRenderer.PrepareOverHoleTarget");
            HookZeroArgInstance(bhType, "ActivateFilter", nameof(OnBlackHoleActivateFilter), "BlackHoleRenderer.ActivateFilter");
        }

        Type? screamSysType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Renderers.BossScreamRenderer", false);
        if (screamSysType is not null)
            HookZeroArgInstance(screamSysType, "SetFilter", nameof(OnBossScreamSetFilter), "BossScreamRenderer.SetFilter");

        Type? screamRendType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Particles.ScreamParticleRenderer", false);
        if (screamRendType is not null)
            HookOneArgInstance(screamRendType, "PrepareRenderTarget", nameof(OnScreamPrepareTarget), "ScreamParticleRenderer.PrepareRenderTarget");
    }

    // ==================== 3. AUTO-DISCOVERED 11 CUSTOM SKIES ====================

    private void InstallCustomSkyHooks(Assembly fargoAsm)
    {
        Type[] types;
        try { types = fargoAsm.GetTypes(); }
        catch (ReflectionTypeLoadException rtle) { types = Array.FindAll(rtle.Types, t => t is not null)!; }
        catch { return; }

        Type[] drawSig = { typeof(SpriteBatch), typeof(float), typeof(float) };
        for (int i = 0; i < types.Length; i++)
        {
            Type t = types[i];
            if (t.IsAbstract || !typeof(CustomSky).IsAssignableFrom(t))
                continue;
            string ns = t.Namespace ?? string.Empty;
            if (!ns.StartsWith("FargowiltasSouls", StringComparison.Ordinal))
                continue;

            MethodInfo? draw = t.GetMethod("Draw", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly, null, drawSig, null);
            if (draw is null)
                continue;

            HooksAttempted++;
            try
            {
                MethodInfo closed = typeof(FargoBossVisualsOptimizer)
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

    // ==================== 4. SCENE FILTERS & CLIENT CONFIG ====================

    private void StepSceneFilters()
    {
        string mode = cfg.ScreenFilterMode;
        if (string.Equals(mode, "full", StringComparison.OrdinalIgnoreCase))
            return;

        bool suppress = string.Equals(mode, "minimal", StringComparison.OrdinalIgnoreCase)
            || gov.State >= FargoThermalGovernor.StateHot
            || (gov.State >= FargoThermalGovernor.StateWarm && gov.IsBossActive);
        if (!suppress)
            return;

        FilterManager? scene = Filters.Scene;
        if (scene is null)
            return;

        for (int i = 0; i < HeavySceneFilterKeys.Length; i++)
        {
            string key = HeavySceneFilterKeys[i];
            try
            {
                Filter? f = scene[key];
                if (f is not null && f.IsActive())
                {
                    f.Opacity = 0f;
                    scene.Deactivate(key);
                    prof.RecordFilterSuppressed();
                }
            }
            catch { }
        }
    }

    private void ApplyClientConfig(Assembly fargoAsm)
    {
        if (!cfg.OptimizeClientConfig)
            return;

        try
        {
            Type? cfgType = fargoAsm.GetType("FargowiltasSouls.Core.ClientConfig", false);
            if (cfgType is null)
                return;

            FieldInfo? instField = cfgType.GetField("Instance", AnyFlags);
            object? inst = instField?.GetValue(null);
            if (inst is null)
            {
                MethodInfo? getInst = typeof(ModContent).GetMethod(nameof(ModContent.GetInstance), BindingFlags.Public | BindingFlags.Static);
                if (getInst is not null && getInst.IsGenericMethodDefinition)
                    inst = getInst.MakeGenericMethod(cfgType).Invoke(null, null);
            }
            if (inst is null)
                return;

            clientConfigInst = inst;
            cfgParticleLimitField = cfgType.GetField("ParticleLimit", AnyFlags);
            cfgScreenshakeField = cfgType.GetField("ScreenshakeStrength", AnyFlags);
            cfgAllowCameraField = cfgType.GetField("AllowCameraEffects", AnyFlags);

            if (cfgParticleLimitField is not null && cfgParticleLimitField.FieldType == typeof(int))
            {
                origParticleLimit = (int)(cfgParticleLimitField.GetValue(inst) ?? 5000);
                if (cfg.MaxFargoParticles < origParticleLimit)
                    cfgParticleLimitField.SetValue(inst, cfg.MaxFargoParticles);
                clientConfigModified = true;
            }

            if (cfgScreenshakeField is not null && cfgScreenshakeField.FieldType == typeof(float))
            {
                origScreenshake = (float)(cfgScreenshakeField.GetValue(inst) ?? 1f);
                if (cfg.IsUltra && origScreenshake > 0.35f)
                {
                    cfgScreenshakeField.SetValue(inst, 0.35f);
                    clientConfigModified = true;
                }
            }

            if (cfgAllowCameraField is not null && cfgAllowCameraField.FieldType == typeof(bool))
            {
                origAllowCamera = (bool)(cfgAllowCameraField.GetValue(inst) ?? true);
                if (cfg.IsUltra && origAllowCamera)
                {
                    cfgAllowCameraField.SetValue(inst, false);
                    clientConfigModified = true;
                }
            }
        }
        catch { }
    }

    private void RestoreClientConfig()
    {
        if (!clientConfigModified || clientConfigInst is null)
            return;

        try
        {
            cfgParticleLimitField?.SetValue(clientConfigInst, origParticleLimit);
            cfgScreenshakeField?.SetValue(clientConfigInst, origScreenshake);
            cfgAllowCameraField?.SetValue(clientConfigInst, origAllowCamera);
        }
        catch { }

        clientConfigModified = false;
    }

    // ==================== 5. 4-TICK RENDER TARGET LEAK GUARD ====================

    private void DiscoverStaticRenderTargets(Assembly fargoAsm)
    {
        Type[] types;
        try { types = fargoAsm.GetTypes(); }
        catch (ReflectionTypeLoadException rtle) { types = Array.FindAll(rtle.Types, t => t is not null)!; }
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

    private static void OnFlamePrepareTarget<TRend, TGameTime>(Action<TRend, TGameTime> orig, TRend self, TGameTime gt)
    {
        FargoBossVisualsOptimizer? opt = active;
        if (opt is not null && !opt.IsAbomAlive())
        {
            opt.prof.RecordBossScanSkipped();
            return;
        }
        orig(self, gt);
    }

    private static void OnFlameDrawProjectiles<TRend, TOrigDraw>(Action<TRend, TOrigDraw, Main> orig, TRend self, TOrigDraw mainOrig, Main main)
    {
        FargoBossVisualsOptimizer? opt = active;
        if (opt is not null && opt.drawProjectilesOrigInvoker is not null && !opt.IsAbomAlive())
        {
            opt.prof.RecordBossScanSkipped();
            opt.drawProjectilesOrigInvoker(mainOrig!, main);
            return;
        }
        orig(self, mainOrig, main);
    }

    private static void OnEridanusPrepareTarget<TRend, TGameTime>(Action<TRend, TGameTime> orig, TRend self, TGameTime gt)
    {
        FargoBossVisualsOptimizer? opt = active;
        if (opt is not null && !opt.IsChampionAlive())
        {
            try { opt.eridanusActuallyDrawingProp?.GetSetMethod(true)?.Invoke(null, new object[] { false }); } catch { }
            opt.prof.RecordBossScanSkipped();
            return;
        }
        orig(self, gt);
    }

    private static bool OnShockwaveCanSpawn(Func<bool> orig)
    {
        FargoBossVisualsOptimizer? opt = active;
        if (opt is not null && opt.ShouldBypassBossFxRt())
        {
            opt.prof.RecordFxRtSkipped();
            return false; // Routes cleanly to zero-RT DrawRetroShockwaves!
        }
        return orig();
    }

    private static void OnShockwaveSpawn<TShockwave>(Action<TShockwave> orig, TShockwave sw)
    {
        FargoBossVisualsOptimizer? opt = active;
        if (opt is not null && opt.activeShockwavesField?.GetValue(null) is ICollection col)
        {
            int cap = opt.cfg.IsUltra ? 24 : (opt.cfg.IsQuality ? 120 : 60);
            if (opt.gov.State >= FargoThermalGovernor.StateHot)
                cap = Math.Max(12, cap / 2);

            if (col.Count >= cap)
            {
                opt.prof.RecordFxRtSkipped();
                return;
            }
        }
        orig(sw);
    }

    private static void OnBlackHolePrepareTarget<TRend, TGameTime>(Action<TRend, TGameTime> orig, TRend self, TGameTime gt)
    {
        FargoBossVisualsOptimizer? opt = active;
        if (opt is not null && opt.ShouldBypassBossFxRt())
        {
            opt.ClearBlackHoleList();
            opt.prof.RecordFxRtSkipped();
            return;
        }
        orig(self, gt);
    }

    private static void OnBlackHolePrepareOverTarget<TRend, TGameTime>(Action<TRend, TGameTime> orig, TRend self, TGameTime gt)
    {
        FargoBossVisualsOptimizer? opt = active;
        if (opt is not null && opt.ShouldBypassBossFxRt())
        {
            opt.prof.RecordFxRtSkipped();
            return;
        }
        orig(self, gt);
    }

    private static void OnBlackHoleActivateFilter<TRend>(Action<TRend> orig, TRend self)
    {
        FargoBossVisualsOptimizer? opt = active;
        if (opt is not null && opt.ShouldBypassBossFxRt())
        {
            opt.ClearBlackHoleList();
            // Still call orig once blackHoles is empty so BlackHoleRenderer cleanly deactivates its filter!
        }
        orig(self);
    }

    private static void OnBossScreamSetFilter<TRend>(Action<TRend> orig, TRend self)
    {
        FargoBossVisualsOptimizer? opt = active;
        if (opt is not null && opt.ShouldBypassBossFxRt())
        {
            opt.prof.RecordFxRtSkipped();
            return;
        }
        orig(self);
    }

    private static void OnScreamPrepareTarget<TRend, TGameTime>(Action<TRend, TGameTime> orig, TRend self, TGameTime gt)
    {
        FargoBossVisualsOptimizer? opt = active;
        if (opt is not null && opt.ShouldBypassBossFxRt())
        {
            opt.prof.RecordFxRtSkipped();
            return;
        }
        orig(self, gt);
    }

    private static void OnCustomSkyDraw<TSky>(Action<TSky, SpriteBatch, float, float> orig, TSky self, SpriteBatch spriteBatch, float minDepth, float maxDepth)
    {
        FargoBossVisualsOptimizer? opt = active;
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
                if (thermal >= FargoThermalGovernor.StateHot || (thermal >= FargoThermalGovernor.StateWarm && opt.gov.IsBulletHell))
                {
                    opt.prof.RecordSkySkipped();
                    return;
                }
            }
        }
        orig(self, spriteBatch, minDepth, maxDepth);
    }

    // ==================== HELPERS ====================

    private bool ShouldBypassBossFxRt()
    {
        string mode = cfg.BossFxRtMode;
        if (string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(mode, "full", StringComparison.OrdinalIgnoreCase))
            return false;

        return gov.State >= FargoThermalGovernor.StateHot
            || (cfg.IsUltra && gov.State >= FargoThermalGovernor.StateWarm);
    }

    private void ClearBlackHoleList()
    {
        try
        {
            if (blackHolesListField?.GetValue(null) is IList list && list.Count > 0)
                list.Clear();
        }
        catch { }
    }

    private bool IsAbomAlive() => IsBossIndexAlive(abomBossField);
    private bool IsChampionAlive() => IsBossIndexAlive(championBossField);

    private static bool IsBossIndexAlive(FieldInfo? field)
    {
        if (field is null)
            return true;
        try
        {
            int idx = (int)(field.GetValue(null) ?? -1);
            NPC[]? npcs = Main.npc;
            return idx >= 0 && npcs is not null && idx < npcs.Length && npcs[idx] is not null && npcs[idx].active;
        }
        catch
        {
            return true;
        }
    }

    private void HookZeroArgInstance(Type targetType, string methodName, string detourName, string label)
    {
        HooksAttempted++;
        try
        {
            MethodInfo? m = targetType.GetMethod(methodName, AnyFlags, null, Type.EmptyTypes, null);
            if (m is not null && !m.IsStatic)
            {
                MethodInfo closed = typeof(FargoBossVisualsOptimizer)
                    .GetMethod(detourName, BindingFlags.Static | BindingFlags.NonPublic)!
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

    private void HookOneArgInstance(Type targetType, string methodName, string detourName, string label)
    {
        HooksAttempted++;
        try
        {
            MethodInfo? m = targetType.GetMethod(methodName, AnyFlags);
            if (m is not null && !m.IsStatic && m.GetParameters().Length == 1)
            {
                Type argType = m.GetParameters()[0].ParameterType;
                MethodInfo closed = typeof(FargoBossVisualsOptimizer)
                    .GetMethod(detourName, BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(targetType, argType);
                Type origType = typeof(Action<,>).MakeGenericType(targetType, argType);
                Type hookType = typeof(Action<,,>).MakeGenericType(origType, targetType, argType);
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

    private static Action<object, Main>? CompileOneMainArgDelegateInvoker(Type delegateType)
    {
        MethodInfo? invoke = delegateType.GetMethod("Invoke");
        if (invoke is null || invoke.ReturnType != typeof(void))
            return null;
        ParameterInfo[] ps = invoke.GetParameters();
        if (ps.Length != 1 || ps[0].ParameterType != typeof(Main))
            return null;

        ParameterExpression pDel = Expression.Parameter(typeof(object), "d");
        ParameterExpression pMain = Expression.Parameter(typeof(Main), "m");
        MethodCallExpression call = Expression.Call(Expression.Convert(pDel, delegateType), invoke, pMain);
        return Expression.Lambda<Action<object, Main>>(call, pDel, pMain).Compile();
    }
}
