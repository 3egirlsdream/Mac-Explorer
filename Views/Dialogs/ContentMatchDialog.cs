using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwA.Arc;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Preview;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Views.Dialogs;

internal enum ContentMatchPreviewMode
{
    Text,
    Pdf,
    NativeDocumentMac,
    NativeDocumentWindows,
    IndexedSnippetFallback,
    Unavailable
}

internal sealed record ContentMatchEnvironment(
    bool IsMacOS,
    bool IsWindows,
    Func<string, bool> FileExists,
    Func<string, string, bool> CanUseWindowsShellPreview,
    Func<string, CancellationToken, Task<string>> ReadTextAsync,
    Action<Action>? PostToUi = null,
    Func<string, string, Action, AwWindowsShellPreview>? CreateWindowsShellPreview = null)
{
    public static ContentMatchEnvironment Default { get; } = new(
        IsMacOS: OperatingSystem.IsMacOS(),
        IsWindows: OperatingSystem.IsWindows(),
        FileExists: File.Exists,
        CanUseWindowsShellPreview: AwWindowsShellPreview.CanPreview,
        ReadTextAsync: TextPreviewReader.ReadAsync);
}

/// <summary>
/// Full-page content match preview modal for indexed search hits.
/// Supports bounded async text preview via <see cref="TextPreviewReader"/> (falling back to match snippet
/// on <see cref="TextPreviewTooLargeException"/>), native PDF preview via <see cref="AwDocumentPreviewHost"/>
/// (macOS PDFKit with page + keyword highlight; Windows continuous <see cref="WindowsPdfPages"/> with page
/// scroll navigation), native Office/RTF document preview via <see cref="AwDocumentPreviewHost"/> (macOS
/// Quick Look) or <see cref="AwWindowsShellPreview"/> (Windows out-of-proc IPreviewHandler), and safe
/// zero-file-read indexed snippet / unavailable fallback for unsupported or binary formats.
/// </summary>
public sealed class AwContentMatchView : global::AwAUI.UI.Component
{
    private readonly FileSystemEntry _entry;
    private readonly string _extension;
    private readonly string _keyword;
    private readonly DocumentMatch? _activeMatch;
    private readonly ContentMatchEnvironment _env;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _token;
    private readonly Action<bool> _themeHandler;
    private readonly Action _modalChangedHandler;
    private readonly Action<CodeEditor> _editorReadyHandler;

    private long _modalId;
    private ModalKeyboardScope? _keyboardScope;
    private ContentMatchPreviewMode _mode;
    private AwDocumentPreviewHost? _docHost;
    private AwWindowsShellPreview? _windowsShellHost;
    private bool _hasNavigatedPdf;
    private bool _subscribedModalChanged;
    private bool _testMounted;

    private bool _loading;
    private bool _excerptOnly;
    private string _text = string.Empty;
    private int? _targetLineNumber;
    private ContentMatchSelection? _initialSelection;
    private bool _hasAppliedInitialSelection;
    private string? _error;

    private int _cancelled;
    private int _loadStarted;

    private bool IsActiveHost => IsMounted || _testMounted;

    private AwContentMatchView(
        FileSystemEntry entry,
        string keyword,
        DocumentMatch? initialMatch,
        ContentMatchEnvironment env)
    {
        _entry = entry;
        _extension = PreviewExtensionHelper.NormalizeFromFileName(entry.FullPath);
        _keyword = keyword;
        _activeMatch = initialMatch ?? entry.SearchMatches.FirstOrDefault();
        _env = env;
        _mode = ResolveInitialMode(entry.FullPath, _activeMatch, env);
        _loading = _mode == ContentMatchPreviewMode.Text;
        _token = _lifetime.Token;
        _themeHandler = _ =>
        {
            if (Volatile.Read(ref _cancelled) != 0 || !IsActiveHost)
                return;
            if (_mode is ContentMatchPreviewMode.Pdf or ContentMatchPreviewMode.NativeDocumentMac)
                _docHost?.RefreshAppearance();
            else if (_mode != ContentMatchPreviewMode.NativeDocumentWindows && IsMounted)
                Invalidate();
        };
        _modalChangedHandler = () =>
        {
            if (Volatile.Read(ref _cancelled) != 0 || !IsActiveHost)
                return;
            SyncNativeModalOcclusion();
        };
        _editorReadyHandler = ApplyInitialSelection;
    }

    internal static ContentMatchPreviewMode ResolveInitialMode(
        string fullPath,
        DocumentMatch? activeMatch,
        ContentMatchEnvironment env)
    {
        var ext = PreviewExtensionHelper.NormalizeFromFileName(fullPath);

        if (ext is ".txt" or ".md" or ".markdown")
            return ContentMatchPreviewMode.Text;

        if (PreviewFileClassifier.IsPdf(ext))
            return env.IsMacOS || env.IsWindows
                ? ContentMatchPreviewMode.Pdf
                : ResolveFallbackMode(activeMatch);

        if (PreviewFileClassifier.IsDocument(ext))
        {
            if (env.IsMacOS && !string.IsNullOrWhiteSpace(fullPath) && env.FileExists(fullPath))
                return ContentMatchPreviewMode.NativeDocumentMac;

            if (env.IsWindows
                && !string.IsNullOrWhiteSpace(fullPath)
                && env.FileExists(fullPath)
                && env.CanUseWindowsShellPreview(fullPath, ext))
            {
                return ContentMatchPreviewMode.NativeDocumentWindows;
            }

            return ResolveFallbackMode(activeMatch);
        }

        // Binary and unsupported formats never read file bytes; display indexed snippet or unavailable state only.
        return ResolveFallbackMode(activeMatch);
    }

    private static ContentMatchPreviewMode ResolveFallbackMode(DocumentMatch? activeMatch)
        => !string.IsNullOrWhiteSpace(activeMatch?.Snippet)
            ? ContentMatchPreviewMode.IndexedSnippetFallback
            : ContentMatchPreviewMode.Unavailable;

    public static void Show(FileSystemEntry entry, string? keyword, DocumentMatch? initialMatch = null)
        => GC.KeepAlive(ShowAsync(entry, keyword, initialMatch));

    public static Task ShowAsync(
        FileSystemEntry entry,
        string? keyword,
        DocumentMatch? initialMatch = null,
        Action<Action<object?>>? registerCloser = null)
        => ShowAsyncCore(entry, keyword, initialMatch, registerCloser, ContentMatchEnvironment.Default);

    internal static Task ShowAsyncForTest(
        FileSystemEntry entry,
        string? keyword,
        DocumentMatch? initialMatch,
        Action<Action<object?>>? registerCloser,
        ContentMatchEnvironment env)
        => ShowAsyncCore(entry, keyword, initialMatch, registerCloser, env);

    internal static AwContentMatchView CreateForTest(
        FileSystemEntry entry,
        string? keyword,
        DocumentMatch? initialMatch,
        ContentMatchEnvironment env)
        => new(entry, keyword ?? string.Empty, initialMatch, env);

    private static Task ShowAsyncCore(
        FileSystemEntry entry,
        string? keyword,
        DocumentMatch? initialMatch,
        Action<Action<object?>>? registerCloser,
        ContentMatchEnvironment env)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var normalizedKeyword = keyword ?? string.Empty;

        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = new AwContentMatchView(entry, normalizedKeyword, initialMatch, env);
        long modalId = 0;
        var closed = 0;

        void Finish(object? _)
        {
            if (Interlocked.Exchange(ref closed, 1) != 0)
                return;
            view.CancelLoading();
            tcs.TrySetResult(null);
            if (modalId != 0)
                AwModalHost.Close(modalId);
        }

        void OnDismiss()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0)
                return;
            view.CancelLoading();
            tcs.TrySetResult(null);
        }

        var subtitle = !string.IsNullOrWhiteSpace(entry.Name)
            ? entry.Name
            : Path.GetFileName(entry.FullPath);

        modalId = AwModalHost.Show(
            LocalizationText.Get("content.matches"),
            _ => view,
            width: 1040,
            maxHeight: 780,
            subtitle: subtitle,
            onDismiss: OnDismiss,
            fixedHeight: 626,
            scrollBody: false);

        view.BindModal(modalId, AwModalHost.GetScope(modalId));
        registerCloser?.Invoke(Finish);
        return tcs.Task;
    }

    internal ContentMatchPreviewMode ModeForTest => _mode;
    internal DocumentMatch? ActiveMatchForTest => _activeMatch;
    internal string KeywordForTest => _keyword;
    internal bool IsExcerptOnlyForTest => _excerptOnly;
    internal bool IsLoadingForTest => _loading;
    internal string? ErrorForTest => _error;
    internal string TextForTest => _text;
    internal int? TargetLineNumberForTest => _targetLineNumber;
    internal ContentMatchSelection? InitialSelectionForTest => _initialSelection;
    internal bool HasAppliedInitialSelectionForTest => _hasAppliedInitialSelection;
    internal AwDocumentPreviewHost? DocHostForTest => _docHost;
    internal AwWindowsShellPreview? WindowsShellHostForTest => _windowsShellHost;
    internal bool HasNavigatedPdfForTest => _hasNavigatedPdf;

    internal void BindModalScope(ModalKeyboardScope? scope) => _keyboardScope = scope;

    internal void BindModal(long modalId, ModalKeyboardScope? scope)
    {
        _modalId = modalId;
        _keyboardScope = scope;
        SyncNativeModalOcclusion();
    }

    internal void MountForTest()
    {
        _testMounted = true;
        OnMount();
    }

    internal void UnmountForTest()
    {
        _testMounted = false;
        OnUnmount();
    }

    internal Node BuildForTest() => Build();

    internal void TriggerPdfLoadResultForTest(int result) => HandlePdfLoadResult(result);
    internal void TriggerNativeDocumentLoadResultForTest(int result) => HandleNativeDocumentLoadResult(result);
    internal void TriggerNativeDocumentFailureForTest() => HandleNativeDocumentFailure();

    internal void CancelLoading()
    {
        if (Interlocked.Exchange(ref _cancelled, 1) != 0)
            return;
        try { _lifetime.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    protected override void OnMount()
    {
        base.OnMount();
        ThemeStylesheet.Changed += _themeHandler;

        if ((_mode == ContentMatchPreviewMode.NativeDocumentWindows || UsesMacNativeDocument) && !_subscribedModalChanged)
        {
            _subscribedModalChanged = true;
            AwModalHost.Changed += _modalChangedHandler;
        }

        if (_mode == ContentMatchPreviewMode.Text && Interlocked.Exchange(ref _loadStarted, 1) == 0)
            _ = LoadTextAsync();
    }

    protected override void OnUnmount()
    {
        ThemeStylesheet.Changed -= _themeHandler;
        if (_subscribedModalChanged)
        {
            _subscribedModalChanged = false;
            AwModalHost.Changed -= _modalChangedHandler;
        }
        CancelLoading();
        _docHost?.Dispose();
        _docHost = null;
        _windowsShellHost?.Dispose();
        _windowsShellHost = null;
        if (Volatile.Read(ref _loadStarted) == 0)
        {
            try { _lifetime.Dispose(); }
            catch { }
        }
        base.OnUnmount();
    }

    private void PostToUi(Action action, DispatcherPriority priority = DispatcherPriority.Normal)
    {
        if (Volatile.Read(ref _cancelled) != 0)
            return;
        if (_env.PostToUi != null)
        {
            _env.PostToUi(action);
            return;
        }
        Dispatcher.UIThread.Post(action, priority);
    }

    private bool UsesMacNativeDocument => _env.IsMacOS
        && _mode is ContentMatchPreviewMode.Pdf or ContentMatchPreviewMode.NativeDocumentMac;

    private void SyncNativeModalOcclusion()
    {
        var occluded = IsModalOccluded();
        if (_mode == ContentMatchPreviewMode.NativeDocumentWindows)
            _windowsShellHost?.SetOccluded(occluded);
        else if (UsesMacNativeDocument)
            _docHost?.SetOccluded(occluded);
    }

    private bool IsModalOccluded()
    {
        if (_modalId == 0)
            return false;
        var top = AwModalHost.GetTopEntry();
        return top != null && top.Id != _modalId;
    }

    private async Task LoadTextAsync()
    {
        try
        {
            string text;
            var excerptOnly = false;
            try
            {
                text = await _env.ReadTextAsync(_entry.FullPath, _token).ConfigureAwait(false);
            }
            catch (TextPreviewTooLargeException)
            {
                excerptOnly = true;
                text = _activeMatch?.Snippet ?? string.Empty;
            }

            if (_token.IsCancellationRequested || Volatile.Read(ref _cancelled) != 0)
                return;

            var selection = ComputeInitialSelection(text, excerptOnly, _activeMatch, _keyword, out var targetLineNumber);
            PostToUi(() =>
            {
                if (_token.IsCancellationRequested || Volatile.Read(ref _cancelled) != 0 || !IsActiveHost)
                    return;

                _loading = false;
                _excerptOnly = excerptOnly;
                _text = text;
                _targetLineNumber = targetLineNumber;
                _initialSelection = selection;
                _hasAppliedInitialSelection = false;
                if (IsMounted)
                    Invalidate();
            });
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (_token.IsCancellationRequested || Volatile.Read(ref _cancelled) != 0)
                return;

            PostToUi(() =>
            {
                if (_token.IsCancellationRequested || Volatile.Read(ref _cancelled) != 0 || !IsActiveHost)
                    return;

                _loading = false;
                _error = ex.Message;
                if (IsMounted)
                    Invalidate();
            });
        }
        finally
        {
            try { _lifetime.Dispose(); }
            catch { }
        }
    }

    private void EnsurePdfHost()
    {
        if (_docHost != null)
            return;

        _docHost = new AwDocumentPreviewHost(_entry.FullPath, isPdf: true)
        {
            Key = _entry.FullPath,
            NavigationKeys = false,
            SquareCorners = true,
            IsOccluded = _env.IsMacOS && IsModalOccluded(),
            OnLoadResult = HandlePdfLoadResult
        };
    }

    private void EnsureNativeMacDocumentHost()
    {
        if (_docHost != null)
            return;

        _docHost = new AwDocumentPreviewHost(_entry.FullPath, isPdf: false)
        {
            Key = _entry.FullPath,
            NavigationKeys = false,
            SquareCorners = true,
            IsOccluded = IsModalOccluded(),
            OnLoadResult = HandleNativeDocumentLoadResult
        };
    }

    private void EnsureWindowsShellHost()
    {
        if (_windowsShellHost != null)
        {
            _windowsShellHost.IsOccluded = IsModalOccluded();
            return;
        }

        _windowsShellHost = _env.CreateWindowsShellPreview != null
            ? _env.CreateWindowsShellPreview(_entry.FullPath, _extension, HandleNativeDocumentFailure)
            : new AwWindowsShellPreview(_entry.FullPath, _extension, onFailure: HandleNativeDocumentFailure);
        _windowsShellHost.Key = _entry.FullPath;
        _windowsShellHost.NavigationKeys = false;
        _windowsShellHost.SquareCorners = true;
        _windowsShellHost.IsOccluded = IsModalOccluded();
    }

    private void HandlePdfLoadResult(int result)
    {
        if (result != 1 || _hasNavigatedPdf || Volatile.Read(ref _cancelled) != 0)
            return;

        if (_activeMatch is not { Location.Kind: "page" } match)
            return;

        _hasNavigatedPdf = true;
        var page = match.Location.Number;
        var keyword = _keyword;
        PostToUi(() =>
        {
            if (Volatile.Read(ref _cancelled) != 0 || !IsActiveHost)
                return;
            _docHost?.NavigateTo(page, keyword);
        }, DispatcherPriority.Loaded);
    }

    private void HandleNativeDocumentLoadResult(int result)
    {
        if (result != 0 || Volatile.Read(ref _cancelled) != 0)
            return;

        PostToUi(() =>
        {
            if (Volatile.Read(ref _cancelled) != 0 || !IsActiveHost || _mode != ContentMatchPreviewMode.NativeDocumentMac)
                return;

            _docHost = null;
            _mode = ResolveFallbackMode(_activeMatch);
            if (IsMounted)
                Invalidate();
        });
    }

    private void HandleNativeDocumentFailure()
    {
        if (Volatile.Read(ref _cancelled) != 0)
            return;

        PostToUi(() =>
        {
            if (Volatile.Read(ref _cancelled) != 0 || !IsActiveHost || _mode != ContentMatchPreviewMode.NativeDocumentWindows)
                return;

            _windowsShellHost = null;
            _mode = ResolveFallbackMode(_activeMatch);
            if (IsMounted)
                Invalidate();
        });
    }

    internal static ContentMatchSelection? ComputeInitialSelection(
        string text,
        bool excerptOnly,
        DocumentMatch? activeMatch,
        string keyword,
        out int? targetLineNumber)
    {
        if (excerptOnly)
        {
            targetLineNumber = null;
            if (string.IsNullOrWhiteSpace(text) || string.IsNullOrEmpty(keyword))
                return null;

            var idx = text.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                return null;

            var (startLine, startColumn) = OffsetToPosition(text, idx);
            var (endLine, endColumn) = OffsetToPosition(text, idx + keyword.Length);
            return new ContentMatchSelection(startLine, startColumn, endLine, endColumn);
        }

        var lines = SplitLines(text);
        if (lines.Count == 0 || activeMatch is not { Location.Kind: "line" } match)
        {
            targetLineNumber = null;
            return null;
        }

        var lineNumber = Math.Clamp(match.Location.Number, 1, lines.Count);
        targetLineNumber = lineNumber;

        var lineText = lines[lineNumber - 1];
        if (!string.IsNullOrEmpty(keyword))
        {
            var idx = lineText.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
                return new ContentMatchSelection(lineNumber, idx + 1, lineNumber, idx + keyword.Length + 1);
        }

        return new ContentMatchSelection(lineNumber, 1, lineNumber, lineText.Length + 1);
    }

    private void ApplyInitialSelection(CodeEditor editor)
    {
        if (Volatile.Read(ref _cancelled) != 0 || !IsActiveHost || _hasAppliedInitialSelection)
            return;

        _hasAppliedInitialSelection = true;
        if (_initialSelection is not { } selection)
            return;

        try
        {
            editor.SetSelection(
                new global::AwA.Arc.Editor.TextSelection(
                    selection.StartLine,
                    selection.StartColumn,
                    selection.EndLine,
                    selection.EndColumn),
                "content-match");
            editor.RevealRangeInCenterIfOutsideViewport(
                new global::AwA.Arc.Editor.TextRange(
                    selection.StartLine,
                    selection.StartColumn,
                    selection.EndLine,
                    selection.EndColumn));
        }
        catch (ObjectDisposedException)
        {
        }
    }

    protected override Node Build()
    {
        var root = new Div
        {
            Style = "flex:1;min-height:0;min-width:0;display:flex;flex-direction:column;padding:16px;box-sizing:border-box;"
        };

        var tooltip = BuildTooltipText();
        if (!string.IsNullOrEmpty(tooltip))
            root.Attributes["title"] = tooltip;

        switch (_mode)
        {
            case ContentMatchPreviewMode.Pdf:
                root.Attributes["data-content-match-mode"] = "pdf";
                EnsurePdfHost();
                root.Children.Add(WrapNativeHost(_docHost!));
                break;

            case ContentMatchPreviewMode.NativeDocumentMac:
                root.Attributes["data-content-match-mode"] = "native-document-mac";
                EnsureNativeMacDocumentHost();
                root.Children.Add(WrapNativeHost(_docHost!));
                break;

            case ContentMatchPreviewMode.NativeDocumentWindows:
                root.Attributes["data-content-match-mode"] = "native-document-windows";
                EnsureWindowsShellHost();
                root.Children.Add(WrapNativeHost(_windowsShellHost!));
                break;

            case ContentMatchPreviewMode.IndexedSnippetFallback:
                root.Attributes["data-content-match-mode"] = "snippet-fallback";
                root.Children.Add(BuildIndexedSnippetFallback());
                break;

            case ContentMatchPreviewMode.Unavailable:
                root.Attributes["data-content-match-mode"] = "unavailable";
                root.Children.Add(BuildUnavailablePreview());
                break;

            default:
                root.Attributes["data-content-match-mode"] = _excerptOnly ? "text-excerpt" : "text";
                if (!string.IsNullOrEmpty(_error))
                {
                    root.Children.Add(new Div
                    {
                        Style = "flex:1;display:flex;align-items:center;justify-content:center;padding:16px;",
                        Children =
                        {
                            new Span(_error)
                            {
                                Style = "font-size:13px;color:var(--danger);white-space:pre-wrap;word-break:break-word;"
                            }
                        }
                    });
                }
                else if (_loading)
                {
                    root.Children.Add(new Div
                    {
                        Style = "flex:1;display:flex;align-items:center;justify-content:center;padding:16px;",
                        Children =
                        {
                            new Span("加载中…")
                            {
                                Style = "font-size:13px;color:var(--text-muted);"
                            }
                        }
                    });
                }
                else
                {
                    root.Children.Add(BuildTextPreview());
                }
                break;
        }

        AwModalHost.RegisterComponentContent(this, root, _keyboardScope);
        return root;
    }

    private static Div WrapNativeHost(Node host) => new()
    {
        Style = "flex:1;min-height:0;min-width:0;display:flex;flex-direction:column;overflow:hidden;",
        Children = { host }
    };

    private Node BuildIndexedSnippetFallback()
    {
        var dark = ThemeStylesheet.IsDark;
        var matchBg = dark ? "rgba(10,132,255,0.34)" : "rgba(0,122,255,0.20)";
        var snippet = _activeMatch?.Snippet ?? string.Empty;
        var locationText = _activeMatch?.Location.DisplayName;
        var excerptLabel = LocalizationText.Get("content.excerpt-only");

        var column = new Div
        {
            Style = "flex:1;min-height:0;min-width:0;display:flex;flex-direction:column;gap:8px;"
        };
        if (!string.IsNullOrWhiteSpace(locationText))
            column.Attributes["data-location"] = locationText;
        column.Attributes["data-has-snippet"] = "true";

        var metaHeader = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:12px;flex-shrink:0;"
        };
        var locationSummary = !string.IsNullOrWhiteSpace(locationText)
            ? $"{locationText} · {excerptLabel}"
            : excerptLabel;
        metaHeader.Children.Add(new Span(locationSummary)
        {
            Style = "font-size:12px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        });
        metaHeader.Children.Add(new Span(LocalizationText.Get("preview.unavailable"))
        {
            Style = "font-size:11.5px;color:var(--text-muted);flex-shrink:0;white-space:nowrap;"
        });
        column.Children.Add(metaHeader);

        var scroller = new Div
        {
            Style = "flex:1;min-height:0;min-width:0;overflow:auto;padding:12px;border-radius:8px;background:var(--dialog-group-bg);font-family:var(--font-mono);font-size:13px;line-height:1.55;color:var(--text-primary);box-sizing:border-box;"
        };

        var snippetLines = SplitLines(snippet);
        var container = new Div
        {
            Style = "display:flex;flex-direction:column;gap:2px;min-width:0;"
        };
        var highlightedOnce = false;
        foreach (var rawLine in snippetLines)
        {
            var lineNode = BuildInlineTextLine(
                rawLine,
                !highlightedOnce ? _keyword : string.Empty,
                highlightWholeIfMissing: false,
                wrap: true,
                matchBg,
                out var matched);
            if (matched)
                highlightedOnce = true;
            container.Children.Add(lineNode);
        }
        scroller.Children.Add(container);
        column.Children.Add(AppScrollArea.Wrap(scroller, key: $"content-match-snippet:{_entry.FullPath}"));
        return column;
    }

    private Node BuildUnavailablePreview()
    {
        var box = new Div
        {
            Style = "flex:1;min-height:0;min-width:0;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;padding:24px;border-radius:8px;background:var(--dialog-group-bg);box-sizing:border-box;"
        };
        box.Attributes["data-has-snippet"] = "false";
        box.Children.Add(new Span(LocalizationText.Get("preview.unavailable"))
        {
            Style = "font-size:13px;font-weight:500;color:var(--text-primary);text-align:center;"
        });
        var locationText = _activeMatch?.Location.DisplayName;
        if (!string.IsNullOrWhiteSpace(locationText))
        {
            box.Attributes["data-location"] = locationText;
            box.Children.Add(new Span(locationText)
            {
                Style = "font-size:12px;color:var(--text-muted);text-align:center;"
            });
        }
        return box;
    }

    private Node BuildTextPreview()
    {
        if (_excerptOnly && string.IsNullOrWhiteSpace(_text))
        {
            return new Div
            {
                Style = "flex:1;min-height:0;min-width:0;display:flex;align-items:center;justify-content:center;padding:16px;border-radius:8px;background:var(--dialog-group-bg);box-sizing:border-box;",
                Children =
                {
                    new Span(LocalizationText.Get("preview.text-too-large"))
                    {
                        Style = "font-size:13px;color:var(--text-muted);text-align:center;"
                    }
                }
            };
        }

        var dark = ThemeStylesheet.IsDark;
        var editor = new CodeEditor
        {
            Key = $"content-match-editor:{_entry.FullPath}:{(_excerptOnly ? "excerpt" : "text")}",
            Text = _text,
            LanguageId = "plaintext",
            IsReadOnly = true,
            ShowLineNumbers = !_excerptOnly,
            ShowMinimap = false,
            WordWrap = _excerptOnly,
            Borderless = true,
            FontSize = 13,
            UseVsCodeDarkModernPalette = dark,
            InlineStyle = "flex:1;min-width:0;min-height:0;height:100%;",
            OnReady = _editorReadyHandler
        };

        return new Div
        {
            Style = "flex:1;min-height:0;min-width:0;display:flex;flex-direction:column;overflow:hidden;border-radius:8px;background:var(--dialog-group-bg);box-sizing:border-box;",
            Children = { editor }
        };
    }

    private static Node BuildInlineTextLine(
        string text,
        string keyword,
        bool highlightWholeIfMissing,
        bool wrap,
        string matchBg,
        out bool matched)
    {
        matched = false;
        var whiteSpace = wrap ? "white-space:pre-wrap;word-break:break-word;" : "white-space:pre;";

        if (string.IsNullOrEmpty(text))
            return new Span(" ") { Style = whiteSpace };

        var idx = !string.IsNullOrEmpty(keyword)
            ? text.IndexOf(keyword, StringComparison.OrdinalIgnoreCase)
            : -1;

        if (idx < 0)
        {
            if (highlightWholeIfMissing)
            {
                return new Span(text)
                {
                    Style = $"{whiteSpace}background:{matchBg};border-radius:3px;color:var(--text-primary);"
                };
            }
            return new Span(text) { Style = $"{whiteSpace}color:var(--text-primary);" };
        }

        matched = true;
        var matchLen = Math.Min(keyword.Length, text.Length - idx);
        var before = text[..idx];
        var hit = text.Substring(idx, matchLen);
        var after = text[(idx + matchLen)..];

        var line = new Div
        {
            Style = wrap
                ? "display:flex;flex-direction:row;flex-wrap:wrap;align-items:baseline;min-width:0;"
                : "display:flex;flex-direction:row;flex-wrap:nowrap;align-items:baseline;"
        };
        if (before.Length > 0)
            line.Children.Add(new Span(before) { Style = $"{whiteSpace}color:var(--text-primary);" });
        line.Children.Add(new Span(hit)
        {
            Style = $"{whiteSpace}background:{matchBg};border-radius:3px;font-weight:600;color:var(--text-primary);"
        });
        if (after.Length > 0)
            line.Children.Add(new Span(after) { Style = $"{whiteSpace}color:var(--text-primary);" });
        return line;
    }

    private string? BuildTooltipText()
    {
        var isExcerpt = _excerptOnly || _mode == ContentMatchPreviewMode.IndexedSnippetFallback;
        if (_activeMatch == null)
            return isExcerpt ? LocalizationText.Get("content.excerpt-only") : null;

        var display = _activeMatch.Location.DisplayName;
        if (!isExcerpt)
            return display;

        var excerptLabel = LocalizationText.Get("content.excerpt-only");
        return string.IsNullOrEmpty(display) ? excerptLabel : $"{display} · {excerptLabel}";
    }

    private static (int Line, int Column) OffsetToPosition(string text, int offset)
    {
        var clamped = Math.Clamp(offset, 0, text.Length);
        var line = 1;
        var column = 1;
        for (var i = 0; i < clamped; i++)
        {
            var c = text[i];
            if (c == '\r')
            {
                if (i + 1 < clamped && text[i + 1] == '\n')
                    i++;
                else if (i + 1 == clamped && i + 1 < text.Length && text[i + 1] == '\n')
                    break;
                line++;
                column = 1;
            }
            else if (c == '\n')
            {
                line++;
                column = 1;
            }
            else
            {
                column++;
            }
        }
        return (line, column);
    }

    private static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        if (string.IsNullOrEmpty(text))
        {
            lines.Add(string.Empty);
            return lines;
        }

        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r' || c == '\n')
            {
                lines.Add(text.Substring(start, i - start));
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                start = i + 1;
            }
        }
        lines.Add(text.Substring(start));
        return lines;
    }
}

internal readonly record struct ContentMatchSelection(
    int StartLine,
    int StartColumn,
    int EndLine,
    int EndColumn);
