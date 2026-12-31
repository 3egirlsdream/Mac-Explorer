using System;
using System.IO;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using AwKeyModifiers = global::AwAUI.Platform.KeyModifiers;

namespace MacExplorer.AwAUI.Views.Dialogs;

/// <summary>
/// 1:1 AwAUI port of <c>Views/Dialogs/FileConflictDialog.cs</c>:
/// 616px compact macOS conflict dialog with 52px file icon, source/destination dual-column
/// detailed metadata comparison, different-type &amp; remote irreversible warnings, apply-to-remaining
/// checkbox, separated Cancel task vs Skip actions, Replace/Merge SplitButton with ReplaceOlder
/// flyout (disabled for type mismatch), KeepBoth default primary action, independent narrow-window
/// comparison and footer action stacking, and full 4-language localization.
/// </summary>
internal sealed class ConflictContent : global::AwAUI.UI.Component
{
    internal const int DefaultWidth = 616;
    internal const int MinDialogWidth = 400;
    internal const int MaxDialogHeight = 780;
    internal const int BodyMaxHeight = 634;
    internal const double NarrowComparisonBreakpoint = 570.0;
    internal const double HorizontalPaddingTotal = 32.0;
    internal const double DefaultContentWidth = DefaultWidth - HorizontalPaddingTotal;

    private readonly FileConflict _conflict;
    private readonly Action<bool> _onApplyAllChanged;
    private readonly Action<FileConflictAction> _onChoose;
    private readonly Action _onCancel;

    private readonly Ref<Element> _applyAllRef = new();
    private readonly Ref<Element> _replaceTriggerRef = new();
    private readonly Ref<Element> _replacePrimaryRef = new();
    private readonly Ref<Element> _replaceChevronRef = new();
    private readonly Ref<Element> _replaceMenuRef = new();
    private readonly Ref<Element> _replaceOlderItemRef = new();
    private readonly Ref<Element> _cancelBtnRef = new();
    private readonly Ref<Element> _skipBtnRef = new();
    private readonly Ref<Element> _keepBothBtnRef = new();

    private readonly Action<bool> _themeHandler;
    private readonly Action _languageHandler;
    private readonly Action _folderStyleHandler;

    private ModalKeyboardScope? _keyboardScope;
    private LocalizationService? _subscribedLocalization;
    private bool _applyAll;
    private bool _applyAllHovered;
    private bool _replaceMenuOpen;
    private string? _hoveredKey;
    private string? _focusedKey;
    private double _measuredContentWidth;
    private double _measuredNaturalFooterWidth;
    private string _measuredFooterSignature = string.Empty;
    private ImageSource? _cachedIconSource;
    private bool _iconResolved;

    public ConflictContent(
        FileConflict conflict,
        bool initialApplyAll,
        Action<bool> onApplyAllChanged,
        Action<FileConflictAction> onChoose,
        Action onCancel)
    {
        _conflict = conflict ?? throw new ArgumentNullException(nameof(conflict));
        _applyAll = initialApplyAll;
        _onApplyAllChanged = onApplyAllChanged ?? throw new ArgumentNullException(nameof(onApplyAllChanged));
        _onChoose = onChoose ?? throw new ArgumentNullException(nameof(onChoose));
        _onCancel = onCancel ?? throw new ArgumentNullException(nameof(onCancel));

        _themeHandler = _ => Dispatcher.UIThread.Post(() =>
        {
            if (IsMounted) Invalidate();
        });
        _languageHandler = () => Dispatcher.UIThread.Post(() =>
        {
            _measuredNaturalFooterWidth = 0;
            _measuredFooterSignature = string.Empty;
            if (IsMounted) Invalidate();
        });
        _folderStyleHandler = () => Dispatcher.UIThread.Post(() =>
        {
            _cachedIconSource = null;
            _iconResolved = false;
            if (IsMounted) Invalidate();
        });
    }

    internal bool ApplyToRemaining => _applyAll;
    internal bool IsReplaceMenuOpen => _replaceMenuOpen;
    internal bool IsDirectoryMerge => _conflict.Source.IsDirectory && _conflict.Destination.IsDirectory;
    internal bool HasDifferentTypes => _conflict.Source.IsDirectory != _conflict.Destination.IsDirectory;
    internal bool CanReplaceOlder => !HasDifferentTypes;

    internal double EffectiveContentWidth
    {
        get
        {
            if (_measuredContentWidth > 0.5)
                return _measuredContentWidth;
            var vpWidth = Root?.ViewportSize.Width ?? 0f;
            if (vpWidth > 1f)
                return Math.Max(200.0, Math.Min(DefaultWidth, vpWidth * 0.92) - HorizontalPaddingTotal);
            return DefaultContentWidth;
        }
    }

    internal bool IsComparisonNarrow => EffectiveContentWidth < NarrowComparisonBreakpoint;

    internal bool AreFooterActionsStacked
    {
        get
        {
            var required = GetNaturalFooterRequiredWidth();
            return required > EffectiveContentWidth;
        }
    }

    internal Node BuildForTest() => Build();

    internal void BindModalScope(ModalKeyboardScope? scope) => _keyboardScope = scope;

    internal bool TryHandleEscape()
    {
        if (!_replaceMenuOpen) return false;
        _replaceMenuOpen = false;
        _hoveredKey = null;
        if (_focusedKey == "replace-older")
            _focusedKey = null;
        RequestRefresh();
        ScheduleFocus(_replaceChevronRef, _keepBothBtnRef);
        return true;
    }

    internal void ToggleReplaceMenu()
    {
        if (!_conflict.CanReplace) return;
        _replaceMenuOpen = !_replaceMenuOpen;
        _hoveredKey = null;
        if (!_replaceMenuOpen && _focusedKey == "replace-older")
            _focusedKey = null;
        RequestRefresh();
        if (_replaceMenuOpen && CanReplaceOlder)
            ScheduleFocus(_replaceOlderItemRef, _replaceChevronRef);
        else if (!_replaceMenuOpen)
            ScheduleFocus(_replaceChevronRef, _keepBothBtnRef);
    }

    internal void SetMeasuredWidthForTest(double contentWidth)
    {
        _measuredContentWidth = Math.Max(0.0, contentWidth);
        if (IsMounted) Invalidate();
    }

    internal static (string DisplayPath, string FullDirectoryPath) FormatLocation(
        string? fullPath,
        string? homeDirectory = null)
    {
        var raw = fullPath ?? string.Empty;
        string path;
        var schemeIdx = raw.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx >= 0)
        {
            var cut = Math.Max(schemeIdx + 3, raw.LastIndexOf('/'));
            path = raw[..cut];
        }
        else
        {
            path = Path.GetDirectoryName(raw) ?? raw;
        }

        var home = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home))
            return (path, path);

        var displayPath = string.Equals(path, home, StringComparison.Ordinal)
            ? "~"
            : path.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                ? "~" + path[home.Length..]
                : path;
        return (displayPath, path);
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is ConflictContent next && ReferenceEquals(_conflict, next._conflict);

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
        => other is ConflictContent next && ReferenceEquals(_conflict, next._conflict);

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        // Preserve live local UI state (_applyAll, _replaceMenuOpen, _measuredContentWidth)
        // when AwModalOverlay re-renders (e.g. close button hover or theme update).
    }

    protected override void OnMount()
    {
        base.OnMount();
        ThemeStylesheet.Changed += _themeHandler;
        SvgIconCache.FolderStyleChanged += _folderStyleHandler;
        _subscribedLocalization = LocalizationService.Current;
        if (_subscribedLocalization != null)
            _subscribedLocalization.LanguageChanged += _languageHandler;
    }

    protected override void OnUnmount()
    {
        ThemeStylesheet.Changed -= _themeHandler;
        SvgIconCache.FolderStyleChanged -= _folderStyleHandler;
        if (_subscribedLocalization != null)
        {
            _subscribedLocalization.LanguageChanged -= _languageHandler;
            _subscribedLocalization = null;
        }
        base.OnUnmount();
    }

    private void RequestRefresh()
    {
        if (IsMounted) Invalidate();
    }

    private void ToggleApplyAll()
    {
        _applyAll = !_applyAll;
        _onApplyAllChanged(_applyAll);
        RequestRefresh();
    }

    private void CloseReplaceMenu()
    {
        if (!_replaceMenuOpen) return;
        _replaceMenuOpen = false;
        _hoveredKey = null;
        if (_focusedKey == "replace-older")
            _focusedKey = null;
        RequestRefresh();
    }

    private void ScheduleFocus(Ref<Element> primary, Ref<Element>? fallback = null, int attempt = 0)
    {
        if (!IsMounted) return;
        var priority = attempt == 0 ? DispatcherPriority.Loaded : DispatcherPriority.Background;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted) return;
            var target = primary.Current is { IsFocusable: true } p
                ? p
                : (fallback?.Current is { IsFocusable: true } f ? f : null);
            if (target != null)
            {
                if (!target.IsFocused)
                    target.Focus();
                if (target.IsFocused)
                    return;
            }
            if (attempt < 3)
                ScheduleFocus(primary, fallback, attempt + 1);
        }, priority);
    }

    private void SyncKeyboardScope()
    {
        var scope = _keyboardScope ?? AwModalHost.TryResolveScopeForComponent(this);
        if (scope == null) return;

        scope.ClearBindings();
        scope.EscapeHandler = TryHandleEscape;
        scope.IsSubmenuOpen = () => _replaceMenuOpen;
        scope.SubmenuRootRef = _replaceMenuOpen ? _replaceMenuRef : null;
        scope.InitialFocusProvider = () => _keepBothBtnRef.Current;
        scope.SetPreferredInitialFocus(_keepBothBtnRef);

        scope.AddBinding(_applyAllRef, ToggleApplyAll, ModalInteractiveKind.Checkbox);
        scope.AddBinding(_cancelBtnRef, () => { CloseReplaceMenu(); _onCancel(); }, ModalInteractiveKind.Button);
        scope.AddBinding(_skipBtnRef, () => { CloseReplaceMenu(); _onChoose(FileConflictAction.Skip); }, ModalInteractiveKind.Button);
        if (_conflict.CanReplace)
        {
            scope.AddBinding(_replacePrimaryRef, () => { CloseReplaceMenu(); _onChoose(FileConflictAction.Replace); }, ModalInteractiveKind.Button);
            scope.AddBinding(_replaceChevronRef, ToggleReplaceMenu, ModalInteractiveKind.Button);
            if (_replaceMenuOpen && CanReplaceOlder)
            {
                scope.AddBinding(_replaceOlderItemRef, () => { CloseReplaceMenu(); _onChoose(FileConflictAction.ReplaceOlder); }, ModalInteractiveKind.MenuItem);
            }
        }
        scope.AddBinding(_keepBothBtnRef, () => { CloseReplaceMenu(); _onChoose(FileConflictAction.KeepBoth); }, ModalInteractiveKind.Button, isInitialFocus: true, isPrimary: true);
    }

    private void HandleRootBoxChanged(global::AwAUI.Rect box, float scale)
    {
        _ = scale;
        if (!IsMounted || box.Width <= 0.5f) return;
        var nextWidth = (double)box.Width;
        if (Math.Abs(nextWidth - _measuredContentWidth) <= 0.5) return;

        var wasNarrow = IsComparisonNarrow;
        var wasStacked = AreFooterActionsStacked;
        if (!wasStacked)
            CaptureLiveNaturalFooterWidth();
        _measuredContentWidth = nextWidth;
        if (wasNarrow != IsComparisonNarrow || wasStacked != AreFooterActionsStacked)
            RequestRefresh();
    }

    private void CaptureLiveNaturalFooterWidth()
    {
        var cancelRect = _cancelBtnRef.Current?.GetBoundingClientRect() ?? default;
        var skipRect = _skipBtnRef.Current?.GetBoundingClientRect() ?? default;
        var keepRect = _keepBothBtnRef.Current?.GetBoundingClientRect() ?? default;
        if (cancelRect.Width <= 0.5f || skipRect.Width <= 0.5f || keepRect.Width <= 0.5f)
            return;

        double buttonsW = skipRect.Width + 11.0 + keepRect.Width;
        if (_conflict.CanReplace)
        {
            var replaceRect = _replaceTriggerRef.Current?.GetBoundingClientRect() ?? default;
            if (replaceRect.Width <= 0.5f) return;
            buttonsW += replaceRect.Width + 11.0;
        }

        var required = cancelRect.Width + buttonsW + 16.0;
        var signature = BuildFooterSignature();
        if (!string.Equals(_measuredFooterSignature, signature, StringComparison.Ordinal))
        {
            _measuredFooterSignature = signature;
            _measuredNaturalFooterWidth = required;
        }
        else if (required > _measuredNaturalFooterWidth)
        {
            _measuredNaturalFooterWidth = required;
        }
    }

    private string BuildFooterSignature()
    {
        var culture = LocalizationService.Current?.Culture.Name ?? string.Empty;
        return $"{culture}|{_conflict.CanReplace}|{IsDirectoryMerge}";
    }

    private double GetNaturalFooterRequiredWidth()
    {
        var cancelText = LocalizationText.Get("conflict.cancel");
        var skipText = LocalizationText.Get("conflict.Skip");
        var replaceText = _conflict.CanReplace
            ? LocalizationText.Get(IsDirectoryMerge ? "conflict.merge" : "conflict.Replace")
            : null;
        var keepText = LocalizationText.Get("conflict.KeepBoth");

        var estimated = EstimateNaturalFooterRequiredWidth(cancelText, skipText, replaceText, keepText);
        var signature = BuildFooterSignature();
        if (string.Equals(_measuredFooterSignature, signature, StringComparison.Ordinal) && _measuredNaturalFooterWidth > 0.5)
            return Math.Max(estimated, _measuredNaturalFooterWidth);
        return estimated;
    }

    private static double EstimateNaturalFooterRequiredWidth(
        string cancelText,
        string skipText,
        string? replaceText,
        string keepBothText)
    {
        var cancelW = Math.Max(60.0, EstimateTextWidth(cancelText) + 24.0);
        var skipW = Math.Max(74.0, EstimateTextWidth(skipText) + 24.0);
        var keepW = Math.Max(92.0, EstimateTextWidth(keepBothText) + 24.0);
        var buttonsW = skipW + 11.0 + keepW;
        if (replaceText != null)
        {
            // Left label padding (12 + 10) + 1px inner divider + 28px dropdown trigger
            var replaceW = Math.Max(90.0, EstimateTextWidth(replaceText) + 51.0);
            buttonsW += replaceW + 11.0;
        }
        return cancelW + buttonsW + 16.0;
    }

    private static double EstimateTextWidth(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0.0;
        double width = 0.0;
        foreach (var ch in text)
        {
            if (ch >= '\u2E80')
                width += 13.2;
            else if (ch is ' ' or '.' or ',' or ':' or ';' or '!' or 'i' or 'l' or 'I' or 't' or 'f' or 'r' or 'j' or '\'' or '\u2019')
                width += 4.4;
            else if (ch is >= 'A' and <= 'Z' or 'm' or 'w' or 'M' or 'W')
                width += 8.6;
            else
                width += 7.2;
        }
        return width;
    }

    private ImageSource? ResolveSourceIcon()
    {
        if (_iconResolved) return _cachedIconSource;
        _iconResolved = true;

        try
        {
            var descriptor = _conflict.Source.DetailsIconSource;
            if (!string.IsNullOrWhiteSpace(descriptor.CachedImagePath) && File.Exists(descriptor.CachedImagePath))
            {
                _cachedIconSource = ImageSource.FromFile(descriptor.CachedImagePath);
                return _cachedIconSource;
            }

            var bmp = !descriptor.IsDirectory
                ? SvgIconCache.GetFileIcon(descriptor.IconKey, descriptor.Extension, 128)
                : descriptor.IconKey is { Length: > 3 } && descriptor.IconKey.StartsWith("ai-", StringComparison.Ordinal)
                    ? SvgIconCache.GetAiIcon(descriptor.IconKey, 128)
                    : SvgIconCache.GetFolderIcon(128);

            if (bmp.NativeBitmap is { } awBmp)
            {
                _cachedIconSource = ImageSource.FromBitmap(awBmp);
                return _cachedIconSource;
            }
        }
        catch
        {
            // Fall through to vector Fluent icon fallback below.
        }

        return null;
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var narrow = IsComparisonNarrow;
        var stackActions = AreFooterActionsStacked;

        var root = new Div
        {
            Style = "position:relative;display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;padding:12px 16px 18px 16px;gap:6px;box-sizing:border-box;"
        };
        root.Attributes["data-role"] = "conflict-dialog-root";

        // Transparent width sensor to drive narrow/wide responsive reflow on live window resize
        root.Children.Add(new DrawingSurface
        {
            Style = "position:absolute;left:16px;right:16px;top:0;height:1px;pointer-events:none;z-index:0;",
            ClipToBounds = false,
            PaintVersion = 1,
            OnContentBoxChanged = HandleRootBoxChanged,
            Draw = static _ => { }
        });

        // ── Scrollable body (MaxHeight 634 matching FileConflictDialog.cs) ──
        var body = new Div
        {
            Style = "display:flex;flex-direction:column;gap:16px;padding:6px 8px 8px 8px;min-width:0;box-sizing:border-box;"
        };
        body.Attributes["data-role"] = "conflict-body";

        // Header: 52px file icon + heading + name | kind
        body.Children.Add(BuildHeader(dark));

        // Source / Destination comparison group
        body.Children.Add(BuildComparisonCard(narrow, dark));

        // Different-types warning (file vs folder)
        if (HasDifferentTypes)
        {
            var diffWarn = new Span(LocalizationText.Get("conflict.different-types"))
            {
                Style = "font-size:var(--font-size-body);color:var(--text-primary);line-height:var(--line-height-body);white-space:normal;"
            };
            diffWarn.Attributes["data-role"] = "conflict-different-types-warning";
            body.Children.Add(diffWarn);
        }

        // Remote irreversible warning
        if (_conflict.IsRemote)
        {
            var remoteWarn = new Span(LocalizationText.Get("远程修改不可撤销。"))
            {
                Style = "font-size:var(--font-size-body);color:var(--text-primary);line-height:var(--line-height-body);white-space:normal;"
            };
            remoteWarn.Attributes["data-role"] = "conflict-remote-warning";
            body.Children.Add(remoteWarn);
        }

        // Apply to remaining conflicts checkbox
        body.Children.Add(BuildApplyAllCheckbox());

        var scrollInner = new Div
        {
            Style = $"flex:1;min-height:0;max-height:{BodyMaxHeight}px;overflow-y:auto;overflow-x:hidden;margin:-6px -8px -8px -8px;display:flex;flex-direction:column;"
        };
        scrollInner.Children.Add(body);
        root.Children.Add(AppScrollArea.Wrap(
            scrollInner,
            hostStyle: $"flex:1;min-height:0;min-width:0;max-height:{BodyMaxHeight}px;display:flex;flex-direction:column;overflow:hidden;",
            key: "conflict-body-scroll"));

        // ── Fixed bottom footer ──
        root.Children.Add(BuildFooter(stackActions, dark));

        // ── Replace SplitButton dropdown flyout (fixed z-index above modal card) ──
        if (_conflict.CanReplace && _replaceMenuOpen)
            AddReplaceMenuOverlay(root, dark);

        SyncKeyboardScope();
        return root;
    }

    private Div BuildHeader(bool dark)
    {
        var header = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:14px;padding:4px;min-width:0;"
        };
        header.Attributes["data-role"] = "conflict-header";

        var iconSource = ResolveSourceIcon();
        if (iconSource != null)
        {
            var icon = new Image
            {
                Source = iconSource,
                Width = 52,
                Height = 52,
                Style = "width:52px;height:52px;object-fit:contain;flex-shrink:0;"
            };
            icon.Attributes["data-role"] = "conflict-file-icon";
            header.Children.Add(icon);
        }
        else
        {
            var fallback = FluentIcon.Create(
                _conflict.Source.IsDirectory ? AppIcons.Folder : AppIcons.FileText,
                44,
                dark ? "#8AB4FF" : "#2463D4");
            fallback.Width = 52;
            fallback.Height = 52;
            fallback.Style = "width:52px;height:52px;flex-shrink:0;";
            fallback.Attributes["data-role"] = "conflict-file-icon";
            header.Children.Add(fallback);
        }

        var summary = new Div
        {
            Style = "display:flex;flex-direction:column;gap:5px;flex:1;min-width:0;justify-content:center;"
        };

        var heading = new Span(LocalizationText.Get("conflict.heading"))
        {
            Style = "font-size:var(--font-size-title);font-weight:600;color:var(--text-primary);line-height:var(--line-height-title);white-space:normal;"
        };
        heading.Attributes["data-role"] = "conflict-heading";
        summary.Children.Add(heading);

        var identity = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:10px;min-width:0;"
        };
        var nameSpan = new Span(_conflict.Source.Name)
        {
            Style = "font-size:var(--font-size-body-large);color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;flex:0 1 auto;min-width:30px;"
        };
        nameSpan.Attributes["title"] = _conflict.Source.Name;
        nameSpan.Attributes["data-role"] = "conflict-source-name";
        identity.Children.Add(nameSpan);

        identity.Children.Add(new Div
        {
            Style = "width:1px;height:14px;margin:3px 0;background:var(--dialog-divider);flex-shrink:0;"
        });

        var kindSpan = new Span(_conflict.Source.KindText)
        {
            Style = "font-size:var(--font-size-body);color:var(--text-muted);max-width:180px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;flex-shrink:0;"
        };
        kindSpan.Attributes["title"] = _conflict.Source.KindText;
        kindSpan.Attributes["data-role"] = "conflict-source-kind";
        identity.Children.Add(kindSpan);

        summary.Children.Add(identity);
        header.Children.Add(summary);
        return header;
    }

    private Div BuildComparisonCard(bool narrow, bool dark)
    {
        var comparison = new Div
        {
            Style = narrow
                ? "display:flex;flex-direction:column;min-width:0;"
                : "display:flex;flex-direction:row;align-items:stretch;gap:20px;min-width:0;"
        };
        comparison.Attributes["data-role"] = "conflict-comparison";
        comparison.Attributes["data-layout"] = narrow ? "stacked" : "columns";

        comparison.Children.Add(BuildDetailsColumn("source", "conflict.source", _conflict.Source, narrow));
        comparison.Children.Add(new Div
        {
            Style = narrow
                ? "height:1px;width:100%;margin:14px 0;background:var(--dialog-divider);flex-shrink:0;"
                : "width:1px;background:var(--dialog-divider);flex-shrink:0;align-self:stretch;"
        });
        comparison.Children.Add(BuildDetailsColumn("destination", "conflict.destination", _conflict.Destination, narrow));

        var borderRim = dark ? "border:0.5px solid rgba(255,255,255,0.10);" : "";
        var card = new Div
        {
            Class = "settings-group",
            Style = $"position:relative;z-index:1;box-shadow:none;padding:12px 18px;{borderRim}"
        };
        card.Children.Add(comparison);
        return GlobalControls.OuterShadowCard(ShadowPreset.SettingsSurface, 10f, card);
    }

    private static Div BuildDetailsColumn(string role, string titleKey, FileSystemEntry entry, bool narrow)
    {
        var panel = new Div
        {
            Style = narrow
                ? "display:flex;flex-direction:column;gap:8px;min-width:0;"
                : "display:flex;flex-direction:column;gap:8px;flex:1;min-width:0;"
        };
        panel.Attributes["data-role"] = $"conflict-column-{role}";

        var title = new Span(LocalizationText.Get(titleKey))
        {
            Style = "font-size:var(--font-size-body-large);font-weight:600;color:var(--text-primary);margin-bottom:2px;white-space:normal;"
        };
        title.Attributes["data-role"] = $"conflict-column-{role}-title";
        panel.Children.Add(title);

        var (displayPath, fullPath) = FormatLocation(entry.FullPath);
        (string Key, string Label, string Value, string Tooltip)[] rows =
        [
            ("size", LocalizationText.Get("大小"), entry.FormattedSize, entry.FormattedSize),
            ("modified", LocalizationText.Get("修改时间"), entry.ModifiedText, entry.ModifiedText),
            ("location", LocalizationText.Get("位置"), displayPath, fullPath)
        ];

        foreach (var (fieldKey, label, value, tooltip) in rows)
        {
            var row = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:14px;min-width:0;"
            };
            row.Attributes["data-field"] = $"{role}-{fieldKey}";

            var labelSpan = new Span(label)
            {
                Style = "min-width:66px;flex-shrink:0;font-size:var(--font-size-body);color:var(--text-muted);white-space:nowrap;"
            };
            var valueSpan = new Span(value)
            {
                Style = "flex:1;min-width:0;font-size:var(--font-size-body);color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            };
            valueSpan.Attributes["title"] = tooltip;
            valueSpan.Attributes["data-role"] = $"conflict-{role}-{fieldKey}";

            row.Children.Add(labelSpan);
            row.Children.Add(valueSpan);
            panel.Children.Add(row);
        }

        return panel;
    }

    private Div BuildApplyAllCheckbox()
    {
        var label = LocalizationText.Get("conflict.apply-all");
        var boxBg = _applyAll
            ? (_applyAllHovered ? "var(--checkbox-checked-hover)" : "var(--input-caret)")
            : (_applyAllHovered ? "var(--checkbox-surface-hover)" : "var(--checkbox-surface)");
        var boxShadow = _focusedKey == "apply-all" ? "box-shadow:0 0 0 2px var(--focus-ring);" : "";

        var wrap = new Div
        {
            Ref = _applyAllRef,
            TabIndex = 0,
            Style = "display:inline-flex;flex-direction:row;align-items:center;gap:8px;margin-left:4px;cursor:pointer;align-self:flex-start;outline:none;",
            OnClick = e =>
            {
                e?.StopPropagation();
                ToggleApplyAll();
            },
            OnPointerEnter = _ =>
            {
                if (!_applyAllHovered) { _applyAllHovered = true; RequestRefresh(); }
            },
            OnPointerLeave = _ =>
            {
                if (_applyAllHovered) { _applyAllHovered = false; RequestRefresh(); }
            },
            OnFocus = _ => { if (_focusedKey != "apply-all") { _focusedKey = "apply-all"; RequestRefresh(); } },
            OnBlur = _ => { if (_focusedKey == "apply-all") { _focusedKey = null; RequestRefresh(); } },
            OnKeyDown = ke =>
            {
                if (ke != null && ke.Modifiers == AwKeyModifiers.None && FileDragService.IsSpaceKey(ke))
                {
                    ke.PreventDefault();
                    ke.StopPropagation();
                    ToggleApplyAll();
                }
            }
        };
        wrap.Attributes["role"] = "checkbox";
        wrap.Attributes["aria-checked"] = _applyAll ? "true" : "false";
        wrap.Attributes["aria-label"] = label;
        wrap.Attributes["data-role"] = "conflict-apply-all";

        var box = new Div
        {
            Style = $"width:16px;height:16px;border-radius:4px;background:{boxBg};{boxShadow}display:flex;align-items:center;justify-content:center;flex-shrink:0;transition:background-color 110ms ease;"
        };
        if (_applyAll)
            box.Children.Add(FluentIcon.Create(AppIcons.Checkmark, 11, "#FFFFFF"));

        wrap.Children.Add(box);
        wrap.Children.Add(new Span(label)
        {
            Style = "font-size:var(--font-size-body);color:var(--text-primary);line-height:var(--line-height-body);white-space:normal;"
        });
        return wrap;
    }

    private Div BuildFooter(bool stackActions, bool dark)
    {
        var footer = new Div
        {
            Style = "display:flex;flex-direction:column;gap:16px;flex-shrink:0;min-width:0;"
        };
        footer.Attributes["data-role"] = "conflict-footer";
        footer.Attributes["data-footer-layout"] = stackActions ? "stacked" : "inline";

        footer.Children.Add(new Div
        {
            Style = "height:1px;width:100%;background:var(--dialog-divider);flex-shrink:0;"
        });

        var cancelText = LocalizationText.Get("conflict.cancel");
        void RunCancel() { CloseReplaceMenu(); _onCancel(); }
        var cancelBtn = new Div
        {
            Ref = _cancelBtnRef,
            TabIndex = 0,
            Class = "btn ghost",
            Style = "height:32px;min-height:32px;padding:0 12px;align-self:flex-start;",
            OnClick = e =>
            {
                e?.StopPropagation();
                RunCancel();
            },
            OnKeyDown = CreateButtonKeyDown(RunCancel)
        };
        cancelBtn.Attributes["role"] = "button";
        cancelBtn.Attributes["aria-label"] = cancelText;
        cancelBtn.Attributes["data-action"] = "cancel";
        cancelBtn.Children.Add(new Span(cancelText));

        var buttons = new Div
        {
            Style = stackActions
                ? "display:flex;flex-direction:row;flex-wrap:wrap;align-items:center;justify-content:flex-end;column-gap:11px;row-gap:8px;width:100%;"
                : "display:flex;flex-direction:row;flex-wrap:wrap;align-items:center;justify-content:flex-end;column-gap:11px;row-gap:8px;"
        };
        buttons.Attributes["data-role"] = "conflict-actions";

        var skipText = LocalizationText.Get("conflict.Skip");
        void RunSkip() { CloseReplaceMenu(); _onChoose(FileConflictAction.Skip); }
        var skipBtn = new Div
        {
            Ref = _skipBtnRef,
            TabIndex = 0,
            Class = "btn secondary",
            Style = "height:32px;min-height:32px;min-width:74px;padding:0 12px;",
            OnClick = e =>
            {
                e?.StopPropagation();
                RunSkip();
            },
            OnKeyDown = CreateButtonKeyDown(RunSkip)
        };
        skipBtn.Attributes["role"] = "button";
        skipBtn.Attributes["aria-label"] = skipText;
        skipBtn.Attributes["data-action"] = "skip";
        skipBtn.Children.Add(new Span(skipText));
        buttons.Children.Add(skipBtn);

        if (_conflict.CanReplace)
            buttons.Children.Add(BuildReplaceSplitButton(dark));

        var keepText = LocalizationText.Get("conflict.KeepBoth");
        void RunKeepBoth() { CloseReplaceMenu(); _onChoose(FileConflictAction.KeepBoth); }
        var keepBtn = new Div
        {
            Ref = _keepBothBtnRef,
            TabIndex = 0,
            Class = "btn primary",
            Style = "height:32px;min-height:32px;min-width:92px;padding:0 12px;",
            OnClick = e =>
            {
                e?.StopPropagation();
                RunKeepBoth();
            },
            OnKeyDown = CreateButtonKeyDown(RunKeepBoth)
        };
        keepBtn.Attributes["role"] = "button";
        keepBtn.Attributes["aria-label"] = keepText;
        keepBtn.Attributes["data-action"] = "keep-both";
        keepBtn.Attributes["data-default"] = "true";
        keepBtn.Attributes["data-autofocus"] = "true";
        keepBtn.Children.Add(new Span(keepText));
        buttons.Children.Add(keepBtn);

        if (stackActions)
        {
            var stack = new Div
            {
                Style = "display:flex;flex-direction:column;align-items:stretch;gap:12px;min-width:0;"
            };
            stack.Children.Add(buttons);
            stack.Children.Add(cancelBtn);
            footer.Children.Add(stack);
        }
        else
        {
            var row = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:16px;min-width:0;"
            };
            row.Children.Add(cancelBtn);
            row.Children.Add(buttons);
            footer.Children.Add(row);
        }

        return footer;
    }

    private static Action<KeyEvent> CreateButtonKeyDown(Action action) => ke =>
    {
        if (ke == null || ke.DefaultPrevented || ke.IsPropagationStopped) return;
        if (ke.Modifiers != AwKeyModifiers.None) return;
        if (FileDragService.IsSpaceKey(ke)
            || string.Equals(ke.Key, "Enter", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ke.Key, "Return", StringComparison.OrdinalIgnoreCase))
        {
            ke.PreventDefault();
            ke.StopPropagation();
            action();
        }
    };

    private Div BuildReplaceSplitButton(bool dark)
    {
        var label = LocalizationText.Get(IsDirectoryMerge ? "conflict.merge" : "conflict.Replace");
        var moreTip = LocalizationText.Get("ui.runtime.188");
        var primaryHover = _hoveredKey == "replace-primary";
        var chevronHover = _hoveredKey == "replace-chevron";
        var primaryFocusShadow = _focusedKey == "replace-primary" ? "box-shadow:var(--focus-outline-shadow);" : "";
        var chevronFocusShadow = _focusedKey == "replace-chevron" ? "box-shadow:var(--focus-outline-shadow);" : "";

        var split = new Div
        {
            Ref = _replaceTriggerRef,
            Style = "position:relative;display:inline-flex;flex-direction:row;align-items:stretch;height:32px;min-height:32px;min-width:90px;border-radius:var(--interaction-radius);background:var(--surface-elevated);box-shadow:var(--shadow-control);flex-shrink:0;"
        };
        split.Attributes["data-action"] = "replace-split";

        void RunReplace() { CloseReplaceMenu(); _onChoose(FileConflictAction.Replace); }
        var primaryBg = primaryHover ? "var(--interaction-hover)" : "transparent";
        var primaryBtn = new Div
        {
            Ref = _replacePrimaryRef,
            TabIndex = 0,
            Style = $"flex:1;display:inline-flex;align-items:center;justify-content:center;padding:0 10px 0 12px;border-radius:var(--interaction-radius) 0 0 var(--interaction-radius);background:{primaryBg};{primaryFocusShadow}color:var(--text-primary);font-size:var(--font-size-body);font-weight:500;white-space:nowrap;cursor:pointer;outline:none;transition:background-color 110ms ease;",
            OnClick = e =>
            {
                e?.StopPropagation();
                RunReplace();
            },
            OnKeyDown = CreateButtonKeyDown(RunReplace),
            OnFocus = _ => { if (_focusedKey != "replace-primary") { _focusedKey = "replace-primary"; RequestRefresh(); } },
            OnBlur = _ => { if (_focusedKey == "replace-primary") { _focusedKey = null; RequestRefresh(); } },
            OnPointerEnter = _ => { _hoveredKey = "replace-primary"; RequestRefresh(); },
            OnPointerLeave = _ => { if (_hoveredKey == "replace-primary") { _hoveredKey = null; RequestRefresh(); } }
        };
        primaryBtn.Attributes["role"] = "button";
        primaryBtn.Attributes["aria-label"] = label;
        primaryBtn.Attributes["data-action"] = "replace";
        primaryBtn.Children.Add(new Span(label));
        split.Children.Add(primaryBtn);

        split.Children.Add(new Div
        {
            Style = "width:1px;margin:5px 0;background:var(--dialog-divider);flex-shrink:0;pointer-events:none;"
        });

        var chevronBg = _replaceMenuOpen
            ? "var(--interaction-selected)"
            : (chevronHover ? "var(--interaction-hover)" : "transparent");
        var chevronBtn = new Div
        {
            Ref = _replaceChevronRef,
            TabIndex = 0,
            Style = $"width:28px;display:inline-flex;align-items:center;justify-content:center;border-radius:0 var(--interaction-radius) var(--interaction-radius) 0;background:{chevronBg};{chevronFocusShadow}cursor:pointer;flex-shrink:0;outline:none;transition:background-color 110ms ease;",
            OnClick = e =>
            {
                e?.StopPropagation();
                ToggleReplaceMenu();
            },
            OnKeyDown = ke =>
            {
                if (ke == null || ke.DefaultPrevented || ke.IsPropagationStopped) return;
                if (ke.Modifiers != AwKeyModifiers.None) return;
                if (FileDragService.IsSpaceKey(ke)
                    || string.Equals(ke.Key, "Enter", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ke.Key, "Return", StringComparison.OrdinalIgnoreCase)
                    || ke.Key == "ArrowDown")
                {
                    ke.PreventDefault();
                    ke.StopPropagation();
                    if (ke.Key == "ArrowDown" && _replaceMenuOpen)
                    {
                        if (CanReplaceOlder) ScheduleFocus(_replaceOlderItemRef, _replaceChevronRef);
                        return;
                    }
                    ToggleReplaceMenu();
                }
            },
            OnFocus = _ => { if (_focusedKey != "replace-chevron") { _focusedKey = "replace-chevron"; RequestRefresh(); } },
            OnBlur = _ => { if (_focusedKey == "replace-chevron") { _focusedKey = null; RequestRefresh(); } },
            OnPointerEnter = _ => { _hoveredKey = "replace-chevron"; RequestRefresh(); },
            OnPointerLeave = _ => { if (_hoveredKey == "replace-chevron") { _hoveredKey = null; RequestRefresh(); } }
        };
        chevronBtn.Attributes["role"] = "button";
        chevronBtn.Attributes["aria-haspopup"] = "menu";
        chevronBtn.Attributes["aria-expanded"] = _replaceMenuOpen ? "true" : "false";
        chevronBtn.Attributes["aria-label"] = moreTip;
        chevronBtn.Attributes["title"] = moreTip;
        chevronBtn.Attributes["data-action"] = "replace-menu-toggle";
        chevronBtn.Children.Add(FluentIcon.CreatePathIcon(
            AppIcons.ChevronDown,
            12,
            dark ? "#D1D5DB" : "#4B5563"));
        split.Children.Add(chevronBtn);

        return split;
    }

    private void AddReplaceMenuOverlay(Div root, bool dark)
    {
        var replaceOlderLabel = LocalizationText.Get("conflict.ReplaceOlder");
        var enabled = CanReplaceOlder;

        // Dismiss layer captures outside click without adding a spurious Tab stop
        root.Children.Add(new Div
        {
            Style = "position:fixed;inset:0;z-index:8600;background:transparent;outline:none;",
            OnClick = e =>
            {
                e?.StopPropagation();
                TryHandleEscape();
            }
        });

        var menuWidth = MathF.Max(180f, (float)(EstimateTextWidth(replaceOlderLabel) + 32.0));
        var anchor = _replaceTriggerRef.Current?.GetBoundingClientRect() ?? default;
        var vp = Root?.ViewportSize ?? default;
        var vpW = vp.Width > 1f ? vp.Width : 1280f;
        var vpH = vp.Height > 1f ? vp.Height : 800f;

        string posStyle;
        if (anchor.Width > 0.5f && anchor.Height > 0.5f)
        {
            // Prefer opening upward above the footer split-button so modal card overflow:hidden never clips the menu.
            var openAbove = anchor.Top >= 60f;
            var top = openAbove ? MathF.Max(8f, anchor.Top - 46f) : MathF.Min(vpH - 52f, anchor.Bottom + 4f);
            var left = Math.Clamp(anchor.Right - menuWidth, 12f, MathF.Max(12f, vpW - menuWidth - 12f));
            posStyle = $"position:fixed;top:{top:0.#}px;left:{left:0.#}px;min-width:{menuWidth:0.#}px;z-index:8601;";
        }
        else
        {
            posStyle = $"position:fixed;bottom:56px;right:120px;min-width:{menuWidth:0.#}px;z-index:8601;";
        }

        var itemHover = enabled && (_hoveredKey == "replace-older" || _focusedKey == "replace-older");
        var itemBg = itemHover ? "var(--interaction-hover)" : "transparent";
        var itemFocusShadow = enabled && _focusedKey == "replace-older" ? "box-shadow:var(--focus-outline-shadow);" : "";
        var itemOpacity = enabled ? "1" : "var(--interaction-disabled-opacity)";
        var itemCursor = enabled ? "pointer" : "default";

        void RunReplaceOlder()
        {
            if (!enabled) return;
            CloseReplaceMenu();
            _onChoose(FileConflictAction.ReplaceOlder);
        }

        var item = new Div
        {
            Ref = enabled ? _replaceOlderItemRef : null,
            Style = $"min-height:30px;padding:0 10px;border-radius:var(--interaction-radius);display:flex;flex-direction:row;align-items:center;background:{itemBg};{itemFocusShadow}color:var(--text-primary);font-size:var(--font-size-body);opacity:{itemOpacity};cursor:{itemCursor};white-space:nowrap;outline:none;transition:background-color 110ms ease;",
            OnClick = e =>
            {
                e?.StopPropagation();
                RunReplaceOlder();
            },
            OnFocus = enabled ? _ => { if (_focusedKey != "replace-older") { _focusedKey = "replace-older"; RequestRefresh(); } } : null,
            OnBlur = enabled ? _ => { if (_focusedKey == "replace-older") { _focusedKey = null; RequestRefresh(); } } : null,
            OnKeyDown = enabled
                ? ke =>
                {
                    if (ke == null || ke.DefaultPrevented || ke.IsPropagationStopped) return;
                    if (ke.Modifiers != AwKeyModifiers.None) return;
                    if (ke.Key == "Escape")
                    {
                        ke.PreventDefault();
                        ke.StopPropagation();
                        TryHandleEscape();
                    }
                    else if (FileDragService.IsSpaceKey(ke)
                        || string.Equals(ke.Key, "Enter", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ke.Key, "Return", StringComparison.OrdinalIgnoreCase))
                    {
                        ke.PreventDefault();
                        ke.StopPropagation();
                        RunReplaceOlder();
                    }
                }
                : null,
            OnPointerEnter = _ =>
            {
                if (enabled) { _hoveredKey = "replace-older"; RequestRefresh(); }
            },
            OnPointerLeave = _ =>
            {
                if (_hoveredKey == "replace-older") { _hoveredKey = null; RequestRefresh(); }
            }
        };
        if (enabled)
            item.TabIndex = 0;
        item.Attributes["role"] = "menuitem";
        item.Attributes["aria-label"] = replaceOlderLabel;
        item.Attributes["aria-disabled"] = enabled ? "false" : "true";
        item.Attributes["data-action"] = "replace-older";
        item.Children.Add(new Span(replaceOlderLabel));

        var menuInner = new Div
        {
            Ref = _replaceMenuRef,
            Style = "position:relative;z-index:1;width:100%;padding:6px;display:flex;flex-direction:column;gap:2px;box-sizing:border-box;",
            OnClick = e => e?.StopPropagation()
        };
        menuInner.Attributes["role"] = "menu";
        menuInner.Attributes["data-role"] = "conflict-replace-menu";
        menuInner.Children.Add(item);

        root.Children.Add(AwBackdropGlassSurface.CreatePopupHost(
            menuInner,
            posStyle,
            cornerRadius: 10f,
            isDarkOverride: dark));
    }
}
