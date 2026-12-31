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
using Terraria.ModLoader;

namespace Dimensity8300AIO.WotgLe;

/// <summary>
/// Aggressive low-end GPU/RT/shader stripper for Wrath of the Gods (NoxusBoss) +
/// Wrath of the Machines (WoTM) + Luminance.
/// - Yields ALL overlapping hooks cleanly when stacked with AIO 3 (0 duplicate hooks!) or UltraOptimizer.
/// - Launcher v0.2.2+ compliant: yields Particle.Spawn &amp; MetaballManager.PrepareMetaballTargets
///   when MobilePerfLuminance is active.
/// - Preserves 100% of boss hitboxes, attacks, projectiles, telegraphs, and gameplay-essential
///   WOTG filters (ClockDeathZone, LightSlashesOverlay, SolynTentInterior).
/// - Locks lean Luminance &amp; WOTG client configs with guaranteed 100% restoration on menu/Reset().
/// </summary>
internal sealed class WotgLeStripper
{
    private const BindingFlags AnyFlags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceDecl = InstanceAny | BindingFlags.DeclaredOnly;

    private static readonly string[] EssentialFilterKeywords =
    {
        "ClockDeathZone", "LightSlashesOverlay", "SolynTentInterior"
    };

    private readonly struct SavedConfigValue
    {
        internal readonly object Target;
        internal readonly MemberInfo Member;
        internal readonly object? OriginalValue;

        internal SavedConfigValue(object target, MemberInfo member, object? originalValue)
        {
            Target = target;
            Member = member;
            OriginalValue = originalValue;
        }
    }

    private static WotgLeStripper? activeInstance;

    private readonly List<IDisposable> hooks = new();
    private readonly List<SavedConfigValue> savedConfigs = new();
    private readonly List<Func<IList?>> metaballLists = new();

    private WotgLeConfig cfg = new();
    private bool active;
    private bool yieldedToUO;
    private bool stackedWithAio3;
    private bool yieldedLumParticleSpawn;
    private bool yieldedLumMetaballPrepare;
    private int liveThermalState = AioThermalGovernor.StateCool;
    private bool liveBossActive;

    // Luminance pool handles (bound even when stacked with AIO 3 so RAM guard can trim pools!)
    private IList? lumActiveParticles;
    private Func<object, Vector2>? lumParticlePosGetter;
    private int lumSpawnSeq;

    // Luminance ManagedScreenFilter guard
    private FieldInfo? lumFiltersDictField;
    private Action<object, float>? lumFilterOpacitySetter;
    private Action<object, bool>? lumFilterIsActiveSetter;

    // WOTG CosmicBackgroundSystem downscaler
    private Type? cosmicBgType;
    private PropertyInfo? cosmicHasLoadedProp;
    private PropertyInfo? cosmicFractalProp;
    private FieldInfo? cosmicDataField;
    private bool cosmicDownscaled;
    private int cosmicAttemptTicks;

    // WOTG ArbitraryScreenDistortionSystem drain
    private FieldInfo? screenDistortQueueField;
    private FieldInfo? screenDistortQueue2Field;
    private MethodInfo? queueClearMethod;

    // WOTG AvatarOtherworldyThornRenderManager idle skip
    private int avatarThornProjType = -1;
    private Action<bool>? setAvatarThornsRendered;
    private uint avatarThornScanTick = uint.MaxValue;
    private bool avatarThornFoundAny;

    // WoTM hooks state
    private Action<object, Main>? invokeWotmDrawProjOrig;
    private uint wotmHadesCalls;
    private uint wotmAresCalls;
    private uint wotmTwinsCalls;

    private uint metaballPrepSeq;

    internal int HookCount => hooks.Count;
    internal int ConfigsLocked => savedConfigs.Count;
    internal bool CosmicDownscaled => cosmicDownscaled;
    internal bool YieldedLumParticleSpawn => yieldedLumParticleSpawn;
    internal bool YieldedLumMetaballPrepare => yieldedLumMetaballPrepare;

    internal int LumParticlesBlocked { get; private set; }
    internal int LumParticlesTrimmed { get; private set; }
    internal int WotgShadersStripped { get; private set; }
    internal int WotmFxStripped { get; private set; }
    internal int SkiesSkipped { get; private set; }
    internal int AvatarThornSkips { get; private set; }
    internal int TerminusCatches { get; private set; }

    internal void Bind(
        Assembly? wotgAsm,
        Assembly? wotmAsm,
        Assembly? lumAsm,
        WotgLeConfig config,
        AioCompanion companion,
        bool isStackedWithAio3,
        bool isYieldedToUO,
        AioPatchHealth health)
    {
        Reset();
        cfg = config;
        stackedWithAio3 = isStackedWithAio3;
        yieldedToUO = isYieldedToUO;
        activeInstance = this;
        active = true;

        // Always bind read-only Luminance pools so WotgLowRamGuard can trim under RAM pressure.
        if (lumAsm is not null)
            BindReadOnlyLuminancePools(lumAsm);

        if (yieldedToUO)
        {
            health.RecordYielded("LewStripper", "UO");
            return;
        }

        // Lock lean Luminance & WOTG configs (restored 100% on menu/Reset)
        if (cfg.LockModConfigs && !stackedWithAio3)
        {
            if (lumAsm is not null)
                LockLuminanceClientConfig(lumAsm);
            if (wotgAsm is not null)
                LockWotgClientConfig(wotgAsm);
        }

        if (stackedWithAio3)
        {
            // Zero duplicate hooks when AIO 3 is also enabled! AIO 3 tightens its budgets automatically via Hub v3.
            health.RecordYielded("LewSharedHooks", "AIO_3(tightened)");
            return;
        }

        int lumHooks = lumAsm is not null ? InstallLuminanceLeanHooks(lumAsm, companion) : 0;
        int wotgHooks = (wotgAsm is not null && cfg.StripWotgShaders) ? InstallWotgStripHooks(wotgAsm) : 0;
        int wotmHooks = (wotmAsm is not null && cfg.StripWotmFx) ? InstallWotmStripHooks(wotmAsm) : 0;

        int total = hooks.Count;
        if (total > 0 || savedConfigs.Count > 0)
            health.RecordActive("LewStripper", total, $"lum={lumHooks},wotg={wotgHooks},wotm={wotmHooks},cfg={savedConfigs.Count}");
        else
            health.RecordAutoDisabled("LewStripper", "no_targets");
    }

    internal void SyncState(int thermalState, bool bossActive, ulong tick)
    {
        liveThermalState = thermalState;
        liveBossActive = bossActive;

        if (!active || yieldedToUO || stackedWithAio3)
            return;

        if (Main.gameMenu)
            return;

        // One-shot CosmicBackgroundSystem VRAM/RAM downscale once loaded
        if (!cosmicDownscaled && cosmicBgType is not null && cfg.StripWotgShaders && cosmicAttemptTicks < 40)
        {
            cosmicAttemptTicks++;
            TryDownscaleCosmicFractal();
        }

        // Periodic Luminance particle & metaball budget enforcement
        if ((tick % 6UL) == 0UL)
        {
            TrimLuminanceParticlesTo(cfg.EffectiveParticleCap(thermalState));
            TrimLuminanceMetaballsTo(cfg.EffectiveMetaballCap(thermalState));
        }
    }

    internal void TrimPoolsUnderRamPressure()
    {
        TrimLuminanceParticlesTo(Math.Max(24, cfg.LumParticleCap / 2));
        TrimLuminanceMetaballsTo(Math.Max(12, cfg.LumMetaballCap / 2));
    }

    internal void ClearPoolsOnWorldUnload()
    {
        try { lumActiveParticles?.Clear(); } catch { }
        for (int i = 0; i < metaballLists.Count; i++)
        {
            try { metaballLists[i]()?.Clear(); } catch { }
        }
    }

    internal string BuildBootSummary()
    {
        if (yieldedToUO)
            return "strip=yielded(UO)";
        if (stackedWithAio3)
            return "strip=yielded(AIO_3)";
        return $"strip={hooks.Count}h(cfgLock={savedConfigs.Count},lumYield=p:{yieldedLumParticleSpawn}/m:{yieldedLumMetaballPrepare})";
    }

    // =========================================================================
    // 1. Read-Only Luminance Pools + Config Locking
    // =========================================================================
    private void BindReadOnlyLuminancePools(Assembly lumAsm)
    {
        try
        {
            Type? pmType = lumAsm.GetType("Luminance.Core.Graphics.ParticleManager", throwOnError: false);
            if (pmType is not null)
            {
                lumActiveParticles = pmType.GetProperty("ActiveParticles", StaticAny)?.GetValue(null) as IList
                    ?? pmType.GetField("ActiveParticles", StaticAny)?.GetValue(null) as IList;
            }

            Type? prtType = lumAsm.GetType("Luminance.Core.Graphics.Particle", throwOnError: false);
            if (prtType is not null)
            {
                FieldInfo? posF = prtType.GetField("Position", InstanceAny);
                if (posF is not null && posF.FieldType == typeof(Vector2))
                {
                    ParameterExpression p = Expression.Parameter(typeof(object), "p");
                    lumParticlePosGetter = Expression.Lambda<Func<object, Vector2>>(
                        Expression.Field(Expression.Convert(p, prtType), posF), p)
                        .Compile(preferInterpretation: true);
                }
            }
        }
        catch { }

        try
        {
            Type? mbMgr = lumAsm.GetType("Luminance.Core.Graphics.MetaballManager", throwOnError: false);
            IList? mbs = mbMgr?.GetField("metaballs", StaticAny)?.GetValue(null) as IList
                ?? mbMgr?.GetProperty("Metaballs", StaticAny)?.GetValue(null) as IList;
            if (mbs is not null)
            {
                for (int i = 0; i < mbs.Count; i++)
                {
                    object? mb = mbs[i];
                    if (mb is null) continue;
                    Type mt = mb.GetType();
                    FieldInfo? pf = mt.GetField("Particles", InstanceAny) ?? mt.GetField("particles", InstanceAny);
                    if (pf is not null && typeof(IList).IsAssignableFrom(pf.FieldType))
                    {
                        object captured = mb;
                        FieldInfo capturedF = pf;
                        metaballLists.Add(() => capturedF.GetValue(captured) as IList);
                    }
                    else
                    {
                        PropertyInfo? pp = mt.GetProperty("Particles", InstanceAny);
                        if (pp is not null && pp.CanRead && typeof(IList).IsAssignableFrom(pp.PropertyType))
                        {
                            object captured = mb;
                            PropertyInfo capturedP = pp;
                            metaballLists.Add(() => capturedP.GetValue(captured) as IList);
                        }
                    }
                }
            }
        }
        catch { }
    }

    private void LockLuminanceClientConfig(Assembly lumAsm)
    {
        try
        {
            Type? cfgType = lumAsm.GetType("Luminance.Core.Config", throwOnError: false)
                ?? FindTypeBySuffix(lumAsm, "Config");
            if (cfgType is null)
                return;

            object? inst = ResolveModConfigInstance(cfgType);
            if (inst is null)
                return;

            TryLockMember(inst, cfgType, "ScreenshakeModifier", 0);
            TryLockMember(inst, cfgType, "MaxParticles", cfg.LumParticleCap);
            TryLockMember(inst, cfgType, "ParticlesLimit", cfg.LumParticleCap);
        }
        catch { }
    }

    private void LockWotgClientConfig(Assembly wotgAsm)
    {
        try
        {
            Type? cfgType = wotgAsm.GetType("NoxusBoss.Core.Configuration.WoTGConfig", throwOnError: false)
                ?? FindTypeBySuffix(wotgAsm, "WoTGConfig");
            if (cfgType is null)
                return;

            object? inst = ResolveModConfigInstance(cfgType);
            if (inst is null)
                return;

            TryLockMember(inst, cfgType, "VisualOverlayIntensity", 0f);
            TryLockMember(inst, cfgType, "ScreenShatterEffects", false);
            TryLockMember(inst, cfgType, "PhotosensitivityMode", true);
        }
        catch { }
    }

    private static object? ResolveModConfigInstance(Type cfgType)
    {
        object? inst = cfgType.GetProperty("Instance", StaticAny)?.GetValue(null)
            ?? cfgType.GetField("Instance", StaticAny)?.GetValue(null);
        if (inst is not null)
            return inst;

        try
        {
            MethodInfo? m = typeof(ModContent).GetMethod("GetInstance", BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
            return m?.MakeGenericMethod(cfgType).Invoke(null, null);
        }
        catch
        {
            return null;
        }
    }

    private void TryLockMember(object target, Type type, string name, object newValue)
    {
        try
        {
            MemberInfo? m = (MemberInfo?)type.GetProperty(name, InstanceAny) ?? type.GetField(name, InstanceAny);
            if (m is PropertyInfo p && p.CanRead && p.CanWrite)
            {
                object? orig = p.GetValue(target);
                object converted = Convert.ChangeType(newValue, p.PropertyType);
                savedConfigs.Add(new SavedConfigValue(target, p, orig));
                p.SetValue(target, converted);
            }
            else if (m is FieldInfo f && !f.IsInitOnly)
            {
                object? orig = f.GetValue(target);
                object converted = Convert.ChangeType(newValue, f.FieldType);
                savedConfigs.Add(new SavedConfigValue(target, f, orig));
                f.SetValue(target, converted);
            }
        }
        catch { }
    }

    private void RestoreLockedConfigs()
    {
        for (int i = savedConfigs.Count - 1; i >= 0; i--)
        {
            SavedConfigValue sv = savedConfigs[i];
            try
            {
                if (sv.Member is PropertyInfo p && p.CanWrite)
                    p.SetValue(sv.Target, sv.OriginalValue);
                else if (sv.Member is FieldInfo f && !f.IsInitOnly)
                    f.SetValue(sv.Target, sv.OriginalValue);
            }
            catch { }
        }
        savedConfigs.Clear();
    }

    // =========================================================================
    // 2. Luminance Lean Hooks (Launcher v0.2.2+ MobilePerfLuminance Compliant)
    // =========================================================================
    private int InstallLuminanceLeanHooks(Assembly lumAsm, AioCompanion companion)
    {
        int hooked = 0;

        // 2a. Particle.Spawn() gate (returns Particle! YIELD to Launcher v0.2.2+ MobilePerfLuminance!)
        if (companion.YieldLuminanceParticleAndMetaballToLauncher)
        {
            yieldedLumParticleSpawn = true;
        }
        else
        {
            try
            {
                Type? prtType = lumAsm.GetType("Luminance.Core.Graphics.Particle", throwOnError: false);
                MethodInfo? spawnM = prtType?.GetMethod("Spawn", InstanceAny, null, Type.EmptyTypes, null);
                if (prtType is not null && spawnM is not null && !spawnM.IsStatic && spawnM.ReturnType == prtType)
                {
                    MethodInfo closed = typeof(WotgLeStripper)
                        .GetMethod(nameof(OnLumParticleSpawn), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(prtType);
                    Type origType = typeof(Func<,>).MakeGenericType(prtType, prtType);
                    Type hookType = typeof(Func<,,>).MakeGenericType(origType, prtType, prtType);
                    hooks.Add(RuntimeHookHelper.Create(spawnM, Delegate.CreateDelegate(hookType, closed)));
                    hooked++;
                }
            }
            catch { }
        }

        // 2b. MetaballManager.PrepareMetaballTargets 20 Hz cadence (instance method; YIELD to Launcher v0.2.2+!)
        if (companion.YieldLuminanceParticleAndMetaballToLauncher)
        {
            yieldedLumMetaballPrepare = true;
        }
        else
        {
            try
            {
                Type? mbMgr = lumAsm.GetType("Luminance.Core.Graphics.MetaballManager", throwOnError: false);
                MethodInfo? prepM = mbMgr?.GetMethod("PrepareMetaballTargets", AnyFlags, null, Type.EmptyTypes, null);
                if (mbMgr is not null && prepM is not null && prepM.ReturnType == typeof(void))
                {
                    if (prepM.IsStatic)
                    {
                        hooks.Add(RuntimeHookHelper.Create(prepM, (Action<Action>)OnLumPrepareMetaballsStatic));
                    }
                    else
                    {
                        MethodInfo closed = typeof(WotgLeStripper)
                            .GetMethod(nameof(OnLumPrepareMetaballsInst), BindingFlags.Static | BindingFlags.NonPublic)!
                            .MakeGenericMethod(mbMgr);
                        Type origType = typeof(Action<>).MakeGenericType(mbMgr);
                        Type hookType = typeof(Action<,>).MakeGenericType(origType, mbMgr);
                        hooks.Add(RuntimeHookHelper.Create(prepM, Delegate.CreateDelegate(hookType, closed)));
                    }
                    hooked++;
                }
            }
            catch { }
        }

        // 2c. ShaderManager.ApplyScreenFilters(RT, RT, RT, Color) strip (preserving gameplay-essential filters!)
        if (!companion.YieldLuminanceScreenFiltersToCompanion)
        {
            try
            {
                Type? smType = lumAsm.GetType("Luminance.Core.Graphics.ShaderManager", throwOnError: false);
                Type? msfType = lumAsm.GetType("Luminance.Core.Graphics.ManagedScreenFilter", throwOnError: false);
                MethodInfo? applyM = smType?.GetMethod(
                    "ApplyScreenFilters",
                    StaticAny,
                    null,
                    new[] { typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(Color) },
                    null);
                if (smType is not null && msfType is not null && applyM is not null && applyM.ReturnType == typeof(void))
                {
                    lumFiltersDictField = smType.GetField("filters", StaticAny);
                    PropertyInfo? opProp = msfType.GetProperty("Opacity", InstanceAny);
                    PropertyInfo? actProp = msfType.GetProperty("IsActive", InstanceAny);

                    if (opProp is not null && opProp.CanWrite && opProp.PropertyType == typeof(float))
                    {
                        ParameterExpression pObj = Expression.Parameter(typeof(object), "o");
                        ParameterExpression pVal = Expression.Parameter(typeof(float), "v");
                        lumFilterOpacitySetter = Expression.Lambda<Action<object, float>>(
                            Expression.Assign(Expression.Property(Expression.Convert(pObj, msfType), opProp), pVal),
                            pObj, pVal).Compile(preferInterpretation: true);
                    }
                    if (actProp is not null && actProp.CanWrite && actProp.PropertyType == typeof(bool))
                    {
                        ParameterExpression pObj = Expression.Parameter(typeof(object), "o");
                        ParameterExpression pVal = Expression.Parameter(typeof(bool), "v");
                        lumFilterIsActiveSetter = Expression.Lambda<Action<object, bool>>(
                            Expression.Assign(Expression.Property(Expression.Convert(pObj, msfType), actProp), pVal),
                            pObj, pVal).Compile(preferInterpretation: true);
                    }

                    hooks.Add(RuntimeHookHelper.Create(
                        applyM,
                        (Action<Action<RenderTarget2D, RenderTarget2D, RenderTarget2D, Color>, RenderTarget2D, RenderTarget2D, RenderTarget2D, Color>)OnLumApplyScreenFilters));
                    hooked++;
                }
            }
            catch { }
        }

        return hooked;
    }

    private static TParticle OnLumParticleSpawn<TParticle>(Func<TParticle, TParticle> orig, TParticle self)
        where TParticle : class
    {
        WotgLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && self is not null && !Main.gameMenu && !Main.dedServ)
        {
            int cap = opt.cfg.EffectiveParticleCap(opt.liveThermalState);
            IList? list = opt.lumActiveParticles;
            if (list is not null && list.Count >= cap)
            {
                opt.LumParticlesBlocked++;
                return self;
            }

            if (opt.lumParticlePosGetter is not null)
            {
                Vector2 pos = opt.lumParticlePosGetter(self);
                float margin = opt.cfg.CullMarginPx;
                if (pos.X < Main.screenPosition.X - margin ||
                    pos.X > Main.screenPosition.X + Main.screenWidth + margin ||
                    pos.Y < Main.screenPosition.Y - margin ||
                    pos.Y > Main.screenPosition.Y + Main.screenHeight + margin)
                {
                    opt.LumParticlesBlocked++;
                    return self;
                }
            }

            if (opt.cfg.IsExtreme4Gb || opt.liveThermalState >= AioThermalGovernor.StateWarm)
            {
                int seq = ++opt.lumSpawnSeq;
                if ((seq & 1) != 0)
                {
                    opt.LumParticlesBlocked++;
                    return self;
                }
            }
        }
        return orig(self!);
    }

    private static void OnLumPrepareMetaballsStatic(Action orig)
    {
        WotgLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu)
        {
            uint seq = opt.metaballPrepSeq++;
            if (seq > 0u && (seq % 3u) != 0u) // 20 Hz cadence after initial warmup
            {
                opt.WotgShadersStripped++;
                return;
            }
        }
        orig();
    }

    private static void OnLumPrepareMetaballsInst<TMgr>(Action<TMgr> orig, TMgr self) where TMgr : class
    {
        WotgLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu)
        {
            uint seq = opt.metaballPrepSeq++;
            if (seq > 0u && (seq % 3u) != 0u)
            {
                opt.WotgShadersStripped++;
                return;
            }
        }
        orig(self);
    }

    private static void OnLumApplyScreenFilters(
        Action<RenderTarget2D, RenderTarget2D, RenderTarget2D, Color> orig,
        RenderTarget2D finalTexture,
        RenderTarget2D screenTarget1,
        RenderTarget2D screenTarget2,
        Color clearColor)
    {
        WotgLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu && opt.lumFiltersDictField is not null)
        {
            try
            {
                if (opt.lumFiltersDictField.GetValue(null) is IDictionary dict)
                {
                    foreach (DictionaryEntry entry in dict)
                    {
                        string key = entry.Key?.ToString() ?? string.Empty;
                        object? flt = entry.Value;
                        if (flt is null || IsEssentialFilter(key))
                            continue;

                        opt.lumFilterOpacitySetter?.Invoke(flt, 0f);
                        opt.lumFilterIsActiveSetter?.Invoke(flt, false);
                        opt.WotgShadersStripped++;
                    }
                }
            }
            catch { }
        }
        orig(finalTexture, screenTarget1, screenTarget2, clearColor);
    }

    private static bool IsEssentialFilter(string key)
    {
        for (int i = 0; i < EssentialFilterKeywords.Length; i++)
        {
            if (key.Contains(EssentialFilterKeywords[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    // =========================================================================
    // 3. WOTG (NoxusBoss) Aggressive Low-End GPU/Shader Strip
    // =========================================================================
    private int InstallWotgStripHooks(Assembly wotgAsm)
    {
        int hooked = 0;

        // 3a. CosmicBackgroundSystem VRAM/RAM downscale handle
        try
        {
            cosmicBgType = FindTypeBySuffix(wotgAsm, "CosmicBackgroundSystem");
            if (cosmicBgType is not null)
            {
                cosmicHasLoadedProp = cosmicBgType.GetProperty("HasLoaded", StaticAny);
                cosmicFractalProp = cosmicBgType.GetProperty("FractalTexture", StaticAny)
                    ?? cosmicBgType.GetProperty("CosmicTarget", StaticAny);
                cosmicDataField = cosmicBgType.GetField("fractalData", StaticAny);
            }
        }
        catch { }

        // 3b. GenesisGrassTargetManager 8x MSAA + Depth24 RT skip
        hooked += TryHookStaticVoid(wotgAsm, "NoxusBoss.Content.Tiles.GenesisComponents.GenesisGrassTargetManager", "RenderToGrassTargetWrapper", OnSkipWotgShaderPass);

        // 3c. TileTargetManagers (RecordTiles + RecordLiquids — instance void methods)
        Type? tileMgrType = FindTypeBySuffix(wotgAsm, "TileTargetManagers");
        if (tileMgrType is not null)
        {
            hooked += TryHookInstanceVoid(tileMgrType, "RecordTiles", nameof(OnSkipWotgInstPass));
            hooked += TryHookInstanceVoid(tileMgrType, "RecordLiquids", nameof(OnSkipWotgInstPass));
        }

        // 3d. MistRenderingSystem 20-step raymarcher (UpdateMistTargetWrapper — instance void method)
        Type? mistType = FindTypeBySuffix(wotgAsm, "MistRenderingSystem");
        if (mistType is not null)
            hooked += TryHookInstanceVoid(mistType, "UpdateMistTargetWrapper", nameof(OnSkipWotgInstPass));

        // 3e. ArbitraryScreenDistortionSystem.UpdateTargets (instance void + Queue.Clear drain so zero memory leak!)
        try
        {
            Type? sdType = FindTypeBySuffix(wotgAsm, "ArbitraryScreenDistortionSystem");
            if (sdType is not null)
            {
                screenDistortQueueField = sdType.GetField("distortionActionQueue", AnyFlags);
                screenDistortQueue2Field = sdType.GetField("distortionExclusionActionQueue", AnyFlags);
                queueClearMethod = screenDistortQueueField?.FieldType.GetMethod("Clear", AnyFlags, null, Type.EmptyTypes, null);
                hooked += TryHookInstanceVoid(sdType, "UpdateTargets", nameof(OnSkipScreenDistortionInst));
            }
        }
        catch { }

        // 3f. AvatarOtherworldyThornRenderManager.PrepareTarget O(1) lossless idle skip
        hooked += InstallAvatarThornIdleSkip(wotgAsm);

        // 3g. NamelessDeitySkyTargetManager.DownscaleFactor getter hook -> 0.25f
        try
        {
            Type? ndSky = FindTypeBySuffix(wotgAsm, "NamelessDeitySkyTargetManager");
            PropertyInfo? dsProp = ndSky?.GetProperty("DownscaleFactor", AnyFlags);
            MethodInfo? dsGet = dsProp?.GetGetMethod(true);
            if (dsGet is not null && dsGet.IsStatic && dsGet.ReturnType == typeof(float))
            {
                hooks.Add(RuntimeHookHelper.Create(dsGet, (Func<Func<float>, float>)OnGetNamelessDownscale));
                hooked++;
            }
        }
        catch { }

        // 3h. NoxusBoss CustomSky shaders (bossSkyMode != keep)
        if (cfg.BossSkyMode != "keep")
            hooked += InstallModCustomSkySkips(wotgAsm, "NoxusBoss");

        // 3i. Terminus KeyNotFoundException crash guard
        hooked += InstallTerminusGuards(wotgAsm);

        return hooked;
    }

    private int TryHookInstanceVoid(Type targetType, string methodName, string localGenericHandlerName)
    {
        try
        {
            MethodInfo? m = targetType.GetMethod(methodName, AnyFlags, null, Type.EmptyTypes, null);
            if (m is null || m.IsStatic || m.ReturnType != typeof(void))
                return 0;

            MethodInfo closed = typeof(WotgLeStripper)
                .GetMethod(localGenericHandlerName, BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(targetType);
            Type origType = typeof(Action<>).MakeGenericType(targetType);
            Type hookType = typeof(Action<,>).MakeGenericType(origType, targetType);
            hooks.Add(RuntimeHookHelper.Create(m, Delegate.CreateDelegate(hookType, closed)));
            return 1;
        }
        catch { return 0; }
    }

    private static float OnGetNamelessDownscale(Func<float> orig)
    {
        WotgLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu)
            return 0.25f;
        return orig();
    }

    private static void OnSkipWotgInstPass<TSelf>(Action<TSelf> orig, TSelf self) where TSelf : class
    {
        WotgLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu)
        {
            opt.WotgShadersStripped++;
            return;
        }
        orig(self);
    }

    private static void OnSkipScreenDistortionInst<TSelf>(Action<TSelf> orig, TSelf self) where TSelf : class
    {
        WotgLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu)
        {
            try
            {
                if (opt.queueClearMethod is not null)
                {
                    object? q1 = opt.screenDistortQueueField?.GetValue(opt.screenDistortQueueField.IsStatic ? null : self);
                    if (q1 is not null) opt.queueClearMethod.Invoke(q1, null);
                    object? q2 = opt.screenDistortQueue2Field?.GetValue(opt.screenDistortQueue2Field.IsStatic ? null : self);
                    if (q2 is not null) opt.queueClearMethod.Invoke(q2, null);
                }
            }
            catch { }
            opt.WotgShadersStripped++;
            return;
        }
        orig(self);
    }

    private void TryDownscaleCosmicFractal()
    {
        if (cosmicBgType is null || cfg.CosmicFractalSize <= 0)
            return;

        try
        {
            if (cosmicHasLoadedProp is not null && cosmicHasLoadedProp.GetValue(null) is bool loaded && !loaded)
                return;

            object? targetObj = cosmicFractalProp?.GetValue(null);
            if (targetObj is RenderTarget2D rt && !rt.IsDisposed && rt.Width > cfg.CosmicFractalSize)
            {
                GraphicsDevice? gd = Main.instance?.GraphicsDevice;
                if (gd is not null && !gd.IsDisposed && cosmicFractalProp is not null && cosmicFractalProp.CanWrite)
                {
                    int sz = Math.Clamp(cfg.CosmicFractalSize, 64, 512);
                    var small = new RenderTarget2D(gd, sz, sz, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.DiscardContents);
                    cosmicFractalProp.SetValue(null, small);
                    try { rt.Dispose(); } catch { }
                    if (cosmicDataField is not null && !cosmicDataField.IsInitOnly)
                        cosmicDataField.SetValue(null, null);
                    cosmicDownscaled = true;
                }
            }
        }
        catch { }
    }

    private int InstallAvatarThornIdleSkip(Assembly noxusAsm)
    {
        try
        {
            Type? thornMgr = noxusAsm.GetType(
                "NoxusBoss.Content.NPCs.Bosses.Avatar.SpecificEffectManagers.AvatarOtherworldyThornRenderManager",
                throwOnError: false);
            if (thornMgr is null)
                return 0;

            Mod? noxusMod = AioCompanion.TryFindMod("NoxusBoss");
            if (noxusMod is null || !noxusMod.TryFind<ModProjectile>("OtherworldlyThorn", out ModProjectile? thornProj) || thornProj is null)
                return 0;

            PropertyInfo? renderedProp = thornMgr.GetProperty("ThornsWereRenderedLastFrame", StaticAny);
            MethodInfo? setRendered = renderedProp?.GetSetMethod(true);
            MethodInfo? prepMethod = thornMgr.GetMethod("PrepareTarget", InstanceDecl, null, Type.EmptyTypes, null);
            if (renderedProp is null || renderedProp.PropertyType != typeof(bool) || setRendered is null ||
                prepMethod is null || prepMethod.ReturnType != typeof(void))
                return 0;

            ParameterExpression b = Expression.Parameter(typeof(bool), "v");
            setAvatarThornsRendered = Expression.Lambda<Action<bool>>(Expression.Call(setRendered, b), b)
                .Compile(preferInterpretation: true);
            avatarThornProjType = thornProj.Type;

            MethodInfo closed = typeof(WotgLeStripper)
                .GetMethod(nameof(OnLewAvatarThornPrepare), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(thornMgr);
            Type origType = typeof(Action<>).MakeGenericType(thornMgr);
            Type hookType = typeof(Action<,>).MakeGenericType(origType, thornMgr);
            hooks.Add(RuntimeHookHelper.Create(prepMethod, Delegate.CreateDelegate(hookType, closed)));
            return 1;
        }
        catch { return 0; }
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

    private static void OnLewAvatarThornPrepare<TSelf>(Action<TSelf> orig, TSelf self) where TSelf : class
    {
        WotgLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu && opt.avatarThornProjType >= 0 && opt.setAvatarThornsRendered is not null)
        {
            if (!opt.HasActiveAvatarThorn())
            {
                opt.setAvatarThornsRendered(false);
                opt.AvatarThornSkips++;
                return;
            }
        }
        orig(self);
    }

    private static void OnSkipWotgShaderPass(Action orig)
    {
        WotgLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu)
        {
            opt.WotgShadersStripped++;
            return;
        }
        orig();
    }

    private int InstallTerminusGuards(Assembly noxusAsm)
    {
        int hooked = 0;
        try
        {
            Type? t1 = noxusAsm.GetType("NoxusBoss.Content.Projectiles.TerminusProjectiveBeam", throwOnError: false);
            MethodInfo? m1 = t1?.GetMethod("RenderPlayerDisintegrationEffect", AnyFlags, null, new[] { typeof(float) }, null);
            if (t1 is not null && m1 is not null && m1.ReturnType == typeof(void))
            {
                if (m1.IsStatic)
                    hooks.Add(RuntimeHookHelper.Create(m1, (Action<Action<float>, float>)OnTerminusGuard1Static));
                else
                {
                    MethodInfo c = typeof(WotgLeStripper).GetMethod(nameof(OnTerminusGuard1Inst), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(t1);
                    Type ot = typeof(Action<,>).MakeGenericType(t1, typeof(float));
                    Type ht = typeof(Action<,,>).MakeGenericType(ot, t1, typeof(float));
                    hooks.Add(RuntimeHookHelper.Create(m1, Delegate.CreateDelegate(ht, c)));
                }
                hooked++;
            }
        }
        catch { }

        try
        {
            Type? t2 = noxusAsm.GetType("NoxusBoss.Content.Projectiles.TerminusStairAppearanceBeam", throwOnError: false);
            MethodInfo? m2 = t2?.GetMethod("RenderPlayerDisintegrationEffect", AnyFlags, null, Type.EmptyTypes, null);
            if (t2 is not null && m2 is not null && m2.ReturnType == typeof(void))
            {
                if (m2.IsStatic)
                    hooks.Add(RuntimeHookHelper.Create(m2, (Action<Action>)OnTerminusGuard2Static));
                else
                {
                    MethodInfo c = typeof(WotgLeStripper).GetMethod(nameof(OnTerminusGuard2Inst), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(t2);
                    Type ot = typeof(Action<>).MakeGenericType(t2);
                    Type ht = typeof(Action<,>).MakeGenericType(ot, t2);
                    hooks.Add(RuntimeHookHelper.Create(m2, Delegate.CreateDelegate(ht, c)));
                }
                hooked++;
            }
        }
        catch { }

        return hooked;
    }

    private static void OnTerminusGuard1Static(Action<float> orig, float v)
    {
        try { orig(v); } catch (KeyNotFoundException) { if (activeInstance is not null) activeInstance.TerminusCatches++; }
    }

    private static void OnTerminusGuard1Inst<TSelf>(Action<TSelf, float> orig, TSelf self, float v) where TSelf : class
    {
        try { orig(self, v); } catch (KeyNotFoundException) { if (activeInstance is not null) activeInstance.TerminusCatches++; }
    }

    private static void OnTerminusGuard2Static(Action orig)
    {
        try { orig(); } catch (KeyNotFoundException) { if (activeInstance is not null) activeInstance.TerminusCatches++; }
    }

    private static void OnTerminusGuard2Inst<TSelf>(Action<TSelf> orig, TSelf self) where TSelf : class
    {
        try { orig(self); } catch (KeyNotFoundException) { if (activeInstance is not null) activeInstance.TerminusCatches++; }
    }

    // =========================================================================
    // 4. WoTM (Wrath of the Machines) Aggressive Low-End Strip
    // =========================================================================
    private int InstallWotmStripHooks(Assembly wotmAsm)
    {
        int hooked = 0;

        // 4a. HeatDistortionSystem.PostUpdateEverything -> skip
        try
        {
            Type? t = wotmAsm.GetType("WoTM.Core.Graphics.EffectManagers.HeatDistortionSystem", throwOnError: false);
            MethodInfo? m = t?.GetMethod("PostUpdateEverything", InstanceDecl, null, Type.EmptyTypes, null);
            if (t is not null && m is not null && m.ReturnType == typeof(void))
            {
                MethodInfo c = typeof(WotgLeStripper).GetMethod(nameof(OnLewWotmHeatSkip), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(t);
                Type ot = typeof(Action<>).MakeGenericType(t);
                Type ht = typeof(Action<,>).MakeGenericType(ot, t);
                hooks.Add(RuntimeHookHelper.Create(m, Delegate.CreateDelegate(ht, c)));
                hooked++;
            }
        }
        catch { }

        // 4b. CustomExoMechsSky.Draw -> skip (when bossSkyMode != keep)
        if (cfg.BossSkyMode != "keep")
            hooked += InstallModCustomSkySkips(wotmAsm, "WoTM");

        // 4c. Hades / Ares / ExoTwins RT 20 Hz cadence (with guaranteed first-frame warmup)
        hooked += TryHookStaticVoid(wotmAsm, "WoTM.Content.NPCs.ExoMechs.SpecificManagers.HadesPostProcessingSystem", "RenderHadesToTarget", OnLewWotmHadesRt);
        hooked += TryHookStaticVoid(wotmAsm, "WoTM.Content.NPCs.ExoMechs.Ares.AresRenderTargetSystem", "RenderToTargetWrapper", OnLewWotmAresRt);
        hooked += TryHookStaticVoid(wotmAsm, "WoTM.Content.NPCs.ExoMechs.ArtemisAndApollo.ExoTwinsRenderTargetSystem", "RenderToTargetWrapper", OnLewWotmTwinsRt);

        // 4d. AresPostProcessingSystem.DrawAresSilhouetteWrapper -> skip 12-tap MotionBlurShader (preserving DrawProjectiles!)
        try
        {
            Type? t = wotmAsm.GetType("WoTM.Content.NPCs.ExoMechs.Ares.AresPostProcessingSystem", throwOnError: false);
            if (t is not null)
            {
                MethodInfo[] methods = t.GetMethods(StaticAny);
                for (int i = 0; i < methods.Length; i++)
                {
                    MethodInfo m = methods[i];
                    if (m.Name != "DrawAresSilhouetteWrapper" || m.ReturnType != typeof(void))
                        continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 2 && typeof(Delegate).IsAssignableFrom(ps[0].ParameterType) && ps[1].ParameterType == typeof(Main))
                    {
                        Type origDelType = ps[0].ParameterType;
                        ParameterExpression dP = Expression.Parameter(typeof(object), "d");
                        ParameterExpression mP = Expression.Parameter(typeof(Main), "m");
                        invokeWotmDrawProjOrig = Expression.Lambda<Action<object, Main>>(
                            Expression.Invoke(Expression.Convert(dP, origDelType), mP), dP, mP)
                            .Compile(preferInterpretation: true);

                        MethodInfo c = typeof(WotgLeStripper).GetMethod(nameof(OnLewAresBlurSkip), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(origDelType);
                        Type ot = typeof(Action<,>).MakeGenericType(origDelType, typeof(Main));
                        Type ht = typeof(Action<,,>).MakeGenericType(ot, origDelType, typeof(Main));
                        hooks.Add(RuntimeHookHelper.Create(m, Delegate.CreateDelegate(ht, c)));
                        hooked++;
                        break;
                    }
                }
            }
        }
        catch { }

        return hooked;
    }

    private static void OnLewWotmHeatSkip<TSelf>(Action<TSelf> orig, TSelf self) where TSelf : class
    {
        WotgLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu)
        {
            opt.WotmFxStripped++;
            return;
        }
        orig(self);
    }

    private static void OnLewWotmHadesRt(Action orig)
    {
        WotgLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu)
        {
            uint seq = opt.wotmHadesCalls++;
            if (seq > 0u && (seq % 3u) != 0u)
            {
                opt.WotmFxStripped++;
                return;
            }
        }
        orig();
    }

    private static void OnLewWotmAresRt(Action orig)
    {
        WotgLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu)
        {
            uint seq = opt.wotmAresCalls++;
            if (seq > 0u && (seq % 3u) != 0u)
            {
                opt.WotmFxStripped++;
                return;
            }
        }
        orig();
    }

    private static void OnLewWotmTwinsRt(Action orig)
    {
        WotgLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu)
        {
            uint seq = opt.wotmTwinsCalls++;
            if (seq > 0u && (seq % 3u) != 0u)
            {
                opt.WotmFxStripped++;
                return;
            }
        }
        orig();
    }

    private static void OnLewAresBlurSkip<TOrig>(Action<TOrig, Main> origHook, TOrig origDrawProj, Main main) where TOrig : Delegate
    {
        WotgLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu && opt.invokeWotmDrawProjOrig is not null)
        {
            opt.WotmFxStripped++;
            opt.invokeWotmDrawProjOrig(origDrawProj, main);
            return;
        }
        origHook(origDrawProj, main);
    }

    // =========================================================================
    // 5. Auto-Discovered CustomSky Strip + Pool Trimmers
    // =========================================================================
    private int InstallModCustomSkySkips(Assembly asm, string namespacePrefix)
    {
        int hooked = 0;
        Type[] types;
        try { types = asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex)
        {
            var valid = new List<Type>(ex.Types.Length);
            for (int i = 0; i < ex.Types.Length; i++)
                if (ex.Types[i] is not null) valid.Add(ex.Types[i]!);
            types = valid.ToArray();
        }
        catch { return 0; }

        for (int i = 0; i < types.Length; i++)
        {
            Type t = types[i];
            if (t.IsAbstract || !typeof(CustomSky).IsAssignableFrom(t))
                continue;
            string ns = t.Namespace ?? string.Empty;
            if (!ns.StartsWith(namespacePrefix, StringComparison.Ordinal))
                continue;

            try
            {
                MethodInfo? drawM = t.GetMethod(
                    "Draw", InstanceDecl, null, new[] { typeof(SpriteBatch), typeof(float), typeof(float) }, null);
                if (drawM is null || drawM.ReturnType != typeof(void))
                    continue;

                MethodInfo closed = typeof(WotgLeStripper)
                    .GetMethod(nameof(OnLewCustomSkyDraw), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(t);
                Type origType = typeof(Action<,,,>).MakeGenericType(t, typeof(SpriteBatch), typeof(float), typeof(float));
                Type hookType = typeof(Action<,,,,>).MakeGenericType(origType, t, typeof(SpriteBatch), typeof(float), typeof(float));
                hooks.Add(RuntimeHookHelper.Create(drawM, Delegate.CreateDelegate(hookType, closed)));
                hooked++;
            }
            catch { }
        }

        return hooked;
    }

    private static void OnLewCustomSkyDraw<TSky>(
        Action<TSky, SpriteBatch, float, float> orig, TSky self, SpriteBatch sb, float minDepth, float maxDepth)
        where TSky : class
    {
        WotgLeStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu)
        {
            bool skip = opt.cfg.BossSkyMode == "off" ||
                        (opt.cfg.BossSkyMode == "adaptive" && (opt.liveThermalState >= AioThermalGovernor.StateWarm || opt.liveBossActive));
            if (skip)
            {
                opt.SkiesSkipped++;
                return;
            }
        }
        orig(self, sb, minDepth, maxDepth);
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
        catch { return 0; }
    }

    private void TrimLuminanceParticlesTo(int cap)
    {
        IList? list = lumActiveParticles;
        if (list is null || list.Count <= cap)
            return;

        try
        {
            for (int i = list.Count - 1; i >= cap; i--)
            {
                list.RemoveAt(i);
                LumParticlesTrimmed++;
            }
        }
        catch { }
    }

    private void TrimLuminanceMetaballsTo(int cap)
    {
        for (int m = 0; m < metaballLists.Count; m++)
        {
            try
            {
                IList? list = metaballLists[m]();
                if (list is null || list.Count <= cap)
                    continue;
                for (int i = list.Count - 1; i >= cap; i--)
                    list.RemoveAt(i);
            }
            catch { }
        }
    }

    private static Type? FindTypeBySuffix(Assembly asm, string suffix)
    {
        try
        {
            Type[] types = asm.GetTypes();
            for (int i = 0; i < types.Length; i++)
            {
                if (types[i].Name.EndsWith(suffix, StringComparison.Ordinal))
                    return types[i];
            }
        }
        catch { }
        return null;
    }

    internal void Reset()
    {
        active = false;
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        RestoreLockedConfigs();

        for (int i = hooks.Count - 1; i >= 0; i--)
        {
            try { hooks[i].Dispose(); } catch { }
        }
        hooks.Clear();
        metaballLists.Clear();

        lumActiveParticles = null;
        lumParticlePosGetter = null;
        lumFiltersDictField = null;
        lumFilterOpacitySetter = null;
        lumFilterIsActiveSetter = null;
        cosmicBgType = null;
        cosmicHasLoadedProp = null;
        cosmicFractalProp = null;
        cosmicDataField = null;
        cosmicDownscaled = false;
        cosmicAttemptTicks = 0;
        screenDistortQueueField = null;
        screenDistortQueue2Field = null;
        queueClearMethod = null;
        avatarThornProjType = -1;
        setAvatarThornsRendered = null;
        avatarThornScanTick = uint.MaxValue;
        avatarThornFoundAny = false;
        invokeWotmDrawProjOrig = null;
        wotmHadesCalls = 0u;
        wotmAresCalls = 0u;
        wotmTwinsCalls = 0u;
        metaballPrepSeq = 0u;
        lumSpawnSeq = 0;
        yieldedToUO = false;
        stackedWithAio3 = false;
        yieldedLumParticleSpawn = false;
        yieldedLumMetaballPrepare = false;

        LumParticlesBlocked = 0;
        LumParticlesTrimmed = 0;
        WotgShadersStripped = 0;
        WotmFxStripped = 0;
        SkiesSkipped = 0;
        AvatarThornSkips = 0;
        TerminusCatches = 0;
    }
}
