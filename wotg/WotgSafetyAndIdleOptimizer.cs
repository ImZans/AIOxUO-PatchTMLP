#nullable enable
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace Dimensity8300AIO.Wotg;

/// <summary>
/// UO v5.1.1.0 stability &amp; idle optimizations for Wrath of the Gods and Luminance:
/// 1. TerminusProjectiveBeam &amp; TerminusStairAppearanceBeam KeyNotFoundException crash guard.
/// 2. GenesisGrassTargetManager.RenderToGrassTargetWrapper viewport-cached 8x MSAA + Depth24 RT idle skip.
/// 3. PetBlackHoleRenderer.RenderBlackHoleWithDyes O(1) AnyTargetsAllocated skip.
/// 4. Luminance ScreenShakeSystem.ModifyScreenPosition &amp; BlockerSystem.UpdateUI lossless idle skips
///    (auto-yielded whenever Launcher v0.2.2 LuminancePerfPatch or UltraOptimizer is active).
/// Uses closed static generic delegates (&lt;TSelf&gt;) for strict MonoMod v25.4 signature compliance.
/// </summary>
internal sealed class WotgSafetyAndIdleOptimizer
{
    private const BindingFlags AnyFlags =
        BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags StaticFlags =
        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceDecl =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private static WotgSafetyAndIdleOptimizer? activeInstance;

    private readonly List<IDisposable> hooks = new();
    private bool loggedTerminusGuard;

    private Func<int>? getShakesCount;
    private Func<float>? getUniversalRumbleStrength;
    private Func<int>? getBlockerCount;
    private Func<bool>? getAnythingWasBlocked;

    // UO v5.1.1.0 GenesisGrassTargetManager 8x MSAA RT viewport-cached skip
    private Func<int>? getGenesisPointsCount;
    private Func<bool>? getTilesUninteractable;
    private int genesisGrassTileType = -1;
    private uint genesisGrassScanTick;
    private int genesisGrassScanX0;
    private int genesisGrassScanY0;
    private int genesisGrassScanX1;
    private int genesisGrassScanY1;
    private bool genesisGrassOnScreen;

    // UO v5.1.1.0 PetBlackHoleRenderer O(1) idle skip
    private Func<bool>? getPetBlackHoleAnyTargets;
    private Action<object, int>? invokePetBlackHoleOrig;

    // UO v5.1.1.5 AvatarOtherworldyThornRenderManager.PrepareTarget lossless idle skip
    private int avatarThornProjType = -1;
    private Action<bool>? setAvatarThornsRendered;
    private uint avatarThornScanTick = uint.MaxValue;
    private bool avatarThornFoundAny;
    private bool avatarThornFaulted;

    internal bool TerminusGuardActive { get; private set; }
    internal bool GenesisGrassIdleActive { get; private set; }
    internal bool PetBlackHoleIdleActive { get; private set; }
    internal bool AvatarThornIdleActive { get; private set; }
    internal bool ScreenShakeIdleActive { get; private set; }
    internal bool BlockerIdleActive { get; private set; }
    internal int HookCount => hooks.Count;
    internal int TerminusCatches { get; private set; }
    internal int GenesisGrassSkips { get; private set; }
    internal int PetBlackHoleSkips { get; private set; }
    internal int AvatarThornSkips { get; private set; }
    internal int IdleSkips { get; private set; }

    internal void Install(Assembly? wotgAsm, Assembly? lumAsm, bool enableTerminusGuard, AioCompanion companion)
    {
        activeInstance = this;

        if (companion.YieldOverlappingToUO)
            return;

        if (wotgAsm is not null)
        {
            if (enableTerminusGuard)
                TerminusGuardActive = InstallTerminusGuards(wotgAsm);

            GenesisGrassIdleActive = InstallGenesisGrassIdleSkip(wotgAsm);
            PetBlackHoleIdleActive = InstallPetBlackHoleIdleSkip(wotgAsm);
            AvatarThornIdleActive = InstallAvatarThornIdleSkip(wotgAsm);
        }

        if (lumAsm is not null && !companion.YieldLuminanceScreenFiltersToCompanion)
        {
            ScreenShakeIdleActive = InstallScreenShakeIdleSkip(lumAsm);
            BlockerIdleActive = InstallBlockerIdleSkip(lumAsm);
        }
    }

    private bool InstallTerminusGuards(Assembly noxusAsm)
    {
        bool any = false;

        try
        {
            Type? t = noxusAsm.GetType("NoxusBoss.Content.Projectiles.TerminusProjectiveBeam", throwOnError: false);
            MethodInfo? m = t?.GetMethod("RenderPlayerDisintegrationEffect", AnyFlags, null, new[] { typeof(float) }, null);
            if (t is not null && m is not null && m.ReturnType == typeof(void))
            {
                if (m.IsStatic)
                {
                    hooks.Add(RuntimeHookHelper.Create(m, (Action<Action<float>, float>)OnTerminusDisintegrationStatic));
                }
                else
                {
                    MethodInfo closed = typeof(WotgSafetyAndIdleOptimizer)
                        .GetMethod(nameof(OnTerminusDisintegrationInst), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(t);
                    Type origType = typeof(Action<,>).MakeGenericType(t, typeof(float));
                    Type hookType = typeof(Action<,,>).MakeGenericType(origType, t, typeof(float));
                    hooks.Add(RuntimeHookHelper.Create(m, Delegate.CreateDelegate(hookType, closed)));
                }
                any = true;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:wotg] TerminusProjectiveBeam guard skipped: {ex.Message}");
        }

        try
        {
            Type? t2 = noxusAsm.GetType("NoxusBoss.Content.Projectiles.TerminusStairAppearanceBeam", throwOnError: false);
            MethodInfo? m2 = t2?.GetMethod("RenderPlayerDisintegrationEffect", AnyFlags, null, Type.EmptyTypes, null);
            if (t2 is not null && m2 is not null && m2.ReturnType == typeof(void))
            {
                if (m2.IsStatic)
                {
                    hooks.Add(RuntimeHookHelper.Create(m2, (Action<Action>)OnTerminusStairStatic));
                }
                else
                {
                    MethodInfo closed = typeof(WotgSafetyAndIdleOptimizer)
                        .GetMethod(nameof(OnTerminusStairInst), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(t2);
                    Type origType = typeof(Action<>).MakeGenericType(t2);
                    Type hookType = typeof(Action<,>).MakeGenericType(origType, t2);
                    hooks.Add(RuntimeHookHelper.Create(m2, Delegate.CreateDelegate(hookType, closed)));
                }
                any = true;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:wotg] TerminusStairAppearanceBeam guard skipped: {ex.Message}");
        }

        return any;
    }

    private bool InstallGenesisGrassIdleSkip(Assembly noxusAsm)
    {
        try
        {
            Type? grassMgr = noxusAsm.GetType("NoxusBoss.Content.Tiles.GenesisComponents.GenesisGrassTargetManager", throwOnError: false);
            Type? growSys = noxusAsm.GetType("NoxusBoss.Content.Tiles.GenesisComponents.Seedling.GrowingGenesisRenderSystem", throwOnError: false);
            Type? tileDis = noxusAsm.GetType("NoxusBoss.Core.World.TileDisabling.TileDisablingSystem", throwOnError: false);
            MethodInfo? renderWrap = grassMgr?.GetMethod("RenderToGrassTargetWrapper", StaticFlags, null, Type.EmptyTypes, null);
            FieldInfo? pointsField = growSys?.GetField("genesisPoints", StaticFlags);

            Mod? noxusMod = AioCompanion.TryFindMod("NoxusBoss");
            if (noxusMod is not null && noxusMod.TryFind<ModTile>("GenesisGrass", out ModTile? ggTile) && ggTile is not null)
                genesisGrassTileType = ggTile.Type;

            if (renderWrap is null || renderWrap.ReturnType != typeof(void) || pointsField is null)
                return false;

            getGenesisPointsCount = CompileStaticCollectionCountGetter(pointsField);
            if (getGenesisPointsCount is null)
                return false;

            if (tileDis is not null)
            {
                PropertyInfo? unintProp = tileDis.GetProperty("TilesAreUninteractable", StaticFlags);
                if (unintProp is not null && unintProp.PropertyType == typeof(bool))
                    getTilesUninteractable = Expression.Lambda<Func<bool>>(Expression.Property(null, unintProp)).Compile(preferInterpretation: true);
            }

            hooks.Add(RuntimeHookHelper.Create(renderWrap, (Action<Action>)OnGenesisGrassRenderWrapper));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:wotg] GenesisGrassTargetManager idle skip skipped: {ex.Message}");
            getGenesisPointsCount = null;
            getTilesUninteractable = null;
            return false;
        }
    }

    private bool InstallPetBlackHoleIdleSkip(Assembly noxusAsm)
    {
        try
        {
            Type? pbhType = noxusAsm.GetType("NoxusBoss.Content.Items.Pets.PetBlackHoleRenderer", throwOnError: false);
            Type? irtType = noxusAsm.GetType("NoxusBoss.Core.Graphics.RenderTargets.InstancedRequestableTarget", throwOnError: false);
            if (pbhType is null || irtType is null)
                return false;

            PropertyInfo? bhTargetProp = pbhType.GetProperty("BlackHoleTarget", StaticFlags);
            PropertyInfo? anyAllocProp = irtType.GetProperty("AnyTargetsAllocated", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (bhTargetProp is null || anyAllocProp is null || anyAllocProp.PropertyType != typeof(bool))
                return false;

            MethodInfo[] methods = pbhType.GetMethods(StaticFlags);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.Name != "RenderBlackHoleWithDyes" || m.ReturnType != typeof(void))
                    continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 2 && typeof(Delegate).IsAssignableFrom(ps[0].ParameterType) && ps[1].ParameterType == typeof(int))
                {
                    Type origDelType = ps[0].ParameterType;
                    ParameterExpression dP = Expression.Parameter(typeof(object), "d");
                    ParameterExpression iP = Expression.Parameter(typeof(int), "t");
                    invokePetBlackHoleOrig = Expression.Lambda<Action<object, int>>(
                        Expression.Invoke(Expression.Convert(dP, origDelType), iP), dP, iP).Compile();

                    ParameterExpression v = Expression.Variable(bhTargetProp.PropertyType, "t");
                    Expression body = Expression.Block(
                        new[] { v },
                        Expression.Assign(v, Expression.Property(null, bhTargetProp)),
                        Expression.Condition(
                            Expression.NotEqual(v, Expression.Constant(null, bhTargetProp.PropertyType)),
                            Expression.Property(v, anyAllocProp),
                            Expression.Constant(false)));
                    getPetBlackHoleAnyTargets = Expression.Lambda<Func<bool>>(body).Compile(preferInterpretation: true);

                    MethodInfo closed = typeof(WotgSafetyAndIdleOptimizer)
                        .GetMethod(nameof(OnPetBlackHoleRender), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(origDelType);
                    Type origType = typeof(Action<,>).MakeGenericType(origDelType, typeof(int));
                    Type hookType = typeof(Action<,,>).MakeGenericType(origType, origDelType, typeof(int));
                    hooks.Add(RuntimeHookHelper.Create(m, Delegate.CreateDelegate(hookType, closed)));
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:wotg] PetBlackHoleRenderer idle skip skipped: {ex.Message}");
            getPetBlackHoleAnyTargets = null;
            invokePetBlackHoleOrig = null;
        }

        return false;
    }

    private bool InstallAvatarThornIdleSkip(Assembly noxusAsm)
    {
        try
        {
            Type? thornMgr = noxusAsm.GetType(
                "NoxusBoss.Content.NPCs.Bosses.Avatar.SpecificEffectManagers.AvatarOtherworldyThornRenderManager",
                throwOnError: false);
            if (thornMgr is null)
                return false;

            Mod? noxusMod = AioCompanion.TryFindMod("NoxusBoss");
            if (noxusMod is null || !noxusMod.TryFind<ModProjectile>("OtherworldlyThorn", out ModProjectile? thornProj) || thornProj is null)
                return false;

            PropertyInfo? renderedProp = thornMgr.GetProperty("ThornsWereRenderedLastFrame", StaticFlags);
            MethodInfo? setRendered = renderedProp?.GetSetMethod(true);
            MethodInfo? prepMethod = thornMgr.GetMethod("PrepareTarget", InstanceDecl, null, Type.EmptyTypes, null);
            if (renderedProp is null || renderedProp.PropertyType != typeof(bool) || setRendered is null ||
                prepMethod is null || prepMethod.ReturnType != typeof(void))
            {
                return false;
            }

            ParameterExpression bParam = Expression.Parameter(typeof(bool), "v");
            setAvatarThornsRendered = Expression.Lambda<Action<bool>>(
                Expression.Call(setRendered, bParam), bParam).Compile(preferInterpretation: true);
            avatarThornProjType = thornProj.Type;
            avatarThornScanTick = uint.MaxValue;
            avatarThornFoundAny = false;
            avatarThornFaulted = false;

            MethodInfo closed = typeof(WotgSafetyAndIdleOptimizer)
                .GetMethod(nameof(OnAvatarThornPrepareTarget), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(thornMgr);
            Type origType = typeof(Action<>).MakeGenericType(thornMgr);
            Type hookType = typeof(Action<,>).MakeGenericType(origType, thornMgr);
            hooks.Add(RuntimeHookHelper.Create(prepMethod, Delegate.CreateDelegate(hookType, closed)));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:wotg] AvatarOtherworldyThornRenderManager idle skip skipped: {ex.Message}");
            avatarThornProjType = -1;
            setAvatarThornsRendered = null;
            return false;
        }
    }

    private bool InstallScreenShakeIdleSkip(Assembly lumAsm)
    {
        try
        {
            Type? ssType = lumAsm.GetType("Luminance.Core.Graphics.ScreenShakeSystem", throwOnError: false);
            if (ssType is null)
                return false;

            FieldInfo? shakesField = ssType.GetField("shakes", StaticFlags);
            FieldInfo? rumbleField = ssType.GetField("universalRumble", StaticFlags);
            MethodInfo? modifyMethod = ssType.GetMethod("ModifyScreenPosition", InstanceDecl, null, Type.EmptyTypes, null);
            if (shakesField is null || rumbleField is null || modifyMethod is null || modifyMethod.ReturnType != typeof(void))
                return false;

            FieldInfo? strengthField = rumbleField.FieldType.GetField("ShakeStrength", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (strengthField is null || strengthField.FieldType != typeof(float))
                return false;

            getShakesCount = CompileStaticCollectionCountGetter(shakesField);
            if (getShakesCount is null)
                return false;

            Expression rumbleExpr = Expression.Field(null, rumbleField);
            Expression strengthExpr = rumbleField.FieldType.IsValueType
                ? (Expression)Expression.Field(rumbleExpr, strengthField)
                : Expression.Condition(
                    Expression.ReferenceEqual(rumbleExpr, Expression.Constant(null, rumbleField.FieldType)),
                    Expression.Constant(0f),
                    Expression.Field(rumbleExpr, strengthField));
            getUniversalRumbleStrength = Expression.Lambda<Func<float>>(strengthExpr).Compile(preferInterpretation: true);

            MethodInfo closed = typeof(WotgSafetyAndIdleOptimizer)
                .GetMethod(nameof(OnModifyScreenPosition), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(ssType);
            Type origType = typeof(Action<>).MakeGenericType(ssType);
            Type hookType = typeof(Action<,>).MakeGenericType(origType, ssType);
            hooks.Add(RuntimeHookHelper.Create(modifyMethod, Delegate.CreateDelegate(hookType, closed)));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:wotg] ScreenShakeSystem idle skip skipped: {ex.Message}");
            getShakesCount = null;
            getUniversalRumbleStrength = null;
            return false;
        }
    }

    private bool InstallBlockerIdleSkip(Assembly lumAsm)
    {
        try
        {
            Type? blockerType = lumAsm.GetType("Luminance.Core.Graphics.BlockerSystem", throwOnError: false);
            if (blockerType is null)
                return false;

            FieldInfo? listField = blockerType.GetField("blockerConditions", StaticFlags);
            PropertyInfo? blockedProp = blockerType.GetProperty("AnythingWasBlockedLastFrame", StaticFlags);
            MethodInfo? updUi = blockerType.GetMethod("UpdateUI", InstanceDecl, null, new[] { typeof(GameTime) }, null);
            if (listField is null || blockedProp is null || blockedProp.PropertyType != typeof(bool) ||
                updUi is null || updUi.ReturnType != typeof(void))
            {
                return false;
            }

            getBlockerCount = CompileStaticCollectionCountGetter(listField);
            if (getBlockerCount is null)
                return false;

            getAnythingWasBlocked = Expression.Lambda<Func<bool>>(Expression.Property(null, blockedProp))
                .Compile(preferInterpretation: true);

            MethodInfo closed = typeof(WotgSafetyAndIdleOptimizer)
                .GetMethod(nameof(OnBlockerUpdateUI), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(blockerType);
            Type origType = typeof(Action<,>).MakeGenericType(blockerType, typeof(GameTime));
            Type hookType = typeof(Action<,,>).MakeGenericType(origType, blockerType, typeof(GameTime));
            hooks.Add(RuntimeHookHelper.Create(updUi, Delegate.CreateDelegate(hookType, closed)));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:wotg] BlockerSystem idle skip skipped: {ex.Message}");
            getBlockerCount = null;
            getAnythingWasBlocked = null;
            return false;
        }
    }

    private static Func<int>? CompileStaticCollectionCountGetter(FieldInfo field)
    {
        PropertyInfo? countProp = field.FieldType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
        if (countProp is null || countProp.PropertyType != typeof(int))
            return null;

        ParameterExpression tmp = Expression.Variable(field.FieldType, "c");
        Expression body = Expression.Block(
            new[] { tmp },
            Expression.Assign(tmp, Expression.Field(null, field)),
            Expression.Condition(
                Expression.ReferenceEqual(tmp, Expression.Constant(null, field.FieldType)),
                Expression.Constant(0),
                Expression.Property(tmp, countProp)));
        return Expression.Lambda<Func<int>>(body).Compile(preferInterpretation: true);
    }

    private static void OnGenesisGrassRenderWrapper(Action orig)
    {
        WotgSafetyAndIdleOptimizer? opt = activeInstance;
        if (opt is not null && !Main.gameMenu)
        {
            if (opt.getGenesisPointsCount is not null && opt.getGenesisPointsCount() == 0)
            {
                opt.GenesisGrassSkips++;
                return;
            }
            if (opt.getTilesUninteractable is not null && opt.getTilesUninteractable())
            {
                opt.GenesisGrassSkips++;
                return;
            }
            if (opt.genesisGrassTileType >= 0 && !opt.HasGenesisGrassOnScreen())
            {
                opt.GenesisGrassSkips++;
                return;
            }
        }

        orig();
    }

    private bool HasGenesisGrassOnScreen()
    {
        int targetTile = genesisGrassTileType;
        if (targetTile < 0 || Main.maxTilesX <= 0 || Main.maxTilesY <= 0)
            return true;

        Vector2 zoom = Main.GameViewMatrix is not null ? Main.GameViewMatrix.Zoom : Vector2.One;
        float zoomX = Math.Max(0.25f, Math.Abs(zoom.X));
        float zoomY = Math.Max(0.25f, Math.Abs(zoom.Y));
        float halfW = (Main.screenWidth * 0.5f) / zoomX;
        float halfH = (Main.screenHeight * 0.5f) / zoomY;
        float centerX = Main.screenPosition.X + Main.screenWidth * 0.5f;
        float centerY = Main.screenPosition.Y + Main.screenHeight * 0.5f;

        const int padTiles = 10;
        int x0 = Math.Max(0, (int)((centerX - halfW) / 16f) - padTiles);
        int x1 = Math.Min(Main.maxTilesX - 1, (int)((centerX + halfW) / 16f) + padTiles);
        int y0 = Math.Max(0, (int)((centerY - halfH) / 16f) - padTiles);
        int y1 = Math.Min(Main.maxTilesY - 1, (int)((centerY + halfH) / 16f) + padTiles);

        uint tick = Main.GameUpdateCount;
        if (unchecked(tick - genesisGrassScanTick) < 4u &&
            x0 == genesisGrassScanX0 && y0 == genesisGrassScanY0 &&
            x1 == genesisGrassScanX1 && y1 == genesisGrassScanY1)
        {
            return genesisGrassOnScreen;
        }

        genesisGrassScanTick = tick;
        genesisGrassScanX0 = x0;
        genesisGrassScanY0 = y0;
        genesisGrassScanX1 = x1;
        genesisGrassScanY1 = y1;

        bool found = false;
        for (int x = x0; x <= x1 && !found; x++)
        {
            for (int y = y0; y <= y1; y++)
            {
                Tile t = Main.tile[x, y];
                if (t.HasTile && t.TileType == targetTile)
                {
                    found = true;
                    break;
                }
            }
        }

        genesisGrassOnScreen = found;
        return found;
    }

    private static void OnPetBlackHoleRender<TOrig>(
        Action<TOrig, int> origHook,
        TOrig origDetailed,
        int detailedDrawType)
        where TOrig : Delegate
    {
        WotgSafetyAndIdleOptimizer? opt = activeInstance;
        if (opt is not null && !Main.gameMenu && opt.getPetBlackHoleAnyTargets is not null &&
            opt.invokePetBlackHoleOrig is not null && !opt.getPetBlackHoleAnyTargets())
        {
            opt.PetBlackHoleSkips++;
            opt.invokePetBlackHoleOrig(origDetailed, detailedDrawType);
            return;
        }

        origHook(origDetailed, detailedDrawType);
    }

    private static void OnTerminusDisintegrationStatic(Action<float> orig, float interpolant)
    {
        try { orig(interpolant); }
        catch (KeyNotFoundException ex) { LogTerminusOnce(ex.Message); }
    }

    private static void OnTerminusDisintegrationInst<TSelf>(Action<TSelf, float> orig, TSelf self, float interpolant)
        where TSelf : class
    {
        try { orig(self, interpolant); }
        catch (KeyNotFoundException ex) { LogTerminusOnce(ex.Message); }
    }

    private static void OnTerminusStairStatic(Action orig)
    {
        try { orig(); }
        catch (KeyNotFoundException ex) { LogTerminusOnce(ex.Message); }
    }

    private static void OnTerminusStairInst<TSelf>(Action<TSelf> orig, TSelf self)
        where TSelf : class
    {
        try { orig(self); }
        catch (KeyNotFoundException ex) { LogTerminusOnce(ex.Message); }
    }

    private static void LogTerminusOnce(string msg)
    {
        WotgSafetyAndIdleOptimizer? opt = activeInstance;
        if (opt is null)
            return;
        opt.TerminusCatches++;
        if (!opt.loggedTerminusGuard)
        {
            opt.loggedTerminusGuard = true;
            Console.WriteLine($"[AIO:wotg] Terminus crash guard prevented KeyNotFoundException: {msg}");
        }
    }

    private static void OnModifyScreenPosition<TSelf>(Action<TSelf> orig, TSelf self)
        where TSelf : class
    {
        WotgSafetyAndIdleOptimizer? opt = activeInstance;
        if (opt is not null && !Main.gameMenu && opt.getShakesCount is not null && opt.getUniversalRumbleStrength is not null)
        {
            if (opt.getShakesCount() == 0 && opt.getUniversalRumbleStrength() <= 0.0001f)
            {
                opt.IdleSkips++;
                return;
            }
        }
        orig(self);
    }

    private static void OnBlockerUpdateUI<TSelf>(Action<TSelf, GameTime> orig, TSelf self, GameTime gameTime)
        where TSelf : class
    {
        WotgSafetyAndIdleOptimizer? opt = activeInstance;
        if (opt is not null && !Main.gameMenu && opt.getBlockerCount is not null && opt.getAnythingWasBlocked is not null)
        {
            if (opt.getBlockerCount() == 0 && !opt.getAnythingWasBlocked())
            {
                opt.IdleSkips++;
                return;
            }
        }
        orig(self, gameTime);
    }

    private bool HasActiveAvatarThorn()
    {
        uint tick = Main.GameUpdateCount;
        if (tick == avatarThornScanTick)
            return avatarThornFoundAny;

        avatarThornScanTick = tick;
        bool found = false;
        int targetType = avatarThornProjType;
        Projectile[]? projs = Main.projectile;
        if (targetType >= 0 && projs is not null)
        {
            int lim = Math.Min(Main.maxProjectiles, projs.Length);
            for (int i = 0; i < lim; i++)
            {
                Projectile? p = projs[i];
                if (p is not null && p.active && p.type == targetType)
                {
                    found = true;
                    break;
                }
            }
        }

        avatarThornFoundAny = found;
        return found;
    }

    private static void OnAvatarThornPrepareTarget<TSelf>(Action<TSelf> orig, TSelf self)
        where TSelf : class
    {
        WotgSafetyAndIdleOptimizer? opt = activeInstance;
        if (opt is not null && !opt.avatarThornFaulted && !Main.gameMenu &&
            opt.avatarThornProjType >= 0 && opt.setAvatarThornsRendered is not null)
        {
            try
            {
                if (!opt.HasActiveAvatarThorn())
                {
                    opt.setAvatarThornsRendered(false);
                    opt.AvatarThornSkips++;
                    return;
                }
            }
            catch
            {
                opt.avatarThornFaulted = true;
            }
        }
        orig(self);
    }

    internal void Dispose()
    {
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        for (int i = hooks.Count - 1; i >= 0; i--)
        {
            try { hooks[i].Dispose(); } catch { }
        }
        hooks.Clear();

        getShakesCount = null;
        getUniversalRumbleStrength = null;
        getBlockerCount = null;
        getAnythingWasBlocked = null;
        getGenesisPointsCount = null;
        getTilesUninteractable = null;
        genesisGrassTileType = -1;
        genesisGrassScanTick = 0;
        genesisGrassOnScreen = false;
        getPetBlackHoleAnyTargets = null;
        invokePetBlackHoleOrig = null;
        avatarThornProjType = -1;
        setAvatarThornsRendered = null;
        avatarThornScanTick = uint.MaxValue;
        avatarThornFoundAny = false;
        avatarThornFaulted = false;
        TerminusGuardActive = false;
        GenesisGrassIdleActive = false;
        PetBlackHoleIdleActive = false;
        AvatarThornIdleActive = false;
        ScreenShakeIdleActive = false;
        BlockerIdleActive = false;
    }
}
