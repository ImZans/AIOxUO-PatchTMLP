#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework.Graphics;
using Terraria.Graphics.Effects;
using Terraria.ModLoader;

using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Overhaul;

/// <summary>
/// CalamityOverhaul-scoped visual and memory optimizer (v2.0):
/// 1. Applies safe, auto-restored client tweaks to CWRClientConfig
///    (DomainConciseDisplay=true, RarityTextEffects=false, AmbienceDensity capped).
/// 2. Suppresses CalamityOverhaul screen filters in Filters.Scene during boss fights or load.
/// 3. Guards RenderTarget2D fields in CalamityOverhaul against Android scaling leaks (4-tick fence).
/// (Unused ModDust mask removed in v2.0 after telemetry confirmed CalamityOverhaul uses InnoVault PRT.)
/// </summary>
internal sealed class OverhaulVisualOptimizer
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags AnyStaticDeclared =
        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private static readonly string[] OverhaulFilterKeywords =
    {
        "cwr", "cwrmod", "cwrwof", "calamityoverhaul", "overhaul",
        "halibut", "murasama", "onikiri", "kikasa", "cyberspace", "domain",
        "miasma", "sandstorm", "festerstorm", "gorge", "scrapsiege",
        "seashrimp", "dungeonworld", "kiyume", "hadal",
    };

    private sealed class WatchedRtSlot
    {
        public readonly FieldInfo Field;
        public readonly object? Target;
        public readonly string Label;
        public RenderTarget2D? LastSeen;
        public int Replacements;

        public WatchedRtSlot(FieldInfo field, object? target, string label, RenderTarget2D? initial)
        {
            Field = field;
            Target = target;
            Label = label;
            LastSeen = initial;
        }
    }

    private sealed class PendingRtDispose
    {
        public readonly RenderTarget2D Target;
        public int DelayTicks;

        public PendingRtDispose(RenderTarget2D target, int delayTicks)
        {
            Target = target;
            DelayTicks = delayTicks;
        }
    }

    private Assembly? overhaulAsm;
    private FieldInfo? filterDictField;

    private readonly List<(object Target, FieldInfo? Field, PropertyInfo? Prop, object Original)> savedConfigValues = new();
    private readonly List<WatchedRtSlot> watchedRts = new();
    private readonly List<PendingRtDispose> pendingRts = new();
    private readonly HashSet<RenderTarget2D> queuedRts = new(ReferenceEqualityComparer.Instance);

    internal int ConfigTweaksApplied => savedConfigValues.Count;
    internal int WatchedRtCount => watchedRts.Count;
    internal int FiltersSuppressed { get; private set; }
    internal int LeakedRtDisposed { get; private set; }

    internal void Install(Assembly? asm, Mod? overhaulMod, bool optimizeClientConfig, bool fixRenderTargetLeak, string preset)
    {
        overhaulAsm = asm;
        InitFilterReflection();

        if (optimizeClientConfig && overhaulMod is not null)
            ApplyClientConfigTweaks(overhaulMod, preset);

        if (fixRenderTargetLeak && asm is not null)
            BindRenderTargetGuard(asm, overhaulMod);
    }

    private void InitFilterReflection()
    {
        try
        {
            Type? baseType = typeof(FilterManager).BaseType;
            while (baseType is not null && filterDictField is null)
            {
                filterDictField = baseType.GetField("_effects", AnyFlags);
                baseType = baseType.BaseType;
            }
        }
        catch { }
    }

    private void ApplyClientConfigTweaks(Mod overhaulMod, string preset)
    {
        try
        {
            Type? cfgMgr = typeof(ModLoader).Assembly.GetType("Terraria.ModLoader.Config.ConfigManager");
            FieldInfo? configsField = cfgMgr?.GetField("Configs", AnyFlags);
            if (configsField?.GetValue(null) is not IDictionary configsDict)
                return;

            if (!configsDict.Contains(overhaulMod) || configsDict[overhaulMod] is not IList modConfigs)
                return;

            float maxAmbience = preset == "ultra" ? 0.25f : 0.4f;

            for (int i = 0; i < modConfigs.Count; i++)
            {
                object? cfg = modConfigs[i];
                if (cfg is null)
                    continue;

                Type ct = cfg.GetType();
                TrySetBool(cfg, ct, "DomainConciseDisplay", true);
                TrySetBool(cfg, ct, "RarityTextEffects", false);
                TryCapFloat(cfg, ct, "AmbienceDensity", maxAmbience);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] ClientConfig optimization skipped: {ex.Message}");
        }
    }

    private void TrySetBool(object cfg, Type ct, string memberName, bool desired)
    {
        PropertyInfo? p = ct.GetProperty(memberName, AnyFlags);
        if (p is not null && p.CanRead && p.CanWrite && p.PropertyType == typeof(bool))
        {
            bool orig = (bool)(p.GetValue(cfg) ?? false);
            if (orig != desired)
            {
                savedConfigValues.Add((cfg, null, p, orig));
                p.SetValue(cfg, desired);
            }
            return;
        }

        FieldInfo? f = ct.GetField(memberName, AnyFlags);
        if (f is not null && f.FieldType == typeof(bool))
        {
            bool orig = (bool)(f.GetValue(cfg) ?? false);
            if (orig != desired)
            {
                savedConfigValues.Add((cfg, f, null, orig));
                f.SetValue(cfg, desired);
            }
        }
    }

    private void TryCapFloat(object cfg, Type ct, string memberName, float maxVal)
    {
        PropertyInfo? p = ct.GetProperty(memberName, AnyFlags);
        if (p is not null && p.CanRead && p.CanWrite && p.PropertyType == typeof(float))
        {
            float orig = (float)(p.GetValue(cfg) ?? 0f);
            if (orig > maxVal)
            {
                savedConfigValues.Add((cfg, null, p, orig));
                p.SetValue(cfg, maxVal);
            }
            return;
        }

        FieldInfo? f = ct.GetField(memberName, AnyFlags);
        if (f is not null && f.FieldType == typeof(float))
        {
            float orig = (float)(f.GetValue(cfg) ?? 0f);
            if (orig > maxVal)
            {
                savedConfigValues.Add((cfg, f, null, orig));
                f.SetValue(cfg, maxVal);
            }
        }
    }

    internal void StepFilters(string filterMode, int thermalState, bool bossActive, bool bulletHell)
    {
        if (filterMode == "off" || Filters.Scene is null)
            return;

        bool suppress = filterMode == "always" ||
                        (filterMode == "adaptive" &&
                         (thermalState >= AioThermalGovernor.StateWarm || bossActive || bulletHell));
        if (!suppress)
            return;

        try
        {
            if (filterDictField?.GetValue(Filters.Scene) is not Dictionary<string, Filter> effects)
                return;

            foreach (var pair in effects)
            {
                Filter? f = pair.Value;
                if (f is null || !f.IsActive())
                    continue;

                bool ownedByOverhaul =
                    (overhaulAsm is not null && f.GetType().Assembly == overhaulAsm) ||
                    MatchesOverhaulKey(pair.Key);

                if (!ownedByOverhaul)
                    continue;

                if (f.Priority < EffectPriority.VeryHigh || filterMode == "always")
                {
                    f.Deactivate();
                    if (f.Opacity > 0.01f)
                        f.Opacity = 0f;
                    FiltersSuppressed++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:overhaul] Filter step skipped: {ex.Message}");
        }
    }

    private static bool MatchesOverhaulKey(string key)
    {
        if (string.IsNullOrEmpty(key))
            return false;

        string lower = key.ToLowerInvariant();
        for (int i = 0; i < OverhaulFilterKeywords.Length; i++)
        {
            if (lower.Contains(OverhaulFilterKeywords[i], StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private void BindRenderTargetGuard(Assembly asm, Mod? overhaulMod)
    {
        watchedRts.Clear();
        Type[] types = SafeGetTypes(asm);
        for (int i = 0; i < types.Length; i++)
        {
            Type t = types[i];
            if (t.IsGenericTypeDefinition)
                continue;

            FieldInfo[] fields;
            try { fields = t.GetFields(AnyStaticDeclared); }
            catch { continue; }

            for (int j = 0; j < fields.Length; j++)
            {
                FieldInfo f = fields[j];
                if (!typeof(RenderTarget2D).IsAssignableFrom(f.FieldType))
                    continue;

                try
                {
                    RenderTarget2D? current = f.GetValue(null) as RenderTarget2D;
                    watchedRts.Add(new WatchedRtSlot(f, null, $"{t.Name}.{f.Name}", current));
                }
                catch { }
            }
        }

        if (overhaulMod is not null)
        {
            try
            {
                foreach (ILoadable loadable in overhaulMod.GetContent())
                {
                    if (loadable is not ModSystem sys)
                        continue;

                    Type st = sys.GetType();
                    FieldInfo[] fields = st.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    for (int j = 0; j < fields.Length; j++)
                    {
                        FieldInfo f = fields[j];
                        if (!typeof(RenderTarget2D).IsAssignableFrom(f.FieldType))
                            continue;

                        try
                        {
                            RenderTarget2D? current = f.GetValue(sys) as RenderTarget2D;
                            watchedRts.Add(new WatchedRtSlot(f, sys, $"{st.Name}.{f.Name}", current));
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }
    }

    internal void StepRenderTargetGuard(bool logStatus)
    {
        DrainPendingRts();
        if (watchedRts.Count == 0)
            return;

        for (int i = 0; i < watchedRts.Count; i++)
        {
            WatchedRtSlot slot = watchedRts[i];
            RenderTarget2D? current;
            try { current = slot.Field.GetValue(slot.Target) as RenderTarget2D; }
            catch { continue; }

            if (ReferenceEquals(current, slot.LastSeen))
                continue;

            RenderTarget2D? prev = slot.LastSeen;
            slot.LastSeen = current;

            if (prev is not null && !prev.IsDisposed && !IsRtReferencedElsewhere(prev) && queuedRts.Add(prev))
            {
                pendingRts.Add(new PendingRtDispose(prev, 4));
                slot.Replacements++;
                if (slot.Replacements == 3 && logStatus)
                    Console.WriteLine($"[D8300-AIO:overhaul] RenderTarget leak guard triggered on {slot.Label}.");
            }
        }
    }

    private bool IsRtReferencedElsewhere(RenderTarget2D target)
    {
        for (int i = 0; i < watchedRts.Count; i++)
        {
            if (ReferenceEquals(watchedRts[i].LastSeen, target))
                return true;
        }
        return false;
    }

    private void DrainPendingRts()
    {
        for (int i = pendingRts.Count - 1; i >= 0; i--)
        {
            PendingRtDispose item = pendingRts[i];
            item.DelayTicks--;
            if (item.DelayTicks > 0)
                continue;

            pendingRts.RemoveAt(i);
            queuedRts.Remove(item.Target);

            if (!item.Target.IsDisposed && !IsRtReferencedElsewhere(item.Target))
            {
                try
                {
                    item.Target.Dispose();
                    LeakedRtDisposed++;
                }
                catch { }
            }
        }
    }

    private static Type[] SafeGetTypes(Assembly asm)
    {
        try { return asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex)
        {
            var list = new List<Type>(ex.Types.Length);
            for (int i = 0; i < ex.Types.Length; i++)
            {
                if (ex.Types[i] is not null)
                    list.Add(ex.Types[i]!);
            }
            return list.ToArray();
        }
        catch { return Array.Empty<Type>(); }
    }

    internal void Dispose()
    {
        for (int i = 0; i < savedConfigValues.Count; i++)
        {
            var item = savedConfigValues[i];
            try
            {
                if (item.Field is not null) item.Field.SetValue(item.Target, item.Original);
                else if (item.Prop is not null && item.Prop.CanWrite) item.Prop.SetValue(item.Target, item.Original);
            }
            catch { }
        }
        savedConfigValues.Clear();

        for (int i = 0; i < pendingRts.Count; i++)
        {
            RenderTarget2D rt = pendingRts[i].Target;
            if (!rt.IsDisposed)
            {
                try { rt.Dispose(); }
                catch { }
            }
        }
        pendingRts.Clear();
        queuedRts.Clear();
        watchedRts.Clear();
        overhaulAsm = null;
    }
}
