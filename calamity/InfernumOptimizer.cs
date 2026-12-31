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
using Terraria.ID;
using Terraria.ModLoader;

namespace Dimensity8300AIO.Calamity;

/// <summary>
/// Weak-referenced InfernumMode deep optimizer inside AIO 1 (zero hard dependency, 0 hooks when
/// InfernumMode is absent or UltraOptimizer is loaded):
/// 1. InfernumConfig live sync (ReducedGraphicsConfig + FlashbangOverlays, 100% restored on menu/Dispose).
/// 2. FluidSimulatorManagementSystem.UpdateFields SCal 14-RT-swap/frame RGBA32F GPU leak fix.
/// 3. HellLavaBackgroundSystem.DrawSpecialLava >= 0f LINQ-allocation bug fix.
/// 4. ScreenEffectSystem full-screen Gaussian blur &amp; flashbang guards (3 hooks).
/// 5. PixelationRenderTargetManager lossless empty-layer skip (2 hooks).
/// 6. WaterScene &amp; DrawerManager.PrepareDrawerTargets lossless idle skip (2 hooks).
/// 7. ShadowIllusionDrawSystem.PrepareShadowTargets lossless idle skip (1 hook).
/// 8. ScreenOverlaysSystem (DrawAboveWaterProjectiles &amp; DrawSpecializedProjectileGroups) idle skips (2 hooks).
/// 9. Utilities.DrawBloomLineTelegraph lossless off-screen &amp; zero-opacity cull (1 hook).
/// 10. PrimitiveTrailCopy.GetTrailPoints O(N^2) lazy-LINQ -> O(N) pooled List buffer (1 hook).
/// Explicitly NEVER hooks CreateMetaballsFromTexture so Launcher MobilePerfLazyTex stays untouched.
/// All detours use closed static generic delegates (100% MonoMod v25.4 &amp; Android AOT safe).
/// </summary>
internal sealed class InfernumOptimizer
{
    private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceDecl = InstanceAny | BindingFlags.DeclaredOnly;

    private static InfernumOptimizer? activeInstance;

    private readonly List<IDisposable> hooks = new();
    private readonly List<Action> bridgeCleanups = new();

    private bool active;
    private bool infernumDetected;
    private bool yieldedToUO;
    private string optMode = "auto"; // auto, aggressive, off
    private bool isUltraOrLowEnd;
    private bool lowEndStacked;
    private int liveThermalState = AioThermalGovernor.StateCool;
    private bool liveBossActive;

    // 1. InfernumConfig live sync
    private object? infernumCfgObj;
    private MemberInfo? reducedGfxMember;
    private MemberInfo? flashbangMember;
    private bool hasOrigReducedGfx;
    private bool origReducedGfx;
    private bool hasOrigFlashbang;
    private bool origFlashbang;
    private bool cfgApplied;
    private bool lastAppliedReduced;

    // 2. FluidSimulatorManagementSystem (SCal permanent RGBA32F leak fix)
    private int scalNpcType = -1;
    private Action<bool>? setFireDrawerShouldUpdate;

    // 3. WaterScene & DrawerManager
    private object? waterSceneInstance;
    private Type? waterSceneType;
    private Func<bool>? getWaterMetaballShouldRender;

    // 4. ShadowIllusionDrawSystem
    private int shadowProjType1 = -1;
    private int shadowProjType2 = -1;
    private int shadowProjType3 = -1;
    private Action<bool>? setShadowProjsExist;
    private uint shadowScanTick = uint.MaxValue;
    private bool shadowScanHasAny;

    // 5. ScreenOverlaysSystem
    private bool[]? aboveWaterProjTypes;
    private bool[]? specializedProjTypes;
    private uint overlayScanTick = uint.MaxValue;
    private bool overlayHasAboveWater;
    private bool overlayHasSpecialized;

    // 6. PrimitiveTrailCopy reusable scratch
    private readonly List<Vector2> trailScratch = new(64);
    private bool trailScratchInUse;

    internal bool InfernumDetected => infernumDetected;
    internal bool YieldedToUO => yieldedToUO;
    internal int HookCount => hooks.Count;

    internal int BlurFlashBlocked { get; private set; }
    internal int FluidLeakSkips { get; private set; }
    internal int HellLavaSkips { get; private set; }
    internal int PixelationSkips { get; private set; }
    internal int DrawerIdleSkips { get; private set; }
    internal int ShadowIdleSkips { get; private set; }
    internal int OverlayIdleSkips { get; private set; }
    internal int TelegraphCulled { get; private set; }
    internal int TrailBuffered { get; private set; }

    internal void Bind(CalamityModuleConfig cfg, AioCompanion companion, AioPatchHealth health)
    {
        Reset();
        optMode = cfg.InfernumOptMode;
        isUltraOrLowEnd = cfg.IsUltra || cfg.IsLowEnd;

        Mod? infMod = AioCompanion.TryFindMod("InfernumMode");
        Assembly? infAsm = infMod?.Code ?? AioCompanion.TryFindModAssembly("InfernumMode");
        if (infAsm is null)
        {
            infernumDetected = false;
            return;
        }

        infernumDetected = true;
        yieldedToUO = companion.YieldOverlappingToUO;

        if (yieldedToUO)
        {
            health.RecordYielded("InfernumOpt", "UO");
            return;
        }

        if (optMode == "off")
        {
            health.RecordAutoDisabled("InfernumOpt", "cfg=off");
            return;
        }

        activeInstance = this;
        active = true;

        SetupInfernumConfig(infAsm);
        int fxHooks = AttachScreenEffectGuards(infAsm);
        int fluidHooks = AttachFluidSimLeakFix(infAsm);
        int lavaHooks = AttachHellLavaFix(infAsm);
        int pixHooks = AttachPixelationSkip(infAsm);
        int waterHooks = AttachWaterSceneAndDrawerSkip(infAsm);
        int shadowHooks = AttachShadowIllusionSkip(infMod, infAsm);
        int ovlHooks = AttachScreenOverlaySkips(infAsm);
        int teleHooks = AttachBloomLineTelegraphCull(infAsm);
        int trailHooks = AttachTrailPointsBuffer(infAsm);

        int total = hooks.Count;
        if (total > 0 || infernumCfgObj is not null)
        {
            health.RecordActive(
                "InfernumOpt",
                total,
                $"mode={optMode},fx={fxHooks},fl={fluidHooks},lv={lavaHooks},px={pixHooks},ws={waterHooks},sh={shadowHooks},ov={ovlHooks},tl={teleHooks},tr={trailHooks}");
        }
        else
        {
            health.RecordAutoDisabled("InfernumOpt", "no_targets");
        }
    }

    internal void SyncState(int thermalState, bool bossActive, bool leStacked)
    {
        liveThermalState = thermalState;
        liveBossActive = bossActive;
        lowEndStacked = leStacked;

        if (!active || yieldedToUO || optMode == "off")
            return;

        if (Main.gameMenu)
        {
            RestoreInfernumConfig();
            return;
        }

        // Proactively clear stale SCal FireDrawer.ShouldUpdate when SCal is not in Phase 4
        if (setFireDrawerShouldUpdate is not null && !IsSupremeCalamitasPhase4())
        {
            try { setFireDrawerShouldUpdate(false); } catch { }
        }
    }

    internal void SyncConfigTick()
    {
        if (!active || yieldedToUO || optMode == "off" || infernumCfgObj is null)
            return;

        if (Main.gameMenu)
        {
            RestoreInfernumConfig();
            return;
        }

        bool wantReduced = optMode == "aggressive" ||
                           isUltraOrLowEnd ||
                           lowEndStacked ||
                           liveBossActive ||
                           liveThermalState >= AioThermalGovernor.StateWarm;

        if (cfgApplied && wantReduced == lastAppliedReduced)
            return;

        if (reducedGfxMember is not null)
        {
            try
            {
                if (wantReduced)
                    SetBool(reducedGfxMember, infernumCfgObj, true);
                else if (hasOrigReducedGfx)
                    SetBool(reducedGfxMember, infernumCfgObj, origReducedGfx);
            }
            catch { reducedGfxMember = null; }
        }

        if (flashbangMember is not null)
        {
            try
            {
                if (wantReduced)
                    SetBool(flashbangMember, infernumCfgObj, false);
                else if (hasOrigFlashbang)
                    SetBool(flashbangMember, infernumCfgObj, origFlashbang);
            }
            catch { flashbangMember = null; }
        }

        lastAppliedReduced = wantReduced;
        cfgApplied = true;
    }

    internal string BuildBootSummary()
    {
        if (!infernumDetected)
            return "infernum=absent";
        if (yieldedToUO)
            return "infernum=yielded(UO)";
        if (optMode == "off")
            return "infernum=off";
        return $"infernum={hooks.Count}h(mode={optMode},cfg={infernumCfgObj is not null})";
    }

    internal string BuildTelemetrySummary()
    {
        if (!infernumDetected || !active)
            return string.Empty;
        return $"inf[fx={BlurFlashBlocked},fl={FluidLeakSkips},lv={HellLavaSkips},px={PixelationSkips},dr={DrawerIdleSkips},sh={ShadowIdleSkips},ov={OverlayIdleSkips},tl={TelegraphCulled},tr={TrailBuffered}]";
    }

    private bool ShouldSuppressBlurAndFlashNow()
    {
        if (!active || Main.gameMenu || Main.dedServ)
            return false;

        if (optMode == "aggressive" || isUltraOrLowEnd || lowEndStacked)
            return true;

        return liveThermalState >= AioThermalGovernor.StateWarm || liveBossActive;
    }

    // =========================================================================
    // 1. InfernumConfig Live Sync
    // =========================================================================
    private void SetupInfernumConfig(Assembly infAsm)
    {
        try
        {
            Type? cfgType = infAsm.GetType("InfernumMode.Core.InfernumConfig", throwOnError: false)
                ?? FindTypeByName(infAsm, "InfernumConfig");
            if (cfgType is null)
                return;

            infernumCfgObj = cfgType.GetProperty("Instance", StaticAny)?.GetValue(null)
                ?? cfgType.GetField("Instance", StaticAny)?.GetValue(null);

            if (infernumCfgObj is null)
            {
                try
                {
                    MethodInfo? getInst = typeof(ModContent).GetMethod(
                        "GetInstance", BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                    infernumCfgObj = getInst?.MakeGenericMethod(cfgType).Invoke(null, null);
                }
                catch { }
            }

            if (infernumCfgObj is null)
                return;

            reducedGfxMember = FindInstanceMember(cfgType, "ReducedGraphicsConfig");
            flashbangMember = FindInstanceMember(cfgType, "FlashbangOverlays");

            if (TryGetBool(reducedGfxMember, infernumCfgObj, out bool rg))
            {
                origReducedGfx = rg;
                hasOrigReducedGfx = true;
            }
            if (TryGetBool(flashbangMember, infernumCfgObj, out bool fb))
            {
                origFlashbang = fb;
                hasOrigFlashbang = true;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:calamity] InfernumConfig sync skipped: {ex.Message}");
            infernumCfgObj = null;
        }
    }

    private void RestoreInfernumConfig()
    {
        if (infernumCfgObj is not null && cfgApplied && lastAppliedReduced)
        {
            if (hasOrigReducedGfx && reducedGfxMember is not null)
            {
                try { SetBool(reducedGfxMember, infernumCfgObj, origReducedGfx); } catch { }
            }
            if (hasOrigFlashbang && flashbangMember is not null)
            {
                try { SetBool(flashbangMember, infernumCfgObj, origFlashbang); } catch { }
            }
        }

        cfgApplied = false;
        lastAppliedReduced = false;
    }

    // =========================================================================
    // 2. ScreenEffectSystem Blur/Flash Guards (3 hooks)
    // =========================================================================
    private int AttachScreenEffectGuards(Assembly infAsm)
    {
        int hooked = 0;
        try
        {
            Type? fxType = infAsm.GetType("InfernumMode.Common.Graphics.ScreenEffects.ScreenEffectSystem", throwOnError: false)
                ?? infAsm.GetType("InfernumMode.Core.GlobalInstances.Systems.ScreenEffectSystem", throwOnError: false)
                ?? FindTypeByName(infAsm, "ScreenEffectSystem");
            if (fxType is null)
                return 0;

            MethodInfo? blurMethod = fxType.GetMethod(
                "SetBlurEffect", StaticAny, null, new[] { typeof(Vector2), typeof(float), typeof(int) }, null);
            if (blurMethod is not null && blurMethod.ReturnType == typeof(void))
            {
                hooks.Add(RuntimeHookHelper.Create(
                    blurMethod, (Action<Action<Vector2, float, int>, Vector2, float, int>)OnSetBlurOrFlashEffect));
                hooked++;
            }

            MethodInfo? flashMethod = fxType.GetMethod(
                "SetFlashEffect", StaticAny, null, new[] { typeof(Vector2), typeof(float), typeof(int) }, null);
            if (flashMethod is not null && flashMethod.ReturnType == typeof(void))
            {
                hooks.Add(RuntimeHookHelper.Create(
                    flashMethod, (Action<Action<Vector2, float, int>, Vector2, float, int>)OnSetBlurOrFlashEffect));
                hooked++;
            }

            MethodInfo? anyActive = fxType.GetMethod("AnyBlurOrFlashActive", StaticAny, null, Type.EmptyTypes, null);
            if (anyActive is not null && anyActive.ReturnType == typeof(bool))
            {
                hooks.Add(RuntimeHookHelper.Create(anyActive, (Func<Func<bool>, bool>)OnAnyBlurOrFlashActive));
                hooked++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:calamity] Infernum ScreenEffectSystem guard skipped: {ex.Message}");
        }

        return hooked;
    }

    private static void OnSetBlurOrFlashEffect(
        Action<Vector2, float, int> orig, Vector2 center, float intensity, int lifetime)
    {
        InfernumOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldSuppressBlurAndFlashNow())
        {
            opt.BlurFlashBlocked++;
            return;
        }
        orig(center, intensity, lifetime);
    }

    private static bool OnAnyBlurOrFlashActive(Func<bool> orig)
    {
        InfernumOptimizer? opt = activeInstance;
        if (opt is not null && opt.ShouldSuppressBlurAndFlashNow())
        {
            opt.BlurFlashBlocked++;
            return false;
        }
        return orig();
    }

    // =========================================================================
    // 3. FluidSimulatorManagementSystem SCal 14-RT-swap/frame Leak Fix
    // =========================================================================
    private int AttachFluidSimLeakFix(Assembly infAsm)
    {
        try
        {
            Mod? calMod = AioCompanion.TryFindMod("CalamityMod");
            if (calMod is not null && calMod.TryFind<ModNPC>("SupremeCalamitas", out ModNPC? scalNpc) && scalNpc is not null)
                scalNpcType = scalNpc.Type;

            Type? fluidMgrType = infAsm.GetType("InfernumMode.Common.Graphics.Fluids.FluidSimulatorManagementSystem", throwOnError: false);
            if (fluidMgrType is null)
                return 0;

            // Optional direct FireDrawer.ShouldUpdate resetter
            try
            {
                MemberInfo? fireDrawerMem = (MemberInfo?)fluidMgrType.GetProperty("FireDrawer", StaticAny)
                    ?? fluidMgrType.GetField("FireDrawer", StaticAny);
                Type? fdType = fireDrawerMem is PropertyInfo fp ? fp.PropertyType : (fireDrawerMem is FieldInfo ff ? ff.FieldType : null);
                MemberInfo? shouldUpd = fdType is not null
                    ? ((MemberInfo?)fdType.GetProperty("ShouldUpdate", InstanceAny) ?? fdType.GetField("ShouldUpdate", InstanceAny))
                    : null;
                if (fireDrawerMem is not null && shouldUpd is not null)
                {
                    setFireDrawerShouldUpdate = val =>
                    {
                        object? fd = fireDrawerMem is PropertyInfo p ? p.GetValue(null) : ((FieldInfo)fireDrawerMem).GetValue(null);
                        if (fd is not null)
                            SetBool(shouldUpd, fd, val);
                    };
                }
            }
            catch { }

            MethodInfo? updateFields = fluidMgrType.GetMethod("UpdateFields", StaticAny, null, new[] { typeof(GameTime) }, null);
            if (updateFields is null || updateFields.ReturnType != typeof(void) || scalNpcType < 0)
                return 0;

            hooks.Add(RuntimeHookHelper.Create(updateFields, (Action<Action<GameTime>, GameTime>)OnFluidUpdateFields));
            return 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:calamity] Infernum FluidSimulator leak fix skipped: {ex.Message}");
            return 0;
        }
    }

    private bool IsSupremeCalamitasPhase4()
    {
        if (scalNpcType < 0)
            return true;

        NPC[]? npcs = Main.npc;
        if (npcs is null)
            return false;

        int lim = Math.Min(Main.maxNPCs, npcs.Length);
        int targetType = scalNpcType;
        for (int i = 0; i < lim; i++)
        {
            NPC? n = npcs[i];
            if (n is not null && n.active && n.type == targetType)
                return n.lifeMax <= 0 || n.life < n.lifeMax * 0.31f;
        }

        return false;
    }

    private static void OnFluidUpdateFields(Action<GameTime> orig, GameTime gt)
    {
        InfernumOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && opt.scalNpcType >= 0)
        {
            if (Main.gameMenu || !opt.IsSupremeCalamitasPhase4())
            {
                opt.FluidLeakSkips++;
                return;
            }
        }
        orig(gt);
    }

    // =========================================================================
    // 4. HellLavaBackgroundSystem.DrawSpecialLava >= 0f Bug Fix
    // =========================================================================
    private int AttachHellLavaFix(Assembly infAsm)
    {
        try
        {
            Type? hellType = infAsm.GetType("InfernumMode.Core.GlobalInstances.Systems.HellLavaBackgroundSystem", throwOnError: false);
            Type? signusType = infAsm.GetType("InfernumMode.Common.Graphics.ScreenEffects.SignusBackgroundSystem", throwOnError: false);
            if (hellType is null)
                return 0;

            FieldInfo? intensitiesField = hellType.GetField("BackgroundIntensities", InstanceAny);
            if (intensitiesField is null)
                return 0;

            Type ft = intensitiesField.FieldType;
            if (!ft.IsGenericType || ft.GetGenericTypeDefinition() != typeof(Dictionary<,>))
                return 0;

            Type[] genArgs = ft.GetGenericArguments();
            if (genArgs.Length != 2 || genArgs[1] != typeof(float))
                return 0;

            MethodInfo? drawLava = null;
            MethodInfo[] methods = hellType.GetMethods(InstanceDecl);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.Name != "DrawSpecialLava" || m.ReturnType != typeof(void))
                    continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 5 &&
                    typeof(Delegate).IsAssignableFrom(ps[0].ParameterType) &&
                    ps[1].ParameterType == typeof(bool) &&
                    ps[2].ParameterType == typeof(Vector2) &&
                    ps[3].ParameterType == typeof(float) &&
                    ps[4].ParameterType == typeof(int))
                {
                    drawLava = m;
                    break;
                }
            }

            if (drawLava is null)
                return 0;

            Type origDelType = drawLava.GetParameters()[0].ParameterType;
            PropertyInfo? signusProp = signusType?.GetProperty("Intensity", StaticAny);
            Func<float>? signusGetter = null;
            if (signusProp is not null && signusProp.CanRead && signusProp.PropertyType == typeof(float))
            {
                signusGetter = Expression.Lambda<Func<float>>(Expression.Property(null, signusProp))
                    .Compile(preferInterpretation: true);
            }

            Type bridgeType = typeof(HellLavaBridge<,,>).MakeGenericType(hellType, origDelType, genArgs[0]);
            MethodInfo? initM = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
            MethodInfo? clearM = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
            MethodInfo? hookM = bridgeType.GetMethod("OnDrawSpecialLava", BindingFlags.Static | BindingFlags.Public);
            if (initM is null || hookM is null)
                return 0;

            if (!(bool)initM.Invoke(null, new object?[] { intensitiesField, signusGetter })!)
                return 0;

            if (clearM is not null)
                bridgeCleanups.Add((Action)Delegate.CreateDelegate(typeof(Action), clearM));

            Type origHookType = typeof(Action<,,,,,>).MakeGenericType(
                hellType, origDelType, typeof(bool), typeof(Vector2), typeof(float), typeof(int));
            Type hookDelType = typeof(Action<,,,,,,>).MakeGenericType(
                origHookType, hellType, origDelType, typeof(bool), typeof(Vector2), typeof(float), typeof(int));
            hooks.Add(RuntimeHookHelper.Create(drawLava, Delegate.CreateDelegate(hookDelType, hookM)));
            return 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:calamity] Infernum HellLava fix skipped: {ex.Message}");
            return 0;
        }
    }

    // =========================================================================
    // 5. PixelationRenderTargetManager Empty-Layer Skip (2 hooks)
    // =========================================================================
    private int AttachPixelationSkip(Assembly infAsm)
    {
        try
        {
            Type? mgrType = infAsm.GetType("InfernumMode.Common.Graphics.Primitives.PixelationRenderTargetManager", throwOnError: false);
            if (mgrType is null)
                return 0;

            FieldInfo? listMain = mgrType.GetField("pixelPrimDrawersList", StaticAny);
            FieldInfo? listBefore = mgrType.GetField("pixelPrimDrawersListBeforeNPCs", StaticAny);
            if (listMain is null || listBefore is null || !listMain.FieldType.IsGenericType)
                return 0;

            Type ifaceType = listMain.FieldType.GetGenericArguments()[0];
            MethodInfo? drawTargets = null;
            MethodInfo[] methods = mgrType.GetMethods(InstanceAny);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.Name != "DrawToCustomRenderTargets" || m.ReturnType != typeof(void))
                    continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 1 && typeof(Delegate).IsAssignableFrom(ps[0].ParameterType))
                {
                    drawTargets = m;
                    break;
                }
            }

            MethodInfo? drawScaled = mgrType.GetMethod("DrawScaledTarget", StaticAny, null, new[] { typeof(RenderTarget2D) }, null);
            if (drawTargets is null || drawScaled is null || drawScaled.ReturnType != typeof(void))
                return 0;

            Type origMonolithsType = drawTargets.GetParameters()[0].ParameterType;
            bool[] projMask = BuildProjAssignableMask(ifaceType);
            bool[] npcMask = BuildNpcAssignableMask(ifaceType);

            Type bridgeType = typeof(PixelationBridge<,,>).MakeGenericType(mgrType, origMonolithsType, ifaceType);
            MethodInfo? initM = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
            MethodInfo? clearM = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
            MethodInfo? onTargets = bridgeType.GetMethod("OnDrawToCustomRenderTargets", BindingFlags.Static | BindingFlags.Public);
            MethodInfo? onScaled = bridgeType.GetMethod("OnDrawScaledTarget", BindingFlags.Static | BindingFlags.Public);
            if (initM is null || onTargets is null || onScaled is null)
                return 0;

            if (!(bool)initM.Invoke(null, new object[] { listMain, listBefore, projMask, npcMask })!)
                return 0;

            if (clearM is not null)
                bridgeCleanups.Add((Action)Delegate.CreateDelegate(typeof(Action), clearM));

            Type origTargetsType = typeof(Action<,>).MakeGenericType(mgrType, origMonolithsType);
            Type hookTargetsType = typeof(Action<,,>).MakeGenericType(origTargetsType, mgrType, origMonolithsType);
            hooks.Add(RuntimeHookHelper.Create(drawTargets, Delegate.CreateDelegate(hookTargetsType, onTargets)));
            hooks.Add(RuntimeHookHelper.Create(drawScaled, Delegate.CreateDelegate(typeof(Action<Action<RenderTarget2D>, RenderTarget2D>), onScaled)));
            return 2;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:calamity] Infernum PixelationRenderTargetManager skip skipped: {ex.Message}");
            return 0;
        }
    }

    // =========================================================================
    // 6. WaterScene & DrawerManager.PrepareDrawerTargets Idle Skip (2 hooks)
    // =========================================================================
    private int AttachWaterSceneAndDrawerSkip(Assembly infAsm)
    {
        int hooked = 0;
        Type? wsType = infAsm.GetType("InfernumMode.Common.Graphics.Drawers.SceneDrawers.WaterScene", throwOnError: false);
        Type? baseSceneType = infAsm.GetType("InfernumMode.Common.Graphics.Drawers.SceneDrawers.BaseSceneDrawSystem", throwOnError: false);

        try
        {
            Type? waterMbType = infAsm.GetType("InfernumMode.Common.Graphics.Metaballs.WaterMetaball", throwOnError: false);
            if (baseSceneType is not null && wsType is not null && waterMbType is not null)
            {
                MethodInfo? getShouldDraw = baseSceneType.GetProperty("ShouldDrawThisFrame", InstanceAny)?.GetGetMethod(true);
                PropertyInfo? shouldRenderProp = waterMbType.GetProperty("ShouldRender", InstanceAny);
                MethodInfo? getInst = typeof(ModContent).GetMethod(
                    "GetInstance", BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);

                if (getShouldDraw is not null && shouldRenderProp is not null && getInst is not null && getShouldDraw.ReturnType == typeof(bool))
                {
                    MethodInfo closedGet = getInst.MakeGenericMethod(waterMbType);
                    ParameterExpression mbVar = Expression.Variable(waterMbType, "mb");
                    getWaterMetaballShouldRender = Expression.Lambda<Func<bool>>(
                        Expression.Block(
                            new[] { mbVar },
                            Expression.Assign(mbVar, Expression.Call(closedGet)),
                            Expression.Condition(
                                Expression.ReferenceEqual(mbVar, Expression.Constant(null, waterMbType)),
                                Expression.Constant(false),
                                Expression.Property(mbVar, shouldRenderProp))))
                        .Compile(preferInterpretation: true);

                    waterSceneType = wsType;

                    Type bridgeType = typeof(WaterSceneBridge<>).MakeGenericType(baseSceneType);
                    MethodInfo? hookM = bridgeType.GetMethod("OnShouldDrawThisFrame", BindingFlags.Static | BindingFlags.Public);
                    if (hookM is not null)
                    {
                        Type origType = typeof(Func<,>).MakeGenericType(baseSceneType, typeof(bool));
                        Type hookType = typeof(Func<,,>).MakeGenericType(origType, baseSceneType, typeof(bool));
                        hooks.Add(RuntimeHookHelper.Create(getShouldDraw, Delegate.CreateDelegate(hookType, hookM)));
                        hooked++;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:calamity] Infernum WaterScene skip failed: {ex.Message}");
        }

        try
        {
            Type? mgrType = infAsm.GetType("InfernumMode.Common.Graphics.Drawers.DrawerManager", throwOnError: false);
            Type? npcBase = infAsm.GetType("InfernumMode.Common.Graphics.Drawers.BaseNPCDrawerSystem", throwOnError: false)
                ?? FindTypeByName(infAsm, "BaseNPCDrawerSystem");
            if (mgrType is not null && npcBase is not null && baseSceneType is not null)
            {
                FieldInfo? npcList = mgrType.GetField("NPCDrawers", StaticAny);
                FieldInfo? sceneList = mgrType.GetField("SceneDrawers", StaticAny);

                if (wsType is not null && sceneList is not null && sceneList.GetValue(null) is IList liveScenes)
                {
                    for (int i = 0; i < liveScenes.Count; i++)
                    {
                        object? sd = liveScenes[i];
                        if (sd is not null && sd.GetType() == wsType)
                        {
                            waterSceneInstance = sd;
                            break;
                        }
                    }
                }

                MethodInfo? prepMethod = mgrType.GetMethod(
                    "PrepareDrawerTargets", InstanceDecl, null, new[] { typeof(GameTime) }, null);
                if (npcList is not null && sceneList is not null && prepMethod is not null && prepMethod.ReturnType == typeof(void))
                {
                    Type bridgeType = typeof(DrawerManagerBridge<,,>).MakeGenericType(mgrType, npcBase, baseSceneType);
                    MethodInfo? initM = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                    MethodInfo? clearM = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                    MethodInfo? hookM = bridgeType.GetMethod("OnPrepareDrawerTargets", BindingFlags.Static | BindingFlags.Public);

                    if (initM is not null && hookM is not null && (bool)initM.Invoke(null, new object[] { npcList, sceneList })!)
                    {
                        if (clearM is not null)
                            bridgeCleanups.Add((Action)Delegate.CreateDelegate(typeof(Action), clearM));

                        Type origType = typeof(Action<,>).MakeGenericType(mgrType, typeof(GameTime));
                        Type hookType = typeof(Action<,,>).MakeGenericType(origType, mgrType, typeof(GameTime));
                        hooks.Add(RuntimeHookHelper.Create(prepMethod, Delegate.CreateDelegate(hookType, hookM)));
                        hooked++;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:calamity] Infernum DrawerManager skip failed: {ex.Message}");
        }

        return hooked;
    }

    // =========================================================================
    // 7. ShadowIllusionDrawSystem.PrepareShadowTargets Idle Skip (1 hook)
    // =========================================================================
    private int AttachShadowIllusionSkip(Mod? infMod, Assembly infAsm)
    {
        try
        {
            if (infMod is null)
                return 0;

            Type? sysType = infAsm.GetType("InfernumMode.Common.Graphics.ScreenEffects.ShadowIllusionDrawSystem", throwOnError: false);
            if (sysType is null)
                return 0;

            PropertyInfo? existProp = sysType.GetProperty("ShadowProjectilesExist", StaticAny);
            MethodInfo? prepMethod = sysType.GetMethod("PrepareShadowTargets", StaticAny, null, new[] { typeof(GameTime) }, null);
            if (existProp is null || !existProp.CanWrite || prepMethod is null || prepMethod.ReturnType != typeof(void))
                return 0;

            shadowProjType1 = infMod.TryFind<ModProjectile>("ShadowIllusion", out ModProjectile? p1) && p1 is not null ? p1.Type : -1;
            shadowProjType2 = infMod.TryFind<ModProjectile>("EyeOfMadnessProj", out ModProjectile? p2) && p2 is not null ? p2.Type : -1;
            shadowProjType3 = infMod.TryFind<ModProjectile>("ShadowTendril", out ModProjectile? p3) && p3 is not null ? p3.Type : -1;
            if (shadowProjType1 < 0 && shadowProjType2 < 0 && shadowProjType3 < 0)
                return 0;

            ParameterExpression b = Expression.Parameter(typeof(bool), "v");
            setShadowProjsExist = Expression.Lambda<Action<bool>>(
                Expression.Assign(Expression.Property(null, existProp), b), b)
                .Compile(preferInterpretation: true);

            hooks.Add(RuntimeHookHelper.Create(prepMethod, (Action<Action<GameTime>, GameTime>)OnPrepareShadowTargets));
            return 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:calamity] Infernum ShadowIllusion skip failed: {ex.Message}");
            return 0;
        }
    }

    private bool HasActiveShadowProjectiles()
    {
        uint tick = Main.GameUpdateCount;
        if (tick == shadowScanTick)
            return shadowScanHasAny;

        shadowScanTick = tick;
        bool found = false;
        Projectile[]? projs = Main.projectile;
        if (projs is not null)
        {
            int lim = Math.Min(Main.maxProjectiles, projs.Length);
            int t1 = shadowProjType1, t2 = shadowProjType2, t3 = shadowProjType3;
            for (int i = 0; i < lim; i++)
            {
                Projectile? p = projs[i];
                if (p is not null && p.active)
                {
                    int pt = p.type;
                    if (pt == t1 || pt == t2 || pt == t3)
                    {
                        found = true;
                        break;
                    }
                }
            }
        }

        shadowScanHasAny = found;
        return found;
    }

    private static void OnPrepareShadowTargets(Action<GameTime> orig, GameTime gt)
    {
        InfernumOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu && !opt.HasActiveShadowProjectiles())
        {
            opt.setShadowProjsExist?.Invoke(false);
            opt.ShadowIdleSkips++;
            return;
        }
        orig(gt);
    }

    // =========================================================================
    // 8. ScreenOverlaysSystem Idle Skips (2 hooks, zero SpriteBatch disruption)
    // =========================================================================
    private int AttachScreenOverlaySkips(Assembly infAsm)
    {
        int hooked = 0;
        try
        {
            Type? overlaysType = infAsm.GetType("InfernumMode.Core.GlobalInstances.Systems.ScreenOverlaysSystem", throwOnError: false);
            if (overlaysType is null)
                return 0;

            Type? iAboveWater = infAsm.GetType("InfernumMode.Common.Graphics.Interfaces.IAboveWaterProjectileDrawer", throwOnError: false)
                ?? FindTypeByName(infAsm, "IAboveWaterProjectileDrawer");
            Type? iSpecialized = infAsm.GetType("InfernumMode.Common.Graphics.Interfaces.ISpecializedDrawRegion", throwOnError: false)
                ?? FindTypeByName(infAsm, "ISpecializedDrawRegion");

            if (iAboveWater is not null)
            {
                aboveWaterProjTypes = BuildProjAssignableMask(iAboveWater);
                MethodInfo? drawAbove = overlaysType.GetMethod("DrawAboveWaterProjectiles", StaticAny, null, Type.EmptyTypes, null);
                if (drawAbove is not null && drawAbove.ReturnType == typeof(void))
                {
                    hooks.Add(RuntimeHookHelper.Create(drawAbove, (Action<Action>)OnDrawAboveWaterProjs));
                    hooked++;
                }
            }

            if (iSpecialized is not null)
            {
                specializedProjTypes = BuildProjAssignableMask(iSpecialized);
                MethodInfo? drawSpec = overlaysType.GetMethod("DrawSpecializedProjectileGroups", StaticAny, null, Type.EmptyTypes, null);
                if (drawSpec is not null && drawSpec.ReturnType == typeof(void))
                {
                    hooks.Add(RuntimeHookHelper.Create(drawSpec, (Action<Action>)OnDrawSpecializedProjs));
                    hooked++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:calamity] Infernum ScreenOverlays skip failed: {ex.Message}");
        }

        return hooked;
    }

    private void RefreshOverlayProjScan()
    {
        uint tick = Main.GameUpdateCount;
        if (tick == overlayScanTick)
            return;

        overlayScanTick = tick;
        bool hasAbove = false;
        bool hasSpec = false;

        Projectile[]? projs = Main.projectile;
        bool[]? aboveMask = aboveWaterProjTypes;
        bool[]? specMask = specializedProjTypes;
        if (projs is not null && (aboveMask is not null || specMask is not null))
        {
            int lim = Math.Min(Main.maxProjectiles, projs.Length);
            for (int i = 0; i < lim; i++)
            {
                Projectile? p = projs[i];
                if (p is null || !p.active)
                    continue;
                int pt = p.type;
                if (!hasAbove && aboveMask is not null && (uint)pt < (uint)aboveMask.Length && aboveMask[pt])
                    hasAbove = true;
                if (!hasSpec && specMask is not null && (uint)pt < (uint)specMask.Length && specMask[pt])
                    hasSpec = true;
                if (hasAbove && hasSpec)
                    break;
            }
        }

        overlayHasAboveWater = hasAbove;
        overlayHasSpecialized = hasSpec;
    }

    private static void OnDrawAboveWaterProjs(Action orig)
    {
        InfernumOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu && opt.aboveWaterProjTypes is not null)
        {
            opt.RefreshOverlayProjScan();
            if (!opt.overlayHasAboveWater)
            {
                opt.OverlayIdleSkips++;
                return;
            }
        }
        orig();
    }

    private static void OnDrawSpecializedProjs(Action orig)
    {
        InfernumOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu && opt.specializedProjTypes is not null)
        {
            opt.RefreshOverlayProjScan();
            if (!opt.overlayHasSpecialized)
            {
                opt.OverlayIdleSkips++;
                return;
            }
        }
        orig();
    }

    // =========================================================================
    // 9. Utilities.DrawBloomLineTelegraph Off-Screen & Zero-Opacity Cull (1 hook)
    // =========================================================================
    private int AttachBloomLineTelegraphCull(Assembly infAsm)
    {
        try
        {
            Type? utilType = infAsm.GetType("InfernumMode.Utilities", throwOnError: false);
            Type? drawInfoType = infAsm.GetType("InfernumMode.Common.Graphics.BloomLineDrawInfo", throwOnError: false);
            if (utilType is null || drawInfoType is null || !drawInfoType.IsValueType)
                return 0;

            MethodInfo? drawMethod = utilType.GetMethod(
                "DrawBloomLineTelegraph",
                StaticAny,
                null,
                new[] { typeof(Vector2), drawInfoType, typeof(bool), typeof(Vector2?) },
                null);
            if (drawMethod is null || drawMethod.ReturnType != typeof(void))
                return 0;

            Type bridgeType = typeof(BloomLineBridge<>).MakeGenericType(drawInfoType);
            MethodInfo? initM = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
            MethodInfo? clearM = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
            MethodInfo? hookM = bridgeType.GetMethod("OnDrawBloomLineTelegraph", BindingFlags.Static | BindingFlags.Public);
            if (initM is null || hookM is null || !(bool)initM.Invoke(null, null)!)
                return 0;

            if (clearM is not null)
                bridgeCleanups.Add((Action)Delegate.CreateDelegate(typeof(Action), clearM));

            Type origDel = typeof(Action<,,,>).MakeGenericType(typeof(Vector2), drawInfoType, typeof(bool), typeof(Vector2?));
            Type hookDel = typeof(Action<,,,,>).MakeGenericType(origDel, typeof(Vector2), drawInfoType, typeof(bool), typeof(Vector2?));
            hooks.Add(RuntimeHookHelper.Create(drawMethod, Delegate.CreateDelegate(hookDel, hookM)));
            return 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:calamity] Infernum DrawBloomLineTelegraph cull skipped: {ex.Message}");
            return 0;
        }
    }

    // =========================================================================
    // 10. PrimitiveTrailCopy.GetTrailPoints O(N^2) LINQ -> O(N) Reusable Buffer
    // =========================================================================
    private int AttachTrailPointsBuffer(Assembly infAsm)
    {
        try
        {
            const BindingFlags anyFlags = StaticAny | InstanceAny;
            Type? trailType = infAsm.GetType("InfernumMode.Common.Graphics.Primitives.PrimitiveTrailCopy", throwOnError: false);
            MethodInfo? getPoints = trailType?.GetMethod(
                "GetTrailPoints",
                anyFlags,
                null,
                new[] { typeof(IEnumerable<Vector2>), typeof(Vector2), typeof(int) },
                null);
            if (getPoints is null || getPoints.ReturnType != typeof(List<Vector2>) || trailType is null)
                return 0;

            if (getPoints.IsStatic)
            {
                hooks.Add(RuntimeHookHelper.Create(
                    getPoints,
                    (Func<Func<IEnumerable<Vector2>, Vector2, int, List<Vector2>>, IEnumerable<Vector2>, Vector2, int, List<Vector2>>)OnGetTrailPointsStatic));
            }
            else
            {
                MethodInfo closed = typeof(InfernumOptimizer)
                    .GetMethod(nameof(OnGetTrailPointsInstance), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(trailType);
                Type origType = typeof(Func<,,,,>).MakeGenericType(trailType, typeof(IEnumerable<Vector2>), typeof(Vector2), typeof(int), typeof(List<Vector2>));
                Type hookType = typeof(Func<,,,,,>).MakeGenericType(origType, trailType, typeof(IEnumerable<Vector2>), typeof(Vector2), typeof(int), typeof(List<Vector2>));
                hooks.Add(RuntimeHookHelper.Create(getPoints, Delegate.CreateDelegate(hookType, closed)));
            }
            return 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:calamity] Infernum PrimitiveTrailCopy buffer skipped: {ex.Message}");
            return 0;
        }
    }

    private static List<Vector2> OnGetTrailPointsInstance<TSelf>(
        Func<TSelf, IEnumerable<Vector2>, Vector2, int, List<Vector2>> orig,
        TSelf self,
        IEnumerable<Vector2> originalPositions,
        Vector2 generalOffset,
        int totalPoints)
        where TSelf : class
    {
        InfernumOptimizer? opt = activeInstance;
        if (opt is null || !opt.active || originalPositions is null || originalPositions is IList<Vector2>)
            return orig(self, originalPositions!, generalOffset, totalPoints);

        if (!opt.trailScratchInUse)
        {
            opt.trailScratchInUse = true;
            try
            {
                opt.trailScratch.Clear();
                foreach (Vector2 pos in originalPositions)
                    opt.trailScratch.Add(pos);
                opt.TrailBuffered++;
                return orig(self, opt.trailScratch, generalOffset, totalPoints);
            }
            finally
            {
                opt.trailScratch.Clear();
                opt.trailScratchInUse = false;
            }
        }

        List<Vector2> fallback = new(32);
        foreach (Vector2 pos in originalPositions)
            fallback.Add(pos);
        return orig(self, fallback, generalOffset, totalPoints);
    }

    private static List<Vector2> OnGetTrailPointsStatic(
        Func<IEnumerable<Vector2>, Vector2, int, List<Vector2>> orig,
        IEnumerable<Vector2> originalPositions,
        Vector2 generalOffset,
        int totalPoints)
    {
        InfernumOptimizer? opt = activeInstance;
        if (opt is null || !opt.active || originalPositions is null || originalPositions is IList<Vector2>)
            return orig(originalPositions!, generalOffset, totalPoints);

        if (!opt.trailScratchInUse)
        {
            opt.trailScratchInUse = true;
            try
            {
                opt.trailScratch.Clear();
                foreach (Vector2 pos in originalPositions)
                    opt.trailScratch.Add(pos);
                opt.TrailBuffered++;
                return orig(opt.trailScratch, generalOffset, totalPoints);
            }
            finally
            {
                opt.trailScratch.Clear();
                opt.trailScratchInUse = false;
            }
        }

        List<Vector2> fallback = new(32);
        foreach (Vector2 pos in originalPositions)
            fallback.Add(pos);
        return orig(fallback, generalOffset, totalPoints);
    }

    // =========================================================================
    // Generic Closed Bridges (100% MonoMod v25.4 & AOT Safe)
    // =========================================================================

    private static class HellLavaBridge<TSelf, TOrig, TKey>
        where TSelf : class
        where TOrig : Delegate
        where TKey : notnull
    {
        private static Func<TSelf, Dictionary<TKey, float>?>? getDict;
        private static Func<float>? getSignusIntensity;
        private static Action<TOrig, bool, Vector2, float, int>? invokeOrig;

        public static bool Initialize(FieldInfo intensitiesField, Func<float>? signusGetter)
        {
            try
            {
                ParameterExpression s = Expression.Parameter(typeof(TSelf), "s");
                getDict = Expression.Lambda<Func<TSelf, Dictionary<TKey, float>?>>(
                    Expression.Field(s, intensitiesField), s).Compile(preferInterpretation: true);
                getSignusIntensity = signusGetter;

                ParameterExpression d = Expression.Parameter(typeof(TOrig), "d");
                ParameterExpression b = Expression.Parameter(typeof(bool), "flat");
                ParameterExpression v = Expression.Parameter(typeof(Vector2), "off");
                ParameterExpression f = Expression.Parameter(typeof(float), "push");
                ParameterExpression i = Expression.Parameter(typeof(int), "idx");
                invokeOrig = Expression.Lambda<Action<TOrig, bool, Vector2, float, int>>(
                    Expression.Invoke(d, b, v, f, i), d, b, v, f, i).Compile(preferInterpretation: true);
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
            getDict = null;
            getSignusIntensity = null;
            invokeOrig = null;
        }

        public static void OnDrawSpecialLava(
            Action<TSelf, TOrig, bool, Vector2, float, int> origHook,
            TSelf self,
            TOrig origDrawLava,
            bool flat,
            Vector2 screenOffset,
            float pushUp,
            int layerTextureIndex)
        {
            InfernumOptimizer? opt = activeInstance;
            if (opt is not null && opt.active && self is not null && getDict is not null && invokeOrig is not null)
            {
                bool anyPositive = getSignusIntensity is not null && getSignusIntensity() > 0f;
                if (!anyPositive)
                {
                    Dictionary<TKey, float>? dict = getDict(self);
                    if (dict is not null && dict.Count > 0)
                    {
                        foreach (float val in dict.Values)
                        {
                            if (val > 0f)
                            {
                                anyPositive = true;
                                break;
                            }
                        }
                    }
                }

                if (!anyPositive)
                {
                    opt.HellLavaSkips++;
                    invokeOrig(origDrawLava, flat, screenOffset, pushUp, layerTextureIndex);
                    return;
                }
            }

            origHook(self!, origDrawLava, flat, screenOffset, pushUp, layerTextureIndex);
        }
    }

    private static class PixelationBridge<TMgr, TOrig, TIface>
        where TMgr : class
        where TOrig : Delegate
        where TIface : class
    {
        private static Func<int>? getMainCount;
        private static Func<int>? getBeforeCount;
        private static Action<TOrig>? invokeOrigMonoliths;
        private static bool[]? projMask;
        private static bool[]? npcMask;
        private static uint scanTick = uint.MaxValue;
        private static bool scanFoundEntity;
        private static bool hasContent;
        private static bool needsClear = true;
        private static bool faulted;

        public static bool Initialize(FieldInfo listMain, FieldInfo listBefore, bool[] pMask, bool[] nMask)
        {
            try
            {
                getMainCount = CompileStaticListCount(listMain);
                getBeforeCount = CompileStaticListCount(listBefore);
                if (getMainCount is null || getBeforeCount is null)
                    return false;

                ParameterExpression d = Expression.Parameter(typeof(TOrig), "d");
                invokeOrigMonoliths = Expression.Lambda<Action<TOrig>>(Expression.Invoke(d), d)
                    .Compile(preferInterpretation: true);

                projMask = pMask;
                npcMask = nMask;
                scanTick = uint.MaxValue;
                scanFoundEntity = false;
                hasContent = false;
                needsClear = true;
                faulted = false;
                return true;
            }
            catch
            {
                Clear();
                return false;
            }
        }

        private static Func<int>? CompileStaticListCount(FieldInfo field)
        {
            PropertyInfo? countProp = field.FieldType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
            if (countProp is null || countProp.PropertyType != typeof(int))
                return null;

            MemberExpression fExpr = Expression.Field(null, field);
            Expression body = Expression.Condition(
                Expression.NotEqual(fExpr, Expression.Constant(null, field.FieldType)),
                Expression.Property(fExpr, countProp),
                Expression.Constant(0));
            return Expression.Lambda<Func<int>>(body).Compile(preferInterpretation: true);
        }

        public static void Clear()
        {
            getMainCount = null;
            getBeforeCount = null;
            invokeOrigMonoliths = null;
            projMask = null;
            npcMask = null;
            scanTick = uint.MaxValue;
            scanFoundEntity = false;
            hasContent = false;
            needsClear = true;
            faulted = false;
        }

        private static bool HasAnyPixelDrawer()
        {
            if (getMainCount is not null && getMainCount() > 0)
                return true;
            if (getBeforeCount is not null && getBeforeCount() > 0)
                return true;

            uint tick = Main.GameUpdateCount;
            if (tick == scanTick)
                return scanFoundEntity;

            scanTick = tick;
            bool found = false;
            bool[]? pm = projMask;
            if (pm is not null && Main.projectile is not null)
            {
                int lim = Math.Min(Main.maxProjectiles, Main.projectile.Length);
                for (int i = 0; i < lim; i++)
                {
                    Projectile? p = Main.projectile[i];
                    if (p is not null && p.active && (uint)p.type < (uint)pm.Length && pm[p.type])
                    {
                        found = true;
                        break;
                    }
                }
            }

            if (!found)
            {
                bool[]? nm = npcMask;
                if (nm is not null && Main.npc is not null)
                {
                    int lim = Math.Min(Main.maxNPCs, Main.npc.Length);
                    for (int i = 0; i < lim; i++)
                    {
                        NPC? n = Main.npc[i];
                        if (n is not null && n.active && (uint)n.type < (uint)nm.Length && nm[n.type])
                        {
                            found = true;
                            break;
                        }
                    }
                }
            }

            scanFoundEntity = found;
            return found;
        }

        public static void OnDrawToCustomRenderTargets(
            Action<TMgr, TOrig> origHook, TMgr self, TOrig origCheckMonoliths)
        {
            InfernumOptimizer? opt = activeInstance;
            if (opt is null || !opt.active || faulted || invokeOrigMonoliths is null)
            {
                hasContent = true;
                needsClear = true;
                origHook(self, origCheckMonoliths);
                return;
            }

            if (Main.gameMenu)
            {
                invokeOrigMonoliths(origCheckMonoliths);
                return;
            }

            bool callOrigHook = false;
            try
            {
                if (HasAnyPixelDrawer())
                {
                    hasContent = true;
                    needsClear = true;
                    callOrigHook = true;
                }
                else if (needsClear)
                {
                    hasContent = false;
                    needsClear = false;
                    callOrigHook = true;
                }
                else
                {
                    hasContent = false;
                    opt.PixelationSkips++;
                }
            }
            catch
            {
                faulted = true;
                hasContent = true;
                callOrigHook = true;
            }

            if (callOrigHook)
                origHook(self, origCheckMonoliths);
            else
                invokeOrigMonoliths(origCheckMonoliths);
        }

        public static void OnDrawScaledTarget(Action<RenderTarget2D> orig, RenderTarget2D target)
        {
            InfernumOptimizer? opt = activeInstance;
            if (opt is not null && opt.active && !faulted && !hasContent)
                return;
            orig(target);
        }
    }

    private static class WaterSceneBridge<TBaseScene> where TBaseScene : class
    {
        public static bool OnShouldDrawThisFrame(Func<TBaseScene, bool> orig, TBaseScene self)
        {
            InfernumOptimizer? opt = activeInstance;
            if (opt is not null && opt.active && self is not null && opt.getWaterMetaballShouldRender is not null)
            {
                bool isWater = opt.waterSceneInstance is not null
                    ? ReferenceEquals(self, opt.waterSceneInstance)
                    : (opt.waterSceneType is not null && self.GetType() == opt.waterSceneType);
                if (isWater)
                {
                    if (opt.waterSceneInstance is null)
                        opt.waterSceneInstance = self;
                    return opt.getWaterMetaballShouldRender();
                }
            }
            return orig(self!);
        }
    }

    private static class DrawerManagerBridge<TMgr, TNpcDrawer, TSceneDrawer>
        where TMgr : class
        where TNpcDrawer : class
        where TSceneDrawer : class
    {
        private static Func<List<TNpcDrawer>?>? getNpcDrawers;
        private static Func<List<TSceneDrawer>?>? getSceneDrawers;
        private static Func<TNpcDrawer, bool>? getNpcShouldDraw;
        private static Func<TNpcDrawer, int>? getNpcAssocType;
        private static Func<TSceneDrawer, bool>? getSceneShouldDraw;

        public static bool Initialize(FieldInfo npcField, FieldInfo sceneField)
        {
            try
            {
                PropertyInfo? npcShouldProp = typeof(TNpcDrawer).GetProperty("ShouldDrawThisFrame", InstanceAny);
                PropertyInfo? npcTypeProp = typeof(TNpcDrawer).GetProperty("AssosiatedNPCType", InstanceAny)
                    ?? typeof(TNpcDrawer).GetProperty("AssociatedNPCType", InstanceAny);
                PropertyInfo? sceneShouldProp = typeof(TSceneDrawer).GetProperty("ShouldDrawThisFrame", InstanceAny);
                if (npcShouldProp is null || npcTypeProp is null || sceneShouldProp is null)
                    return false;

                getNpcDrawers = Expression.Lambda<Func<List<TNpcDrawer>?>>(Expression.Field(null, npcField))
                    .Compile(preferInterpretation: true);
                getSceneDrawers = Expression.Lambda<Func<List<TSceneDrawer>?>>(Expression.Field(null, sceneField))
                    .Compile(preferInterpretation: true);

                ParameterExpression n = Expression.Parameter(typeof(TNpcDrawer), "n");
                ParameterExpression s = Expression.Parameter(typeof(TSceneDrawer), "s");
                getNpcShouldDraw = Expression.Lambda<Func<TNpcDrawer, bool>>(Expression.Property(n, npcShouldProp), n)
                    .Compile(preferInterpretation: true);
                getNpcAssocType = Expression.Lambda<Func<TNpcDrawer, int>>(Expression.Property(n, npcTypeProp), n)
                    .Compile(preferInterpretation: true);
                getSceneShouldDraw = Expression.Lambda<Func<TSceneDrawer, bool>>(Expression.Property(s, sceneShouldProp), s)
                    .Compile(preferInterpretation: true);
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
            getNpcDrawers = null;
            getSceneDrawers = null;
            getNpcShouldDraw = null;
            getNpcAssocType = null;
            getSceneShouldDraw = null;
        }

        public static void OnPrepareDrawerTargets(Action<TMgr, GameTime> orig, TMgr self, GameTime gt)
        {
            InfernumOptimizer? opt = activeInstance;
            if (opt is not null && opt.active && !Main.gameMenu &&
                getNpcDrawers is not null && getSceneDrawers is not null &&
                getSceneShouldDraw is not null && getNpcShouldDraw is not null && getNpcAssocType is not null)
            {
                bool anyActive = false;
                List<TSceneDrawer>? scenes = getSceneDrawers();
                if (scenes is not null)
                {
                    for (int i = 0; i < scenes.Count; i++)
                    {
                        TSceneDrawer? sd = scenes[i];
                        if (sd is not null && getSceneShouldDraw(sd))
                        {
                            anyActive = true;
                            break;
                        }
                    }
                }

                if (!anyActive)
                {
                    List<TNpcDrawer>? npcs = getNpcDrawers();
                    if (npcs is not null)
                    {
                        for (int i = 0; i < npcs.Count; i++)
                        {
                            TNpcDrawer? nd = npcs[i];
                            if (nd is not null && getNpcShouldDraw(nd) && NPC.AnyNPCs(getNpcAssocType(nd)))
                            {
                                anyActive = true;
                                break;
                            }
                        }
                    }
                }

                if (!anyActive)
                {
                    opt.DrawerIdleSkips++;
                    return;
                }
            }

            orig(self, gt);
        }
    }

    private static class BloomLineBridge<TDrawInfo> where TDrawInfo : struct
    {
        private static Func<TDrawInfo, float>? getOpacity;
        private static Func<TDrawInfo, Vector2>? getScale;

        public static bool Initialize()
        {
            try
            {
                Type t = typeof(TDrawInfo);
                FieldInfo? opacityField = t.GetField("Opacity", InstanceAny);
                FieldInfo? scaleField = t.GetField("Scale", InstanceAny);
                if (opacityField is null || opacityField.FieldType != typeof(float) ||
                    scaleField is null || scaleField.FieldType != typeof(Vector2))
                {
                    return false;
                }

                ParameterExpression p = Expression.Parameter(t, "info");
                getOpacity = Expression.Lambda<Func<TDrawInfo, float>>(Expression.Field(p, opacityField), p)
                    .Compile(preferInterpretation: true);
                getScale = Expression.Lambda<Func<TDrawInfo, Vector2>>(Expression.Field(p, scaleField), p)
                    .Compile(preferInterpretation: true);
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
            getOpacity = null;
            getScale = null;
        }

        public static void OnDrawBloomLineTelegraph(
            Action<Vector2, TDrawInfo, bool, Vector2?> orig,
            Vector2 drawPosition,
            TDrawInfo drawInfo,
            bool resetSpritebatch,
            Vector2? resolution)
        {
            InfernumOptimizer? opt = activeInstance;
            if (opt is not null && opt.active && !Main.gameMenu && getOpacity is not null && getScale is not null)
            {
                float opacity = getOpacity(drawInfo);
                if (opacity <= 0.005f)
                {
                    opt.TelegraphCulled++;
                    return;
                }

                Vector2 scale = getScale(drawInfo);
                if (Math.Abs(scale.X) <= 0.5f || Math.Abs(scale.Y) <= 0.5f)
                {
                    opt.TelegraphCulled++;
                    return;
                }

                Vector2 zoom = Main.GameViewMatrix?.Zoom ?? Vector2.One;
                float zx = Math.Max(zoom.X, 0.25f);
                float zy = Math.Max(zoom.Y, 0.25f);
                float halfW = Main.screenWidth * 0.5f;
                float halfH = Main.screenHeight * 0.5f;
                float visHalfW = halfW / zx;
                float visHalfH = halfH / zy;
                float padX = Math.Abs(scale.X) * 0.55f + 180f;
                float padY = Math.Abs(scale.Y) * 0.55f + 180f;

                if (Math.Abs(drawPosition.X - halfW) > visHalfW + padX ||
                    Math.Abs(drawPosition.Y - halfH) > visHalfH + padY)
                {
                    opt.TelegraphCulled++;
                    return;
                }
            }

            orig(drawPosition, drawInfo, resetSpritebatch, resolution);
        }
    }

    // =========================================================================
    // Reflection & Cleanup Helpers
    // =========================================================================

    private static bool[] BuildProjAssignableMask(Type ifaceType)
    {
        int count = Math.Max(ProjectileLoader.ProjectileCount, ProjectileID.Count);
        bool[] mask = new bool[count];
        try
        {
            for (int t = ProjectileID.Count; t < count; t++)
            {
                ModProjectile? mp = ProjectileLoader.GetProjectile(t);
                if (mp is not null && ifaceType.IsAssignableFrom(mp.GetType()))
                    mask[t] = true;
            }
        }
        catch { }
        return mask;
    }

    private static bool[] BuildNpcAssignableMask(Type ifaceType)
    {
        int count = Math.Max(NPCLoader.NPCCount, 688);
        bool[] mask = new bool[count];
        try
        {
            MethodInfo? getNpc = typeof(NPCLoader).GetMethod("GetNPC", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(int) }, null);
            if (getNpc is null)
                return mask;

            int start = 688;
            FieldInfo? cf = typeof(NPCID).GetField("Count", BindingFlags.Public | BindingFlags.Static);
            if (cf is not null && cf.GetValue(null) is IConvertible conv)
                start = conv.ToInt32(null);

            for (int t = start; t < count; t++)
            {
                if (getNpc.Invoke(null, new object[] { t }) is ModNPC mn && ifaceType.IsAssignableFrom(mn.GetType()))
                    mask[t] = true;
            }
        }
        catch { }
        return mask;
    }

    private static Type? FindTypeByName(Assembly asm, string simpleName)
    {
        try
        {
            Type[] types = asm.GetTypes();
            for (int i = 0; i < types.Length; i++)
            {
                if (types[i] is not null && string.Equals(types[i].Name, simpleName, StringComparison.Ordinal))
                    return types[i];
            }
        }
        catch (ReflectionTypeLoadException ex)
        {
            for (int i = 0; i < ex.Types.Length; i++)
            {
                Type? t = ex.Types[i];
                if (t is not null && string.Equals(t.Name, simpleName, StringComparison.Ordinal))
                    return t;
            }
        }
        catch { }
        return null;
    }

    private static MemberInfo? FindInstanceMember(Type type, string name)
        => (MemberInfo?)type.GetProperty(name, InstanceAny) ?? type.GetField(name, InstanceAny);

    private static bool TryGetBool(MemberInfo? m, object? target, out bool val)
    {
        val = false;
        if (m is null || target is null)
            return false;
        try
        {
            object? raw = m is PropertyInfo p && p.CanRead ? p.GetValue(target) : (m is FieldInfo f ? f.GetValue(target) : null);
            if (raw is bool b)
            {
                val = b;
                return true;
            }
        }
        catch { }
        return false;
    }

    private static void SetBool(MemberInfo m, object target, bool val)
    {
        if (m is PropertyInfo p && p.CanWrite && p.PropertyType == typeof(bool))
            p.SetValue(target, val);
        else if (m is FieldInfo f && !f.IsInitOnly && f.FieldType == typeof(bool))
            f.SetValue(target, val);
    }

    internal void Reset()
    {
        active = false;
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        RestoreInfernumConfig();

        for (int i = hooks.Count - 1; i >= 0; i--)
        {
            try { hooks[i].Dispose(); } catch { }
        }
        hooks.Clear();

        for (int i = bridgeCleanups.Count - 1; i >= 0; i--)
        {
            try { bridgeCleanups[i](); } catch { }
        }
        bridgeCleanups.Clear();

        infernumDetected = false;
        yieldedToUO = false;
        infernumCfgObj = null;
        reducedGfxMember = null;
        flashbangMember = null;
        hasOrigReducedGfx = false;
        hasOrigFlashbang = false;
        scalNpcType = -1;
        setFireDrawerShouldUpdate = null;
        waterSceneInstance = null;
        waterSceneType = null;
        getWaterMetaballShouldRender = null;
        shadowProjType1 = -1;
        shadowProjType2 = -1;
        shadowProjType3 = -1;
        setShadowProjsExist = null;
        shadowScanTick = uint.MaxValue;
        shadowScanHasAny = false;
        aboveWaterProjTypes = null;
        specializedProjTypes = null;
        overlayScanTick = uint.MaxValue;
        overlayHasAboveWater = false;
        overlayHasSpecialized = false;
        trailScratch.Clear();
        trailScratchInUse = false;

        BlurFlashBlocked = 0;
        FluidLeakSkips = 0;
        HellLavaSkips = 0;
        PixelationSkips = 0;
        DrawerIdleSkips = 0;
        ShadowIdleSkips = 0;
        OverlayIdleSkips = 0;
        TelegraphCulled = 0;
        TrailBuffered = 0;
    }
}
