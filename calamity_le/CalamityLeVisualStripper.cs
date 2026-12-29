#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.DataStructures;
using Terraria.Graphics.Effects;
using Terraria.ModLoader;

namespace Dimensity8300AIO.CalamityLE;

/// <summary>
/// Low-End GPU Fill-Rate &amp; VRAM Stripper for Calamity (3-4 GB RAM devices):
/// 1. Locks CalamityClientConfig to low-end values (ParticleLimit, Afterimages=false, ScreenshakePower=0,
///    FancyBackgroundVisuals=false on extreme/sky-off, SunkenSeaBackgroundDistortion=false, TextEffects=false,
///    TileTextureBlendingQuality=Disable) with guaranteed full restoration on menu exit &amp; Dispose().
/// 2. Dynamically discovers and bypasses Calamity CustomSky Draw() shaders (DoG, SCal, Yharon, Exo, plus
///    biome skies when AIO 1 is OFF — excludes the 3 biome skies when AIO 1 is stacked so 0 double-hooks!).
/// 3. Skips Calamity LoopingTextureForeground full-screen haze blits (yielded to UO / AIO 1 if already hooked).
/// 4. Standalone Gore.NewGore cap (auto-yielded whenever MobilePerfSuite OffscreenGoreCulling or UO is active).
/// Uses closed static generic delegates (&lt;TSelf&gt;) for strict MonoMod v25.4 compliance.
/// </summary>
internal sealed class CalamityLeVisualStripper
{
    private delegate int NewGoreOrig(IEntitySource source, Vector2 position, Vector2 velocity, int type, float scale);
    private delegate int NewGoreHook(NewGoreOrig orig, IEntitySource source, Vector2 position, Vector2 velocity, int type, float scale);

    private static readonly HashSet<string> AIO1OwnedBiomeSkies = new(StringComparer.Ordinal)
    {
        "CalamityMod.Skies.AstralSky",
        "CalamityMod.Skies.BrimstoneCragSky",
        "CalamityMod.Skies.SulphurSeaSky"
    };

    private static CalamityLeVisualStripper? activeInstance;

    private readonly List<IDisposable> hooks = new();
    private CalamityLeConfig cfg = new();
    private AioCompanion? liveCompanion;

    // CalamityClientConfig original values for guaranteed restore
    private object? calCfgInstance;
    private MemberInfo? afterimagesMember;
    private MemberInfo? particleLimitMember;
    private MemberInfo? screenshakeMember;
    private MemberInfo? fancyBgMember;
    private MemberInfo? sunkenDistortMember;
    private MemberInfo? textEffectsMember;
    private MemberInfo? tileBlendMember;

    private bool hasOrigAfterimages;
    private bool origAfterimages;
    private bool hasOrigParticleLimit;
    private int origParticleLimit;
    private bool hasOrigScreenshake;
    private object? origScreenshake;
    private bool hasOrigFancyBg;
    private bool origFancyBg;
    private bool hasOrigSunkenDistort;
    private bool origSunkenDistort;
    private bool hasOrigTextEffects;
    private bool origTextEffects;
    private bool hasOrigTileBlend;
    private object? origTileBlend;
    private object? tileBlendDisableEnum;
    private bool cfgLockedApplied;
    private bool wasInMenu = true;

    private volatile bool active;
    private bool yieldedToUO;
    private int liveThermalState = AioThermalGovernor.StateCool;
    private bool liveBossActive;

    internal int SkyHooksInstalled { get; private set; }
    internal bool ForegroundHazeHooked { get; private set; }
    internal bool GoreHooked { get; private set; }
    internal bool ClientConfigBound => calCfgInstance is not null;
    internal int HookCount => hooks.Count;

    internal int SkiesSkipped { get; private set; }
    internal int HazeDrawsSkipped { get; private set; }
    internal int GoresBlocked { get; private set; }

    internal void Bind(
        Assembly calAsm,
        CalamityLeConfig config,
        AioCompanion companion,
        bool calamityBaseStacked,
        AioPatchHealth health)
    {
        Reset();
        cfg = config;
        liveCompanion = companion;
        yieldedToUO = companion.YieldOverlappingToUO;
        activeInstance = this;

        if (yieldedToUO)
        {
            health.RecordYielded("LeVisualStripper", "UO");
            return;
        }

        if (cfg.OptimizeCalamityConfig)
        {
            BindCalamityClientConfig(calAsm);
            if (calCfgInstance is not null)
                health.RecordActive("LeCalConfig", 0, "locked+restore");
            else
                health.RecordAutoDisabled("LeCalConfig", "type_missing");
        }

        if (cfg.BossSkyMode != "keep")
        {
            SkyHooksInstalled = InstallCalamitySkyHooks(calAsm, skipAio1BiomeSkies: calamityBaseStacked);
            if (SkyHooksInstalled > 0)
                health.RecordActive("LeCalSkies", SkyHooksInstalled, cfg.BossSkyMode);
        }

        // Skip foreground haze unless AIO 1 already installed a foreground hook on the exact same method.
        bool aio1OwnsForeground = calamityBaseStacked && !companion.YieldForegroundRtToCompanion;
        if (cfg.SkipForegroundHaze && !aio1OwnsForeground && !companion.YieldForegroundRtToCompanion)
        {
            ForegroundHazeHooked = InstallForegroundHazeSkip(calAsm);
            if (ForegroundHazeHooked)
                health.RecordActive("LeFgHaze", 1);
        }
        else if (cfg.SkipForegroundHaze)
        {
            health.RecordYielded("LeFgHaze", aio1OwnsForeground ? "AIO_1" : "MPS");
        }

        if (companion.YieldGoreToMobilePerf)
        {
            health.RecordYielded("LeGoreCap", companion.YieldOverlappingToUO ? "UO" : "MPS");
        }
        else if (cfg.LowEndGoreCap < 80)
        {
            GoreHooked = InstallStandaloneGoreCap();
            if (GoreHooked)
                health.RecordActive("LeGoreCap", 1, $"cap={cfg.LowEndGoreCap}");
        }

        active = true;
    }

    internal void SyncState(int thermalState, bool bossActive)
    {
        liveThermalState = thermalState;
        liveBossActive = bossActive;

        if (!active || yieldedToUO)
            return;

        if (Main.gameMenu)
        {
            if (!wasInMenu)
            {
                wasInMenu = true;
                RestoreCalamityClientConfig();
            }
            return;
        }

        wasInMenu = false;
        if (cfg.OptimizeCalamityConfig && calCfgInstance is not null && !cfgLockedApplied)
            ApplyCalamityClientConfigLock();
    }

    private void BindCalamityClientConfig(Assembly calAsm)
    {
        try
        {
            Type? cfgType = calAsm.GetType("CalamityMod.CalamityClientConfig", throwOnError: false)
                ?? calAsm.GetType("CalamityMod.Configs.CalamityClientConfig", throwOnError: false);
            if (cfgType is null)
                return;

            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            PropertyInfo? instProp = cfgType.GetProperty("Instance", sFlags);
            FieldInfo? instField = cfgType.GetField("Instance", sFlags);
            calCfgInstance = instProp?.GetValue(null) ?? instField?.GetValue(null);

            if (calCfgInstance is null)
            {
                MethodInfo? getInst = typeof(ModContent).GetMethod(nameof(ModContent.GetInstance), BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                if (getInst is not null && getInst.IsGenericMethodDefinition)
                    calCfgInstance = getInst.MakeGenericMethod(cfgType).Invoke(null, null);
            }

            if (calCfgInstance is null)
                return;

            afterimagesMember = FindMember(cfgType, "Afterimages");
            particleLimitMember = FindMember(cfgType, "ParticleLimit");
            screenshakeMember = FindMember(cfgType, "ScreenshakePower") ?? FindMember(cfgType, "Screenshake");
            fancyBgMember = FindMember(cfgType, "FancyBackgroundVisuals");
            sunkenDistortMember = FindMember(cfgType, "SunkenSeaBackgroundDistortion");
            textEffectsMember = FindMember(cfgType, "TextEffects");
            tileBlendMember = FindMember(cfgType, "TileTextureBlendingQuality");

            if (TryGetValue(afterimagesMember, calCfgInstance, out object? vAi) && vAi is bool bAi)
            {
                origAfterimages = bAi;
                hasOrigAfterimages = true;
            }
            if (TryGetValue(particleLimitMember, calCfgInstance, out object? vPl) && vPl is int iPl)
            {
                origParticleLimit = iPl;
                hasOrigParticleLimit = true;
            }
            if (TryGetValue(screenshakeMember, calCfgInstance, out object? vSs) && vSs is not null)
            {
                origScreenshake = vSs;
                hasOrigScreenshake = true;
            }
            if (TryGetValue(fancyBgMember, calCfgInstance, out object? vFb) && vFb is bool bFb)
            {
                origFancyBg = bFb;
                hasOrigFancyBg = true;
            }
            if (TryGetValue(sunkenDistortMember, calCfgInstance, out object? vSd) && vSd is bool bSd)
            {
                origSunkenDistort = bSd;
                hasOrigSunkenDistort = true;
            }
            if (TryGetValue(textEffectsMember, calCfgInstance, out object? vTe) && vTe is bool bTe)
            {
                origTextEffects = bTe;
                hasOrigTextEffects = true;
            }
            if (tileBlendMember is not null && TryGetValue(tileBlendMember, calCfgInstance, out object? vTb) && vTb is not null)
            {
                Type enumType = vTb.GetType();
                if (enumType.IsEnum)
                {
                    origTileBlend = vTb;
                    hasOrigTileBlend = true;
                    tileBlendDisableEnum = Enum.ToObject(enumType, 0);
                }
            }

            if (!Main.gameMenu)
            {
                wasInMenu = false;
                ApplyCalamityClientConfigLock();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:calamity_le] CalamityClientConfig bind skipped: {ex.Message}");
            calCfgInstance = null;
        }
    }

    private void ApplyCalamityClientConfigLock()
    {
        if (calCfgInstance is null)
            return;

        try
        {
            if (particleLimitMember is not null)
            {
                int target = hasOrigParticleLimit ? Math.Min(origParticleLimit, cfg.MaxCalamityParticles) : cfg.MaxCalamityParticles;
                SetValue(particleLimitMember, calCfgInstance, target);
            }
            if (afterimagesMember is not null && cfg.ForceAfterimagesOff)
                SetValue(afterimagesMember, calCfgInstance, false);
            if (screenshakeMember is not null)
            {
                Type? mt = GetMemberType(screenshakeMember);
                if (mt == typeof(float)) SetValue(screenshakeMember, calCfgInstance, 0f);
                else if (mt == typeof(int)) SetValue(screenshakeMember, calCfgInstance, 0);
                else if (mt == typeof(bool)) SetValue(screenshakeMember, calCfgInstance, false);
            }
            if (fancyBgMember is not null && (cfg.IsExtreme3Gb || cfg.BossSkyMode == "off"))
                SetValue(fancyBgMember, calCfgInstance, false);
            if (sunkenDistortMember is not null)
                SetValue(sunkenDistortMember, calCfgInstance, false);
            if (textEffectsMember is not null)
                SetValue(textEffectsMember, calCfgInstance, false);
            if (tileBlendMember is not null && tileBlendDisableEnum is not null)
                SetValue(tileBlendMember, calCfgInstance, tileBlendDisableEnum);

            cfgLockedApplied = true;
        }
        catch
        {
            // Keep partial locks safe; restore cleans up on dispose.
        }
    }

    internal void RestoreCalamityClientConfig()
    {
        if (!cfgLockedApplied || calCfgInstance is null)
            return;

        if (hasOrigAfterimages && afterimagesMember is not null)
            try { SetValue(afterimagesMember, calCfgInstance, origAfterimages); } catch { }
        if (hasOrigParticleLimit && particleLimitMember is not null)
            try { SetValue(particleLimitMember, calCfgInstance, origParticleLimit); } catch { }
        if (hasOrigScreenshake && origScreenshake is not null && screenshakeMember is not null)
            try { SetValue(screenshakeMember, calCfgInstance, origScreenshake); } catch { }
        if (hasOrigFancyBg && fancyBgMember is not null)
            try { SetValue(fancyBgMember, calCfgInstance, origFancyBg); } catch { }
        if (hasOrigSunkenDistort && sunkenDistortMember is not null)
            try { SetValue(sunkenDistortMember, calCfgInstance, origSunkenDistort); } catch { }
        if (hasOrigTextEffects && textEffectsMember is not null)
            try { SetValue(textEffectsMember, calCfgInstance, origTextEffects); } catch { }
        if (hasOrigTileBlend && origTileBlend is not null && tileBlendMember is not null)
            try { SetValue(tileBlendMember, calCfgInstance, origTileBlend); } catch { }

        cfgLockedApplied = false;
    }

    private int InstallCalamitySkyHooks(Assembly calAsm, bool skipAio1BiomeSkies)
    {
        int hooked = 0;
        const BindingFlags iDecl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        Type[] drawSig = { typeof(SpriteBatch), typeof(float), typeof(float) };
        Type customSkyBase = typeof(CustomSky);

        Type[] types;
        try
        {
            types = calAsm.GetTypes();
        }
        catch (ReflectionTypeLoadException rtle)
        {
            var list = new List<Type>();
            for (int i = 0; i < rtle.Types.Length; i++)
            {
                if (rtle.Types[i] is not null)
                    list.Add(rtle.Types[i]!);
            }
            types = list.ToArray();
        }
        catch
        {
            return 0;
        }

        for (int i = 0; i < types.Length; i++)
        {
            Type t = types[i];
            if (t.IsAbstract || !t.IsClass || t.IsGenericTypeDefinition || !customSkyBase.IsAssignableFrom(t))
                continue;

            string fullName = t.FullName ?? t.Name;
            if (!fullName.StartsWith("CalamityMod.", StringComparison.Ordinal))
                continue;
            if (skipAio1BiomeSkies && AIO1OwnedBiomeSkies.Contains(fullName))
                continue;

            try
            {
                MethodInfo? drawM = t.GetMethod("Draw", iDecl, null, drawSig, null);
                if (drawM is null || drawM.ReturnType != typeof(void))
                    continue;

                MethodInfo closed = typeof(CalamityLeVisualStripper)
                    .GetMethod(nameof(OnCalamitySkyDraw), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(t);
                Type origType = typeof(Action<,,,>).MakeGenericType(t, typeof(SpriteBatch), typeof(float), typeof(float));
                Type hookType = typeof(Action<,,,,>).MakeGenericType(origType, t, typeof(SpriteBatch), typeof(float), typeof(float));
                hooks.Add(RuntimeHookHelper.Create(drawM, Delegate.CreateDelegate(hookType, closed)));
                hooked++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AIO:calamity_le] Sky hook skipped ({fullName}): {ex.Message}");
            }
        }

        return hooked;
    }

    private bool InstallForegroundHazeSkip(Assembly calAsm)
    {
        try
        {
            Type? fgType = calAsm.GetType("CalamityMod.ForegroundDrawing.LoopingTextures.LoopingTextureForeground", throwOnError: false);
            if (fgType is null)
                return false;

            const BindingFlags iDecl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            MethodInfo? postDraw = fgType.GetMethod("PostDrawTiles", iDecl, null, Type.EmptyTypes, null);
            if (postDraw is null || postDraw.IsAbstract || postDraw.ReturnType != typeof(void))
                return false;

            MethodInfo closed = typeof(CalamityLeVisualStripper)
                .GetMethod(nameof(OnLoopingForegroundPostDraw), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(fgType);
            Type origType = typeof(Action<>).MakeGenericType(fgType);
            Type hookType = typeof(Action<,>).MakeGenericType(origType, fgType);
            hooks.Add(RuntimeHookHelper.Create(postDraw, Delegate.CreateDelegate(hookType, closed)));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:calamity_le] LoopingTextureForeground skip skipped: {ex.Message}");
            return false;
        }
    }

    private bool InstallStandaloneGoreCap()
    {
        try
        {
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            MethodInfo? newGore = typeof(Gore).GetMethod(
                nameof(Gore.NewGore),
                sFlags,
                null,
                new[] { typeof(IEntitySource), typeof(Vector2), typeof(Vector2), typeof(int), typeof(float) },
                null);
            if (newGore is null || newGore.ReturnType != typeof(int))
                return false;

            hooks.Add(RuntimeHookHelper.Create(newGore, (NewGoreHook)OnNewGore));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:calamity_le] Standalone Gore cap skipped: {ex.Message}");
            return false;
        }
    }

    private bool ShouldSkipSky()
    {
        if (!active || Main.gameMenu || cfg.BossSkyMode == "keep")
            return false;
        if (cfg.BossSkyMode == "off")
            return true;
        // adaptive
        return liveBossActive || liveThermalState >= AioThermalGovernor.StateWarm;
    }

    private static void OnCalamitySkyDraw<TSky>(
        Action<TSky, SpriteBatch, float, float> orig,
        TSky self,
        SpriteBatch spriteBatch,
        float minDepth,
        float maxDepth)
        where TSky : class
    {
        CalamityLeVisualStripper? opt = activeInstance;
        if (opt is not null && opt.ShouldSkipSky())
        {
            opt.SkiesSkipped++;
            return;
        }

        orig(self, spriteBatch, minDepth, maxDepth);
    }

    private static void OnLoopingForegroundPostDraw<TFg>(Action<TFg> orig, TFg self)
        where TFg : class
    {
        CalamityLeVisualStripper? opt = activeInstance;
        if (opt is not null && opt.active && opt.cfg.SkipForegroundHaze && !Main.gameMenu)
        {
            opt.HazeDrawsSkipped++;
            return;
        }

        orig(self);
    }

    private static int OnNewGore(
        NewGoreOrig orig,
        IEntitySource source,
        Vector2 position,
        Vector2 velocity,
        int type,
        float scale)
    {
        CalamityLeVisualStripper? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu && !Main.dedServ)
        {
            int cap = opt.cfg.LowEndGoreCap;
            if (cap <= 0)
            {
                opt.GoresBlocked++;
                return Main.maxGore;
            }

            if (opt.liveCompanion is not null && opt.liveCompanion.DustMaxX > opt.liveCompanion.DustMinX)
            {
                if (position.X < opt.liveCompanion.DustMinX || position.X > opt.liveCompanion.DustMaxX ||
                    position.Y < opt.liveCompanion.DustMinY || position.Y > opt.liveCompanion.DustMaxY)
                {
                    opt.GoresBlocked++;
                    return Main.maxGore;
                }
            }

            Gore[]? gores = Main.gore;
            if (gores is not null)
            {
                int limit = Math.Min(Main.maxGore, gores.Length);
                int count = 0;
                for (int i = 0; i < limit; i++)
                {
                    Gore? g = gores[i];
                    if (g is not null && g.active && ++count >= cap)
                    {
                        opt.GoresBlocked++;
                        return Main.maxGore;
                    }
                }
            }
        }

        return orig(source, position, velocity, type, scale);
    }

    internal string BuildBootSummary()
    {
        if (yieldedToUO)
            return "visualStrip=yielded(UO)";
        return $"calCfg={ClientConfigBound}, skies={SkyHooksInstalled}({cfg.BossSkyMode}), fgHaze={ForegroundHazeHooked}, goreHook={GoreHooked}";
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

        RestoreCalamityClientConfig();
        calCfgInstance = null;
        afterimagesMember = null;
        particleLimitMember = null;
        screenshakeMember = null;
        fancyBgMember = null;
        sunkenDistortMember = null;
        textEffectsMember = null;
        tileBlendMember = null;
        hasOrigAfterimages = false;
        hasOrigParticleLimit = false;
        hasOrigScreenshake = false;
        origScreenshake = null;
        hasOrigFancyBg = false;
        hasOrigSunkenDistort = false;
        hasOrigTextEffects = false;
        hasOrigTileBlend = false;
        origTileBlend = null;
        tileBlendDisableEnum = null;
        cfgLockedApplied = false;
        wasInMenu = true;

        liveCompanion = null;
        yieldedToUO = false;
        SkyHooksInstalled = 0;
        ForegroundHazeHooked = false;
        GoreHooked = false;
        SkiesSkipped = 0;
        HazeDrawsSkipped = 0;
        GoresBlocked = 0;
    }

    private static MemberInfo? FindMember(Type type, string name)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        PropertyInfo? pi = type.GetProperty(name, flags);
        if (pi is not null && pi.CanRead && pi.CanWrite)
            return pi;
        return type.GetField(name, flags);
    }

    private static Type? GetMemberType(MemberInfo member)
        => member is PropertyInfo pi ? pi.PropertyType : (member is FieldInfo fi ? fi.FieldType : null);

    private static bool TryGetValue(MemberInfo? member, object instance, out object? val)
    {
        val = null;
        if (member is null)
            return false;
        try
        {
            if (member is PropertyInfo pi) { val = pi.GetValue(instance); return true; }
            if (member is FieldInfo fi) { val = fi.GetValue(instance); return true; }
        }
        catch { }
        return false;
    }

    private static void SetValue(MemberInfo member, object instance, object value)
    {
        if (member is PropertyInfo pi) pi.SetValue(instance, value);
        else if (member is FieldInfo fi) fi.SetValue(instance, value);
    }
}
