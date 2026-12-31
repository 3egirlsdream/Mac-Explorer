using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwA.Arc;
using AwAUI.UI;
using Input = global::AwAUI.UI.Input;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using AwKeyModifiers = global::AwAUI.Platform.KeyModifiers;
using AwPointerButtons = global::AwAUI.Platform.PointerButtons;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// 1:1 AwAUI text &amp; Markdown source editor matching Views/MarkdownEditorView.axaml(.cs),
/// Assets/MarkdownEditorTokens.axaml, and Assets/MarkdownEditorStyles.axaml:
/// - Backed by <see cref="EditorSession"/> and <see cref="MacExplorer.Services.Markdown.MarkdownDocument"/>
///   (encoding/BOM/newline preservation, optimistic external change detection, safe Save &amp; Save As,
///   failed-read non-editable protection, ZIP archive writeback support, and unsaved-changes close guard).
/// - 52px FileHeader (title + 6px blue dirty dot + decoded path + non-MD search button + Save As + Save + Close).
/// - 38px 4-group Markdown toolbar (Undo/Redo | Heading H1-H6, Bold, Italic, Quote | Bullet, Numbered, Task |
///   Link, Image, CodeBlock, Table, Find) + 3-mode Source/Split/Preview switcher.
/// - Expandable Find/Replace bar (wrap-around prev/next, match case, replace, replace all).
/// - Error banner, resizable split source/preview body, 26px status bar (status/encoding/EOL/lines + caret),
///   and in-editor unsaved-changes close confirmation overlay.
/// </summary>
public sealed class MarkdownEditorView : global::AwAUI.UI.Component
{
    private readonly string _filePath;
    private readonly Func<byte[], byte[], CancellationToken, Task>? _writeArchive;
    private readonly EditorSession _session;
    private readonly bool _ownsSession;
    private readonly Ref<Element> _paneGridRef = new();
    private readonly CodeEditorSelectionBridge _editorBridge;

    private Action _onClose;
    private ILocalizationService? _language;
    private Action<bool>? _themeChangedHandler;
    private global::AwA.Arc.Markdown? _preview;
    private int _lastPreviewVersion = -1;
    private bool _resizingSplit;
    private bool _notifiedClose;
    private bool _requestCloseSubscribed;
    private bool _searchInputActive;

    public event EventHandler? RequestClose;

    /// <summary>Optional hook for MainShellView to capture the mounted instance for shortcut &amp; close-guard routing.</summary>
    public Action<MarkdownEditorView>? OnBind { get; set; }

    /// <summary>
    /// Controls whether <see cref="Session"/> is disposed when the view unmounts.
    /// Defaults to <c>true</c> for self-owned sessions and <c>false</c> when a host-retained session is supplied.
    /// </summary>
    public bool DisposeSessionOnUnmount { get; set; }

    public EditorSession Session => _session;
    internal CodeEditorSelectionBridge EditorBridge => _editorBridge;
    public string? FilePath => _session.FilePath;
    public string RequestedPath => _session.RequestedPath;
    public bool HasUnsavedChanges => _session.HasUnsavedChanges;
    public bool CanCloseImmediately => _session.CanCloseImmediately;

    /// <summary>Original 2-parameter constructor preserved for MainShellView compatibility.</summary>
    public MarkdownEditorView(string filePath, Action onClose)
        : this(filePath, onClose, writeArchive: null, session: null)
    {
    }

    /// <summary>
    /// Extended constructor supporting ZIP archive writeback and host-retained <see cref="EditorSession"/>
    /// so unsaved edits, undo history, search state, and mode survive tab switches.
    /// </summary>
    public MarkdownEditorView(
        string filePath,
        Action onClose,
        Func<byte[], byte[], CancellationToken, Task>? writeArchive = null,
        EditorSession? session = null)
    {
        _filePath = filePath ?? string.Empty;
        _onClose = onClose ?? (() => { });
        _writeArchive = writeArchive;
        if (session != null)
        {
            _session = session;
            _ownsSession = false;
            DisposeSessionOnUnmount = false;
        }
        else
        {
            _session = new EditorSession();
            _ownsSession = true;
            DisposeSessionOnUnmount = true;
            _session.RequestClose += OnSessionRequestClose;
            _requestCloseSubscribed = true;
        }
        _editorBridge = new CodeEditorSelectionBridge(_session, () => _searchInputActive = false);
    }

    public Task<bool> OpenAsync(string path, Func<byte[], byte[], CancellationToken, Task>? writeArchive = null)
        => _session.OpenAsync(path, writeArchive);

    public Task<bool> SaveAsync(bool saveAs = false)
        => _session.SaveAsync(saveAs);

    /// <summary>
    /// Host-callable close guard (tab close, navigation away, or window shutdown).
    /// Prompts Save / Discard / Cancel when dirty; blocks close if Save fails.
    /// </summary>
    public Task<bool> TryCloseAsync()
        => _session.TryCloseAsync();

    public void ShowError(string message)
        => _session.ShowError(message);

    /// <summary>
    /// Host-callable window tunnel shortcut handler (mirrors Avalonia MainWindow -> MarkdownEditorView.HandleWindowKeyDown).
    /// Returns <c>true</c> when the shortcut was handled by the editor.
    /// </summary>
    public bool HandleWindowKeyDown(KeyEvent e)
    {
        if (e == null || e.IsComposing || e.DefaultPrevented || _session.IsDisposed)
            return false;

        var isNativeInput = ShortcutDispatcher.IsTextInputElement(e.Target);
        var inSearchInput = _session.IsSearchVisible && _searchInputActive && isNativeInput;
        var inEditor = !inSearchInput && ((_session.HasDocument && _session.Mode != EditorViewMode.Preview) || isNativeInput);
        if (inEditor)
            _editorBridge.SyncSelectionFromEditor();

        var wasSearchVisible = _session.IsSearchVisible;
        var handled = _session.HandleKey(e.Key, e.Modifiers, inEditor, inSearchInput);
        if (handled)
        {
            if (wasSearchVisible && !_session.IsSearchVisible)
            {
                _searchInputActive = false;
                SyncPreviewSearch(string.Empty);
            }
            e.PreventDefault();
            e.StopPropagation();
        }
        return handled;
    }

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
        => CanAdoptProps(other);

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not MarkdownEditorView next) return false;
        if (!string.Equals(_filePath, next._filePath, StringComparison.Ordinal)) return false;
        if (!ReferenceEquals(_writeArchive, next._writeArchive)) return false;
        return (_ownsSession && next._ownsSession) || ReferenceEquals(_session, next._session);
    }

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not MarkdownEditorView next) return;
        _onClose = next._onClose;
        OnBind = next.OnBind;
        OnBind?.Invoke(this);
    }

    protected override void OnMount()
    {
        base.OnMount();
        _session.StateChanged += OnSessionStateChanged;
        if (!_requestCloseSubscribed)
        {
            _session.RequestClose += OnSessionRequestClose;
            _requestCloseSubscribed = true;
        }
        _language = LocalizationService.Current;
        if (_language != null)
            _language.LanguageChanged += OnInterfaceLanguageChanged;
        _themeChangedHandler = _ => PostInvalidate();
        ThemeStylesheet.Changed += _themeChangedHandler;
        OnBind?.Invoke(this);

        if (!_session.HasOpenedOnce && !string.IsNullOrWhiteSpace(_filePath))
            _ = _session.OpenAsync(_filePath, _writeArchive);
    }

    protected override void OnUnmount()
    {
        _session.StateChanged -= OnSessionStateChanged;
        if (_requestCloseSubscribed)
        {
            _session.RequestClose -= OnSessionRequestClose;
            _requestCloseSubscribed = false;
        }
        if (_language != null)
        {
            _language.LanguageChanged -= OnInterfaceLanguageChanged;
            _language = null;
        }
        if (_themeChangedHandler != null)
        {
            ThemeStylesheet.Changed -= _themeChangedHandler;
            _themeChangedHandler = null;
        }
        _editorBridge.Detach();
        _searchInputActive = false;
        _preview = null;
        if (_ownsSession && DisposeSessionOnUnmount && !_session.IsDisposed)
            _session.Dispose();
        base.OnUnmount();
    }

    private void OnSessionStateChanged()
    {
        if (_preview != null && _lastPreviewVersion != _session.PreviewRefreshVersion)
        {
            _lastPreviewVersion = _session.PreviewRefreshVersion;
            try { _preview.RefreshMarkdown(_session.Text); } catch { }
        }
        PostInvalidate();
    }

    private void OnSessionRequestClose(object? sender, EventArgs e)
    {
        if (_notifiedClose) return;
        _notifiedClose = true;
        Action invoke = () =>
        {
            RequestClose?.Invoke(this, EventArgs.Empty);
            _onClose();
        };
        if (IsMounted)
            Dispatcher.UIThread.Post(invoke);
        else
            invoke();
    }

    private void OnInterfaceLanguageChanged() => PostInvalidate();

    private void PostInvalidate()
    {
        if (!IsMounted) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted) return;
            _editorBridge.ApplyPendingSelection();
            Invalidate();
        });
    }

    private void ApplyFormat(string action)
    {
        _editorBridge.SyncSelectionFromEditor();
        _session.ApplyFormat(action);
    }

    private void RunFind(bool backwards)
    {
        _editorBridge.SyncSelectionFromEditor();
        _session.Find(backwards);
        SyncPreviewSearch(_session.FindQuery);
    }

    private void RunReplaceCurrent()
    {
        _editorBridge.SyncSelectionFromEditor();
        _session.ReplaceCurrent();
    }

    private void RunReplaceAll()
    {
        _editorBridge.SyncSelectionFromEditor();
        _session.ReplaceAll();
    }

    private string DetectLanguage()
    {
        var name = !string.IsNullOrEmpty(_session.Title) ? _session.Title : _filePath;
        return Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".md" or ".markdown" or ".mdx" => "markdown",
            ".cs" => "csharp",
            ".json" or ".jsonc" => "json",
            ".js" or ".mjs" or ".cjs" or ".jsx" => "javascript",
            ".ts" or ".mts" or ".cts" or ".tsx" => "typescript",
            ".py" => "python",
            ".rs" => "rust",
            ".xml" or ".axaml" or ".xaml" or ".csproj" or ".props" or ".targets" or ".plist" or ".svg" => "xml",
            ".css" or ".scss" or ".less" => "css",
            ".html" or ".htm" => "html",
            ".sh" or ".zsh" or ".bash" => "shell",
            ".yaml" or ".yml" => "yaml",
            ".sql" => "sql",
            ".c" or ".h" => "c",
            ".cpp" or ".cc" or ".cxx" or ".hpp" or ".mm" or ".m" => "cpp",
            ".swift" => "swift",
            ".go" => "go",
            ".java" => "java",
            ".rb" => "ruby",
            _ => "plaintext"
        };
    }

    private async void TriggerSave(bool saveAs)
    {
        var ok = await _session.SaveAsync(saveAs);
        if (ok && IsMounted)
            ToastManager.Show(LocalizationText.Get("已保存") + " " + _session.Title, "success", 1600);
    }

    private void TriggerClose()
    {
        _ = _session.TryCloseAsync();
    }

    private void SyncPreviewSearch(string query)
    {
        if (_preview == null) return;
        try
        {
            if (string.IsNullOrEmpty(query)) _preview.ClearSearch();
            else _preview.Find(query, _session.MatchCase);
        }
        catch { }
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        // Exact palette from Assets/MarkdownEditorTokens.axaml
        var surfaceBg = dark ? "#232325" : "#FFFFFF";
        var subtleBg = dark ? "#1D1D1F" : "#FAFAFB";
        var hoverBg = dark ? "#353539" : "#F2F2F7";
        var dividerBg = dark ? "#363639" : "#EBECEF";
        var textFg = dark ? "#F5F5F7" : "#1D1D1F";
        var mutedFg = dark ? "#A1A1A7" : "#98989D";
        var accentBg = dark ? "#0A74EB" : "#007AFF";

        var root = new Div
        {
            TabIndex = 0,
            Style = $"position:relative;flex:1;display:flex;flex-direction:column;min-width:0;min-height:0;overflow:hidden;background:{surfaceBg};color:{textFg};outline:none;",
            OnClick = _ =>
            {
                if (_session.IsHeadingMenuOpen)
                {
                    _session.IsHeadingMenuOpen = false;
                    Invalidate();
                }
            },
            OnKeyDown = ke =>
            {
                if (HandleWindowKeyDown(ke))
                    return;
                // Do not let unhandled editor shortcuts leak to the file manager shell.
                if (ke.HasPrimaryModifier)
                    ke.StopPropagation();
            }
        };

        var layoutBlocked = _session.IsCloseConfirmVisible || _session.IsInputBlocked;
        var editorLayout = new Div
        {
            Style = layoutBlocked
                ? "flex:1;display:flex;flex-direction:column;min-width:0;min-height:0;overflow:hidden;pointer-events:none;opacity:0.92;"
                : "flex:1;display:flex;flex-direction:column;min-width:0;min-height:0;overflow:hidden;"
        };

        // Row 0: FileHeader (52px, padding 0 16px, bottom 1px divider)
        editorLayout.Children.Add(BuildFileHeader(dividerBg, textFg, mutedFg, accentBg));

        // Row 1: MarkdownToolbar (4 groups + 3-mode switcher; hidden for plain text files)
        if (_session.IsMarkdown)
            editorLayout.Children.Add(BuildMarkdownToolbar(dark, surfaceBg, hoverBg, dividerBg));

        // Row 2: Expandable Find / Replace bar
        if (_session.IsSearchVisible)
            editorLayout.Children.Add(BuildSearchBar(dark, dividerBg, mutedFg, accentBg));

        // Row 3: Error banner (failed read, save failure, external change conflict)
        if (!string.IsNullOrEmpty(_session.ErrorMessage))
            editorLayout.Children.Add(BuildErrorBanner(dividerBg));

        // Row 4: Source / Split / Preview body
        editorLayout.Children.Add(BuildBody(dark, surfaceBg, subtleBg, dividerBg, mutedFg));

        // Row 5: Status bar (26px)
        editorLayout.Children.Add(BuildStatusBar(subtleBg, dividerBg, mutedFg));

        root.Children.Add(editorLayout);

        // Unsaved-changes confirmation overlay
        if (_session.IsCloseConfirmVisible)
            root.Children.Add(BuildCloseConfirmOverlay());

        return root;
    }

    private Div BuildFileHeader(string dividerBg, string textFg, string mutedFg, string accentBg)
    {
        var header = new Div
        {
            Style = $"height:52px;min-height:52px;padding:0 16px;display:flex;flex-direction:row;align-items:center;gap:8px;border-bottom:1px solid {dividerBg};flex-shrink:0;"
        };

        var left = new Div
        {
            Style = "flex:1;min-width:0;display:flex;flex-direction:column;justify-content:center;gap:2px;overflow:hidden;"
        };
        var titleRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;min-width:0;overflow:hidden;"
        };
        titleRow.Children.Add(new Span(_session.Title)
        {
            Style = $"font-size:14px;font-weight:600;color:{textFg};white-space:nowrap;overflow:hidden;text-overflow:ellipsis;min-width:0;"
        });
        if (_session.IsDirty)
        {
            titleRow.Children.Add(new Div
            {
                Style = $"width:6px;height:6px;min-width:6px;min-height:6px;margin-left:6px;border-radius:999px;background:{accentBg};flex-shrink:0;pointer-events:none;"
            });
        }
        left.Children.Add(titleRow);

        if (!string.IsNullOrEmpty(_session.DisplayPath))
        {
            left.Children.Add(new Span(_session.DisplayPath)
            {
                Style = $"font-size:11px;color:{mutedFg};white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
            });
        }
        header.Children.Add(left);

        var right = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-shrink:0;"
        };

        // Plain-text files put Find in the file header bar (AGENTS.md & Views/MarkdownEditorView.axaml).
        if (!_session.IsMarkdown)
        {
            right.Children.Add(GlobalControls.Button(
                null,
                () => _session.ShowSearch(),
                "ghost",
                compact: true,
                iconPath: AppIcons.Search,
                iconSize: 15,
                title: LocalizationText.Get("ui.305"),
                isIconOnly: true,
                enabled: _session.HasDocument));
        }

        right.Children.Add(GlobalControls.Button(
            LocalizationText.Get("ui.287"),
            () => TriggerSave(saveAs: true),
            "ghost",
            compact: true,
            title: LocalizationText.Get("ui.288"),
            enabled: _session.CanSaveAs));

        right.Children.Add(GlobalControls.Button(
            LocalizationText.Get("ui.095"),
            () => TriggerSave(saveAs: false),
            _session.IsDirty ? "primary" : "secondary",
            compact: true,
            title: LocalizationText.Get("ui.280"),
            enabled: _session.CanSave));

        right.Children.Add(GlobalControls.Button(
            null,
            TriggerClose,
            "ghost",
            compact: true,
            iconPath: AppIcons.Close,
            iconSize: 14,
            title: LocalizationText.Get("ui.283"),
            isIconOnly: true));

        header.Children.Add(right);
        return header;
    }

    private Div BuildMarkdownToolbar(bool dark, string surfaceBg, string hoverBg, string dividerBg)
    {
        var bar = new Div
        {
            Style = $"position:relative;min-height:38px;padding:4px 16px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;border-bottom:1px solid {dividerBg};flex-shrink:0;overflow:visible;z-index:20;"
        };

        var toolsEnabled = _session.HasDocument && !_session.IsCloseConfirmVisible && !_session.IsInputBlocked;
        var tools = new Div
        {
            Style = "flex:1;min-width:0;display:flex;flex-direction:row;flex-wrap:wrap;align-items:center;row-gap:2px;overflow:visible;"
        };

        Div ToolDivider() => new()
        {
            Style = $"width:1px;height:14px;margin:0 6px;background:{dividerBg};flex-shrink:0;"
        };

        Div ToolButton(string icon, string tipKey, Action onClick, bool enabled) =>
            GlobalControls.Button(
                null,
                onClick,
                "ghost",
                compact: true,
                iconPath: icon,
                iconSize: 15,
                title: LocalizationText.Get(tipKey),
                isIconOnly: true,
                enabled: enabled);

        // Group 1: History (Undo / Redo)
        var g1 = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:1px;" };
        g1.Children.Add(ToolButton(AppIcons.ArrowUndo, "ui.293", () => _session.Undo(), toolsEnabled && _session.CanUndo));
        g1.Children.Add(ToolButton(AppIcons.ArrowRedo, "ui.312", () => _session.Redo(), toolsEnabled && _session.CanRedo));
        tools.Children.Add(g1);

        // Group 2: Typography & Blocks (Heading menu H1..H6, Bold, Italic, Quote)
        var g2 = new Div { Style = "position:relative;display:flex;flex-direction:row;align-items:center;gap:1px;overflow:visible;" };
        g2.Children.Add(ToolDivider());

        var headingWrap = new Div { Style = "position:relative;overflow:visible;" };
        var headingBtn = GlobalControls.Button(
            null,
            () =>
            {
                _session.IsHeadingMenuOpen = !_session.IsHeadingMenuOpen;
                Invalidate();
            },
            _session.IsHeadingMenuOpen ? "secondary" : "ghost",
            compact: true,
            iconPath: AppIcons.TextHeader1,
            iconSize: 15,
            title: LocalizationText.Get("ui.307"),
            isIconOnly: true,
            enabled: toolsEnabled);
        headingBtn.OnClick = toolsEnabled
            ? e =>
            {
                e.StopPropagation();
                _session.IsHeadingMenuOpen = !_session.IsHeadingMenuOpen;
                Invalidate();
            }
            : null;
        headingWrap.Children.Add(headingBtn);

        if (_session.IsHeadingMenuOpen && toolsEnabled)
            headingWrap.Children.Add(BuildHeadingMenu(dark));

        g2.Children.Add(headingWrap);
        g2.Children.Add(ToolButton(AppIcons.TextBold, "ui.310", () => ApplyFormat("Bold"), toolsEnabled));
        g2.Children.Add(ToolButton(AppIcons.TextItalic, "ui.296", () => ApplyFormat("Italic"), toolsEnabled));
        g2.Children.Add(ToolButton(AppIcons.TextQuote, "ui.289", () => ApplyFormat("Quote"), toolsEnabled));
        tools.Children.Add(g2);

        // Group 3: Lists (Bullet, Numbered, Task)
        var g3 = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:1px;" };
        g3.Children.Add(ToolDivider());
        g3.Children.Add(ToolButton(AppIcons.TextBulletList, "ui.297", () => ApplyFormat("Bullet"), toolsEnabled));
        g3.Children.Add(ToolButton(AppIcons.TextNumberListLtr, "ui.302", () => ApplyFormat("Numbered"), toolsEnabled));
        g3.Children.Add(ToolButton(AppIcons.TaskListSquareLtr, "ui.277", () => ApplyFormat("Task"), toolsEnabled));
        tools.Children.Add(g3);

        // Group 4: Inserts & Find (Link, Image, CodeBlock, Table, Find)
        var g4 = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:1px;" };
        g4.Children.Add(ToolDivider());
        g4.Children.Add(ToolButton(AppIcons.Link, "ui.313", () => ApplyFormat("Link"), toolsEnabled));
        g4.Children.Add(ToolButton(AppIcons.Image, "ui.160", () => ApplyFormat("Image"), toolsEnabled));
        g4.Children.Add(ToolButton(AppIcons.Code, "ui.276", () => ApplyFormat("CodeBlock"), toolsEnabled));
        g4.Children.Add(ToolButton(AppIcons.Table, "ui.311", () => ApplyFormat("Table"), toolsEnabled));
        g4.Children.Add(ToolButton(AppIcons.Search, "ui.305", () => _session.ShowSearch(), toolsEnabled));
        tools.Children.Add(g4);

        bar.Children.Add(tools);

        // Right: 3-mode segmented switcher (Source | Split | Preview)
        var modeTrack = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;gap:2px;padding:2px;border-radius:7px;background:{hoverBg};flex-shrink:0;"
        };

        Div ModeBtn(EditorViewMode mode, string icon, string tipKey)
        {
            var active = _session.Mode == mode;
            var iconColor = active
                ? (dark ? "#F5F5F7" : "#1D1D1F")
                : (dark ? "#A1A1A7" : "#6E6E73");
            var btn = new Div
            {
                Style = active
                    ? $"width:26px;height:24px;border-radius:5px;display:flex;align-items:center;justify-content:center;background:{surfaceBg};box-shadow:var(--shadow-pill-active);cursor:pointer;"
                    : "width:26px;height:24px;border-radius:5px;display:flex;align-items:center;justify-content:center;background:transparent;cursor:pointer;",
                OnClick = _ => _session.SetMode(mode)
            };
            btn.Attributes["title"] = LocalizationText.Get(tipKey);
            btn.Children.Add(FluentIcon.Create(icon, 13, iconColor));
            return btn;
        }

        modeTrack.Children.Add(ModeBtn(EditorViewMode.Source, AppIcons.CodeEditor, "ui.308"));
        modeTrack.Children.Add(ModeBtn(EditorViewMode.Split, AppIcons.SplitVertical, "ui.284"));
        modeTrack.Children.Add(ModeBtn(EditorViewMode.Preview, AppIcons.Preview, "ui.314"));
        bar.Children.Add(modeTrack);

        return bar;
    }

    private Div BuildHeadingMenu(bool dark)
    {
        var popup = new Div
        {
            Style = "position:absolute;top:32px;left:0;min-width:124px;padding:4px;border-radius:8px;background:var(--overlay-panel-surface);box-shadow:var(--shadow-popup);display:flex;flex-direction:column;gap:2px;z-index:60;",
            OnClick = e => e.StopPropagation()
        };
        for (var level = 1; level <= 6; level++)
        {
            var capturedAction = $"H{level}";
            var label = LocalizationText.Get("{0} 级标题", level);
            var item = new Div
            {
                Class = "sidebar-item",
                Style = "height:26px;min-height:26px;padding:0 8px;margin:0;border-radius:6px;display:flex;flex-direction:row;align-items:center;gap:8px;cursor:pointer;",
                OnClick = e =>
                {
                    e.StopPropagation();
                    ApplyFormat(capturedAction);
                }
            };
            item.Children.Add(new Span($"H{level}")
            {
                Style = $"width:20px;font-size:11px;font-weight:600;color:{(dark ? "#9CA3AF" : "#6E6E73")};font-family:var(--font-mono);"
            });
            item.Children.Add(new Span(label)
            {
                Style = "font-size:12px;color:var(--text-primary);white-space:nowrap;"
            });
            popup.Children.Add(item);
        }
        return popup;
    }

    private Div BuildSearchBar(bool dark, string dividerBg, string mutedFg, string accentBg)
    {
        var bar = new Div
        {
            Style = "margin:8px 16px 4px 16px;padding:8px 10px;border-radius:8px;background:var(--surface-elevated);box-shadow:var(--shadow-control);display:flex;flex-direction:column;gap:6px;flex-shrink:0;",
            OnPointerDown = _ => _searchInputActive = true
        };

        var inputWrapStyle = $"flex:1;min-width:120px;height:28px;padding:0 8px;border-radius:6px;background:var(--dialog-group-bg);display:flex;flex-direction:row;align-items:center;border:1px solid {dividerBg};";

        // Row 1: Find input | Replace input | Match Case | Close
        var row1 = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-wrap:wrap;"
        };

        var findWrap = new Div { Style = inputWrapStyle };
        findWrap.Children.Add(new Input
        {
            Class = "search-input",
            Placeholder = LocalizationText.Get("ui.304"),
            Value = _session.FindQuery,
            OnInput = e =>
            {
                _searchInputActive = true;
                _session.FindQuery = e.Value ?? string.Empty;
                SyncPreviewSearch(_session.FindQuery);
            },
            OnKeyDown = ke =>
            {
                _searchInputActive = true;
                if (ke.Key == "Escape")
                {
                    ke.PreventDefault();
                    ke.StopPropagation();
                    _searchInputActive = false;
                    _session.HideSearch();
                    SyncPreviewSearch(string.Empty);
                }
                else if (ke.Key == "Enter")
                {
                    ke.PreventDefault();
                    ke.StopPropagation();
                    RunFind(backwards: ke.Modifiers.HasFlag(AwKeyModifiers.Shift));
                }
            }
        });
        row1.Children.Add(findWrap);

        var replaceWrap = new Div { Style = inputWrapStyle };
        replaceWrap.Children.Add(new Input
        {
            Class = "search-input",
            Placeholder = LocalizationText.Get("ui.299"),
            Value = _session.ReplaceQuery,
            OnInput = e =>
            {
                _searchInputActive = true;
                _session.ReplaceQuery = e.Value ?? string.Empty;
            },
            OnKeyDown = ke =>
            {
                _searchInputActive = true;
                if (ke.Key == "Escape")
                {
                    ke.PreventDefault();
                    ke.StopPropagation();
                    _searchInputActive = false;
                    _session.HideSearch();
                    SyncPreviewSearch(string.Empty);
                }
                else if (ke.Key == "Enter")
                {
                    ke.PreventDefault();
                    ke.StopPropagation();
                    RunReplaceCurrent();
                }
            }
        });
        row1.Children.Add(replaceWrap);

        // Match Case checkbox (16px rounded borderless check square per AGENTS.md)
        var matchCaseRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;cursor:pointer;padding:2px 4px;border-radius:5px;flex-shrink:0;",
            OnClick = _ =>
            {
                _session.MatchCase = !_session.MatchCase;
                SyncPreviewSearch(_session.FindQuery);
                Invalidate();
            }
        };
        var checkBox = new Div
        {
            Style = _session.MatchCase
                ? $"width:16px;height:16px;border-radius:4px;background:{accentBg};display:flex;align-items:center;justify-content:center;flex-shrink:0;"
                : "width:16px;height:16px;border-radius:4px;background:var(--checkbox-surface);display:flex;align-items:center;justify-content:center;flex-shrink:0;"
        };
        if (_session.MatchCase)
            checkBox.Children.Add(FluentIcon.Create(AppIcons.Checkmark, 11, "#FFFFFF"));
        matchCaseRow.Children.Add(checkBox);
        matchCaseRow.Children.Add(new Span(LocalizationText.Get("ui.285"))
        {
            Style = "font-size:12px;color:var(--text-primary);white-space:nowrap;"
        });
        row1.Children.Add(matchCaseRow);

        row1.Children.Add(GlobalControls.Button(
            null,
            () =>
            {
                _searchInputActive = false;
                _session.HideSearch();
                SyncPreviewSearch(string.Empty);
            },
            "ghost",
            compact: true,
            iconPath: AppIcons.Close,
            iconSize: 13,
            title: LocalizationText.Get("ui.294"),
            isIconOnly: true));

        bar.Children.Add(row1);

        // Row 2: Prev | Next | Replace | Replace All | SearchMessage
        var row2 = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:4px;flex-wrap:wrap;"
        };
        row2.Children.Add(GlobalControls.Button(
            null,
            () => RunFind(backwards: true),
            "ghost",
            compact: true,
            iconPath: AppIcons.ChevronUp,
            iconSize: 14,
            title: LocalizationText.Get("ui.273"),
            isIconOnly: true));
        row2.Children.Add(GlobalControls.Button(
            null,
            () => RunFind(backwards: false),
            "ghost",
            compact: true,
            iconPath: AppIcons.ChevronDown,
            iconSize: 14,
            title: LocalizationText.Get("ui.274"),
            isIconOnly: true));
        row2.Children.Add(GlobalControls.Button(
            LocalizationText.Get("ui.298"),
            RunReplaceCurrent,
            "ghost",
            compact: true,
            title: LocalizationText.Get("ui.301"),
            enabled: _session.CanEdit));
        row2.Children.Add(GlobalControls.Button(
            LocalizationText.Get("ui.281"),
            RunReplaceAll,
            "ghost",
            compact: true,
            title: LocalizationText.Get("ui.300"),
            enabled: _session.CanEdit));
        row2.Children.Add(new Div { Style = "flex:1;" });
        if (!string.IsNullOrEmpty(_session.SearchMessage))
        {
            row2.Children.Add(new Span(_session.SearchMessage)
            {
                Style = $"font-size:11px;color:{mutedFg};white-space:normal;"
            });
        }
        bar.Children.Add(row2);

        return bar;
    }

    private Div BuildErrorBanner(string dividerBg)
    {
        var banner = new Div
        {
            Style = $"padding:10px 18px;background:var(--surface-elevated);border-bottom:1px solid {dividerBg};display:flex;flex-direction:row;align-items:center;gap:10px;flex-shrink:0;"
        };
        banner.Children.Add(FluentIcon.Create(AppIcons.Warning, 15, ThemeStylesheet.IsDark ? "#EBC16A" : "#946200"));
        banner.Children.Add(new Span(_session.ErrorMessage ?? string.Empty)
        {
            Style = "flex:1;min-width:0;font-size:12.5px;color:var(--text-primary);white-space:normal;user-select:text;"
        });
        if (_session.HasExternalConflict && _session.CanSaveAs)
        {
            banner.Children.Add(GlobalControls.Button(
                LocalizationText.Get("ui.287"),
                () => TriggerSave(saveAs: true),
                "secondary",
                compact: true,
                title: LocalizationText.Get("ui.288")));
        }
        return banner;
    }

    private Div BuildBody(bool dark, string surfaceBg, string subtleBg, string dividerBg, string mutedFg)
    {
        var showSource = _session.Mode != EditorViewMode.Preview;
        var showPreview = _session.IsMarkdown && _session.Mode != EditorViewMode.Source;
        var isSplit = showSource && showPreview;

        var body = new Div
        {
            Ref = _paneGridRef,
            Style = "flex:1;display:flex;flex-direction:row;min-width:0;min-height:0;overflow:hidden;position:relative;",
            OnPointerMove = e =>
            {
                if (!_resizingSplit || !isSplit) return;
                var hostEl = _paneGridRef.Current;
                if (hostEl == null) return;
                var rect = hostEl.GetBoundingClientRect();
                if (rect.Width <= 40f) return;
                var ratio = (e.Position.X - rect.X) / rect.Width;
                _session.SplitRatio = Math.Clamp(ratio, 0.2, 0.8);
                Invalidate();
            },
            OnPointerUp = _ =>
            {
                if (_resizingSplit)
                {
                    _resizingSplit = false;
                    Invalidate();
                }
            },
            OnPointerCancel = _ =>
            {
                if (_resizingSplit)
                {
                    _resizingSplit = false;
                    Invalidate();
                }
            }
        };

        if (showSource)
        {
            var sourceBg = isSplit ? subtleBg : surfaceBg;
            var sourceWidthStyle = isSplit
                ? $"flex:0 0 {_session.SplitRatio * 100.0:0.##}%;min-width:140px;"
                : "flex:1;min-width:0;";
            var sourcePane = new Div
            {
                Style = $"{sourceWidthStyle}min-height:0;display:flex;flex-direction:column;background:{sourceBg};overflow:hidden;",
                OnPointerDown = _ => _searchInputActive = false
            };

            if (_session.HasDocument)
            {
                var (editorKey, editorText, syncVersion) = _editorBridge.GetEditorProps();
                var editor = new CodeEditor
                {
                    Key = editorKey,
                    Text = editorText,
                    LanguageId = DetectLanguage(),
                    ShowLineNumbers = true,
                    ShowMinimap = false,
                    WordWrap = true,
                    Borderless = true,
                    FontSize = 13,
                    UseVsCodeDarkModernPalette = dark,
                    InlineStyle = "flex:1;min-width:0;min-height:0;height:100%;",
                    OnReady = mounted =>
                    {
                        if (!IsMounted) return;
                        _editorBridge.HandleReady(new ArcCodeEditorSelectionTarget(mounted), mounted, syncVersion);
                    },
                    OnTextChanged = next => _editorBridge.HandleTextChanged(next, syncVersion),
                    OnCursorSelectionChanged = e =>
                    {
                        if (e?.Selection is not { } sel) return;
                        _editorBridge.HandleCursorSelectionChanged(
                            sel.StartLineNumber,
                            sel.StartColumn,
                            sel.EndLineNumber,
                            sel.EndColumn,
                            syncVersion);
                    }
                };
                sourcePane.Children.Add(editor);
            }
            else
            {
                _editorBridge.Detach();
                // Failed read or still loading: non-editable read-only placeholder surface.
                sourcePane.Children.Add(new Div
                {
                    Style = "flex:1;display:flex;align-items:center;justify-content:center;padding:24px;",
                    Children =
                    {
                        new Span(_session.IsLoading
                            ? LocalizationText.Get("正在读取…")
                            : LocalizationText.Get("未打开可编辑的文档"))
                        {
                            Style = $"font-size:13px;color:{mutedFg};"
                        }
                    }
                });
            }

            body.Children.Add(sourcePane);
        }
        else
        {
            _editorBridge.Detach();
        }

        if (isSplit)
        {
            // 9px draggable split handle centered over a 1px hairline divider (matches Views/MarkdownEditorView.axaml).
            var divider = new Div
            {
                Style = "position:relative;width:1px;min-width:1px;flex-shrink:0;display:flex;align-items:stretch;justify-content:center;overflow:visible;z-index:5;"
            };
            divider.Children.Add(new Div
            {
                Style = $"width:1px;height:100%;background:{dividerBg};pointer-events:none;"
            });
            divider.Children.Add(new Div
            {
                Style = "position:absolute;top:0;bottom:0;left:-4px;width:9px;cursor:col-resize;background:transparent;",
                OnPointerDown = e =>
                {
                    if (e.Button != AwPointerButtons.Left) return;
                    e.StopPropagation();
                    _resizingSplit = true;
                }
            });
            body.Children.Add(divider);
        }

        if (showPreview)
        {
            var previewHost = new Div
            {
                Style = $"flex:1;min-width:0;min-height:0;overflow-y:auto;padding:18px 24px;background:{surfaceBg};"
            };
            _preview = new global::AwA.Arc.Markdown
            {
                Text = _session.Text,
                FontSize = 13.5,
                StyleOverride = StreamMark.AwAUI.Rendering.MarkdownStyle.Default(dark),
                UseMonarchHighlighting = true,
                IsTaskInteractionEnabled = true,
                ImageBaseUri = _session.IsArchiveEntry ? null : Path.GetDirectoryName(_session.FilePath ?? _filePath),
                InlineStyle = "width:100%;min-height:100%;"
            };
            _lastPreviewVersion = _session.PreviewRefreshVersion;
            previewHost.Children.Add(_preview);
            body.Children.Add(AppScrollArea.Wrap(previewHost, key: "md-editor-preview-scroll"));
        }
        else
        {
            _preview = null;
        }

        return body;
    }

    private Div BuildStatusBar(string subtleBg, string dividerBg, string mutedFg)
    {
        var statusBar = new Div
        {
            Style = $"height:26px;min-height:26px;padding:0 16px;border-top:1px solid {dividerBg};background:{subtleBg};display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:12px;flex-shrink:0;"
        };
        statusBar.Children.Add(new Span(_session.GetStatusText())
        {
            Style = $"font-size:11px;color:{mutedFg};white-space:nowrap;overflow:hidden;text-overflow:ellipsis;min-width:0;font-variant-numeric:tabular-nums;"
        });
        statusBar.Children.Add(new Span(_session.GetCaretText())
        {
            Style = $"font-size:11px;color:{mutedFg};white-space:nowrap;flex-shrink:0;font-variant-numeric:tabular-nums;"
        });
        return statusBar;
    }

    private Div BuildCloseConfirmOverlay()
    {
        var overlay = new Div
        {
            Style = "position:absolute;inset:0;z-index:100;background:var(--overlay-bg);display:flex;align-items:center;justify-content:center;padding:24px;",
            OnClick = e => e.StopPropagation()
        };

        var card = new Div
        {
            Style = "width:100%;max-width:460px;padding:20px;border-radius:12px;background:var(--overlay-panel-surface);box-shadow:var(--shadow-popup);display:flex;flex-direction:column;gap:14px;"
        };
        card.Children.Add(new Span(LocalizationText.Get("ui.278"))
        {
            Style = "font-size:16px;font-weight:500;color:var(--text-primary);"
        });
        card.Children.Add(new Span(LocalizationText.Get("ui.303"))
        {
            Style = "font-size:13px;color:var(--text-secondary);white-space:normal;line-height:20px;"
        });

        var actions = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:8px;"
        };
        actions.Children.Add(GlobalControls.Button(
            LocalizationText.Get("ui.094"),
            () => _session.ResolveCloseConfirm(EditorCloseChoice.Cancel),
            "secondary"));

        var discardBtn = GlobalControls.Button(
            LocalizationText.Get("ui.275"),
            () => _session.ResolveCloseConfirm(EditorCloseChoice.Discard),
            "secondary");
        discardBtn.Style = "background:var(--danger);color:var(--btn-danger-fg);box-shadow:none;";
        actions.Children.Add(discardBtn);

        actions.Children.Add(GlobalControls.Button(
            LocalizationText.Get("ui.279"),
            () => _session.ResolveCloseConfirm(EditorCloseChoice.Save),
            "primary"));

        card.Children.Add(actions);
        overlay.Children.Add(card);
        return overlay;
    }

    private sealed class ArcCodeEditorSelectionTarget(CodeEditor editor) : ICodeEditorSelectionTarget
    {
        public bool IsSameTarget(object? rawTarget) => ReferenceEquals(editor, rawTarget);

        public (int StartLine, int StartColumn, int EndLine, int EndColumn)? GetSelection()
        {
            try
            {
                if (editor.GetSelection() is not { } sel) return null;
                return (sel.StartLineNumber, sel.StartColumn, sel.EndLineNumber, sel.EndColumn);
            }
            catch
            {
                return null;
            }
        }

        public void SetSelection(int startLine, int startColumn, int endLine, int endColumn, string source)
            => editor.SetSelection(
                new global::AwA.Arc.Editor.TextSelection(startLine, startColumn, endLine, endColumn),
                source);

        public void RevealRangeInCenterIfOutsideViewport(int startLine, int startColumn, int endLine, int endColumn)
            => editor.RevealRangeInCenterIfOutsideViewport(
                new global::AwA.Arc.Editor.TextRange(startLine, startColumn, endLine, endColumn));
    }
}

internal interface ICodeEditorSelectionTarget
{
    bool IsSameTarget(object? rawTarget);
    (int StartLine, int StartColumn, int EndLine, int EndColumn)? GetSelection();
    void SetSelection(int startLine, int startColumn, int endLine, int endColumn, string source);
    void RevealRangeInCenterIfOutsideViewport(int startLine, int startColumn, int endLine, int endColumn);
}

/// <summary>
/// Bidirectional selection and text synchronization bridge between <see cref="EditorSession"/>
/// and a mounted <see cref="CodeEditor"/> instance. Keeps <see cref="CodeEditor"/> Key/Text stable
/// during typing, selection, and scrolling, while pushing programmatic selections (Find, Format,
/// Undo/Redo, Replace, remount) without feedback loops.
/// </summary>
internal sealed class CodeEditorSelectionBridge
{
    private const string SelectionSource = "fkfinder.session";

    private readonly EditorSession _session;
    private readonly Action? _onEditorInteraction;

    private ICodeEditorSelectionTarget? _mountedEditor;
    private int _mountedEditorSyncVersion = -1;
    private int _lastAppliedSelectionVersion = -1;
    private bool _hasBuiltProps;
    private int _propSyncVersion = -1;
    private string _propText = string.Empty;
    private string _propKey = string.Empty;
    private bool _suppressEditorFeedback;

    public CodeEditorSelectionBridge(EditorSession session, Action? onEditorInteraction = null)
    {
        _session = session;
        _onEditorInteraction = onEditorInteraction;
    }

    public (string Key, string Text, int SyncVersion) GetEditorProps()
    {
        var version = _session.EditorSyncVersion;
        if (!_hasBuiltProps || _propSyncVersion != version)
        {
            _hasBuiltProps = true;
            _propSyncVersion = version;
            _propText = _session.Text;
            _propKey = $"code-editor:{version}";
        }
        return (_propKey, _propText, _propSyncVersion);
    }

    public void HandleReady(ICodeEditorSelectionTarget target, object? rawTarget, int syncVersion)
    {
        if (syncVersion != _session.EditorSyncVersion)
            return;

        if (_mountedEditor != null && _mountedEditor.IsSameTarget(rawTarget) && _mountedEditorSyncVersion == syncVersion)
        {
            ApplyPendingSelection();
            return;
        }

        _mountedEditor = target;
        _mountedEditorSyncVersion = syncVersion;
        _lastAppliedSelectionVersion = -1;
        ApplyPendingSelection();
    }

    public void HandleTextChanged(string? nextText, int syncVersion)
    {
        if (_suppressEditorFeedback || syncVersion != _session.EditorSyncVersion)
            return;

        _onEditorInteraction?.Invoke();
        _session.UpdateTextFromEditor(nextText);
        SyncSelectionFromEditor();
    }

    public void HandleCursorSelectionChanged(int startLine, int startColumn, int endLine, int endColumn, int syncVersion)
    {
        if (_suppressEditorFeedback) return;
        if (syncVersion != _session.EditorSyncVersion) return;
        if (_mountedEditor == null || _mountedEditorSyncVersion != syncVersion) return;
        if (_lastAppliedSelectionVersion != _session.SelectionSyncVersion) return;

        _onEditorInteraction?.Invoke();
        _session.UpdateSelectionFromEditor(startLine, startColumn, endLine, endColumn);
    }

    public void SyncSelectionFromEditor()
    {
        if (_suppressEditorFeedback) return;
        if (_mountedEditor == null || _mountedEditorSyncVersion != _session.EditorSyncVersion) return;
        if (_lastAppliedSelectionVersion != _session.SelectionSyncVersion) return;

        if (_mountedEditor.GetSelection() is { } sel)
            _session.UpdateSelectionFromEditor(sel.StartLine, sel.StartColumn, sel.EndLine, sel.EndColumn);
    }

    public bool ApplyPendingSelection()
    {
        if (_mountedEditor == null) return false;
        if (_mountedEditorSyncVersion != _session.EditorSyncVersion) return false;
        if (_lastAppliedSelectionVersion == _session.SelectionSyncVersion) return false;

        var (startLine, startCol, endLine, endCol) = _session.GetSelectionLineColumns();
        var targetVersion = _session.SelectionSyncVersion;
        _suppressEditorFeedback = true;
        try
        {
            _mountedEditor.SetSelection(startLine, startCol, endLine, endCol, SelectionSource);
            _mountedEditor.RevealRangeInCenterIfOutsideViewport(startLine, startCol, endLine, endCol);
            _lastAppliedSelectionVersion = targetVersion;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            _suppressEditorFeedback = false;
        }
    }

    public void Detach()
    {
        _mountedEditor = null;
        _mountedEditorSyncVersion = -1;
        _lastAppliedSelectionVersion = -1;
        _hasBuiltProps = false;
    }
}
