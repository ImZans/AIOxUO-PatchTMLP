#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using Dimensity8300AIO.Shared;
using Terraria;

namespace Dimensity8300AIO.OcDebug;

/// <summary>
/// Legitimate non-root Android performance push &amp; hardware telemetry engine for AIO OC DEBUG:
/// 1. Thermal Governor Override: flips MobileLauncher.Patches.Performance.AdpfPatch._ignoreHeadroomGovernor
///    and sets Hub v3 FlagOcIgnoreThermal so neither Launcher nor AIO steps down under heat.
/// 2. ADPF PowerHAL Aggressive Boost: invokes IAndroidBridge.SetGameState(GameplayUninterruptible) and
///    sends bounded sustained work-duration hints via ReportFrameWorkDuration so PowerHAL keeps Big/Prime
///    CPU &amp; GPU clocks ramped without decaying between frames.
/// 3. Main-Thread Priority &amp; Big/Prime Core Pinning: reads read-only /sys/devices/system/cpu/cpu*/cpufreq/cpuinfo_max_freq,
///    identifies highest-clock performance cluster, raises ThreadPriority.Highest, and pins main thread via
///    sanctioned Linux libc sched_setaffinity (saving &amp; restoring exact original cpu_set_t mask on Dispose).
/// 4. Sustained Low-Latency GC Push: saves &amp; enforces GCSettings.LatencyMode.SustainedLowLatency.
/// 5. Optional thermal safety cutoff (auto_release_99) when headroom &gt;= 0.99 or OS reports Throttling.
/// </summary>
internal sealed class AndroidPushEngine
{
    private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int CpuSetWords = 16; // 1024 CPUs (128 bytes, standard glibc/bionic cpu_set_t)

    [DllImport("libc", EntryPoint = "sched_getaffinity", SetLastError = true)]
    private static extern int SchedGetAffinity(int pid, UIntPtr cpusetsize, [Out] ulong[] mask);

    [DllImport("libc", EntryPoint = "sched_setaffinity", SetLastError = true)]
    private static extern int SchedSetAffinity(int pid, UIntPtr cpusetsize, [In] ulong[] mask);

    private OcDebugConfig cfg = new();

    // Reflected Launcher AdpfPatch & IAndroidBridge handles
    private FieldInfo? adpfIgnoreField;
    private bool savedAdpfIgnore;
    private bool origAdpfIgnore;
    private bool adpfOverrideApplied;

    private FieldInfo? adpfBridgeField;
    private PropertyInfo? headroomProp;
    private PropertyInfo? pressureProp;
    private MethodInfo? reportDurationMethod;
    private MethodInfo? setGameStateMethod;
    private object? gameStateUninterruptibleEnum;
    private object? gameStateInterruptibleEnum;
    private bool gameStateBoosted;

    // CPU affinity & thread priority state (restored 100% on Dispose)
    private bool savedThreadPriority;
    private ThreadPriority origThreadPriority;
    private bool savedCpuAffinity;
    private readonly ulong[] origAffinityMask = new ulong[CpuSetWords];
    private ulong appliedBigCoreMask;
    private int detectedCpuCount;
    private int maxDetectedKhz;
    private int minDetectedKhz;
    private string bigCoreRangeText = "n/a";

    // GC Latency state (restored 100% on Dispose)
    private bool savedGcMode;
    private GCLatencyMode origGcMode;
    private bool gcPushed;

    private bool safetyCutoffTripped;
    private bool active;

    internal bool AdpfOverrideActive => adpfOverrideApplied;
    internal bool AdpfBridgeBound => adpfBridgeField is not null && reportDurationMethod is not null;
    internal bool BigCorePinned => savedCpuAffinity;
    internal bool GcPushActive => gcPushed;
    internal bool SafetyCutoffTripped => safetyCutoffTripped;
    internal long AdpfBoostHintsSent { get; private set; }
    internal string BigCoreSummary => bigCoreRangeText;

    internal void BindAndApply(OcDebugConfig config, AioPatchHealth health)
    {
        RestoreAndReset();
        cfg = config;
        active = true;

        ResolveLauncherAdpf();
        ProbeCpuClusterTopology();

        // 1. Thermal Governor Override (Hub v3 + Launcher AdpfPatch._ignoreHeadroomGovernor)
        if (cfg.IgnoreThermalGovernor)
        {
            AioHubSchema.SetCrossFlag(AioHubSchema.FlagOcIgnoreThermal, true);
            ApplyAdpfThermalOverride(enable: true);
            health.RecordActive("OcThermalOverride", 0, adpfOverrideApplied ? "hub+AdpfPatch" : "hubOnly");
        }
        else
        {
            health.RecordAutoDisabled("OcThermalOverride", "cfg=off");
        }

        // 2. ADPF PowerHAL Boost
        if (cfg.AdpfAggressiveBoost && AdpfBridgeBound)
            health.RecordActive("OcAdpfBoost", 0, $"x{cfg.AdpfBoostFactor:F2}");
        else if (cfg.AdpfAggressiveBoost)
            health.RecordAutoDisabled("OcAdpfBoost", "bridge_unavailable");
        else
            health.RecordAutoDisabled("OcAdpfBoost", "cfg=off");

        // 3. Main-Thread Priority & Big/Prime Core Pinning
        if (cfg.PinBigPrimeCores)
        {
            ApplyMainThreadPriorityAndAffinity();
            health.RecordActive("OcCorePin", 0, savedCpuAffinity ? $"cores=[{bigCoreRangeText}]" : "prioOnly");
        }
        else
        {
            health.RecordAutoDisabled("OcCorePin", "cfg=off");
        }

        // 4. Sustained Low-Latency GC Push
        if (cfg.GcPushMode != "off")
        {
            ApplyGcPush();
            if (cfg.GcPushMode == "benchmark_suppress_trim")
                AioHubSchema.SetCrossFlag(AioHubSchema.FlagOcSuppressGcTrim, true);
            health.RecordActive("OcGcPush", 0, cfg.GcPushMode);
        }
        else
        {
            health.RecordAutoDisabled("OcGcPush", "cfg=off");
        }
    }

    internal (float Headroom, int Pressure) ReadLiveThermal()
    {
        float headroom = float.NaN;
        int pressure = 0;

        try
        {
            if (headroomProp?.GetValue(null) is float h)
                headroom = h;
            object? pObj = pressureProp?.GetValue(null);
            if (pObj is not null)
                pressure = Convert.ToInt32(pObj, CultureInfo.InvariantCulture);
        }
        catch { }

        return (headroom, pressure);
    }

    internal void Tick(ulong tick, double smoothedFrameMs, int activeTargetFps)
    {
        if (!active || Main.dedServ)
            return;

        if (Main.gameMenu)
        {
            if (gameStateBoosted)
                SetAndroidGameState(uninterruptible: false);
            return;
        }

        // Check optional thermal safety cutoff every 60 ticks (1s)
        if ((tick % 60UL) == 0UL && cfg.SafetyThermalCutoff != "off")
        {
            var (headroom, pressure) = ReadLiveThermal();
            bool extremeHeat = (!float.IsNaN(headroom) && headroom >= 0.99f) || pressure >= 2;
            if (extremeHeat && !safetyCutoffTripped)
            {
                if (cfg.SafetyThermalCutoff == "auto_release_99")
                {
                    safetyCutoffTripped = true;
                    AioHubSchema.SetCrossFlag(AioHubSchema.FlagOcIgnoreThermal, false);
                    ApplyAdpfThermalOverride(enable: false);
                    SetAndroidGameState(uninterruptible: false);
                    Console.WriteLine($"[AIO:oc_debug] SAFETY CUTOFF: extreme thermal detected (headroom={headroom:F2}, pressure={pressure}); released thermal override!");
                }
                else if (cfg.SafetyThermalCutoff == "warn_only" && (tick % 600UL) == 0UL)
                {
                    Console.WriteLine($"[AIO:oc_debug] THERMAL WARN: headroom={headroom:F2}, pressure={pressure} (profile={cfg.OcProfile}, ignoreThermal={cfg.IgnoreThermalGovernor})");
                }
            }
        }

        if (safetyCutoffTripped || !cfg.AdpfAggressiveBoost || !AdpfBridgeBound)
            return;

        // Re-apply Big/Prime affinity on main thread once in-world in case Install ran on worker thread
        if (cfg.PinBigPrimeCores && !savedCpuAffinity && Program.IsMainThread)
            ApplyMainThreadPriorityAndAffinity();

        if (!gameStateBoosted)
            SetAndroidGameState(uninterruptible: true);

        // Push bounded sustained ADPF work-duration hint every 4 ticks (~15 Hz)
        if ((tick & 3UL) == 0UL)
            SendAdpfBoostHint(smoothedFrameMs, activeTargetFps);
    }

    private void ResolveLauncherAdpf()
    {
        try
        {
            Assembly? mobilePatchesAsm = null;
            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < loaded.Length; i++)
            {
                if (string.Equals(loaded[i].GetName().Name, "MobileLauncher.Patches", StringComparison.OrdinalIgnoreCase))
                {
                    mobilePatchesAsm = loaded[i];
                    break;
                }
            }

            if (mobilePatchesAsm is null)
                return;

            Type? adpfType = mobilePatchesAsm.GetType("MobileLauncher.Patches.Performance.AdpfPatch", throwOnError: false);
            if (adpfType is null)
                return;

            adpfIgnoreField = adpfType.GetField("_ignoreHeadroomGovernor", StaticAny);
            adpfBridgeField = adpfType.GetField("_bridge", StaticAny);
            headroomProp = adpfType.GetProperty("CurrentThermalHeadroom", StaticAny);
            pressureProp = adpfType.GetProperty("CurrentThermalPressure", StaticAny);

            if (adpfBridgeField is not null)
            {
                Type bridgeIface = adpfBridgeField.FieldType;
                reportDurationMethod = bridgeIface.GetMethod(
                    "ReportFrameWorkDuration",
                    InstAny,
                    null,
                    new[] { typeof(long), typeof(long) },
                    null);

                MethodInfo[] methods = bridgeIface.GetMethods(InstAny);
                for (int i = 0; i < methods.Length; i++)
                {
                    if (methods[i].Name == "SetGameState" && methods[i].GetParameters().Length == 2)
                    {
                        setGameStateMethod = methods[i];
                        Type modeEnum = methods[i].GetParameters()[1].ParameterType;
                        if (modeEnum.IsEnum)
                        {
                            try { gameStateUninterruptibleEnum = Enum.Parse(modeEnum, "GameplayUninterruptible", ignoreCase: true); } catch { }
                            try { gameStateInterruptibleEnum = Enum.Parse(modeEnum, "GameplayInterruptible", ignoreCase: true); } catch { }
                        }
                        break;
                    }
                }
            }
        }
        catch { }
    }

    private void ApplyAdpfThermalOverride(bool enable)
    {
        if (adpfIgnoreField is null || adpfIgnoreField.FieldType != typeof(bool))
            return;

        try
        {
            if (enable)
            {
                if (!savedAdpfIgnore && adpfIgnoreField.GetValue(null) is bool orig)
                {
                    origAdpfIgnore = orig;
                    savedAdpfIgnore = true;
                }
                adpfIgnoreField.SetValue(null, true);
                adpfOverrideApplied = true;
            }
            else if (savedAdpfIgnore)
            {
                adpfIgnoreField.SetValue(null, origAdpfIgnore);
                savedAdpfIgnore = false;
                adpfOverrideApplied = false;
            }
        }
        catch
        {
            adpfOverrideApplied = false;
        }
    }

    private void SetAndroidGameState(bool uninterruptible)
    {
        if (adpfBridgeField is null || setGameStateMethod is null)
            return;

        try
        {
            object? bridge = adpfBridgeField.GetValue(null);
            object? mode = uninterruptible ? gameStateUninterruptibleEnum : gameStateInterruptibleEnum;
            if (bridge is not null && mode is not null)
            {
                setGameStateMethod.Invoke(bridge, new object[] { false, mode });
                gameStateBoosted = uninterruptible;
            }
        }
        catch { }
    }

    private void SendAdpfBoostHint(double smoothedFrameMs, int activeTargetFps)
    {
        if (adpfBridgeField is null || reportDurationMethod is null)
            return;

        try
        {
            object? bridge = adpfBridgeField.GetValue(null);
            if (bridge is null)
                return;

            int targetFps = Math.Clamp(activeTargetFps <= 0 ? 60 : activeTargetFps, 30, 120);
            long targetNanos = 1_000_000_000L / targetFps;
            double actualMs = Math.Clamp(smoothedFrameMs, 4.0, 33.3);
            long boostedActualNanos = (long)(actualMs * 1_000_000.0 * cfg.AdpfBoostFactor);
            // Keep strictly within PowerHAL sane envelope (0.75x .. 1.65x target budget)
            long minHint = (long)(targetNanos * 0.75);
            long maxHint = (long)(targetNanos * 1.65);
            long clampedActual = Math.Clamp(boostedActualNanos, minHint, maxHint);

            reportDurationMethod.Invoke(bridge, new object[] { targetNanos, clampedActual });
            AdpfBoostHintsSent++;
        }
        catch { }
    }

    private void ProbeCpuClusterTopology()
    {
        detectedCpuCount = Math.Clamp(Environment.ProcessorCount, 1, 64);
        maxDetectedKhz = 0;
        minDetectedKhz = int.MaxValue;
        appliedBigCoreMask = 0UL;
        bigCoreRangeText = "n/a";

        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
            return;

        int[] freqs = new int[detectedCpuCount];
        int valid = 0;
        for (int cpu = 0; cpu < detectedCpuCount; cpu++)
        {
            try
            {
                string path = $"/sys/devices/system/cpu/cpu{cpu}/cpufreq/cpuinfo_max_freq";
                if (!File.Exists(path))
                    continue;
                string txt = File.ReadAllText(path).Trim();
                if (int.TryParse(txt, NumberStyles.Integer, CultureInfo.InvariantCulture, out int khz) && khz > 0)
                {
                    freqs[cpu] = khz;
                    if (khz > maxDetectedKhz) maxDetectedKhz = khz;
                    if (khz < minDetectedKhz) minDetectedKhz = khz;
                    valid++;
                }
            }
            catch { }
        }

        if (valid == 0 || maxDetectedKhz <= 0)
        {
            // Fallback heuristic for 8-core Android big.LITTLE when sysfs cpufreq is restricted by SELinux:
            // upper half (cores 4..7) are universally Big/Prime on Dimensity / Snapdragon / Exynos octa-core SoCs.
            if (OperatingSystem.IsAndroid() && detectedCpuCount >= 8)
            {
                var ids = new List<int>(4);
                for (int c = detectedCpuCount / 2; c < detectedCpuCount; c++)
                {
                    appliedBigCoreMask |= (1UL << c);
                    ids.Add(c);
                }
                bigCoreRangeText = string.Join(",", ids) + "(heuristic)";
            }
            return;
        }

        // Select Big + Prime cores (>= 82% of peak cluster frequency; if homogeneous, select all cores)
        int cutoffKhz = (int)(maxDetectedKhz * 0.82);
        var selected = new List<int>(detectedCpuCount);
        for (int cpu = 0; cpu < detectedCpuCount; cpu++)
        {
            if (freqs[cpu] >= cutoffKhz)
            {
                appliedBigCoreMask |= (1UL << cpu);
                selected.Add(cpu);
            }
        }

        if (selected.Count > 0)
            bigCoreRangeText = $"{string.Join(",", selected)}@{maxDetectedKhz / 1000}MHz";
    }

    private void ApplyMainThreadPriorityAndAffinity()
    {
        try
        {
            if (!savedThreadPriority)
            {
                origThreadPriority = Thread.CurrentThread.Priority;
                savedThreadPriority = true;
            }
            Thread.CurrentThread.Priority = ThreadPriority.Highest;
        }
        catch { }

        if ((OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()) &&
            appliedBigCoreMask != 0UL &&
            !savedCpuAffinity)
        {
            try
            {
                UIntPtr size = (UIntPtr)(CpuSetWords * sizeof(ulong));
                Array.Clear(origAffinityMask, 0, origAffinityMask.Length);
                if (SchedGetAffinity(0, size, origAffinityMask) == 0)
                {
                    ulong[] target = new ulong[CpuSetWords];
                    target[0] = appliedBigCoreMask;
                    if (SchedSetAffinity(0, size, target) == 0)
                        savedCpuAffinity = true;
                }
            }
            catch
            {
                savedCpuAffinity = false;
            }
        }
    }

    private void ApplyGcPush()
    {
        try
        {
            if (!savedGcMode)
            {
                origGcMode = GCSettings.LatencyMode;
                savedGcMode = true;
            }
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
            gcPushed = true;
        }
        catch
        {
            gcPushed = false;
        }
    }

    internal string BuildHardwareSummary()
    {
        string freqStr = maxDetectedKhz > 0 ? $"{minDetectedKhz / 1000}-{maxDetectedKhz / 1000}MHz" : "sysfs_restricted";
        return $"cpus={detectedCpuCount}({freqStr}), bigPin={(savedCpuAffinity ? bigCoreRangeText : "off")}, " +
               $"adpfOverride={adpfOverrideApplied}, adpfBridge={AdpfBridgeBound}, gcPush={gcPushed}";
    }

    internal void RestoreAndReset()
    {
        active = false;
        safetyCutoffTripped = false;

        AioHubSchema.SetCrossFlag(AioHubSchema.FlagOcIgnoreThermal, false);
        AioHubSchema.SetCrossFlag(AioHubSchema.FlagOcSuppressGcTrim, false);

        if (gameStateBoosted)
            SetAndroidGameState(uninterruptible: false);

        ApplyAdpfThermalOverride(enable: false);

        if (savedCpuAffinity)
        {
            savedCpuAffinity = false;
            try
            {
                UIntPtr size = (UIntPtr)(CpuSetWords * sizeof(ulong));
                SchedSetAffinity(0, size, origAffinityMask);
            }
            catch { }
        }

        if (savedThreadPriority)
        {
            savedThreadPriority = false;
            try { Thread.CurrentThread.Priority = origThreadPriority; }
            catch { }
        }

        if (savedGcMode)
        {
            savedGcMode = false;
            gcPushed = false;
            try { GCSettings.LatencyMode = origGcMode; }
            catch { }
        }

        adpfIgnoreField = null;
        adpfBridgeField = null;
        headroomProp = null;
        pressureProp = null;
        reportDurationMethod = null;
        setGameStateMethod = null;
        AdpfBoostHintsSent = 0;
    }
}
