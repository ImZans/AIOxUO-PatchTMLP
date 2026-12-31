#nullable enable
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.UI;
using Terraria.UI.Chat;

namespace Dimensity8300AIO.SubCore;

/// <summary>
/// Port of UltraOptimizer v5.1.1.1 TextOptimizerSystem + InterfacePaceSystem (zero compile-time MonoMod):
/// - Opt-in CombatText.NewText suppressor (returns safe inactive scratch slot Length - 1).
/// - Fast plain-text bypass for ChatManager.ParseMessage (yields cleanly to MPS / PerformanceFixes / UO).
/// - 60 Hz _gameInterfaceLayers list caching on Main.SetupDrawInterfaceLayers (yields cleanly to
///   MobilePerfSuite InterfaceListPerTick, PerformanceFixes, HighFPSSupport, and UO).
/// </summary>
internal sealed class TextAndUiPaceOptimizer
{
    private delegate int CombatTextOrig(Rectangle location, Color color, string text, bool dramatic, bool dot);
    private delegate int CombatTextHook(CombatTextOrig orig, Rectangle location, Color color, string text, bool dramatic, bool dot);
    private delegate List<TextSnippet> ParseMessageOrig(string text, Color baseColor);
    private delegate List<TextSnippet> ParseMessageHook(ParseMessageOrig orig, string text, Color baseColor);
    private delegate void SetupLayersOrig(Main self);
    private delegate void SetupLayersHook(SetupLayersOrig orig, Main self);

    private static TextAndUiPaceOptimizer? activeInstance;

    private readonly List<IDisposable> hooks = new();
    private bool yieldedToUO;
    private bool hideCombatText;
    private bool fastPlainText;
    private bool interfacePace;

    private Func<Main, List<GameInterfaceLayer>?>? getInterfaceLayers;
    private uint lastLayerTick = uint.MaxValue;

    internal int HookCount => hooks.Count;
    internal int CombatTextSuppressed { get; private set; }
    internal int PlainTextFastHits { get; private set; }
    internal int UiLayerRebuildsSkipped { get; private set; }

    internal void Bind(SubCoreConfig cfg, AioCompanion companion, AioPatchHealth health)
    {
        Reset();
        activeInstance = this;
        yieldedToUO = companion.YieldOverlappingToUO;
        hideCombatText = cfg.HideCombatText;
        fastPlainText = cfg.FastPlainText;
        interfacePace = cfg.InterfaceLayerPace;

        if (yieldedToUO)
        {
            health.RecordYielded("TextAndUiPace", "UO");
            return;
        }

        // 1. CombatText.NewText suppressor (opt-in, never conflicts with MPS)
        if (!hideCombatText)
        {
            health.RecordAutoDisabled("CombatText", "cfg=off");
        }
        else
        {
            TryAttachCombatTextHook(health);
        }

        // 2. Fast plain-text ChatManager.ParseMessage (yields to MPS/PerfFixes)
        if (!fastPlainText)
        {
            health.RecordAutoDisabled("PlainTextParse", "cfg=off");
        }
        else if (companion.YieldPlainTextToCompanion)
        {
            health.RecordYielded("PlainTextParse", companion.HasPerformanceFixes ? "PerfFixes" : "MPS");
        }
        else
        {
            TryAttachParseMessageHook(health);
        }

        // 3. 60 Hz _gameInterfaceLayers cache (yields to MPS InterfaceListPerTick / PerfFixes / HighFPSSupport)
        if (!interfacePace)
        {
            health.RecordAutoDisabled("UiLayerPace", "cfg=off");
        }
        else if (companion.YieldUiLayerPaceToCompanion)
        {
            string reason = companion.HasHighFpsSupport ? "HighFPSSupport" : (companion.HasPerformanceFixes ? "PerfFixes" : "MPS");
            health.RecordYielded("UiLayerPace", reason);
        }
        else
        {
            TryAttachInterfacePaceHook(health);
        }
    }

    internal void InvalidateUiCache()
    {
        lastLayerTick = uint.MaxValue;
    }

    private void TryAttachCombatTextHook(AioPatchHealth health)
    {
        try
        {
            MethodInfo? newText = typeof(CombatText).GetMethod(
                "NewText",
                BindingFlags.Static | BindingFlags.Public,
                null,
                new[] { typeof(Rectangle), typeof(Color), typeof(string), typeof(bool), typeof(bool) },
                null);
            if (newText is null || newText.ReturnType != typeof(int))
            {
                health.RecordAutoDisabled("CombatText", "method_missing");
                return;
            }

            hooks.Add(RuntimeHookHelper.Create(newText, (CombatTextHook)OnCombatTextNewText));
            health.RecordActive("CombatText", 1);
        }
        catch (Exception ex)
        {
            health.RecordAutoDisabled("CombatText", $"err:{ex.GetType().Name}");
        }
    }

    private void TryAttachParseMessageHook(AioPatchHealth health)
    {
        try
        {
            MethodInfo? parseMsg = typeof(ChatManager).GetMethod(
                "ParseMessage",
                BindingFlags.Static | BindingFlags.Public,
                null,
                new[] { typeof(string), typeof(Color) },
                null);
            if (parseMsg is null)
            {
                health.RecordAutoDisabled("PlainTextParse", "method_missing");
                return;
            }

            hooks.Add(RuntimeHookHelper.Create(parseMsg, (ParseMessageHook)OnParseMessage));
            health.RecordActive("PlainTextParse", 1);
        }
        catch (Exception ex)
        {
            health.RecordAutoDisabled("PlainTextParse", $"err:{ex.GetType().Name}");
        }
    }

    private void TryAttachInterfacePaceHook(AioPatchHealth health)
    {
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            FieldInfo? layersField = typeof(Main).GetField("_gameInterfaceLayers", flags);
            MethodInfo? setupMethod = typeof(Main).GetMethod("SetupDrawInterfaceLayers", flags, null, Type.EmptyTypes, null);
            if (layersField is null || setupMethod is null)
            {
                health.RecordAutoDisabled("UiLayerPace", "members_missing");
                return;
            }

            ParameterExpression mainParam = Expression.Parameter(typeof(Main), "m");
            getInterfaceLayers = Expression.Lambda<Func<Main, List<GameInterfaceLayer>?>>(
                Expression.Field(mainParam, layersField), mainParam).Compile(preferInterpretation: true);

            hooks.Add(RuntimeHookHelper.Create(setupMethod, (SetupLayersHook)OnSetupDrawInterfaceLayers));
            health.RecordActive("UiLayerPace", 1);
        }
        catch (Exception ex)
        {
            health.RecordAutoDisabled("UiLayerPace", $"err:{ex.GetType().Name}");
        }
    }

    private static int OnCombatTextNewText(
        CombatTextOrig orig,
        Rectangle location,
        Color color,
        string text,
        bool dramatic,
        bool dot)
    {
        TextAndUiPaceOptimizer? self = activeInstance;
        if (self is not null && self.hideCombatText && !Main.gameMenu)
        {
            self.CombatTextSuppressed++;
            CombatText[]? texts = Main.combatText;
            if (texts is not null && texts.Length > 0)
            {
                int safeIdx = texts.Length - 1;
                CombatText? slot = texts[safeIdx];
                if (slot is null)
                {
                    slot = new CombatText();
                    texts[safeIdx] = slot;
                }
                slot.active = false;
                slot.lifeTime = 0;
                return safeIdx;
            }
            return 0;
        }

        return orig(location, color, text, dramatic, dot);
    }

    private static List<TextSnippet> OnParseMessage(ParseMessageOrig orig, string text, Color baseColor)
    {
        TextAndUiPaceOptimizer? self = activeInstance;
        if (self is null || !self.fastPlainText)
            return orig(text, baseColor);

        if (string.IsNullOrEmpty(text))
            return new List<TextSnippet>(0);

        if (text.IndexOf('[') < 0 && text.IndexOf('\r') < 0)
        {
            self.PlainTextFastHits++;
            var list = new List<TextSnippet>(1) { new TextSnippet(text, baseColor) };
            return list;
        }

        return orig(text, baseColor);
    }

    private static void OnSetupDrawInterfaceLayers(SetupLayersOrig orig, Main selfMain)
    {
        TextAndUiPaceOptimizer? self = activeInstance;
        if (self is null || !self.interfacePace || Main.gameMenu || Main.gamePaused || self.getInterfaceLayers is null)
        {
            if (self is not null)
                self.lastLayerTick = uint.MaxValue;
            orig(selfMain);
            return;
        }

        uint tick = Main.GameUpdateCount;
        if (tick == self.lastLayerTick)
        {
            List<GameInterfaceLayer>? cached = self.getInterfaceLayers(selfMain);
            if (cached is not null && cached.Count > 0)
            {
                self.UiLayerRebuildsSkipped++;
                return;
            }
        }

        self.lastLayerTick = tick;
        orig(selfMain);
    }

    internal string BuildBootSummary()
    {
        if (yieldedToUO)
            return "textUi=yielded(UO)";
        return $"textUi(h={HookCount}, hideCT={hideCombatText}, plain={fastPlainText}, uiPace={interfacePace})";
    }

    internal void Reset()
    {
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        for (int i = 0; i < hooks.Count; i++)
        {
            try { hooks[i].Dispose(); }
            catch { }
        }
        hooks.Clear();

        getInterfaceLayers = null;
        lastLayerTick = uint.MaxValue;
        yieldedToUO = false;
        CombatTextSuppressed = 0;
        PlainTextFastHits = 0;
        UiLayerRebuildsSkipped = 0;
    }
}
