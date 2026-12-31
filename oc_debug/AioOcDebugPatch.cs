#nullable enable
using System;
using Dimensity8300AIO.Shared;
using Pocket.Patches;
using Terraria;

namespace Dimensity8300AIO.OcDebug;

/// <summary>
/// AIO OC DEBUG (EXPERIMENTAL) (d8300.aio.uo:oc_debug) — AIO by SunKing, UO by Kindest.
/// Opt-in performance push &amp; tester diagnostic module:
/// - Forces sustained unthrottled performance via Thermal Governor Override (Hub v3 + Launcher AdpfPatch),
///   ADPF PowerHAL boost hints, Big/Prime CPU core pinning, and SustainedLowLatency GC push.
/// - Emits zero-alloc live tester telemetry (Avg/1% Low/0.1% Low FPS, P95/P99 ms, Alloc MB/s, GC deltas,
///   Thermal Headroom, CPU affinity, and 10-card suite audit) directly to game-process.log.
/// - ZERO gameplay visual hooks, ZERO Main.DoDraw detours, 100% clean restore on Dispose().
/// </summary>
public sealed class AioOcDebugPatch : IPocketPatch
{
    private readonly AioCompanion companion = new();
    private readonly AioPatchHealth patchHealth = new();
    private readonly AioHubClient hubClient = new();
    private readonly AndroidPushEngine pushEngine = new();
    private readonly TesterProfilerEngine profiler = new();

    private OcDebugConfig cfg = new();
    private bool installed;
    private bool verifiedSuiteLogged;

    public void Install(PatchContext context)
    {
        cfg = OcDebugConfig.Load(context.Settings);
        patchHealth.Reset();
        companion.Detect(companionModeEnabled: true);

        AioHubSchema.SetCrossFlag(AioHubSchema.FlagOcDebugActive, true);
        pushEngine.BindAndApply(cfg, patchHealth);
        profiler.Reset();

        string bootTag = $"exp,{cfg.OcProfile},ignT={cfg.IgnoreThermalGovernor}";
        hubClient.Attach("oc_debug", bootTag, cfg.TargetFps, OnWorldTick, OnPreDraw, companion.LauncherFrameRateCap);
        installed = true;

        Console.WriteLine(
            $"[AIO:oc_debug] AIO OC DEBUG v3.1.0 (EXPERIMENTAL) ACTIVE — profile={cfg.OcProfile}, " +
            $"ignoreThermal={cfg.IgnoreThermalGovernor}, adpfBoost={cfg.AdpfAggressiveBoost}, " +
            $"gcPush={cfg.GcPushMode}, safety={cfg.SafetyThermalCutoff}, interval={cfg.TelemetryIntervalSec}s");
        if (cfg.LogHardwareAffinity)
            Console.WriteLine($"[AIO:oc_debug] HW: {pushEngine.BuildHardwareSummary()} | {companion.BuildSummary()}");
        Console.WriteLine($"[AIO:oc_debug] {patchHealth.BuildSummary()}");
    }

    private void OnPreDraw(uint drawFrame)
    {
        if (!installed || Main.gameMenu || Main.dedServ)
            return;
        profiler.SampleFrame();
    }

    private void OnWorldTick(int state, bool bossActive, ulong tick)
    {
        if (!installed || Main.dedServ)
            return;

        if (!verifiedSuiteLogged && cfg.StressVerifyHooks && !Main.gameMenu && tick >= 60UL)
        {
            verifiedSuiteLogged = true;
            Console.WriteLine(
                $"[AIO:oc_debug] SUITE AUDIT | hub={hubClient.ConnectedToHub}, subCore={AioHubSchema.IsSubCoreActive}, " +
                $"lec={AioHubSchema.IsLowEndCalamityActive}, lef={AioHubSchema.IsLowEndFargoActive}, " +
                $"lew={AioHubSchema.IsLowEndWotgActive}, " +
                $"ramOwner={AioHubSchema.ReadLowRamGuardOwner()}, mods=[{AioHubSchema.ReadAttachedModulesSnapshot()}]");
        }

        int targetFps = hubClient.LauncherFpsCap > 0 ? hubClient.LauncherFpsCap : cfg.TargetFps;
        pushEngine.Tick(tick, hubClient.SmoothedFrameMs, targetFps);

        if ((tick % 30UL) == 0UL && !Main.gameMenu)
        {
            var (hr, pr) = pushEngine.ReadLiveThermal();
            string? probe = profiler.TryEmitProbe(
                cfg.TelemetryIntervalSec,
                bossActive,
                state,
                cfg.LogAllocAndGc,
                hr,
                pr,
                pushEngine.AdpfBoostHintsSent);
            if (probe is not null)
                Console.WriteLine(probe);
        }
    }

    public void Dispose()
    {
        installed = false;
        AioHubSchema.SetCrossFlag(AioHubSchema.FlagOcDebugActive, false);

        hubClient.Dispose();
        pushEngine.RestoreAndReset();
        profiler.Reset();
        patchHealth.Reset();
        companion.Reset();
        verifiedSuiteLogged = false;
    }
}
