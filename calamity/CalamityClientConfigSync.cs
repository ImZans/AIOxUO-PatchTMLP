#nullable enable
using System;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Terraria;
using Terraria.ModLoader;

namespace Dimensity8300AIO.Calamity;

/// <summary>
/// Port of UltraOptimizer v5.1.1.0 CalamityClientConfig live sync:
/// - Syncs ParticleLimit, Afterimages, ScreenshakePower, SunkenSeaBackgroundDistortion,
///   TextEffects, and TileTextureBlendingQuality (preserving FancyBackgroundVisuals so DoG
///   and boss cosmic skies stay vivid).
/// - Guarantees full restoration of every original user value on world unload (Main.gameMenu)
///   and on Dispose().
/// - Automatically yields when UltraOptimizer OR AIO LE (calamity_le) is active to prevent
///   config tug-of-war.
/// </summary>
internal sealed class CalamityClientConfigSync
{
    private object? cfgInstance;
    private MemberInfo? afterimagesMember;
    private MemberInfo? particleLimitMember;
    private MemberInfo? screenshakeMember;
    private MemberInfo? sunkenDistortMember;
    private MemberInfo? textEffectsMember;
    private MemberInfo? tileBlendMember;

    private bool hasOrigAfterimages;
    private bool origAfterimages;
    private bool hasOrigParticleLimit;
    private int origParticleLimit;
    private bool hasOrigScreenshake;
    private object? origScreenshake;
    private bool hasOrigSunkenDistort;
    private bool origSunkenDistort;
    private bool hasOrigTextEffects;
    private bool origTextEffects;
    private bool hasOrigTileBlend;
    private object? origTileBlend;
    private object? tileBlendDisableEnum;

    private int lastAppliedParticleLimit = -1;
    private bool hasAppliedAfterimages;
    private bool lastAppliedAfterimagesOff;
    private bool hasAppliedScreenshake;
    private bool lastAppliedScreenshakeOff;
    private bool hasAppliedExtras;
    private bool lastAppliedExtrasOff;
    private bool hasAppliedTileBlend;
    private bool lastAppliedTileBlendOff;

    private bool enabled;
    private bool yielded;
    private string yieldReason = string.Empty;
    private bool wasInMenu = true;

    internal bool Active => enabled && cfgInstance is not null;
    internal bool Yielded => yielded;

    internal void Bind(Assembly calAsm, CalamityModuleConfig cfg, AioCompanion companion, AioPatchHealth health)
    {
        Reset();

        if (!cfg.SyncClientConfig)
        {
            health.RecordAutoDisabled("CalClientCfg", "cfg=off");
            return;
        }

        if (companion.YieldOverlappingToUO)
        {
            yielded = true;
            yieldReason = "UO";
            health.RecordYielded("CalClientCfg", "UO");
            return;
        }

        try
        {
            Type? cfgType = calAsm.GetType("CalamityMod.CalamityClientConfig", throwOnError: false)
                ?? calAsm.GetType("CalamityMod.Configs.CalamityClientConfig", throwOnError: false);
            if (cfgType is null)
            {
                health.RecordAutoDisabled("CalClientCfg", "type_missing");
                return;
            }

            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            PropertyInfo? instProp = cfgType.GetProperty("Instance", sFlags);
            FieldInfo? instField = cfgType.GetField("Instance", sFlags);
            cfgInstance = instProp?.GetValue(null) ?? instField?.GetValue(null);

            if (cfgInstance is null)
            {
                MethodInfo? getInst = typeof(ModContent).GetMethod(nameof(ModContent.GetInstance), BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                if (getInst is not null && getInst.IsGenericMethodDefinition)
                    cfgInstance = getInst.MakeGenericMethod(cfgType).Invoke(null, null);
            }

            if (cfgInstance is null)
            {
                health.RecordAutoDisabled("CalClientCfg", "instance_null");
                return;
            }

            afterimagesMember = FindMember(cfgType, "Afterimages");
            particleLimitMember = FindMember(cfgType, "ParticleLimit");
            screenshakeMember = FindMember(cfgType, "ScreenshakePower") ?? FindMember(cfgType, "Screenshake");
            sunkenDistortMember = FindMember(cfgType, "SunkenSeaBackgroundDistortion");
            textEffectsMember = FindMember(cfgType, "TextEffects");
            tileBlendMember = FindMember(cfgType, "TileTextureBlendingQuality");

            if (TryGetValue(afterimagesMember, cfgInstance, out object? aiVal) && aiVal is bool aiBool)
            {
                origAfterimages = aiBool;
                hasOrigAfterimages = true;
            }

            if (TryGetValue(particleLimitMember, cfgInstance, out object? plVal) && plVal is int plInt)
            {
                origParticleLimit = plInt;
                hasOrigParticleLimit = true;
            }

            if (TryGetValue(screenshakeMember, cfgInstance, out object? ssVal) && ssVal is not null)
            {
                origScreenshake = ssVal;
                hasOrigScreenshake = true;
            }

            if (TryGetValue(sunkenDistortMember, cfgInstance, out object? sdVal) && sdVal is bool sdBool)
            {
                origSunkenDistort = sdBool;
                hasOrigSunkenDistort = true;
            }

            if (TryGetValue(textEffectsMember, cfgInstance, out object? teVal) && teVal is bool teBool)
            {
                origTextEffects = teBool;
                hasOrigTextEffects = true;
            }

            if (tileBlendMember is not null && TryGetValue(tileBlendMember, cfgInstance, out object? tbVal) && tbVal is not null)
            {
                Type tbEnumType = tbVal.GetType();
                if (tbEnumType.IsEnum)
                {
                    origTileBlend = tbVal;
                    hasOrigTileBlend = true;
                    tileBlendDisableEnum = Enum.ToObject(tbEnumType, 0);
                }
            }

            enabled = true;
            health.RecordActive("CalClientCfg", 0, "liveSync");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:calamity] CalamityClientConfig sync skipped: {ex.Message}");
            cfgInstance = null;
            enabled = false;
            health.RecordAutoDisabled("CalClientCfg", ex.Message);
        }
    }

    internal void SyncTick(CalamityModuleConfig cfg, int thermalState, bool bossActive, int effectiveParticleCap, bool afterimagesOff, bool leActive)
    {
        if (!enabled || cfgInstance is null)
            return;

        // If AIO LE is stacked with AIO 1, let AIO LE own CalamityClientConfig lock exclusively.
        if (leActive)
        {
            if (lastAppliedParticleLimit != -1 || hasAppliedAfterimages || hasAppliedScreenshake || hasAppliedExtras || hasAppliedTileBlend)
                Restore();
            return;
        }

        if (Main.gameMenu)
        {
            if (!wasInMenu)
            {
                wasInMenu = true;
                Restore();
            }
            return;
        }

        wasInMenu = false;

        if (particleLimitMember is not null)
        {
            try
            {
                int targetCap = effectiveParticleCap;
                if (hasOrigParticleLimit && targetCap > origParticleLimit)
                    targetCap = origParticleLimit;
                if (targetCap != lastAppliedParticleLimit)
                {
                    SetValue(particleLimitMember, cfgInstance, targetCap);
                    lastAppliedParticleLimit = targetCap;
                }
            }
            catch
            {
                particleLimitMember = null;
            }
        }

        if (afterimagesMember is not null && (!hasAppliedAfterimages || afterimagesOff != lastAppliedAfterimagesOff))
        {
            try
            {
                if (afterimagesOff)
                    SetValue(afterimagesMember, cfgInstance, false);
                else if (hasOrigAfterimages)
                    SetValue(afterimagesMember, cfgInstance, origAfterimages);

                lastAppliedAfterimagesOff = afterimagesOff;
                hasAppliedAfterimages = true;
            }
            catch
            {
                afterimagesMember = null;
            }
        }

        bool wantDisableShake = cfg.IsUltra || thermalState == AioThermalGovernor.StateHot;
        if (screenshakeMember is not null && (!hasAppliedScreenshake || wantDisableShake != lastAppliedScreenshakeOff))
        {
            try
            {
                if (wantDisableShake)
                {
                    Type? mt = GetMemberType(screenshakeMember);
                    if (mt == typeof(float)) SetValue(screenshakeMember, cfgInstance, 0f);
                    else if (mt == typeof(int)) SetValue(screenshakeMember, cfgInstance, 0);
                    else if (mt == typeof(bool)) SetValue(screenshakeMember, cfgInstance, false);
                }
                else if (hasOrigScreenshake && origScreenshake is not null)
                {
                    SetValue(screenshakeMember, cfgInstance, origScreenshake);
                }

                lastAppliedScreenshakeOff = wantDisableShake;
                hasAppliedScreenshake = true;
            }
            catch
            {
                screenshakeMember = null;
            }
        }

        bool wantDisableExtras = cfg.IsUltra || cfg.IsPerformance || bossActive || thermalState >= AioThermalGovernor.StateWarm;
        if (!hasAppliedExtras || wantDisableExtras != lastAppliedExtrasOff)
        {
            ApplyBoolMember(ref sunkenDistortMember, hasOrigSunkenDistort, origSunkenDistort, wantDisableExtras);
            ApplyBoolMember(ref textEffectsMember, hasOrigTextEffects, origTextEffects, wantDisableExtras);
            lastAppliedExtrasOff = wantDisableExtras;
            hasAppliedExtras = true;
        }

        if (tileBlendMember is not null && tileBlendDisableEnum is not null)
        {
            bool wantDisableTileBlend = cfg.IsLowEnd || (cfg.IsUltra && (bossActive || thermalState == AioThermalGovernor.StateHot));
            if (!hasAppliedTileBlend || wantDisableTileBlend != lastAppliedTileBlendOff)
            {
                try
                {
                    if (wantDisableTileBlend)
                        SetValue(tileBlendMember, cfgInstance, tileBlendDisableEnum);
                    else if (hasOrigTileBlend && origTileBlend is not null)
                        SetValue(tileBlendMember, cfgInstance, origTileBlend);

                    lastAppliedTileBlendOff = wantDisableTileBlend;
                    hasAppliedTileBlend = true;
                }
                catch
                {
                    tileBlendMember = null;
                }
            }
        }
    }

    internal void Restore()
    {
        if (cfgInstance is not null)
        {
            if (hasAppliedAfterimages && lastAppliedAfterimagesOff && hasOrigAfterimages && afterimagesMember is not null)
            {
                try { SetValue(afterimagesMember, cfgInstance, origAfterimages); } catch { }
            }
            if (lastAppliedParticleLimit != -1 && hasOrigParticleLimit && particleLimitMember is not null)
            {
                try { SetValue(particleLimitMember, cfgInstance, origParticleLimit); } catch { }
            }
            if (hasAppliedScreenshake && lastAppliedScreenshakeOff && hasOrigScreenshake && origScreenshake is not null && screenshakeMember is not null)
            {
                try { SetValue(screenshakeMember, cfgInstance, origScreenshake); } catch { }
            }
            if (hasAppliedExtras && lastAppliedExtrasOff)
            {
                if (hasOrigSunkenDistort && sunkenDistortMember is not null)
                {
                    try { SetValue(sunkenDistortMember, cfgInstance, origSunkenDistort); } catch { }
                }
                if (hasOrigTextEffects && textEffectsMember is not null)
                {
                    try { SetValue(textEffectsMember, cfgInstance, origTextEffects); } catch { }
                }
            }
            if (hasAppliedTileBlend && lastAppliedTileBlendOff && hasOrigTileBlend && origTileBlend is not null && tileBlendMember is not null)
            {
                try { SetValue(tileBlendMember, cfgInstance, origTileBlend); } catch { }
            }
        }

        lastAppliedParticleLimit = -1;
        hasAppliedAfterimages = false;
        lastAppliedAfterimagesOff = false;
        hasAppliedScreenshake = false;
        lastAppliedScreenshakeOff = false;
        hasAppliedExtras = false;
        lastAppliedExtrasOff = false;
        hasAppliedTileBlend = false;
        lastAppliedTileBlendOff = false;
    }

    internal void Reset()
    {
        Restore();
        cfgInstance = null;
        afterimagesMember = null;
        particleLimitMember = null;
        screenshakeMember = null;
        sunkenDistortMember = null;
        textEffectsMember = null;
        tileBlendMember = null;
        hasOrigAfterimages = false;
        hasOrigParticleLimit = false;
        hasOrigScreenshake = false;
        origScreenshake = null;
        hasOrigSunkenDistort = false;
        hasOrigTextEffects = false;
        hasOrigTileBlend = false;
        origTileBlend = null;
        tileBlendDisableEnum = null;
        enabled = false;
        yielded = false;
        yieldReason = string.Empty;
        wasInMenu = true;
    }

    internal string BuildBootSummary()
    {
        if (yielded)
            return $"clientCfg=yielded({yieldReason})";
        return Active ? "clientCfg=liveSync" : "clientCfg=off";
    }

    private void ApplyBoolMember(ref MemberInfo? member, bool hasOrig, bool origVal, bool forceFalse)
    {
        if (member is null || cfgInstance is null)
            return;

        try
        {
            if (forceFalse)
                SetValue(member, cfgInstance, false);
            else if (hasOrig)
                SetValue(member, cfgInstance, origVal);
        }
        catch
        {
            member = null;
        }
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
