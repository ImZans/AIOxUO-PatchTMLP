#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.Graphics.Effects;
using Terraria.Graphics.Renderers;
using Terraria.ModLoader;

namespace Dimensity8300AIO.FargoLe;

/// <summary>
/// Aggressive Low-End Stripper for Fargo's Souls (v2.0+) and Calamity - Fargo's Souls DLC (FargowiltasCrossmod):
/// 1. Locked lean FargowiltasSouls.Core.ClientConfig (ParticleLimit, ScreenshakeStrength=0, AllowCameraEffects=false),
///    cleanly restored on Main.gameMenu and Reset().
/// 2. Lean self-contained Fargo hooks (ONLY in standalone-LEF mode when AIO 4 &amp; UO are OFF -> 0 double-hooks!):
///    - FargoSoulsUtil.RenderTrail direct-draw RT bypass (eliminates up to 96 RT switches/frame!).
///    - BaseDeathray.CutTiles storm guard (&lt;= 3-4 checks/tick).
///    - GlobalParticleSystem.AddParticleToSystem spawn cap with IPooledParticle.RestInPool() leak fix
///      (ALWAYS preserves HallowEnchantBarrierParticle &amp; ScreamParticle!).
///    - MetaballSystem.DrawMetaballs idle skip + aggressive *MetaballParticle.SpawnParticle cap.
///    - Namespace-scoped FargowiltasSouls CustomSky stripper.
/// 3. Fargo DLC (FargowiltasCrossmod) Low-End Stripper:
///    - Namespace-scoped FargowiltasCrossmod CustomSky stripper (Permafrost, HiveMind, MutantDLC, ExoMechs, OldDuke).
///    - OldDukeFireParticleSystemManager.RenderParticles throttle/idle skip.
///    - HadesPostProcessingSystem.DrawHadesTarget &amp; ExoTwins/Ares fullscreen RT cadence guard on extreme_3gb/ultra_4gb
///      while preserving boss hitboxes and projectiles 100%.
/// </summary>
internal sealed class FargoLeStripper
{
    private const BindingFlags AnyFlags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void SkyDrawOrig<TSky>(TSky self, SpriteBatch spriteBatch, float minDepth, float maxDepth);
    private delegate void SkyDrawHook<TSky>(SkyDrawOrig<TSky> orig, TSky self, SpriteBatch spriteBatch, float minDepth, float maxDepth);
    private delegate void CutTilesOrig<TRay>(TRay self);
    private delegate void CutTilesHook<TRay>(CutTilesOrig<TRay> orig, TRay self);
    private delegate void RenderTrailOrig(
        Vector2[] positions, Func<float, float> widthFn, Func<float, Color> colorFn,
        Vector2 offset, Effect shader, int smoothingSegments, BlendState? blendState);
    private delegate void RenderTrailHook(
        RenderTrailOrig orig, Vector2[] positions, Func<float, float> widthFn, Func<float, Color> colorFn,
        Vector2 offset, Effect shader, int smoothingSegments, BlendState? blendState);

    private static FargoLeStripper? activeInstance;

    private readonly List<IDisposable> hooks = new();
    private readonly List<Func<IList?>> fargoMetaballLists = new();
    private readonly List<Func<IList?>> fargoParticleLists = new();

    private FargoLeConfig cfg = new();
    private AioCompanion companion = new();

    // Locked Fargo ClientConfig
    private object? fargoCfgInstance;
    private FieldInfo? cfgParticleLimitField;
    private FieldInfo? cfgScreenshakeField;
    private FieldInfo? cfgCameraEffectsField;
    private bool hasOrigPrtLimit, hasOrigShake, hasOrigCam;
    private int origPrtLimit;
    private float origShake;
    private bool origCam;
    private bool appliedCfg;
    private bool wasInMenu = true;

    // Lean Fargo particle/metaball/trail state
    private Type? barrierParticleType;
    private Type? screamParticleType;
    private Func<object, Vector2>? getParticlePos;
    private Func<IList?>? getMetaballsMasterList;
    private Func<object, bool>? getMetaballShouldRender;
    private Action<IReadOnlyList<Vector3>, Func<float, float>, Func<float, Color>, Effect, int, BlendState?>? directTrailDraw;
    private readonly List<Vector3> trailScratch = new(64);
    private uint lastCutTilesTick;
    private int cutTilesThisTick;

    // Live state
    private volatile bool active;
    private int liveState = AioThermalGovernor.StateCool;
    private bool liveBossActive;
    private uint dlcDrawFrame;

    internal bool ConfigBound => fargoCfgInstance is not null;
    internal bool DirectTrailReady => directTrailDraw is not null;
    internal int FargoCoreHooks { get; private set; }
    internal int FargoSkyHooks { get; private set; }
    internal int DlcHooks { get; private set; }
    internal int HookCount => hooks.Count;

    internal int TrailsDirectDrawn { get; private set; }
    internal int CutTilesSkipped { get; private set; }
    internal int ParticlesBlocked { get; private set; }
    internal int MetaballsBlocked { get; private set; }
    internal int SkiesSkipped { get; private set; }
    internal int DlcFxSkipped { get; private set; }

    internal void Bind(
        Assembly? fargoAsm,
        Assembly? dlcAsm,
        FargoLeConfig config,
        AioCompanion comp,
        bool stackedWithAio4,
        bool yieldedToUO,
        AioPatchHealth health)
    {
        Reset();
        cfg = config;
        companion = comp;
        activeInstance = this;
        active = true;

        if (yieldedToUO)
        {
            health.RecordYielded("LefStripper", "UO");
            return;
        }

        if (fargoAsm is not null)
        {
            BindReadOnlyFargoPools(fargoAsm);

            if (cfg.LockFargoClientConfig)
            {
                BindFargoClientConfig(fargoAsm);
                if (ConfigBound)
                    health.RecordActive("LefFargoCfg", 0, $"prt={cfg.MaxFargoParticles}");
                else
                    health.RecordAutoDisabled("LefFargoCfg", "cfg_missing");
            }
            else
            {
                health.RecordAutoDisabled("LefFargoCfg", "cfg=off");
            }

            if (stackedWithAio4)
            {
                // ZERO double-hooks when AIO 4 is active!
                health.RecordYielded("LefLeanFargoHooks", "AIO_4(tightened)");
            }
            else
            {
                InstallStandaloneFargoHooks(fargoAsm, health);
            }
        }

        if (dlcAsm is not null && cfg.FargoDlcStrip)
        {
            InstallFargoDlcStripHooks(dlcAsm, stackedWithAio4, health);
        }
        else if (dlcAsm is not null)
        {
            health.RecordAutoDisabled("LefFargoDlc", "cfg=off");
        }
    }

    internal void SyncState(int state, bool bossActive)
    {
        liveState = state;
        liveBossActive = bossActive;

        if (!active || Main.dedServ)
            return;

        if (Main.gameMenu)
        {
            if (!wasInMenu)
            {
                wasInMenu = true;
                RestoreFargoClientConfig();
            }
            return;
        }

        wasInMenu = false;
        ApplyFargoClientConfig(state);
    }

    internal void TrimPoolsUnderRamPressure()
    {
        int prtCap = cfg.EffectiveParticleCap(liveState);
        for (int i = 0; i < fargoParticleLists.Count; i++)
        {
            try
            {
                IList? list = fargoParticleLists[i]();
                if (list is null || list.Count <= prtCap)
                    continue;
                int excess = list.Count - prtCap;
                for (int k = 0; k < excess && list.Count > prtCap; k++)
                {
                    object? p = list[0];
                    if (p is not null && IsProtectedFargoParticle(p))
                        break;
                    if (p is IPooledParticle pooled)
                    {
                        try { pooled.RestInPool(); } catch { }
                    }
                    list.RemoveAt(0);
                }
            }
            catch { }
        }

        int mbCap = cfg.EffectiveMetaballCap(liveState);
        for (int i = 0; i < fargoMetaballLists.Count; i++)
        {
            try
            {
                IList? list = fargoMetaballLists[i]();
                if (list is null || list.Count <= mbCap)
                    continue;
                while (list.Count > mbCap)
                    list.RemoveAt(0);
            }
            catch { }
        }
    }

    internal void ClearPoolsOnWorldUnload()
    {
        for (int i = 0; i < fargoMetaballLists.Count; i++)
        {
            try { fargoMetaballLists[i]()?.Clear(); }
            catch { }
        }
    }

    private void BindReadOnlyFargoPools(Assembly fargoAsm)
    {
        try
        {
            barrierParticleType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Particles.HallowEnchantBarrierParticle", false);
            screamParticleType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Particles.ScreamParticle", false);

            Type? basePrt = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Particles.ParticleCore.BaseParticle", false);
            if (basePrt is not null)
            {
                FieldInfo? posField = basePrt.GetField("Position", InstanceAny);
                if (posField is not null && posField.FieldType == typeof(Vector2))
                {
                    ParameterExpression p = Expression.Parameter(typeof(object), "o");
                    getParticlePos = Expression.Lambda<Func<object, Vector2>>(
                        Expression.Field(Expression.Convert(p, basePrt), posField), p).Compile(preferInterpretation: true);
                }
            }

            Type? mbSys = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Metaballs.MetaballSystem", false);
            Type? mbBase = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Metaballs.Metaball", false);
            if (mbSys is not null)
            {
                FieldInfo? mbField = mbSys.GetField("metaballs", StaticAny);
                if (mbField is not null)
                {
                    getMetaballsMasterList = Expression.Lambda<Func<IList?>>(
                        Expression.TypeAs(Expression.Field(null, mbField), typeof(IList))).Compile(preferInterpretation: true);
                }
            }
            if (mbBase is not null)
            {
                PropertyInfo? shouldRender = mbBase.GetProperty("ShouldRender", InstanceAny);
                if (shouldRender is not null && shouldRender.PropertyType == typeof(bool))
                {
                    ParameterExpression p = Expression.Parameter(typeof(object), "m");
                    getMetaballShouldRender = Expression.Lambda<Func<object, bool>>(
                        Expression.Property(Expression.Convert(p, mbBase), shouldRender), p).Compile(preferInterpretation: true);
                }
            }

            // Collect static *MetaballParticle lists for RAM cleanup
            Type[] types = SafeGetTypes(fargoAsm);
            for (int i = 0; i < types.Length; i++)
            {
                Type t = types[i];
                if (t is null || !t.Name.EndsWith("MetaballParticle", StringComparison.Ordinal))
                    continue;
                PropertyInfo[] props = t.GetProperties(StaticAny);
                for (int j = 0; j < props.Length; j++)
                {
                    if (typeof(IList).IsAssignableFrom(props[j].PropertyType) && props[j].CanRead)
                    {
                        PropertyInfo captured = props[j];
                        fargoMetaballLists.Add(() => captured.GetValue(null) as IList);
                    }
                }
            }
        }
        catch { }
    }

    private void BindFargoClientConfig(Assembly fargoAsm)
    {
        try
        {
            Type? cfgType = fargoAsm.GetType("FargowiltasSouls.Core.ClientConfig", false);
            if (cfgType is null)
                return;

            fargoCfgInstance = cfgType.GetField("Instance", StaticAny)?.GetValue(null)
                ?? cfgType.GetProperty("Instance", StaticAny)?.GetValue(null);
            if (fargoCfgInstance is null)
            {
                MethodInfo? getInst = typeof(ModContent).GetMethod(nameof(ModContent.GetInstance), BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                if (getInst is not null && getInst.IsGenericMethodDefinition)
                    fargoCfgInstance = getInst.MakeGenericMethod(cfgType).Invoke(null, null);
            }
            if (fargoCfgInstance is null)
                return;

            cfgParticleLimitField = cfgType.GetField("ParticleLimit", InstanceAny);
            cfgScreenshakeField = cfgType.GetField("ScreenshakeStrength", InstanceAny);
            cfgCameraEffectsField = cfgType.GetField("AllowCameraEffects", InstanceAny);

            if (cfgParticleLimitField?.GetValue(fargoCfgInstance) is int pl) { origPrtLimit = pl; hasOrigPrtLimit = true; }
            if (cfgScreenshakeField?.GetValue(fargoCfgInstance) is float sh) { origShake = sh; hasOrigShake = true; }
            if (cfgCameraEffectsField?.GetValue(fargoCfgInstance) is bool cam) { origCam = cam; hasOrigCam = true; }
        }
        catch
        {
            fargoCfgInstance = null;
        }
    }

    private void ApplyFargoClientConfig(int state)
    {
        if (fargoCfgInstance is null)
            return;

        try
        {
            if (cfgParticleLimitField is not null && !cfgParticleLimitField.IsInitOnly)
            {
                int cap = cfg.EffectiveParticleCap(state);
                int clamped = hasOrigPrtLimit ? Math.Min(origPrtLimit, cap) : cap;
                cfgParticleLimitField.SetValue(fargoCfgInstance, clamped);
            }
            if (cfgScreenshakeField is not null && !cfgScreenshakeField.IsInitOnly)
                cfgScreenshakeField.SetValue(fargoCfgInstance, 0f);
            if (cfgCameraEffectsField is not null && !cfgCameraEffectsField.IsInitOnly)
                cfgCameraEffectsField.SetValue(fargoCfgInstance, false);
            appliedCfg = true;
        }
        catch { }
    }

    private void RestoreFargoClientConfig()
    {
        if (!appliedCfg || fargoCfgInstance is null)
            return;

        appliedCfg = false;
        try
        {
            if (hasOrigPrtLimit && cfgParticleLimitField is not null && !cfgParticleLimitField.IsInitOnly)
                cfgParticleLimitField.SetValue(fargoCfgInstance, origPrtLimit);
            if (hasOrigShake && cfgScreenshakeField is not null && !cfgScreenshakeField.IsInitOnly)
                cfgScreenshakeField.SetValue(fargoCfgInstance, origShake);
            if (hasOrigCam && cfgCameraEffectsField is not null && !cfgCameraEffectsField.IsInitOnly)
                cfgCameraEffectsField.SetValue(fargoCfgInstance, origCam);
        }
        catch { }
    }

    private void InstallStandaloneFargoHooks(Assembly fargoAsm, AioPatchHealth health)
    {
        int before = hooks.Count;

        if (cfg.DirectRenderTrail)
            InstallLeanRenderTrailHook(fargoAsm);
        if (cfg.CutTilesGuard)
            InstallLeanCutTilesHook(fargoAsm);
        InstallLeanParticleAndMetaballHooks(fargoAsm);
        FargoCoreHooks = hooks.Count - before;

        if (cfg.FargoSkyMode != "keep")
            FargoSkyHooks = InstallNamespaceCustomSkyHooks(fargoAsm, "FargowiltasSouls");

        int total = FargoCoreHooks + FargoSkyHooks;
        if (total > 0)
            health.RecordActive("LefLeanFargoHooks", total, $"core={FargoCoreHooks},sky={FargoSkyHooks}");
        else
            health.RecordAutoDisabled("LefLeanFargoHooks", "no_targets");
    }

    private void InstallLeanRenderTrailHook(Assembly fargoAsm)
    {
        try
        {
            Type? utilType = fargoAsm.GetType("FargowiltasSouls.FargoSoulsUtil", false);
            if (utilType is null)
                return;

            MethodInfo? renderTrail = utilType.GetMethod(
                "RenderTrail",
                StaticAny,
                null,
                new[] { typeof(Vector2[]), typeof(Func<float, float>), typeof(Func<float, Color>), typeof(Vector2), typeof(Effect), typeof(int), typeof(BlendState) },
                null);
            if (renderTrail is null || renderTrail.ReturnType != typeof(void))
                return;

            BuildDaybreakDirectTrailDelegate();
            if (directTrailDraw is not null)
                hooks.Add(RuntimeHookHelper.Create(renderTrail, (RenderTrailHook)OnLeanRenderTrail));
        }
        catch { }
    }

    private void BuildDaybreakDirectTrailDelegate()
    {
        try
        {
            Assembly? dbAsm = AioCompanion.TryFindModAssembly("Daybreak");
            if (dbAsm is null)
                return;

            Type? sbExt = dbAsm.GetType("Daybreak.Common.Rendering.SpriteBatchExtensions", false);
            Type? sbSnap = dbAsm.GetType("Daybreak.Common.Rendering.SpriteBatchSnapshot", false);
            Type? meshUtil = dbAsm.GetType("Daybreak.Common.Rendering.MeshUtilities", false);
            Type? gfxScope = dbAsm.GetType("Daybreak.Common.Rendering.GraphicsScope", false);
            if (sbExt is null || sbSnap is null || meshUtil is null || gfxScope is null)
                return;

            MethodInfo? endSnap = sbExt.GetMethod("End", StaticAny, null, new[] { typeof(SpriteBatch), sbSnap.MakeByRefType() }, null);
            MethodInfo? beginSnap = sbExt.GetMethod("Begin", StaticAny, null, new[] { typeof(SpriteBatch), sbSnap }, null);
            if (endSnap is null || beginSnap is null)
                return;

            MethodInfo? buildStrip = null;
            MethodInfo[] meshMethods = meshUtil.GetMethods(StaticAny);
            for (int i = 0; i < meshMethods.Length; i++)
            {
                if (meshMethods[i].Name == "BuildTriangleStrip" && meshMethods[i].GetParameters().Length >= 14)
                {
                    buildStrip = meshMethods[i];
                    break;
                }
            }

            MethodInfo? beginScope = null;
            MethodInfo[] scopeMethods = gfxScope.GetMethods(StaticAny);
            for (int i = 0; i < scopeMethods.Length; i++)
            {
                if (scopeMethods[i].Name == "Begin" && scopeMethods[i].GetParameters().Length == 9)
                {
                    beginScope = scopeMethods[i];
                    break;
                }
            }

            if (buildStrip is null || beginScope is null)
                return;

            Type scopeType = beginScope.ReturnType;
            Type meshType = buildStrip.ReturnType;
            PropertyInfo? viewProp = meshType.GetProperty("View", InstanceAny);
            MethodInfo? scopeDrawView = viewProp is not null ? scopeType.GetMethod("Draw", InstanceAny, null, new[] { viewProp.PropertyType }, null) : null;
            MethodInfo? scopeDispose = scopeType.GetMethod("Dispose", InstanceAny, null, Type.EmptyTypes, null);
            MethodInfo? meshDispose = meshType.GetMethod("Dispose", InstanceAny, null, Type.EmptyTypes, null);
            if (viewProp is null || scopeDrawView is null || scopeDispose is null || meshDispose is null)
                return;

            ParameterInfo[] stripPs = buildStrip.GetParameters();
            object capNone = Enum.ToObject(stripPs[7].ParameterType, 0);
            object joinPerp = Enum.ToObject(stripPs[10].ParameterType, 0);
            object curveLinear = Enum.ToObject(stripPs[12].ParameterType, 0);
            object attenNone = Enum.ToObject(stripPs[13].ParameterType, 0);

            ParameterExpression pPts = Expression.Parameter(typeof(IReadOnlyList<Vector3>), "pts");
            ParameterExpression pWidth = Expression.Parameter(typeof(Func<float, float>), "wf");
            ParameterExpression pColor = Expression.Parameter(typeof(Func<float, Color>), "cf");
            ParameterExpression pShader = Expression.Parameter(typeof(Effect), "sh");
            ParameterExpression pSegs = Expression.Parameter(typeof(int), "segs");
            ParameterExpression pBlend = Expression.Parameter(typeof(BlendState), "bs");

            ParameterExpression vSb = Expression.Variable(typeof(SpriteBatch), "sb");
            ParameterExpression vSnap = Expression.Variable(sbSnap, "snap");
            ParameterExpression vWorld = Expression.Variable(typeof(Matrix), "w");
            ParameterExpression vView = Expression.Variable(typeof(Matrix), "v");
            ParameterExpression vProj = Expression.Variable(typeof(Matrix), "p");
            ParameterExpression vScope = Expression.Variable(scopeType, "sc");
            ParameterExpression vMesh = Expression.Variable(meshType, "m");
            ParameterExpression vMeshView = Expression.Variable(viewProp.PropertyType, "mv");

            MemberExpression mainSb = Expression.Field(null, typeof(Main).GetField("spriteBatch", StaticAny)!);
            MemberExpression screenW = Expression.Field(null, typeof(Main).GetField("screenWidth", StaticAny)!);
            MemberExpression screenH = Expression.Field(null, typeof(Main).GetField("screenHeight", StaticAny)!);
            MethodInfo createOrtho = typeof(Matrix).GetMethod("CreateOrthographicOffCenter", StaticAny, null,
                new[] { typeof(float), typeof(float), typeof(float), typeof(float), typeof(float), typeof(float) }, null)!;

            FieldInfo? gvmField = typeof(Main).GetField("GameViewMatrix", StaticAny);
            PropertyInfo? zoomMatProp = gvmField?.FieldType.GetProperty("ZoomMatrix", InstanceAny);
            Expression extractView = (gvmField is not null && zoomMatProp is not null)
                ? Expression.Property(Expression.Field(null, gvmField), zoomMatProp)
                : Expression.Property(null, typeof(Matrix).GetProperty("Identity")!);

            Expression buildCall = Expression.Call(
                buildStrip,
                pPts, pWidth, pColor,
                Expression.Constant(null, typeof(Func<float, float>)),
                Expression.Constant(null, typeof(Func<float, float>)),
                Expression.Constant(null, typeof(Vector3?)),
                pSegs,
                Expression.Constant(capNone, stripPs[7].ParameterType),
                Expression.Constant(capNone, stripPs[8].ParameterType),
                Expression.Constant(8),
                Expression.Constant(joinPerp, stripPs[10].ParameterType),
                Expression.Constant(true),
                Expression.Constant(curveLinear, stripPs[12].ParameterType),
                Expression.Constant(attenNone, stripPs[13].ParameterType));

            Expression beginCall = Expression.Call(
                beginScope, pShader, vWorld, vView, vProj,
                Expression.Constant("uTransformMatrix", typeof(string)),
                Expression.Constant(null, typeof(RasterizerState)),
                Expression.Constant(null, typeof(DepthStencilState)),
                pBlend,
                Expression.Constant(null, typeof(SamplerState)));

            BlockExpression body = Expression.Block(
                new[] { vSb, vSnap, vWorld, vView, vProj, vScope, vMesh, vMeshView },
                Expression.Assign(vSb, mainSb),
                Expression.Call(endSnap, vSb, vSnap),
                Expression.TryFinally(
                    Expression.Block(
                        Expression.Assign(vWorld, Expression.Property(null, typeof(Matrix).GetProperty("Identity")!)),
                        Expression.Assign(vView, extractView),
                        Expression.Assign(vProj, Expression.Call(createOrtho,
                            Expression.Constant(0f), Expression.Convert(screenW, typeof(float)),
                            Expression.Convert(screenH, typeof(float)), Expression.Constant(0f),
                            Expression.Constant(-200f), Expression.Constant(200f))),
                        Expression.Assign(vScope, beginCall),
                        Expression.TryFinally(
                            Expression.Block(
                                Expression.Assign(vMesh, buildCall),
                                Expression.TryFinally(
                                    Expression.Block(
                                        Expression.Assign(vMeshView, Expression.Property(vMesh, viewProp)),
                                        Expression.Call(vScope, scopeDrawView, vMeshView)),
                                    Expression.Call(vMesh, meshDispose))),
                            Expression.Call(vScope, scopeDispose))),
                    Expression.Call(beginSnap, vSb, vSnap)));

            directTrailDraw = Expression.Lambda<Action<IReadOnlyList<Vector3>, Func<float, float>, Func<float, Color>, Effect, int, BlendState?>>(
                body, pPts, pWidth, pColor, pShader, pSegs, pBlend).Compile(preferInterpretation: true);
        }
        catch
        {
            directTrailDraw = null;
        }
    }

    private void InstallLeanCutTilesHook(Assembly fargoAsm)
    {
        try
        {
            Type? baseRay = fargoAsm.GetType("FargowiltasSouls.Content.Projectiles.Deathrays.BaseDeathray", false);
            if (baseRay is null)
                return;

            MethodInfo? cutTiles = baseRay.GetMethod("CutTiles", InstanceAny, null, Type.EmptyTypes, null);
            if (cutTiles is null || cutTiles.ReturnType != typeof(void))
                return;

            MethodInfo closed = typeof(FargoLeStripper)
                .GetMethod(nameof(OnLeanCutTiles), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(baseRay);
            Type hookType = typeof(CutTilesHook<>).MakeGenericType(baseRay);
            hooks.Add(RuntimeHookHelper.Create(cutTiles, Delegate.CreateDelegate(hookType, closed)));
        }
        catch { }
    }

    private void InstallLeanParticleAndMetaballHooks(Assembly fargoAsm)
    {
        // 1. GlobalParticleSystem.AddParticleToSystem (Fargo v2.0.0.17+ 4-arg + legacy 3-arg/2-arg)
        try
        {
            Type? gps = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Particles.ParticleCore.GlobalParticleSystem", false)
                ?? fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Particles.GlobalParticleSystem", false);
            if (gps is not null)
            {
                MethodInfo? add4 = null;
                MethodInfo? add3 = null;
                MethodInfo? add2 = null;
                MethodInfo[] methods = gps.GetMethods(AnyFlags);
                for (int i = 0; i < methods.Length; i++)
                {
                    MethodInfo m = methods[i];
                    if (!m.IsStatic || m.Name != "AddParticleToSystem" || m.ReturnType != typeof(void))
                        continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 4 && ps[2].ParameterType == typeof(bool) && ps[3].ParameterType == typeof(bool))
                    {
                        add4 = m;
                        break;
                    }
                    if (ps.Length == 3) add3 = m;
                    else if (ps.Length == 2) add2 = m;
                }

                if (add4 is not null)
                {
                    ParameterInfo[] ps = add4.GetParameters();
                    MethodInfo closed = typeof(FargoLeStripper)
                        .GetMethod(nameof(OnLeanAddParticle4), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(ps[0].ParameterType, ps[1].ParameterType);
                    Type origType = typeof(Action<,,,>).MakeGenericType(ps[0].ParameterType, ps[1].ParameterType, typeof(bool), typeof(bool));
                    Type hookType = typeof(Action<,,,,>).MakeGenericType(origType, ps[0].ParameterType, ps[1].ParameterType, typeof(bool), typeof(bool));
                    hooks.Add(RuntimeHookHelper.Create(add4, Delegate.CreateDelegate(hookType, closed)));
                }
                else if (add3 is not null)
                {
                    ParameterInfo[] ps = add3.GetParameters();
                    MethodInfo closed = typeof(FargoLeStripper)
                        .GetMethod(nameof(OnLeanAddParticle3), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(ps[0].ParameterType, ps[1].ParameterType, ps[2].ParameterType);
                    Type origType = typeof(Action<,,>).MakeGenericType(ps[0].ParameterType, ps[1].ParameterType, ps[2].ParameterType);
                    Type hookType = typeof(Action<,,,>).MakeGenericType(origType, ps[0].ParameterType, ps[1].ParameterType, ps[2].ParameterType);
                    hooks.Add(RuntimeHookHelper.Create(add3, Delegate.CreateDelegate(hookType, closed)));
                }
                else if (add2 is not null)
                {
                    ParameterInfo[] ps = add2.GetParameters();
                    MethodInfo closed = typeof(FargoLeStripper)
                        .GetMethod(nameof(OnLeanAddParticle2), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(ps[0].ParameterType, ps[1].ParameterType);
                    Type origType = typeof(Action<,>).MakeGenericType(ps[0].ParameterType, ps[1].ParameterType);
                    Type hookType = typeof(Action<,,>).MakeGenericType(origType, ps[0].ParameterType, ps[1].ParameterType);
                    hooks.Add(RuntimeHookHelper.Create(add2, Delegate.CreateDelegate(hookType, closed)));
                }
            }
        }
        catch { }

        // 2. MetaballSystem.DrawMetaballs idle skip + *MetaballParticle.SpawnParticle cap
        try
        {
            Type? mbSys = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Metaballs.MetaballSystem", false);
            MethodInfo? drawMb = mbSys?.GetMethod("DrawMetaballs", AnyFlags);
            if (drawMb is not null && drawMb.GetParameters().Length == 1)
            {
                Type layerType = drawMb.GetParameters()[0].ParameterType;
                if (drawMb.IsStatic)
                {
                    MethodInfo closed = typeof(FargoLeStripper)
                        .GetMethod(nameof(OnLeanDrawMetaballsStatic), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(layerType);
                    Type origType = typeof(Action<>).MakeGenericType(layerType);
                    Type hookType = typeof(Action<,>).MakeGenericType(origType, layerType);
                    hooks.Add(RuntimeHookHelper.Create(drawMb, Delegate.CreateDelegate(hookType, closed)));
                }
                else if (mbSys is not null)
                {
                    MethodInfo closed = typeof(FargoLeStripper)
                        .GetMethod(nameof(OnLeanDrawMetaballsInst), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(mbSys, layerType);
                    Type origType = typeof(Action<,>).MakeGenericType(mbSys, layerType);
                    Type hookType = typeof(Action<,,>).MakeGenericType(origType, mbSys, layerType);
                    hooks.Add(RuntimeHookHelper.Create(drawMb, Delegate.CreateDelegate(hookType, closed)));
                }
            }
        }
        catch { }

        try
        {
            Type[] types = SafeGetTypes(fargoAsm);
            for (int i = 0; i < types.Length; i++)
            {
                Type t = types[i];
                if (t is null || !t.Name.EndsWith("MetaballParticle", StringComparison.Ordinal))
                    continue;
                MethodInfo? spawn = t.GetMethod("SpawnParticle", StaticAny);
                if (spawn is null || spawn.ReturnType != typeof(void))
                    continue;

                ParameterInfo[] ps = spawn.GetParameters();
                if (ps.Length == 3 && ps[0].ParameterType == typeof(Vector2))
                {
                    MethodInfo closed = typeof(FargoLeStripper)
                        .GetMethod(nameof(OnLeanMbSpawn3), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(ps[1].ParameterType, ps[2].ParameterType);
                    Type origType = typeof(Action<,,>).MakeGenericType(typeof(Vector2), ps[1].ParameterType, ps[2].ParameterType);
                    Type hookType = typeof(Action<,,,>).MakeGenericType(origType, typeof(Vector2), ps[1].ParameterType, ps[2].ParameterType);
                    hooks.Add(RuntimeHookHelper.Create(spawn, Delegate.CreateDelegate(hookType, closed)));
                }
            }
        }
        catch { }
    }

    private void InstallFargoDlcStripHooks(Assembly dlcAsm, bool stackedWithAio4, AioPatchHealth health)
    {
        int before = hooks.Count;

        // 1. DLC CustomSky stripper (skip if AIO 4 already hooks DLC skies)
        int dlcSkies = 0;
        if (!stackedWithAio4 && cfg.FargoSkyMode != "keep")
            dlcSkies = InstallNamespaceCustomSkyHooks(dlcAsm, "FargowiltasCrossmod");

        // 2. OldDukeFireParticleSystemManager.RenderParticles throttle/skip on low-end
        try
        {
            Type? oldDukeFire = dlcAsm.GetType("FargowiltasCrossmod.Content.Calamity.Bosses.OldDuke.OldDukeFireParticleSystemManager", false);
            MethodInfo? renderPrt = oldDukeFire?.GetMethod("RenderParticles", StaticAny);
            if (renderPrt is not null && renderPrt.ReturnType == typeof(void) && renderPrt.GetParameters().Length == 2)
            {
                ParameterInfo[] ps = renderPrt.GetParameters();
                MethodInfo closed = typeof(FargoLeStripper)
                    .GetMethod(nameof(OnDlcDrawWrapper), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(ps[0].ParameterType);
                Type origType = typeof(Action<,>).MakeGenericType(ps[0].ParameterType, typeof(Main));
                Type hookType = typeof(Action<,,>).MakeGenericType(origType, ps[0].ParameterType, typeof(Main));
                hooks.Add(RuntimeHookHelper.Create(renderPrt, Delegate.CreateDelegate(hookType, closed)));
            }
        }
        catch { }

        // 3. HadesPostProcessingSystem.DrawHadesTarget fullscreen RT guard on extreme_3gb/ultra_4gb
        try
        {
            Type? hadesPost = dlcAsm.GetType("FargowiltasCrossmod.Content.Calamity.Bosses.ExoMechs.SpecificManagers.HadesPostProcessingSystem", false);
            MethodInfo? drawHades = hadesPost?.GetMethod("DrawHadesTarget", StaticAny);
            if (drawHades is not null && drawHades.ReturnType == typeof(void) && drawHades.GetParameters().Length == 3)
            {
                ParameterInfo[] ps = drawHades.GetParameters();
                MethodInfo closed = typeof(FargoLeStripper)
                    .GetMethod(nameof(OnDlcDrawNpcWrapper), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(ps[0].ParameterType);
                Type origType = typeof(Action<,,>).MakeGenericType(ps[0].ParameterType, typeof(Main), typeof(bool));
                Type hookType = typeof(Action<,,,>).MakeGenericType(origType, ps[0].ParameterType, typeof(Main), typeof(bool));
                hooks.Add(RuntimeHookHelper.Create(drawHades, Delegate.CreateDelegate(hookType, closed)));
            }
        }
        catch { }

        DlcHooks = hooks.Count - before;
        if (DlcHooks > 0)
            health.RecordActive("LefFargoDlc", DlcHooks, $"skies={dlcSkies},rtFx={DlcHooks - dlcSkies}");
        else
            health.RecordAutoDisabled("LefFargoDlc", "no_targets");
    }

    private int InstallNamespaceCustomSkyHooks(Assembly asm, string requiredNsPrefix)
    {
        int added = 0;
        Type customSkyType = typeof(CustomSky);
        Type[] types = SafeGetTypes(asm);

        for (int i = 0; i < types.Length; i++)
        {
            Type t = types[i];
            if (t is null || t.IsAbstract || !customSkyType.IsAssignableFrom(t))
                continue;

            string? ns = t.Namespace;
            if (ns is null || !ns.StartsWith(requiredNsPrefix, StringComparison.Ordinal))
                continue;

            MethodInfo? draw = t.GetMethod(
                "Draw",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly,
                null,
                new[] { typeof(SpriteBatch), typeof(float), typeof(float) },
                null);
            if (draw is null || draw.IsAbstract || draw.ReturnType != typeof(void))
                continue;

            try
            {
                MethodInfo closed = typeof(FargoLeStripper)
                    .GetMethod(nameof(OnLeanSkyDraw), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(t);
                Type hookType = typeof(SkyDrawHook<>).MakeGenericType(t);
                hooks.Add(RuntimeHookHelper.Create(draw, Delegate.CreateDelegate(hookType, closed)));
                added++;
            }
            catch { }
        }

        return added;
    }

    // ==================== DETOURS ====================

    private static void OnLeanRenderTrail(
        RenderTrailOrig orig,
        Vector2[] positions, Func<float, float> widthFn, Func<float, Color> colorFn,
        Vector2 offset, Effect shader, int smoothingSegments, BlendState? blendState)
    {
        FargoLeStripper? opt = activeInstance;
        if (opt is null || !opt.active || opt.directTrailDraw is null || positions is null || positions.Length < 2 || shader is null || Main.gameMenu)
        {
            orig(positions!, widthFn, colorFn, offset, shader!, smoothingSegments, blendState);
            return;
        }

        try
        {
            opt.trailScratch.Clear();
            Vector2 screenPos = Main.screenPosition;
            for (int i = 0; i < positions.Length; i++)
            {
                Vector2 p = positions[i];
                if (p.X == 0f && p.Y == 0f)
                    continue;
                Vector2 sp = p + offset - screenPos;
                opt.trailScratch.Add(new Vector3(sp.X, sp.Y, 0f));
            }
            if (opt.trailScratch.Count < 2)
                return;

            int segs = opt.cfg.IsExtreme3Gb ? Math.Min(smoothingSegments, 2) : Math.Min(smoothingSegments, 4);
            opt.directTrailDraw(opt.trailScratch, widthFn, colorFn, shader, Math.Max(1, segs), blendState ?? BlendState.AlphaBlend);
            opt.TrailsDirectDrawn++;
        }
        catch
        {
            orig(positions, widthFn, colorFn, offset, shader, smoothingSegments, blendState);
        }
    }

    private static void OnLeanCutTiles<TRay>(CutTilesOrig<TRay> orig, TRay self)
    {
        FargoLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu)
        {
            uint tick = Main.GameUpdateCount;
            if (tick != opt.lastCutTilesTick)
            {
                opt.lastCutTilesTick = tick;
                opt.cutTilesThisTick = 0;
            }
            if (opt.cutTilesThisTick >= opt.cfg.MaxCutTilesPerTick)
            {
                opt.CutTilesSkipped++;
                return;
            }
            opt.cutTilesThisTick++;
        }
        orig(self);
    }

    private bool IsProtectedFargoParticle(object particle)
    {
        if (barrierParticleType is not null && barrierParticleType.IsInstanceOfType(particle))
            return true;
        if (screamParticleType is not null && screamParticleType.IsInstanceOfType(particle))
            return true;
        return false;
    }

    private bool ShouldBlockParticle(object? particle)
    {
        if (!active || particle is null || Main.gameMenu || Main.dedServ)
            return false;
        if (IsProtectedFargoParticle(particle))
            return false;

        if (getParticlePos is not null)
        {
            Vector2 pos = getParticlePos(particle);
            float m = cfg.CullMarginPx;
            if (pos.X < Main.screenPosition.X - m || pos.X > Main.screenPosition.X + Main.screenWidth + m ||
                pos.Y < Main.screenPosition.Y - m || pos.Y > Main.screenPosition.Y + Main.screenHeight + m)
            {
                ReleasePooledParticle(particle);
                ParticlesBlocked++;
                return true;
            }
        }

        if (cfg.IsExtreme3Gb && (liveBossActive || liveState >= AioThermalGovernor.StateWarm))
        {
            // Keep 50% of non-essential particles on 3GB RAM under boss combat
            if ((unchecked(++dlcDrawFrame) & 1u) != 0u)
            {
                ReleasePooledParticle(particle);
                ParticlesBlocked++;
                return true;
            }
        }

        return false;
    }

    private static void ReleasePooledParticle(object particle)
    {
        if (particle is IPooledParticle pooled)
        {
            try { pooled.RestInPool(); }
            catch { }
        }
    }

    private static void OnLeanAddParticle4<T1, T2>(Action<T1, T2, bool, bool> orig, T1 p1, T2 p2, bool pixelated, bool extraFlag)
    {
        FargoLeStripper? opt = activeInstance;
        if (opt is not null && p1 is not null)
        {
            if (Main.dedServ || Main.gameMenu || Main.gamePaused)
            {
                ReleasePooledParticle(p1);
                opt.ParticlesBlocked++;
                return;
            }
            if (!extraFlag && opt.ShouldBlockParticle(p1))
                return;
        }
        orig(p1, p2, pixelated, extraFlag);
    }

    private static void OnLeanAddParticle2<T1, T2>(Action<T1, T2> orig, T1 p1, T2 p2)
    {
        FargoLeStripper? opt = activeInstance;
        if (opt is not null && opt.ShouldBlockParticle(p1))
            return;
        orig(p1, p2);
    }

    private static void OnLeanAddParticle3<T1, T2, T3>(Action<T1, T2, T3> orig, T1 p1, T2 p2, T3 p3)
    {
        FargoLeStripper? opt = activeInstance;
        if (opt is not null && opt.ShouldBlockParticle(p1))
            return;
        orig(p1, p2, p3);
    }

    private bool HasAnyActiveMetaball()
    {
        if (getMetaballsMasterList is null || getMetaballShouldRender is null)
            return true;
        try
        {
            IList? mbs = getMetaballsMasterList();
            if (mbs is null || mbs.Count == 0)
                return false;
            for (int i = 0; i < mbs.Count; i++)
            {
                object? m = mbs[i];
                if (m is not null && getMetaballShouldRender(m))
                    return true;
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static void OnLeanDrawMetaballsStatic<TLayer>(Action<TLayer> orig, TLayer layer)
    {
        FargoLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !opt.HasAnyActiveMetaball())
            return;
        orig(layer);
    }

    private static void OnLeanDrawMetaballsInst<TSys, TLayer>(Action<TSys, TLayer> orig, TSys self, TLayer layer)
    {
        FargoLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !opt.HasAnyActiveMetaball())
            return;
        orig(self, layer);
    }

    private static void OnLeanMbSpawn3<T2, T3>(Action<Vector2, T2, T3> orig, Vector2 pos, T2 a2, T3 a3)
    {
        FargoLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu)
        {
            float m = opt.cfg.CullMarginPx;
            if (pos.X < Main.screenPosition.X - m || pos.X > Main.screenPosition.X + Main.screenWidth + m ||
                pos.Y < Main.screenPosition.Y - m || pos.Y > Main.screenPosition.Y + Main.screenHeight + m)
            {
                opt.MetaballsBlocked++;
                return;
            }

            if (opt.cfg.IsExtreme3Gb && opt.liveBossActive && (unchecked(++opt.dlcDrawFrame) & 1u) != 0u)
            {
                opt.MetaballsBlocked++;
                return;
            }
        }
        orig(pos, a2, a3);
    }

    private static void OnLeanSkyDraw<TSky>(SkyDrawOrig<TSky> orig, TSky self, SpriteBatch spriteBatch, float minDepth, float maxDepth)
    {
        FargoLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu)
        {
            bool strip = opt.cfg.FargoSkyMode == "off" ||
                         (opt.cfg.FargoSkyMode == "boss_only" && (opt.liveBossActive || opt.liveState >= AioThermalGovernor.StateWarm));
            if (strip)
            {
                opt.SkiesSkipped++;
                return;
            }
        }
        orig(self, spriteBatch, minDepth, maxDepth);
    }

    private static void OnDlcDrawWrapper<TOrig>(Action<TOrig, Main> orig, TOrig innerOrig, Main main)
    {
        FargoLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu && (opt.cfg.IsExtreme3Gb || opt.liveState >= AioThermalGovernor.StateWarm))
        {
            if (innerOrig is Delegate d)
            {
                opt.DlcFxSkipped++;
                d.DynamicInvoke(main);
                return;
            }
        }
        orig(innerOrig, main);
    }

    private static void OnDlcDrawNpcWrapper<TOrig>(Action<TOrig, Main, bool> orig, TOrig innerOrig, Main main, bool behindTiles)
    {
        FargoLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu && opt.cfg.IsExtreme3Gb && opt.liveState >= AioThermalGovernor.StateWarm)
        {
            // Every other frame skip expensive Hades fullscreen RT overlay while still calling vanilla DrawNPCs!
            if ((unchecked(++opt.dlcDrawFrame) & 1u) != 0u && innerOrig is Delegate d)
            {
                opt.DlcFxSkipped++;
                d.DynamicInvoke(main, behindTiles);
                return;
            }
        }
        orig(innerOrig, main, behindTiles);
    }

    private static Type[] SafeGetTypes(Assembly asm)
    {
        try { return asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return Array.FindAll(ex.Types, x => x is not null)!; }
        catch { return Array.Empty<Type>(); }
    }

    internal string BuildBootSummary()
        => $"fargoCfg={ConfigBound}, trailDirect={DirectTrailReady}, skies={FargoSkyHooks}({cfg.FargoSkyMode}), dlcHooks={DlcHooks}";

    internal void Reset()
    {
        active = false;
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        RestoreFargoClientConfig();

        for (int i = hooks.Count - 1; i >= 0; i--)
        {
            try { hooks[i].Dispose(); }
            catch { }
        }
        hooks.Clear();
        fargoMetaballLists.Clear();
        fargoParticleLists.Clear();
        trailScratch.Clear();

        fargoCfgInstance = null;
        cfgParticleLimitField = null;
        cfgScreenshakeField = null;
        cfgCameraEffectsField = null;
        directTrailDraw = null;
        getParticlePos = null;
        getMetaballsMasterList = null;
        getMetaballShouldRender = null;
        FargoCoreHooks = 0;
        FargoSkyHooks = 0;
        DlcHooks = 0;
        wasInMenu = true;
    }
}
