#nullable enable
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.Graphics.Renderers;
using Terraria.ModLoader;

namespace Dimensity8300AIO.Catalyst;

/// <summary>
/// Port of UltraOptimizer v5.1.1.1 - v5.1.1.5 CalamityHunt (v1.2.4+ &amp; v1.1.x fallback) optimizer hosted in AIO 5:
/// - CalamityHunt v1.2.4+ DefaultParticleRenderer (deferredParticles + immediateParticles):
///   skips empty Update/Draw calls and enforces pool-safe IPooledParticle.RestInPool() spawn cap.
/// - CalamityHunt v1.2.4+ DarkSludge.DrawShapes + DarkSludge.DrawSludge 100% lossless idle skip
///   (zero-alloc DarkSludgeChunk + DarkSludge projectile presence check).
/// - CalamityHunt v1.1.x ParticleSystem legacy fallback.
/// - Zero hooks when CalamityHunt is not loaded or when UltraOptimizer is active.
/// </summary>
internal sealed class CalamityHuntOptimizer
{
    private const BindingFlags InstFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static CalamityHuntOptimizer? activeInstance;

    private readonly List<IDisposable> hooks = new();
    private Func<object, int>? getDeferredCount;
    private Func<object, int>? getImmediateCount;
    private int particleCap = 120;
    private volatile bool active;

    // UO v5.1.1.5 DarkSludge.DrawShapes + DrawSludge lossless idle skip
    private int darkSludgeProjType = -1;
    private Func<bool>? hasDarkSludgeChunk;
    private Action? clearDarkSludgeBridge;
    private Action<object>? invokeDarkSludgeMonolithsOrig;
    private Action<object, Main>? invokeDarkSludgeTilesOrig;
    private uint darkSludgeScanTick = uint.MaxValue;
    private bool darkSludgeHasProj;
    private bool darkSludgeActiveThisFrame;
    private bool darkSludgeFaulted;

    internal bool Hooked => hooks.Count > 0;
    internal int HookCount => hooks.Count;
    internal int IdleSkips { get; private set; }
    internal int ParticlesCapped { get; private set; }
    internal bool DarkSludgeIdleActive { get; private set; }
    internal int DarkSludgeSkips { get; private set; }
    internal string DetectedMode { get; private set; } = "absent";

    internal void Install(Assembly? huntAsm, int cap, AioCompanion companion, AioPatchHealth health)
    {
        Dispose();
        if (huntAsm is null)
            return;

        if (companion.YieldOverlappingToUO)
        {
            DetectedMode = "yielded(UO)";
            health.RecordYielded("CalamityHunt", "UO");
            return;
        }

        activeInstance = this;
        particleCap = Math.Clamp(cap, 40, 600);
        active = true;

        bool v124 = TryInstallHuntV124(huntAsm, health);
        if (!v124)
            TryInstallHuntLegacy(huntAsm, health);

        if (TryInstallDarkSludgeIdleSkip(huntAsm))
        {
            DarkSludgeIdleActive = true;
            health.RecordActive("HuntDarkSludge", 2, "idleSkip");
        }
    }

    private bool TryInstallHuntV124(Assembly huntAsm, AioPatchHealth health)
    {
        try
        {
            Type? dprType = huntAsm.GetType("CalamityHunt.Common.Systems.Particles.DefaultParticleRenderer", false);
            Type? goozIface = huntAsm.GetType("CalamityHunt.Common.Systems.Particles.IGoozParticle", false);
            if (dprType is null || goozIface is null || !typeof(IPooledParticle).IsAssignableFrom(goozIface))
                return false;

            FieldInfo? defField = dprType.GetField("deferredParticles", InstFlags);
            FieldInfo? immField = dprType.GetField("immediateParticles", InstFlags);
            MethodInfo? upd = dprType.GetMethod("Update", InstFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
            MethodInfo? drw = dprType.GetMethod("Draw", InstFlags | BindingFlags.DeclaredOnly, null, new[] { typeof(SpriteBatch) }, null);
            MethodInfo? add = dprType.GetMethod("Add", InstFlags | BindingFlags.DeclaredOnly, null, new[] { goozIface }, null);
            if (defField is null || immField is null || upd is null || drw is null)
                return false;

            getDeferredCount = CompileCollectionCountGetter(dprType, defField);
            getImmediateCount = CompileCollectionCountGetter(dprType, immField);
            if (getDeferredCount is null || getImmediateCount is null)
                return false;

            MethodInfo onUpd = typeof(CalamityHuntOptimizer).GetMethod(nameof(OnDprUpdate), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(dprType);
            Type updOrig = typeof(Action<>).MakeGenericType(dprType);
            hooks.Add(RuntimeHookHelper.Create(upd, Delegate.CreateDelegate(typeof(Action<,>).MakeGenericType(updOrig, dprType), onUpd)));

            MethodInfo onDrw = typeof(CalamityHuntOptimizer).GetMethod(nameof(OnDprDraw), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(dprType);
            Type drwOrig = typeof(Action<,>).MakeGenericType(dprType, typeof(SpriteBatch));
            hooks.Add(RuntimeHookHelper.Create(drw, Delegate.CreateDelegate(typeof(Action<,,>).MakeGenericType(drwOrig, dprType, typeof(SpriteBatch)), onDrw)));

            if (add is not null)
            {
                MethodInfo onAdd = typeof(CalamityHuntOptimizer).GetMethod(nameof(OnDprAdd), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(dprType, goozIface);
                Type addOrig = typeof(Action<,>).MakeGenericType(dprType, goozIface);
                hooks.Add(RuntimeHookHelper.Create(add, Delegate.CreateDelegate(typeof(Action<,,>).MakeGenericType(addOrig, dprType, goozIface), onAdd)));
            }

            DetectedMode = "v1.2.4+";
            health.RecordActive("CalamityHunt", hooks.Count, "v1.2.4+");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void TryInstallHuntLegacy(Assembly huntAsm, AioPatchHealth health)
    {
        try
        {
            Type? psType = huntAsm.GetType("CalamityHunt.Common.Systems.Particles.ParticleSystem", false);
            if (psType is null)
                return;

            FieldInfo? listField = psType.GetField("particles", InstFlags);
            MethodInfo? upd = psType.GetMethod("Update", InstFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
            if (listField is null || upd is null)
                return;

            getDeferredCount = CompileCollectionCountGetter(psType, listField);
            getImmediateCount = _ => 0;
            if (getDeferredCount is null)
                return;

            MethodInfo onUpd = typeof(CalamityHuntOptimizer).GetMethod(nameof(OnDprUpdate), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(psType);
            Type updOrig = typeof(Action<>).MakeGenericType(psType);
            hooks.Add(RuntimeHookHelper.Create(upd, Delegate.CreateDelegate(typeof(Action<,>).MakeGenericType(updOrig, psType), onUpd)));

            DetectedMode = "v1.1.x";
            health.RecordActive("CalamityHunt", hooks.Count, "v1.1.x");
        }
        catch { }
    }

    private bool TryInstallDarkSludgeIdleSkip(Assembly huntAsm)
    {
        try
        {
            Mod? huntMod = AioCompanion.TryFindMod("CalamityHunt");
            if (huntMod is null || !huntMod.TryFind<ModProjectile>("DarkSludge", out ModProjectile? dsProj) || dsProj is null)
                return false;

            Type? darkSludgeType = huntAsm.GetType("CalamityHunt.Content.Projectiles.Weapons.Ranged.DarkSludge", false);
            Type? chunkType = huntAsm.GetType("CalamityHunt.Content.Particles.DarkSludgeChunk", false);
            Type? mainModType = huntAsm.GetType("CalamityHunt.CalamityHunt", false);
            Type? dprType = huntAsm.GetType("CalamityHunt.Common.Systems.Particles.DefaultParticleRenderer", false);
            Type? goozIface = huntAsm.GetType("CalamityHunt.Common.Systems.Particles.IGoozParticle", false);
            if (darkSludgeType is null || chunkType is null || mainModType is null || dprType is null || goozIface is null)
                return false;

            PropertyInfo? particlesProp = mainModType.GetProperty("Particles", StaticFlags);
            FieldInfo? deferredField = dprType.GetField("deferredParticles", InstFlags);
            FieldInfo? immediateField = dprType.GetField("immediateParticles", InstFlags);
            if (particlesProp is null || !particlesProp.CanRead || deferredField is null || immediateField is null)
                return false;

            MethodInfo? drawShapes = null;
            MethodInfo? drawSludge = null;
            MethodInfo[] methods = darkSludgeType.GetMethods(InstFlags | BindingFlags.DeclaredOnly);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.ReturnType != typeof(void))
                    continue;
                ParameterInfo[] ps = m.GetParameters();
                if (m.Name == "DrawShapes" && ps.Length == 1 && typeof(Delegate).IsAssignableFrom(ps[0].ParameterType))
                    drawShapes = m;
                else if (m.Name == "DrawSludge" && ps.Length == 2 && typeof(Delegate).IsAssignableFrom(ps[0].ParameterType) && ps[1].ParameterType == typeof(Main))
                    drawSludge = m;
            }

            if (drawShapes is null || drawSludge is null)
                return false;

            Type bridgeType = typeof(DarkSludgeChunkBridge<,,>).MakeGenericType(dprType, goozIface, chunkType);
            MethodInfo? initM = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
            MethodInfo? clearM = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
            MethodInfo? hasM = bridgeType.GetMethod("HasAnyChunk", BindingFlags.Static | BindingFlags.Public);
            if (initM is null || hasM is null || !(bool)initM.Invoke(null, new object[] { particlesProp, deferredField, immediateField })!)
                return false;

            Type origMonolithsType = drawShapes.GetParameters()[0].ParameterType;
            Type origTilesType = drawSludge.GetParameters()[0].ParameterType;

            ParameterExpression d1 = Expression.Parameter(typeof(object), "d");
            invokeDarkSludgeMonolithsOrig = Expression.Lambda<Action<object>>(
                Expression.Invoke(Expression.Convert(d1, origMonolithsType)), d1).Compile(preferInterpretation: true);

            ParameterExpression d2 = Expression.Parameter(typeof(object), "d");
            ParameterExpression m2 = Expression.Parameter(typeof(Main), "m");
            invokeDarkSludgeTilesOrig = Expression.Lambda<Action<object, Main>>(
                Expression.Invoke(Expression.Convert(d2, origTilesType), m2), d2, m2).Compile(preferInterpretation: true);

            darkSludgeProjType = dsProj.Type;
            hasDarkSludgeChunk = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), hasM);
            if (clearM is not null)
                clearDarkSludgeBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearM);
            darkSludgeScanTick = uint.MaxValue;
            darkSludgeHasProj = false;
            darkSludgeActiveThisFrame = false;
            darkSludgeFaulted = false;

            MethodInfo closedShapes = typeof(CalamityHuntOptimizer)
                .GetMethod(nameof(OnDarkSludgeDrawShapes), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(darkSludgeType, origMonolithsType);
            Type origShapesType = typeof(Action<,>).MakeGenericType(darkSludgeType, origMonolithsType);
            Type hookShapesType = typeof(Action<,,>).MakeGenericType(origShapesType, darkSludgeType, origMonolithsType);

            MethodInfo closedSludge = typeof(CalamityHuntOptimizer)
                .GetMethod(nameof(OnDarkSludgeDrawSludge), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(darkSludgeType, origTilesType);
            Type origSludgeType = typeof(Action<,,>).MakeGenericType(darkSludgeType, origTilesType, typeof(Main));
            Type hookSludgeType = typeof(Action<,,,>).MakeGenericType(origSludgeType, darkSludgeType, origTilesType, typeof(Main));

            IDisposable h1 = RuntimeHookHelper.Create(drawShapes, Delegate.CreateDelegate(hookShapesType, closedShapes));
            try
            {
                IDisposable h2 = RuntimeHookHelper.Create(drawSludge, Delegate.CreateDelegate(hookSludgeType, closedSludge));
                hooks.Add(h1);
                hooks.Add(h2);
                return true;
            }
            catch
            {
                try { h1.Dispose(); } catch { }
                throw;
            }
        }
        catch
        {
            try { clearDarkSludgeBridge?.Invoke(); } catch { }
            clearDarkSludgeBridge = null;
            hasDarkSludgeChunk = null;
            invokeDarkSludgeMonolithsOrig = null;
            invokeDarkSludgeTilesOrig = null;
            darkSludgeProjType = -1;
            return false;
        }
    }

    private bool HasActiveDarkSludgeProjectile()
    {
        uint tick = Main.GameUpdateCount;
        if (tick == darkSludgeScanTick)
            return darkSludgeHasProj;

        darkSludgeScanTick = tick;
        bool found = false;
        int target = darkSludgeProjType;
        Projectile[]? projs = Main.projectile;
        if (target >= 0 && projs is not null)
        {
            int lim = Math.Min(Main.maxProjectiles, projs.Length);
            for (int i = 0; i < lim; i++)
            {
                Projectile? p = projs[i];
                if (p is not null && p.active && p.type == target)
                {
                    found = true;
                    break;
                }
            }
        }
        darkSludgeHasProj = found;
        return found;
    }

    private static void OnDarkSludgeDrawShapes<TSelf, TOrig>(
        Action<TSelf, TOrig> orig, TSelf self, TOrig origCheckMonoliths)
        where TSelf : class
        where TOrig : Delegate
    {
        CalamityHuntOptimizer? opt = activeInstance;
        bool skip = false;
        if (opt is not null && opt.active && !opt.darkSludgeFaulted && !Main.gameMenu && opt.invokeDarkSludgeMonolithsOrig is not null)
        {
            try
            {
                bool hasAny = opt.HasActiveDarkSludgeProjectile() || (opt.hasDarkSludgeChunk is not null && opt.hasDarkSludgeChunk());
                opt.darkSludgeActiveThisFrame = hasAny;
                skip = !hasAny;
            }
            catch
            {
                opt.darkSludgeFaulted = true;
                opt.darkSludgeActiveThisFrame = true;
            }
        }
        else if (opt is not null)
        {
            opt.darkSludgeActiveThisFrame = true;
        }

        if (skip && opt is not null)
        {
            opt.DarkSludgeSkips++;
            opt.invokeDarkSludgeMonolithsOrig!(origCheckMonoliths);
            return;
        }

        orig(self, origCheckMonoliths);
    }

    private static void OnDarkSludgeDrawSludge<TSelf, TOrig>(
        Action<TSelf, TOrig, Main> orig, TSelf self, TOrig origDoDrawTiles, Main main)
        where TSelf : class
        where TOrig : Delegate
    {
        CalamityHuntOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && !opt.darkSludgeFaulted && !Main.gameMenu &&
            !opt.darkSludgeActiveThisFrame && opt.invokeDarkSludgeTilesOrig is not null)
        {
            opt.DarkSludgeSkips++;
            opt.invokeDarkSludgeTilesOrig(origDoDrawTiles, main);
            return;
        }

        orig(self, origDoDrawTiles, main);
    }

    private static class DarkSludgeChunkBridge<TDpr, TIGooz, TChunk>
        where TDpr : class
        where TIGooz : class
        where TChunk : class
    {
        private static Func<object?>? getMainParticles;
        private static Func<TDpr, List<TIGooz>?>? getDeferred;
        private static Func<TDpr, List<TIGooz>?>? getImmediate;

        public static bool Initialize(PropertyInfo particlesProp, FieldInfo deferredField, FieldInfo immediateField)
        {
            if (deferredField.FieldType != typeof(List<TIGooz>) || immediateField.FieldType != typeof(List<TIGooz>))
                return false;

            getMainParticles = Expression.Lambda<Func<object?>>(
                Expression.Convert(Expression.Property(null, particlesProp), typeof(object)))
                .Compile(preferInterpretation: true);

            ParameterExpression r = Expression.Parameter(typeof(TDpr), "r");
            getDeferred = Expression.Lambda<Func<TDpr, List<TIGooz>?>>(Expression.Field(r, deferredField), r)
                .Compile(preferInterpretation: true);
            getImmediate = Expression.Lambda<Func<TDpr, List<TIGooz>?>>(Expression.Field(r, immediateField), r)
                .Compile(preferInterpretation: true);
            return true;
        }

        public static void Clear()
        {
            getMainParticles = null;
            getDeferred = null;
            getImmediate = null;
        }

        public static bool HasAnyChunk()
        {
            if (getMainParticles is null || getDeferred is null || getImmediate is null)
                return true;

            object? raw = getMainParticles();
            if (raw is null)
                return false;
            if (raw is not TDpr dpr)
                return true;

            List<TIGooz>? def = getDeferred(dpr);
            if (def is not null)
            {
                for (int i = 0; i < def.Count; i++)
                {
                    if (def[i] is TChunk)
                        return true;
                }
            }

            List<TIGooz>? imm = getImmediate(dpr);
            if (imm is not null)
            {
                for (int i = 0; i < imm.Count; i++)
                {
                    if (imm[i] is TChunk)
                        return true;
                }
            }

            return false;
        }
    }

    private static Func<object, int>? CompileCollectionCountGetter(Type ownerType, FieldInfo field)
    {
        try
        {
            PropertyInfo? countProp = field.FieldType.GetProperty("Count");
            if (countProp is null || countProp.PropertyType != typeof(int))
                return null;

            ParameterExpression obj = Expression.Parameter(typeof(object), "o");
            MemberExpression f = Expression.Field(Expression.Convert(obj, ownerType), field);
            Expression safeCount = Expression.Condition(
                Expression.Equal(f, Expression.Constant(null, field.FieldType)),
                Expression.Constant(0),
                Expression.Property(f, countProp));
            return Expression.Lambda<Func<object, int>>(safeCount, obj).Compile(preferInterpretation: true);
        }
        catch
        {
            return null;
        }
    }

    private bool IsEmpty(object renderer)
    {
        if (getDeferredCount is null || getImmediateCount is null)
            return false;
        return (getDeferredCount(renderer) + getImmediateCount(renderer)) == 0;
    }

    private int GetTotal(object renderer)
    {
        if (getDeferredCount is null || getImmediateCount is null)
            return 0;
        return getDeferredCount(renderer) + getImmediateCount(renderer);
    }

    private static void OnDprUpdate<TRenderer>(Action<TRenderer> orig, TRenderer self) where TRenderer : class
    {
        CalamityHuntOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && self is not null && opt.IsEmpty(self))
        {
            opt.IdleSkips++;
            return;
        }
        orig(self!);
    }

    private static void OnDprDraw<TRenderer>(Action<TRenderer, SpriteBatch> orig, TRenderer self, SpriteBatch sb) where TRenderer : class
    {
        CalamityHuntOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && self is not null && opt.IsEmpty(self))
        {
            opt.IdleSkips++;
            return;
        }
        orig(self!, sb);
    }

    private static void OnDprAdd<TRenderer, TParticle>(Action<TRenderer, TParticle> orig, TRenderer self, TParticle particle)
        where TRenderer : class
        where TParticle : class
    {
        CalamityHuntOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && self is not null && particle is not null && !Main.gameMenu)
        {
            if (opt.GetTotal(self) >= opt.particleCap)
            {
                if (particle is IPooledParticle pooled)
                {
                    try { pooled.RestInPool(); } catch { }
                }
                opt.ParticlesCapped++;
                return;
            }
        }
        orig(self!, particle!);
    }

    internal void Dispose()
    {
        active = false;
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        for (int i = hooks.Count - 1; i >= 0; i--)
        {
            try { hooks[i].Dispose(); }
            catch { }
        }
        hooks.Clear();

        try { clearDarkSludgeBridge?.Invoke(); } catch { }
        clearDarkSludgeBridge = null;
        hasDarkSludgeChunk = null;
        invokeDarkSludgeMonolithsOrig = null;
        invokeDarkSludgeTilesOrig = null;
        darkSludgeProjType = -1;
        darkSludgeScanTick = uint.MaxValue;
        darkSludgeHasProj = false;
        darkSludgeActiveThisFrame = false;
        darkSludgeFaulted = false;
        DarkSludgeIdleActive = false;
        DarkSludgeSkips = 0;

        getDeferredCount = null;
        getImmediateCount = null;
        DetectedMode = "absent";
        IdleSkips = 0;
        ParticlesCapped = 0;
    }
}
