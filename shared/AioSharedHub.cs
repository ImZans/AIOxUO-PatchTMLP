#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using Microsoft.Xna.Framework;
using Terraria;

namespace Dimensity8300AIO.Shared;

/// <summary>
/// Cross-ALC coordination bridge using strictly BCL types stored in AppDomain data slots
/// "D8300AIO.Hub.v3" and "D8300AIO.Flags.v3". Because tML-Pocket-Launcher loads each feature
/// in manifest.json inside its own collectible AssemblyLoadContext, no custom types may be
/// shared across modules.
/// When AIO CORE (core_uo) is enabled, it hosts a single Main.OnPreDraw subscriber + single
/// Main.DoUpdateInWorld hook and broadcasts ticks/frames plus live TargetedThrottleEngine
/// deltas to all 10 downstream modules (AIO SUB-CORE, AIO 1-5, AIO LEC, AIO LEF, AIO LEW,
/// AIO OC DEBUG) with zero per-tick allocations.
/// </summary>
internal static class AioHubSchema
{
    internal const string SlotKey = "D8300AIO.Hub.v3";
    internal const string FlagsSlotKey = "D8300AIO.Flags.v3";

    internal const int SlotLock = 0;
    internal const int SlotInts = 1;
    internal const int SlotFloats = 2;
    internal const int SlotLongs = 3;
    internal const int SlotWorldListeners = 4;
    internal const int SlotPreDrawListeners = 5;
    internal const int SlotModuleSummaries = 6;
    internal const int SlotCount = 7;

    // Int array indices inside D8300AIO.Hub.v3 (24 slots)
    internal const int IntHubActive = 0;
    internal const int IntThermalState = 1;
    internal const int IntBossActive = 2;
    internal const int IntHostileProjCount = 3;
    internal const int IntMasterPresetCode = 4; // 0=balanced, 1=performance, 2=ultra, 3=low_end
    internal const int IntMasterTargetFps = 5;
    internal const int IntCompanionMode = 6;
    internal const int IntLowEndCalamityActive = 7;
    internal const int IntCalamityBaseActive = 8;
    internal const int IntDisablePreload = 9;
    internal const int IntTargetedDustDelta = 10;
    internal const int IntTargetedParticleDelta = 11;
    internal const int IntTargetedParallaxDelta = 12;
    internal const int IntTargetedAfterimageDelta = 13;
    internal const int IntTargetedDebuffDelta = 14;
    internal const int IntLauncherFpsCap = 15; // 0=unlimited, 30..240
    internal const int IntSubCoreHooks = 16;
    internal const int IntFargoLeProfile = 17; // 0=off, 1=balanced_le, 2=ultra_4gb, 3=extreme_3gb
    internal const int IntFargoLeHooks = 18;
    internal const int IntOcDebugActive = 19;
    internal const int IntOcIgnoreThermal = 20;
    internal const int IntOcSuppressGcTrim = 21;
    internal const int IntLowEndFargoActive = 22;
    internal const int IntFargoBaseActive = 23;
    internal const int IntCount = 24;

    // Cross-ALC module ownership flags (works even when AIO CORE is OFF!)
    internal const int FlagCalamityBaseActive = 0;
    internal const int FlagLowEndCalamityActive = 1;
    internal const int FlagDisablePreload = 2;
    internal const int FlagCalamityLeOwnsSharedHooks = 3;
    internal const int FlagSubCoreActive = 4;
    internal const int FlagFargoBaseActive = 5;
    internal const int FlagLowEndFargoActive = 6;
    internal const int FlagFargoLefOwnsSharedHooks = 7;
    internal const int FlagLowRamGuardOwner = 8; // 0=none, 1=AIO_LEC, 2=AIO_LEF, 3=AIO_LEW
    internal const int FlagOcDebugActive = 9;
    internal const int FlagOcIgnoreThermal = 10;
    internal const int FlagOcSuppressGcTrim = 11;
    internal const int FlagWotgBaseActive = 12;
    internal const int FlagLowEndWotgActive = 13;
    internal const int FlagWotgLewOwnsSharedHooks = 14;
    internal const int FlagCount = 16;

    internal const int RamOwnerNone = 0;
    internal const int RamOwnerLec = 1;
    internal const int RamOwnerLef = 2;
    internal const int RamOwnerLew = 3;

    // Float array indices
    internal const int FloatRenderFps = 0;
    internal const int FloatSmoothedMs = 1;
    internal const int FloatCount = 4;

    // Long array indices
    internal const int LongWorldTick = 0;
    internal const int LongDrawFrame = 1;
    internal const int LongListenersVersion = 2;
    internal const int LongCount = 4;

    internal static int EncodePreset(string preset)
    {
        return (preset ?? "balanced").Trim().ToLowerInvariant() switch
        {
            "performance" => 1,
            "ultra" => 2,
            "low_end" => 3,
            _ => 0,
        };
    }

    internal static string DecodePreset(int code)
    {
        return code switch
        {
            1 => "performance",
            2 => "ultra",
            3 => "low_end",
            _ => "balanced",
        };
    }

    internal static string ResolveEffectivePreset(string modulePreset, out bool inheritedFromCore)
    {
        string norm = (modulePreset ?? "follow_core").Trim().ToLowerInvariant();
        if (norm is "balanced" or "performance" or "ultra" or "low_end")
        {
            inheritedFromCore = false;
            return norm;
        }

        if (TryGetHub(out _, out int[]? ints, out _, out _, out _, out _, out _) &&
            ints is not null &&
            Volatile.Read(ref ints[IntHubActive]) == 1)
        {
            inheritedFromCore = true;
            return DecodePreset(Volatile.Read(ref ints[IntMasterPresetCode]));
        }

        inheritedFromCore = false;
        return "balanced";
    }

    internal static int ResolveTargetFps(int fallbackTargetFps)
    {
        if (TryGetHub(out _, out int[]? ints, out _, out _, out _, out _, out _) &&
            ints is not null &&
            Volatile.Read(ref ints[IntHubActive]) == 1)
        {
            int master = Volatile.Read(ref ints[IntMasterTargetFps]);
            if (master >= 30 && master <= 240)
                return master;
        }

        return Math.Clamp(fallbackTargetFps, 30, 240);
    }

    internal static bool ResolveCompanionMode(bool fallbackCompanionMode)
    {
        if (TryGetHub(out _, out int[]? ints, out _, out _, out _, out _, out _) &&
            ints is not null &&
            Volatile.Read(ref ints[IntHubActive]) == 1)
        {
            return Volatile.Read(ref ints[IntCompanionMode]) != 0;
        }

        return fallbackCompanionMode;
    }

    internal static int[] GetOrCreateFlags()
    {
        try
        {
            if (AppDomain.CurrentDomain.GetData(FlagsSlotKey) is int[] existing)
            {
                if (existing.Length >= FlagCount)
                    return existing;

                int[] resized = new int[FlagCount];
                Array.Copy(existing, resized, existing.Length);
                AppDomain.CurrentDomain.SetData(FlagsSlotKey, resized);
                if (AppDomain.CurrentDomain.GetData(FlagsSlotKey) is int[] afterResize && afterResize.Length >= FlagCount)
                    return afterResize;
                return resized;
            }

            int[] created = new int[FlagCount];
            AppDomain.CurrentDomain.SetData(FlagsSlotKey, created);
            if (AppDomain.CurrentDomain.GetData(FlagsSlotKey) is int[] current && current.Length >= FlagCount)
                return current;
            return created;
        }
        catch
        {
            return new int[FlagCount];
        }
    }

    internal static void SetCrossFlag(int flagIndex, bool active)
    {
        if ((uint)flagIndex >= FlagCount)
            return;

        int val = active ? 1 : 0;
        int[] flags = GetOrCreateFlags();
        Volatile.Write(ref flags[flagIndex], val);

        if (TryGetHub(out _, out int[]? ints, out _, out _, out _, out _, out _) && ints is not null && ints.Length >= IntCount)
        {
            switch (flagIndex)
            {
                case FlagLowEndCalamityActive:
                    Volatile.Write(ref ints[IntLowEndCalamityActive], val);
                    break;
                case FlagCalamityBaseActive:
                    Volatile.Write(ref ints[IntCalamityBaseActive], val);
                    break;
                case FlagDisablePreload:
                    Volatile.Write(ref ints[IntDisablePreload], val);
                    break;
                case FlagLowEndFargoActive:
                    Volatile.Write(ref ints[IntLowEndFargoActive], val);
                    break;
                case FlagFargoBaseActive:
                    Volatile.Write(ref ints[IntFargoBaseActive], val);
                    break;
                case FlagOcDebugActive:
                    Volatile.Write(ref ints[IntOcDebugActive], val);
                    break;
                case FlagOcIgnoreThermal:
                    Volatile.Write(ref ints[IntOcIgnoreThermal], val);
                    break;
                case FlagOcSuppressGcTrim:
                    Volatile.Write(ref ints[IntOcSuppressGcTrim], val);
                    break;
            }
        }
    }

    internal static bool ReadCrossFlag(int flagIndex)
    {
        if ((uint)flagIndex >= FlagCount)
            return false;

        try
        {
            if (AppDomain.CurrentDomain.GetData(FlagsSlotKey) is int[] flags && flags.Length > flagIndex)
            {
                if (Volatile.Read(ref flags[flagIndex]) != 0)
                    return true;
            }
        }
        catch
        {
            // Ignore.
        }

        if (TryGetHub(out _, out int[]? ints, out _, out _, out _, out _, out _) && ints is not null && ints.Length >= IntCount)
        {
            return flagIndex switch
            {
                FlagLowEndCalamityActive => Volatile.Read(ref ints[IntLowEndCalamityActive]) != 0,
                FlagCalamityBaseActive => Volatile.Read(ref ints[IntCalamityBaseActive]) != 0,
                FlagDisablePreload => Volatile.Read(ref ints[IntDisablePreload]) != 0,
                FlagLowEndFargoActive => Volatile.Read(ref ints[IntLowEndFargoActive]) != 0,
                FlagFargoBaseActive => Volatile.Read(ref ints[IntFargoBaseActive]) != 0,
                FlagOcDebugActive => Volatile.Read(ref ints[IntOcDebugActive]) != 0,
                FlagOcIgnoreThermal => Volatile.Read(ref ints[IntOcIgnoreThermal]) != 0,
                FlagOcSuppressGcTrim => Volatile.Read(ref ints[IntOcSuppressGcTrim]) != 0,
                _ => false,
            };
        }

        return false;
    }

    internal static bool TryClaimLowRamGuardOwner(int ownerId)
    {
        if (ownerId <= RamOwnerNone)
            return false;

        int[] flags = GetOrCreateFlags();
        int prev = Interlocked.CompareExchange(ref flags[FlagLowRamGuardOwner], ownerId, RamOwnerNone);
        return prev == RamOwnerNone || prev == ownerId;
    }

    internal static void ReleaseLowRamGuardOwner(int ownerId)
    {
        if (ownerId <= RamOwnerNone)
            return;

        try
        {
            if (AppDomain.CurrentDomain.GetData(FlagsSlotKey) is int[] flags && flags.Length > FlagLowRamGuardOwner)
                Interlocked.CompareExchange(ref flags[FlagLowRamGuardOwner], RamOwnerNone, ownerId);
        }
        catch
        {
            // Ignore.
        }
    }

    internal static int ReadLowRamGuardOwner()
    {
        try
        {
            if (AppDomain.CurrentDomain.GetData(FlagsSlotKey) is int[] flags && flags.Length > FlagLowRamGuardOwner)
                return Volatile.Read(ref flags[FlagLowRamGuardOwner]);
        }
        catch
        {
            // Ignore.
        }
        return RamOwnerNone;
    }

    internal static void WriteHubInt(int hubIntSlot, int value)
    {
        if ((uint)hubIntSlot >= IntCount)
            return;

        if (TryGetHub(out _, out int[]? ints, out _, out _, out _, out _, out _) &&
            ints is not null && ints.Length >= IntCount)
        {
            Volatile.Write(ref ints[hubIntSlot], value);
        }
    }

    internal static int ReadHubInt(int hubIntSlot, int fallback = 0)
    {
        if ((uint)hubIntSlot >= IntCount)
            return fallback;

        if (TryGetHub(out _, out int[]? ints, out _, out _, out _, out _, out _) &&
            ints is not null && ints.Length >= IntCount)
        {
            return Volatile.Read(ref ints[hubIntSlot]);
        }

        return fallback;
    }

    internal static bool IsLowEndCalamityActive => ReadCrossFlag(FlagLowEndCalamityActive);
    internal static bool IsCalamityBaseActive => ReadCrossFlag(FlagCalamityBaseActive);
    internal static bool DoesCalamityLeOwnSharedHooks => ReadCrossFlag(FlagCalamityLeOwnsSharedHooks);
    internal static bool IsSubCoreActive => ReadCrossFlag(FlagSubCoreActive);
    internal static bool IsFargoBaseActive => ReadCrossFlag(FlagFargoBaseActive);
    internal static bool IsLowEndFargoActive => ReadCrossFlag(FlagLowEndFargoActive);
    internal static bool DoesFargoLefOwnSharedHooks => ReadCrossFlag(FlagFargoLefOwnsSharedHooks);
    internal static bool IsWotgBaseActive => ReadCrossFlag(FlagWotgBaseActive);
    internal static bool IsLowEndWotgActive => ReadCrossFlag(FlagLowEndWotgActive);
    internal static bool DoesWotgLewOwnSharedHooks => ReadCrossFlag(FlagWotgLewOwnsSharedHooks);
    internal static bool IsOcDebugActive => ReadCrossFlag(FlagOcDebugActive);
    internal static bool IsOcIgnoreThermal => ReadCrossFlag(FlagOcIgnoreThermal);
    internal static bool IsOcSuppressGcTrim => ReadCrossFlag(FlagOcSuppressGcTrim);

    internal static bool IsPreloadDisabledByHub =>
        ReadCrossFlag(FlagDisablePreload) ||
        ReadCrossFlag(FlagLowEndCalamityActive) ||
        ReadCrossFlag(FlagLowEndFargoActive) ||
        ReadCrossFlag(FlagLowEndWotgActive);

    internal static int ReadTargetedDelta(int hubIntSlot)
    {
        if ((uint)hubIntSlot >= IntCount)
            return 0;

        if (TryGetHub(out _, out int[]? ints, out _, out _, out _, out _, out _) &&
            ints is not null &&
            ints.Length >= IntCount &&
            Volatile.Read(ref ints[IntHubActive]) == 1)
        {
            return Volatile.Read(ref ints[hubIntSlot]);
        }

        return 0;
    }

    internal static string ReadAttachedModulesSnapshot()
    {
        if (TryGetHub(out object? sLock, out _, out _, out _, out _, out _, out Dictionary<string, string>? summaries) &&
            sLock is not null && summaries is not null)
        {
            lock (sLock)
            {
                if (summaries.Count == 0)
                    return "none";
                var parts = new List<string>(summaries.Count);
                foreach (KeyValuePair<string, string> kv in summaries)
                    parts.Add($"{kv.Key}({kv.Value})");
                return string.Join(", ", parts);
            }
        }
        return "hub_off";
    }

    internal static bool TryGetHub(
        out object? syncLock,
        out int[]? ints,
        out float[]? floats,
        out long[]? longs,
        out List<Action<int, bool, ulong>>? worldListeners,
        out List<Action<uint>>? preDrawListeners,
        out Dictionary<string, string>? summaries)
    {
        syncLock = null;
        ints = null;
        floats = null;
        longs = null;
        worldListeners = null;
        preDrawListeners = null;
        summaries = null;

        try
        {
            if (AppDomain.CurrentDomain.GetData(SlotKey) is object[] arr && arr.Length >= SlotCount)
            {
                syncLock = arr[SlotLock];
                ints = arr[SlotInts] as int[];
                floats = arr[SlotFloats] as float[];
                longs = arr[SlotLongs] as long[];
                worldListeners = arr[SlotWorldListeners] as List<Action<int, bool, ulong>>;
                preDrawListeners = arr[SlotPreDrawListeners] as List<Action<uint>>;
                summaries = arr[SlotModuleSummaries] as Dictionary<string, string>;
                return syncLock is not null && ints is not null && floats is not null &&
                       longs is not null && worldListeners is not null && preDrawListeners is not null &&
                       summaries is not null;
            }
        }
        catch
        {
            // Defensive fallback.
        }

        return false;
    }
}

/// <summary>
/// Owned by AIO CORE (core_uo): publishes the cross-ALC hub v3 and broadcasts Main.OnPreDraw,
/// Main.DoUpdateInWorld, and TargetedThrottleEngine deltas to all attached AIO modules
/// with zero per-tick allocations.
/// </summary>
internal sealed class AioHubHost : IDisposable
{
    private readonly object syncLock = new();
    private readonly int[] ints = new int[AioHubSchema.IntCount];
    private readonly float[] floats = new float[AioHubSchema.FloatCount];
    private readonly long[] longs = new long[AioHubSchema.LongCount];
    private readonly List<Action<int, bool, ulong>> worldListeners = new();
    private readonly List<Action<uint>> preDrawListeners = new();
    private readonly Dictionary<string, string> summaries = new(StringComparer.OrdinalIgnoreCase);

    private long cachedVersion = -1;
    private Action<int, bool, ulong>[] worldSnapshot = Array.Empty<Action<int, bool, ulong>>();
    private Action<uint>[] preDrawSnapshot = Array.Empty<Action<uint>>();
    private uint drawFrameCounter;
    private bool published;

    internal void Publish(string masterPreset, int targetFps, bool companionMode, bool disablePreload, int launcherFpsCap = 60)
    {
        ints[AioHubSchema.IntHubActive] = 1;
        ints[AioHubSchema.IntThermalState] = AioThermalGovernor.StateCool;
        ints[AioHubSchema.IntBossActive] = 0;
        ints[AioHubSchema.IntHostileProjCount] = 0;
        ints[AioHubSchema.IntMasterPresetCode] = AioHubSchema.EncodePreset(masterPreset);
        ints[AioHubSchema.IntMasterTargetFps] = Math.Clamp(targetFps, 30, 240);
        ints[AioHubSchema.IntCompanionMode] = companionMode ? 1 : 0;
        ints[AioHubSchema.IntLowEndCalamityActive] = AioHubSchema.ReadCrossFlag(AioHubSchema.FlagLowEndCalamityActive) ? 1 : 0;
        ints[AioHubSchema.IntCalamityBaseActive] = AioHubSchema.ReadCrossFlag(AioHubSchema.FlagCalamityBaseActive) ? 1 : 0;
        ints[AioHubSchema.IntDisablePreload] = (disablePreload || AioHubSchema.IsPreloadDisabledByHub) ? 1 : 0;
        ints[AioHubSchema.IntTargetedDustDelta] = 0;
        ints[AioHubSchema.IntTargetedParticleDelta] = 0;
        ints[AioHubSchema.IntTargetedParallaxDelta] = 0;
        ints[AioHubSchema.IntTargetedAfterimageDelta] = 0;
        ints[AioHubSchema.IntTargetedDebuffDelta] = 0;
        ints[AioHubSchema.IntLauncherFpsCap] = launcherFpsCap;
        ints[AioHubSchema.IntSubCoreHooks] = 0;
        ints[AioHubSchema.IntFargoLeProfile] = 0;
        ints[AioHubSchema.IntFargoLeHooks] = 0;
        ints[AioHubSchema.IntOcDebugActive] = AioHubSchema.ReadCrossFlag(AioHubSchema.FlagOcDebugActive) ? 1 : 0;
        ints[AioHubSchema.IntOcIgnoreThermal] = AioHubSchema.ReadCrossFlag(AioHubSchema.FlagOcIgnoreThermal) ? 1 : 0;
        ints[AioHubSchema.IntOcSuppressGcTrim] = AioHubSchema.ReadCrossFlag(AioHubSchema.FlagOcSuppressGcTrim) ? 1 : 0;
        ints[AioHubSchema.IntLowEndFargoActive] = AioHubSchema.ReadCrossFlag(AioHubSchema.FlagLowEndFargoActive) ? 1 : 0;
        ints[AioHubSchema.IntFargoBaseActive] = AioHubSchema.ReadCrossFlag(AioHubSchema.FlagFargoBaseActive) ? 1 : 0;

        floats[AioHubSchema.FloatRenderFps] = 60f;
        floats[AioHubSchema.FloatSmoothedMs] = 16.67f;

        object[] payload = new object[AioHubSchema.SlotCount];
        payload[AioHubSchema.SlotLock] = syncLock;
        payload[AioHubSchema.SlotInts] = ints;
        payload[AioHubSchema.SlotFloats] = floats;
        payload[AioHubSchema.SlotLongs] = longs;
        payload[AioHubSchema.SlotWorldListeners] = worldListeners;
        payload[AioHubSchema.SlotPreDrawListeners] = preDrawListeners;
        payload[AioHubSchema.SlotModuleSummaries] = summaries;

        AppDomain.CurrentDomain.SetData(AioHubSchema.SlotKey, payload);
        published = true;
    }

    internal void UpdateMetrics(int state, bool bossActive, int hostileCount, double renderFps, double smoothedMs, ulong tick)
    {
        Volatile.Write(ref ints[AioHubSchema.IntThermalState], state);
        Volatile.Write(ref ints[AioHubSchema.IntBossActive], bossActive ? 1 : 0);
        Volatile.Write(ref ints[AioHubSchema.IntHostileProjCount], hostileCount);
        floats[AioHubSchema.FloatRenderFps] = (float)renderFps;
        floats[AioHubSchema.FloatSmoothedMs] = (float)smoothedMs;
        Volatile.Write(ref longs[AioHubSchema.LongWorldTick], (long)tick);
    }

    internal void UpdateTargetedDeltas(int dust, int particles, int parallax, int afterimages, int debuff)
    {
        Volatile.Write(ref ints[AioHubSchema.IntTargetedDustDelta], dust);
        Volatile.Write(ref ints[AioHubSchema.IntTargetedParticleDelta], particles);
        Volatile.Write(ref ints[AioHubSchema.IntTargetedParallaxDelta], parallax);
        Volatile.Write(ref ints[AioHubSchema.IntTargetedAfterimageDelta], afterimages);
        Volatile.Write(ref ints[AioHubSchema.IntTargetedDebuffDelta], debuff);
    }

    internal bool IsLowEndCalamityActive =>
        Volatile.Read(ref ints[AioHubSchema.IntLowEndCalamityActive]) != 0 ||
        AioHubSchema.IsLowEndCalamityActive;

    internal bool IsLowEndFargoActive =>
        Volatile.Read(ref ints[AioHubSchema.IntLowEndFargoActive]) != 0 ||
        AioHubSchema.IsLowEndFargoActive;

    internal bool IsLowEndWotgActive => AioHubSchema.IsLowEndWotgActive;

    internal bool IsPreloadDisabled =>
        Volatile.Read(ref ints[AioHubSchema.IntDisablePreload]) != 0 ||
        IsLowEndCalamityActive ||
        IsLowEndFargoActive ||
        IsLowEndWotgActive;

    internal void BroadcastPreDraw()
    {
        EnsureSnapshotsCurrent();
        uint frame = unchecked(++drawFrameCounter);
        Volatile.Write(ref longs[AioHubSchema.LongDrawFrame], frame);

        Action<uint>[] snap = preDrawSnapshot;
        for (int i = 0; i < snap.Length; i++)
        {
            try { snap[i](frame); }
            catch { }
        }
    }

    internal void BroadcastWorldTick(int state, bool bossActive, ulong tick)
    {
        EnsureSnapshotsCurrent();
        Action<int, bool, ulong>[] snap = worldSnapshot;
        for (int i = 0; i < snap.Length; i++)
        {
            try { snap[i](state, bossActive, tick); }
            catch { }
        }
    }

    internal string BuildAttachedModulesSummary()
    {
        lock (syncLock)
        {
            if (summaries.Count == 0)
                return "none";

            var parts = new List<string>(summaries.Count);
            foreach (KeyValuePair<string, string> kv in summaries)
                parts.Add($"{kv.Key}({kv.Value})");
            return string.Join(", ", parts);
        }
    }

    private void EnsureSnapshotsCurrent()
    {
        long ver = Volatile.Read(ref longs[AioHubSchema.LongListenersVersion]);
        if (ver == cachedVersion)
            return;

        lock (syncLock)
        {
            ver = Volatile.Read(ref longs[AioHubSchema.LongListenersVersion]);
            worldSnapshot = worldListeners.Count > 0 ? worldListeners.ToArray() : Array.Empty<Action<int, bool, ulong>>();
            preDrawSnapshot = preDrawListeners.Count > 0 ? preDrawListeners.ToArray() : Array.Empty<Action<uint>>();
            cachedVersion = ver;
        }
    }

    public void Dispose()
    {
        Volatile.Write(ref ints[AioHubSchema.IntHubActive], 0);
        lock (syncLock)
        {
            worldListeners.Clear();
            preDrawListeners.Clear();
            summaries.Clear();
            worldSnapshot = Array.Empty<Action<int, bool, ulong>>();
            preDrawSnapshot = Array.Empty<Action<uint>>();
            longs[AioHubSchema.LongListenersVersion]++;
        }

        if (published)
        {
            published = false;
            try { AppDomain.CurrentDomain.SetData(AioHubSchema.SlotKey, null); }
            catch { }
        }
    }
}

/// <summary>
/// Used by each downstream module (AIO SUB-CORE, AIO 1-5, AIO LEC, AIO LEF, AIO OC DEBUG).
/// Plugs directly into AIO CORE's shared hub when active (0 extra Main.DoUpdateInWorld hooks
/// and 0 extra Main.OnPreDraw subscribers). Automatically falls back to a standalone
/// OnPreDraw + DoUpdateInWorld driver if AIO CORE is disabled by the user.
/// </summary>
internal sealed class AioHubClient : IDisposable
{
    private delegate void DoUpdateInWorldOrig(Main main, Stopwatch sw);
    private delegate void DoUpdateInWorldHook(DoUpdateInWorldOrig orig, Main main, Stopwatch sw);

    // Per-ALC static slot for standalone fallback (each feature lives in its own ALC).
    private static AioHubClient? standaloneInstance;

    private string moduleName = string.Empty;
    private Action<int, bool, ulong>? worldCallback;
    private Action<uint>? preDrawCallback;

    // Hub mode
    private object? hubLock;
    private long[]? hubLongs;
    private List<Action<int, bool, ulong>>? hubWorldListeners;
    private List<Action<uint>>? hubPreDrawListeners;
    private Dictionary<string, string>? hubSummaries;
    private float[]? hubFloats;
    private int[]? hubInts;

    // Standalone fallback mode
    private AioThermalGovernor? fallbackGovernor;
    private IDisposable? fallbackUpdateHook;
    private bool fallbackPreDrawSubscribed;
    private ulong fallbackTickCounter;
    private uint fallbackDrawFrame;
    private bool disposed;

    internal bool ConnectedToHub { get; private set; }

    internal double EstimatedFps
    {
        get
        {
            if (ConnectedToHub && hubFloats is not null)
                return hubFloats[AioHubSchema.FloatRenderFps];
            return fallbackGovernor?.EstimatedFps ?? 60.0;
        }
    }

    internal double SmoothedFrameMs
    {
        get
        {
            if (ConnectedToHub && hubFloats is not null)
                return hubFloats[AioHubSchema.FloatSmoothedMs];
            return fallbackGovernor?.SmoothedFrameMs ?? 16.67;
        }
    }

    internal int HostileProjectileCount
    {
        get
        {
            if (ConnectedToHub && hubInts is not null)
                return Volatile.Read(ref hubInts[AioHubSchema.IntHostileProjCount]);
            return fallbackGovernor?.ActiveHostileProjectiles ?? 0;
        }
    }

    internal int TargetedDustDelta =>
        (ConnectedToHub && hubInts is not null && hubInts.Length >= AioHubSchema.IntCount)
            ? Volatile.Read(ref hubInts[AioHubSchema.IntTargetedDustDelta])
            : 0;

    internal int TargetedParticleDelta =>
        (ConnectedToHub && hubInts is not null && hubInts.Length >= AioHubSchema.IntCount)
            ? Volatile.Read(ref hubInts[AioHubSchema.IntTargetedParticleDelta])
            : 0;

    internal int TargetedAfterimageDelta =>
        (ConnectedToHub && hubInts is not null && hubInts.Length >= AioHubSchema.IntCount)
            ? Volatile.Read(ref hubInts[AioHubSchema.IntTargetedAfterimageDelta])
            : 0;

    internal int LauncherFpsCap =>
        (ConnectedToHub && hubInts is not null && hubInts.Length >= AioHubSchema.IntCount)
            ? Volatile.Read(ref hubInts[AioHubSchema.IntLauncherFpsCap])
            : 60;

    internal void Attach(
        string modKey,
        string bootTag,
        int fallbackTargetFps,
        Action<int, bool, ulong> onWorldTick,
        Action<uint>? onPreDraw = null,
        int launcherFpsCap = 60)
    {
        moduleName = modKey;
        worldCallback = onWorldTick;
        preDrawCallback = onPreDraw;

        if (AioHubSchema.TryGetHub(
                out object? sLock,
                out int[]? sInts,
                out float[]? sFloats,
                out long[]? sLongs,
                out List<Action<int, bool, ulong>>? sWorld,
                out List<Action<uint>>? sPreDraw,
                out Dictionary<string, string>? sSummaries) &&
            sLock is not null && sInts is not null && sFloats is not null &&
            sLongs is not null && sWorld is not null && sPreDraw is not null && sSummaries is not null &&
            Volatile.Read(ref sInts[AioHubSchema.IntHubActive]) == 1)
        {
            lock (sLock)
            {
                if (Volatile.Read(ref sInts[AioHubSchema.IntHubActive]) == 1)
                {
                    sWorld.Add(onWorldTick);
                    if (onPreDraw is not null)
                        sPreDraw.Add(onPreDraw);
                    sSummaries[modKey] = bootTag;
                    Interlocked.Increment(ref sLongs[AioHubSchema.LongListenersVersion]);

                    hubLock = sLock;
                    hubInts = sInts;
                    hubFloats = sFloats;
                    hubLongs = sLongs;
                    hubWorldListeners = sWorld;
                    hubPreDrawListeners = sPreDraw;
                    hubSummaries = sSummaries;
                    ConnectedToHub = true;
                    return;
                }
            }
        }

        // Standalone fallback (AIO CORE disabled): attach local OnPreDraw + DoUpdateInWorld
        ConnectedToHub = false;
        fallbackGovernor = new AioThermalGovernor(fallbackTargetFps, launcherFpsCap);
        standaloneInstance = this;

        try
        {
            Main.OnPreDraw += OnStandalonePreDraw;
            fallbackPreDrawSubscribed = true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:{modKey}] Standalone Main.OnPreDraw skipped: {ex.Message}");
        }

        try
        {
            MethodInfo? doUpdate = typeof(Main).GetMethod(
                "DoUpdateInWorld",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(Stopwatch) },
                null);
            if (doUpdate is not null)
                fallbackUpdateHook = RuntimeHookHelper.Create(doUpdate, (DoUpdateInWorldHook)OnStandaloneUpdateInWorld);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:{modKey}] Standalone DoUpdateInWorld skipped: {ex.Message}");
        }
    }

    private static void OnStandalonePreDraw(GameTime gameTime)
    {
        AioHubClient? self = standaloneInstance;
        if (self is null || self.disposed || Main.gameMenu || Main.dedServ)
            return;

        self.fallbackGovernor?.SampleRenderFrame();
        uint frame = unchecked(++self.fallbackDrawFrame);
        try { self.preDrawCallback?.Invoke(frame); }
        catch { }
    }

    private static void OnStandaloneUpdateInWorld(DoUpdateInWorldOrig orig, Main main, Stopwatch sw)
    {
        orig(main, sw);

        AioHubClient? self = standaloneInstance;
        if (self is null || self.disposed || Main.gameMenu || Main.dedServ || !Program.IsMainThread)
            return;

        AioThermalGovernor? gov = self.fallbackGovernor;
        if (gov is null)
            return;

        self.fallbackTickCounter++;
        gov.Step(self.fallbackTickCounter);
        try { self.worldCallback?.Invoke(gov.State, gov.IsBossActive, self.fallbackTickCounter); }
        catch { }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        if (ConnectedToHub && hubLock is not null)
        {
            lock (hubLock)
            {
                if (worldCallback is not null)
                    hubWorldListeners?.Remove(worldCallback);
                if (preDrawCallback is not null)
                    hubPreDrawListeners?.Remove(preDrawCallback);
                if (!string.IsNullOrEmpty(moduleName))
                    hubSummaries?.Remove(moduleName);
                if (hubLongs is not null)
                    Interlocked.Increment(ref hubLongs[AioHubSchema.LongListenersVersion]);
            }
        }

        if (fallbackPreDrawSubscribed)
        {
            fallbackPreDrawSubscribed = false;
            try { Main.OnPreDraw -= OnStandalonePreDraw; }
            catch { }
        }

        try { fallbackUpdateHook?.Dispose(); }
        catch { }
        fallbackUpdateHook = null;

        if (ReferenceEquals(standaloneInstance, this))
            standaloneInstance = null;

        fallbackGovernor?.Reset();
        fallbackGovernor = null;

        hubLock = null;
        hubInts = null;
        hubFloats = null;
        hubLongs = null;
        hubWorldListeners = null;
        hubPreDrawListeners = null;
        hubSummaries = null;
        worldCallback = null;
        preDrawCallback = null;
        ConnectedToHub = false;
    }
}
