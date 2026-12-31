#nullable enable
using System;
using System.Collections;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Graphics.Renderers;

namespace Dimensity8300AIO.SubCore;

/// <summary>
/// Port of UltraOptimizer v5.1.1.1 DustAndClutterSystem + PR #34 FrameSkip Anti-Spiral:
/// - Hook-free vanilla 1.4.4 ParticleRenderer pool trimmer (OverPlayers &amp; BehindPlayers)
///   with proper IPooledParticle.RestInPool() release (zero pool leak).
/// - Opt-in HideDust (off / boss_only / always) using O(1) 24-ID Essential Weapon Dust Whitelist
///   (clean Main.maxDustToDraw save/restore; yields Dust.NewDust when MPS/UO owns dust).
/// - Standalone Gore off-screen culling &amp; active cap (auto-yields to MobilePerfSuite GoreCull).
/// - Opt-in FrameSkip Anti-Spiral (auto-yields to PR #34 Launcher native RTSS pacer, HighFPSSupport, and UO).
/// </summary>
internal sealed class VanillaClutterOptimizer
{
    private delegate int NewDustOrig(Vector2 position, int width, int height, int type, float speedX, float speedY, int alpha, Color newColor, float scale);
    private delegate int NewDustHook(NewDustOrig orig, Vector2 position, int width, int height, int type, float speedX, float speedY, int alpha, Color newColor, float scale);

    // O(1) 24-ID Essential Weapon & Telegraph Dust Whitelist (matches UO v5.1.1.1)
    private static readonly bool[] EssentialDustLookup = BuildEssentialDustLookup();

    private static VanillaClutterOptimizer? activeInstance;

    private SubCoreConfig cfg = new();
    private AioCompanion companion = new();

    private bool yieldedToUO;
    private IDisposable? hideDustHook;
    private bool frameSkipEnabled;
    private bool goreCullEnabled;
    private bool vanillaPrtEnabled;

    // Reflection handles for vanilla ParticleRenderer & FrameSkipMode
    private FieldInfo? overPlayersField;
    private FieldInfo? behindPlayersField;
    private FieldInfo? particlesListField;
    private PropertyInfo? frameSkipModeProp;
    private object? frameSkipOnValue;
    private object? frameSkipSubtleValue;

    private bool savedFrameSkip;
    private object? origFrameSkipMode;
    private bool antiSpiralEngaged;
    private int hotTicksStreak;
    private int coolTicksStreak;

    private int liveState = AioThermalGovernor.StateCool;
    private bool liveBossActive;

    internal int HookCount => hideDustHook is not null ? 1 : 0;
    internal int VanillaParticlesTrimmed { get; private set; }
    internal int HideDustBlocked { get; private set; }
    internal int GoreCulled { get; private set; }
    internal bool AntiSpiralEngaged => antiSpiralEngaged;

    private static bool[] BuildEssentialDustLookup()
    {
        bool[] table = new bool[400];
        int[] essentialIds =
        {
            6, 15, 20, 27, 29, 31, 45, 57, 59, 60, 61, 62,
            64, 65, 66, 75, 107, 135, 159, 160, 173, 181, 226, 229
        };
        for (int i = 0; i < essentialIds.Length; i++)
        {
            if ((uint)essentialIds[i] < (uint)table.Length)
                table[essentialIds[i]] = true;
        }
        return table;
    }

    private static bool IsEssentialWeaponDust(int type) =>
        (uint)type < (uint)EssentialDustLookup.Length && EssentialDustLookup[type];

    internal void Bind(SubCoreConfig config, AioCompanion comp, AioPatchHealth health)
    {
        Reset();
        cfg = config;
        companion = comp;
        yieldedToUO = comp.YieldOverlappingToUO;
        activeInstance = this;

        if (yieldedToUO)
        {
            health.RecordYielded("VanillaClutter", "UO");
            health.RecordYielded("FrameSkipAntiSpiral", "UO");
            return;
        }

        ResolveVanillaParticleFields();
        vanillaPrtEnabled = cfg.VanillaParticleCap != "off" &&
                            particlesListField is not null &&
                            (overPlayersField is not null || behindPlayersField is not null);
        if (vanillaPrtEnabled)
            health.RecordActive("VanillaParticles", 0, $"mode={cfg.VanillaParticleCap}");
        else
            health.RecordAutoDisabled("VanillaParticles", cfg.VanillaParticleCap == "off" ? "cfg=off" : "fields_missing");

        // HideDust (yields Dust.NewDust to MPS if MPS owns dust)
        if (cfg.HideDustMode == "off")
        {
            health.RecordAutoDisabled("HideDust", "cfg=off");
        }
        else if (comp.YieldDustToMobilePerf)
        {
            health.RecordYielded("HideDust", "MPS");
        }
        else
        {
            TryAttachHideDustHook(health);
        }

        // Standalone Gore culling (zero hooks, yields to MPS OffscreenGoreCulling)
        if (comp.YieldGoreToMobilePerf)
        {
            goreCullEnabled = false;
            health.RecordYielded("GoreCull", "MPS");
        }
        else
        {
            goreCullEnabled = true;
            health.RecordActive("GoreCull", 0, "periodic");
        }

        // Opt-in FrameSkip Anti-Spiral (auto-yields to PR #34 native RTSS pacer & HighFPSSupport)
        if (!cfg.FrameSkipAntiSpiral)
        {
            frameSkipEnabled = false;
            health.RecordAutoDisabled("FrameSkipAntiSpiral", "cfg=off");
        }
        else if (comp.YieldFrameSkipToCompanion)
        {
            frameSkipEnabled = false;
            string reason = comp.HasHighFpsSupport ? "HighFPSSupport" : (comp.HasNativeRtssPacer ? "RtssPacer" : "LauncherPacer");
            health.RecordYielded("FrameSkipAntiSpiral", reason);
        }
        else
        {
            ResolveFrameSkipProperty();
            frameSkipEnabled = frameSkipModeProp is not null && frameSkipOnValue is not null && frameSkipSubtleValue is not null;
            if (frameSkipEnabled)
                health.RecordActive("FrameSkipAntiSpiral", 0, "opt-in");
            else
                health.RecordAutoDisabled("FrameSkipAntiSpiral", "prop_missing");
        }
    }

    internal void SyncState(int state, bool bossActive)
    {
        liveState = state;
        liveBossActive = bossActive;
    }

    internal void Tick(int state, bool bossActive, ulong tick)
    {
        if (yieldedToUO || Main.dedServ)
            return;

        liveState = state;
        liveBossActive = bossActive;

        if (Main.gameMenu)
        {
            if (antiSpiralEngaged)
                RestoreFrameSkipOnly();
            return;
        }

        if (vanillaPrtEnabled && (tick % 15UL) == 3UL)
            TrimVanillaParticles(state, bossActive);

        if (goreCullEnabled && (tick % 20UL) == 7UL)
            TrimOffscreenGore(state, bossActive);

        if (frameSkipEnabled && (tick % 12UL) == 0UL)
            UpdateFrameSkipAntiSpiral(state, bossActive);
    }

    private void ResolveVanillaParticleFields()
    {
        const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            Type mainType = typeof(Main);
            overPlayersField = mainType.GetField("ParticleSystem_World_OverPlayers", sFlags);
            behindPlayersField = mainType.GetField("ParticleSystem_World_BehindPlayers", sFlags);
            Type prType = typeof(ParticleRenderer);
            particlesListField = prType.GetField("Particles", iFlags);
        }
        catch
        {
            overPlayersField = null;
            behindPlayersField = null;
            particlesListField = null;
        }
    }

    private void ResolveFrameSkipProperty()
    {
        try
        {
            frameSkipModeProp = typeof(Main).GetProperty("FrameSkipMode", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (frameSkipModeProp is not null && frameSkipModeProp.PropertyType.IsEnum)
            {
                try { frameSkipOnValue = Enum.Parse(frameSkipModeProp.PropertyType, "On", ignoreCase: true); } catch { }
                try { frameSkipSubtleValue = Enum.Parse(frameSkipModeProp.PropertyType, "Subtle", ignoreCase: true); } catch { }
            }
        }
        catch
        {
            frameSkipModeProp = null;
        }
    }

    private void TryAttachHideDustHook(AioPatchHealth health)
    {
        try
        {
            MethodInfo? newDust = typeof(Dust).GetMethod(
                nameof(Dust.NewDust),
                BindingFlags.Static | BindingFlags.Public,
                null,
                new[] { typeof(Vector2), typeof(int), typeof(int), typeof(int), typeof(float), typeof(float), typeof(int), typeof(Color), typeof(float) },
                null);
            if (newDust is null)
            {
                health.RecordAutoDisabled("HideDust", "method_missing");
                return;
            }

            hideDustHook = RuntimeHookHelper.Create(newDust, (NewDustHook)OnHideDustNewDust);
            health.RecordActive("HideDust", 1, $"mode={cfg.HideDustMode}");
        }
        catch (Exception ex)
        {
            health.RecordAutoDisabled("HideDust", $"hook_err:{ex.GetType().Name}");
        }
    }

    private static int OnHideDustNewDust(
        NewDustOrig orig,
        Vector2 position,
        int width,
        int height,
        int type,
        float speedX,
        float speedY,
        int alpha,
        Color newColor,
        float scale)
    {
        VanillaClutterOptimizer? self = activeInstance;
        if (self is null || self.yieldedToUO || Main.gameMenu || Main.dedServ)
            return orig(position, width, height, type, speedX, speedY, alpha, newColor, scale);

        bool shouldHide = self.cfg.HideDustMode == "always" ||
                          (self.cfg.HideDustMode == "boss_only" && self.liveBossActive);
        if (shouldHide && !IsEssentialWeaponDust(type))
        {
            self.HideDustBlocked++;
            if (Main.dust is not null && Main.maxDust < Main.dust.Length && Main.dust[Main.maxDust] is not null)
                Main.dust[Main.maxDust].active = false;
            return Main.maxDust;
        }

        return orig(position, width, height, type, speedX, speedY, alpha, newColor, scale);
    }

    private void TrimVanillaParticles(int state, bool bossActive)
    {
        int cap = cfg.EffectiveVanillaParticleCap(state, bossActive);
        if (cap <= 0 || particlesListField is null)
            return;

        int perRendererCap = Math.Max(12, cap / 2);
        TrimSingleParticleRenderer(overPlayersField?.GetValue(null), perRendererCap);
        TrimSingleParticleRenderer(behindPlayersField?.GetValue(null), perRendererCap);
    }

    private void TrimSingleParticleRenderer(object? renderer, int cap)
    {
        if (renderer is null || particlesListField is null)
            return;

        try
        {
            if (particlesListField.GetValue(renderer) is not IList list || list.Count <= cap)
                return;

            int toRemove = list.Count - cap;
            for (int i = 0; i < toRemove && list.Count > cap; i++)
            {
                object? item = list[0];
                if (item is IPooledParticle pooled)
                {
                    try { pooled.RestInPool(); }
                    catch { }
                }
                list.RemoveAt(0);
                VanillaParticlesTrimmed++;
            }
        }
        catch
        {
            // Safe skip if list modified externally.
        }
    }

    private void TrimOffscreenGore(int state, bool bossActive)
    {
        Gore[]? gores = Main.gore;
        if (gores is null || gores.Length == 0)
            return;

        int cap = cfg.IsLowEnd ? 24 : (cfg.IsUltra ? 40 : (bossActive || state >= AioThermalGovernor.StateWarm ? 60 : 120));
        int activeCount = 0;
        float minX = companion.DustMinX;
        float maxX = companion.DustMaxX;
        float minY = companion.DustMinY;
        float maxY = companion.DustMaxY;

        int limit = Math.Min(Main.maxGore, gores.Length);
        for (int i = 0; i < limit; i++)
        {
            Gore? g = gores[i];
            if (g is null || !g.active)
                continue;

            bool offscreen = g.position.X < minX || g.position.X > maxX || g.position.Y < minY || g.position.Y > maxY;
            if (offscreen || activeCount >= cap)
            {
                g.active = false;
                GoreCulled++;
            }
            else
            {
                activeCount++;
            }
        }
    }

    private void UpdateFrameSkipAntiSpiral(int state, bool bossActive)
    {
        if (frameSkipModeProp is null || !frameSkipModeProp.CanRead || !frameSkipModeProp.CanWrite ||
            frameSkipOnValue is null || frameSkipSubtleValue is null)
        {
            return;
        }

        try
        {
            if (state == AioThermalGovernor.StateHot && bossActive)
            {
                hotTicksStreak++;
                coolTicksStreak = 0;
            }
            else if (state == AioThermalGovernor.StateCool)
            {
                coolTicksStreak++;
                hotTicksStreak = 0;
            }
            else
            {
                hotTicksStreak = Math.Max(0, hotTicksStreak - 1);
            }

            if (!antiSpiralEngaged && hotTicksStreak >= 5)
            {
                object? current = frameSkipModeProp.GetValue(null);
                if (Equals(current, frameSkipOnValue))
                {
                    if (!savedFrameSkip)
                    {
                        origFrameSkipMode = current;
                        savedFrameSkip = true;
                    }
                    frameSkipModeProp.SetValue(null, frameSkipSubtleValue);
                    antiSpiralEngaged = true;
                }
            }
            else if (antiSpiralEngaged && coolTicksStreak >= 15)
            {
                RestoreFrameSkipOnly();
            }
        }
        catch { }
    }

    private void RestoreFrameSkipOnly()
    {
        try
        {
            if (savedFrameSkip && frameSkipModeProp is not null && frameSkipModeProp.CanWrite && origFrameSkipMode is not null)
            {
                frameSkipModeProp.SetValue(null, origFrameSkipMode);
                savedFrameSkip = false;
            }
        }
        catch { }

        antiSpiralEngaged = false;
        hotTicksStreak = 0;
        coolTicksStreak = 0;
    }

    internal string BuildBootSummary()
    {
        if (yieldedToUO)
            return "clutter=yielded(UO)";
        return $"vPrt={(vanillaPrtEnabled ? cfg.VanillaParticleCap : "off")}, hideDust={cfg.HideDustMode}(h={HookCount}), gore={(goreCullEnabled ? "on" : "yield")}, antiSpiral={(frameSkipEnabled ? "on" : "off/yield")}";
    }

    internal void Reset()
    {
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        try { hideDustHook?.Dispose(); }
        catch { }
        hideDustHook = null;

        RestoreFrameSkipOnly();
        yieldedToUO = false;
        frameSkipEnabled = false;
        goreCullEnabled = false;
        vanillaPrtEnabled = false;
        VanillaParticlesTrimmed = 0;
        HideDustBlocked = 0;
        GoreCulled = 0;
    }
}
