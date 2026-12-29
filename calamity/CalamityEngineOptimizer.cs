#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Content;
using Terraria;
using Terraria.ModLoader;

using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Calamity;

/// <summary>
/// Collab Features #1 (DoG Zero-LINQ) and #4 (Calamity Engine Hot-Path) adapted from UltraOptimizer
/// (KinglessCrown) into pure-reflection, closed static generic delegates with zero compile-time
/// MonoMod dependency and zero overlap with MobilePerfSuite:
/// - DoGVisualsManager.ShouldDrawToForegroundTarget: replaces per-frame MetaballManager LINQ .Any()
///   with a cached O(1) DoGDistortionMetaball.AnythingToDraw lookup (dogZeroLinq).
/// - PixelationManager: skips idle RT binds, clears, LINQ queries, and empty full-screen blits across
///   all 9 GeneralDrawLayers whenever a layer has 0 pixelated drawers queued.
/// - ModLavaStyleSystem.UpdateRT: caches the 4 custom lava RenderTarget2Ds when LavaAlpha[] is static
///   (with Android Main.hasFocus resume guard, 90-tick self-heal, and 30-tick texture check).
/// - RendererManager and DyeableShadersRenderer: skips idle dyeable RT clears and replaces 9x/frame
///   LINQ scans with a zero-alloc loop.
/// - SunkenSeaBurrowsBG.DrawToTarget and On_Main_DrawBackgroundBlackFill: skips full-screen distortion
///   RT passes outside Sunken Sea sub-biomes.
/// - DeathAshParticle.DrawAll and UpdateAll: O(1) idle skip when Ashes and PendingNPCsToDraw are empty.
/// - RopeManagerSystem.PostUpdateWorld: scans 32 ulong ActivityBitChunks first and skips all 2,048
///   iterations when 0 ropes are active.
/// - CalamityUtils.ClosestNPCAt (DistanceSquared plus raycast-after-distance), CountProjectiles,
///   CountHookProj, SulphuricWaterSafeZoneSystem.PreUpdateEntities, and ResetTownNPCNameBools.
/// - CalamityDrawParameterNPC.ShouldDrawMiracleBlight: zero-alloc early-out before List allocation
///   plus worm body/tail RT skip during boss/WARM/HOT.
/// - HolyBurnOrbDrawer / HolyBurnOrb / HolyLight: off-screen FBO skip and swarm trail thinning.
/// Automatically yields completely when UltraOptimizer is loaded alongside.
/// </summary>
internal sealed class CalamityEngineOptimizer
{
    private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceDecl = InstanceAny | BindingFlags.DeclaredOnly;

    private static CalamityEngineOptimizer? activeInstance;

    private readonly List<IDisposable> hooks = new();
    private volatile bool active;
    private bool yieldedToUO;
    private bool isDynamicResScale;

    // Live state synced from main thread
    private int liveThermalState = AioThermalGovernor.StateCool;
    private bool liveBossActive;
    private bool liveUltraPreset;
    private bool liveQualityPreset;
    private string liveAfterimageMode = "adaptive";
    private AioCompanion? liveCompanion;

    // Feature status flags for boot diagnostics
    internal int PixelationHooks { get; private set; }
    internal bool LavaRtCacheOk { get; private set; }
    internal int RendererHooks { get; private set; }
    internal int SunkenSeaHooks { get; private set; }
    internal int DeathAshHooks { get; private set; }
    internal bool RopeSkipOk { get; private set; }
    internal bool DogZeroLinqOk { get; private set; }
    internal int MathCalcHooks { get; private set; }
    internal bool MiracleBlightOk { get; private set; }
    internal int HolyOrbHooks { get; private set; }
    internal int SeaPrismHooks { get; private set; }
    internal bool YieldedToUO => yieldedToUO;
    internal int HookCount => hooks.Count;

    // Counters
    internal int DogZeroLinqCalls { get; private set; }
    internal int LavaRtSkips { get; private set; }
    internal int SunkenRtSkips { get; private set; }
    internal int RopeIdleSkips { get; private set; }
    internal int DeathAshSkips { get; private set; }
    internal int MiracleBlightSkips { get; private set; }
    internal int SeaPrismSkips { get; private set; }

    // 1. PixelationManager bridge callbacks
    private Action? clearPixelationBridge;
    private Action? resetPixelationBridge;

    // 2. ModLavaStyleSystem.UpdateRT dirty-check cache
    private Func<float[]?>? getLavaAlpha;
    private Func<RenderTarget2D?>? getLavaRT;
    private Func<RenderTarget2D?>? getLavaBlockRT;
    private Func<RenderTarget2D?>? getLavaSlopeRT;
    private Func<RenderTarget2D?>? getLavaWaterfallRT;
    private Func<Array?>? getLavaTextures;
    private Func<Array?>? getLavaBlockTextures;
    private Func<Array?>? getLavaSlopeTextures;
    private Func<Array?>? getLavaWaterfallTextures;
    private float[] lastLavaAlpha = Array.Empty<float>();
    private bool lavaRtClean;
    private int lastLavaScreenW;
    private int lastLavaScreenH;
    private bool lastLavaHasFocus = true;
    private uint lastLavaRefreshTick;
    private uint lastLavaTexCheckTick;
    private Texture2D? lastLavaBaseTex0;
    private bool lavaFaulted;

    // 3. RendererManager + DyeableShadersRenderer
    private Func<int>? getDyeableCount;
    private Action? clearRendererBridge;

    // 4. SunkenSeaBurrowsBG
    private ModBiome? shoresBiome;
    private ModBiome? burrowsBiome;
    private Func<float>? getSunkenTransparency;
    private Func<bool>? getSunkenDistortion;
    private Func<RenderTarget2D?>? getSunkenWaterRT;
    private Action<object, Main>? invokeBlackFillOrig;
    private bool sunkenWaterRtDirty = true;
    private int lastSunkenScreenW;
    private int lastSunkenScreenH;
    private bool sunkenFaulted;

    // 5. DeathAshParticle
    private Func<int>? getDeathAshCount;
    private Func<int>? getPendingAshNpcCount;

    // 6. RopeManagerSystem
    private Func<object, ulong[]?>? getRopeChunks;
    private bool ropeFaulted;

    // 7. DoGVisualsManager zero-LINQ
    private Func<IList?>? getMetaballsList;
    private Type? dogDistortionMbType;
    private Func<object, bool>? getMetaballAnythingToDraw;
    private object? cachedDogMb;
    private bool dogMbFaulted;

    // 8. MathCalc helpers
    private Func<int>? getSafeZoneTileCount;
    private Func<bool>? getAnyPetNameFlag;

    // 9. MiracleBlight zero-alloc
    private Func<NPC, bool>? hasMiracleBlight;
    private Action? clearMiracleBlightChecker;
    private HashSet<int>? miracleBlightExcludedSet;

    // 10. HolyBurnOrb
    private Func<object, List<Projectile>?>? getHolyBurnOrbs;
    private Func<object, List<Projectile>?>? getHolyLights;
    private int lastHolyOrbSwarmCount;

    // 11. SeaPrismShaderDrawing viewport-cached idle skip (UO v5.1.1.0)
    private int seaPrismTileType = -1;
    private int seaPrismCrystalType = -1;
    private int medSeaPrismCrystalType = -1;
    private int seaPrismWallType = -1;
    private int unsafeSeaPrismWallType = -1;
    private uint seaPrismCacheTick;
    private int seaPrismCacheX0;
    private int seaPrismCacheY0;
    private int seaPrismCacheX1;
    private int seaPrismCacheY1;
    private bool seaPrismHasSolid;
    private bool seaPrismHasNonSolid;
    private bool seaPrismHasWall;

    internal void Bind(Assembly? calAsm, CalamityModuleConfig cfg, AioCompanion companion)
    {
        if (calAsm is null)
            return;

        liveCompanion = companion;
        isDynamicResScale = companion.IsDynamicResScaleEnabled;
        liveUltraPreset = cfg.IsUltra;
        liveQualityPreset = cfg.IsQuality;
        liveAfterimageMode = cfg.AfterimageMode;
        yieldedToUO = companion.YieldOverlappingToUO;
        activeInstance = this;

        if (yieldedToUO)
        {
            active = false;
            return;
        }

        if (cfg.DogZeroLinq)
            DogZeroLinqOk = SetupDoGForegroundZeroLinq(calAsm);

        if (cfg.CalamityEngineOpt)
        {
            PixelationHooks = SetupPixelationOptimization(calAsm);
            LavaRtCacheOk = SetupLavaRtCache(calAsm);
            RendererHooks = SetupRendererOptimization(calAsm);
            SunkenSeaHooks = SetupSunkenSeaRtSkip(calAsm);
            SeaPrismHooks = SetupSeaPrismIdleSkip(calAsm);
            DeathAshHooks = SetupDeathAshIdleSkip(calAsm);
            RopeSkipOk = SetupRopeManagerIdleSkip(calAsm);
            MathCalcHooks = SetupCalamityCalculationOptimizations(calAsm);
            MiracleBlightOk = SetupMiracleBlightZeroAlloc(calAsm);
            HolyOrbHooks = SetupHolyBurnOrbOptimization(calAsm);
        }

        active = true;
    }

    internal void SyncState(int thermalState, bool bossActive)
    {
        liveThermalState = thermalState;
        liveBossActive = bossActive;
    }

    internal string BuildBootSummary()
    {
        if (yieldedToUO)
            return "engineOpt=yielded(UO)";

        return $"dogZeroLinq={DogZeroLinqOk}, pix={PixelationHooks}, lavaRT={LavaRtCacheOk}, rend={RendererHooks}, " +
               $"sunkenRT={SunkenSeaHooks}, seaPrism={SeaPrismHooks}, ash={DeathAshHooks}, rope={RopeSkipOk}, math={MathCalcHooks}, " +
               $"mBlight={MiracleBlightOk}, holyOrbs={HolyOrbHooks}";
    }

    // =========================================================================
    // 1. DoGVisualsManager.ShouldDrawToForegroundTarget Zero-LINQ O(1) Lookup
    // =========================================================================
    private bool SetupDoGForegroundZeroLinq(Assembly calAsm)
    {
        try
        {
            Type? dogVis = calAsm.GetType("CalamityMod.Systems.Graphic.DoGVisualsManager", throwOnError: false);
            Type? mbMgr = calAsm.GetType("CalamityMod.Graphics.Metaballs.MetaballManager", throwOnError: false);
            Type? mbBase = calAsm.GetType("CalamityMod.Graphics.Metaballs.Metaball", throwOnError: false);
            Type? dogMb = calAsm.GetType("CalamityMod.Graphics.Metaballs.DoGDistortionMetaball", throwOnError: false);
            if (dogVis is null || mbMgr is null || mbBase is null || dogMb is null)
                return false;

            PropertyInfo? fgProp = dogVis.GetProperty("ShouldDrawToForegroundTarget", StaticAny);
            MethodInfo? fgGetter = fgProp?.GetGetMethod(nonPublic: true);
            FieldInfo? mbListField = mbMgr.GetField("metaballs", StaticAny);
            PropertyInfo? anyToDrawProp = mbBase.GetProperty("AnythingToDraw", InstanceAny);

            if (fgGetter is null || fgGetter.ReturnType != typeof(bool) || mbListField is null || anyToDrawProp is null)
                return false;

            getMetaballsList = Expression.Lambda<Func<IList?>>(
                Expression.TypeAs(Expression.Field(null, mbListField), typeof(IList))).Compile();

            ParameterExpression mbParam = Expression.Parameter(typeof(object), "m");
            getMetaballAnythingToDraw = Expression.Lambda<Func<object, bool>>(
                Expression.Property(Expression.Convert(mbParam, mbBase), anyToDrawProp), mbParam).Compile();

            dogDistortionMbType = dogMb;
            cachedDogMb = null;
            dogMbFaulted = false;

            hooks.Add(RuntimeHookHelper.Create(fgGetter, (Func<Func<bool>, bool>)OnDoGShouldDrawForeground));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] DoGVisualsManager zero-LINQ skipped: {ex.Message}");
            return false;
        }
    }

    private static bool OnDoGShouldDrawForeground(Func<bool> orig)
    {
        CalamityEngineOptimizer? opt = activeInstance;
        if (opt is null || !opt.active || opt.dogMbFaulted ||
            opt.getMetaballsList is null || opt.getMetaballAnythingToDraw is null || opt.dogDistortionMbType is null)
        {
            return orig();
        }

        try
        {
            opt.DogZeroLinqCalls++;
            object? mb = opt.cachedDogMb;
            if (mb is null)
            {
                IList? list = opt.getMetaballsList();
                if (list is null)
                    return false;

                for (int i = 0; i < list.Count; i++)
                {
                    object? item = list[i];
                    if (item is not null && opt.dogDistortionMbType.IsInstanceOfType(item))
                    {
                        mb = item;
                        opt.cachedDogMb = item;
                        break;
                    }
                }
                if (mb is null)
                    return false;
            }

            return opt.getMetaballAnythingToDraw(mb);
        }
        catch (Exception ex)
        {
            opt.dogMbFaulted = true;
            Console.WriteLine($"[D8300-AIO:calamity] DoGVisualsManager zero-LINQ faulted: {ex.Message}");
            return orig();
        }
    }

    // =========================================================================
    // 2. PixelationManager Idle RT and Empty Blit Skip
    // =========================================================================
    private int SetupPixelationOptimization(Assembly calAsm)
    {
        try
        {
            Type? pmType = calAsm.GetType("CalamityMod.Systems.Graphic.PixelationSystem.PixelationManager", throwOnError: false);
            Type? drawerType = calAsm.GetType("CalamityMod.Systems.Graphic.PixelationSystem.PixelatedDrawer", throwOnError: false);
            Type? leaseType = calAsm.GetType("CalamityMod.Utilities.Daybreak.Buffers.RenderTargetLease", throwOnError: false);
            Type? layerEnum = calAsm.GetType("CalamityMod.Enums.GeneralDrawLayer", throwOnError: false);
            if (pmType is null || drawerType is null || leaseType is null || layerEnum is null || !layerEnum.IsEnum)
                return 0;

            MethodInfo? prepareTargets = pmType.GetMethod("PrepareTargets", StaticAny, null, Type.EmptyTypes, null);
            Type targetDictType = typeof(Dictionary<,>).MakeGenericType(typeof(BlendState), leaseType);
            Type drawerListType = typeof(List<>).MakeGenericType(drawerType);
            MethodInfo? drawColls = pmType.GetMethod(
                "DrawCollectionsToTarget",
                StaticAny,
                null,
                new[] { targetDictType, typeof(Matrix), drawerListType },
                null);
            MethodInfo? drawTargets = pmType.GetMethod("DrawPixelatedTargets", StaticAny, null, new[] { layerEnum }, null);

            if (prepareTargets is null || drawColls is null || drawTargets is null)
                return 0;

            Type bridgeType = typeof(CollabPixelationBridge<,,>).MakeGenericType(drawerType, leaseType, layerEnum);
            MethodInfo? initM = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
            MethodInfo? resetM = bridgeType.GetMethod("Reset", BindingFlags.Static | BindingFlags.Public);
            MethodInfo? clearM = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
            MethodInfo? onPrep = bridgeType.GetMethod("OnPrepareTargets", BindingFlags.Static | BindingFlags.Public);
            MethodInfo? onDrawColls = bridgeType.GetMethod("OnDrawCollectionsToTarget", BindingFlags.Static | BindingFlags.Public);
            MethodInfo? onDrawTargets = bridgeType.GetMethod("OnDrawPixelatedTargets", BindingFlags.Static | BindingFlags.Public);

            if (initM is null || onPrep is null || onDrawColls is null || onDrawTargets is null)
                return 0;

            if (!(bool)(initM.Invoke(null, new object[] { pmType }) ?? false))
                return 0;

            if (resetM is not null)
                resetPixelationBridge = (Action)Delegate.CreateDelegate(typeof(Action), resetM);
            if (clearM is not null)
                clearPixelationBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearM);

            hooks.Add(RuntimeHookHelper.Create(prepareTargets, Delegate.CreateDelegate(typeof(Action<Action>), onPrep)));

            Type origColls = typeof(Action<,,>).MakeGenericType(targetDictType, typeof(Matrix), drawerListType);
            Type hookColls = typeof(Action<,,,>).MakeGenericType(origColls, targetDictType, typeof(Matrix), drawerListType);
            hooks.Add(RuntimeHookHelper.Create(drawColls, Delegate.CreateDelegate(hookColls, onDrawColls)));

            Type origTargets = typeof(Action<>).MakeGenericType(layerEnum);
            Type hookTargets = typeof(Action<,>).MakeGenericType(origTargets, layerEnum);
            hooks.Add(RuntimeHookHelper.Create(drawTargets, Delegate.CreateDelegate(hookTargets, onDrawTargets)));

            return 3;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] PixelationManager skipped: {ex.Message}");
            try { clearPixelationBridge?.Invoke(); } catch { }
            clearPixelationBridge = null;
            resetPixelationBridge = null;
            return 0;
        }
    }

    // =========================================================================
    // 3. ModLavaStyleSystem.UpdateRT Dirty-Checked 4-RT Cache
    // =========================================================================
    private bool SetupLavaRtCache(Assembly calAsm)
    {
        try
        {
            Type? lavaType = calAsm.GetType("CalamityMod.Systems.Graphic.LiquidSystem.ModLavaStyleSystem", throwOnError: false);
            if (lavaType is null)
                return false;

            MethodInfo? updateRt = lavaType.GetMethod("UpdateRT", StaticAny, null, new[] { typeof(GameTime) }, null);
            FieldInfo? alphaField = lavaType.GetField("LavaAlpha", StaticAny);
            PropertyInfo? rt1 = lavaType.GetProperty("LavaRT", StaticAny);
            PropertyInfo? rt2 = lavaType.GetProperty("LavaBlockRT", StaticAny);
            PropertyInfo? rt3 = lavaType.GetProperty("LavaSlopeRT", StaticAny);
            PropertyInfo? rt4 = lavaType.GetProperty("LavaWaterfallRT", StaticAny);
            FieldInfo? tex1 = lavaType.GetField("Textures", StaticAny);
            FieldInfo? tex2 = lavaType.GetField("BlockTextures", StaticAny);
            FieldInfo? tex3 = lavaType.GetField("SlopeTextures", StaticAny);
            FieldInfo? tex4 = lavaType.GetField("WaterfallTextures", StaticAny);

            if (updateRt is null || updateRt.ReturnType != typeof(void) ||
                alphaField is null || alphaField.FieldType != typeof(float[]) ||
                rt1 is null || rt2 is null || rt3 is null || rt4 is null ||
                tex1 is null || tex2 is null || tex3 is null || tex4 is null)
            {
                return false;
            }

            getLavaAlpha = CompileStaticFieldGetter<float[]?>(alphaField);
            getLavaRT = CompileStaticPropGetter<RenderTarget2D?>(rt1);
            getLavaBlockRT = CompileStaticPropGetter<RenderTarget2D?>(rt2);
            getLavaSlopeRT = CompileStaticPropGetter<RenderTarget2D?>(rt3);
            getLavaWaterfallRT = CompileStaticPropGetter<RenderTarget2D?>(rt4);
            getLavaTextures = CompileStaticArrayGetter(tex1);
            getLavaBlockTextures = CompileStaticArrayGetter(tex2);
            getLavaSlopeTextures = CompileStaticArrayGetter(tex3);
            getLavaWaterfallTextures = CompileStaticArrayGetter(tex4);

            lavaRtClean = false;
            lastLavaAlpha = Array.Empty<float>();
            lavaFaulted = false;

            hooks.Add(RuntimeHookHelper.Create(updateRt, (Action<Action<GameTime>, GameTime>)OnModLavaUpdateRT));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] ModLavaStyleSystem skipped: {ex.Message}");
            return false;
        }
    }

    private static bool IsRtValid(RenderTarget2D? rt) => rt is not null && !rt.IsDisposed && !rt.IsContentLost;

    private bool AreActiveLavaAssetsLoaded(float[] alphas)
    {
        Array? t1 = getLavaTextures?.Invoke();
        Array? t2 = getLavaBlockTextures?.Invoke();
        Array? t3 = getLavaSlopeTextures?.Invoke();
        Array? t4 = getLavaWaterfallTextures?.Invoke();
        if (t1 is null || t2 is null || t3 is null || t4 is null)
            return false;

        int len = alphas.Length;
        if (t1.Length < len || t2.Length < len || t3.Length < len || t4.Length < len)
            return false;

        for (int i = 0; i < len; i++)
        {
            if (alphas[i] <= 0f)
                continue;

            if (t1.GetValue(i) is not IAsset a1 || !a1.IsLoaded ||
                t2.GetValue(i) is not IAsset a2 || !a2.IsLoaded ||
                t3.GetValue(i) is not IAsset a3 || !a3.IsLoaded ||
                t4.GetValue(i) is not IAsset a4 || !a4.IsLoaded)
            {
                return false;
            }
        }
        return true;
    }

    private Texture2D? GetLavaBaseTex0()
    {
        Array? t1 = getLavaTextures?.Invoke();
        if (t1 is null || t1.Length == 0)
            return null;

        if (t1 is Asset<Texture2D>[] typed)
        {
            Asset<Texture2D>? a = typed[0];
            return a is not null && a.IsLoaded ? a.Value : null;
        }

        if (t1.GetValue(0) is Asset<Texture2D> asset && asset.IsLoaded)
            return asset.Value;
        return null;
    }

    private static void OnModLavaUpdateRT(Action<GameTime> orig, GameTime time)
    {
        CalamityEngineOptimizer? opt = activeInstance;
        if (opt is null || !opt.active || opt.lavaFaulted || Main.gameMenu)
        {
            if (opt is not null)
                opt.lavaRtClean = false;
            orig(time);
            return;
        }

        bool hasFocus = Main.hasFocus;
        float[]? alphas = null;
        int sw = Main.screenWidth;
        int sh = Main.screenHeight;
        uint tick = Main.GameUpdateCount;
        bool shouldSkip = false;

        try
        {
            if (!hasFocus || !opt.lastLavaHasFocus)
                opt.lavaRtClean = false;
            opt.lastLavaHasFocus = hasFocus;

            alphas = opt.getLavaAlpha?.Invoke();
            if (alphas is not null)
            {
                bool periodicRefresh = unchecked(tick - opt.lastLavaRefreshTick) >= 90u;
                bool texSwapped = false;
                if (!periodicRefresh && (!opt.lavaRtClean || opt.lastLavaBaseTex0 is null || unchecked(tick - opt.lastLavaTexCheckTick) >= 30u))
                {
                    opt.lastLavaTexCheckTick = tick;
                    Texture2D? baseTex0 = opt.GetLavaBaseTex0();
                    texSwapped = baseTex0 is null || !ReferenceEquals(baseTex0, opt.lastLavaBaseTex0);
                }

                bool rtsReady = IsRtValid(opt.getLavaRT?.Invoke()) &&
                    IsRtValid(opt.getLavaBlockRT?.Invoke()) &&
                    IsRtValid(opt.getLavaSlopeRT?.Invoke()) &&
                    IsRtValid(opt.getLavaWaterfallRT?.Invoke());

                bool screenStable = opt.isDynamicResScale || (sw == opt.lastLavaScreenW && sh == opt.lastLavaScreenH);
                if (opt.lavaRtClean && !periodicRefresh && !texSwapped && rtsReady &&
                    screenStable && alphas.Length == opt.lastLavaAlpha.Length)
                {
                    bool same = true;
                    for (int i = 0; i < alphas.Length; i++)
                    {
                        if (alphas[i] != opt.lastLavaAlpha[i])
                        {
                            same = false;
                            break;
                        }
                    }
                    if (same)
                        shouldSkip = true;
                }
            }
        }
        catch (Exception ex)
        {
            opt.lavaFaulted = true;
            opt.lavaRtClean = false;
            Console.WriteLine($"[D8300-AIO:calamity] ModLavaStyleSystem faulted: {ex.Message}");
        }

        if (shouldSkip)
        {
            opt.LavaRtSkips++;
            return;
        }

        orig(time);

        if (opt.lavaFaulted || alphas is null)
            return;

        try
        {
            if (opt.lastLavaAlpha.Length != alphas.Length)
                opt.lastLavaAlpha = new float[alphas.Length];
            Array.Copy(alphas, opt.lastLavaAlpha, alphas.Length);
            opt.lastLavaScreenW = sw;
            opt.lastLavaScreenH = sh;
            opt.lastLavaRefreshTick = tick;
            opt.lastLavaBaseTex0 = opt.GetLavaBaseTex0();

            opt.lavaRtClean = hasFocus &&
                opt.lastLavaBaseTex0 is not null &&
                IsRtValid(opt.getLavaRT?.Invoke()) &&
                IsRtValid(opt.getLavaBlockRT?.Invoke()) &&
                IsRtValid(opt.getLavaSlopeRT?.Invoke()) &&
                IsRtValid(opt.getLavaWaterfallRT?.Invoke()) &&
                opt.AreActiveLavaAssetsLoaded(alphas);
        }
        catch (Exception ex)
        {
            opt.lavaFaulted = true;
            opt.lavaRtClean = false;
            Console.WriteLine($"[D8300-AIO:calamity] ModLavaStyleSystem post-update faulted: {ex.Message}");
        }
    }

    // =========================================================================
    // 4. RendererManager Zero-LINQ Dispatch and DyeableShadersRenderer Idle Skip
    // =========================================================================
    private int SetupRendererOptimization(Assembly calAsm)
    {
        int hooked = 0;

        try
        {
            Type? dyeType = calAsm.GetType("CalamityMod.Graphics.Renderers.CalamityRenderers.DyeableShadersRenderer", throwOnError: false);
            FieldInfo? listField = dyeType?.GetField("RenderersToDrawThisFrame", StaticAny);
            PropertyInfo? shouldDrawProp = dyeType?.GetProperty("ShouldDraw", InstanceDecl);
            MethodInfo? shouldDrawGetter = shouldDrawProp?.GetGetMethod(nonPublic: true);

            if (dyeType is not null && listField is not null && shouldDrawGetter is not null && shouldDrawGetter.ReturnType == typeof(bool))
            {
                getDyeableCount = CompileStaticCollectionCountGetter(listField);
                if (getDyeableCount is not null)
                {
                    MethodInfo closed = typeof(CalamityEngineOptimizer)
                        .GetMethod(nameof(OnDyeableShouldDraw), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(dyeType);
                    Type origType = typeof(Func<,>).MakeGenericType(dyeType, typeof(bool));
                    Type hookType = typeof(Func<,,>).MakeGenericType(origType, dyeType, typeof(bool));
                    hooks.Add(RuntimeHookHelper.Create(shouldDrawGetter, Delegate.CreateDelegate(hookType, closed)));
                    hooked++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] DyeableShadersRenderer skipped: {ex.Message}");
        }

        try
        {
            Type? rmType = calAsm.GetType("CalamityMod.Graphics.Renderers.RendererManager", throwOnError: false);
            Type? baseRendererType = calAsm.GetType("CalamityMod.Graphics.Renderers.BaseRenderer", throwOnError: false);
            Type? layerEnum = calAsm.GetType("CalamityMod.Enums.GeneralDrawLayer", throwOnError: false);
            if (rmType is not null && baseRendererType is not null && layerEnum is not null && layerEnum.IsEnum)
            {
                PropertyInfo? renderersProp = rmType.GetProperty("Renderers", StaticAny);
                MethodInfo? drawAtLayer = rmType.GetMethod("DrawRendererAtLayer", StaticAny, null, new[] { layerEnum }, null);
                if (renderersProp is not null && drawAtLayer is not null && drawAtLayer.ReturnType == typeof(void))
                {
                    Type bridgeType = typeof(CollabRendererLayerBridge<,>).MakeGenericType(baseRendererType, layerEnum);
                    MethodInfo? initM = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                    MethodInfo? clearM = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                    MethodInfo? onDraw = bridgeType.GetMethod("OnDrawRendererAtLayer", BindingFlags.Static | BindingFlags.Public);

                    if (initM is not null && onDraw is not null && (bool)(initM.Invoke(null, new object[] { renderersProp }) ?? false))
                    {
                        Type origType = typeof(Action<>).MakeGenericType(layerEnum);
                        Type hookType = typeof(Action<,>).MakeGenericType(origType, layerEnum);
                        hooks.Add(RuntimeHookHelper.Create(drawAtLayer, Delegate.CreateDelegate(hookType, onDraw)));
                        if (clearM is not null)
                            clearRendererBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearM);
                        hooked++;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] RendererManager skipped: {ex.Message}");
        }

        return hooked;
    }

    private static bool OnDyeableShouldDraw<TDye>(Func<TDye, bool> orig, TDye self) where TDye : class
    {
        CalamityEngineOptimizer? opt = activeInstance;
        if (opt is null || !opt.active || opt.getDyeableCount is null)
            return orig(self);

        return opt.getDyeableCount() > 0;
    }

    // =========================================================================
    // 5. SunkenSeaBurrowsBG.DrawToTarget Idle Full-Screen RT Skip
    // =========================================================================
    private int SetupSunkenSeaRtSkip(Assembly calAsm)
    {
        int hooked = 0;
        try
        {
            Type? bgType = calAsm.GetType("CalamityMod.Backgrounds.SunkenSeaBurrowsBG", throwOnError: false);
            if (bgType is null)
                return 0;

            MethodInfo? drawToTarget = bgType.GetMethod("DrawToTarget", InstanceDecl, null, Type.EmptyTypes, null);
            FieldInfo? transField = bgType.GetField("Transparency", StaticAny);
            if (drawToTarget is null || drawToTarget.ReturnType != typeof(void) ||
                transField is null || transField.FieldType != typeof(float))
            {
                return 0;
            }

            try
            {
                ModContent.TryFind<ModBiome>("CalamityMod/TimelessShoresBiome", out shoresBiome);
                ModContent.TryFind<ModBiome>("CalamityMod/GleamingBurrowsBiome", out burrowsBiome);
            }
            catch
            {
                shoresBiome = null;
                burrowsBiome = null;
            }

            if (shoresBiome is null && burrowsBiome is null)
                return 0;

            Type? cfgType = calAsm.GetType("CalamityMod.CalamityClientConfig", throwOnError: false);
            FieldInfo? instField = cfgType?.GetField("Instance", StaticAny);
            PropertyInfo? instProp = cfgType?.GetProperty("Instance", StaticAny);
            PropertyInfo? distProp = cfgType?.GetProperty("SunkenSeaBackgroundDistortion", InstanceAny);
            if (cfgType is null || distProp is null || distProp.PropertyType != typeof(bool) ||
                (instField is null && instProp is null))
            {
                return 0;
            }

            Expression instExpr = instField is not null
                ? (Expression)Expression.Field(null, instField)
                : Expression.Property(null, instProp!);
            getSunkenDistortion = Expression.Lambda<Func<bool>>(
                Expression.Condition(
                    Expression.Equal(instExpr, Expression.Constant(null, cfgType)),
                    Expression.Constant(false),
                    Expression.Property(instExpr, distProp))).Compile();

            FieldInfo? leaseField = bgType.GetField("WaterDistortionTarget", StaticAny);
            if (leaseField is not null)
            {
                PropertyInfo? targetProp = leaseField.FieldType.GetProperty("Target", BindingFlags.Instance | BindingFlags.Public);
                if (targetProp is not null && targetProp.PropertyType == typeof(RenderTarget2D))
                {
                    Expression leaseExpr = Expression.Field(null, leaseField);
                    getSunkenWaterRT = Expression.Lambda<Func<RenderTarget2D?>>(
                        Expression.Condition(
                            Expression.Equal(leaseExpr, Expression.Constant(null, leaseField.FieldType)),
                            Expression.Constant(null, typeof(RenderTarget2D)),
                            Expression.Property(leaseExpr, targetProp))).Compile();
                }
            }

            getSunkenTransparency = CompileStaticFieldGetter<float>(transField);
            sunkenWaterRtDirty = true;
            sunkenFaulted = false;

            MethodInfo closedDraw = typeof(CalamityEngineOptimizer)
                .GetMethod(nameof(OnSunkenDrawToTarget), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(bgType);
            Type origDrawType = typeof(Action<>).MakeGenericType(bgType);
            Type hookDrawType = typeof(Action<,>).MakeGenericType(origDrawType, bgType);
            hooks.Add(RuntimeHookHelper.Create(drawToTarget, Delegate.CreateDelegate(hookDrawType, closedDraw)));
            hooked++;

            // Also guard On_Main_DrawBackgroundBlackFill via exact reflected delegate parameter type
            MethodInfo[] bgMethods = bgType.GetMethods(InstanceDecl);
            for (int i = 0; i < bgMethods.Length; i++)
            {
                MethodInfo m = bgMethods[i];
                if (m.Name != "On_Main_DrawBackgroundBlackFill" || m.ReturnType != typeof(void))
                    continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 2 && typeof(Delegate).IsAssignableFrom(ps[0].ParameterType) && ps[1].ParameterType == typeof(Main))
                {
                    Type origDelType = ps[0].ParameterType;
                    ParameterExpression dParam = Expression.Parameter(typeof(object), "d");
                    ParameterExpression mainParam = Expression.Parameter(typeof(Main), "m");
                    invokeBlackFillOrig = Expression.Lambda<Action<object, Main>>(
                        Expression.Invoke(Expression.Convert(dParam, origDelType), mainParam),
                        dParam, mainParam).Compile();

                    MethodInfo closedBf = typeof(CalamityEngineOptimizer)
                        .GetMethod(nameof(OnSunkenDrawBackgroundBlackFill), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(bgType, origDelType);
                    Type origBfType = typeof(Action<,,>).MakeGenericType(bgType, origDelType, typeof(Main));
                    Type hookBfType = typeof(Action<,,,>).MakeGenericType(origBfType, bgType, origDelType, typeof(Main));
                    hooks.Add(RuntimeHookHelper.Create(m, Delegate.CreateDelegate(hookBfType, closedBf)));
                    hooked++;
                    break;
                }
            }

            return hooked;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] SunkenSeaBurrowsBG skipped: {ex.Message}");
            return hooked;
        }
    }

    private bool IsLocalPlayerInSunkenSubBiome()
    {
        Player? player = Main.LocalPlayer;
        if (player is null)
            return false;
        return (shoresBiome is not null && player.InModBiome(shoresBiome)) ||
               (burrowsBiome is not null && player.InModBiome(burrowsBiome));
    }

    private static void OnSunkenDrawBackgroundBlackFill<TBg, TOrig>(
        Action<TBg, TOrig, Main> origHook,
        TBg self,
        TOrig innerOrig,
        Main mainSelf)
        where TBg : class
        where TOrig : Delegate
    {
        CalamityEngineOptimizer? opt = activeInstance;
        bool skipHook = false;
        if (opt is not null && opt.active && !opt.sunkenFaulted && !Main.gameMenu && opt.invokeBlackFillOrig is not null)
        {
            try
            {
                bool inSunken = opt.IsLocalPlayerInSunkenSubBiome();
                skipHook = !inSunken && (opt.getSunkenTransparency?.Invoke() ?? 0f) <= 0f;
            }
            catch (Exception ex)
            {
                opt.sunkenFaulted = true;
                Console.WriteLine($"[D8300-AIO:calamity] SunkenSeaBurrowsBG BlackFill faulted: {ex.Message}");
            }
        }

        if (skipHook && opt?.invokeBlackFillOrig is not null)
        {
            opt.SunkenRtSkips++;
            opt.invokeBlackFillOrig(innerOrig, mainSelf);
            return;
        }

        origHook(self, innerOrig, mainSelf);
    }

    private static void OnSunkenDrawToTarget<TBg>(Action<TBg> orig, TBg self) where TBg : class
    {
        CalamityEngineOptimizer? opt = activeInstance;
        if (opt is null || !opt.active || opt.sunkenFaulted)
        {
            orig(self);
            return;
        }

        if (Main.gameMenu)
        {
            opt.sunkenWaterRtDirty = true;
            return;
        }

        bool runOrig = false;
        bool inSunkenSub = false;
        try
        {
            int sw = Main.screenWidth;
            int sh = Main.screenHeight;
            if (sw != opt.lastSunkenScreenW || sh != opt.lastSunkenScreenH)
            {
                opt.lastSunkenScreenW = sw;
                opt.lastSunkenScreenH = sh;
                opt.sunkenWaterRtDirty = true;
            }

            bool distortionActive = Main.WaveQuality == 0 && (opt.getSunkenDistortion?.Invoke() ?? true);
            if (!distortionActive)
            {
                opt.sunkenWaterRtDirty = true;
                opt.SunkenRtSkips++;
                return;
            }

            RenderTarget2D? waterRt = opt.getSunkenWaterRT?.Invoke();
            if (waterRt is not null && (waterRt.IsDisposed || waterRt.IsContentLost))
                opt.sunkenWaterRtDirty = true;

            inSunkenSub = opt.IsLocalPlayerInSunkenSubBiome();
            if (inSunkenSub)
            {
                opt.sunkenWaterRtDirty = true;
                runOrig = true;
            }
            else
            {
                float trans = opt.getSunkenTransparency?.Invoke() ?? 0f;
                runOrig = opt.sunkenWaterRtDirty || trans > 0f;
            }
        }
        catch (Exception ex)
        {
            opt.sunkenFaulted = true;
            Console.WriteLine($"[D8300-AIO:calamity] SunkenSeaBurrowsBG faulted: {ex.Message}");
            runOrig = true;
        }

        if (!runOrig)
        {
            opt.SunkenRtSkips++;
            return;
        }

        orig(self);

        if (!inSunkenSub && !opt.sunkenFaulted)
        {
            try
            {
                RenderTarget2D? after = opt.getSunkenWaterRT?.Invoke();
                bool rtLost = after is not null && (after.IsDisposed || after.IsContentLost);
                opt.sunkenWaterRtDirty = (opt.getSunkenTransparency?.Invoke() ?? 0f) > 0f || rtLost;
            }
            catch
            {
                opt.sunkenFaulted = true;
            }
        }
    }

    // =========================================================================
    // 6. DeathAshParticle.DrawAll and UpdateAll Idle Skip
    // =========================================================================
    private int SetupDeathAshIdleSkip(Assembly calAsm)
    {
        int hooked = 0;
        try
        {
            Type? ashType = calAsm.GetType("CalamityMod.Particles.DeathAshParticle", throwOnError: false);
            if (ashType is null)
                return 0;

            FieldInfo? ashesField = ashType.GetField("Ashes", StaticAny);
            FieldInfo? pendingField = ashType.GetField("PendingNPCsToDraw", StaticAny);
            if (ashesField is null || pendingField is null)
                return 0;

            getDeathAshCount = CompileStaticCollectionCountGetter(ashesField);
            getPendingAshNpcCount = CompileStaticCollectionCountGetter(pendingField);
            if (getDeathAshCount is null || getPendingAshNpcCount is null)
                return 0;

            MethodInfo? drawAll = ashType.GetMethod("DrawAll", StaticAny, null, Type.EmptyTypes, null);
            if (drawAll is not null && drawAll.ReturnType == typeof(void))
            {
                hooks.Add(RuntimeHookHelper.Create(drawAll, (Action<Action>)OnDeathAshDrawAll));
                hooked++;
            }

            MethodInfo? updateAll = ashType.GetMethod("UpdateAll", StaticAny, null, Type.EmptyTypes, null);
            if (updateAll is not null && updateAll.ReturnType == typeof(void))
            {
                hooks.Add(RuntimeHookHelper.Create(updateAll, (Action<Action>)OnDeathAshUpdateAll));
                hooked++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] DeathAshParticle skipped: {ex.Message}");
        }

        return hooked;
    }

    private static void OnDeathAshDrawAll(Action orig)
    {
        CalamityEngineOptimizer? opt = activeInstance;
        if (opt is not null && opt.active &&
            opt.getDeathAshCount is not null && opt.getPendingAshNpcCount is not null &&
            opt.getDeathAshCount() == 0 && opt.getPendingAshNpcCount() == 0)
        {
            opt.DeathAshSkips++;
            return;
        }

        orig();
    }

    private static void OnDeathAshUpdateAll(Action orig)
    {
        CalamityEngineOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && opt.getDeathAshCount is not null && opt.getDeathAshCount() == 0)
        {
            opt.DeathAshSkips++;
            return;
        }

        orig();
    }

    // =========================================================================
    // 7. RopeManagerSystem.PostUpdateWorld 32-Word Empty Fast-Skip
    // =========================================================================
    private bool SetupRopeManagerIdleSkip(Assembly calAsm)
    {
        try
        {
            Type? ropeSys = calAsm.GetType("CalamityMod.Physics.RopeManagerSystem", throwOnError: false);
            if (ropeSys is null)
                return false;

            FieldInfo? chunksField = ropeSys.GetField("ActivityBitChunks", InstanceAny);
            MethodInfo? postUpd = ropeSys.GetMethod("PostUpdateWorld", InstanceDecl, null, Type.EmptyTypes, null);
            if (chunksField is null || chunksField.FieldType != typeof(ulong[]) || postUpd is null || postUpd.ReturnType != typeof(void))
                return false;

            ParameterExpression objParam = Expression.Parameter(typeof(object), "s");
            getRopeChunks = Expression.Lambda<Func<object, ulong[]?>>(
                Expression.Field(Expression.Convert(objParam, ropeSys), chunksField), objParam).Compile();

            ropeFaulted = false;
            MethodInfo closed = typeof(CalamityEngineOptimizer)
                .GetMethod(nameof(OnRopePostUpdateWorld), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(ropeSys);
            Type origType = typeof(Action<>).MakeGenericType(ropeSys);
            Type hookType = typeof(Action<,>).MakeGenericType(origType, ropeSys);
            hooks.Add(RuntimeHookHelper.Create(postUpd, Delegate.CreateDelegate(hookType, closed)));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] RopeManagerSystem skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnRopePostUpdateWorld<TRope>(Action<TRope> orig, TRope self) where TRope : class
    {
        CalamityEngineOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && !opt.ropeFaulted && opt.getRopeChunks is not null && self is not null)
        {
            try
            {
                ulong[]? chunks = opt.getRopeChunks(self);
                if (chunks is not null)
                {
                    ulong any = 0UL;
                    for (int i = 0; i < chunks.Length; i++)
                        any |= chunks[i];
                    if (any == 0UL)
                    {
                        opt.RopeIdleSkips++;
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                opt.ropeFaulted = true;
                Console.WriteLine($"[D8300-AIO:calamity] RopeManagerSystem faulted: {ex.Message}");
            }
        }

        orig(self!);
    }

    // =========================================================================
    // 8. Calamity Math and Per-Tick Calculation Hot-Paths
    // =========================================================================
    private int SetupCalamityCalculationOptimizations(Assembly calAsm)
    {
        int hooked = 0;

        try
        {
            Type? utilsType = calAsm.GetType("CalamityMod.CalamityUtils", throwOnError: false);
            if (utilsType is not null)
            {
                MethodInfo? closestNpc = utilsType.GetMethod(
                    "ClosestNPCAt", StaticAny, null,
                    new[] { typeof(Vector2), typeof(float), typeof(bool), typeof(bool) }, null);
                if (closestNpc is not null && closestNpc.ReturnType == typeof(NPC))
                {
                    hooks.Add(RuntimeHookHelper.Create(
                        closestNpc,
                        (Func<Func<Vector2, float, bool, bool, NPC?>, Vector2, float, bool, bool, NPC?>)OnClosestNpcAtFast));
                    hooked++;
                }

                MethodInfo? countProj = utilsType.GetMethod("CountProjectiles", StaticAny, null, new[] { typeof(int) }, null);
                if (countProj is not null && countProj.ReturnType == typeof(int))
                {
                    hooks.Add(RuntimeHookHelper.Create(countProj, (Func<Func<int, int>, int, int>)OnCountProjectilesFast));
                    hooked++;
                }

                MethodInfo? countHook = utilsType.GetMethod("CountHookProj", StaticAny, null, Type.EmptyTypes, null);
                if (countHook is not null && countHook.ReturnType == typeof(int))
                {
                    hooks.Add(RuntimeHookHelper.Create(countHook, (Func<Func<int>, int>)OnCountHookProjFast));
                    hooked++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] CalamityUtils math hooks skipped: {ex.Message}");
        }

        try
        {
            Type? safeZoneType = calAsm.GetType("CalamityMod.Systems.SulphuricWaterSafeZoneSystem", throwOnError: false);
            PropertyInfo? dictProp = safeZoneType?.GetProperty("NearbySafeTiles", StaticAny);
            MethodInfo? preUpd = safeZoneType?.GetMethod("PreUpdateEntities", InstanceDecl, null, Type.EmptyTypes, null);
            if (safeZoneType is not null && dictProp is not null && preUpd is not null && preUpd.ReturnType == typeof(void))
            {
                PropertyInfo? countProp = dictProp.PropertyType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
                if (countProp is not null && countProp.PropertyType == typeof(int))
                {
                    Expression dictExpr = Expression.Property(null, dictProp);
                    getSafeZoneTileCount = Expression.Lambda<Func<int>>(
                        Expression.Condition(
                            Expression.Equal(dictExpr, Expression.Constant(null, dictProp.PropertyType)),
                            Expression.Constant(0),
                            Expression.Property(dictExpr, countProp))).Compile();

                    MethodInfo closed = typeof(CalamityEngineOptimizer)
                        .GetMethod(nameof(OnSulphuricSafeZonePreUpdate), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(safeZoneType);
                    Type origType = typeof(Action<>).MakeGenericType(safeZoneType);
                    Type hookType = typeof(Action<,>).MakeGenericType(origType, safeZoneType);
                    hooks.Add(RuntimeHookHelper.Create(preUpd, Delegate.CreateDelegate(hookType, closed)));
                    hooked++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] SulphuricWaterSafeZoneSystem skipped: {ex.Message}");
        }

        try
        {
            Type? townNpcType = calAsm.GetType("CalamityMod.NPCs.CalamityGlobalTownNPC", throwOnError: false);
            Type? calWorldType = calAsm.GetType("CalamityMod.World.CalamityWorld", throwOnError: false);
            MethodInfo? resetBools = townNpcType?.GetMethod("ResetTownNPCNameBools", StaticAny, null, Type.EmptyTypes, null);
            FieldInfo? catF = calWorldType?.GetField("catName", StaticAny);
            FieldInfo? dogF = calWorldType?.GetField("dogName", StaticAny);
            FieldInfo? bunnyF = calWorldType?.GetField("bunnyName", StaticAny);
            if (resetBools is not null && resetBools.ReturnType == typeof(void) &&
                catF is not null && catF.FieldType == typeof(bool) &&
                dogF is not null && dogF.FieldType == typeof(bool) &&
                bunnyF is not null && bunnyF.FieldType == typeof(bool))
            {
                getAnyPetNameFlag = Expression.Lambda<Func<bool>>(
                    Expression.OrElse(
                        Expression.OrElse(Expression.Field(null, catF), Expression.Field(null, dogF)),
                        Expression.Field(null, bunnyF))).Compile();

                hooks.Add(RuntimeHookHelper.Create(resetBools, (Action<Action>)OnResetTownNpcNameBools));
                hooked++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] ResetTownNPCNameBools skipped: {ex.Message}");
        }

        return hooked;
    }

    private static NPC? OnClosestNpcAtFast(
        Func<Vector2, float, bool, bool, NPC?> orig,
        Vector2 origin,
        float maxDistanceToCheck,
        bool ignoreTiles,
        bool bossPriority)
    {
        CalamityEngineOptimizer? opt = activeInstance;
        if (opt is null || !opt.active)
            return orig(origin, maxDistanceToCheck, ignoreTiles, bossPriority);

        float ox = origin.X;
        float oy = origin.Y;
        if (!(maxDistanceToCheck > 0f) || float.IsNaN(ox) || float.IsNaN(oy))
            return null;

        NPC[]? npcs = Main.npc;
        if (npcs is null)
            return null;

        NPC? closestTarget = null;
        float maxDistSq = maxDistanceToCheck * maxDistanceToCheck;
        float bestDistSq = maxDistSq;
        int maxNpcs = Math.Min(Main.maxNPCs, npcs.Length);

        if (bossPriority)
        {
            bool bossFound = false;
            for (int i = 0; i < maxNpcs; i++)
            {
                NPC? npc = npcs[i];
                if (npc is null || !npc.active)
                    continue;

                bool isBoss = npc.boss || npc.type == 114;
                if (bossFound && !isBoss)
                    continue;

                float cx = npc.position.X + npc.width * 0.5f;
                float cy = npc.position.Y + npc.height * 0.5f;
                float dx = cx - ox;
                float dy = cy - oy;
                float distSq = dx * dx + dy * dy;
                float limitSq = (isBoss && !bossFound) ? maxDistSq : bestDistSq;
                if (!(distSq < limitSq))
                    continue;

                if (!npc.CanBeChasedBy(null, false))
                    continue;

                if (!ignoreTiles)
                {
                    float extra = (npc.width >> 1) + (npc.height >> 1);
                    if (extra * extra < distSq && !Collision.CanHit(origin, 1, 1, new Vector2(cx, cy), 1, 1))
                        continue;
                }

                if (isBoss)
                    bossFound = true;

                bestDistSq = distSq;
                closestTarget = npc;
            }
        }
        else
        {
            for (int i = 0; i < maxNpcs; i++)
            {
                NPC? npc = npcs[i];
                if (npc is null || !npc.active)
                    continue;

                float cx = npc.position.X + npc.width * 0.5f;
                float cy = npc.position.Y + npc.height * 0.5f;
                float dx = cx - ox;
                float dy = cy - oy;
                float distSq = dx * dx + dy * dy;
                if (!(distSq < bestDistSq))
                    continue;

                if (!npc.CanBeChasedBy(null, false))
                    continue;

                if (!ignoreTiles)
                {
                    float extra = (npc.width >> 1) + (npc.height >> 1);
                    if (extra * extra < distSq && !Collision.CanHit(origin, 1, 1, new Vector2(cx, cy), 1, 1))
                        continue;
                }

                bestDistSq = distSq;
                closestTarget = npc;
            }
        }

        return closestTarget;
    }

    private static int OnCountProjectilesFast(Func<int, int> orig, int projectileID)
    {
        CalamityEngineOptimizer? opt = activeInstance;
        if (opt is null || !opt.active)
            return orig(projectileID);

        Projectile[]? projs = Main.projectile;
        if (projs is null)
            return 0;

        int max = Math.Min(Main.maxProjectiles, projs.Length);
        int count = 0;
        for (int i = 0; i < max; i++)
        {
            Projectile? p = projs[i];
            if (p is not null && p.active && p.type == projectileID)
                count++;
        }
        return count;
    }

    private static int OnCountHookProjFast(Func<int> orig)
    {
        CalamityEngineOptimizer? opt = activeInstance;
        if (opt is null || !opt.active)
            return orig();

        Projectile[]? projs = Main.projectile;
        bool[]? hookSet = Main.projHook;
        if (projs is null || hookSet is null)
            return 0;

        int myPlayer = Main.myPlayer;
        int max = Math.Min(Main.maxProjectiles, projs.Length);
        int hookLen = hookSet.Length;
        int count = 0;
        for (int i = 0; i < max; i++)
        {
            Projectile? p = projs[i];
            if (p is not null && p.active && p.owner == myPlayer && p.ai[0] == 2f)
            {
                int t = p.type;
                if ((uint)t < (uint)hookLen && hookSet[t])
                    count++;
            }
        }
        return count;
    }

    private static void OnSulphuricSafeZonePreUpdate<TSys>(Action<TSys> orig, TSys self) where TSys : class
    {
        CalamityEngineOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && opt.getSafeZoneTileCount is not null && opt.getSafeZoneTileCount() == 0)
            return;

        orig(self);
    }

    private static void OnResetTownNpcNameBools(Action orig)
    {
        CalamityEngineOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && opt.getAnyPetNameFlag is not null)
        {
            if (!opt.getAnyPetNameFlag())
                return;

            if (Main.GameUpdateCount % 15u != 0u)
                return;
        }

        orig();
    }

    // =========================================================================
    // 9. CalamityDrawParameterNPC.ShouldDrawMiracleBlight Zero-Alloc Fix
    // =========================================================================
    private bool SetupMiracleBlightZeroAlloc(Assembly calAsm)
    {
        try
        {
            Type? paramNpcType = calAsm.GetType("CalamityMod.NPCs.CalamityDrawParameterNPC", throwOnError: false);
            Type? calGlobalNpcType = calAsm.GetType("CalamityMod.NPCs.CalamityGlobalNPC", throwOnError: false);
            if (paramNpcType is null || calGlobalNpcType is null || !typeof(GlobalNPC).IsAssignableFrom(calGlobalNpcType))
                return false;

            MethodInfo? shouldDrawMethod = paramNpcType.GetMethod("ShouldDrawMiracleBlight", StaticAny, null, new[] { typeof(NPC) }, null);
            PropertyInfo? exclProp = paramNpcType.GetProperty("MiracleBlightExcludedNPCs", StaticAny);
            MemberInfo? mbMember = (MemberInfo?)calGlobalNpcType.GetField("miracleBlight", InstanceAny)
                ?? calGlobalNpcType.GetProperty("miracleBlight", InstanceAny);

            if (shouldDrawMethod is null || shouldDrawMethod.ReturnType != typeof(bool) || mbMember is null)
                return false;

            Type checkerType = typeof(CollabMiracleBlightChecker<>).MakeGenericType(calGlobalNpcType);
            MethodInfo? initM = checkerType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
            MethodInfo? hasM = checkerType.GetMethod("HasMiracleBlight", BindingFlags.Static | BindingFlags.Public);
            MethodInfo? clearM = checkerType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
            if (initM is null || hasM is null || !(bool)(initM.Invoke(null, new object[] { mbMember }) ?? false))
                return false;

            var excluded = new HashSet<int>();
            if (exclProp is not null && exclProp.GetValue(null) is IEnumerable<int> list)
            {
                foreach (int id in list)
                    excluded.Add(id);
            }

            miracleBlightExcludedSet = excluded;
            hasMiracleBlight = (Func<NPC, bool>)Delegate.CreateDelegate(typeof(Func<NPC, bool>), hasM);
            if (clearM is not null)
                clearMiracleBlightChecker = (Action)Delegate.CreateDelegate(typeof(Action), clearM);

            hooks.Add(RuntimeHookHelper.Create(shouldDrawMethod, (Func<Func<NPC, bool>, NPC, bool>)OnShouldDrawMiracleBlight));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] ShouldDrawMiracleBlight zero-alloc skipped: {ex.Message}");
            try { clearMiracleBlightChecker?.Invoke(); } catch { }
            clearMiracleBlightChecker = null;
            hasMiracleBlight = null;
            miracleBlightExcludedSet = null;
            return false;
        }
    }

    private static bool OnShouldDrawMiracleBlight(Func<NPC, bool> orig, NPC npc)
    {
        if (npc is null || !npc.active || npc.type <= 0 || npc.IsABestiaryIconDummy)
            return false;

        CalamityEngineOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && opt.hasMiracleBlight is not null)
        {
            if (!opt.hasMiracleBlight(npc))
                return false;

            if (opt.miracleBlightExcludedSet is not null && opt.miracleBlightExcludedSet.Contains(npc.type))
                return false;

            // Skip per-segment full-screen MiracleBlight RT passes on worm body/tail segments under load (head stays normal).
            if (npc.realLife >= 0 && npc.realLife != npc.whoAmI &&
                !opt.liveQualityPreset &&
                (opt.liveBossActive || opt.liveThermalState >= AioThermalGovernor.StateWarm || opt.liveUltraPreset))
            {
                opt.MiracleBlightSkips++;
                return false;
            }
        }

        return orig(npc);
    }

    // =========================================================================
    // 10. HolyBurnOrbDrawer / HolyBurnOrb / HolyLight Trail Optimization
    // =========================================================================
    private int SetupHolyBurnOrbOptimization(Assembly calAsm)
    {
        int hooked = 0;

        try
        {
            Type? drawerType = calAsm.GetType("CalamityMod.Projectiles.Boss.HolyBurnOrbDrawer", throwOnError: false);
            if (drawerType is not null)
            {
                FieldInfo? orbsField = drawerType.GetField("HolyBurnOrbs", InstanceAny);
                FieldInfo? lightsField = drawerType.GetField("HolyLights", InstanceAny);
                MethodInfo? drawTrails = drawerType.GetMethod("DrawOrbTrails", InstanceAny, null, Type.EmptyTypes, null);

                if (orbsField is not null && orbsField.FieldType == typeof(List<Projectile>) &&
                    lightsField is not null && lightsField.FieldType == typeof(List<Projectile>) &&
                    drawTrails is not null && drawTrails.ReturnType == typeof(void))
                {
                    ParameterExpression inst = Expression.Parameter(typeof(object), "d");
                    UnaryExpression cast = Expression.Convert(inst, drawerType);
                    getHolyBurnOrbs = Expression.Lambda<Func<object, List<Projectile>?>>(Expression.Field(cast, orbsField), inst).Compile();
                    getHolyLights = Expression.Lambda<Func<object, List<Projectile>?>>(Expression.Field(cast, lightsField), inst).Compile();

                    MethodInfo closed = typeof(CalamityEngineOptimizer)
                        .GetMethod(nameof(OnDrawHolyOrbTrails), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(drawerType);
                    Type origType = typeof(Action<>).MakeGenericType(drawerType);
                    Type hookType = typeof(Action<,>).MakeGenericType(origType, drawerType);
                    hooks.Add(RuntimeHookHelper.Create(drawTrails, Delegate.CreateDelegate(hookType, closed)));
                    hooked++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] HolyBurnOrbDrawer skipped: {ex.Message}");
        }

        hooked += TryHookHolySingleTrail(calAsm, "CalamityMod.Projectiles.Boss.HolyBurnOrb");
        hooked += TryHookHolySingleTrail(calAsm, "CalamityMod.Projectiles.Boss.HolyLight");

        return hooked;
    }

    private int TryHookHolySingleTrail(Assembly calAsm, string typeName)
    {
        try
        {
            Type? t = calAsm.GetType(typeName, throwOnError: false);
            MethodInfo? m = t?.GetMethod("DrawTrail", InstanceAny, null, Type.EmptyTypes, null);
            if (t is null || m is null || m.ReturnType != typeof(void))
                return 0;

            MethodInfo closed = typeof(CalamityEngineOptimizer)
                .GetMethod(nameof(OnDrawSingleHolyOrbTrail), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(t);
            Type origType = typeof(Action<>).MakeGenericType(t);
            Type hookType = typeof(Action<,>).MakeGenericType(origType, t);
            hooks.Add(RuntimeHookHelper.Create(m, Delegate.CreateDelegate(hookType, closed)));
            return 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:calamity] {typeName}.DrawTrail skipped: {ex.Message}");
            return 0;
        }
    }

    private bool IsHolyOrbOnScreen(Projectile? p)
    {
        if (p is null || !p.active)
            return false;

        AioCompanion? c = liveCompanion;
        if (c is null || c.HostileProjMaxX <= c.HostileProjMinX)
            return true;

        float cx = p.position.X + p.width * 0.5f;
        float cy = p.position.Y + p.height * 0.5f;
        return cx >= c.HostileProjMinX && cx <= c.HostileProjMaxX &&
               cy >= c.HostileProjMinY && cy <= c.HostileProjMaxY;
    }

    private static void OnDrawHolyOrbTrails<TDrawer>(Action<TDrawer> orig, TDrawer self) where TDrawer : class
    {
        CalamityEngineOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && self is not null && !Main.gameMenu &&
            opt.getHolyBurnOrbs is not null && opt.getHolyLights is not null)
        {
            List<Projectile>? orbs = opt.getHolyBurnOrbs(self);
            List<Projectile>? lights = opt.getHolyLights(self);
            int total = (orbs is not null ? orbs.Count : 0) + (lights is not null ? lights.Count : 0);
            opt.lastHolyOrbSwarmCount = total;

            if (total == 0)
                return;

            if (opt.liveAfterimageMode == "off" ||
                (opt.liveUltraPreset && opt.liveThermalState == AioThermalGovernor.StateHot && opt.liveAfterimageMode == "adaptive"))
            {
                return;
            }

            bool anyVisible = false;
            if (orbs is not null)
            {
                for (int i = 0; i < orbs.Count; i++)
                {
                    if (opt.IsHolyOrbOnScreen(orbs[i]))
                    {
                        anyVisible = true;
                        break;
                    }
                }
            }
            if (!anyVisible && lights is not null)
            {
                for (int i = 0; i < lights.Count; i++)
                {
                    if (opt.IsHolyOrbOnScreen(lights[i]))
                    {
                        anyVisible = true;
                        break;
                    }
                }
            }

            if (!anyVisible)
                return;
        }

        orig(self!);
    }

    private static void OnDrawSingleHolyOrbTrail<TProj>(Action<TProj> orig, TProj self) where TProj : class
    {
        CalamityEngineOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu && self is ModProjectile mp)
        {
            Projectile? p = mp.Projectile;
            if (p is not null)
            {
                if (!opt.IsHolyOrbOnScreen(p))
                    return;

                if (opt.lastHolyOrbSwarmCount > 16 && opt.liveAfterimageMode != "vanilla")
                {
                    if (opt.liveAfterimageMode == "off")
                        return;
                    if (opt.liveAfterimageMode == "minimal" || opt.liveThermalState == AioThermalGovernor.StateHot || opt.liveUltraPreset)
                    {
                        if ((p.whoAmI % 3) != 0)
                            return;
                    }
                    else if (opt.liveAfterimageMode == "half" || opt.liveBossActive || opt.liveThermalState >= AioThermalGovernor.StateWarm)
                    {
                        if ((p.whoAmI & 1) != 0)
                            return;
                    }
                }
            }
        }

        orig(self);
    }

    // =========================================================================
    // 11. SeaPrismShaderDrawing Viewport-Cached Idle Skip (UO v5.1.1.0)
    // =========================================================================
    private Action<object, Main, bool, bool, bool, int>? invokeSeaPrismDrawTilesOrig;
    private Action<object, Main>? invokeSeaPrismDrawWallsOrig;

    private int SetupSeaPrismIdleSkip(Assembly calAsm)
    {
        int hooked = 0;
        try
        {
            Type? spType = calAsm.GetType("CalamityMod.Tiles.SunkenSea.SeaPrismShaderDrawing", throwOnError: false);
            if (spType is null)
                return 0;

            Mod? calMod = AioCompanion.TryFindMod("CalamityMod");
            if (calMod is not null)
            {
                if (calMod.TryFind<ModTile>("SeaPrism", out ModTile? t1) && t1 is not null) seaPrismTileType = t1.Type;
                if (calMod.TryFind<ModTile>("SeaPrismCrystals", out ModTile? t2) && t2 is not null) seaPrismCrystalType = t2.Type;
                if (calMod.TryFind<ModTile>("MediumSeaPrismCrystals", out ModTile? t3) && t3 is not null) medSeaPrismCrystalType = t3.Type;
                if (calMod.TryFind<ModWall>("SeaPrismWall", out ModWall? w1) && w1 is not null) seaPrismWallType = w1.Type;
                if (calMod.TryFind<ModWall>("UnsafeSeaPrismWall", out ModWall? w2) && w2 is not null) unsafeSeaPrismWallType = w2.Type;
            }

            MethodInfo[] methods = spType.GetMethods(InstanceAny);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.ReturnType != typeof(void))
                    continue;

                ParameterInfo[] ps = m.GetParameters();
                if (m.Name == "DrawSeaPrismsAndCrystals" &&
                    ps.Length == 6 &&
                    typeof(Delegate).IsAssignableFrom(ps[0].ParameterType) &&
                    ps[1].ParameterType == typeof(Main) &&
                    ps[2].ParameterType == typeof(bool) &&
                    ps[3].ParameterType == typeof(bool) &&
                    ps[4].ParameterType == typeof(bool) &&
                    ps[5].ParameterType == typeof(int) &&
                    (seaPrismTileType >= 0 || seaPrismCrystalType >= 0 || medSeaPrismCrystalType >= 0))
                {
                    Type origDelType = ps[0].ParameterType;
                    ParameterExpression dP = Expression.Parameter(typeof(object), "d");
                    ParameterExpression mP = Expression.Parameter(typeof(Main), "m");
                    ParameterExpression b1 = Expression.Parameter(typeof(bool), "solid");
                    ParameterExpression b2 = Expression.Parameter(typeof(bool), "forRt");
                    ParameterExpression b3 = Expression.Parameter(typeof(bool), "intoRt");
                    ParameterExpression i1 = Expression.Parameter(typeof(int), "water");
                    invokeSeaPrismDrawTilesOrig = Expression.Lambda<Action<object, Main, bool, bool, bool, int>>(
                        Expression.Invoke(Expression.Convert(dP, origDelType), mP, b1, b2, b3, i1),
                        dP, mP, b1, b2, b3, i1).Compile();

                    MethodInfo closed = typeof(CalamityEngineOptimizer)
                        .GetMethod(nameof(OnDrawSeaPrismsAndCrystals), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(spType, origDelType);
                    Type origType = typeof(Action<,,,,,,>).MakeGenericType(spType, origDelType, typeof(Main), typeof(bool), typeof(bool), typeof(bool), typeof(int));
                    Type hookType = typeof(Action<,,,,,,,>).MakeGenericType(origType, spType, origDelType, typeof(Main), typeof(bool), typeof(bool), typeof(bool), typeof(int));
                    hooks.Add(RuntimeHookHelper.Create(m, Delegate.CreateDelegate(hookType, closed)));
                    hooked++;
                }
                else if (m.Name == "DrawSeaPrismWalls" &&
                    ps.Length == 2 &&
                    typeof(Delegate).IsAssignableFrom(ps[0].ParameterType) &&
                    ps[1].ParameterType == typeof(Main) &&
                    (seaPrismWallType >= 0 || unsafeSeaPrismWallType >= 0))
                {
                    Type origDelType = ps[0].ParameterType;
                    ParameterExpression dP = Expression.Parameter(typeof(object), "d");
                    ParameterExpression mP = Expression.Parameter(typeof(Main), "m");
                    invokeSeaPrismDrawWallsOrig = Expression.Lambda<Action<object, Main>>(
                        Expression.Invoke(Expression.Convert(dP, origDelType), mP),
                        dP, mP).Compile();

                    MethodInfo closed = typeof(CalamityEngineOptimizer)
                        .GetMethod(nameof(OnDrawSeaPrismWalls), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(spType, origDelType);
                    Type origType = typeof(Action<,,>).MakeGenericType(spType, origDelType, typeof(Main));
                    Type hookType = typeof(Action<,,,>).MakeGenericType(origType, spType, origDelType, typeof(Main));
                    hooks.Add(RuntimeHookHelper.Create(m, Delegate.CreateDelegate(hookType, closed)));
                    hooked++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:calamity] SeaPrismShaderDrawing idle skip skipped: {ex.Message}");
        }

        return hooked;
    }

    private void EnsureSeaPrismViewportCache()
    {
        if (Main.maxTilesX <= 0 || Main.maxTilesY <= 0)
        {
            seaPrismHasSolid = true;
            seaPrismHasNonSolid = true;
            seaPrismHasWall = true;
            return;
        }

        int off = Main.drawToScreen ? 0 : Main.offScreenRange;
        Vector2 zoom = Main.GameViewMatrix is not null ? Main.GameViewMatrix.Zoom : Vector2.One;
        float zx = Math.Clamp(zoom.X, 0.25f, 1f);
        float zy = Math.Clamp(zoom.Y, 0.25f, 1f);
        float cx = Main.screenPosition.X + Main.screenWidth * 0.5f;
        float cy = Main.screenPosition.Y + Main.screenHeight * 0.5f;
        float halfW = (Main.screenWidth * 0.5f) / zx + off;
        float halfH = (Main.screenHeight * 0.5f) / zy + off;

        int x0 = Math.Max(0, (int)((cx - halfW) * 0.0625f) - 2);
        int y0 = Math.Max(0, (int)((cy - halfH) * 0.0625f) - 2);
        int x1 = Math.Min(Main.maxTilesX - 1, (int)((cx + halfW) * 0.0625f) + 2);
        int y1 = Math.Min(Main.maxTilesY - 1, (int)((cy + halfH) * 0.0625f) + 2);

        uint tick = Main.GameUpdateCount;
        Player? lp = Main.LocalPlayer;
        bool placing = lp is not null && lp.active && lp.itemAnimation > 0 &&
            lp.HeldItem is not null && (lp.HeldItem.createTile >= 0 || lp.HeldItem.createWall > 0);

        if (!Main.gamePaused &&
            !placing &&
            seaPrismCacheTick != 0 &&
            unchecked(tick - seaPrismCacheTick) < 15u &&
            x0 >= seaPrismCacheX0 && y0 >= seaPrismCacheY0 &&
            x1 <= seaPrismCacheX1 && y1 <= seaPrismCacheY1)
        {
            return;
        }

        int sx0 = Math.Max(0, x0 - 4);
        int sy0 = Math.Max(0, y0 - 4);
        int sx1 = Math.Min(Main.maxTilesX - 1, x1 + 4);
        int sy1 = Math.Min(Main.maxTilesY - 1, y1 + 4);

        int tSolid = seaPrismTileType;
        int tC1 = seaPrismCrystalType;
        int tC2 = medSeaPrismCrystalType;
        int w1 = seaPrismWallType;
        int w2 = unsafeSeaPrismWallType;

        bool needSolid = tSolid >= 0;
        bool needNonSolid = tC1 >= 0 || tC2 >= 0;
        bool needWall = w1 >= 0 || w2 >= 0;
        bool hasSolid = false;
        bool hasNonSolid = false;
        bool hasWall = false;

        if (needSolid || needNonSolid || needWall)
        {
            for (int x = sx0; x <= sx1; x++)
            {
                for (int y = sy0; y <= sy1; y++)
                {
                    Tile tile = Main.tile[x, y];
                    if ((needSolid || needNonSolid) && tile.HasTile)
                    {
                        int tt = tile.TileType;
                        if (needSolid && tt == tSolid)
                        {
                            hasSolid = true;
                            needSolid = false;
                        }
                        else if (needNonSolid && (tt == tC1 || tt == tC2))
                        {
                            hasNonSolid = true;
                            needNonSolid = false;
                        }
                    }

                    if (needWall)
                    {
                        int wt = tile.WallType;
                        if (wt != 0 && (wt == w1 || wt == w2))
                        {
                            hasWall = true;
                            needWall = false;
                        }
                    }

                    if (!needSolid && !needNonSolid && !needWall)
                        goto DoneScan;
                }
            }
        }

    DoneScan:
        seaPrismCacheTick = tick == 0 ? 1u : tick;
        seaPrismCacheX0 = sx0;
        seaPrismCacheY0 = sy0;
        seaPrismCacheX1 = sx1;
        seaPrismCacheY1 = sy1;
        seaPrismHasSolid = hasSolid;
        seaPrismHasNonSolid = hasNonSolid;
        seaPrismHasWall = hasWall;
    }

    private static void OnDrawSeaPrismsAndCrystals<TSelf, TOrig>(
        Action<TSelf, TOrig, Main, bool, bool, bool, int> origHook,
        TSelf self,
        TOrig origDrawTiles,
        Main main,
        bool solidLayer,
        bool forRenderTargets,
        bool intoRenderTargets,
        int waterStyleOverride)
        where TSelf : class
        where TOrig : Delegate
    {
        CalamityEngineOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu && opt.invokeSeaPrismDrawTilesOrig is not null)
        {
            opt.EnsureSeaPrismViewportCache();
            bool hasTarget = solidLayer ? opt.seaPrismHasSolid : opt.seaPrismHasNonSolid;
            if (!hasTarget)
            {
                opt.SeaPrismSkips++;
                opt.invokeSeaPrismDrawTilesOrig(origDrawTiles, main, solidLayer, forRenderTargets, intoRenderTargets, waterStyleOverride);
                return;
            }
        }

        origHook(self, origDrawTiles, main, solidLayer, forRenderTargets, intoRenderTargets, waterStyleOverride);
    }

    private static void OnDrawSeaPrismWalls<TSelf, TOrig>(
        Action<TSelf, TOrig, Main> origHook,
        TSelf self,
        TOrig origDrawWalls,
        Main main)
        where TSelf : class
        where TOrig : Delegate
    {
        CalamityEngineOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu && opt.invokeSeaPrismDrawWallsOrig is not null)
        {
            opt.EnsureSeaPrismViewportCache();
            if (!opt.seaPrismHasWall)
            {
                opt.SeaPrismSkips++;
                opt.invokeSeaPrismDrawWallsOrig(origDrawWalls, main);
                return;
            }
        }

        origHook(self, origDrawWalls, main);
    }

    // =========================================================================
    // Helpers and Cleanup
    // =========================================================================
    private static Func<T> CompileStaticFieldGetter<T>(FieldInfo field)
        => Expression.Lambda<Func<T>>(Expression.Field(null, field)).Compile();

    private static Func<T> CompileStaticPropGetter<T>(PropertyInfo prop)
        => Expression.Lambda<Func<T>>(Expression.Property(null, prop)).Compile();

    private static Func<Array?> CompileStaticArrayGetter(FieldInfo field)
        => Expression.Lambda<Func<Array?>>(Expression.TypeAs(Expression.Field(null, field), typeof(Array))).Compile();

    private static Func<int>? CompileStaticCollectionCountGetter(FieldInfo field)
    {
        PropertyInfo? countProp = field.FieldType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
        if (countProp is null || countProp.PropertyType != typeof(int))
            return null;

        Expression fieldExpr = Expression.Field(null, field);
        return Expression.Lambda<Func<int>>(
            Expression.Condition(
                Expression.Equal(fieldExpr, Expression.Constant(null, field.FieldType)),
                Expression.Constant(0),
                Expression.Property(fieldExpr, countProp))).Compile();
    }

    internal void Reset()
    {
        active = false;
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        for (int i = 0; i < hooks.Count; i++)
        {
            try { hooks[i].Dispose(); }
            catch (Exception ex) { Console.WriteLine($"[AIO:calamity] CalamityEngine hook dispose warning: {ex.Message}"); }
        }
        hooks.Clear();

        try { clearPixelationBridge?.Invoke(); } catch { }
        try { clearRendererBridge?.Invoke(); } catch { }
        try { clearMiracleBlightChecker?.Invoke(); } catch { }

        clearPixelationBridge = null;
        resetPixelationBridge = null;
        clearRendererBridge = null;
        clearMiracleBlightChecker = null;

        getLavaAlpha = null;
        getLavaRT = null;
        getLavaBlockRT = null;
        getLavaSlopeRT = null;
        getLavaWaterfallRT = null;
        getLavaTextures = null;
        getLavaBlockTextures = null;
        getLavaSlopeTextures = null;
        getLavaWaterfallTextures = null;
        lastLavaAlpha = Array.Empty<float>();
        lavaRtClean = false;
        lastLavaBaseTex0 = null;
        lavaFaulted = false;

        getDyeableCount = null;
        shoresBiome = null;
        burrowsBiome = null;
        getSunkenTransparency = null;
        getSunkenDistortion = null;
        getSunkenWaterRT = null;
        invokeBlackFillOrig = null;
        sunkenWaterRtDirty = true;
        sunkenFaulted = false;

        invokeSeaPrismDrawTilesOrig = null;
        invokeSeaPrismDrawWallsOrig = null;
        seaPrismTileType = -1;
        seaPrismCrystalType = -1;
        medSeaPrismCrystalType = -1;
        seaPrismWallType = -1;
        unsafeSeaPrismWallType = -1;
        seaPrismCacheTick = 0;
        seaPrismHasSolid = false;
        seaPrismHasNonSolid = false;
        seaPrismHasWall = false;
        SeaPrismHooks = 0;
        SeaPrismSkips = 0;

        getDeathAshCount = null;
        getPendingAshNpcCount = null;
        getRopeChunks = null;
        ropeFaulted = false;

        getMetaballsList = null;
        dogDistortionMbType = null;
        getMetaballAnythingToDraw = null;
        cachedDogMb = null;
        dogMbFaulted = false;

        getSafeZoneTileCount = null;
        getAnyPetNameFlag = null;
        hasMiracleBlight = null;
        miracleBlightExcludedSet = null;
        getHolyBurnOrbs = null;
        getHolyLights = null;
        lastHolyOrbSwarmCount = 0;
        liveCompanion = null;
        yieldedToUO = false;
    }

    internal void ResetTransientCaches()
    {
        try { resetPixelationBridge?.Invoke(); } catch { }
        lavaRtClean = false;
        sunkenWaterRtDirty = true;
        seaPrismCacheTick = 0;
        lastHolyOrbSwarmCount = 0;
    }
}

/// <summary>
/// Zero-allocation, zero-boxing PixelationManager bridge.
/// Tracks which of the 9 GeneralDrawLayers actually had drawers queued in PrepareTargets()
/// and skips empty RT clears, LINQ queries, and empty full-screen blits in DrawPixelatedTargets().
/// </summary>
internal static class CollabPixelationBridge<TDrawer, TLease, TLayer>
    where TLayer : struct, Enum
{
    private static readonly string[] LayerTargetFieldNames =
    {
        "PixelTargets_BeforeAllTiles",
        "PixelTargets_BeforeSolidTiles",
        "PixelTargets_BeforeNPCs",
        "PixelTargets_AfterNPCs",
        "PixelTargets_BeforeProjectiles",
        "PixelTargets_AfterProjectiles",
        "PixelTargets_AfterPlayers",
        "PixelTargets_AfterDusts",
        "PixelTargets_AfterEverything"
    };

    private static readonly Func<Dictionary<BlendState, TLease>?>[] LayerTargetGetters = new Func<Dictionary<BlendState, TLease>?>[9];
    private static readonly int[] LayerEnumValues = new int[9];
    private static readonly bool[] LayerEnumMapped = new bool[9];
    private static Func<TLayer, int>? layerToInt;
    private static int drawnLayerMask;
    private static bool fallbackAllLayers;
    private static bool faulted;

    public static bool Initialize(Type pmType)
    {
        try
        {
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            ParameterExpression lp = Expression.Parameter(typeof(TLayer), "layer");
            layerToInt = Expression.Lambda<Func<TLayer, int>>(Expression.Convert(lp, typeof(int)), lp).Compile();

            for (int i = 0; i < LayerTargetFieldNames.Length; i++)
            {
                string fieldName = LayerTargetFieldNames[i];
                FieldInfo? f = pmType.GetField(fieldName, sFlags);
                if (f is null || f.FieldType != typeof(Dictionary<BlendState, TLease>))
                {
                    Clear();
                    return false;
                }
                LayerTargetGetters[i] = Expression.Lambda<Func<Dictionary<BlendState, TLease>?>>(
                    Expression.Field(null, f)).Compile();

                int sep = fieldName.IndexOf('_');
                string enumName = sep >= 0 ? fieldName.Substring(sep + 1) : fieldName;
                if (Enum.TryParse<TLayer>(enumName, true, out TLayer parsedLayer))
                {
                    LayerEnumValues[i] = layerToInt(parsedLayer);
                    LayerEnumMapped[i] = true;
                }
                else
                {
                    Clear();
                    return false;
                }
            }

            drawnLayerMask = 0;
            fallbackAllLayers = false;
            faulted = false;
            return true;
        }
        catch
        {
            Clear();
            return false;
        }
    }

    public static void Reset()
    {
        drawnLayerMask = 0;
        fallbackAllLayers = false;
    }

    public static void Clear()
    {
        Array.Clear(LayerTargetGetters, 0, LayerTargetGetters.Length);
        Array.Clear(LayerEnumValues, 0, LayerEnumValues.Length);
        Array.Clear(LayerEnumMapped, 0, LayerEnumMapped.Length);
        layerToInt = null;
        drawnLayerMask = 0;
        fallbackAllLayers = false;
        faulted = false;
    }

    public static void OnPrepareTargets(Action orig)
    {
        drawnLayerMask = 0;
        fallbackAllLayers = false;
        orig();
    }

    public static void OnDrawCollectionsToTarget(
        Action<Dictionary<BlendState, TLease>, Matrix, List<TDrawer>> orig,
        Dictionary<BlendState, TLease> targetCollection,
        Matrix pixelationMatrix,
        List<TDrawer> drawerCollection)
    {
        if (faulted)
        {
            fallbackAllLayers = true;
            orig(targetCollection, pixelationMatrix, drawerCollection);
            return;
        }

        int matchedBit = 0;
        try
        {
            for (int i = 0; i < LayerTargetGetters.Length; i++)
            {
                Func<Dictionary<BlendState, TLease>?>? getter = LayerTargetGetters[i];
                if (getter is not null && ReferenceEquals(getter(), targetCollection))
                {
                    matchedBit = 1 << i;
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            faulted = true;
            fallbackAllLayers = true;
            Console.WriteLine($"[D8300-AIO:calamity] CollabPixelationBridge faulted: {ex.Message}");
            orig(targetCollection, pixelationMatrix, drawerCollection);
            return;
        }

        if (matchedBit == 0)
        {
            fallbackAllLayers = true;
            orig(targetCollection, pixelationMatrix, drawerCollection);
            return;
        }

        if (drawerCollection is null || drawerCollection.Count == 0)
            return;

        if (targetCollection is null || targetCollection.Count == 0)
        {
            drawerCollection.Clear();
            return;
        }

        drawnLayerMask |= matchedBit;
        orig(targetCollection, pixelationMatrix, drawerCollection);
    }

    public static void OnDrawPixelatedTargets(Action<TLayer> orig, TLayer drawLayer)
    {
        if (!faulted && !fallbackAllLayers && layerToInt is not null)
        {
            int layerVal = layerToInt(drawLayer);
            for (int i = 0; i < LayerEnumValues.Length; i++)
            {
                if (LayerEnumMapped[i] && LayerEnumValues[i] == layerVal)
                {
                    if ((drawnLayerMask & (1 << i)) == 0)
                        return;
                    break;
                }
            }
        }

        orig(drawLayer);
    }
}

/// <summary>
/// Zero-allocation pre-check for CalamityMod.Graphics.Renderers.RendererManager.DrawRendererAtLayer.
/// Eliminates 9 LINQ .Where(...).Any() closure allocations per frame when no renderer is active on that layer.
/// </summary>
internal static class CollabRendererLayerBridge<TRenderer, TLayer>
    where TRenderer : class
    where TLayer : struct, Enum
{
    private static Func<List<TRenderer>?>? getRenderers;
    private static Func<TRenderer, bool>? getShouldDraw;
    private static Func<TRenderer, int>? getLayerInt;
    private static Func<TLayer, int>? layerToInt;
    private static bool faulted;

    public static bool Initialize(PropertyInfo renderersProp)
    {
        try
        {
            Type rType = typeof(TRenderer);
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            PropertyInfo? sdProp = rType.GetProperty("ShouldDraw", iFlags);
            PropertyInfo? layerProp = rType.GetProperty("Layer", iFlags);
            if (sdProp is null || layerProp is null)
                return false;

            getRenderers = Expression.Lambda<Func<List<TRenderer>?>>(Expression.Property(null, renderersProp)).Compile();

            ParameterExpression rp = Expression.Parameter(rType, "r");
            getShouldDraw = Expression.Lambda<Func<TRenderer, bool>>(Expression.Property(rp, sdProp), rp).Compile();
            getLayerInt = Expression.Lambda<Func<TRenderer, int>>(
                Expression.Convert(Expression.Property(rp, layerProp), typeof(int)), rp).Compile();

            ParameterExpression lp = Expression.Parameter(typeof(TLayer), "l");
            layerToInt = Expression.Lambda<Func<TLayer, int>>(Expression.Convert(lp, typeof(int)), lp).Compile();

            faulted = false;
            return true;
        }
        catch
        {
            Clear();
            return false;
        }
    }

    public static void Clear()
    {
        getRenderers = null;
        getShouldDraw = null;
        getLayerInt = null;
        layerToInt = null;
        faulted = false;
    }

    public static void OnDrawRendererAtLayer(Action<TLayer> orig, TLayer drawLayer)
    {
        if (!faulted && getRenderers is not null && getShouldDraw is not null && getLayerInt is not null && layerToInt is not null)
        {
            try
            {
                List<TRenderer>? list = getRenderers();
                if (list is null || list.Count == 0)
                    return;

                int targetLayer = layerToInt(drawLayer);
                bool any = false;
                for (int i = 0; i < list.Count; i++)
                {
                    TRenderer? r = list[i];
                    if (r is not null && getLayerInt(r) == targetLayer && getShouldDraw(r))
                    {
                        any = true;
                        break;
                    }
                }

                if (!any)
                    return;
            }
            catch (Exception ex)
            {
                faulted = true;
                Console.WriteLine($"[D8300-AIO:calamity] CollabRendererLayerBridge faulted: {ex.Message}");
            }
        }

        orig(drawLayer);
    }
}

/// <summary>
/// Zero-allocation CalamityGlobalNPC.miracleBlight checker invoked before Calamity's
/// allocating MiracleBlightExcludedNPCs list getter.
/// </summary>
internal static class CollabMiracleBlightChecker<TCalNpc>
    where TCalNpc : GlobalNPC
{
    private static Func<TCalNpc, bool>? getMiracleBlight;

    public static bool Initialize(MemberInfo mbMember)
    {
        try
        {
            ParameterExpression p = Expression.Parameter(typeof(TCalNpc), "g");
            Expression access;
            if (mbMember is FieldInfo fi && fi.FieldType == typeof(bool))
                access = Expression.Field(p, fi);
            else if (mbMember is PropertyInfo pi && pi.PropertyType == typeof(bool))
                access = Expression.Property(p, pi);
            else
                return false;

            getMiracleBlight = Expression.Lambda<Func<TCalNpc, bool>>(access, p).Compile();
            return true;
        }
        catch
        {
            getMiracleBlight = null;
            return false;
        }
    }

    public static bool HasMiracleBlight(NPC npc)
    {
        Func<TCalNpc, bool>? getter = getMiracleBlight;
        return getter is not null && npc.TryGetGlobalNPC<TCalNpc>(out TCalNpc g) && getter(g);
    }

    public static void Clear()
    {
        getMiracleBlight = null;
    }
}
