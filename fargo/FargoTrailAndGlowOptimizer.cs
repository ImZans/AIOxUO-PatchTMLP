#nullable enable
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Content;
using Terraria;

using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Fargo;

/// <summary>
/// Optimizes Fargo's Souls v2.0 trail, deathray, glow, and CutTiles pipelines:
/// 1. Direct-Draw FargoSoulsUtil.RenderTrail (all 90 weapon/boss deathray and trail callers):
///    Draws straight to the active target using the live SpriteBatchSnapshot.TransformMatrix
///    (zero RenderTargetPool.Rent, zero RT switches, zero clears, zero full-screen 2x blits,
///    zero per-call List/ToArray allocations) while keeping every beam 100% visible.
/// 2. ProjectileWithGlowDraw / DrawGlow / ProjectileWithTrailDraw overdraw reduction
///    (removes 12x additive glow halo overdraw under load while preserving main projectile sprites).
/// 3. BaseDeathray.CutTiles (+ PlasmaDeathRay / NanoBlade) storm guard across all 59 deathrays.
/// </summary>
internal sealed class FargoTrailAndGlowOptimizer
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void RenderTrailOrig(
        Vector2[] positions,
        Func<float, float> widthFunction,
        Func<float, Color> colorFunction,
        Vector2 offset,
        Effect shader,
        int smoothingSegments,
        BlendState? blendState);

    private delegate void RenderTrailHook(
        RenderTrailOrig orig,
        Vector2[] positions,
        Func<float, float> widthFunction,
        Func<float, Color> colorFunction,
        Vector2 offset,
        Effect shader,
        int smoothingSegments,
        BlendState? blendState);

    private delegate void DrawGlowOrig(
        Asset<Texture2D> texture,
        Vector2 position,
        float rotation,
        float scale,
        Color glowColor,
        float glowRadius,
        bool additiveGlow,
        Rectangle? source,
        Vector2? origin,
        int spriteDir);

    private delegate void DrawGlowHook(
        DrawGlowOrig orig,
        Asset<Texture2D> texture,
        Vector2 position,
        float rotation,
        float scale,
        Color glowColor,
        float glowRadius,
        bool additiveGlow,
        Rectangle? source,
        Vector2? origin,
        int spriteDir);

    private delegate void ProjWithGlowOrig(
        Projectile projectile,
        Color lightColor,
        Color? glowColor,
        float glowRadius,
        Texture2D? texture,
        bool additiveGlow,
        bool alsoAdditiveMainSprite);

    private delegate void ProjWithGlowHook(
        ProjWithGlowOrig orig,
        Projectile projectile,
        Color lightColor,
        Color? glowColor,
        float glowRadius,
        Texture2D? texture,
        bool additiveGlow,
        bool alsoAdditiveMainSprite);

    private delegate void ProjWithTrailOrig(
        Projectile projectile,
        Color lightColor,
        Texture2D? texture,
        Vector2? drawPos,
        int? trailLength,
        bool additiveTrail,
        bool alsoAdditiveMainSprite,
        Rectangle? frame);

    private delegate void ProjWithTrailHook(
        ProjWithTrailOrig orig,
        Projectile projectile,
        Color lightColor,
        Texture2D? texture,
        Vector2? drawPos,
        int? trailLength,
        bool additiveTrail,
        bool alsoAdditiveMainSprite,
        Rectangle? frame);

    private delegate void GenericProjDrawDelegate(
        Projectile projectile,
        Color lightColor,
        Texture2D? texture,
        Vector2? drawPos,
        float? rotation,
        Rectangle? frame,
        SpriteEffects? effects);

    private static FargoTrailAndGlowOptimizer? active;

    private readonly List<IDisposable> hooks = new();
    private readonly List<Vector3> trailScratch = new(64);
    private FargoPerfConfig cfg = null!;
    private FargoThermalGovernor gov = null!;
    private FargoMicroProfiler prof = null!;

    internal int HooksAttempted { get; private set; }
    internal int HooksInstalled { get; private set; }
    internal bool DirectTrailReady { get; private set; }
    internal List<string> MissedHooks { get; } = new();

    private Action<IReadOnlyList<Vector3>, Func<float, float>, Func<float, Color>, Effect, int, BlendState?>? directTrailDraw;
    private GenericProjDrawDelegate? genericProjDraw;
    private int cutTilesSeq;

    internal void Initialize(Assembly? fargoAsm, FargoPerfConfig config, FargoThermalGovernor governor, FargoMicroProfiler profiler)
    {
        cfg = config;
        gov = governor;
        prof = profiler;
        active = this;

        if (fargoAsm is null)
            return;

        CompileDirectTrailPipeline(fargoAsm);
        InstallRenderTrailHook(fargoAsm);
        InstallGlowAndTrailOverdrawHooks(fargoAsm);
        InstallCutTilesHooks(fargoAsm);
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

    // ==================== 1. DIRECT-DRAW RENDERTRAIL PIPELINE ====================

    private void CompileDirectTrailPipeline(Assembly fargoAsm)
    {
        try
        {
            Type? saneType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Primitives.SanePrimitiveRenderer", false);
            Type? stripType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Primitives.TriangleStripBuilder", false);
            Type? cacheType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Primitives.PrimitiveMeshCache", false);
            if (saneType is null || stripType is null || cacheType is null)
                return;

            // Locate SanePrimitiveRenderer.BeginShaderScope(Effect, in Matrix, in Matrix, in Matrix, string?, RasterizerState?, DepthStencilState?, BlendState?, SamplerState?)
            MethodInfo? beginScope = null;
            MethodInfo[] saneMethods = saneType.GetMethods(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < saneMethods.Length; i++)
            {
                MethodInfo m = saneMethods[i];
                if (m.Name != "BeginShaderScope") continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 9 && ps[0].ParameterType == typeof(Effect))
                {
                    beginScope = m;
                    break;
                }
            }
            if (beginScope is null)
                return;

            Type scopeType = beginScope.ReturnType;
            MethodInfo? scopeDispose = scopeType.GetMethod("Dispose", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);

            // Locate TriangleStripBuilder.BuildStripPooled(IReadOnlyList<Vector3>, Func<float,float>, Func<float,Color>, PrimitiveMeshCache, ...)
            MethodInfo? buildStrip = null;
            MethodInfo[] stripMethods = stripType.GetMethods(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < stripMethods.Length; i++)
            {
                MethodInfo m = stripMethods[i];
                if (m.Name != "BuildStripPooled") continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 14 &&
                    ps[0].ParameterType == typeof(IReadOnlyList<Vector3>) &&
                    ps[1].ParameterType == typeof(Func<float, float>) &&
                    ps[2].ParameterType == typeof(Func<float, Color>) &&
                    ps[3].ParameterType == cacheType)
                {
                    buildStrip = m;
                    break;
                }
            }
            if (buildStrip is null)
                return;

            Type pooledMeshType = buildStrip.ReturnType;
            PropertyInfo? viewProp = pooledMeshType.GetProperty("View", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo? meshDispose = pooledMeshType.GetMethod("Dispose", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            PropertyInfo? cacheSharedProp = cacheType.GetProperty("Shared", BindingFlags.Public | BindingFlags.Static);
            if (viewProp is null || meshDispose is null || scopeDispose is null || cacheSharedProp is null)
                return;

            Type viewType = viewProp.PropertyType;
            MethodInfo? scopeDrawView = scopeType.GetMethod("Draw", BindingFlags.Public | BindingFlags.Instance, null, new[] { viewType.MakeByRefType() }, null)
                ?? scopeType.GetMethod("Draw", BindingFlags.Public | BindingFlags.Instance, null, new[] { viewType }, null);
            if (scopeDrawView is null)
                return;

            // Locate Daybreak SpriteBatch End(out TSnapshot) and Begin(TSnapshot / in TSnapshot)
            if (!TryFindDaybreakSnapshotMethods(out MethodInfo? endSnapshot, out MethodInfo? beginSnapshot, out Type? snapshotType, out MemberInfo? matrixMember))
                return;

            // Compile zero-boxing Expression lambda
            ParameterExpression pPts = Expression.Parameter(typeof(IReadOnlyList<Vector3>), "pts");
            ParameterExpression pWidth = Expression.Parameter(typeof(Func<float, float>), "widthFn");
            ParameterExpression pColor = Expression.Parameter(typeof(Func<float, Color>), "colorFn");
            ParameterExpression pShader = Expression.Parameter(typeof(Effect), "shader");
            ParameterExpression pSegs = Expression.Parameter(typeof(int), "segs");
            ParameterExpression pBlend = Expression.Parameter(typeof(BlendState), "blend");

            ParameterExpression vSb = Expression.Variable(typeof(SpriteBatch), "sb");
            ParameterExpression vSnap = Expression.Variable(snapshotType!, "ss");
            ParameterExpression vWorld = Expression.Variable(typeof(Matrix), "world");
            ParameterExpression vView = Expression.Variable(typeof(Matrix), "view");
            ParameterExpression vProj = Expression.Variable(typeof(Matrix), "proj");
            ParameterExpression vScope = Expression.Variable(scopeType, "scope");
            ParameterExpression vMesh = Expression.Variable(pooledMeshType, "mesh");
            ParameterExpression vMeshView = Expression.Variable(viewType, "mv");

            MemberExpression mainSb = Expression.Field(null, typeof(Main).GetField("spriteBatch", AnyFlags)!);
            MemberExpression screenW = Expression.Field(null, typeof(Main).GetField("screenWidth", AnyFlags)!);
            MemberExpression screenH = Expression.Field(null, typeof(Main).GetField("screenHeight", AnyFlags)!);
            MethodInfo createOrtho = typeof(Matrix).GetMethod(
                "CreateOrthographicOffCenter",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(float), typeof(float), typeof(float), typeof(float), typeof(float), typeof(float) },
                null)!;

            // Extract view matrix from snapshot (supports Matrix or Matrix?)
            Expression extractViewExpr;
            if (matrixMember is FieldInfo mf)
                extractViewExpr = BuildMatrixFromMember(Expression.Field(vSnap, mf));
            else if (matrixMember is PropertyInfo mp)
                extractViewExpr = BuildMatrixFromMember(Expression.Property(vSnap, mp));
            else
                extractViewExpr = Expression.Property(null, typeof(Matrix).GetProperty("Identity")!);

            ParameterInfo[] stripPs = buildStrip.GetParameters();
            object capNone = Enum.ToObject(stripPs[7].ParameterType, 0);
            object joinPerp = Enum.IsDefined(stripPs[10].ParameterType, "Perpendicular")
                ? Enum.Parse(stripPs[10].ParameterType, "Perpendicular")
                : Enum.ToObject(stripPs[10].ParameterType, 0);
            object curveLinear = Enum.IsDefined(stripPs[12].ParameterType, "Linear")
                ? Enum.Parse(stripPs[12].ParameterType, "Linear")
                : Enum.ToObject(stripPs[12].ParameterType, 0);
            object attenNone = Enum.ToObject(stripPs[13].ParameterType, 0);

            Expression buildStripCall = Expression.Call(
                buildStrip,
                pPts,
                pWidth,
                pColor,
                Expression.Property(null, cacheSharedProp),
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

            Expression innerMeshBlock = Expression.TryFinally(
                Expression.Block(
                    Expression.Assign(vMeshView, Expression.Property(vMesh, viewProp)),
                    Expression.Call(vScope, scopeDrawView, vMeshView)),
                Expression.Call(vMesh, meshDispose));

            Expression scopeTryBlock = Expression.TryFinally(
                Expression.Block(
                    Expression.Assign(vMesh, buildStripCall),
                    innerMeshBlock),
                Expression.Call(vScope, scopeDispose));

            Expression beginScopeCall = Expression.Call(
                beginScope,
                pShader,
                vWorld,
                vView,
                vProj,
                Expression.Constant("uTransformMatrix", typeof(string)),
                Expression.Constant(null, typeof(RasterizerState)),
                Expression.Constant(null, typeof(DepthStencilState)),
                pBlend,
                Expression.Constant(null, typeof(SamplerState)));

            Expression fullDrawTry = Expression.TryFinally(
                Expression.Block(
                    Expression.Assign(vWorld, Expression.Property(null, typeof(Matrix).GetProperty("Identity")!)),
                    Expression.Assign(vView, extractViewExpr),
                    Expression.Assign(
                        vProj,
                        Expression.Call(
                            createOrtho,
                            Expression.Constant(0f),
                            Expression.Convert(screenW, typeof(float)),
                            Expression.Convert(screenH, typeof(float)),
                            Expression.Constant(0f),
                            Expression.Constant(-200f),
                            Expression.Constant(200f))),
                    Expression.Assign(vScope, beginScopeCall),
                    scopeTryBlock),
                Expression.Call(beginSnapshot!, vSb, vSnap));

            BlockExpression body = Expression.Block(
                new[] { vSb, vSnap, vWorld, vView, vProj, vScope, vMesh, vMeshView },
                Expression.Assign(vSb, mainSb),
                Expression.Call(endSnapshot!, vSb, vSnap),
                fullDrawTry);

            directTrailDraw = Expression.Lambda<Action<IReadOnlyList<Vector3>, Func<float, float>, Func<float, Color>, Effect, int, BlendState?>>(
                body, pPts, pWidth, pColor, pShader, pSegs, pBlend).Compile();
            DirectTrailReady = true;
        }
        catch
        {
            DirectTrailReady = false;
        }
    }

    private static Expression BuildMatrixFromMember(Expression memberExpr)
    {
        if (memberExpr.Type == typeof(Matrix))
            return memberExpr;

        if (memberExpr.Type == typeof(Matrix?))
        {
            PropertyInfo hasVal = typeof(Matrix?).GetProperty("HasValue")!;
            PropertyInfo valProp = typeof(Matrix?).GetProperty("Value")!;
            return Expression.Condition(
                Expression.Property(memberExpr, hasVal),
                Expression.Property(memberExpr, valProp),
                Expression.Property(null, typeof(Matrix).GetProperty("Identity")!));
        }

        return Expression.Property(null, typeof(Matrix).GetProperty("Identity")!);
    }

    private static bool TryFindDaybreakSnapshotMethods(
        out MethodInfo? endMethod,
        out MethodInfo? beginMethod,
        out Type? snapshotType,
        out MemberInfo? matrixMember)
    {
        endMethod = null;
        beginMethod = null;
        snapshotType = null;
        matrixMember = null;

        Assembly? daybreakAsm = null;
        Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < assemblies.Length; i++)
        {
            if (string.Equals(assemblies[i].GetName().Name, "Daybreak", StringComparison.OrdinalIgnoreCase))
            {
                daybreakAsm = assemblies[i];
                break;
            }
        }
        if (daybreakAsm is null)
            return false;

        Type[] types;
        try { types = daybreakAsm.GetTypes(); }
        catch (ReflectionTypeLoadException rtle) { types = Array.FindAll(rtle.Types, t => t is not null)!; }
        catch { return false; }

        for (int i = 0; i < types.Length; i++)
        {
            Type t = types[i];
            if (!t.IsAbstract || !t.IsSealed)
                continue;

            MethodInfo[] methods;
            try { methods = t.GetMethods(BindingFlags.Public | BindingFlags.Static); }
            catch { continue; }

            MethodInfo? foundEnd = null;
            Type? foundSnap = null;
            for (int m = 0; m < methods.Length; m++)
            {
                MethodInfo mi = methods[m];
                if (mi.Name != "End" || mi.ReturnType != typeof(void)) continue;
                ParameterInfo[] ps = mi.GetParameters();
                if (ps.Length == 2 && ps[0].ParameterType == typeof(SpriteBatch) && ps[1].IsOut && ps[1].ParameterType.IsByRef)
                {
                    Type elem = ps[1].ParameterType.GetElementType()!;
                    if (elem.Name.IndexOf("Snapshot", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        foundEnd = mi;
                        foundSnap = elem;
                        break;
                    }
                }
            }

            if (foundEnd is null || foundSnap is null)
                continue;

            MethodInfo? foundBegin = null;
            for (int m = 0; m < methods.Length; m++)
            {
                MethodInfo mi = methods[m];
                if (mi.Name != "Begin" || mi.ReturnType != typeof(void)) continue;
                ParameterInfo[] ps = mi.GetParameters();
                if (ps.Length == 2 && ps[0].ParameterType == typeof(SpriteBatch))
                {
                    Type p1 = ps[1].ParameterType;
                    if (p1 == foundSnap || (p1.IsByRef && p1.GetElementType() == foundSnap))
                    {
                        foundBegin = mi;
                        break;
                    }
                }
            }

            if (foundBegin is null)
                continue;

            MemberInfo? mat =
                (MemberInfo?)foundSnap.GetField("TransformMatrix", AnyFlags)
                ?? foundSnap.GetProperty("TransformMatrix", AnyFlags)
                ?? (MemberInfo?)foundSnap.GetField("TransformationMatrix", AnyFlags)
                ?? foundSnap.GetProperty("TransformationMatrix", AnyFlags);

            endMethod = foundEnd;
            beginMethod = foundBegin;
            snapshotType = foundSnap;
            matrixMember = mat;
            return true;
        }

        return false;
    }

    private void InstallRenderTrailHook(Assembly fargoAsm)
    {
        Type? utilType = fargoAsm.GetType("FargowiltasSouls.FargoSoulsUtil", false);
        if (utilType is null)
            return;

        HooksAttempted++;
        try
        {
            MethodInfo? renderTrail = utilType.GetMethod(
                "RenderTrail",
                AnyFlags,
                null,
                new[]
                {
                    typeof(Vector2[]),
                    typeof(Func<float, float>),
                    typeof(Func<float, Color>),
                    typeof(Vector2),
                    typeof(Effect),
                    typeof(int),
                    typeof(BlendState)
                },
                null);

            if (renderTrail is not null && renderTrail.IsStatic)
            {
                hooks.Add(RuntimeHookHelper.Create(renderTrail, (RenderTrailHook)OnRenderTrail));
                HooksInstalled++;
            }
            else
            {
                MissedHooks.Add("FargoSoulsUtil.RenderTrail");
            }
        }
        catch (Exception ex)
        {
            MissedHooks.Add($"FargoSoulsUtil.RenderTrail({ex.GetType().Name})");
        }
    }

    // ==================== 2. GLOW & TRAIL OVERDRAW REDUCTION ====================

    private void InstallGlowAndTrailOverdrawHooks(Assembly fargoAsm)
    {
        Type? utilType = fargoAsm.GetType("FargowiltasSouls.FargoSoulsUtil", false);
        if (utilType is null)
            return;

        MethodInfo? genericDraw = utilType.GetMethod(
            "GenericProjectileDraw",
            AnyFlags,
            null,
            new[] { typeof(Projectile), typeof(Color), typeof(Texture2D), typeof(Vector2?), typeof(float?), typeof(Rectangle?), typeof(SpriteEffects?) },
            null);
        if (genericDraw is not null && genericDraw.IsStatic)
            genericProjDraw = (GenericProjDrawDelegate)Delegate.CreateDelegate(typeof(GenericProjDrawDelegate), genericDraw);

        HooksAttempted++;
        try
        {
            MethodInfo? drawGlow = utilType.GetMethod(
                "DrawGlow",
                AnyFlags,
                null,
                new[] { typeof(Asset<Texture2D>), typeof(Vector2), typeof(float), typeof(float), typeof(Color), typeof(float), typeof(bool), typeof(Rectangle?), typeof(Vector2?), typeof(int) },
                null);
            if (drawGlow is not null && drawGlow.IsStatic)
            {
                hooks.Add(RuntimeHookHelper.Create(drawGlow, (DrawGlowHook)OnDrawGlow));
                HooksInstalled++;
            }
            else
            {
                MissedHooks.Add("FargoSoulsUtil.DrawGlow");
            }
        }
        catch (Exception ex)
        {
            MissedHooks.Add($"FargoSoulsUtil.DrawGlow({ex.GetType().Name})");
        }

        HooksAttempted++;
        try
        {
            MethodInfo? projGlow = utilType.GetMethod(
                "ProjectileWithGlowDraw",
                AnyFlags,
                null,
                new[] { typeof(Projectile), typeof(Color), typeof(Color?), typeof(float), typeof(Texture2D), typeof(bool), typeof(bool) },
                null);
            if (projGlow is not null && projGlow.IsStatic)
            {
                hooks.Add(RuntimeHookHelper.Create(projGlow, (ProjWithGlowHook)OnProjectileWithGlowDraw));
                HooksInstalled++;
            }
            else
            {
                MissedHooks.Add("FargoSoulsUtil.ProjectileWithGlowDraw");
            }
        }
        catch (Exception ex)
        {
            MissedHooks.Add($"FargoSoulsUtil.ProjectileWithGlowDraw({ex.GetType().Name})");
        }

        HooksAttempted++;
        try
        {
            MethodInfo? projTrail = utilType.GetMethod(
                "ProjectileWithTrailDraw",
                AnyFlags,
                null,
                new[] { typeof(Projectile), typeof(Color), typeof(Texture2D), typeof(Vector2?), typeof(int?), typeof(bool), typeof(bool), typeof(Rectangle?) },
                null);
            if (projTrail is not null && projTrail.IsStatic)
            {
                hooks.Add(RuntimeHookHelper.Create(projTrail, (ProjWithTrailHook)OnProjectileWithTrailDraw));
                HooksInstalled++;
            }
            else
            {
                MissedHooks.Add("FargoSoulsUtil.ProjectileWithTrailDraw");
            }
        }
        catch (Exception ex)
        {
            MissedHooks.Add($"FargoSoulsUtil.ProjectileWithTrailDraw({ex.GetType().Name})");
        }
    }

    // ==================== 3. CUTTILES STORM GUARD (59 DEATHRAYS) ====================

    private void InstallCutTilesHooks(Assembly fargoAsm)
    {
        HookCutTilesByTypeName(fargoAsm, "FargowiltasSouls.Content.Projectiles.Deathrays.BaseDeathray", "BaseDeathray.CutTiles");
        HookCutTilesByTypeName(fargoAsm, "FargowiltasSouls.Content.Patreon.Volknet.Projectiles.PlasmaDeathRay", "PlasmaDeathRay.CutTiles");
        HookCutTilesByTypeName(fargoAsm, "FargowiltasSouls.Content.Patreon.Volknet.Projectiles.NanoBlade", "NanoBlade.CutTiles");
    }

    private void HookCutTilesByTypeName(Assembly fargoAsm, string fullName, string label)
    {
        Type? t = fargoAsm.GetType(fullName, false);
        if (t is null)
            return;

        HooksAttempted++;
        try
        {
            MethodInfo? m = t.GetMethod("CutTiles", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
            if (m is not null)
            {
                MethodInfo closed = typeof(FargoTrailAndGlowOptimizer)
                    .GetMethod(nameof(OnCutTiles), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(t);
                Type origType = typeof(Action<>).MakeGenericType(t);
                Type hookType = typeof(Action<,>).MakeGenericType(origType, t);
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

    // ==================== DETOURS (CLOSED STATIC GENERICS: Target == null) ====================

    private static void OnRenderTrail(
        RenderTrailOrig orig,
        Vector2[] positions,
        Func<float, float> widthFunction,
        Func<float, Color> colorFunction,
        Vector2 offset,
        Effect shader,
        int smoothingSegments,
        BlendState? blendState)
    {
        FargoTrailAndGlowOptimizer? opt = active;
        if (opt is null || positions is null || positions.Length < 2 || shader is null)
        {
            orig(positions!, widthFunction, colorFunction, offset, shader!, smoothingSegments, blendState);
            return;
        }

        int cappedSegs = Math.Min(smoothingSegments, opt.cfg.MaxTrailSmoothingSegments);
        if (opt.gov.State >= FargoThermalGovernor.StateHot && cappedSegs > 2)
            cappedSegs = 2;

        if (!string.Equals(opt.cfg.DirectTrailsMode, "direct", StringComparison.OrdinalIgnoreCase) || opt.directTrailDraw is null)
        {
            orig(positions, widthFunction, colorFunction, offset, shader, cappedSegs, blendState);
            return;
        }

        // Build zero-alloc screen-space trail points directly into reusable scratch list
        List<Vector3> pts = opt.trailScratch;
        pts.Clear();
        Vector2 screenPos = Main.screenPosition;
        float offX = offset.X - screenPos.X;
        float offY = offset.Y - screenPos.Y;

        for (int i = 0; i < positions.Length; i++)
        {
            Vector2 p = positions[i];
            if (p.X != 0f || p.Y != 0f)
                pts.Add(new Vector3(p.X + offX, p.Y + offY, 0f));
        }

        if (pts.Count < 2)
            return;

        try
        {
            opt.directTrailDraw(pts, widthFunction, colorFunction, shader, cappedSegs, blendState);
            opt.prof.RecordTrailDirect();
        }
        catch
        {
            // Safe fallback to native RT path if an unusual graphics state occurs
            orig(positions, widthFunction, colorFunction, offset, shader, cappedSegs, blendState);
        }
    }

    private static void OnDrawGlow(
        DrawGlowOrig orig,
        Asset<Texture2D> texture,
        Vector2 position,
        float rotation,
        float scale,
        Color glowColor,
        float glowRadius,
        bool additiveGlow,
        Rectangle? source,
        Vector2? origin,
        int spriteDir)
    {
        FargoTrailAndGlowOptimizer? opt = active;
        if (opt is not null && opt.ShouldSkipGlowHalo())
        {
            opt.prof.RecordGlowReduced();
            return;
        }

        orig(texture, position, rotation, scale, glowColor, glowRadius, additiveGlow, source, origin, spriteDir);
    }

    private static void OnProjectileWithGlowDraw(
        ProjWithGlowOrig orig,
        Projectile projectile,
        Color lightColor,
        Color? glowColor,
        float glowRadius,
        Texture2D? texture,
        bool additiveGlow,
        bool alsoAdditiveMainSprite)
    {
        FargoTrailAndGlowOptimizer? opt = active;
        if (opt is not null && opt.genericProjDraw is not null && opt.ShouldSkipGlowHalo())
        {
            // Draw the main projectile sprite crisply with ZERO 12x additive glow overdraw or SpriteBatch flush!
            opt.genericProjDraw(projectile, lightColor, texture, null, null, null, null);
            opt.prof.RecordGlowReduced();
            return;
        }

        orig(projectile, lightColor, glowColor, glowRadius, texture, additiveGlow, alsoAdditiveMainSprite);
    }

    private static void OnProjectileWithTrailDraw(
        ProjWithTrailOrig orig,
        Projectile projectile,
        Color lightColor,
        Texture2D? texture,
        Vector2? drawPos,
        int? trailLength,
        bool additiveTrail,
        bool alsoAdditiveMainSprite,
        Rectangle? frame)
    {
        FargoTrailAndGlowOptimizer? opt = active;
        if (opt is not null && !string.Equals(opt.cfg.GlowOverdrawMode, "full", StringComparison.OrdinalIgnoreCase))
        {
            int effectiveLen = trailLength ?? (projectile.oldPos?.Length ?? 0);
            if (effectiveLen > 2)
            {
                if (opt.ShouldSkipGlowHalo())
                {
                    trailLength = 2;
                    opt.prof.RecordGlowReduced();
                }
                else if (opt.gov.State >= FargoThermalGovernor.StateWarm)
                {
                    trailLength = Math.Max(2, effectiveLen / 2);
                    opt.prof.RecordGlowReduced();
                }
            }
        }

        orig(projectile, lightColor, texture, drawPos, trailLength, additiveTrail, alsoAdditiveMainSprite, frame);
    }

    private static void OnCutTiles<TProj>(Action<TProj> orig, TProj self)
    {
        FargoTrailAndGlowOptimizer? opt = active;
        if (opt is not null && !string.Equals(opt.cfg.CutTilesMode, "full", StringComparison.OrdinalIgnoreCase))
        {
            bool isOff = string.Equals(opt.cfg.CutTilesMode, "off", StringComparison.OrdinalIgnoreCase);
            if (opt.gov.IsBossActive || opt.gov.State >= FargoThermalGovernor.StateHot)
            {
                opt.prof.RecordCutTilesSkipped();
                return;
            }

            int stride = isOff ? 20 : 12;
            if ((Interlocked.Increment(ref opt.cutTilesSeq) % stride) != 0)
            {
                opt.prof.RecordCutTilesSkipped();
                return;
            }
        }

        orig(self);
    }

    private bool ShouldSkipGlowHalo()
    {
        string mode = cfg.GlowOverdrawMode;
        if (string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(mode, "full", StringComparison.OrdinalIgnoreCase))
            return false;

        int thermal = gov.State;
        return thermal >= FargoThermalGovernor.StateHot
            || (thermal >= FargoThermalGovernor.StateWarm && gov.IsBossActive)
            || (cfg.IsUltra && gov.IsBulletHell);
    }
}
