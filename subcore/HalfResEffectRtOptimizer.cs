#nullable enable
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.Graphics.Capture;
using Terraria.Graphics.Effects;
using Terraria.Graphics.Shaders;

namespace Dimensity8300AIO.SubCore;

/// <summary>
/// Port of UltraOptimizer v5.1.0.4 Scoped Scaled Full-Screen Effect Shader Optimizer (zero compile-time MonoMod):
/// - Installs an INNERMOST (priority -500) hook on FilterManager.EndCapture via RuntimeHookHelper.CreateWithPriority.
/// - Automatically yields (0 hooks) when UltraOptimizer is loaded OR when tML Pocket Launcher v0.2.2+ is already
///   scaling rendering (TML_RENDER_RESOLUTION_PERCENT &lt; 100, TML_DECOUPLED_WORLD_SCALE=1, or TML_DYNAMIC_RES_SCALE=1).
/// - Verifies at least one visible active filter exists and bails out to native resolution if any visible filter
///   uses a custom modded ScreenShaderData subclass (zero left-edge / clipping artifacts on Calamity/Luminance shaders).
/// - Temporarily detaches FilterManager.OnPostDraw during the scaled pass and invokes it AFTER upscaling back to
///   finalTexture so mod post-draw overlays remain 100% crisp at native resolution.
/// - Clears gd.Textures[0] after every SpriteBatch pass for Mali/GLES3/ANGLE FBO feedback safety.
/// - Disposes scratch RenderTarget2D instances after 300 ticks (5s) idle, on menu open, and on Reset().
/// </summary>
internal sealed class HalfResEffectRtOptimizer
{
    private delegate void OrigEndCapture(
        FilterManager self,
        RenderTarget2D finalTexture,
        RenderTarget2D screenTarget1,
        RenderTarget2D screenTarget2,
        Color clearColor);

    private delegate void HookEndCapture(
        OrigEndCapture orig,
        FilterManager self,
        RenderTarget2D finalTexture,
        RenderTarget2D screenTarget1,
        RenderTarget2D screenTarget2,
        Color clearColor);

    private const int ScaleOff = 0;
    private const int ScaleThreeQuarter = 1;
    private const int ScaleHalf = 2;
    private const uint IdleReleaseTicks = 300u;

    private static HalfResEffectRtOptimizer? activeInstance;

    private IDisposable? endCaptureHook;
    private Func<FilterManager, LinkedList<Filter>?>? getActiveFilters;
    private Func<FilterManager, EffectPriority>? getPriorityThreshold;
    private Func<FilterManager, Action?>? getOnPostDraw;
    private Action<FilterManager, Action?>? setOnPostDraw;

    private RenderTarget2D? halfRt1;
    private RenderTarget2D? halfRt2;
    private RenderTarget2D? halfOut;
    private int halfW;
    private int halfH;
    private uint lastUsedTick;
    private bool inHalfResPass;
    private bool faulted;
    private AioPatchHealth? healthRef;

    private volatile bool active;
    private bool yieldedToCompanion;
    private string yieldReason = string.Empty;
    private bool usedPriorityNeg500;
    private string mode = "auto";
    private bool isLowEnd;
    private bool isUltra;
    private bool isPerformance;
    private int liveThermalState = AioThermalGovernor.StateCool;
    private bool liveBossActive;

    internal bool HookAttached => endCaptureHook is not null;
    internal bool YieldedToCompanion => yieldedToCompanion;
    internal string YieldReason => yieldReason;
    internal bool UsedPriorityNeg500 => usedPriorityNeg500;
    internal bool IsFaulted => faulted;
    internal int HookCount => endCaptureHook is not null ? 1 : 0;
    internal uint ScaledFramesRendered { get; private set; }

    internal void Bind(SubCoreConfig cfg, AioCompanion companion, AioPatchHealth health)
    {
        mode = cfg.EffectResolution;
        isLowEnd = cfg.IsLowEnd;
        isUltra = cfg.IsUltra;
        isPerformance = cfg.IsPerformance;
        activeInstance = this;
        healthRef = health;
        faulted = false;
        yieldedToCompanion = false;
        yieldReason = string.Empty;

        if (mode == "off")
        {
            active = false;
            health.RecordAutoDisabled("HalfResRT", "cfg=off");
            return;
        }

        if (companion.YieldOverlappingToUO)
        {
            yieldedToCompanion = true;
            yieldReason = "UO";
            active = false;
            health.RecordYielded("HalfResRT", "UO");
            return;
        }

        if (companion.YieldHalfResEffectRtToCompanion)
        {
            yieldedToCompanion = true;
            yieldReason = $"LauncherRes({companion.LauncherRenderResolutionPercent}%)";
            active = false;
            health.RecordYielded("HalfResRT", yieldReason);
            return;
        }

        TryAttachEndCaptureHook(health);
    }

    private void TryAttachEndCaptureHook(AioPatchHealth health)
    {
        if (Main.dedServ)
            return;

        try
        {
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            Type fmType = typeof(FilterManager);
            MethodInfo? endCapture = fmType.GetMethod(
                "EndCapture",
                iFlags,
                null,
                new[] { typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(Color) },
                null);
            if (endCapture is null || endCapture.ReturnType != typeof(void))
            {
                health.RecordAutoDisabled("HalfResRT", "EndCapture missing");
                return;
            }

            FieldInfo? activeFiltersField = fmType.GetField("_activeFilters", iFlags);
            if (activeFiltersField is not null && activeFiltersField.FieldType == typeof(LinkedList<Filter>))
            {
                getActiveFilters = CompileFieldGetter<FilterManager, LinkedList<Filter>?>(activeFiltersField);
            }

            FieldInfo? thresholdField = fmType.GetField("_priorityThreshold", iFlags);
            if (thresholdField is not null && thresholdField.FieldType == typeof(EffectPriority))
            {
                getPriorityThreshold = CompileFieldGetter<FilterManager, EffectPriority>(thresholdField);
            }

            FieldInfo? postDrawField = fmType.GetField("OnPostDraw", iFlags);
            if (postDrawField is not null && postDrawField.FieldType == typeof(Action))
            {
                getOnPostDraw = CompileFieldGetter<FilterManager, Action?>(postDrawField);
                setOnPostDraw = CompileFieldSetter<FilterManager, Action?>(postDrawField);
            }

            endCaptureHook = RuntimeHookHelper.CreateWithPriority(
                endCapture,
                (HookEndCapture)OnFilterManagerEndCapture,
                "AIO.HalfResEffects",
                -500,
                out bool usedPrio);
            usedPriorityNeg500 = usedPrio;
            active = true;
            health.RecordActive("HalfResRT", 1, $"mode={mode},prio-500={usedPrio}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AIO:core] HalfResEffectRt hook skipped: {ex.Message}");
            endCaptureHook = null;
            active = false;
            health.RecordAutoDisabled("HalfResRT", ex.Message);
        }
    }

    internal void SyncState(int thermalState, bool bossActive)
    {
        liveThermalState = thermalState;
        liveBossActive = bossActive;
    }

    internal void TickMaintenance()
    {
        if (halfRt1 is null)
            return;

        if (!active || Main.gameMenu || GetEffectiveScaleMode() == ScaleOff ||
            unchecked(Main.GameUpdateCount - lastUsedTick) > IdleReleaseTicks)
        {
            DisposeHalfTargets();
        }
    }

    internal string BuildBootSummary()
    {
        if (yieldedToCompanion)
            return $"halfResRT=yielded({yieldReason})";
        if (mode == "off")
            return "halfResRT=off";
        return $"halfResRT={HookAttached}(mode={mode}, prio-500={usedPriorityNeg500})";
    }

    private int GetEffectiveScaleMode()
    {
        if (!active || Main.gameMenu)
            return ScaleOff;

        switch (mode)
        {
            case "off":
                return ScaleOff;
            case "75":
                return ScaleThreeQuarter;
            case "50":
                return ScaleHalf;
        }

        // auto mode
        if (isLowEnd)
            return liveThermalState == AioThermalGovernor.StateHot ? ScaleHalf : ScaleThreeQuarter;
        if (isUltra)
            return liveThermalState == AioThermalGovernor.StateHot ? ScaleHalf : ScaleThreeQuarter;
        if (isPerformance)
            return (liveBossActive || liveThermalState >= AioThermalGovernor.StateWarm) ? ScaleThreeQuarter : ScaleOff;

        // balanced: only downscale safe vanilla filters under HOT stress
        return liveThermalState == AioThermalGovernor.StateHot ? ScaleThreeQuarter : ScaleOff;
    }

    private bool HasVisibleSafeActiveFilter(FilterManager self)
    {
        if (!self.HasActiveFilter() || getActiveFilters is null)
            return false;

        LinkedList<Filter>? list = getActiveFilters(self);
        if (list is null || list.Count == 0)
            return false;

        EffectPriority threshold = getPriorityThreshold is not null ? getPriorityThreshold(self) : EffectPriority.VeryLow;
        bool anyVisible = false;
        for (LinkedListNode<Filter>? node = list.First; node is not null; node = node.Next)
        {
            Filter? f = node.Value;
            if (f is null || f.Priority < threshold || !f.IsVisible())
                continue;

            // Bail out to native resolution if any active filter uses a custom modded ScreenShaderData subclass
            // (Calamity / Infernum / Luminance boss filters relying on exact full-res uScreenResolution).
            ScreenShaderData? shader = f.GetShader();
            if (shader is null || shader.GetType() != typeof(ScreenShaderData))
                return false;

            anyVisible = true;
        }

        return anyVisible;
    }

    private static void OnFilterManagerEndCapture(
        OrigEndCapture orig,
        FilterManager self,
        RenderTarget2D finalTexture,
        RenderTarget2D screenTarget1,
        RenderTarget2D screenTarget2,
        Color clearColor)
    {
        HalfResEffectRtOptimizer? opt = activeInstance;
        if (opt is null ||
            opt.faulted ||
            opt.inHalfResPass ||
            !opt.active ||
            Main.dedServ ||
            Main.gameMenu ||
            self is null ||
            screenTarget1 is null ||
            screenTarget1.IsDisposed ||
            screenTarget1.IsContentLost ||
            !ReferenceEquals(screenTarget1, Main.screenTarget))
        {
            orig(self!, finalTexture, screenTarget1!, screenTarget2, clearColor);
            return;
        }

        int scaleMode = opt.GetEffectiveScaleMode();
        if (scaleMode == ScaleOff)
        {
            orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
            return;
        }

        CaptureManager? cap = CaptureManager.Instance;
        Player? lp = Main.LocalPlayer;
        if ((cap is not null && cap.IsCapturing) ||
            (lp is not null && lp.gravDir == -1f) ||
            !opt.HasVisibleSafeActiveFilter(self))
        {
            orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
            return;
        }

        int srcW = screenTarget1.Width;
        int srcH = screenTarget1.Height;
        if (srcW < 320 || srcH < 180)
        {
            orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
            return;
        }

        GraphicsDevice? gd = Main.instance?.GraphicsDevice;
        SpriteBatch? sb = Main.spriteBatch;
        if (gd is null || gd.IsDisposed || gd.GraphicsDeviceStatus != GraphicsDeviceStatus.Normal || sb is null)
        {
            orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
            return;
        }

        int targetW = scaleMode == ScaleThreeQuarter
            ? Math.Max(64, (srcW * 3) / 4)
            : Math.Max(64, srcW / 2);
        int targetH = scaleMode == ScaleThreeQuarter
            ? Math.Max(64, (srcH * 3) / 4)
            : Math.Max(64, srcH / 2);

        if (!opt.EnsureHalfTargets(gd, targetW, targetH))
        {
            orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
            return;
        }

        opt.inHalfResPass = true;
        opt.lastUsedTick = Main.GameUpdateCount;

        Action? savedPostDraw = null;
        bool detachedPostDraw = false;
        bool succeeded = false;
        bool sbActive = false;
        bool origCalled = false;
        bool origReturned = false;
        bool fallbackToOrig = false;
        try
        {
            if (opt.getOnPostDraw is not null && opt.setOnPostDraw is not null)
            {
                savedPostDraw = opt.getOnPostDraw(self);
                if (savedPostDraw is not null)
                {
                    opt.setOnPostDraw(self, null);
                    detachedPostDraw = true;
                }
            }

            // 1. Bilinear downsample Main.screenTarget -> halfRt1
            gd.SetRenderTarget(opt.halfRt1);
            gd.Clear(Color.Transparent);
            sb.Begin(
                SpriteSortMode.Immediate,
                BlendState.Opaque,
                SamplerState.LinearClamp,
                DepthStencilState.None,
                RasterizerState.CullNone);
            sbActive = true;
            sb.Draw(screenTarget1, new Rectangle(0, 0, opt.halfW, opt.halfH), Color.White);
            sb.End();
            sbActive = false;
            gd.Textures[0] = null;

            // 2. Execute FilterManager shader chain at reduced resolution into halfOut
            origCalled = true;
            orig(self, opt.halfOut!, opt.halfRt1!, opt.halfRt2!, clearColor);
            origReturned = true;

            // 3. Smoothly bilinear-upscale halfOut -> finalTexture (backbuffer or target) before UI & OnPostDraw
            gd.SetRenderTarget(finalTexture);
            int outW = finalTexture is not null ? finalTexture.Width : gd.PresentationParameters.BackBufferWidth;
            int outH = finalTexture is not null ? finalTexture.Height : gd.PresentationParameters.BackBufferHeight;
            if (outW <= 0) outW = srcW;
            if (outH <= 0) outH = srcH;

            gd.Clear(clearColor);
            sb.Begin(
                SpriteSortMode.Immediate,
                BlendState.Opaque,
                SamplerState.LinearClamp,
                DepthStencilState.None,
                RasterizerState.CullNone);
            sbActive = true;
            sb.Draw(opt.halfOut!, new Rectangle(0, 0, outW, outH), Color.White);
            sb.End();
            sbActive = false;
            // Mali / GLES3 / ANGLE FBO feedback safety: unbind halfOut from sampler 0
            gd.Textures[0] = null;

            unchecked { opt.ScaledFramesRendered++; }
            succeeded = true;
        }
        catch (Exception ex)
        {
            if (sbActive)
            {
                try { sb.End(); } catch { }
                sbActive = false;
            }
            try { gd.Textures[0] = null; } catch { }
            try { gd.SetRenderTarget(finalTexture); } catch { }

            // UO v5.1.1.3 safety: never swallow exceptions thrown inside orig, and never double-invoke orig after it ran.
            if (origCalled && !origReturned)
                throw;

            opt.faulted = true;
            opt.healthRef?.RecordAutoDisabled("HalfResRT", $"tripped:{ex.GetType().Name}");
            Console.WriteLine($"[AIO:sub_core] HalfResEffectRt circuit-breaker tripped (reverted to native res): {ex.Message}");
            opt.DisposeHalfTargets();
            fallbackToOrig = !origCalled;
        }
        finally
        {
            if (detachedPostDraw && opt.setOnPostDraw is not null)
            {
                try { opt.setOnPostDraw(self, savedPostDraw); } catch { }
            }
            opt.inHalfResPass = false;
        }

        if (fallbackToOrig)
        {
            orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
            return;
        }

        if (succeeded && savedPostDraw is not null)
            savedPostDraw();
    }

    private bool EnsureHalfTargets(GraphicsDevice gd, int w, int h)
    {
        if (halfRt1 is not null && !halfRt1.IsDisposed && !halfRt1.IsContentLost &&
            halfRt2 is not null && !halfRt2.IsDisposed && !halfRt2.IsContentLost &&
            halfOut is not null && !halfOut.IsDisposed && !halfOut.IsContentLost &&
            halfW == w && halfH == h)
        {
            return true;
        }

        DisposeHalfTargets();
        try
        {
            halfRt1 = new RenderTarget2D(gd, w, h, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.DiscardContents);
            halfRt2 = new RenderTarget2D(gd, w, h, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.DiscardContents);
            halfOut = new RenderTarget2D(gd, w, h, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.DiscardContents);
            halfW = w;
            halfH = h;
            return true;
        }
        catch
        {
            DisposeHalfTargets();
            return false;
        }
    }

    private void DisposeHalfTargets()
    {
        RenderTarget2D? r1 = halfRt1;
        RenderTarget2D? r2 = halfRt2;
        RenderTarget2D? ro = halfOut;
        halfRt1 = null;
        halfRt2 = null;
        halfOut = null;
        halfW = 0;
        halfH = 0;

        if (r1 is null && r2 is null && ro is null)
            return;

        if (Program.IsMainThread)
        {
            try { r1?.Dispose(); } catch { }
            try { r2?.Dispose(); } catch { }
            try { ro?.Dispose(); } catch { }
        }
        else if (!Main.dedServ)
        {
            try
            {
                Main.QueueMainThreadAction(() =>
                {
                    try { r1?.Dispose(); } catch { }
                    try { r2?.Dispose(); } catch { }
                    try { ro?.Dispose(); } catch { }
                });
            }
            catch { }
        }
    }

    private static Func<TTarget, TVal> CompileFieldGetter<TTarget, TVal>(FieldInfo field)
    {
        try
        {
            ParameterExpression pSelf = Expression.Parameter(typeof(TTarget), "self");
            Expression body = Expression.Field(pSelf, field);
            if (body.Type != typeof(TVal))
                body = Expression.Convert(body, typeof(TVal));
            return Expression.Lambda<Func<TTarget, TVal>>(body, pSelf).Compile(preferInterpretation: true);
        }
        catch
        {
            return target => (TVal)field.GetValue(target)!;
        }
    }

    private static Action<TTarget, TVal> CompileFieldSetter<TTarget, TVal>(FieldInfo field)
    {
        try
        {
            ParameterExpression pSelf = Expression.Parameter(typeof(TTarget), "self");
            ParameterExpression pVal = Expression.Parameter(typeof(TVal), "val");
            Expression valExpr = pVal.Type == field.FieldType ? (Expression)pVal : Expression.Convert(pVal, field.FieldType);
            return Expression.Lambda<Action<TTarget, TVal>>(
                Expression.Assign(Expression.Field(pSelf, field), valExpr), pSelf, pVal).Compile(preferInterpretation: true);
        }
        catch
        {
            return (target, val) => field.SetValue(target, val);
        }
    }

    internal void Reset()
    {
        active = false;
        inHalfResPass = false;
        faulted = false;
        healthRef = null;
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        if (endCaptureHook is not null)
        {
            try { endCaptureHook.Dispose(); } catch { }
            endCaptureHook = null;
        }

        getActiveFilters = null;
        getPriorityThreshold = null;
        getOnPostDraw = null;
        setOnPostDraw = null;
        DisposeHalfTargets();
        lastUsedTick = 0u;
        ScaledFramesRendered = 0u;
        usedPriorityNeg500 = false;
        yieldedToCompanion = false;
        yieldReason = string.Empty;
    }
}
