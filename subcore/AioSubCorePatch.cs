#nullable enable
using System;
using Dimensity8300AIO.Shared;
using Pocket.Patches;
using Terraria;

namespace Dimensity8300AIO.SubCore;

/// <summary>
/// AIO SUB-CORE (d8300.aio.uo:sub_core) — Optional Secondary Global Performance Pack.
/// Zero hard dependency on AIO CORE: plugs cleanly into AIO CORE's Hub v3 when present,
/// or operates seamlessly standalone if AIO CORE is disabled.
/// Houses:
/// - HalfResEffectRtOptimizer (75%/50% screen shader RT, prio -500, auto-yields to Launcher scaling &amp; UO)
/// - BossPreloadOptimizer (budgeted &lt;=1.2ms/tick async boss texture preloader, auto-off on low_end / LEC / LEF)
/// - VanillaClutterOptimizer (vanilla 1.4.4 ParticleRenderer RestInPool trim, HideDust whitelist, GoreCull, PR #34 FrameSkipAntiSpiral)
/// - TextAndUiPaceOptimizer (CombatText suppress, ChatManager plain-text bypass, 60Hz interface layer cache)
/// - EngineLookupAndEntityClutterOptimizer (O(1) NPC lookup cache, EmoteBubble idle skip, safe friendly weapon/minion fade)
/// </summary>
public sealed class AioSubCorePatch : IPocketPatch
{
    private readonly AioCompanion companion = new();
    private readonly AioPatchHealth patchHealth = new();
    private readonly AioHubClient hubClient = new();
    private readonly HalfResEffectRtOptimizer halfResRt = new();
    private readonly BossPreloadOptimizer bossPreload = new();
    private readonly VanillaClutterOptimizer clutter = new();
    private readonly TextAndUiPaceOptimizer textUi = new();
    private readonly EngineLookupAndEntityClutterOptimizer engineClutter = new();

    private SubCoreConfig cfg = new();
    private bool installed;
    private ulong lastLogTick;
    private int lastState = -1;

    public void Install(PatchContext context)
    {
        cfg = SubCoreConfig.Load(context.Settings);
        patchHealth.Reset();
        companion.Detect(cfg.CompanionMode);
        companion.UpdateViewportBounds(cfg.IsUltra, cfg.IsLowEnd ? 110f : 180f);

        AioHubSchema.SetCrossFlag(AioHubSchema.FlagSubCoreActive, true);

        halfResRt.Bind(cfg, companion, patchHealth);
        bossPreload.Bind(cfg, companion, patchHealth);
        clutter.Bind(cfg, companion, patchHealth);
        textUi.Bind(cfg, companion, patchHealth);
        engineClutter.Bind(cfg, companion, patchHealth);

        int totalHooks = halfResRt.HookCount + clutter.HookCount + textUi.HookCount + engineClutter.HookCount;
        AioHubSchema.WriteHubInt(AioHubSchema.IntSubCoreHooks, totalHooks);

        string tag = $"h={totalHooks},p={cfg.Preset}";
        hubClient.Attach("sub_core", tag, AioHubSchema.ResolveTargetFps(cfg.IsLowEnd ? 50 : 58), OnWorldTick, null, companion.LauncherFrameRateCap);
        installed = true;

        if (cfg.LogStatus)
        {
            Console.WriteLine(
                $"[AIO:sub_core] AIO SUB-CORE v3.1.0 ready (hub={hubClient.ConnectedToHub}, preset={cfg.Preset}{(cfg.PresetInheritedFromCore ? "[core]" : string.Empty)}, hooks={totalHooks}) | " +
                $"{halfResRt.BuildBootSummary()} | {bossPreload.BuildBootSummary()} | {clutter.BuildBootSummary()} | " +
                $"{textUi.BuildBootSummary()} | {engineClutter.BuildBootSummary()}");
            Console.WriteLine($"[AIO:sub_core] {patchHealth.BuildSummary()}");
        }
    }

    private void OnWorldTick(int state, bool bossActive, ulong tick)
    {
        if (!installed || Main.dedServ)
            return;

        if (Main.gameMenu)
        {
            textUi.InvalidateUiCache();
            engineClutter.InvalidateNpcCache();
            return;
        }

        if ((tick % 6UL) == 0UL || state != lastState)
        {
            companion.UpdateViewportBounds(cfg.IsUltra, cfg.IsLowEnd ? 110f : 180f);
            halfResRt.SyncState(state, bossActive);
            clutter.SyncState(state, bossActive);
            lastState = state;
        }

        // Invalidate O(1) NPC lookup cache every simulation tick (matches UO PreUpdateEntities)
        engineClutter.InvalidateNpcCache();

        if ((tick % 30UL) == 0UL)
            halfResRt.TickMaintenance();

        bossPreload.Tick(bossActive, tick);
        clutter.Tick(state, bossActive, tick);

        if (cfg.LogStatus && (tick - lastLogTick >= 1800UL) && (bossActive || state >= AioThermalGovernor.StateWarm))
        {
            lastLogTick = tick;
            Console.WriteLine(
                $"[AIO:sub_core] state={state} boss={bossActive} | halfRt={halfResRt.ScaledFramesRendered}(flt={halfResRt.IsFaulted}), preload={bossPreload.PreloadedTexturesCount}, jitWarm={bossPreload.JitMethodsWarmed}, " +
                $"vPrtTrim={clutter.VanillaParticlesTrimmed}, hideDust={clutter.HideDustBlocked}, goreCull={clutter.GoreCulled}, " +
                $"ctSkip={textUi.CombatTextSuppressed}, plainTxt={textUi.PlainTextFastHits}, uiSkip={textUi.UiLayerRebuildsSkipped}, " +
                $"npcHit={engineClutter.NpcCacheHits}, projFade={engineClutter.FriendlyProjFaded}");
        }
    }

    public void Dispose()
    {
        installed = false;
        AioHubSchema.SetCrossFlag(AioHubSchema.FlagSubCoreActive, false);
        AioHubSchema.WriteHubInt(AioHubSchema.IntSubCoreHooks, 0);

        hubClient.Dispose();
        halfResRt.Reset();
        bossPreload.Reset();
        clutter.Reset();
        textUi.Reset();
        engineClutter.Reset();
        patchHealth.Reset();
        companion.Reset();

        lastLogTick = 0;
        lastState = -1;
    }
}
