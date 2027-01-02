using System;
using System.Collections.Generic;
using System.IO;
using AwAUI.UI;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Context menu item model. Keeps backwards-compatible 3/4/5-arg construction while
/// supporting optional shortcut hints, danger tint, nested submenus, checkmarks,
/// disabled state, Apple 7-color tag dots row, two-tone icon accents, and top quick-action tiles.
/// </summary>
public sealed record ContextMenuEntry(
    string Label,
    string? IconPath,
    Action OnClick,
    bool IsDanger = false,
    bool IsSeparator = false,
    string? Shortcut = null,
    IReadOnlyList<ContextMenuEntry>? SubMenuItems = null,
    bool IsDisabled = false,
    bool IsChecked = false,
    bool IsTagDotsRow = false,
    IReadOnlyList<string>? ActiveTagColors = null,
    Action<FileTag>? OnTagToggle = null,
    string? AccentIconPath = null,
    bool IsQuickAction = false,
    string? IconBase64 = null,
    IReadOnlyList<string>? IconBase64Group = null,
    bool IconGroupHasMore = false,
    string? IconFilePath = null,
    ImageSource? IconImageSource = null,
    string? IconColor = null)
{
    public static ContextMenuEntry Separator()
        => new(string.Empty, null, () => { }, IsSeparator: true);

    public static ContextMenuEntry TagDotsRow(
        IReadOnlyList<string>? activeTagColors,
        Action<FileTag> onTagToggle)
        => new(string.Empty, null, () => { }, IsTagDotsRow: true, ActiveTagColors: activeTagColors, OnTagToggle: onTagToggle);
}

/// <summary>
/// Translucent frosted-glass context menu matching ComponentStyles.axaml / ContextMenuView.axaml.
/// Only semantically meaningful items carry Fluent icons per AGENTS.md.
/// Supports right-aligned shortcut hints, danger tint, nested submenus, quick-action tile row,
/// continuous right-click reopening, MenuTwoToneIcons rendering, and Apple 7-color Finder tag dots row.
/// </summary>
public sealed class AwContextMenuView : global::AwAUI.UI.Component
{
    private const string StyleSheetName = "macexplorer.context-menu";
    private const string SubmenuChevronPath =
        "M1.074 0.19L4.824 4.065A0.625 0.625 0 0 1 4.824 4.935L1.074 8.81A0.625 0.625 0 0 1 0.176 7.94L3.505 4.5L0.176 1.06A0.625 0.625 0 0 1 1.074 0.19Z";
    private const float BaseMinMenuWidth = 190f;
    private const float EstimatedMenuWidth = 232f;
    private const float ViewportMargin = 16f;
    internal const float QuickRowHeight = 56f; // 8px top + 44px tile + 4px bottom
    internal const float MenuRowHeight = 31f;
    internal const float SeparatorHeight = 9f; // 4px top + 1px line + 4px bottom
    internal const float OuterVerticalPadding = 12f; // 6px top + 6px bottom
    internal const byte NativeLightTintAlpha = 36;
    internal const byte NativeDarkTintAlpha = 84;
    internal const float GlassRimThickness = 0.5f;
    private static bool _stylesRegistered;
    private static readonly Dictionary<string, ImageSource> ChevronCache = new(StringComparer.Ordinal);
    private static readonly BoundedLruDictionary<string, ImageSource> Base64IconCache = new(256, StringComparer.Ordinal);
    private static readonly BoundedLruDictionary<string, ImageSource> FileIconCache = new(128, StringComparer.Ordinal);

    public IReadOnlyList<ContextMenuEntry> Items { get; set; } = [];
    public float X { get; set; }
    public float Y { get; set; }
    public Action? OnDismiss { get; set; }
    public Action<global::AwAUI.Point>? OnRightClickElsewhere { get; set; }
    public bool IsNativePopupHost { get; set; }
    public bool IsSubmenuWindow { get; set; }
    public int SubmenuDepth { get; set; }
    public float NativeShadowMargin { get; set; } = 0f;
    public Action<int, global::AwAUI.Rect, IReadOnlyList<ContextMenuEntry>>? OnSubmenuOpenRequested { get; set; }
    public Action? OnSubmenuCloseRequested { get; set; }
    public Action<float, float>? OnMeasuredSizeChanged { get; set; }

    private readonly List<int> _openSubmenuPath = [];
    private readonly Ref<Element> _menuSurfaceRef = new();
    private readonly Ref<Element> _menuRootRef = new();
    private readonly Dictionary<string, Ref<Element>> _focusableRowRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MenuFocusTarget> _focusTargets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<MenuFocusTarget>> _focusScopes = new(StringComparer.Ordinal);
    private string? _focusedKey;
    private string? _defaultFocusKey;
    private bool _keyboardFocusVisible;
    private object? _previousFocus;
    private bool _focusRestored;
    private bool _needsInitialFocus;
    private bool _pendingFocusAfterBuild;
    private int _focusRequestVersion;
    private bool _pendingSizeReport;
    private float _lastReportedW;
    private float _lastReportedH;
    private global::AwAUI.Graphics.Bitmap? _nativeBackdropBitmap;
    private global::AwAUI.Rect _nativeBackdropOverlapRect;
    private int _nativeBackdropVersion;
    private readonly Action<bool> _themeHandler;

    internal string? FocusedKeyForTest => _focusedKey;
    internal bool KeyboardFocusVisibleForTest => _keyboardFocusVisible;
    internal IReadOnlyList<int> OpenSubmenuPathForTest => _openSubmenuPath;
    internal Func<object?>? CaptureFocusForTest { get; set; }
    internal Action<object?>? RestoreFocusForTest { get; set; }

    public void SetNativeBackdrop(global::AwAUI.Graphics.Bitmap? bitmap, global::AwAUI.Rect localOverlapRect)
    {
        if (!ReferenceEquals(_nativeBackdropBitmap, bitmap))
        {
            _nativeBackdropBitmap?.Dispose();
            _nativeBackdropBitmap = bitmap;
        }
        _nativeBackdropOverlapRect = localOverlapRect;
        _nativeBackdropVersion++;
        if (IsMounted)
        {
            RequestFocusAfterBuild();
            Invalidate();
        }
    }

    public void ReplaceItems(IReadOnlyList<ContextMenuEntry> items, bool resetSubmenu = true)
    {
        Items = items;
        _lastReportedW = 0f;
        _lastReportedH = 0f;
        if (resetSubmenu)
        {
            _openSubmenuPath.Clear();
            _focusedKey = null;
            _keyboardFocusVisible = false;
        }
        if (IsMounted)
        {
            RequestFocusAfterBuild();
            Invalidate();
        }
    }

    public AwContextMenuView()
    {
        _themeHandler = _ =>
        {
            if (IsMounted)
            {
                RequestFocusAfterBuild();
                Invalidate();
            }
        };
    }

    protected override void OnMount()
    {
        base.OnMount();
        ThemeStylesheet.Changed += _themeHandler;
        if (IsNativePopupHost && Root?.Host != null)
            Root.Host.ClearColor = global::AwAUI.Color.Transparent;
        _previousFocus = CaptureFocusForTest != null
            ? CaptureFocusForTest()
            : Root?.FocusManager.FocusedElement;
        _focusRestored = false;
        _needsInitialFocus = true;
        _pendingFocusAfterBuild = false;
        _keyboardFocusVisible = false;
        _focusedKey ??= _defaultFocusKey;
        if (IsMounted && _focusedKey != null)
        {
            _needsInitialFocus = false;
            ScheduleFocusKey(_focusedKey);
        }
    }

    protected override void OnUnmount()
    {
        CancelPendingFocus();
        ThemeStylesheet.Changed -= _themeHandler;
        if (!_focusRestored)
        {
            _focusRestored = true;
            RestoreFocusAfterDismiss(_previousFocus);
        }
        _previousFocus = null;
        _nativeBackdropBitmap?.Dispose();
        _nativeBackdropBitmap = null;
        _nativeBackdropOverlapRect = default;
        base.OnUnmount();
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component next)
        => next is AwContextMenuView;

    protected override bool PropsEqual(global::AwAUI.UI.Component next)
    {
        if (next is not AwContextMenuView o) return false;
        return MathF.Abs(X - o.X) < 0.5f
            && MathF.Abs(Y - o.Y) < 0.5f
            && IsNativePopupHost == o.IsNativePopupHost
            && IsSubmenuWindow == o.IsSubmenuWindow
            && SubmenuDepth == o.SubmenuDepth
            && MathF.Abs(NativeShadowMargin - o.NativeShadowMargin) < 0.1f
            && ReferenceEquals(Items, o.Items);
    }

    protected override void AdoptProps(global::AwAUI.UI.Component next)
    {
        if (next is not AwContextMenuView o) return;
        var posChanged = MathF.Abs(X - o.X) >= 0.5f || MathF.Abs(Y - o.Y) >= 0.5f;
        var itemsChanged = !ReferenceEquals(Items, o.Items);
        X = o.X;
        Y = o.Y;
        Items = o.Items;
        OnDismiss = o.OnDismiss;
        OnRightClickElsewhere = o.OnRightClickElsewhere;
        IsNativePopupHost = o.IsNativePopupHost;
        IsSubmenuWindow = o.IsSubmenuWindow;
        SubmenuDepth = o.SubmenuDepth;
        NativeShadowMargin = o.NativeShadowMargin;
        OnSubmenuOpenRequested = o.OnSubmenuOpenRequested;
        OnSubmenuCloseRequested = o.OnSubmenuCloseRequested;
        OnMeasuredSizeChanged = o.OnMeasuredSizeChanged;
        if (posChanged || itemsChanged)
        {
            _openSubmenuPath.Clear();
            if (itemsChanged)
                _focusedKey = null;
            _keyboardFocusVisible = false;
            _lastReportedW = 0f;
            _lastReportedH = 0f;
            if (IsMounted)
                RequestFocusAfterBuild();
        }
        if (IsMounted) Invalidate();
    }

    static AwContextMenuView()
    {
        EnsureStyles();
    }

    internal const string MenuStyleSheetCss = """
.ctx-menu-host {
  position: relative;
  overflow: visible;
}
.ctx-menu-surface {
  position: relative;
  z-index: 3;
  min-width: 190px;
  max-width: 320px;
  padding: 6px;
  border-radius: 10px;
  background: transparent;
  border: none;
  backdrop-filter: none;
  display: flex;
  flex-direction: column;
  gap: 0;
  box-sizing: border-box;
  overflow: visible;
}
.ctx-quick-row {
  display: grid;
  align-items: center;
  justify-items: center;
  padding: 8px 4px 4px 4px;
  gap: 0;
  margin: 0;
  box-sizing: border-box;
}
.ctx-quick-surface {
  width: 44px;
  height: 44px;
  border-radius: 6px;
  background: transparent;
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 2px;
  margin: 0;
  cursor: pointer;
  outline: none;
  box-sizing: border-box;
  transition: background-color 90ms ease, box-shadow 90ms ease;
}
.ctx-quick-surface:hover,
.ctx-menu-surface.keyboard-focus .ctx-quick-surface:focus-visible,
.ctx-menu-surface.keyboard-focus .ctx-quick-surface:focus {
  background: var(--sidebar-hover-bg);
  box-shadow: var(--sidebar-hover-outline);
  outline: none;
}
.ctx-quick-surface.disabled {
  opacity: 0.45;
  cursor: default;
}
.ctx-quick-surface.disabled:hover {
  background: transparent;
  box-shadow: none;
}
.ctx-quick-label {
  font-size: var(--font-size-meta);
  line-height: 1.15;
  color: var(--text-secondary);
  white-space: nowrap;
}
.ctx-quick-surface.danger .ctx-quick-label {
  color: var(--danger);
}
.ctx-menu-row {
  position: relative;
  height: 31px;
  min-height: 31px;
  max-height: 31px;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 8px;
  padding: 0 10px;
  border-radius: 8px;
  font-size: 13px;
  line-height: 18px;
  color: var(--text-primary);
  background: transparent;
  cursor: pointer;
  outline: none;
  white-space: nowrap;
  box-sizing: border-box;
  transition: background-color 90ms ease, box-shadow 90ms ease;
}
.ctx-menu-row:hover,
.ctx-menu-row.submenu-open,
.ctx-menu-surface.keyboard-focus .ctx-menu-row:focus-visible,
.ctx-menu-surface.keyboard-focus .ctx-menu-row:focus {
  background: var(--sidebar-hover-bg);
  box-shadow: var(--sidebar-hover-outline);
  outline: none;
}
.ctx-menu-row.danger {
  color: var(--danger);
}
.ctx-menu-row.danger:hover,
.ctx-menu-surface.keyboard-focus .ctx-menu-row.danger:focus-visible,
.ctx-menu-surface.keyboard-focus .ctx-menu-row.danger:focus {
  background: var(--git-danger-bg);
  box-shadow: none;
}
.ctx-menu-row.disabled {
  opacity: 0.45;
  cursor: default;
}
.ctx-menu-row.disabled:hover {
  background: transparent;
  box-shadow: none;
}
.ctx-menu-icon-slot {
  min-width: 18px;
  height: 18px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
}
.ctx-menu-shortcut {
  margin-left: auto;
  padding-left: 20px;
  font-family: var(--font-shortcut);
  font-size: 13px;
  line-height: 18px;
  letter-spacing: 0.4px;
  color: var(--text-muted);
  white-space: nowrap;
  flex-shrink: 0;
}
.ctx-menu-sep {
  height: 1px;
  background: rgba(15, 23, 42, 0.08);
  margin: 4px 6px;
  flex-shrink: 0;
}
.ctx-menu-surface.dark .ctx-menu-sep {
  background: rgba(255, 255, 255, 0.10);
}
.ctx-tag-row {
  height: 31px;
  min-height: 31px;
  max-height: 31px;
  display: flex;
  flex-direction: row;
  align-items: center;
  justify-content: space-between;
  padding: 0 10px;
  gap: 6px;
  box-sizing: border-box;
}
.ctx-tag-dot {
  width: 15px;
  height: 15px;
  border-radius: 999px;
  cursor: pointer;
  display: flex;
  align-items: center;
  justify-content: center;
  transition: transform 100ms ease, box-shadow 100ms ease;
}
.ctx-tag-dot:hover {
  transform: scale(1.18);
}
""";

    internal static void EnsureStyles()
    {
        if (_stylesRegistered) return;
        _stylesRegistered = true;
        AppStyleSheets.RegisterOrUpdate(MenuStyleSheetCss, StyleSheetName);
    }

    private static (List<ContextMenuEntry> QuickActions, List<ContextMenuEntry> StandardItems) PartitionAndCleanItems(
        IReadOnlyList<ContextMenuEntry> items,
        bool isSubmenu)
    {
        var quick = new List<ContextMenuEntry>();
        var rawStandard = new List<ContextMenuEntry>(items.Count);

        for (var i = 0; i < items.Count; i++)
        {
            var entry = items[i];
            if (!isSubmenu && entry.IsQuickAction && !entry.IsSeparator && !entry.IsTagDotsRow)
                quick.Add(entry);
            else
                rawStandard.Add(entry);
        }

        // Strip leading, trailing, and consecutive separators (matches FileListView.axaml.cs)
        var standard = new List<ContextMenuEntry>(rawStandard.Count);
        for (var i = 0; i < rawStandard.Count; i++)
        {
            var entry = rawStandard[i];
            if (entry.IsSeparator && (standard.Count == 0 || standard[^1].IsSeparator))
                continue;
            standard.Add(entry);
        }
        if (standard.Count > 0 && standard[^1].IsSeparator)
            standard.RemoveAt(standard.Count - 1);

        return (quick, standard);
    }

    public static (float Width, float Height) EstimateMenuDimensions(
        IReadOnlyList<ContextMenuEntry> items,
        bool isSubmenu = false)
    {
        var (quick, standard) = PartitionAndCleanItems(items, isSubmenu);
        var hasIcon = MenuHasAnyLeadingIcon(standard);
        var maxRowW = BaseMinMenuWidth;
        if (quick.Count > 0)
            maxRowW = MathF.Max(maxRowW, quick.Count * 44f + 20f);

        for (var i = 0; i < standard.Count; i++)
        {
            var e = standard[i];
            if (e.IsSeparator || e.IsTagDotsRow) continue;
            var w = 20f + 12f; // outer pad (6*2) + row pad (10*2)
            if (hasIcon) w += 26f; // 18px icon + 8px gap
            if (e.IconBase64Group is { Count: > 1 } grp)
                w += (Math.Min(3, grp.Count) - 1) * 18f + (e.IconGroupHasMore ? 14f : 0f);
            else if (e.IconBase64Group is { Count: 1 } && e.IconGroupHasMore)
                w += 14f;
            foreach (var ch in e.Label)
                w += ch >= '\u2E80' ? 13.5f : (ch == ' ' ? 4f : 7.5f);
            if (e.SubMenuItems is { Count: > 0 }) w += 22f;
            else if (!string.IsNullOrEmpty(e.Shortcut)) w += 24f + e.Shortcut.Length * 11f;
            if (w > maxRowW) maxRowW = w;
        }

        var width = Math.Clamp(MathF.Ceiling(maxRowW), BaseMinMenuWidth, 320f);
        var h = OuterVerticalPadding; // top + bottom padding (6+6)
        if (quick.Count > 0)
            h += QuickRowHeight + (standard.Count > 0 ? SeparatorHeight : 0f);
        for (var i = 0; i < standard.Count; i++)
            h += standard[i].IsSeparator ? SeparatorHeight : MenuRowHeight;
        return (width, MathF.Max(42f, MathF.Ceiling(h)));
    }

    private static float EstimateMenuHeight(IReadOnlyList<ContextMenuEntry> items)
        => EstimateMenuDimensions(items, isSubmenu: false).Height;

    /// <summary>
    /// 190px is only the shared minimum for compact file menus. Real Open With roots/submenus
    /// (and any other long-label menu) must grow with their content instead of being hard-limited
    /// to 190px; the inline max-width:none override then lets measured content exceed 320px too.
    /// </summary>
    internal static float ComputeMenuMinWidth(IReadOnlyList<ContextMenuEntry> items, bool isSubmenu)
        => MathF.Max(BaseMinMenuWidth, EstimateMenuDimensions(items, isSubmenu).Width);

    internal bool TryGetMeasuredSurfaceSize(out float width, out float height)
    {
        var rect = _menuSurfaceRef.Current?.GetBoundingClientRect() ?? default;
        if (rect.Width > 10f && rect.Height > 10f)
        {
            width = rect.Width;
            height = rect.Height;
            _lastReportedW = width;
            _lastReportedH = height;
            return true;
        }
        width = 0f;
        height = 0f;
        return false;
    }

    private void ScheduleSizeReport()
    {
        if (!IsNativePopupHost || OnMeasuredSizeChanged == null || _pendingSizeReport) return;
        _pendingSizeReport = true;
        global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _pendingSizeReport = false;
            if (!IsMounted || !IsNativePopupHost || OnMeasuredSizeChanged == null) return;
            var rect = _menuSurfaceRef.Current?.GetBoundingClientRect() ?? default;
            if (rect.Width > 10f && rect.Height > 10f
                && (MathF.Abs(rect.Width - _lastReportedW) > 1f || MathF.Abs(rect.Height - _lastReportedH) > 1f))
            {
                _lastReportedW = rect.Width;
                _lastReportedH = rect.Height;
                OnMeasuredSizeChanged(rect.Width, rect.Height);
            }
        }, global::Avalonia.Threading.DispatcherPriority.Loaded);
    }

    internal static bool MenuHasAnyLeadingIcon(IReadOnlyList<ContextMenuEntry> items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            var entry = items[i];
            if (entry.IsSeparator || entry.IsTagDotsRow) continue;
            if (entry.IsChecked
                || !string.IsNullOrEmpty(entry.IconPath)
                || !string.IsNullOrWhiteSpace(entry.IconBase64)
                || entry.IconBase64Group is { Count: > 0 }
                || !string.IsNullOrWhiteSpace(entry.IconFilePath)
                || entry.IconImageSource != null)
                return true;
        }
        return false;
    }

    internal static ImageSource? TryDecodeBase64Icon(string? iconBase64)
    {
        if (string.IsNullOrWhiteSpace(iconBase64)) return null;
        var comma = iconBase64.IndexOf(',');
        var payload = iconBase64.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0
            ? iconBase64[(comma + 1)..]
            : iconBase64;
        if (payload.Length == 0 || payload.Length > 2 * 1024 * 1024) return null;
        if (Base64IconCache.TryGetValue(payload, out var cached))
            return cached;
        try
        {
            var bytes = Convert.FromBase64String(payload);
            if (bytes.Length == 0) return null;
            var key = $"ctxb64:{payload.Length}:{payload.GetHashCode(StringComparison.Ordinal)}";
            var src = ImageSource.FromBytes(bytes, key);
            Base64IconCache.Set(payload, src);
            return src;
        }
        catch
        {
            return null;
        }
    }

    internal static ImageSource? TryLoadFileIcon(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length <= 0 || info.Length > 4 * 1024 * 1024) return null;
            var cacheKey = $"{filePath}|{info.LastWriteTimeUtc.Ticks}";
            if (FileIconCache.TryGetValue(cacheKey, out var cached))
                return cached;

            ImageSource src;
            if (string.Equals(info.Extension, ".svg", StringComparison.OrdinalIgnoreCase))
            {
                var svg = File.ReadAllText(filePath);
                src = ImageSource.FromSvg(global::AwAUI.Svg.SvgDocument.Parse(svg));
            }
            else
            {
                var bytes = File.ReadAllBytes(filePath);
                if (bytes.Length > PluginIconOptimizer.MaxMenuIconBytes
                    && PluginIconOptimizer.TryDownsampleToLimit(bytes, PluginIconOptimizer.MaxMenuIconBytes, out var optimized, info.Extension))
                {
                    bytes = optimized;
                }
                src = ImageSource.FromBytes(bytes, $"ctxfile:{cacheKey}");
            }
            FileIconCache.Set(cacheKey, src);
            return src;
        }
        catch
        {
            return null;
        }
    }

    private static Image CreateSubmenuChevron(string color)
    {
        if (!ChevronCache.TryGetValue(color, out var source))
        {
            var svg = $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"5\" height=\"9\" viewBox=\"0 0 5 9\"><path d=\"{SubmenuChevronPath}\" fill=\"{color}\"/></svg>";
            source = ImageSource.FromSvg(global::AwAUI.Svg.SvgDocument.Parse(svg));
            ChevronCache[color] = source;
        }

        return new Image
        {
            Source = source,
            Width = 5,
            Height = 9,
            Style = "width:5px;height:9px;flex-shrink:0;"
        };
    }

    protected override Node Build()
    {
        ResetFocusGraph();
        var dark = ThemeStylesheet.IsDark;
        if (IsNativePopupHost)
        {
            var m = MathF.Max(0f, NativeShadowMargin);
            var nativeRoot = new Div
            {
                Style = m <= 0f
                    ? "position:relative;width:100%;height:100%;background:transparent;border-radius:10px;overflow:hidden;"
                    : "position:relative;width:100%;height:100%;background:transparent;overflow:hidden;"
            };
            var nativeMenuHost = BuildMenuSurface(Items, dark, isSubmenu: IsSubmenuWindow, depth: 0, openSubmenuLeft: false);
            nativeMenuHost.Ref = _menuRootRef;
            nativeMenuHost.TabIndex = 0;
            nativeMenuHost.Style = $"position:absolute;left:{m:0.#}px;top:{m:0.#}px;overflow:visible;";
            nativeMenuHost.OnKeyDown = HandleMenuKeyDown;
            nativeRoot.Children.Add(nativeMenuHost);
            EnsureInitialFocusKey();
            ScheduleInitialFocusIfPending();
            SchedulePendingFocusAfterBuild();
            ScheduleSizeReport();
            return nativeRoot;
        }

        var vp = Root?.ViewportSize ?? default;
        var vpW = vp.Width > 0 ? vp.Width : 1280f;
        var vpH = vp.Height > 0 ? vp.Height : 800f;

        var (estW, estH) = EstimateMenuDimensions(Items, isSubmenu: false);
        var maxLeft = Math.Max(ViewportMargin, vpW - estW - ViewportMargin);
        var maxTop = Math.Max(ViewportMargin, vpH - estH - ViewportMargin);
        var clampedX = Math.Clamp(X, ViewportMargin, maxLeft);
        var clampedY = Math.Clamp(Y, ViewportMargin, maxTop);
        var openSubmenuLeft = clampedX + estW + 210f > vpW;

        var menuHost = BuildMenuSurface(Items, dark, isSubmenu: false, depth: 0, openSubmenuLeft: openSubmenuLeft);
        menuHost.Ref = _menuRootRef;
        menuHost.TabIndex = 0;
        menuHost.Style = $"position:fixed;left:{clampedX:0.#}px;top:{clampedY:0.#}px;z-index:701;overflow:visible;";
        menuHost.OnKeyDown = HandleMenuKeyDown;
        menuHost.Children.Add(new LightDismissWatcher
        {
            Key = "ctx-menu-dismiss",
            SurfaceGetter = () => _menuRootRef.Current,
            OnOutsideRightPointerDown = e => HandleRightClickElsewhere(e.Position),
            OnDismiss = DismissWithoutRestore,
            DismissOnEscape = false,
            OnKeyDown = ke =>
            {
                if (ke.DefaultPrevented || ke.IsPropagationStopped) return;
                if (ke.Modifiers != global::AwAUI.Platform.KeyModifiers.None) return;
                if (!string.Equals(NormalizeMenuKey(ke), "Escape", StringComparison.Ordinal)) return;
                ke.PreventDefault();
                ke.StopPropagation();
                HandleMenuEscape();
            }
        });
        EnsureInitialFocusKey();
        ScheduleInitialFocusIfPending();
        SchedulePendingFocusAfterBuild();
        return menuHost;
    }

    private int GetOpenSubmenuIndex(int depth)
        => depth >= 0 && depth < _openSubmenuPath.Count ? _openSubmenuPath[depth] : -1;

    private bool SetOpenSubmenuIndex(int depth, int index)
    {
        var current = GetOpenSubmenuIndex(depth);
        if (current == index && (index < 0 || _openSubmenuPath.Count == depth + 1))
            return false;

        if (_openSubmenuPath.Count > depth)
            _openSubmenuPath.RemoveRange(depth, _openSubmenuPath.Count - depth);
        if (index >= 0)
            _openSubmenuPath.Add(index);
        return true;
    }

    private Div BuildMenuSurface(
        IReadOnlyList<ContextMenuEntry> items,
        bool dark,
        bool isSubmenu,
        int depth,
        bool openSubmenuLeft,
        IReadOnlyList<int>? menuPath = null,
        string? scopeId = null)
    {
        var parentMenuPath = menuPath ?? [];
        var currentScopeId = scopeId ?? "root";
        if (!_focusScopes.ContainsKey(currentScopeId))
            _focusScopes[currentScopeId] = [];
        var (quickActions, standardItems) = PartitionAndCleanItems(items, isSubmenu);
        var reserveIconSlot = MenuHasAnyLeadingIcon(standardItems);
        var minWidth = ComputeMenuMinWidth(items, isSubmenu);

        var host = new Div
        {
            Class = "ctx-menu-host",
            Style = "overflow:visible;"
        };
        // Frosted glass + outer shadow as absolute sibling behind menu so open submenus at z-index 702 are NEVER clipped.
        if (IsNativePopupHost)
        {
            // Over overlapping pixels of our main window, draw the exact Avalonia frosted-glass
            // backdrop slice (sigma 6/8 + #66FFFFFF/#CC30302F) on Frame 1; over any region
            // extending outside the main window, keep a light translucent tint so macOS
            // NSVisualEffectMaterialHUDWindow behind-window blur shows through cleanly.
            host.Children.Add(new DrawingSurface
            {
                Style = "position:absolute;inset:0;width:100%;height:100%;pointer-events:none;z-index:0;",
                ClipToBounds = false,
                PaintVersion = _nativeBackdropVersion * 3 + (dark ? 1 : 0),
                Draw = ctx =>
                {
                    var box = ctx.ContentBox;
                    if (box.Width <= 0.5f || box.Height <= 0.5f) return;
                    var dc = ctx.DrawingContext;
                    var rect = new global::AwAUI.Rect(0f, 0f, box.Width, box.Height);
                    var shape = new global::AwAUI.RoundRect(rect, 10f);
                    var exteriorTint = dark
                        ? global::AwAUI.Color.FromRgba(48, 48, 47, NativeDarkTintAlpha)
                        : global::AwAUI.Color.FromRgba(255, 255, 255, NativeLightTintAlpha);

                    dc.Save();
                    dc.ClipRoundRect(in shape, true);

                    var backdropBmp = _nativeBackdropBitmap;
                    var overlap = _nativeBackdropOverlapRect;
                    if (backdropBmp != null && !backdropBmp.IsDisposed && overlap.Width > 0.5f && overlap.Height > 0.5f)
                    {
                        dc.DrawImage(backdropBmp, overlap, global::AwAUI.Graphics.ImageSampling.Linear, 1f);

                        var ovLeft = Math.Clamp(overlap.Left, 0f, box.Width);
                        var ovTop = Math.Clamp(overlap.Top, 0f, box.Height);
                        var ovRight = Math.Clamp(overlap.Right, ovLeft, box.Width);
                        var ovBottom = Math.Clamp(overlap.Bottom, ovTop, box.Height);
                        var clampedOverlap = new global::AwAUI.Rect(ovLeft, ovTop, ovRight - ovLeft, ovBottom - ovTop);

                        if (clampedOverlap.Width > 0.5f && clampedOverlap.Height > 0.5f)
                        {
                            var overlapTint = dark
                                ? global::AwAUI.Color.FromRgba(48, 48, 47, 204)    // Dark PopupGlassColor #CC30302F
                                : global::AwAUI.Color.FromRgba(255, 255, 255, 102); // Light PopupGlassColor #66FFFFFF
                            dc.FillRect(clampedOverlap, overlapTint);
                        }

                        // Tint only exterior overhang strips outside clampedOverlap (zero double-tinting).
                        if (ovTop > 0.01f)
                            dc.FillRect(new global::AwAUI.Rect(0f, 0f, box.Width, ovTop), exteriorTint);
                        if (box.Height - ovBottom > 0.01f)
                            dc.FillRect(new global::AwAUI.Rect(0f, ovBottom, box.Width, box.Height - ovBottom), exteriorTint);
                        if (ovLeft > 0.01f && ovBottom > ovTop)
                            dc.FillRect(new global::AwAUI.Rect(0f, ovTop, ovLeft, ovBottom - ovTop), exteriorTint);
                        if (box.Width - ovRight > 0.01f && ovBottom > ovTop)
                            dc.FillRect(new global::AwAUI.Rect(ovRight, ovTop, box.Width - ovRight, ovBottom - ovTop), exteriorTint);
                    }
                    else
                    {
                        dc.FillRect(rect, exteriorTint);
                    }

                    dc.Restore();

                    var rim = dark
                        ? global::AwAUI.Color.FromRgba(255, 255, 255, 26)
                        : global::AwAUI.Color.FromRgba(255, 255, 255, 128);
                    const float rimThickness = GlassRimThickness;
                    var half = rimThickness * 0.5f;
                    var rimRect = new global::AwAUI.Rect(half, half, Math.Max(0f, box.Width - rimThickness), Math.Max(0f, box.Height - rimThickness));
                    var rimShape = new global::AwAUI.RoundRect(rimRect, Math.Max(0f, 10f - half));
                    dc.StrokeRoundRect(in rimShape, rim, new global::AwAUI.Graphics.Stroke(rimThickness));
                }
            });
        }
        else
        {
            host.Children.Add(new AwBackdropGlassSurface
            {
                CornerRadius = 10f,
                IsPopupGlass = true,
                ForceLiveBlur = true,
                BlurRadius = dark ? 24f : 18f,
                OuterShadow = ShadowPreset.PopupGlass,
                RimThickness = GlassRimThickness,
                InlineStyle = "position:absolute;inset:0;width:100%;height:100%;pointer-events:none;z-index:0;"
            });
        }

        var menuClass = dark ? "ctx-menu-surface dark" : "ctx-menu-surface";
        if (_keyboardFocusVisible)
            menuClass += " keyboard-focus";

        var menu = new Div
        {
            Ref = IsNativePopupHost ? _menuSurfaceRef : null,
            Class = menuClass,
            Style = minWidth > BaseMinMenuWidth
                ? $"min-width:{minWidth:0.#}px;max-width:none;"
                : string.Empty,
            OnClick = e => e.StopPropagation(),
            OnPointerDown = e =>
            {
                if (e.Button == global::AwAUI.Platform.PointerButtons.Right)
                {
                    e.StopPropagation();
                    HandleRightClickElsewhere(e.Position);
                }
            }
        };

        if (quickActions.Count > 0)
        {
            var quickRow = new Div
            {
                Class = "ctx-quick-row",
                Style = $"grid-template-columns:repeat({quickActions.Count}, minmax(44px, 1fr));"
            };

            for (var q = 0; q < quickActions.Count; q++)
            {
                var qa = quickActions[q];
                var qCls = "ctx-quick-surface";
                if (qa.IsDanger) qCls += " danger";
                if (qa.IsDisabled) qCls += " disabled";

                Ref<Element>? tileRef = null;
                MenuFocusTarget? target = null;
                if (!qa.IsDisabled)
                {
                    tileRef = new Ref<Element>();
                    target = RegisterFocusTarget(qa, tileRef, $"q:{q}", currentScopeId, [], depth);
                }
                var quickTarget = target;
                var tile = new Div
                {
                    Ref = tileRef,
                    TabIndex = qa.IsDisabled ? -1 : 0,
                    Class = qCls,
                    OnFocus = quickTarget != null ? _ => _focusedKey = quickTarget.Key : null,
                    OnPointerEnter = quickTarget != null ? _ =>
                    {
                        _focusedKey = quickTarget.Key;
                        ClearKeyboardFocusVisible();
                    } : null,
                    OnKeyDown = quickTarget != null ? ke => HandleRowKeyDown(ke, quickTarget) : null,
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        if (qa.IsDisabled) return;
                        if (quickTarget != null) _focusedKey = quickTarget.Key;
                        ActivateEntry(qa);
                    }
                };
                tile.Attributes["title"] = string.IsNullOrEmpty(qa.Shortcut)
                    ? qa.Label
                    : $"{qa.Label} {qa.Shortcut}";
                tile.Attributes["role"] = "menuitem";
                tile.Attributes["aria-label"] = qa.Label;
                tile.Attributes["aria-disabled"] = qa.IsDisabled ? "true" : "false";

                if (!string.IsNullOrEmpty(qa.IconPath))
                {
                    var dangerHex = dark ? "#FF8D94" : "#BF3B43";
                    var primaryHex = qa.IsDanger ? dangerHex : (dark ? "#ECEEF2" : "#1D1D1F");
                    var accentHex = qa.IsDanger ? dangerHex : (dark ? "#59DBFE" : "#0284C7");
                    tile.Children.Add(FluentIcon.CreateMenuIcon(
                        qa.IconPath,
                        qa.AccentIconPath,
                        twoToneSize: 17,
                        monoSize: 14,
                        primaryColor: primaryHex,
                        accentColor: accentHex));
                }

                tile.Children.Add(new Span(qa.Label) { Class = "ctx-quick-label" });
                quickRow.Children.Add(tile);
            }

            menu.Children.Add(quickRow);
            if (standardItems.Count > 0)
                menu.Children.Add(new Div { Class = "ctx-menu-sep" });
        }

        for (var i = 0; i < standardItems.Count; i++)
        {
            var item = standardItems[i];
            var idx = i;

            if (item.IsSeparator)
            {
                menu.Children.Add(new Div { Class = "ctx-menu-sep" });
                continue;
            }

            if (item.IsTagDotsRow)
            {
                menu.Children.Add(BuildTagDotsRow(item, dark));
                continue;
            }

            var hasSubmenu = item.SubMenuItems is { Count: > 0 };
            var isSubmenuOpen = GetOpenSubmenuIndex(depth) == idx && item.SubMenuItems != null;
            var cls = "ctx-menu-row";
            if (item.IsDanger) cls += " danger";
            if (item.IsDisabled) cls += " disabled";
            if (isSubmenuOpen) cls += " submenu-open";

            var rowPath = AppendMenuPath(parentMenuPath, idx);
            var rowKey = RowKey(rowPath);
            Ref<Element>? rowRef = null;
            MenuFocusTarget? focusTarget = null;
            if (!item.IsDisabled)
            {
                rowRef = new Ref<Element>();
                focusTarget = RegisterFocusTarget(item, rowRef, rowKey, currentScopeId, rowPath, depth);
            }
            var rowTarget = focusTarget;
            var row = new Div
            {
                Ref = rowRef,
                TabIndex = item.IsDisabled ? -1 : 0,
                Class = cls,
                OnFocus = rowTarget != null ? _ => _focusedKey = rowTarget.Key : null,
                OnKeyDown = rowTarget != null ? ke => HandleRowKeyDown(ke, rowTarget) : null,
                OnPointerEnter = e =>
                {
                    if (rowTarget != null) _focusedKey = rowTarget.Key;
                    var clearedKeyboardFocus = ClearKeyboardFocusVisible(invalidate: false);
                    var target = hasSubmenu && !item.IsDisabled ? idx : -1;
                    if (SetOpenSubmenuIndex(depth, target))
                    {
                        if (IsNativePopupHost)
                        {
                            if (target >= 0 && item.SubMenuItems != null)
                                OnSubmenuOpenRequested?.Invoke(target, e.CurrentTarget?.GetBoundingClientRect() ?? default, item.SubMenuItems);
                            else
                                OnSubmenuCloseRequested?.Invoke();
                        }
                        RequestFocusAfterBuild();
                        Invalidate();
                    }
                    else if (clearedKeyboardFocus && IsMounted)
                    {
                        RequestFocusAfterBuild();
                        Invalidate();
                    }
                },
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (item.IsDisabled) return;
                    if (rowTarget != null) _focusedKey = rowTarget.Key;
                    if (hasSubmenu)
                    {
                        var nextOpen = GetOpenSubmenuIndex(depth) == idx ? -1 : idx;
                        SetOpenSubmenuIndex(depth, nextOpen);
                        if (IsNativePopupHost)
                        {
                            if (nextOpen >= 0 && item.SubMenuItems != null)
                                OnSubmenuOpenRequested?.Invoke(nextOpen, e.CurrentTarget?.GetBoundingClientRect() ?? default, item.SubMenuItems);
                            else
                                OnSubmenuCloseRequested?.Invoke();
                        }
                        RequestFocusAfterBuild();
                        Invalidate();
                        return;
                    }
                    ActivateEntry(item);
                }
            };
            row.Attributes["role"] = item.IsChecked ? "menuitemcheckbox" : "menuitem";
            row.Attributes["aria-label"] = string.IsNullOrEmpty(item.Shortcut)
                ? item.Label
                : $"{item.Label} {NormalizeShortcutText(item.Shortcut)}";
            row.Attributes["aria-disabled"] = item.IsDisabled ? "true" : "false";
            if (item.IsChecked)
                row.Attributes["aria-checked"] = "true";
            if (hasSubmenu)
            {
                row.Attributes["aria-haspopup"] = "menu";
                row.Attributes["aria-expanded"] = isSubmenuOpen ? "true" : "false";
            }

            // Leading fixed icon slot matching Views/FileListView.axaml.cs:1199-1215 & 1417-1445
            var dangerHex = dark ? "#FF8D94" : "#BF3B43";
            if (item.IsChecked)
            {
                var slot = new Div { Class = "ctx-menu-icon-slot" };
                slot.Children.Add(FluentIcon.Create(
                    MacExplorer.Assets.Icons.Checkmark,
                    14,
                    item.IsDanger ? dangerHex : (dark ? "#8AB4FF" : "#2463D4")));
                row.Children.Add(slot);
            }
            else if (TryBuildIconGroupNode(item, dark) is { } iconGroupNode)
            {
                row.Children.Add(iconGroupNode);
            }
            else if (TryDecodeBase64Icon(item.IconBase64) is { } b64Source)
            {
                var slot = new Div { Class = "ctx-menu-icon-slot" };
                slot.Children.Add(new Image
                {
                    Source = b64Source,
                    Width = 16,
                    Height = 16,
                    Style = "width:16px;height:16px;object-fit:contain;flex-shrink:0;"
                });
                row.Children.Add(slot);
            }
            else if (item.IconImageSource != null)
            {
                var slot = new Div { Class = "ctx-menu-icon-slot" };
                slot.Children.Add(new Image
                {
                    Source = item.IconImageSource,
                    Width = 18,
                    Height = 18,
                    Style = "width:18px;height:18px;object-fit:contain;flex-shrink:0;"
                });
                row.Children.Add(slot);
            }
            else if (TryLoadFileIcon(item.IconFilePath) is { } fileSource)
            {
                var slot = new Div { Class = "ctx-menu-icon-slot" };
                slot.Children.Add(new Image
                {
                    Source = fileSource,
                    Width = 18,
                    Height = 18,
                    Style = "width:18px;height:18px;object-fit:contain;flex-shrink:0;"
                });
                row.Children.Add(slot);
            }
            else if (!string.IsNullOrEmpty(item.IconPath))
            {
                var slot = new Div { Class = "ctx-menu-icon-slot" };
                if (!string.IsNullOrEmpty(item.IconColor))
                {
                    slot.Children.Add(FluentIcon.CreatePathIcon(item.IconPath, 14, item.IconColor));
                }
                else
                {
                    var primaryHex = item.IsDanger ? dangerHex : (dark ? "#ECEEF2" : "#1D1D1F");
                    var accentHex = item.IsDanger ? dangerHex : (dark ? "#59DBFE" : "#0284C7");
                    slot.Children.Add(FluentIcon.CreateMenuIcon(
                        item.IconPath,
                        item.AccentIconPath,
                        twoToneSize: 16,
                        monoSize: 14,
                        primaryColor: primaryHex,
                        accentColor: accentHex));
                }
                row.Children.Add(slot);
            }
            else if (reserveIconSlot)
            {
                row.Children.Add(new Div { Class = "ctx-menu-icon-slot" });
            }

            row.Children.Add(new Span(item.Label)
            {
                Style = "flex:1;overflow:hidden;text-overflow:ellipsis;"
            });

            if (hasSubmenu)
            {
                row.Children.Add(CreateSubmenuChevron(dark ? "#9CA3AF" : "#6B7280"));

                if (!IsNativePopupHost && isSubmenuOpen && item.SubMenuItems != null)
                {
                    var subHost = BuildMenuSurface(
                        item.SubMenuItems,
                        dark,
                        isSubmenu: true,
                        depth: depth + 1,
                        openSubmenuLeft: openSubmenuLeft,
                        menuPath: rowPath,
                        scopeId: rowKey);
                    var subSide = openSubmenuLeft
                        ? "right:100%;margin-right:4px;"
                        : "left:100%;margin-left:4px;";
                    subHost.Style = $"position:absolute;{subSide}top:-6px;z-index:{702 + depth};overflow:visible;";
                    row.Children.Add(subHost);
                }
            }
            else if (!string.IsNullOrEmpty(item.Shortcut))
            {
                row.Children.Add(new Span(NormalizeShortcutText(item.Shortcut)) { Class = "ctx-menu-shortcut" });
            }

            menu.Children.Add(row);
        }

        host.Children.Add(menu);
        return host;
    }

    private static Div? TryBuildIconGroupNode(ContextMenuEntry item, bool dark)
    {
        if (item.IconBase64Group is not { Count: > 0 } group) return null;
        var decoded = new List<ImageSource>(Math.Min(3, group.Count));
        for (var i = 0; i < group.Count && decoded.Count < 3; i++)
        {
            if (TryDecodeBase64Icon(group[i]) is { } src)
                decoded.Add(src);
        }
        if (decoded.Count == 0) return null;
        if (decoded.Count == 1 && !item.IconGroupHasMore)
        {
            var slot = new Div { Class = "ctx-menu-icon-slot" };
            slot.Children.Add(new Image
            {
                Source = decoded[0],
                Width = 16,
                Height = 16,
                Style = "width:16px;height:16px;object-fit:contain;flex-shrink:0;"
            });
            return slot;
        }
        var row = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;min-height:18px;"
        };
        for (var i = 0; i < decoded.Count; i++)
        {
            row.Children.Add(new Image
            {
                Source = decoded[i],
                Width = 16,
                Height = 16,
                Style = "width:16px;height:16px;object-fit:contain;flex-shrink:0;"
            });
        }
        if (item.IconGroupHasMore)
        {
            row.Children.Add(FluentIcon.CreatePathIcon(
                MacExplorer.Assets.Icons.MoreHorizontal,
                12,
                dark ? "#A4AAB5" : "#59606B"));
        }
        return row;
    }

    internal static string NormalizeShortcutText(string shortcut)
        => shortcut.Replace("\uFE0F", string.Empty, StringComparison.Ordinal);

    private void ResetFocusGraph()
    {
        _focusableRowRefs.Clear();
        _focusTargets.Clear();
        _focusScopes.Clear();
        _defaultFocusKey = null;
    }

    private void EnsureInitialFocusKey()
    {
        if (_focusedKey != null && _focusableRowRefs.ContainsKey(_focusedKey))
            return;
        if (_openSubmenuPath.Count > 0)
        {
            var parentKey = RowKey(_openSubmenuPath);
            if (_focusableRowRefs.ContainsKey(parentKey))
            {
                _focusedKey = parentKey;
                return;
            }
        }
        _focusedKey = _defaultFocusKey;
    }

    private void ScheduleInitialFocusIfPending()
    {
        if (!IsMounted || !_needsInitialFocus || _focusedKey == null)
            return;
        _needsInitialFocus = false;
        _pendingFocusAfterBuild = false;
        ScheduleFocusKey(_focusedKey);
    }

    private void RequestFocusAfterBuild()
    {
        _pendingFocusAfterBuild = true;
        _focusRequestVersion++;
    }

    private void CancelPendingFocus()
    {
        _pendingFocusAfterBuild = false;
        _focusRequestVersion++;
    }

    private void SchedulePendingFocusAfterBuild()
    {
        if (!_pendingFocusAfterBuild)
            return;
        _pendingFocusAfterBuild = false;
        if (!IsMounted || _focusedKey == null)
            return;
        if (!_focusableRowRefs.ContainsKey(_focusedKey))
            return;
        ScheduleFocusKey(_focusedKey);
    }

    private MenuFocusTarget RegisterFocusTarget(
        ContextMenuEntry entry,
        Ref<Element> elementRef,
        string key,
        string scopeId,
        IReadOnlyList<int> path,
        int depth)
    {
        if (!_focusScopes.TryGetValue(scopeId, out var scope))
        {
            scope = [];
            _focusScopes[scopeId] = scope;
        }
        var target = new MenuFocusTarget(key, elementRef, entry, path, scopeId)
        {
            ScopeIndex = scope.Count
        };
        scope.Add(target);
        _focusTargets[key] = target;
        _focusableRowRefs[key] = elementRef;
        if (depth == 0 && _defaultFocusKey == null)
            _defaultFocusKey = key;
        return target;
    }

    private void HandleRowKeyDown(KeyEvent ke, MenuFocusTarget target)
    {
        if (ke == null || ke.DefaultPrevented || ke.IsPropagationStopped) return;
        _focusedKey = target.Key;
        HandleMenuKeyDown(ke);
    }

    private void HandleMenuKeyDown(KeyEvent ke)
    {
        if (ke == null || ke.DefaultPrevented || ke.IsPropagationStopped) return;
        if (ke.Modifiers != global::AwAUI.Platform.KeyModifiers.None) return;

        var key = NormalizeMenuKey(ke);
        if (key == "Escape")
        {
            ke.PreventDefault();
            ke.StopPropagation();
            HandleMenuEscape();
            return;
        }

        if (key == "ArrowLeft")
        {
            if (CloseOneSubmenu())
            {
                EnsureKeyboardFocusVisible();
                ke.PreventDefault();
                ke.StopPropagation();
            }
            return;
        }

        if (!TryGetActiveTarget(out var active))
        {
            if (_defaultFocusKey != null && _focusTargets.TryGetValue(_defaultFocusKey, out var fallback))
                active = fallback;
            if (active != null)
                _focusedKey = active.Key;
        }
        if (active == null) return;

        switch (key)
        {
            case "ArrowDown":
                EnsureKeyboardFocusVisible();
                MoveFocus(active, 1);
                ke.PreventDefault();
                ke.StopPropagation();
                break;
            case "ArrowUp":
                EnsureKeyboardFocusVisible();
                MoveFocus(active, -1);
                ke.PreventDefault();
                ke.StopPropagation();
                break;
            case "Home":
                EnsureKeyboardFocusVisible();
                MoveFocusToEdge(active, first: true);
                ke.PreventDefault();
                ke.StopPropagation();
                break;
            case "End":
                EnsureKeyboardFocusVisible();
                MoveFocusToEdge(active, first: false);
                ke.PreventDefault();
                ke.StopPropagation();
                break;
            case "ArrowRight":
                if (active.Entry.SubMenuItems is { Count: > 0 })
                {
                    EnsureKeyboardFocusVisible();
                    OpenSubmenuForTarget(active, focusFirstChild: true);
                    ke.PreventDefault();
                    ke.StopPropagation();
                }
                break;
            case "Enter":
            case "Space":
                ActivateTarget(active);
                ke.PreventDefault();
                ke.StopPropagation();
                break;
        }
    }

    internal bool HandleMenuKeyDownForHost(KeyEvent ke)
    {
        if (ke == null)
            return false;
        HandleMenuKeyDown(ke);
        return ke.DefaultPrevented || ke.IsPropagationStopped;
    }

    internal bool FocusRowByLabel(string? label)
    {
        if (string.IsNullOrEmpty(label))
            return false;

        MenuFocusTarget? target = null;
        foreach (var candidate in _focusTargets.Values)
        {
            if (string.Equals(candidate.ScopeId, "root", StringComparison.Ordinal)
                && string.Equals(candidate.Entry.Label, label, StringComparison.Ordinal))
            {
                target = candidate;
                break;
            }
        }
        if (target == null)
            return false;

        _openSubmenuPath.Clear();
        SetFocusedTarget(target, focusElement: true);
        RequestFocusAfterBuild();
        Invalidate();
        return true;
    }

    private void HandleMenuEscape()
    {
        CancelPendingFocus();
        _openSubmenuPath.Clear();
        if (IsNativePopupHost && IsSubmenuWindow)
        {
            _focusRestored = true;
            OnDismiss?.Invoke();
            return;
        }
        DismissAndRestoreFocus();
    }

    private bool TryGetActiveTarget(out MenuFocusTarget? target)
    {
        if (_focusedKey != null && _focusTargets.TryGetValue(_focusedKey, out var found))
        {
            target = found;
            return true;
        }
        target = null;
        return false;
    }

    private void EnsureKeyboardFocusVisible()
    {
        if (_keyboardFocusVisible) return;
        _keyboardFocusVisible = true;
        if (IsMounted)
        {
            RequestFocusAfterBuild();
            Invalidate();
        }
    }

    private bool ClearKeyboardFocusVisible(bool invalidate = true)
    {
        if (!_keyboardFocusVisible) return false;
        _keyboardFocusVisible = false;
        if (invalidate && IsMounted)
        {
            RequestFocusAfterBuild();
            Invalidate();
        }
        return true;
    }

    private void MoveFocus(MenuFocusTarget active, int delta)
    {
        if (!_focusScopes.TryGetValue(active.ScopeId, out var scope) || scope.Count == 0)
            return;
        var next = (active.ScopeIndex + delta + scope.Count) % scope.Count;
        SetFocusedTarget(scope[next], focusElement: true);
    }

    private void MoveFocusToEdge(MenuFocusTarget active, bool first)
    {
        if (!_focusScopes.TryGetValue(active.ScopeId, out var scope) || scope.Count == 0)
            return;
        SetFocusedTarget(scope[first ? 0 : scope.Count - 1], focusElement: true);
    }

    private void SetFocusedTarget(MenuFocusTarget target, bool focusElement)
    {
        _focusedKey = target.Key;
        if (focusElement)
            target.ElementRef.Current?.Focus();
    }

    private void OpenSubmenuForTarget(MenuFocusTarget target, bool focusFirstChild)
    {
        if (target.Entry.SubMenuItems is not { Count: > 0 } subItems)
            return;

        _openSubmenuPath.Clear();
        _openSubmenuPath.AddRange(target.Path);
        var firstChildKey = focusFirstChild ? FirstEnabledChildKey(target) : null;
        if (firstChildKey != null)
            _focusedKey = firstChildKey;

        if (IsNativePopupHost)
        {
            if (target.Path.Count > 0)
            {
                var index = target.Path[^1];
                var rect = target.ElementRef.Current?.GetBoundingClientRect() ?? default;
                OnSubmenuOpenRequested?.Invoke(index, rect, subItems);
            }
            return;
        }

        RequestFocusAfterBuild();
        Invalidate();
    }

    private static string? FirstEnabledChildKey(MenuFocusTarget target)
    {
        if (target.Entry.SubMenuItems is not { Count: > 0 } subItems)
            return null;
        var (_, standard) = PartitionAndCleanItems(subItems, isSubmenu: true);
        for (var i = 0; i < standard.Count; i++)
        {
            var entry = standard[i];
            if (entry.IsSeparator || entry.IsTagDotsRow || entry.IsDisabled)
                continue;
            return RowKey(AppendMenuPath(target.Path, i));
        }
        return null;
    }

    private bool CloseOneSubmenu()
    {
        if (_openSubmenuPath.Count == 0)
            return false;

        var parentKey = RowKey(_openSubmenuPath);
        _openSubmenuPath.RemoveAt(_openSubmenuPath.Count - 1);
        _focusedKey = parentKey;
        if (IsNativePopupHost)
        {
            OnSubmenuCloseRequested?.Invoke();
            ScheduleFocusKey(parentKey);
        }
        else
        {
            RequestFocusAfterBuild();
            Invalidate();
        }
        return true;
    }

    private void ActivateTarget(MenuFocusTarget target)
    {
        if (target.Entry.IsDisabled)
            return;
        _focusedKey = target.Key;
        if (target.Entry.SubMenuItems is { Count: > 0 })
        {
            OpenSubmenuForTarget(target, focusFirstChild: true);
            return;
        }
        ActivateEntry(target.Entry);
    }

    private void ActivateEntry(ContextMenuEntry entry)
    {
        if (entry.IsDisabled)
            return;
        CancelPendingFocus();
        var previousFocus = _previousFocus;
        _focusRestored = true;
        try
        {
            OnDismiss?.Invoke();
            entry.OnClick();
        }
        finally
        {
            RestoreFocusAfterDismiss(previousFocus);
        }
    }

    private void DismissWithoutRestore()
    {
        CancelPendingFocus();
        _focusRestored = true;
        OnDismiss?.Invoke();
    }

    private void DismissAndRestoreFocus()
    {
        CancelPendingFocus();
        var previousFocus = _previousFocus;
        _focusRestored = true;
        try
        {
            OnDismiss?.Invoke();
        }
        finally
        {
            RestoreFocusAfterDismiss(previousFocus);
        }
    }

    private void HandleRightClickElsewhere(global::AwAUI.Point position)
    {
        CancelPendingFocus();
        _focusRestored = true;
        if (OnRightClickElsewhere != null)
            OnRightClickElsewhere(position);
        else
            OnDismiss?.Invoke();
    }

    private void RestoreFocusAfterDismiss(object? previousFocus)
    {
        if (previousFocus == null)
            return;
        if (RestoreFocusForTest != null)
        {
            RestoreFocusForTest(previousFocus);
            return;
        }
        if (previousFocus is not Element previous)
            return;
        var root = previous.Root;
        if (root == null)
            return;
        var current = root.FocusManager.FocusedElement;
        if (current != null && !IsElementWithin(current, _menuRootRef.Current))
            return;
        if (!ReferenceEquals(current, previous))
            root.FocusManager.Focus(previous);
    }

    private static bool IsElementWithin(Element element, Element? ancestor)
    {
        if (ancestor == null)
            return false;
        for (var current = element; current != null; current = current.Parent)
        {
            if (ReferenceEquals(current, ancestor))
                return true;
        }
        return false;
    }

    private void ScheduleFocusKey(string? key, int attempt = 0)
    {
        var requestVersion = attempt == 0 ? ++_focusRequestVersion : _focusRequestVersion;
        if (string.IsNullOrEmpty(key))
        {
            global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted || requestVersion != _focusRequestVersion) return;
                if (!string.IsNullOrEmpty(_focusedKey)) return;
                var root = _menuRootRef.Current;
                if (root != null && !root.IsFocused)
                    root.Focus();
            }, global::Avalonia.Threading.DispatcherPriority.Loaded);
            return;
        }

        var priority = attempt == 0
            ? global::Avalonia.Threading.DispatcherPriority.Loaded
            : global::Avalonia.Threading.DispatcherPriority.Background;
        global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || requestVersion != _focusRequestVersion) return;
            if (!string.Equals(_focusedKey, key, StringComparison.Ordinal)) return;
            if (_focusableRowRefs.TryGetValue(key, out var rowRef) && rowRef.Current is { } element)
            {
                if (!element.IsFocused)
                    element.Focus();
                return;
            }
            if (attempt < 4)
                ScheduleFocusKey(key, attempt + 1);
        }, priority);
    }

    private static IReadOnlyList<int> AppendMenuPath(IReadOnlyList<int> parent, int index)
    {
        var path = new int[parent.Count + 1];
        for (var i = 0; i < parent.Count; i++)
            path[i] = parent[i];
        path[parent.Count] = index;
        return path;
    }

    private static string RowKey(IReadOnlyList<int> path)
        => "r:" + string.Join(".", path);

    internal static string NormalizeMenuKey(KeyEvent ke)
    {
        if (!string.IsNullOrEmpty(ke.Key))
        {
            if (string.Equals(ke.Key, "Escape", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ke.Key, "Esc", StringComparison.OrdinalIgnoreCase))
                return "Escape";
            if (string.Equals(ke.Key, "Enter", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ke.Key, "Return", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ke.Key, "NumpadEnter", StringComparison.OrdinalIgnoreCase))
                return "Enter";
            if (ke.Key is " " or "Space" or "Spacebar")
                return "Space";
            return ke.Key;
        }
        if (ke.PhysicalKey == global::AwAUI.Platform.PhysicalKey.Space)
            return "Space";
        if (ke.PhysicalKey == global::AwAUI.Platform.PhysicalKey.Enter)
            return "Enter";
        if (ke.PhysicalKey == global::AwAUI.Platform.PhysicalKey.Escape)
            return "Escape";
        return string.Empty;
    }

    private sealed class MenuFocusTarget(
        string key,
        Ref<Element> elementRef,
        ContextMenuEntry entry,
        IReadOnlyList<int> path,
        string scopeId)
    {
        public string Key { get; } = key;
        public Ref<Element> ElementRef { get; } = elementRef;
        public ContextMenuEntry Entry { get; } = entry;
        public IReadOnlyList<int> Path { get; } = path;
        public string ScopeId { get; } = scopeId;
        public int ScopeIndex { get; set; }
    }

    private Div BuildTagDotsRow(ContextMenuEntry item, bool dark)
    {
        var row = new Div { Class = "ctx-tag-row" };
        var active = item.ActiveTagColors;

        foreach (var tag in FileTagCatalog.FinderColors)
        {
            var isActive = false;
            if (active != null)
            {
                for (var i = 0; i < active.Count; i++)
                {
                    if (string.Equals(active[i], tag.ColorHex, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(active[i], tag.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        isActive = true;
                        break;
                    }
                }
            }

            var captured = tag;
            var ring = isActive
                ? $"box-shadow:0 0 0 2px {(dark ? "#1B1D21" : "#FFFFFF")}, 0 0 0 3.5px {tag.ColorHex};"
                : $"box-shadow:inset 0 0 0 1px {(dark ? "rgba(255,255,255,0.16)" : "rgba(0,0,0,0.14)")};";
            var dot = new Div
            {
                Class = "ctx-tag-dot",
                Style = $"background:{tag.ColorHex};{ring}",
                OnClick = e =>
                {
                    e.StopPropagation();
                    item.OnTagToggle?.Invoke(captured);
                    OnDismiss?.Invoke();
                }
            };
            dot.Attributes["title"] = tag.Name;
            if (isActive)
                dot.Children.Add(FluentIcon.Create(MacExplorer.Assets.Icons.Checkmark, 9.5f, "#FFFFFF"));
            row.Children.Add(dot);
        }

        return row;
    }
}
