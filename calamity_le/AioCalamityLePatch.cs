#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Pocket.Patches;
using Terraria;
using Terraria.ModLoader;

namespace Dimensity8300AIO.CalamityLE;

/// <summary>
/// AIO LE: Low-End Calamity Survival Module (3-4 GB RAM) (d8300.aio.uo:calamity_le) — AIO by SunKing, UO by Kindest.
/// Engineered specifically to keep Calamity playable and prevent Android LMK Out-of-Memory kills on
/// 3-4 GB RAM phones (Helio G85/G99, Snapdragon 4xx/6xx, Unisoc, Mali-G57, Adreno 610):
/// - Publishes IntLowEndCalamityActive = 1 &amp; IntDisablePreload = 1 on AioSharedHub so AIO CORE
///   never pre-bloats RAM with boss asset preloading.
/// - Self-contained mode (recommended: AIO CORE + AIO LE, AIO 1 OFF): installs lean Calamity particle
///   pre-gate (Important boss telegraphs pass 100%), arena-wall-safe ScalArenaMetaball gate, afterimages OFF
///   (mode = -1 main sprite preserved 100%), DoG Zero-LINQ, Thanatos/Ares worm smoke skip, SeaPrismShaderDrawing
///   idle skip, LowRamMemoryGuard, and CalamityLeVisualStripper.
/// - Stacked mode (if AIO 1 is also ON): automatically yields ALL overlapping Calamity hooks to AIO 1
///   (0 double-hooks!) while tightening AIO 1 budgets via cross-ALC hub and running LowRamMemoryGuard +
///   LE visual stripping exclusively.
/// - UltraOptimizer companion mode: yields ALL overlapping hooks cleanly while keeping zero-hook LowRamMemoryGuard.
/// </summary>
public sealed class AioCalamityLePatch : IPocketPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void OrigDrawAfterimagesCentered(
        Projectile proj, int mode, Color lightColor, int typeOneIncrement,
        Texture2D texture, bool drawCentered, bool shrink, int armorShaderToUse);
    private delegate void HookDrawAfterimagesCentered(
        OrigDrawAfterimagesCentered orig,
        Projectile proj, int mode, Color lightColor, int typeOneIncrement,
        Texture2D texture, bool drawCentered, bool shrink, int armorShaderToUse);

    private delegate void OrigDrawAfterimagesFromEdge(
        Projectile proj, int mode, Color lightColor, Texture2D texture);
    private delegate void HookDrawAfterimagesFromEdge(
        OrigDrawAfterimagesFromEdge orig,
        Projectile proj, int mode, Color lightColor, Texture2D texture);

    private sealed class MetaballPool
    {
        internal readonly Func<IList?> GetList;
        internal readonly bool IsScalArena;

        internal MetaballPool(Func<IList?> getList, bool isScalArena)
        {
            GetList = getList;
            IsScalArena = isScalArena;
        }
    }

    private static AioCalamityLePatch? instance;

    private readonly AioCompanion companion = new();
    private readonly AioPatchHealth patchHealth = new();
    private readonly AioHubClient hubClient = new();
    private readonly LowRamMemoryGuard ramGuard = new();
    private readonly CalamityLeVisualStripper visualStripper = new();
    private readonly List<IDisposable> leanHooks = new();
    private readonly List<MetaballPool> metaballPools = new();

    private CalamityLeConfig cfg = new();
    private bool installed;
    private bool publishedLeFlags;
    private bool ownsSharedCalamityHooks;
    private bool stackedWithAio1;
    private bool yieldedToUO;
    private int liveThermalState = AioThermalGovernor.StateCool;
    private bool liveBossActive;
    private ulong lastLogTick;

    // Lean particle gate delegates
    private Func<IList?>? getActiveParticles;
    private Func<object, bool>? getParticleImportant;
    private Func<object, Vector2>? getParticlePosition;
    private int particleCredit;
    private int particlesBlocked;
    private int particlesTrimmed;

    // Lean ScalArenaMetaball gate
    private Func<IList?>? getScalArenaParticles;
    private Func<object, float>? getScalParticleSize;
    private object? dummyScalParticle;
    private int scalBlocked;

    // Lean DoG Zero-LINQ
    private Func<IList?>? getMetaballsList;
    private Type? dogDistortionMbType;
    private Func<object, bool>? getMetaballAnythingToDraw;
    private object? cachedDogMb;
    private bool dogFaulted;
    private int dogZeroLinqCalls;

    // Lean Afterimages counter
    private int afterimagesOffCount;

    // Lean Worm smoke skip
    private Type? thanatosSmokeSetType;
    private int wormSmokeSkips;

    // Lean SeaPrismShaderDrawing idle skip
    private Action<object, Main, bool, bool, bool, int>? invokeSeaPrismDrawTilesOrig;
    private Action<object, Main>? invokeSeaPrismDrawWallsOrig;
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
    private int seaPrismSkips;

    // Lean Infernum strip (active only in standalone-LEC when InfernumMode is loaded)
    private object? leanInfCfgObj;
    private MemberInfo? leanInfReducedMem;
    private MemberInfo? leanInfFlashMem;
    private bool leanInfHasOrigReduced;
    private bool leanInfOrigReduced;
    private bool leanInfHasOrigFlash;
    private bool leanInfOrigFlash;
    private bool leanInfCfgApplied;
    private int leanInfScalNpcType = -1;
    private int leanInfFxBlocked;
    private int leanInfFluidSkips;

    public void Install(PatchContext context)
    {
        Assembly? calAsm = context.TargetMod ?? AioCompanion.TryFindModAssembly("CalamityMod");
        if (calAsm is null)
        {
            Console.WriteLine("[AIO:calamity_le] CalamityMod not loaded; module skipped cleanly (0 hooks).");
            return;
        }

        patchHealth.Reset();
        cfg = CalamityLeConfig.Load(context.Settings);
        companion.Detect(cfg.CompanionMode);
        companion.UpdateViewportBounds(ultraPreset: true, cfg.CullMarginPx);
        instance = this;

        // Publish LE survival flags immediately so AIO CORE disables BossPreload & AIO 1 tightens budgets.
        AioHubSchema.SetCrossFlag(AioHubSchema.FlagLowEndCalamityActive, true);
        AioHubSchema.SetCrossFlag(AioHubSchema.FlagDisablePreload, true);
        publishedLeFlags = true;

        yieldedToUO = companion.YieldOverlappingToUO;
        stackedWithAio1 = AioHubSchema.IsCalamityBaseActive;

        // Always attach zero-hook LowRamMemoryGuard (even alongside UO or AIO 1!)
        ramGuard.Bind(cfg, companion, TrimCalamityPoolsUnderRamPressure, patchHealth);

        // Attach LE visual stripper (auto-yields to UO; skips AIO 1's 3 biome skies & foreground if stacked)
        visualStripper.Bind(calAsm, cfg, companion, stackedWithAio1, patchHealth);

        if (yieldedToUO)
        {
            patchHealth.RecordYielded("LeLeanCalHooks", "UO");
        }
        else if (stackedWithAio1)
        {
            // Zero duplicate hooks when AIO 1 (calamity) is also enabled!
            patchHealth.RecordYielded("LeLeanCalHooks", "AIO_1(tightened)");
            BindReadOnlyParticleAndMetaballRefs(calAsm);
        }
        else
        {
            // Recommended standalone LE path (AIO CORE + AIO LEC): self-contained lean Calamity + Infernum hooks!
            AioHubSchema.SetCrossFlag(AioHubSchema.FlagCalamityLeOwnsSharedHooks, true);
            ownsSharedCalamityHooks = true;
            InstallLeanSelfContainedCalamityHooks(calAsm);
        }

        int totalHooks = leanHooks.Count + visualStripper.HookCount;
        string modeTag = yieldedToUO ? "uo-ramOnly" : (stackedWithAio1 ? "stacked-AIO1" : "standalone-LEC");
        string bootTag = $"h={totalHooks},{cfg.LeProfile},{modeTag}";

        hubClient.Attach("calamity_le", bootTag, cfg.TargetFps, OnWorldTick, OnPreDraw, companion.LauncherFrameRateCap);
        installed = true;

        Console.WriteLine(
            $"[AIO:calamity_le] AIO LEC v3.1.0 ready (hub={hubClient.ConnectedToHub}, profile={cfg.LeProfile}, mode={modeTag}, hooks={totalHooks}) | " +
            $"{ramGuard.BuildBootSummary()} | {visualStripper.BuildBootSummary()} | " +
            $"caps=[part={cfg.MaxCalamityParticles}, mb={cfg.MaxMetaballs}, afterImgOff={cfg.ForceAfterimagesOff}]");
        Console.WriteLine($"[AIO:calamity_le] {patchHealth.BuildSummary()}");
    }

    private void OnPreDraw(uint drawFrame)
    {
        if (!installed)
            return;
        companion.UpdateViewportBounds(ultraPreset: true, cfg.CullMarginPx);
        ramGuard.OnPreDrawMenuCheck();
        if (Main.gameMenu && leanInfCfgApplied)
            RestoreLeanInfernumConfig();
    }

    private void OnWorldTick(int state, bool bossActive, ulong tick)
    {
        if (!installed)
            return;

        liveThermalState = state;
        liveBossActive = bossActive;
        companion.UpdateViewportBounds(ultraPreset: true, cfg.CullMarginPx);

        if ((tick % 12UL) == 0UL)
            visualStripper.SyncState(state, bossActive);

        if (ownsSharedCalamityHooks && leanInfCfgObj is not null && (tick % 30UL) == 13UL)
            ApplyLeanInfernumConfig();

        ramGuard.Tick(bossActive, tick);

        if (ownsSharedCalamityHooks && (tick % 3UL) == 0UL)
            EnforceLeanBudgets(state);

        if (cfg.LogStatus && (bossActive || state != AioThermalGovernor.StateCool) && tick - lastLogTick >= 1800UL)
        {
            lastLogTick = tick;
            Console.WriteLine(
                $"[AIO:calamity_le] state={state} boss={bossActive} | heap~{ramGuard.LastHeapMb}MiB " +
                $"(trims={ramGuard.SoftPressureTrims}, bgGC={ramGuard.NonBlockingGcRuns}, menuLOH={ramGuard.MenuLohCompactions}) | " +
                $"prtBlk={particlesBlocked}/{particlesTrimmed} mbBlk={scalBlocked} afterImgOff={afterimagesOffCount} " +
                $"dogO1={dogZeroLinqCalls} seaPrism={seaPrismSkips} wormSmk={wormSmokeSkips} " +
                $"infFx={leanInfFxBlocked}/{leanInfFluidSkips} " +
                $"skySkip={visualStripper.SkiesSkipped} hazeSkip={visualStripper.HazeDrawsSkipped} goreBlk={visualStripper.GoresBlocked}");
        }
    }

    // =========================================================================
    // Lean Self-Contained Calamity Hooks (Only when AIO 1 & UO are OFF)
    // =========================================================================
    private void InstallLeanSelfContainedCalamityHooks(Assembly calAsm)
    {
        BindReadOnlyParticleAndMetaballRefs(calAsm);

        int prtHooks = InstallLeanParticleGate(calAsm);
        int mbHooks = InstallLeanScalArenaGate(calAsm);
        int aiHooks = cfg.ForceAfterimagesOff ? InstallLeanAfterimageOff(calAsm) : 0;
        int dogHooks = InstallLeanDoGZeroLinq(calAsm) ? 1 : 0;
        int smokeHooks = InstallLeanWormSmokeSkip(calAsm);
        int prismHooks = InstallLeanSeaPrismIdleSkip(calAsm);
        int infHooks = InstallLeanInfernumStrip();

        int sum = prtHooks + mbHooks + aiHooks + dogHooks + smokeHooks + prismHooks + infHooks;
        if (sum > 0)
            patchHealth.RecordActive("LeLeanCalHooks", sum, $"p={prtHooks},mb={mbHooks},ai={aiHooks},dog={dogHooks},smk={smokeHooks},sp={prismHooks},inf={infHooks}");
        else
            patchHealth.RecordAutoDisabled("LeLeanCalHooks", "no_targets");
    }

    private void BindReadOnlyParticleAndMetaballRefs(Assembly calAsm)
    {
        try
        {
            Type? handlerType = calAsm.GetType("CalamityMod.Particles.GeneralParticleHandler", throwOnError: false);
            Type? particleType = calAsm.GetType("CalamityMod.Particles.Particle", throwOnError: false);
            if (handlerType is not null && particleType is not null)
            {
                getActiveParticles = CompileStaticListGetter(handlerType, "activeParticles")
                    ?? CompileStaticListGetter(handlerType, "particles");
                getParticleImportant = CompileMemberGetter<bool>(particleType, "Important");
                getParticlePosition = CompileMemberGetter<Vector2>(particleType, "Position");
            }
        }
        catch { }

        try
        {
            Type? mgrType = calAsm.GetType("CalamityMod.Graphics.Metaballs.MetaballManager", throwOnError: false);
            IList? metaballs = mgrType?.GetField("metaballs", AnyFlags)?.GetValue(null) as IList;
            if (metaballs is not null)
            {
                for (int i = 0; i < metaballs.Count; i++)
                {
                    object? mb = metaballs[i];
                    if (mb is null)
                        continue;

                    Type mbType = mb.GetType();
                    Func<IList?>? listGetter = FindMetaballListGetter(mbType, mb);
                    if (listGetter is null)
                        continue;

                    bool isScal = string.Equals(mbType.FullName, "CalamityMod.Graphics.Metaballs.ScalArenaMetaball", StringComparison.Ordinal);
                    if (isScal)
                    {
                        getScalArenaParticles = listGetter;
                        Type? nestedP = mbType.GetNestedType("Particle", AnyFlags);
                        if (nestedP is not null)
                            getScalParticleSize = CompileMemberGetter<float>(nestedP, "Size");
                    }

                    metaballPools.Add(new MetaballPool(listGetter, isScal));
                }
            }
        }
        catch { }
    }

    private int InstallLeanParticleGate(Assembly calAsm)
    {
        int hooked = 0;
        try
        {
            Type? handlerType = calAsm.GetType("CalamityMod.Particles.GeneralParticleHandler", throwOnError: false);
            Type? particleType = calAsm.GetType("CalamityMod.Particles.Particle", throwOnError: false);
            if (handlerType is null || particleType is null)
                return 0;

            MethodInfo[] methods = handlerType.GetMethods(AnyFlags);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (!m.IsStatic || m.ReturnType != typeof(void) || m.Name != "SpawnParticle")
                    continue;

                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 0 || !particleType.IsAssignableFrom(ps[0].ParameterType))
                    continue;

                try
                {
                    if (ps.Length == 3 && ps[1].ParameterType == typeof(bool))
                    {
                        Type p0 = ps[0].ParameterType;
                        Type p2 = ps[2].ParameterType;
                        MethodInfo closed = typeof(AioCalamityLePatch)
                            .GetMethod(nameof(OnLeanSpawnParticle3), BindingFlags.Static | BindingFlags.NonPublic)!
                            .MakeGenericMethod(p0, p2);
                        Type origType = typeof(Action<,,>).MakeGenericType(p0, typeof(bool), p2);
                        Type hookType = typeof(Action<,,,>).MakeGenericType(origType, p0, typeof(bool), p2);
                        leanHooks.Add(RuntimeHookHelper.Create(m, Delegate.CreateDelegate(hookType, closed)));
                        hooked++;
                    }
                    else if (ps.Length == 2 && ps[1].ParameterType == typeof(bool))
                    {
                        Type p0 = ps[0].ParameterType;
                        MethodInfo closed = typeof(AioCalamityLePatch)
                            .GetMethod(nameof(OnLeanSpawnParticle2), BindingFlags.Static | BindingFlags.NonPublic)!
                            .MakeGenericMethod(p0);
                        Type origType = typeof(Action<,>).MakeGenericType(p0, typeof(bool));
                        Type hookType = typeof(Action<,,>).MakeGenericType(origType, p0, typeof(bool));
                        leanHooks.Add(RuntimeHookHelper.Create(m, Delegate.CreateDelegate(hookType, closed)));
                        hooked++;
                    }
                    else if (ps.Length == 1)
                    {
                        Type p0 = ps[0].ParameterType;
                        MethodInfo closed = typeof(AioCalamityLePatch)
                            .GetMethod(nameof(OnLeanSpawnParticle1), BindingFlags.Static | BindingFlags.NonPublic)!
                            .MakeGenericMethod(p0);
                        Type origType = typeof(Action<>).MakeGenericType(p0);
                        Type hookType = typeof(Action<,>).MakeGenericType(origType, p0);
                        leanHooks.Add(RuntimeHookHelper.Create(m, Delegate.CreateDelegate(hookType, closed)));
                        hooked++;
                    }
                }
                catch { }
            }
        }
        catch { }

        return hooked;
    }

    private int InstallLeanScalArenaGate(Assembly calAsm)
    {
        try
        {
            Type? scalType = calAsm.GetType("CalamityMod.Graphics.Metaballs.ScalArenaMetaball", throwOnError: false);
            if (scalType is null)
                return 0;

            if (getScalArenaParticles is null)
                getScalArenaParticles = CompileStaticListGetter(scalType, "Particles");

            MethodInfo? spawn = scalType.GetMethod(
                "SpawnParticle",
                AnyFlags,
                null,
                new[] { typeof(Vector2), typeof(Vector2), typeof(float) },
                null);
            if (spawn is null || !spawn.IsStatic || spawn.ReturnType == typeof(void) || spawn.ReturnType.IsValueType)
                return 0;

            Type retType = spawn.ReturnType;
            if (getScalParticleSize is null)
                getScalParticleSize = CompileMemberGetter<float>(retType, "Size");

            ConstructorInfo? ctor3 = retType.GetConstructor(AnyFlags, null, new[] { typeof(Vector2), typeof(Vector2), typeof(float) }, null);
            dummyScalParticle = ctor3 is not null
                ? ctor3.Invoke(new object[] { default(Vector2), default(Vector2), 0f })
                : Activator.CreateInstance(retType, nonPublic: true);

            if (dummyScalParticle is null)
                return 0;

            MethodInfo closed = typeof(AioCalamityLePatch)
                .GetMethod(nameof(OnLeanScalArenaSpawn), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(retType);
            Type origType = typeof(Func<,,,>).MakeGenericType(typeof(Vector2), typeof(Vector2), typeof(float), retType);
            Type hookType = typeof(Func<,,,,>).MakeGenericType(origType, typeof(Vector2), typeof(Vector2), typeof(float), retType);
            leanHooks.Add(RuntimeHookHelper.Create(spawn, Delegate.CreateDelegate(hookType, closed)));
            return 1;
        }
        catch
        {
            return 0;
        }
    }

    private int InstallLeanAfterimageOff(Assembly calAsm)
    {
        int hooked = 0;
        try
        {
            Type? utilsType = calAsm.GetType("CalamityMod.CalamityUtils", throwOnError: false);
            if (utilsType is null)
                return 0;

            MethodInfo? centered = utilsType.GetMethod(
                "DrawAfterimagesCentered",
                StaticAny,
                null,
                new[] { typeof(Projectile), typeof(int), typeof(Color), typeof(int), typeof(Texture2D), typeof(bool), typeof(bool), typeof(int) },
                null);
            if (centered is not null && centered.ReturnType == typeof(void))
            {
                leanHooks.Add(RuntimeHookHelper.Create(centered, (HookDrawAfterimagesCentered)OnLeanAfterimagesCentered));
                hooked++;
            }

            MethodInfo? fromEdge = utilsType.GetMethod(
                "DrawAfterimagesFromEdge",
                StaticAny,
                null,
                new[] { typeof(Projectile), typeof(int), typeof(Color), typeof(Texture2D) },
                null);
            if (fromEdge is not null && fromEdge.ReturnType == typeof(void))
            {
                leanHooks.Add(RuntimeHookHelper.Create(fromEdge, (HookDrawAfterimagesFromEdge)OnLeanAfterimagesFromEdge));
                hooked++;
            }
        }
        catch { }

        return hooked;
    }

    private bool InstallLeanDoGZeroLinq(Assembly calAsm)
    {
        try
        {
            Type? dogVis = calAsm.GetType("CalamityMod.Systems.Graphic.DoGVisualsManager", throwOnError: false);
            Type? mbMgr = calAsm.GetType("CalamityMod.Graphics.Metaballs.MetaballManager", throwOnError: false);
            Type? mbBase = calAsm.GetType("CalamityMod.Graphics.Metaballs.Metaball", throwOnError: false);
            Type? dogMb = calAsm.GetType("CalamityMod.Graphics.Metaballs.DoGDistortionMetaball", throwOnError: false);
            if (dogVis is null || mbMgr is null || mbBase is null || dogMb is null)
                return false;

            MethodInfo? fgGetter = dogVis.GetProperty("ShouldDrawToForegroundTarget", StaticAny)?.GetGetMethod(true);
            FieldInfo? mbListField = mbMgr.GetField("metaballs", StaticAny);
            PropertyInfo? anyProp = mbBase.GetProperty("AnythingToDraw", InstanceAny);
            if (fgGetter is null || fgGetter.ReturnType != typeof(bool) || mbListField is null || anyProp is null)
                return false;

            getMetaballsList = Expression.Lambda<Func<IList?>>(Expression.TypeAs(Expression.Field(null, mbListField), typeof(IList))).Compile();
            ParameterExpression pM = Expression.Parameter(typeof(object), "m");
            getMetaballAnythingToDraw = Expression.Lambda<Func<object, bool>>(
                Expression.Property(Expression.Convert(pM, mbBase), anyProp), pM).Compile();
            dogDistortionMbType = dogMb;

            leanHooks.Add(RuntimeHookHelper.Create(fgGetter, (Func<Func<bool>, bool>)OnLeanDoGShouldDrawForeground));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private int InstallLeanWormSmokeSkip(Assembly calAsm)
    {
        int hooked = 0;
        try
        {
            Type? setType = calAsm.GetType("CalamityMod.Graphics.BaseParticleSet", throwOnError: false);
            thanatosSmokeSetType = calAsm.GetType("CalamityMod.Graphics.ThanatosSmokeParticleSet", throwOnError: false);
            if (setType is null)
                return 0;

            MethodInfo? drawSet = setType.GetMethod("DrawSet", InstanceAny, null, new[] { typeof(Vector2) }, null);
            if (drawSet is not null && drawSet.ReturnType == typeof(void))
            {
                MethodInfo closed = typeof(AioCalamityLePatch)
                    .GetMethod(nameof(OnLeanDrawParticleSet), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(setType);
                Type origType = typeof(Action<,>).MakeGenericType(setType, typeof(Vector2));
                Type hookType = typeof(Action<,,>).MakeGenericType(origType, setType, typeof(Vector2));
                leanHooks.Add(RuntimeHookHelper.Create(drawSet, Delegate.CreateDelegate(hookType, closed)));
                hooked++;
            }

            MethodInfo? update = setType.GetMethod("Update", InstanceAny, null, Type.EmptyTypes, null);
            if (update is not null && update.ReturnType == typeof(void))
            {
                MethodInfo closed = typeof(AioCalamityLePatch)
                    .GetMethod(nameof(OnLeanUpdateParticleSet), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(setType);
                Type origType = typeof(Action<>).MakeGenericType(setType);
                Type hookType = typeof(Action<,>).MakeGenericType(origType, setType);
                leanHooks.Add(RuntimeHookHelper.Create(update, Delegate.CreateDelegate(hookType, closed)));
                hooked++;
            }
        }
        catch { }

        return hooked;
    }

    private int InstallLeanSeaPrismIdleSkip(Assembly calAsm)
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

                    MethodInfo closed = typeof(AioCalamityLePatch)
                        .GetMethod(nameof(OnLeanDrawSeaPrismsAndCrystals), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(spType, origDelType);
                    Type origType = typeof(Action<,,,,,,>).MakeGenericType(spType, origDelType, typeof(Main), typeof(bool), typeof(bool), typeof(bool), typeof(int));
                    Type hookType = typeof(Action<,,,,,,,>).MakeGenericType(origType, spType, origDelType, typeof(Main), typeof(bool), typeof(bool), typeof(bool), typeof(int));
                    leanHooks.Add(RuntimeHookHelper.Create(m, Delegate.CreateDelegate(hookType, closed)));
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
                        Expression.Invoke(Expression.Convert(dP, origDelType), mP), dP, mP).Compile();

                    MethodInfo closed = typeof(AioCalamityLePatch)
                        .GetMethod(nameof(OnLeanDrawSeaPrismWalls), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(spType, origDelType);
                    Type origType = typeof(Action<,,>).MakeGenericType(spType, origDelType, typeof(Main));
                    Type hookType = typeof(Action<,,,>).MakeGenericType(origType, spType, origDelType, typeof(Main));
                    leanHooks.Add(RuntimeHookHelper.Create(m, Delegate.CreateDelegate(hookType, closed)));
                    hooked++;
                }
            }
        }
        catch { }

        return hooked;
    }

    // ==================== LEAN DETOURS ====================

    private static void OnLeanSpawnParticle3<TParticle, TLayer>(Action<TParticle, bool, TLayer> orig, TParticle particle, bool pixelate, TLayer layer)
        where TParticle : class
    {
        AioCalamityLePatch? opt = instance;
        if (opt is not null && opt.ShouldBlockLeanParticle(particle))
            return;
        orig(particle, pixelate, layer);
    }

    private static void OnLeanSpawnParticle2<TParticle>(Action<TParticle, bool> orig, TParticle particle, bool pixelate)
        where TParticle : class
    {
        AioCalamityLePatch? opt = instance;
        if (opt is not null && opt.ShouldBlockLeanParticle(particle))
            return;
        orig(particle, pixelate);
    }

    private static void OnLeanSpawnParticle1<TParticle>(Action<TParticle> orig, TParticle particle)
        where TParticle : class
    {
        AioCalamityLePatch? opt = instance;
        if (opt is not null && opt.ShouldBlockLeanParticle(particle))
            return;
        orig(particle);
    }

    private bool ShouldBlockLeanParticle(object? particle)
    {
        if (!installed || particle is null || Main.gameMenu || Main.dedServ)
            return false;

        // Important boss telegraphs ALWAYS pass 100%!
        if (getParticleImportant is not null)
        {
            try
            {
                if (getParticleImportant(particle))
                    return false;
            }
            catch { }
        }

        int budget = cfg.EffectiveParticleBudget(liveThermalState);
        IList? list = getActiveParticles?.Invoke();
        if (list is not null && list.Count >= budget)
        {
            particlesBlocked++;
            return true;
        }

        if (getParticlePosition is not null)
        {
            Vector2 pos = getParticlePosition(particle);
            float margin = cfg.CullMarginPx;
            if (pos.X < Main.screenPosition.X - margin ||
                pos.X > Main.screenPosition.X + Main.screenWidth + margin ||
                pos.Y < Main.screenPosition.Y - margin ||
                pos.Y > Main.screenPosition.Y + Main.screenHeight + margin)
            {
                particlesBlocked++;
                return true;
            }
        }

        int keep = cfg.EffectiveParticleKeepPercent(liveThermalState);
        if (keep < 100)
        {
            particleCredit += keep;
            if (particleCredit < 100)
            {
                particlesBlocked++;
                return true;
            }
            particleCredit -= 100;
        }

        return false;
    }

    private static TParticle OnLeanScalArenaSpawn<TParticle>(
        Func<Vector2, Vector2, float, TParticle> orig,
        Vector2 position,
        Vector2 velocity,
        float size)
        where TParticle : class
    {
        AioCalamityLePatch? opt = instance;
        if (opt is not null && opt.installed && !Main.gameMenu && !Main.dedServ)
        {
            // SCal's 4 solid arena border wall bars spawn with size <= 2f — ALWAYS preserve!
            if (size > 2.01f)
            {
                int cap = opt.cfg.EffectiveMetaballCap(opt.liveThermalState);
                IList? list = opt.getScalArenaParticles?.Invoke();
                if ((list is not null && list.Count >= cap) || opt.IsOutsideViewport(position, opt.cfg.CullMarginPx + 48f))
                {
                    if (opt.dummyScalParticle is TParticle scratch)
                    {
                        opt.scalBlocked++;
                        return scratch;
                    }
                }
            }
        }

        return orig(position, velocity, size);
    }

    private static void OnLeanAfterimagesCentered(
        OrigDrawAfterimagesCentered orig,
        Projectile proj, int mode, Color lightColor, int typeOneIncrement,
        Texture2D texture, bool drawCentered, bool shrink, int armorShaderToUse)
    {
        AioCalamityLePatch? opt = instance;
        if (opt is not null && opt.installed && opt.cfg.ForceAfterimagesOff && proj is not null && !Main.gameMenu)
        {
            opt.afterimagesOffCount++;
            orig(proj, -1, lightColor, typeOneIncrement, texture, drawCentered, shrink, armorShaderToUse);
            return;
        }

        orig(proj!, mode, lightColor, typeOneIncrement, texture, drawCentered, shrink, armorShaderToUse);
    }

    private static void OnLeanAfterimagesFromEdge(
        OrigDrawAfterimagesFromEdge orig,
        Projectile proj, int mode, Color lightColor, Texture2D texture)
    {
        AioCalamityLePatch? opt = instance;
        if (opt is not null && opt.installed && opt.cfg.ForceAfterimagesOff && proj is not null && !Main.gameMenu)
        {
            opt.afterimagesOffCount++;
            orig(proj, -1, lightColor, texture);
            return;
        }

        orig(proj!, mode, lightColor, texture);
    }

    private static bool OnLeanDoGShouldDrawForeground(Func<bool> orig)
    {
        AioCalamityLePatch? opt = instance;
        if (opt is null || !opt.installed || opt.dogFaulted ||
            opt.getMetaballsList is null || opt.getMetaballAnythingToDraw is null || opt.dogDistortionMbType is null)
        {
            return orig();
        }

        try
        {
            opt.dogZeroLinqCalls++;
            object? mb = opt.cachedDogMb;
            if (mb is null)
            {
                IList? list = opt.getMetaballsList();
                if (list is null) return false;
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
                if (mb is null) return false;
            }
            return opt.getMetaballAnythingToDraw(mb);
        }
        catch
        {
            opt.dogFaulted = true;
            return orig();
        }
    }

    private static void OnLeanDrawParticleSet<TSet>(Action<TSet, Vector2> orig, TSet set, Vector2 basePosition)
        where TSet : class
    {
        AioCalamityLePatch? opt = instance;
        if (opt is not null && opt.installed && !Main.gameMenu && set is not null)
        {
            if (opt.IsOutsideViewport(basePosition, opt.cfg.CullMarginPx + 140f) ||
                opt.cfg.IsExtreme3Gb ||
                opt.liveThermalState >= AioThermalGovernor.StateWarm ||
                (opt.thanatosSmokeSetType is not null && opt.thanatosSmokeSetType.IsInstanceOfType(set) && opt.liveBossActive))
            {
                opt.wormSmokeSkips++;
                return;
            }
        }
        orig(set!, basePosition);
    }

    private static void OnLeanUpdateParticleSet<TSet>(Action<TSet> orig, TSet set)
        where TSet : class
    {
        AioCalamityLePatch? opt = instance;
        if (opt is not null && opt.installed && !Main.gameMenu && set is not null)
        {
            if (opt.cfg.IsExtreme3Gb || opt.liveThermalState >= AioThermalGovernor.StateWarm || (Main.GameUpdateCount & 1u) != 0u)
            {
                opt.wormSmokeSkips++;
                return;
            }
        }
        orig(set!);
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
        if (!Main.gamePaused &&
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

        bool needSolid = seaPrismTileType >= 0;
        bool needNonSolid = seaPrismCrystalType >= 0 || medSeaPrismCrystalType >= 0;
        bool needWall = seaPrismWallType >= 0 || unsafeSeaPrismWallType >= 0;
        bool hasSolid = false, hasNonSolid = false, hasWall = false;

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
                        if (needSolid && tt == seaPrismTileType) { hasSolid = true; needSolid = false; }
                        else if (needNonSolid && (tt == seaPrismCrystalType || tt == medSeaPrismCrystalType)) { hasNonSolid = true; needNonSolid = false; }
                    }
                    if (needWall)
                    {
                        int wt = tile.WallType;
                        if (wt != 0 && (wt == seaPrismWallType || wt == unsafeSeaPrismWallType)) { hasWall = true; needWall = false; }
                    }
                    if (!needSolid && !needNonSolid && !needWall)
                        goto Done;
                }
            }
        }

    Done:
        seaPrismCacheTick = tick == 0 ? 1u : tick;
        seaPrismCacheX0 = sx0;
        seaPrismCacheY0 = sy0;
        seaPrismCacheX1 = sx1;
        seaPrismCacheY1 = sy1;
        seaPrismHasSolid = hasSolid;
        seaPrismHasNonSolid = hasNonSolid;
        seaPrismHasWall = hasWall;
    }

    private static void OnLeanDrawSeaPrismsAndCrystals<TSelf, TOrig>(
        Action<TSelf, TOrig, Main, bool, bool, bool, int> origHook,
        TSelf self, TOrig origDrawTiles, Main main,
        bool solidLayer, bool forRenderTargets, bool intoRenderTargets, int waterStyleOverride)
        where TSelf : class
        where TOrig : Delegate
    {
        AioCalamityLePatch? opt = instance;
        if (opt is not null && opt.installed && !Main.gameMenu && opt.invokeSeaPrismDrawTilesOrig is not null)
        {
            opt.EnsureSeaPrismViewportCache();
            bool hasTarget = solidLayer ? opt.seaPrismHasSolid : opt.seaPrismHasNonSolid;
            if (!hasTarget)
            {
                opt.seaPrismSkips++;
                opt.invokeSeaPrismDrawTilesOrig(origDrawTiles, main, solidLayer, forRenderTargets, intoRenderTargets, waterStyleOverride);
                return;
            }
        }

        origHook(self, origDrawTiles, main, solidLayer, forRenderTargets, intoRenderTargets, waterStyleOverride);
    }

    private static void OnLeanDrawSeaPrismWalls<TSelf, TOrig>(
        Action<TSelf, TOrig, Main> origHook,
        TSelf self, TOrig origDrawWalls, Main main)
        where TSelf : class
        where TOrig : Delegate
    {
        AioCalamityLePatch? opt = instance;
        if (opt is not null && opt.installed && !Main.gameMenu && opt.invokeSeaPrismDrawWallsOrig is not null)
        {
            opt.EnsureSeaPrismViewportCache();
            if (!opt.seaPrismHasWall)
            {
                opt.seaPrismSkips++;
                opt.invokeSeaPrismDrawWallsOrig(origDrawWalls, main);
                return;
            }
        }

        origHook(self, origDrawWalls, main);
    }

    // ==================== PERIODIC BUDGET & RAM TRIM ====================

    private void EnforceLeanBudgets(int state)
    {
        TrimParticlesToBudget(cfg.EffectiveParticleBudget(state));
        TrimMetaballsToBudget(cfg.EffectiveMetaballCap(state));
    }

    private void TrimCalamityPoolsUnderRamPressure()
    {
        TrimParticlesToBudget(Math.Max(20, cfg.MaxCalamityParticles / 2));
        TrimMetaballsToBudget(Math.Max(16, cfg.MaxMetaballs / 2));
    }

    private void TrimParticlesToBudget(int budget)
    {
        IList? list = getActiveParticles?.Invoke();
        if (list is null || list.Count <= budget)
            return;

        for (int i = list.Count - 1; i >= 0 && list.Count > budget; i--)
        {
            object? p = list[i];
            if (p is null)
            {
                list.RemoveAt(i);
                continue;
            }
            if (getParticleImportant is not null)
            {
                try { if (getParticleImportant(p)) continue; }
                catch { }
            }
            list.RemoveAt(i);
            particlesTrimmed++;
        }
    }

    private void TrimMetaballsToBudget(int cap)
    {
        for (int m = 0; m < metaballPools.Count; m++)
        {
            MetaballPool pool = metaballPools[m];
            IList? list = pool.GetList();
            if (list is null || list.Count <= cap)
                continue;

            for (int i = list.Count - 1; i >= 0 && list.Count > cap; i--)
            {
                object? item = list[i];
                if (pool.IsScalArena && item is not null && getScalParticleSize is not null)
                {
                    try
                    {
                        if (getScalParticleSize(item) <= 2.01f)
                            continue;
                    }
                    catch { }
                }
                list.RemoveAt(i);
            }
        }
    }

    private bool IsOutsideViewport(Vector2 pos, float margin)
    {
        return pos.X < Main.screenPosition.X - margin ||
               pos.X > Main.screenPosition.X + Main.screenWidth + margin ||
               pos.Y < Main.screenPosition.Y - margin ||
               pos.Y > Main.screenPosition.Y + Main.screenHeight + margin;
    }

    // ==================== REFLECTION HELPERS ====================

    private static Func<IList?>? CompileStaticListGetter(Type type, string name)
    {
        FieldInfo? f = type.GetField(name, StaticAny);
        if (f is not null && typeof(IList).IsAssignableFrom(f.FieldType))
            return Expression.Lambda<Func<IList?>>(Expression.TypeAs(Expression.Field(null, f), typeof(IList))).Compile();

        PropertyInfo? p = type.GetProperty(name, StaticAny);
        if (p is not null && p.CanRead && typeof(IList).IsAssignableFrom(p.PropertyType))
            return Expression.Lambda<Func<IList?>>(Expression.TypeAs(Expression.Property(null, p), typeof(IList))).Compile();

        return null;
    }

    private static Func<IList?>? FindMetaballListGetter(Type mbType, object inst)
    {
        PropertyInfo? prop = mbType.GetProperty("Particles", AnyFlags);
        if (prop is not null && prop.CanRead && typeof(IList).IsAssignableFrom(prop.PropertyType))
            return () => prop.GetValue(prop.GetGetMethod(true)?.IsStatic == true ? null : inst) as IList;

        FieldInfo? field = mbType.GetField("Particles", AnyFlags);
        if (field is not null && typeof(IList).IsAssignableFrom(field.FieldType))
            return () => field.GetValue(field.IsStatic ? null : inst) as IList;

        return null;
    }

    private static Func<object, T>? CompileMemberGetter<T>(Type ownerType, string name)
    {
        FieldInfo? f = ownerType.GetField(name, InstanceAny);
        if (f is not null && f.FieldType == typeof(T))
        {
            ParameterExpression p = Expression.Parameter(typeof(object), "o");
            return Expression.Lambda<Func<object, T>>(Expression.Field(Expression.Convert(p, ownerType), f), p).Compile();
        }

        PropertyInfo? pr = ownerType.GetProperty(name, InstanceAny);
        if (pr is not null && pr.CanRead && pr.PropertyType == typeof(T))
        {
            ParameterExpression p = Expression.Parameter(typeof(object), "o");
            return Expression.Lambda<Func<object, T>>(Expression.Property(Expression.Convert(p, ownerType), pr), p).Compile();
        }

        return null;
    }

    // ==================== LEAN INFERNUM STRIP (STANDALONE-LEC ONLY) ====================

    private int InstallLeanInfernumStrip()
    {
        Assembly? infAsm = AioCompanion.TryFindModAssembly("InfernumMode");
        if (infAsm is null)
            return 0;

        int hooked = 0;

        // 1. InfernumConfig lock (ReducedGraphicsConfig=true, FlashbangOverlays=false)
        try
        {
            Type? cfgType = infAsm.GetType("InfernumMode.Core.InfernumConfig", throwOnError: false);
            if (cfgType is not null)
            {
                leanInfCfgObj = cfgType.GetProperty("Instance", StaticAny)?.GetValue(null)
                    ?? cfgType.GetField("Instance", StaticAny)?.GetValue(null);
                if (leanInfCfgObj is not null)
                {
                    leanInfReducedMem = (MemberInfo?)cfgType.GetProperty("ReducedGraphicsConfig", InstanceAny)
                        ?? cfgType.GetField("ReducedGraphicsConfig", InstanceAny);
                    leanInfFlashMem = (MemberInfo?)cfgType.GetProperty("FlashbangOverlays", InstanceAny)
                        ?? cfgType.GetField("FlashbangOverlays", InstanceAny);

                    if (TryReadBoolMember(leanInfReducedMem, leanInfCfgObj, out bool rg))
                    {
                        leanInfOrigReduced = rg;
                        leanInfHasOrigReduced = true;
                    }
                    if (TryReadBoolMember(leanInfFlashMem, leanInfCfgObj, out bool fb))
                    {
                        leanInfOrigFlash = fb;
                        leanInfHasOrigFlash = true;
                    }
                    ApplyLeanInfernumConfig();
                }
            }
        }
        catch { }

        // 2. ScreenEffectSystem full-screen blur/flash skips (3 hooks)
        try
        {
            Type? fxType = infAsm.GetType("InfernumMode.Common.Graphics.ScreenEffects.ScreenEffectSystem", throwOnError: false)
                ?? infAsm.GetType("InfernumMode.Core.GlobalInstances.Systems.ScreenEffectSystem", throwOnError: false);
            if (fxType is not null)
            {
                MethodInfo? blurM = fxType.GetMethod("SetBlurEffect", StaticAny, null, new[] { typeof(Vector2), typeof(float), typeof(int) }, null);
                if (blurM is not null && blurM.ReturnType == typeof(void))
                {
                    leanHooks.Add(RuntimeHookHelper.Create(blurM, (Action<Action<Vector2, float, int>, Vector2, float, int>)OnLeanInfernumBlurOrFlash));
                    hooked++;
                }

                MethodInfo? flashM = fxType.GetMethod("SetFlashEffect", StaticAny, null, new[] { typeof(Vector2), typeof(float), typeof(int) }, null);
                if (flashM is not null && flashM.ReturnType == typeof(void))
                {
                    leanHooks.Add(RuntimeHookHelper.Create(flashM, (Action<Action<Vector2, float, int>, Vector2, float, int>)OnLeanInfernumBlurOrFlash));
                    hooked++;
                }

                MethodInfo? anyM = fxType.GetMethod("AnyBlurOrFlashActive", StaticAny, null, Type.EmptyTypes, null);
                if (anyM is not null && anyM.ReturnType == typeof(bool))
                {
                    leanHooks.Add(RuntimeHookHelper.Create(anyM, (Func<Func<bool>, bool>)OnLeanInfernumAnyBlurOrFlash));
                    hooked++;
                }
            }
        }
        catch { }

        // 3. FluidSimulatorManagementSystem.UpdateFields SCal Phase-4 leak fix (1 hook)
        try
        {
            Mod? calMod = AioCompanion.TryFindMod("CalamityMod");
            if (calMod is not null && calMod.TryFind<ModNPC>("SupremeCalamitas", out ModNPC? scal) && scal is not null)
                leanInfScalNpcType = scal.Type;

            Type? fluidType = infAsm.GetType("InfernumMode.Common.Graphics.Fluids.FluidSimulatorManagementSystem", throwOnError: false);
            MethodInfo? updM = fluidType?.GetMethod("UpdateFields", StaticAny, null, new[] { typeof(GameTime) }, null);
            if (updM is not null && updM.ReturnType == typeof(void) && leanInfScalNpcType >= 0)
            {
                leanHooks.Add(RuntimeHookHelper.Create(updM, (Action<Action<GameTime>, GameTime>)OnLeanInfernumFluidUpdate));
                hooked++;
            }
        }
        catch { }

        return hooked;
    }

    private void ApplyLeanInfernumConfig()
    {
        if (leanInfCfgObj is null || Main.gameMenu)
            return;

        if (leanInfReducedMem is not null)
        {
            try { WriteBoolMember(leanInfReducedMem, leanInfCfgObj, true); } catch { }
        }
        if (leanInfFlashMem is not null)
        {
            try { WriteBoolMember(leanInfFlashMem, leanInfCfgObj, false); } catch { }
        }
        leanInfCfgApplied = true;
    }

    private void RestoreLeanInfernumConfig()
    {
        if (leanInfCfgObj is not null && leanInfCfgApplied)
        {
            if (leanInfHasOrigReduced && leanInfReducedMem is not null)
            {
                try { WriteBoolMember(leanInfReducedMem, leanInfCfgObj, leanInfOrigReduced); } catch { }
            }
            if (leanInfHasOrigFlash && leanInfFlashMem is not null)
            {
                try { WriteBoolMember(leanInfFlashMem, leanInfCfgObj, leanInfOrigFlash); } catch { }
            }
        }
        leanInfCfgApplied = false;
    }

    private static void OnLeanInfernumBlurOrFlash(Action<Vector2, float, int> orig, Vector2 center, float intensity, int lifetime)
    {
        AioCalamityLePatch? opt = instance;
        if (opt is not null && opt.installed && !Main.gameMenu)
        {
            opt.leanInfFxBlocked++;
            return;
        }
        orig(center, intensity, lifetime);
    }

    private static bool OnLeanInfernumAnyBlurOrFlash(Func<bool> orig)
    {
        AioCalamityLePatch? opt = instance;
        if (opt is not null && opt.installed && !Main.gameMenu)
        {
            opt.leanInfFxBlocked++;
            return false;
        }
        return orig();
    }

    private static void OnLeanInfernumFluidUpdate(Action<GameTime> orig, GameTime gt)
    {
        AioCalamityLePatch? opt = instance;
        if (opt is not null && opt.installed && opt.leanInfScalNpcType >= 0)
        {
            if (Main.gameMenu)
            {
                opt.leanInfFluidSkips++;
                return;
            }

            bool scalPhase4 = false;
            NPC[]? npcs = Main.npc;
            if (npcs is not null)
            {
                int lim = Math.Min(Main.maxNPCs, npcs.Length);
                int target = opt.leanInfScalNpcType;
                for (int i = 0; i < lim; i++)
                {
                    NPC? n = npcs[i];
                    if (n is not null && n.active && n.type == target)
                    {
                        scalPhase4 = n.lifeMax <= 0 || n.life < n.lifeMax * 0.31f;
                        break;
                    }
                }
            }

            if (!scalPhase4)
            {
                opt.leanInfFluidSkips++;
                return;
            }
        }
        orig(gt);
    }

    private static bool TryReadBoolMember(MemberInfo? m, object? target, out bool val)
    {
        val = false;
        if (m is null || target is null) return false;
        try
        {
            object? raw = m is PropertyInfo p && p.CanRead ? p.GetValue(target) : (m is FieldInfo f ? f.GetValue(target) : null);
            if (raw is bool b) { val = b; return true; }
        }
        catch { }
        return false;
    }

    private static void WriteBoolMember(MemberInfo m, object target, bool val)
    {
        if (m is PropertyInfo p && p.CanWrite && p.PropertyType == typeof(bool))
            p.SetValue(target, val);
        else if (m is FieldInfo f && !f.IsInitOnly && f.FieldType == typeof(bool))
            f.SetValue(target, val);
    }

    public void Dispose()
    {
        installed = false;
        if (ReferenceEquals(instance, this))
            instance = null;

        RestoreLeanInfernumConfig();

        if (ownsSharedCalamityHooks)
        {
            ownsSharedCalamityHooks = false;
            AioHubSchema.SetCrossFlag(AioHubSchema.FlagCalamityLeOwnsSharedHooks, false);
        }

        if (publishedLeFlags)
        {
            publishedLeFlags = false;
            AioHubSchema.SetCrossFlag(AioHubSchema.FlagLowEndCalamityActive, false);
            if (!AioHubSchema.IsLowEndFargoActive && !AioHubSchema.IsLowEndWotgActive)
                AioHubSchema.SetCrossFlag(AioHubSchema.FlagDisablePreload, false);
        }

        hubClient.Dispose();

        for (int i = leanHooks.Count - 1; i >= 0; i--)
        {
            try { leanHooks[i].Dispose(); } catch { }
        }
        leanHooks.Clear();
        metaballPools.Clear();

        visualStripper.Reset();
        ramGuard.Reset();
        patchHealth.Reset();
        companion.Reset();

        getActiveParticles = null;
        getParticleImportant = null;
        getParticlePosition = null;
        getScalArenaParticles = null;
        getScalParticleSize = null;
        dummyScalParticle = null;
        getMetaballsList = null;
        dogDistortionMbType = null;
        getMetaballAnythingToDraw = null;
        cachedDogMb = null;
        dogFaulted = false;
        thanatosSmokeSetType = null;
        invokeSeaPrismDrawTilesOrig = null;
        invokeSeaPrismDrawWallsOrig = null;
        seaPrismTileType = -1;
        seaPrismCrystalType = -1;
        medSeaPrismCrystalType = -1;
        seaPrismWallType = -1;
        unsafeSeaPrismWallType = -1;
        seaPrismCacheTick = 0;
        leanInfCfgObj = null;
        leanInfReducedMem = null;
        leanInfFlashMem = null;
        leanInfHasOrigReduced = false;
        leanInfHasOrigFlash = false;
        leanInfScalNpcType = -1;
        leanInfFxBlocked = 0;
        leanInfFluidSkips = 0;
        lastLogTick = 0;
    }
}
