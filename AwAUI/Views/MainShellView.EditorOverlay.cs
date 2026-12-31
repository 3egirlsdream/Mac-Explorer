using MacExplorer.ViewModels;
using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Markdown;
using MacExplorer.Styles;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

public sealed partial class MainShellView
{
    private EditorOverlayController? _editorOverlay;

    internal bool HasEditorOverlay => _editorOverlay?.IsOpen == true;

    internal bool CanCloseEditorOverlayImmediately => _editorOverlay?.CanCloseImmediately ?? true;

    private void OpenEditorOverlay(string path, Func<byte[], byte[], CancellationToken, Task>? archiveWriter = null)
        => RunTask(OpenEditorOverlayAsync(path, archiveWriter));

    internal Task OpenEditorOverlayAsync(string path, Func<byte[], byte[], CancellationToken, Task>? archiveWriter = null)
        => EnsureEditorOverlayController().OpenAsync(path, archiveWriter);

    internal Node? BuildEditorOverlay()
        => _editorOverlay?.BuildOverlay();

    internal bool HandleEditorOverlayKeyDown(KeyEvent ke)
    {
        if (!HasEditorOverlay || ke == null)
            return false;
        if (AwModalHost.HasOpenModal || _showSubscription || _contextMenu != null || IsNativeContextMenuOpen)
            return false;
        return _editorOverlay!.HandleKeyDown(ke);
    }

    internal Task<bool> TryCloseEditorOverlayAsync()
        => _editorOverlay?.TryCloseAsync() ?? Task.FromResult(true);

    internal void DisposeEditorOverlay()
        => _editorOverlay?.Dispose();

    private EditorOverlayController EnsureEditorOverlayController()
        => _editorOverlay ??= new EditorOverlayController(
            isBlocked: () => AwModalHost.HasOpenModal || _showSubscription,
            prepareForOpen: CloseTransientUiForEditorOverlay,
            createSession: () => new EditorSession(_services?.GetService<IShortcutService>()),
            invalidate: Invalidate,
            runOnUi: RunOnEditorOverlayUi,
            captureFocus: () => Root?.FocusManager.FocusedElement,
            focusElement: element =>
            {
                if (element != null)
                    Root?.FocusManager.Focus(element);
            },
            restoreWorkspaceFocus: RestoreFocusAfterEditorOverlayClosed);

    private void CloseTransientUiForEditorOverlay()
    {
        DismissContextMenu();
        CloseAllLightPopovers();
        _showGlobalSearch = false;
        _globalSearchInitialQuery = string.Empty;
        _showSuperPreview = false;
        if (_mountedFileListView?.IsRenaming == true)
            _mountedFileListView.CancelInlineRename();
        if (_mountedMillerView?.IsRenaming == true)
            _mountedMillerView.CancelInlineRename();
        _pendingRenamePath = null;
    }

    private void RestoreFocusAfterEditorOverlayClosed(Element? previousFocus)
    {
        if (HasEditorOverlay)
            return;

        if (_vm != null
            && ActivePage == "Files"
            && ActiveList.ViewMode is not (ViewMode.Column or ViewMode.Gallery)
            && _mountedFileListView != null)
        {
            _mountedFileListView.FocusSurface();
            return;
        }

        if (previousFocus != null && !ReferenceEquals(previousFocus, _editorOverlay?.OverlayHostElement))
            Root?.FocusManager.Focus(previousFocus);
    }

    private void RunOnEditorOverlayUi(Action action)
    {
        if (!IsMounted || Root?.Host == null || Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }
}

/// <summary>
/// Full-window text &amp; Markdown editor overlay coordinator matching legacy Views/MainWindow.Markdown.cs:
/// lazy session/view creation, generation-guarded concurrent open races, same-path deduplication,
/// dirty-document save/discard/cancel close guard, ZIP archive writeback delegate retention,
/// shortcut containment while open, and workspace focus restoration after close.
/// </summary>
internal sealed class EditorOverlayController : IDisposable
{
    private readonly Func<bool> _isBlocked;
    private readonly Action _prepareForOpen;
    private readonly Func<EditorSession> _createSession;
    private readonly Action _invalidate;
    private readonly Action<Action> _runOnUi;
    private readonly Func<Element?> _captureFocus;
    private readonly Action<Element?> _focusElement;
    private readonly Action<Element?> _restoreWorkspaceFocus;
    private readonly Func<Element?> _resolveOverlayHostElement;
    private readonly Ref<Element> _overlayHostRef = new();

    private EditorSession? _session;
    private MarkdownEditorView? _view;
    private string? _path;
    private Func<byte[], byte[], CancellationToken, Task>? _archiveWriter;
    private Element? _previousFocus;
    private long _generation;
    private long _instanceId;
    private int _replacingCount;
    private bool _pendingFocusOverlay;

    public EditorOverlayController(
        Func<bool> isBlocked,
        Action prepareForOpen,
        Func<EditorSession> createSession,
        Action invalidate,
        Action<Action> runOnUi,
        Func<Element?> captureFocus,
        Action<Element?> focusElement,
        Action<Element?> restoreWorkspaceFocus,
        Func<Element?>? resolveOverlayHostElement = null)
    {
        _isBlocked = isBlocked ?? (() => false);
        _prepareForOpen = prepareForOpen ?? (() => { });
        _createSession = createSession ?? (() => new EditorSession());
        _invalidate = invalidate ?? (() => { });
        _runOnUi = runOnUi ?? (a => a());
        _captureFocus = captureFocus ?? (() => null);
        _focusElement = focusElement ?? (_ => { });
        _restoreWorkspaceFocus = restoreWorkspaceFocus ?? (_ => { });
        _resolveOverlayHostElement = resolveOverlayHostElement ?? (() => _overlayHostRef.Current);
    }

    public bool IsOpen => _session is { IsDisposed: false };
    public bool CanCloseImmediately => _session == null || _session.CanCloseImmediately;
    public EditorSession? Session => _session;
    public MarkdownEditorView? View => _view;
    public string? ActivePath => _path;
    public Func<byte[], byte[], CancellationToken, Task>? ArchiveWriter => _archiveWriter;
    public Ref<Element> OverlayHostRef => _overlayHostRef;
    public Element? OverlayHostElement => _resolveOverlayHostElement();

    public async Task OpenAsync(string path, Func<byte[], byte[], CancellationToken, Task>? archiveWriter = null)
    {
        if (string.IsNullOrWhiteSpace(path) || _isBlocked())
            return;

        var pathForTypeCheck = archiveWriter == null ? path : ArchivePathHelper.Parse(path).internalPath;
        if (!TextFileTypes.IsText(pathForTypeCheck))
            return;

        var generation = ++_generation;
        var previousFocus = _previousFocus;

        if (_session is { IsDisposed: false } current)
        {
            if (IsSameOpenPath(current, path))
            {
                _pendingFocusOverlay = true;
                FocusOverlayHostIfPending();
                return;
            }

            _replacingCount++;
            try
            {
                if (!await current.TryCloseAsync())
                    return;
            }
            finally
            {
                _replacingCount--;
            }
        }
        else
        {
            previousFocus = _captureFocus();
        }

        // Multiple requests can await the same unsaved-changes dialog. Only
        // the newest may attach a replacement; otherwise an untracked editor
        // remains in the overlay host with live theme/document subscriptions.
        if (_isBlocked() || generation != _generation)
            return;

        _prepareForOpen();

        var session = _createSession();
        session.RequestClose += OnSessionRequestClose;
        _session = session;
        _view = null;
        _path = path;
        _archiveWriter = archiveWriter;
        _previousFocus = previousFocus;
        _instanceId++;
        _pendingFocusOverlay = true;
        _runOnUi(() =>
        {
            _invalidate();
            FocusOverlayHostIfPending();
        });

        try
        {
            if (ReferenceEquals(_session, session) && !session.IsDisposed)
                await session.OpenAsync(path, archiveWriter);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_session, session) && !session.IsDisposed)
                session.ShowError(LocalizationText.Get("打开失败：{0}", ex.Message));
        }
        finally
        {
            if (ReferenceEquals(_session, session) && !session.IsDisposed)
            {
                _runOnUi(() =>
                {
                    FocusOverlayHostIfPending();
                    _invalidate();
                });
            }
        }
    }

    public Node? BuildOverlay()
    {
        if (_session is not { IsDisposed: false } session || string.IsNullOrEmpty(_path))
            return null;

        var dark = ThemeStylesheet.IsDark;
        // Exact full-window overlay surface matching Assets/MarkdownEditorTokens.axaml
        // and positioned above SuperPreviewHost / below DialogHost (AwModalOverlay) and SubscriptionHost (260).
        var surfaceBg = dark ? "#232325" : "#FFFFFF";
        var overlay = new Div
        {
            Key = $"editor-overlay-host:{_instanceId}",
            Class = "editor-overlay",
            Ref = _overlayHostRef,
            TabIndex = 0,
            Style = $"position:fixed;inset:0;z-index:220;display:flex;flex-direction:column;min-width:0;min-height:0;overflow:hidden;background:{surfaceBg};outline:none;",
            OnPointerDown = e => e.StopPropagation(),
            OnClick = e => e.StopPropagation()
        };
        overlay.Attributes["name"] = "EditorOverlay";
        overlay.Attributes["data-editor-path"] = _path;

        overlay.Children.Add(new MarkdownEditorView(
            _path,
            () => HandleSessionClosed(session),
            writeArchive: _archiveWriter,
            session: session)
        {
            Key = $"editor-overlay:{_instanceId}",
            OnBind = view =>
            {
                if (!ReferenceEquals(_session, session))
                    return;
                _view = view;
                FocusOverlayHostIfPending();
            }
        });
        return overlay;
    }

    public bool HandleKeyDown(KeyEvent ke)
    {
        if (!IsOpen || ke == null)
            return false;
        if (ke.IsComposing || ke.DefaultPrevented || ke.IsPropagationStopped)
            return true;

        if (_view != null)
        {
            _view.HandleWindowKeyDown(ke);
            return true;
        }

        if (_session is { IsDisposed: false } session)
        {
            var key = string.IsNullOrEmpty(ke.Key) ? ke.PhysicalKey.ToString() : ke.Key;
            var isNativeInput = ShortcutDispatcher.IsTextInputElement(ke.Target);
            var inSearchInput = session.IsSearchVisible && isNativeInput;
            var inEditor = !inSearchInput && ((session.HasDocument && session.Mode != EditorViewMode.Preview) || isNativeInput);
            if (session.HandleKey(key, ke.Modifiers, inEditor, inSearchInput))
            {
                ke.PreventDefault();
                ke.StopPropagation();
            }
        }

        // Always consume shell-level routing while the editor overlay is active
        // so file-list delete, rename, paste, or preview shortcuts cannot penetrate.
        return true;
    }

    public async Task<bool> TryCloseAsync()
    {
        if (_session is not { IsDisposed: false } session)
        {
            if (_session != null)
                ClearStaleSession(_session);
            return true;
        }

        try
        {
            return await session.TryCloseAsync();
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_session, session) && !session.IsDisposed)
                session.ShowError("无法关闭编辑器，修改仍已保留：" + ex.Message);
            return false;
        }
    }

    public void Dispose()
    {
        ++_generation;
        var session = _session;
        _session = null;
        _view = null;
        _path = null;
        _archiveWriter = null;
        _previousFocus = null;
        _pendingFocusOverlay = false;

        if (session != null)
        {
            session.RequestClose -= OnSessionRequestClose;
            session.Dispose();
        }

        _runOnUi(_invalidate);
    }

    private static bool IsSameOpenPath(EditorSession current, string path)
    {
        if (string.Equals(current.FilePath, path, StringComparison.Ordinal))
            return true;
        if (current.IsLoading && string.Equals(current.RequestedPath, path, StringComparison.Ordinal))
            return true;
        return false;
    }

    private void OnSessionRequestClose(object? sender, EventArgs e)
    {
        if (sender is EditorSession session)
            HandleSessionClosed(session);
    }

    private void HandleSessionClosed(EditorSession session)
    {
        if (!ReferenceEquals(_session, session))
            return;

        session.RequestClose -= OnSessionRequestClose;
        _session = null;
        _view = null;
        _path = null;
        _archiveWriter = null;
        _pendingFocusOverlay = false;

        var isReplacing = _replacingCount > 0;
        var previousFocus = _previousFocus;
        if (!isReplacing)
            _previousFocus = null;

        _runOnUi(() =>
        {
            _invalidate();
            if (!isReplacing && _session == null)
                _restoreWorkspaceFocus(previousFocus);
        });
    }

    private void ClearStaleSession(EditorSession session)
    {
        if (!ReferenceEquals(_session, session))
            return;

        session.RequestClose -= OnSessionRequestClose;
        _session = null;
        _view = null;
        _path = null;
        _archiveWriter = null;
        _previousFocus = null;
        _pendingFocusOverlay = false;
    }

    private void FocusOverlayHostIfPending()
    {
        if (!_pendingFocusOverlay)
            return;
        if (_resolveOverlayHostElement() is { } hostEl)
        {
            _pendingFocusOverlay = false;
            _focusElement(hostEl);
        }
    }
}
