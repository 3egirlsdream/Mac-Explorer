using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Threading;
using AwAUI;
using AwAUI.MacOS;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Styles;
using SkiaSharp;

namespace MacExplorer.AwAUI.Platform.MacOS;

/// <summary>
/// Hosts AwContextMenuView (and its cascading submenu) inside borderless, transparent,
/// non-activating native macOS child windows backed by behind-window <c>NSVisualEffectView</c>.
/// Clamped strictly to <c>NSScreen.visibleFrame</c> so menus extend freely outside the main window.
/// </summary>
public sealed class MacNativeContextMenuHost : IDisposable
{
    public const float ShadowMargin = 0f;
    public const float CardClickOffset = 12f;
    private const float ScreenEdgeMargin = 8f;
    private const float MenuCornerRadius = 10f;
    internal static readonly SKColor LightNativePreviewFallback = new(243, 244, 246, 255);
    internal static readonly SKColor DarkNativePreviewFallback = new(38, 41, 48, 255);
    internal static readonly SKColor ThemedLightNativePreviewToken = new(255, 255, 255, 87); // rgba(255,255,255,0.34)
    internal static readonly SKColor ThemedDarkNativePreviewToken = new(34, 37, 44, 97); // rgba(34,37,44,0.38)

    private sealed class SubmenuState
    {
        public required global::AwAUI.UI.Window Window { get; init; }
        public required AwContextMenuView View { get; init; }
        public string? ParentItemLabel { get; set; }
        public float ScreenX { get; set; }
        public float ScreenY { get; set; }
        public float ContentW { get; set; }
        public float ContentH { get; set; }
        public bool IsOpen { get; set; }
    }

    private global::AwAUI.UI.Window? _menuWindow;
    private AwContextMenuView? _menuView;
    private readonly List<SubmenuState> _submenus = [];
    private MacWindow? _parentWindow;
    private Action? _onDismiss;
    private Action<global::AwAUI.Point>? _onRightClickElsewhere;
    private DispatcherTimer? _pollTimer;
    // Root the reverse P/Invoke delegate until AppKit has removed both monitors.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DismissInput();
    private DismissInput? _dismissInput;
    private IntPtr _input;
    private const string NativeLibraryName = "libMacExplorerNativeDrag.dylib";
    [DllImport(NativeLibraryName)] private static extern IntPtr me_menu_input_begin(IntPtr root, DismissInput dismiss);
    [DllImport(NativeLibraryName)] private static extern void me_menu_input_end(IntPtr scope);

    private void EndInput()
    {
        var scope = _input;
        _input = IntPtr.Zero;
        if (scope != IntPtr.Zero) me_menu_input_end(scope);
        GC.KeepAlive(_dismissInput);
        _dismissInput = null;
    }

    private bool _isOpen;
    private bool _previewOcclusionRequired;
    private bool _mouseWasDown;
    private bool _disposed;
    private bool _sawAppActive;
    private int _initialFrontmostPid;
    private long _openedAtTickMs;
    private float _menuScreenX;
    private float _menuScreenY;
    private float _menuContentW;
    private float _menuContentH;
    private global::AwAUI.Rect _activeScreenBounds;
    private SKBitmap? _parentSnapshot;
    private global::AwAUI.Rect _parentScreenRect;

    public bool IsOpen => _isOpen;
    public bool RequiresPreviewOcclusion => _previewOcclusionRequired;
    public global::AwAUI.Rect LastMenuScreenRect =>
        new(_menuScreenX, _menuScreenY, _menuContentW, _menuContentH);

    internal bool TryOpenSubmenuByLabel(string label)
    {
        if (!_isOpen || _menuView == null || string.IsNullOrWhiteSpace(label)) return false;
        var items = _menuView.Items;
        var quickCount = 0;
        var standard = new List<ContextMenuEntry>();
        for (var i = 0; i < items.Count; i++)
        {
            var e = items[i];
            if (e.IsQuickAction && !e.IsSeparator && !e.IsTagDotsRow) { quickCount++; continue; }
            if (e.IsSeparator && (standard.Count == 0 || standard[^1].IsSeparator)) continue;
            standard.Add(e);
        }
        if (standard.Count > 0 && standard[^1].IsSeparator) standard.RemoveAt(standard.Count - 1);

        var y = AwContextMenuView.OuterVerticalPadding / 2f;
        if (quickCount > 0)
            y += AwContextMenuView.QuickRowHeight + (standard.Count > 0 ? AwContextMenuView.SeparatorHeight : 0f);
        for (var i = 0; i < standard.Count; i++)
        {
            var e = standard[i];
            if (e.IsSeparator) { y += AwContextMenuView.SeparatorHeight; continue; }
            if (string.Equals(e.Label, label, StringComparison.Ordinal) && e.SubMenuItems is { Count: > 0 } sub)
            {
                var rowLeft = AwContextMenuView.OuterVerticalPadding / 2f;
                OpenSubmenuAtLevel(
                    0,
                    i,
                    new global::AwAUI.Rect(
                        rowLeft,
                        y,
                        MathF.Max(178f, _menuContentW - AwContextMenuView.OuterVerticalPadding),
                        AwContextMenuView.MenuRowHeight),
                    sub);
                return true;
            }
            y += AwContextMenuView.MenuRowHeight;
        }
        return false;
    }

    /// <summary>
    /// Computes screen-space popup placement clamped strictly to <paramref name="screenBounds"/>
    /// (never the parent window), so menus near window edges extend onto the desktop cleanly.
    /// </summary>
    public static (float X, float Y) ComputePopupPosition(
        global::AwAUI.Rect screenBounds,
        float anchorX,
        float anchorY,
        float contentWidth,
        float contentHeight,
        float edgeMargin = ScreenEdgeMargin)
    {
        var minX = screenBounds.Left + edgeMargin;
        var minY = screenBounds.Top + edgeMargin;
        var maxX = MathF.Max(minX, screenBounds.Right - contentWidth - edgeMargin);
        var maxY = MathF.Max(minY, screenBounds.Bottom - contentHeight - edgeMargin);
        return (Math.Clamp(anchorX, minX, maxX), Math.Clamp(anchorY, minY, maxY));
    }

    public static (float X, float Y) ComputeContextMenuPosition(
        global::AwAUI.Rect screenBounds,
        float clickX,
        float clickY,
        float contentWidth,
        float contentHeight,
        float edgeMargin = ScreenEdgeMargin)
        => ComputePopupPosition(
            screenBounds,
            clickX + CardClickOffset,
            clickY + CardClickOffset,
            contentWidth,
            contentHeight,
            edgeMargin);

    public static (float X, float Y) ComputeSubmenuPosition(
        global::AwAUI.Rect screenBounds,
        float parentMenuLeft,
        float parentMenuRight,
        float parentRowTopScreen,
        float submenuWidth,
        float submenuHeight,
        float edgeMargin = ScreenEdgeMargin)
    {
        var openRightX = parentMenuRight + 4f;
        var preferredX = openRightX + submenuWidth + edgeMargin <= screenBounds.Right
            ? openRightX
            : parentMenuLeft - submenuWidth - 4f;
        var preferredY = parentRowTopScreen - 6f;
        return ComputePopupPosition(screenBounds, preferredX, preferredY, submenuWidth, submenuHeight, edgeMargin);
    }

    public void Show(
        MacWindow parentWindow,
        IReadOnlyList<ContextMenuEntry> items,
        global::AwAUI.Point parentWindowPoint,
        Action? onDismiss,
        Action<global::AwAUI.Point>? onRightClickElsewhere,
        Action? onPreviewOcclusionChanged = null)
    {
        if (!OperatingSystem.IsMacOS() || _disposed || items.Count == 0) return;

        if (_isOpen) Hide();
        _dismissInput = Hide;
        try
        {
            _input = me_menu_input_begin(parentWindow.ViewHandle, _dismissInput);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            // Older helpers cannot protect a visible preview, but can still host an
            // independent menu window. Use the original preview-occluding behavior.
            _input = IntPtr.Zero;
        }
        if (_input == IntPtr.Zero)
        {
            _dismissInput = null;
            _previewOcclusionRequired = true;
        }
        try
        {
            if (_previewOcclusionRequired) onPreviewOcclusionChanged?.Invoke();
            ShowCore(parentWindow, items, parentWindowPoint, onDismiss, onRightClickElsewhere);
        }
        catch
        {
            Hide();
            onPreviewOcclusionChanged?.Invoke();
            throw;
        }
    }

    private void ShowCore(
        MacWindow parentWindow,
        IReadOnlyList<ContextMenuEntry> items,
        global::AwAUI.Point parentWindowPoint,
        Action? onDismiss,
        Action<global::AwAUI.Point>? onRightClickElsewhere)
    {
        HideSubmenu();
        _parentWindow = parentWindow;
        _onDismiss = onDismiss;
        _onRightClickElsewhere = onRightClickElsewhere;
        _sawAppActive = MacWindowChromeBridge.IsApplicationActive();
        _initialFrontmostPid = MacWindowChromeBridge.GetFrontmostApplicationPid();
        _openedAtTickMs = Environment.TickCount64;

        var screenCg = MacWindowChromeBridge.WindowRectToScreenCg(
            parentWindow,
            new global::AwAUI.Rect(parentWindowPoint.X, parentWindowPoint.Y, 1f, 1f));
        _activeScreenBounds = MacWindowChromeBridge.GetScreenVisibleFrameCgForPoint(screenCg.X, screenCg.Y);

        var (estW, estH) = AwContextMenuView.EstimateMenuDimensions(items, isSubmenu: false);
        var (menuX, menuY) = ComputeContextMenuPosition(_activeScreenBounds, screenCg.X, screenCg.Y, estW, estH);
        _menuScreenX = menuX;
        _menuScreenY = menuY;
        _menuContentW = estW;
        _menuContentH = estH;

        var dark = ThemeStylesheet.IsDark;

        _parentSnapshot?.Dispose();
        _parentSnapshot = null;
        _parentScreenRect = MacWindowChromeBridge.GetWindowFrameScreenCg(parentWindow);
        _parentSnapshot = CaptureParentSnapshot(parentWindow, dark);

        if (_menuWindow == null || _menuView == null)
        {
            _menuView = new AwContextMenuView
            {
                Items = items,
                IsNativePopupHost = true,
                IsSubmenuWindow = false,
                SubmenuDepth = 0,
                NativeShadowMargin = ShadowMargin,
                OnDismiss = Hide,
                OnRightClickElsewhere = HandleMenuRightClick,
                OnSubmenuOpenRequested = (idx, rowRect, subItems) => OpenSubmenuAtLevel(0, idx, rowRect, subItems),
                OnSubmenuCloseRequested = () => HideSubmenusFrom(0),
                OnMeasuredSizeChanged = (w, h) => ApplyMeasuredMenuSize(w, h)
            };
            ApplyBackdropToMenuView(
                _menuView,
                new global::AwAUI.Rect(_menuScreenX, _menuScreenY, _menuContentW, _menuContentH),
                dark);
            _menuWindow = CreatePopupWindow("ContextMenu", _menuScreenX - ShadowMargin, _menuScreenY - ShadowMargin, estW + ShadowMargin * 2f, estH + ShadowMargin * 2f, _menuView, dark);
        }
        else
        {
            _menuView.OnDismiss = Hide;
            _menuView.OnRightClickElsewhere = HandleMenuRightClick;
            _menuView.OnSubmenuOpenRequested = (idx, rowRect, subItems) => OpenSubmenuAtLevel(0, idx, rowRect, subItems);
            _menuView.OnSubmenuCloseRequested = () => HideSubmenusFrom(0);
            _menuView.OnMeasuredSizeChanged = (w, h) => ApplyMeasuredMenuSize(w, h);
            _menuView.ReplaceItems(items, resetSubmenu: true);
            ApplyBackdropToMenuView(
                _menuView,
                new global::AwAUI.Rect(_menuScreenX, _menuScreenY, _menuContentW, _menuContentH),
                dark);
        }

        _menuWindow.Theme = dark ? WindowTheme.Dark : WindowTheme.Light;
        ShowAndRevealPopupWindow(
            _menuWindow,
            _menuView,
            parentWindow,
            ref _menuScreenX,
            ref _menuScreenY,
            ref _menuContentW,
            ref _menuContentH,
            dark);

        _isOpen = true;
        if (_previewOcclusionRequired)
            _mouseWasDown = (MacWindowChromeBridge.GetPressedMouseButtons() & 3) != 0;
        EnsurePollTimer();
    }

    public void UpdateItems(IReadOnlyList<ContextMenuEntry> items)
    {
        if (!_isOpen || _menuView == null || _menuWindow == null) return;
        _menuView.ReplaceItems(items, resetSubmenu: false);
        var (estW, estH) = AwContextMenuView.EstimateMenuDimensions(items, isSubmenu: false);
        ApplyMeasuredMenuSize(estW, estH);

        // Refresh any already-open cascading submenus so newly hydrated app/plugin icons appear immediately.
        IReadOnlyList<ContextMenuEntry> parentItems = items;
        for (var level = 0; level < _submenus.Count; level++)
        {
            var state = _submenus[level];
            if (!state.IsOpen || string.IsNullOrEmpty(state.ParentItemLabel)) break;
            ContextMenuEntry? match = null;
            for (var i = 0; i < parentItems.Count; i++)
            {
                if (!parentItems[i].IsSeparator && string.Equals(parentItems[i].Label, state.ParentItemLabel, StringComparison.Ordinal))
                {
                    match = parentItems[i];
                    break;
                }
            }
            if (match?.SubMenuItems is not { Count: > 0 } updatedSub)
            {
                HideSubmenusFrom(level);
                break;
            }
            state.View.ReplaceItems(updatedSub, resetSubmenu: false);
            var (sw, sh) = AwContextMenuView.EstimateMenuDimensions(updatedSub, isSubmenu: true);
            ApplyMeasuredSubmenuSize(level, sw, sh);
            parentItems = updatedSub;
        }
    }

    internal bool HandleKeyDown(KeyEvent ke)
    {
        if (!_isOpen || ke == null || ke.DefaultPrevented || ke.IsPropagationStopped)
            return false;
        if (ke.Modifiers != KeyModifiers.None)
            return false;

        var deepest = -1;
        for (var i = _submenus.Count - 1; i >= 0; i--)
        {
            if (_submenus[i].IsOpen)
            {
                deepest = i;
                break;
            }
        }

        var key = AwContextMenuView.NormalizeMenuKey(ke);
        if (string.Equals(key, "ArrowLeft", StringComparison.Ordinal) && deepest >= 0)
        {
            var state = _submenus[deepest];
            var ownerView = deepest == 0 ? _menuView : _submenus[deepest - 1].View;
            var parentLabel = state.ParentItemLabel;
            HideSubmenusFrom(deepest);
            ownerView?.FocusRowByLabel(parentLabel);
            ke.PreventDefault();
            ke.StopPropagation();
            return true;
        }

        var activeView = deepest >= 0 ? _submenus[deepest].View : _menuView;
        if (activeView == null)
            return false;
        if (activeView.HandleMenuKeyDownForHost(ke))
            return true;
        if (string.Equals(key, "ArrowLeft", StringComparison.Ordinal))
        {
            ke.PreventDefault();
            ke.StopPropagation();
            return true;
        }
        return false;
    }

    public bool HandleParentWindowPointerDown(global::AwAUI.Point localPos, bool isRightButton)
    {
        if (!_isOpen) return false;
        var reopen = _onRightClickElsewhere;
        Hide();
        if (isRightButton && reopen != null)
            reopen(localPos);
        return false;
    }

    public void Hide()
    {
        _previewOcclusionRequired = false;
        if (_input == IntPtr.Zero && !_isOpen && _menuWindow?.IsVisible != true && !AnySubmenuOpen())
        {
            _parentSnapshot?.Dispose();
            _parentSnapshot = null;
            _parentScreenRect = default;
            return;
        }
        _isOpen = false;
        _sawAppActive = false;
        _initialFrontmostPid = 0;
        _openedAtTickMs = 0;
        StopPollTimer();
        EndInput();
        HideSubmenu();

        if (_menuWindow != null)
        {
            if (_menuWindow.Host?.Window is MacWindow macMenu)
                MacWindowChromeBridge.DetachChildPopupWindow(macMenu, _parentWindow, MenuCornerRadius);
            if (_menuWindow.IsVisible)
                _menuWindow.Hide();
        }

        _menuView?.SetNativeBackdrop(null, default);
        _parentSnapshot?.Dispose();
        _parentSnapshot = null;
        _parentScreenRect = default;

        var dismiss = _onDismiss;
        _onDismiss = null;
        _onRightClickElsewhere = null;
        _parentWindow = null;
        dismiss?.Invoke();
    }

    private void ApplyMeasuredMenuSize(float actualW, float actualH)
    {
        if (!_isOpen || _menuWindow?.Host?.Window is not MacWindow macMenu) return;
        if (MathF.Abs(actualW - _menuContentW) < 1f && MathF.Abs(actualH - _menuContentH) < 1f)
            return;
        _menuContentW = actualW;
        _menuContentH = actualH;
        var (x, y) = ComputePopupPosition(_activeScreenBounds, _menuScreenX, _menuScreenY, actualW, actualH);
        _menuScreenX = x;
        _menuScreenY = y;
        var dark = ThemeStylesheet.IsDark;
        if (_menuView != null)
            ApplyBackdropToMenuView(_menuView, new global::AwAUI.Rect(x, y, actualW, actualH), dark);
        MacWindowChromeBridge.SetWindowFrameScreenCg(
            macMenu,
            x - ShadowMargin,
            y - ShadowMargin,
            actualW + ShadowMargin * 2f,
            actualH + ShadowMargin * 2f);
        MacWindowChromeBridge.UpdatePopupGlassViewFrame(
            macMenu,
            ShadowMargin,
            MenuCornerRadius,
            actualW,
            actualH,
            dark);
        try { _menuWindow.Host?.RunFrame(); } catch { }
    }

    private bool AnySubmenuOpen()
    {
        for (var i = 0; i < _submenus.Count; i++)
            if (_submenus[i].IsOpen || _submenus[i].Window.IsVisible)
                return true;
        return false;
    }

    private void OpenSubmenuAtLevel(int level, int rowIndex, global::AwAUI.Rect rowRectInOwner, IReadOnlyList<ContextMenuEntry> subItems)
    {
        if (!_isOpen || subItems.Count == 0 || _parentWindow == null) return;
        HideSubmenusFrom(level + 1);

        string? parentLabel = null;
        var sourceMenu = level == 0 ? _menuView?.Items : (level - 1 < _submenus.Count ? _submenus[level - 1].View.Items : null);
        if (sourceMenu != null)
        {
            var standardIdx = 0;
            for (var i = 0; i < sourceMenu.Count; i++)
            {
                var entry = sourceMenu[i];
                if (level == 0 && entry.IsQuickAction && !entry.IsSeparator && !entry.IsTagDotsRow) continue;
                if (entry.IsSeparator && standardIdx == 0) continue;
                if (standardIdx == rowIndex) { parentLabel = entry.Label; break; }
                standardIdx++;
            }
            if (parentLabel == null)
            {
                for (var i = 0; i < sourceMenu.Count; i++)
                {
                    if (ReferenceEquals(sourceMenu[i].SubMenuItems, subItems))
                    {
                        parentLabel = sourceMenu[i].Label;
                        break;
                    }
                }
            }
        }

        float ownerLeft, ownerRight, ownerTop;
        MacWindow? ownerMac;
        if (level == 0)
        {
            ownerLeft = _menuScreenX;
            ownerRight = _menuScreenX + _menuContentW;
            ownerTop = _menuScreenY;
            ownerMac = _menuWindow?.Host?.Window as MacWindow ?? _parentWindow;
        }
        else if (level - 1 < _submenus.Count)
        {
            var prev = _submenus[level - 1];
            ownerLeft = prev.ScreenX;
            ownerRight = prev.ScreenX + prev.ContentW;
            ownerTop = prev.ScreenY;
            ownerMac = prev.Window.Host?.Window as MacWindow ?? _parentWindow;
        }
        else
        {
            return;
        }

        var (estW, estH) = AwContextMenuView.EstimateMenuDimensions(subItems, isSubmenu: true);
        var rowTopScreen = ownerTop - ShadowMargin + rowRectInOwner.Top;
        var (subX, subY) = ComputeSubmenuPosition(
            _activeScreenBounds,
            ownerLeft,
            ownerRight,
            rowTopScreen,
            estW,
            estH);

        var dark = ThemeStylesheet.IsDark;
        SubmenuState state;
        if (level < _submenus.Count)
        {
            state = _submenus[level];
            state.View.OnDismiss = Hide;
            state.View.OnSubmenuOpenRequested = (idx, rowRect, nextItems) => OpenSubmenuAtLevel(level + 1, idx, rowRect, nextItems);
            state.View.OnSubmenuCloseRequested = () => HideSubmenusFrom(level + 1);
            state.View.OnMeasuredSizeChanged = (w, h) => ApplyMeasuredSubmenuSize(level, w, h);
            state.View.ReplaceItems(subItems, resetSubmenu: true);
        }
        else
        {
            var view = new AwContextMenuView
            {
                Items = subItems,
                IsNativePopupHost = true,
                IsSubmenuWindow = true,
                SubmenuDepth = level + 1,
                NativeShadowMargin = ShadowMargin,
                OnDismiss = Hide,
                OnSubmenuOpenRequested = (idx, rowRect, nextItems) => OpenSubmenuAtLevel(level + 1, idx, rowRect, nextItems),
                OnSubmenuCloseRequested = () => HideSubmenusFrom(level + 1),
                OnMeasuredSizeChanged = (w, h) => ApplyMeasuredSubmenuSize(level, w, h)
            };
            var win = CreatePopupWindow($"ContextSubmenu_{level}", subX - ShadowMargin, subY - ShadowMargin, estW + ShadowMargin * 2f, estH + ShadowMargin * 2f, view, dark);
            state = new SubmenuState { Window = win, View = view };
            _submenus.Add(state);
        }

        state.ParentItemLabel = parentLabel;
        state.ScreenX = subX;
        state.ScreenY = subY;
        state.ContentW = estW;
        state.ContentH = estH;
        ApplyBackdropToMenuView(state.View, new global::AwAUI.Rect(subX, subY, estW, estH), dark);
        state.Window.Theme = dark ? WindowTheme.Dark : WindowTheme.Light;
        var sX = state.ScreenX;
        var sY = state.ScreenY;
        var sW = state.ContentW;
        var sH = state.ContentH;
        ShowAndRevealPopupWindow(
            state.Window,
            state.View,
            ownerMac,
            ref sX,
            ref sY,
            ref sW,
            ref sH,
            dark);
        state.ScreenX = sX;
        state.ScreenY = sY;
        state.ContentW = sW;
        state.ContentH = sH;
        state.IsOpen = true;
    }

    private void ApplyMeasuredSubmenuSize(int level, float actualW, float actualH)
    {
        if (level < 0 || level >= _submenus.Count) return;
        var state = _submenus[level];
        if (!state.IsOpen || state.Window.Host?.Window is not MacWindow macSub) return;
        if (MathF.Abs(actualW - state.ContentW) < 1f && MathF.Abs(actualH - state.ContentH) < 1f)
            return;
        state.ContentW = actualW;
        state.ContentH = actualH;
        var (x, y) = ComputePopupPosition(_activeScreenBounds, state.ScreenX, state.ScreenY, actualW, actualH);
        state.ScreenX = x;
        state.ScreenY = y;
        var dark = ThemeStylesheet.IsDark;
        ApplyBackdropToMenuView(state.View, new global::AwAUI.Rect(x, y, actualW, actualH), dark);
        MacWindowChromeBridge.SetWindowFrameScreenCg(
            macSub,
            x - ShadowMargin,
            y - ShadowMargin,
            actualW + ShadowMargin * 2f,
            actualH + ShadowMargin * 2f);
        MacWindowChromeBridge.UpdatePopupGlassViewFrame(
            macSub,
            ShadowMargin,
            MenuCornerRadius,
            actualW,
            actualH,
            dark);
        try { state.Window.Host?.RunFrame(); } catch { }
    }

    private void HideSubmenu() => HideSubmenusFrom(0);

    private void HideSubmenusFrom(int startLevel)
    {
        for (var i = _submenus.Count - 1; i >= startLevel; i--)
        {
            var state = _submenus[i];
            if (!state.IsOpen && !state.Window.IsVisible) continue;
            state.IsOpen = false;
            var ownerMac = i == 0
                ? (_menuWindow?.Host?.Window as MacWindow ?? _parentWindow)
                : (_submenus[i - 1].Window.Host?.Window as MacWindow ?? _parentWindow);
            if (state.Window.Host?.Window is MacWindow macSub)
                MacWindowChromeBridge.DetachChildPopupWindow(macSub, ownerMac, MenuCornerRadius);
            if (state.Window.IsVisible)
                state.Window.Hide();
            state.View.SetNativeBackdrop(null, default);
        }
    }

    private void ApplyBackdropToMenuView(AwContextMenuView view, global::AwAUI.Rect menuScreenRect, bool isDark)
    {
        var slice = BuildMenuBackdropSlice(_parentSnapshot, _parentScreenRect, menuScreenRect, isDark, out var overlapRect);
        view.SetNativeBackdrop(slice, overlapRect);
    }

    private static SKBitmap? CaptureParentSnapshot(MacWindow parentWindow, bool isDark)
    {
        try
        {
            using var captured = parentWindow.CaptureContent();
            if (captured == null)
                return null;

            var snapshot = CopyAwBitmapToMutableSkBitmap(captured);
            if (snapshot == null)
                return null;

            try
            {
                // CaptureContent uses CGWindowListCreateImage, which composites native NSView
                // previews into the bitmap. The real GPU framebuffer is unavailable without
                // switching MacSurface out of CAMetalLayer mode, so sanitize only the known
                // native preview subview rectangles before blurring. This keeps marker pixels
                // from bleeding into the menu glass while leaving the live preview visible.
                var previewRects = MacWindowChromeBridge.GetNativePreviewClientRects(parentWindow);
                SanitizeNativePreviewRegions(
                    snapshot,
                    (float)parentWindow.ClientSize.Width,
                    (float)parentWindow.ClientSize.Height,
                    previewRects,
                    isDark,
                    ThemeStylesheet.IsThemedBackdrop);
                snapshot.SetImmutable();
                return snapshot;
            }
            catch
            {
                snapshot.Dispose();
                return null;
            }
        }
        catch
        {
            return null;
        }
    }

    internal static SKRectI MapClientRectToSnapshotPixels(
        global::AwAUI.Rect clientRect,
        float clientWidth,
        float clientHeight,
        int snapshotWidth,
        int snapshotHeight)
    {
        if (clientWidth <= 0.5f
            || clientHeight <= 0.5f
            || snapshotWidth <= 0
            || snapshotHeight <= 0)
        {
            return default;
        }

        var scaleX = snapshotWidth / clientWidth;
        var scaleY = snapshotHeight / clientHeight;
        var left = Math.Clamp((int)MathF.Floor(clientRect.Left * scaleX), 0, snapshotWidth);
        var top = Math.Clamp((int)MathF.Floor(clientRect.Top * scaleY), 0, snapshotHeight);
        var right = Math.Clamp((int)MathF.Ceiling(clientRect.Right * scaleX), 0, snapshotWidth);
        var bottom = Math.Clamp((int)MathF.Ceiling(clientRect.Bottom * scaleY), 0, snapshotHeight);
        return right > left && bottom > top
            ? new SKRectI(left, top, right, bottom)
            : default;
    }

    internal static int SanitizeNativePreviewRegions(
        SKBitmap snapshot,
        float clientWidth,
        float clientHeight,
        IReadOnlyList<global::AwAUI.Rect> nativePreviewClientRects,
        bool isDark,
        bool isThemedBackdrop)
    {
        if (snapshot == null || nativePreviewClientRects.Count == 0)
            return 0;

        var pixelRects = new List<SKRectI>(nativePreviewClientRects.Count);
        for (var i = 0; i < nativePreviewClientRects.Count; i++)
        {
            var pixelRect = MapClientRectToSnapshotPixels(
                nativePreviewClientRects[i],
                clientWidth,
                clientHeight,
                snapshot.Width,
                snapshot.Height);
            if (pixelRect.Right > pixelRect.Left && pixelRect.Bottom > pixelRect.Top)
                pixelRects.Add(pixelRect);
        }
        if (pixelRects.Count == 0)
            return 0;

        var renderScale = clientWidth > 0.5f ? snapshot.Width / clientWidth : 1f;
        if (!float.IsFinite(renderScale) || renderScale <= 0f)
            renderScale = 1f;

        // Resolve every fill from the untouched snapshot first so one sanitized preview cannot
        // influence the sampled composited backdrop of another preview.
        var fills = new SKColor[pixelRects.Count];
        for (var i = 0; i < pixelRects.Count; i++)
        {
            fills[i] = ResolveNativePreviewFallbackColor(
                snapshot,
                pixelRects[i],
                isDark,
                isThemedBackdrop,
                renderScale,
                pixelRects);
        }

        using var canvas = new SKCanvas(snapshot);
        using var paint = new SKPaint
        {
            Style = SKPaintStyle.Fill,
            BlendMode = SKBlendMode.Src
        };
        for (var i = 0; i < pixelRects.Count; i++)
        {
            var pixelRect = pixelRects[i];
            paint.Color = fills[i];
            canvas.DrawRect(
                new SKRect(pixelRect.Left, pixelRect.Top, pixelRect.Right, pixelRect.Bottom),
                paint);
        }
        canvas.Flush();
        return pixelRects.Count;
    }

    internal static SKColor ResolveNativePreviewFallbackColor(
        SKBitmap snapshot,
        SKRectI pixelRect,
        bool isDark,
        bool isThemedBackdrop,
        float renderScale = 1f,
        IReadOnlyList<SKRectI>? allPreviewPixelRects = null)
    {
        var opaqueFallback = isDark ? DarkNativePreviewFallback : LightNativePreviewFallback;
        if (!isThemedBackdrop)
            return opaqueFallback;

        // Under the background theme --workspace-preview-bg is translucent
        // (light rgba(255,255,255,0.34) / dark rgba(34,37,44,0.38)) over the live wallpaper.
        // Sample the actual composited backdrop from the captured window pixels adjacent to the
        // preview (and its rounded corners when they reveal the preview surface), instead of
        // painting an opaque neutral block that does not match the old Avalonia background.
        var ring = SamplePreviewBorderColor(snapshot, pixelRect, allPreviewPixelRects);
        if (ring.HasValue)
        {
            var corner = SamplePreviewCornerColor(snapshot, pixelRect, renderScale, allPreviewPixelRects);
            if (corner.HasValue && ColorDistance(corner.Value, ring.Value) <= 96)
                return corner.Value;
            return ring.Value;
        }

        // No adjacent background pixels (preview covers the whole snapshot): composite the
        // translucent token over the non-themed preview surface token as a documented fallback.
        return CompositeOver(
            isDark ? ThemedDarkNativePreviewToken : ThemedLightNativePreviewToken,
            opaqueFallback);
    }

    private static SKColor? SamplePreviewCornerColor(
        SKBitmap snapshot,
        SKRectI rect,
        float renderScale,
        IReadOnlyList<SKRectI>? allPreviewPixelRects)
    {
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width < 4 || height < 4)
            return null;
        var inset = Math.Clamp(
            (int)MathF.Round(2f * renderScale),
            1,
            Math.Max(1, Math.Min(width, height) / 3));
        var samples = new List<SKColor>(4);
        AddPreviewSample(snapshot, rect.Left + inset, rect.Top + inset, rect, allPreviewPixelRects, samples);
        AddPreviewSample(snapshot, rect.Right - 1 - inset, rect.Top + inset, rect, allPreviewPixelRects, samples);
        AddPreviewSample(snapshot, rect.Left + inset, rect.Bottom - 1 - inset, rect, allPreviewPixelRects, samples);
        AddPreviewSample(snapshot, rect.Right - 1 - inset, rect.Bottom - 1 - inset, rect, allPreviewPixelRects, samples);
        return samples.Count == 0 ? null : MedianColor(samples);
    }

    private static SKColor? SamplePreviewBorderColor(
        SKBitmap snapshot,
        SKRectI rect,
        IReadOnlyList<SKRectI>? allPreviewPixelRects)
    {
        var samples = new List<SKColor>(64);
        var strideX = Math.Max(1, (rect.Right - rect.Left) / 24);
        var strideY = Math.Max(1, (rect.Bottom - rect.Top) / 16);
        for (var x = rect.Left; x < rect.Right; x += strideX)
        {
            AddPreviewSample(snapshot, x, rect.Top - 1, rect, allPreviewPixelRects, samples);
            AddPreviewSample(snapshot, x, rect.Bottom, rect, allPreviewPixelRects, samples);
        }
        for (var y = rect.Top; y < rect.Bottom; y += strideY)
        {
            AddPreviewSample(snapshot, rect.Left - 1, y, rect, allPreviewPixelRects, samples);
            AddPreviewSample(snapshot, rect.Right, y, rect, allPreviewPixelRects, samples);
        }
        return samples.Count == 0 ? null : MedianColor(samples);
    }

    private static void AddPreviewSample(
        SKBitmap snapshot,
        int x,
        int y,
        SKRectI ownerRect,
        IReadOnlyList<SKRectI>? allPreviewPixelRects,
        List<SKColor> samples)
    {
        if (x < 0 || y < 0 || x >= snapshot.Width || y >= snapshot.Height)
            return;
        if (allPreviewPixelRects != null)
        {
            for (var i = 0; i < allPreviewPixelRects.Count; i++)
            {
                var other = allPreviewPixelRects[i];
                if (other.Equals(ownerRect))
                    continue;
                if (x >= other.Left && x < other.Right && y >= other.Top && y < other.Bottom)
                    return;
            }
        }
        samples.Add(snapshot.GetPixel(x, y));
    }

    private static SKColor MedianColor(List<SKColor> samples)
    {
        var reds = new byte[samples.Count];
        var greens = new byte[samples.Count];
        var blues = new byte[samples.Count];
        var alphas = new byte[samples.Count];
        for (var i = 0; i < samples.Count; i++)
        {
            reds[i] = samples[i].Red;
            greens[i] = samples[i].Green;
            blues[i] = samples[i].Blue;
            alphas[i] = samples[i].Alpha;
        }
        Array.Sort(reds);
        Array.Sort(greens);
        Array.Sort(blues);
        Array.Sort(alphas);
        var mid = samples.Count / 2;
        return new SKColor(reds[mid], greens[mid], blues[mid], alphas[mid]);
    }

    private static int ColorDistance(SKColor a, SKColor b)
    {
        var dr = a.Red - b.Red;
        var dg = a.Green - b.Green;
        var db = a.Blue - b.Blue;
        return (int)MathF.Sqrt(dr * dr + dg * dg + db * db);
    }

    internal static SKColor CompositeOver(SKColor source, SKColor destination)
    {
        var sa = source.Alpha / 255f;
        var da = destination.Alpha / 255f;
        var outA = sa + da * (1f - sa);
        if (outA <= 0.0001f)
            return new SKColor(0, 0, 0, 0);
        byte Blend(byte s, byte d)
            => (byte)Math.Clamp((int)MathF.Round((s * sa + d * da * (1f - sa)) / outA), 0, 255);
        return new SKColor(
            Blend(source.Red, destination.Red),
            Blend(source.Green, destination.Green),
            Blend(source.Blue, destination.Blue),
            (byte)Math.Clamp((int)MathF.Round(outA * 255f), 0, 255));
    }

    internal static SKBitmap? CopyAwBitmapToSkBitmap(global::AwAUI.Graphics.Bitmap? src)
    {
        var dst = CopyAwBitmapToMutableSkBitmap(src);
        dst?.SetImmutable();
        return dst;
    }

    internal static SKBitmap? CopyAwBitmapToMutableSkBitmap(global::AwAUI.Graphics.Bitmap? src)
    {
        if (src == null || src.IsDisposed || src.Width <= 0 || src.Height <= 0)
            return null;

        var w = src.Width;
        var h = src.Height;
        var dst = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        var dstBase = dst.GetPixels();
        var dstStride = dst.RowBytes;
        var rowPixelBytes = w * 4;
        var copyBytes = Math.Min(rowPixelBytes, Math.Min(src.RowBytes, dstStride));

        if (src.Format == global::AwAUI.Graphics.PixelFormat.Bgra8888)
        {
            for (var y = 0; y < h; y++)
            {
                var srcRow = src.GetRow(y);
                var dstPtr = IntPtr.Add(dstBase, y * dstStride);
                unsafe
                {
                    Buffer.MemoryCopy(
                        Unsafe.AsPointer(ref MemoryMarshal.GetReference(srcRow)),
                        (void*)dstPtr,
                        dstStride,
                        Math.Min(copyBytes, srcRow.Length));
                }
            }
        }
        else
        {
            // Rgba8888 Premul -> Bgra8888 Premul (swap R and B channels in-place while copying)
            for (var y = 0; y < h; y++)
            {
                var srcRow = src.GetRow(y);
                var pixelCount = Math.Min(w, srcRow.Length / 4);
                unsafe
                {
                    var dstRow = (byte*)IntPtr.Add(dstBase, y * dstStride);
                    fixed (byte* srcPtr = &MemoryMarshal.GetReference(srcRow))
                    {
                        for (var x = 0; x < pixelCount; x++)
                        {
                            var o = x * 4;
                            dstRow[o] = srcPtr[o + 2];
                            dstRow[o + 1] = srcPtr[o + 1];
                            dstRow[o + 2] = srcPtr[o];
                            dstRow[o + 3] = srcPtr[o + 3];
                        }
                    }
                }
            }
        }

        return dst;
    }

    internal static global::AwAUI.Graphics.Bitmap? BuildMenuBackdropSlice(
        SKBitmap? parentSnapshot,
        global::AwAUI.Rect parentScreenRect,
        global::AwAUI.Rect menuScreenRect,
        bool isDark,
        out global::AwAUI.Rect localOverlapRect)
    {
        localOverlapRect = default;
        if (parentSnapshot == null
            || parentSnapshot.Width <= 0
            || parentSnapshot.Height <= 0
            || parentScreenRect.Width <= 1f
            || parentScreenRect.Height <= 1f
            || menuScreenRect.Width <= 0.5f
            || menuScreenRect.Height <= 0.5f)
        {
            return null;
        }

        var interLeft = MathF.Max(menuScreenRect.Left, parentScreenRect.Left);
        var interTop = MathF.Max(menuScreenRect.Top, parentScreenRect.Top);
        var interRight = MathF.Min(menuScreenRect.Right, parentScreenRect.Right);
        var interBottom = MathF.Min(menuScreenRect.Bottom, parentScreenRect.Bottom);
        var interW = interRight - interLeft;
        var interH = interBottom - interTop;
        if (interW <= 0.5f || interH <= 0.5f)
            return null;

        localOverlapRect = new global::AwAUI.Rect(
            interLeft - menuScreenRect.Left,
            interTop - menuScreenRect.Top,
            interW,
            interH);

        var scaleX = parentSnapshot.Width / parentScreenRect.Width;
        var scaleY = parentSnapshot.Height / parentScreenRect.Height;
        var logicalSigma = isDark ? 8f : 6f; // Avalonia BlurEffect { Radius = 24 / 18 } -> Radius / 3
        var sigmaX = logicalSigma * scaleX;
        var sigmaY = logicalSigma * scaleY;

        var outW = Math.Clamp((int)MathF.Round(interW * scaleX), 1, parentSnapshot.Width);
        var outH = Math.Clamp((int)MathF.Round(interH * scaleY), 1, parentSnapshot.Height);
        var srcPixelLeft = Math.Clamp(
            (int)MathF.Round((interLeft - parentScreenRect.Left) * scaleX),
            0,
            Math.Max(0, parentSnapshot.Width - outW));
        var srcPixelTop = Math.Clamp(
            (int)MathF.Round((interTop - parentScreenRect.Top) * scaleY),
            0,
            Math.Max(0, parentSnapshot.Height - outH));

        var padX = (int)MathF.Ceiling(sigmaX * 3f);
        var padY = (int)MathF.Ceiling(sigmaY * 3f);
        var cropLeft = Math.Max(0, srcPixelLeft - padX);
        var cropTop = Math.Max(0, srcPixelTop - padY);
        var cropRight = Math.Min(parentSnapshot.Width, srcPixelLeft + outW + padX);
        var cropBottom = Math.Min(parentSnapshot.Height, srcPixelTop + outH + padY);
        var cropW = cropRight - cropLeft;
        var cropH = cropBottom - cropTop;
        if (cropW <= 0 || cropH <= 0)
            return null;

        var sliceInfo = new SKImageInfo(cropW, cropH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var subset = new SKBitmap(sliceInfo);
        using (var c = new SKCanvas(subset))
        {
            c.DrawBitmap(
                parentSnapshot,
                new SKRect(cropLeft, cropTop, cropRight, cropBottom),
                new SKRect(0, 0, cropW, cropH));
        }

        using var blurred = new SKBitmap(sliceInfo);
        using (var c = new SKCanvas(blurred))
        using (var filter = SKImageFilter.CreateBlur(sigmaX, sigmaY, SKShaderTileMode.Clamp))
        using (var paint = new SKPaint { ImageFilter = filter })
        {
            c.DrawBitmap(subset, 0f, 0f, paint);
        }

        var extractX = srcPixelLeft - cropLeft;
        var extractY = srcPixelTop - cropTop;
        var aw = new global::AwAUI.Graphics.Bitmap(
            new global::AwAUI.PixelSize(outW, outH),
            global::AwAUI.Graphics.PixelFormat.Bgra8888);
        var srcBase = blurred.GetPixels();
        var srcStride = blurred.RowBytes;
        var copyBytes = Math.Min(outW * 4, aw.RowBytes);
        for (var y = 0; y < outH; y++)
        {
            var dstRow = aw.GetRow(y);
            var srcPtr = IntPtr.Add(srcBase, (extractY + y) * srcStride + extractX * 4);
            unsafe
            {
                Buffer.MemoryCopy(
                    (void*)srcPtr,
                    Unsafe.AsPointer(ref MemoryMarshal.GetReference(dstRow)),
                    dstRow.Length,
                    copyBytes);
            }
        }
        aw.Invalidate();
        return aw;
    }

    private void HandleMenuRightClick(global::AwAUI.Point ptInMenuWindow)
    {
        if (_parentWindow == null || _onRightClickElsewhere == null)
        {
            Hide();
            return;
        }
        var screenCgX = _menuScreenX - ShadowMargin + ptInMenuWindow.X;
        var screenCgY = _menuScreenY - ShadowMargin + ptInMenuWindow.Y;
        var localInParent = MacWindowChromeBridge.ScreenCgToWindowLocal(_parentWindow, screenCgX, screenCgY);
        var reopen = _onRightClickElsewhere;
        Hide();
        reopen(localInParent);
    }

    private void EnsurePollTimer()
    {
        if (_pollTimer != null) return;
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _pollTimer.Tick += OnPollTick;
        _pollTimer.Start();
    }

    private void StopPollTimer()
    {
        if (_pollTimer == null) return;
        _pollTimer.Stop();
        _pollTimer.Tick -= OnPollTick;
        _pollTimer = null;
    }

    internal static bool ShouldDismissOnPoll(
        bool sawAppActive,
        bool isAppActiveNow,
        int initialFrontmostPid,
        int currentFrontmostPid)
    {
        if (sawAppActive && !isAppActiveNow)
            return true;
        if (initialFrontmostPid > 0 && currentFrontmostPid > 0 && currentFrontmostPid != initialFrontmostPid)
            return true;
        return false;
    }

    private void OnPollTick(object? sender, EventArgs e)
    {
        if (!_isOpen || _disposed)
        {
            StopPollTimer();
            return;
        }

        var isAppActive = MacWindowChromeBridge.IsApplicationActive();
        if (!_sawAppActive && isAppActive)
            _sawAppActive = true;

        if (ShouldDismissOnPoll(_sawAppActive, isAppActive, _initialFrontmostPid, MacWindowChromeBridge.GetFrontmostApplicationPid()))
        {
            Hide();
            return;
        }

        // A protected native preview must wait for the original event. Only use the
        // legacy physical-button fallback when the preview has been occluded.
        if (!_previewOcclusionRequired) return;

        var buttons = MacWindowChromeBridge.GetPressedMouseButtons();
        var isDown = (buttons & 3) != 0;
        if (isDown && !_mouseWasDown)
        {
            var pt = MacWindowChromeBridge.CurrentMouseScreenCg();
            var inMenu = ContainsPoint(_menuScreenX, _menuScreenY, _menuContentW, _menuContentH, pt.X, pt.Y);
            var inSub = false;
            for (var i = 0; i < _submenus.Count; i++)
            {
                var s = _submenus[i];
                if (s.IsOpen && ContainsPoint(s.ScreenX, s.ScreenY, s.ContentW, s.ContentH, pt.X, pt.Y))
                {
                    inSub = true;
                    break;
                }
            }
            if (!inMenu && !inSub)
            {
                var isRight = (buttons & 2) != 0;
                if (isRight && _parentWindow != null && _onRightClickElsewhere != null)
                {
                    var parentFrame = MacWindowChromeBridge.GetWindowFrameScreenCg(_parentWindow);
                    if (ContainsPoint(parentFrame.X, parentFrame.Y, parentFrame.Width, parentFrame.Height, pt.X, pt.Y))
                    {
                        var local = new global::AwAUI.Point(pt.X - parentFrame.X, pt.Y - parentFrame.Y);
                        var reopen = _onRightClickElsewhere;
                        Hide();
                        reopen(local);
                        return;
                    }
                }
                Hide();
                return;
            }
        }
        _mouseWasDown = isDown;
    }

    private static bool ContainsPoint(float rx, float ry, float rw, float rh, float px, float py)
        => px >= rx && px <= rx + rw && py >= ry && py <= ry + rh;

    private void ShowAndRevealPopupWindow(
        global::AwAUI.UI.Window popupWindow,
        AwContextMenuView menuView,
        MacWindow? ownerMac,
        ref float screenX,
        ref float screenY,
        ref float contentW,
        ref float contentH,
        bool dark)
    {
        // Keep reused popup windows invisible and positioned BEFORE Show() so macOS never
        // briefly composites a stale frame, an unrendered black Metal drawable, or a system shadow.
        if (popupWindow.Host?.Window is MacWindow existingMac)
        {
            MacWindowChromeBridge.SetWindowAlpha(existingMac, 0.0);
            MacWindowChromeBridge.SetWindowFrameScreenCg(
                existingMac,
                screenX - ShadowMargin,
                screenY - ShadowMargin,
                contentW + ShadowMargin * 2f,
                contentH + ShadowMargin * 2f);
        }

        if (!popupWindow.IsVisible)
            popupWindow.Show();
        if (popupWindow.Host != null)
            popupWindow.Host.ClearColor = global::AwAUI.Color.Transparent;

        if (popupWindow.Host?.Window is MacWindow macMenu)
        {
            MacWindowChromeBridge.SetWindowFrameScreenCg(
                macMenu,
                screenX - ShadowMargin,
                screenY - ShadowMargin,
                contentW + ShadowMargin * 2f,
                contentH + ShadowMargin * 2f);
            MacWindowChromeBridge.ConfigurePopupGlassWindowBeforeRender(
                macMenu,
                ShadowMargin,
                MenuCornerRadius,
                contentW,
                contentH,
                dark,
                hidesOnDeactivate: false);

            // Render the transparent frosted-glass surface synchronously while still invisible (alpha=0)
            // and resolve the exact measured layout dimensions before revealing so there is zero
            // first-frame black flash and zero post-reveal resize flicker.
            try { popupWindow.Host?.RunFrame(); } catch { }

            if (menuView.TryGetMeasuredSurfaceSize(out var actualW, out var actualH)
                && (MathF.Abs(actualW - contentW) >= 1f || MathF.Abs(actualH - contentH) >= 1f))
            {
                contentW = actualW;
                contentH = actualH;
                var (clampedX, clampedY) = ComputePopupPosition(_activeScreenBounds, screenX, screenY, actualW, actualH);
                screenX = clampedX;
                screenY = clampedY;
                ApplyBackdropToMenuView(menuView, new global::AwAUI.Rect(screenX, screenY, contentW, contentH), dark);
                MacWindowChromeBridge.SetWindowFrameScreenCg(
                    macMenu,
                    screenX - ShadowMargin,
                    screenY - ShadowMargin,
                    contentW + ShadowMargin * 2f,
                    contentH + ShadowMargin * 2f);
                MacWindowChromeBridge.UpdatePopupGlassViewFrame(
                    macMenu,
                    ShadowMargin,
                    MenuCornerRadius,
                    contentW,
                    contentH,
                    dark,
                    updateShadow: false);
                try { popupWindow.Host?.RunFrame(); } catch { }
            }

            MacWindowChromeBridge.RevealPopupGlassWindow(macMenu, ownerMac, MenuCornerRadius);
        }
    }

    private static global::AwAUI.UI.Window CreatePopupWindow(string title, float x, float y, float width, float height, Node content, bool isDark)
        => new(new WindowOptions
        {
            Title = title,
            Position = new global::AwAUI.Point(x, y),
            StartupLocation = WindowStartupLocation.Manual,
            Size = new Size(MathF.Max(40f, width), MathF.Max(40f, height)),
            Decorations = WindowDecorations.None,
            Resizable = false,
            ShowActivated = false,
            CanActivate = false,
            ShowInTaskbar = false,
            Topmost = true,
            TransparentBackground = true,
            Backdrop = WindowBackdrop.Vibrancy,
            BackdropCornerRadius = MenuCornerRadius,
            Theme = isDark ? WindowTheme.Dark : WindowTheme.Light
        })
        {
            Content = content
        };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _onDismiss = null;
        Hide();
        StopPollTimer();
        HideSubmenu();
        _menuView?.SetNativeBackdrop(null, default);
        _parentSnapshot?.Dispose();
        _parentSnapshot = null;
        if (_menuWindow != null)
        {
            if (_menuWindow.Host?.Window is MacWindow macMenu)
                MacWindowChromeBridge.DetachChildPopupWindow(macMenu, _parentWindow);
            try { _menuWindow.Close(); } catch { }
            _menuWindow = null;
        }
        for (var i = _submenus.Count - 1; i >= 0; i--)
        {
            _submenus[i].View.SetNativeBackdrop(null, default);
            try { _submenus[i].Window.Close(); } catch { }
        }
        _submenus.Clear();
        _menuView = null;
        _parentWindow = null;
    }
}
