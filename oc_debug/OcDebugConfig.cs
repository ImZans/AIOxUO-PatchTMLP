#nullable enable
using System;
using System.Text.Json;
using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.OcDebug;

/// <summary>
/// Configuration for AIO OC DEBUG (EXPERIMENTAL) (d8300.aio.uo:oc_debug).
/// Tester-oriented non-root Android performance push, thermal-governor override, Big/Prime CPU
/// core pinning, sustained GC push, and zero-alloc live frame/allocation telemetry profiler.
/// </summary>
internal sealed class OcDebugConfig
{
    internal string OcProfile { get; private set; } = "aggressive_push"; // balanced_diag, aggressive_push, max_unthrottled
    internal bool IgnoreThermalGovernor { get; private set; } = true;
    internal bool AdpfAggressiveBoost { get; private set; } = true;
    internal bool PinBigPrimeCores { get; private set; } = true;
    internal string GcPushMode { get; private set; } = "sustained_low_latency"; // off, sustained_low_latency, benchmark_suppress_trim
    internal string SafetyThermalCutoff { get; private set; } = "warn_only"; // off, warn_only, auto_release_99
    internal int TelemetryIntervalSec { get; private set; } = 10;
    internal bool LogAllocAndGc { get; private set; } = true;
    internal bool LogHardwareAffinity { get; private set; } = true;
    internal bool StressVerifyHooks { get; private set; } = true;
    internal int TargetFps { get; private set; } = 60;

    internal bool IsBalancedDiag => OcProfile == "balanced_diag";
    internal bool IsMaxUnthrottled => OcProfile == "max_unthrottled";

    internal double AdpfBoostFactor => OcProfile switch
    {
        "max_unthrottled" => 1.24,
        "aggressive_push" => 1.14,
        _ => 1.0,
    };

    internal static OcDebugConfig Load(JsonElement settings)
    {
        var cfg = new OcDebugConfig();
        cfg.TargetFps = AioHubSchema.ResolveTargetFps(60);

        if (settings.ValueKind != JsonValueKind.Object)
            return cfg;

        cfg.OcProfile = AioSettings.ReadChoice(settings, "ocProfile", "aggressive_push", "balanced_diag", "aggressive_push", "max_unthrottled");
        bool diagOnly = cfg.IsBalancedDiag;

        cfg.IgnoreThermalGovernor = AioSettings.ReadBool(settings, "ignoreThermalGovernor", !diagOnly);
        cfg.AdpfAggressiveBoost = AioSettings.ReadBool(settings, "adpfAggressiveBoost", !diagOnly);
        cfg.PinBigPrimeCores = AioSettings.ReadBool(settings, "pinBigPrimeCores", !diagOnly);
        cfg.GcPushMode = AioSettings.ReadChoice(settings, "gcPushMode", diagOnly ? "off" : "sustained_low_latency", "off", "sustained_low_latency", "benchmark_suppress_trim");
        cfg.SafetyThermalCutoff = AioSettings.ReadChoice(settings, "safetyThermalCutoff", "warn_only", "off", "warn_only", "auto_release_99");
        cfg.TelemetryIntervalSec = AioSettings.ReadInt(settings, "telemetryIntervalSec", 10, 5, 30);
        cfg.LogAllocAndGc = AioSettings.ReadBool(settings, "logAllocAndGc", true);
        cfg.LogHardwareAffinity = AioSettings.ReadBool(settings, "logHardwareAffinity", true);
        cfg.StressVerifyHooks = AioSettings.ReadBool(settings, "stressVerifyHooks", true);

        return cfg;
    }
}
