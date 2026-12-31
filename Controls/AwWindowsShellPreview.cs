using System;
using System.IO;
using Avalonia.Input;
using Avalonia.Threading;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Preview;

namespace MacExplorer.AwAUI.Controls;

internal enum WindowsShellPreviewLoadState
{
    Loading,
    Ready,
    Failed
}

internal interface IWindowsShellPreviewSession : IDisposable
{
    IntPtr ContainerHandle { get; }
    event Action<PreviewOutcome>? StateChanged;
    event Action<Key>? KeyForwarded;
    void SetOccluded(bool occluded);
    void UpdateViewport(double widthDip, double heightDip, double renderScaling);
    void RestoreHostFocus();
}

internal interface IWindowsShellPreviewBackend
{
    bool IsSupported { get; }
    bool FileExists(string path);
    bool TryResolveHandlerClsid(string displayExtension, out Guid clsid);
    IWindowsShellPreviewSession? TryCreateSession(
        Guid clsid,
        string path,
        IntPtr hostParentHwnd,
        bool navigationKeysEnabled,
        bool occluded);
}

internal sealed class UnsupportedWindowsShellPreviewBackend : IWindowsShellPreviewBackend
{
    public static readonly UnsupportedWindowsShellPreviewBackend Instance = new();
    public bool IsSupported => false;
    public bool FileExists(string path) => false;
    public bool TryResolveHandlerClsid(string displayExtension, out Guid clsid)
    {
        clsid = Guid.Empty;
        return false;
    }

    public IWindowsShellPreviewSession? TryCreateSession(
        Guid clsid,
        string path,
        IntPtr hostParentHwnd,
        bool navigationKeysEnabled,
        bool occluded) => null;
}

/// <summary>
/// Windows non-PDF out-of-process Shell IPreviewHandler component hosted inside AwAUI's NativeViewHost.
/// Reuses <c>WindowsPreviewHandlerHost</c> through a nested child container HWND so inner
/// <c>MoveWindow(0, 0, ...)</c> stays bounded inside the NativeViewHost layout rectangle.
/// PDF remains handled by <see cref="WindowsPdfPages"/> and is explicitly rejected here.
/// </summary>
public sealed class AwWindowsShellPreview : global::AwAUI.UI.Component, IDisposable
{
    private static IWindowsShellPreviewBackend DefaultBackend =>
#if WINDOWS
        WindowsShellPreviewNativeBackend.Instance;
#else
        UnsupportedWindowsShellPreviewBackend.Instance;
#endif

    private readonly IWindowsShellPreviewBackend _backend;
    private readonly Func<IntPtr>? _hostParentHwndProvider;
    private readonly Action<Action>? _uiDispatcherOverride;

    private string _path;
    private string _displayExtension;
    private Action? _onFailure;
    private Action<Key>? _onKey;

    private bool _navigationKeys = true;
    private bool _occluded;
    private bool _squareCorners;
    private double _cornerRadius = 10;
    private bool _hasBottomCorners;
    private double _bottomCornerRadius;
    private bool _roundBottomLeft = true;
    private bool _roundBottomRight = true;

    private IWindowsShellPreviewSession? _activeSession;
    private Action<PreviewOutcome>? _activeSessionStateHandler;
    private Action<Key>? _activeSessionKeyHandler;
    private WindowsShellPreviewLoadState _state = WindowsShellPreviewLoadState.Loading;
    private string? _failureMessage;
    private bool _failureNotified;
    private int _loadGeneration;
    private bool _mounted;
    private bool _disposed;

    public AwWindowsShellPreview(
        string path,
        string displayExtension,
        Action? onFailure = null,
        Action<Key>? onKey = null)
        : this(path, displayExtension, onFailure, onKey, DefaultBackend, hostParentHwndProvider: null, uiDispatcher: null)
    {
    }

    internal AwWindowsShellPreview(
        string path,
        string displayExtension,
        Action? onFailure,
        Action<Key>? onKey,
        IWindowsShellPreviewBackend backend,
        Func<IntPtr>? hostParentHwndProvider = null,
        Action<Action>? uiDispatcher = null)
    {
        _path = path ?? string.Empty;
        _displayExtension = displayExtension ?? string.Empty;
        _onFailure = onFailure;
        _onKey = onKey;
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _hostParentHwndProvider = hostParentHwndProvider;
        _uiDispatcherOverride = uiDispatcher;
    }

    public string FilePath => _path;
    public string DisplayExtension => _displayExtension;

    public bool NavigationKeys
    {
        get => _navigationKeys;
        set => _navigationKeys = value;
    }

    public bool IsOccluded
    {
        get => _occluded;
        set => SetOccluded(value);
    }

    public bool SquareCorners
    {
        get => _squareCorners;
        set => _squareCorners = value;
    }

    public double CornerRadius
    {
        get => _cornerRadius;
        set => _cornerRadius = value;
    }

    public bool RoundBottomLeft
    {
        get => _roundBottomLeft;
        set { _roundBottomLeft = value; _hasBottomCorners = true; }
    }

    public bool RoundBottomRight
    {
        get => _roundBottomRight;
        set { _roundBottomRight = value; _hasBottomCorners = true; }
    }

    public double BottomCornerRadius
    {
        get => _bottomCornerRadius;
        set { _bottomCornerRadius = value; _hasBottomCorners = true; }
    }

    internal WindowsShellPreviewLoadState StateForTest => _state;
    internal IWindowsShellPreviewSession? ActiveSessionForTest => _activeSession;

    /// <summary>
    /// Returns true when the current Windows machine has an out-of-process Shell IPreviewHandler
    /// registered for this non-PDF file extension. PDF is always excluded so WindowsPdfPages handles it.
    /// </summary>
    public static bool CanPreview(string path, string displayExtension)
        => CanPreviewCore(path, displayExtension, DefaultBackend);

    internal static bool CanPreview(string path, string displayExtension, IWindowsShellPreviewBackend backend)
        => CanPreviewCore(path, displayExtension, backend);

    private static bool CanPreviewCore(string path, string displayExtension, IWindowsShellPreviewBackend backend)
    {
        if (!backend.IsSupported || string.IsNullOrWhiteSpace(path))
            return false;

        var normalizedExt = NormalizeExtension(path, displayExtension);
        if (string.IsNullOrEmpty(normalizedExt) || PreviewFileClassifier.IsPdf(normalizedExt))
            return false;

        return backend.TryResolveHandlerClsid(normalizedExt, out var clsid) && clsid != Guid.Empty;
    }

    internal static string NormalizeExtension(string? path, string? displayExtension)
    {
        var ext = !string.IsNullOrWhiteSpace(displayExtension)
            ? displayExtension.Trim()
            : Path.GetExtension(path ?? string.Empty);
        if (string.IsNullOrEmpty(ext))
            return string.Empty;
        if (ext[0] != '.')
            ext = "." + ext;
        return ext.ToLowerInvariant();
    }

    public void SetOccluded(bool occluded)
    {
        if (_occluded == occluded) return;
        _occluded = occluded;
        if (!_disposed)
            _activeSession?.SetOccluded(occluded);
    }

    public void UpdateViewport(double widthDip, double heightDip, double renderScaling)
    {
        if (_disposed) return;
        _activeSession?.UpdateViewport(widthDip, heightDip, renderScaling);
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is AwWindowsShellPreview && !_disposed;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
    {
        if (other is not AwWindowsShellPreview next) return false;
        return string.Equals(_path, next._path, StringComparison.Ordinal)
               && string.Equals(_displayExtension, next._displayExtension, StringComparison.OrdinalIgnoreCase)
               && _navigationKeys == next._navigationKeys
               && _occluded == next._occluded
               && _squareCorners == next._squareCorners
               && Math.Abs(_cornerRadius - next._cornerRadius) < 0.1
               && _hasBottomCorners == next._hasBottomCorners
               && Math.Abs(_bottomCornerRadius - next._bottomCornerRadius) < 0.1
               && _roundBottomLeft == next._roundBottomLeft
               && _roundBottomRight == next._roundBottomRight;
    }

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not AwWindowsShellPreview next) return;

        var sourceChanged = !string.Equals(_path, next._path, StringComparison.Ordinal)
                            || !string.Equals(_displayExtension, next._displayExtension, StringComparison.OrdinalIgnoreCase)
                            || _navigationKeys != next._navigationKeys;

        _path = next._path;
        _displayExtension = next._displayExtension;
        _navigationKeys = next._navigationKeys;
        _squareCorners = next._squareCorners;
        _cornerRadius = next._cornerRadius;
        _hasBottomCorners = next._hasBottomCorners;
        _bottomCornerRadius = next._bottomCornerRadius;
        _roundBottomLeft = next._roundBottomLeft;
        _roundBottomRight = next._roundBottomRight;
        _onFailure = next._onFailure;
        _onKey = next._onKey;

        if (_occluded != next._occluded)
            SetOccluded(next._occluded);

        if (sourceChanged)
        {
            TeardownActiveSession(restoreFocus: false);
            _state = WindowsShellPreviewLoadState.Loading;
            _failureMessage = null;
            _failureNotified = false;
            if (_mounted && !_disposed)
            {
                StartSession();
                if (IsMounted) Invalidate();
            }
        }
    }

    protected override void OnMount()
    {
        base.OnMount();
        _mounted = true;
        if (_activeSession == null && _state == WindowsShellPreviewLoadState.Loading)
        {
            StartSession();
            if (IsMounted) Invalidate();
        }
    }

    protected override void OnUnmount()
    {
        _mounted = false;
        Dispose();
        base.OnUnmount();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _mounted = false;
        _loadGeneration++;
        TeardownActiveSession(restoreFocus: true);
    }

    internal void MountForTest() => OnMount();
    internal void UnmountForTest() => OnUnmount();
    internal Node BuildForTest() => Build();
    internal void AdoptPropsForTest(AwWindowsShellPreview next) => AdoptProps(next);
    internal bool CanAdoptPropsForTest(AwWindowsShellPreview next) => CanAdoptProps(next);
    internal bool PropsEqualForTest(AwWindowsShellPreview next) => PropsEqual(next);

    protected override Node Build()
    {
        if (_disposed)
            return new Div { Style = "flex:1;" };

        if (_state == WindowsShellPreviewLoadState.Failed)
            return BuildStatusMessage("failed", _failureMessage ?? LocalizationText.Get("preview.unavailable"));

        var session = _activeSession;
        if (session == null || session.ContainerHandle == IntPtr.Zero)
            return BuildStatusMessage("loading", LocalizationText.Get("preview.loading"));

        var hostRadiusCss = _hasBottomCorners && _bottomCornerRadius > 0
            ? $"border-radius:0 0 {(_roundBottomRight ? _bottomCornerRadius : 0):0.#}px {(_roundBottomLeft ? _bottomCornerRadius : 0):0.#}px;overflow:hidden;"
            : (!_squareCorners && _cornerRadius > 0 ? $"border-radius:{_cornerRadius:0.#}px;overflow:hidden;" : "");

        return new NativeViewHost(new NativeViewHandle(session.ContainerHandle, "HWND"))
        {
            Key = $"win-shell-preview-{_loadGeneration}",
            Style = $"flex:1;width:100%;height:100%;min-height:200px;{hostRadiusCss}"
        };
    }

    private void StartSession()
    {
        if (_disposed) return;

        var generation = ++_loadGeneration;
        _state = WindowsShellPreviewLoadState.Loading;
        _failureMessage = null;
        _failureNotified = false;

        if (!_backend.IsSupported || string.IsNullOrWhiteSpace(_path))
        {
            FailLoad(generation, null);
            return;
        }

        var normalizedExt = NormalizeExtension(_path, _displayExtension);
        if (string.IsNullOrEmpty(normalizedExt) || PreviewFileClassifier.IsPdf(normalizedExt))
        {
            FailLoad(generation, null);
            return;
        }

        if (!_backend.FileExists(_path))
        {
            FailLoad(generation, null);
            return;
        }

        if (!_backend.TryResolveHandlerClsid(normalizedExt, out var clsid) || clsid == Guid.Empty)
        {
            FailLoad(generation, null);
            return;
        }

        var hostParentHwnd = ResolveHostParentHwnd();
        if (hostParentHwnd == IntPtr.Zero)
        {
            FailLoad(generation, null);
            return;
        }

        IWindowsShellPreviewSession? session;
        try
        {
            session = _backend.TryCreateSession(clsid, _path, hostParentHwnd, _navigationKeys, _occluded);
        }
        catch
        {
            session = null;
        }

        if (session == null || session.ContainerHandle == IntPtr.Zero)
        {
            session?.Dispose();
            FailLoad(generation, null);
            return;
        }

        _activeSession = session;
        Action<PreviewOutcome> stateHandler = outcome => OnSessionStateChanged(session, generation, outcome);
        Action<Key> keyHandler = key => OnSessionKeyForwarded(session, generation, key);
        _activeSessionStateHandler = stateHandler;
        _activeSessionKeyHandler = keyHandler;
        session.StateChanged += stateHandler;
        session.KeyForwarded += keyHandler;
    }

    private void OnSessionStateChanged(IWindowsShellPreviewSession session, int generation, PreviewOutcome outcome)
    {
        PostToUi(() =>
        {
            if (_disposed || generation != _loadGeneration || !ReferenceEquals(_activeSession, session))
                return;

            if (outcome.Kind == PreviewOutcomeKind.Ready)
            {
                _state = WindowsShellPreviewLoadState.Ready;
                if (IsMounted) Invalidate();
                return;
            }

            if (outcome.Kind == PreviewOutcomeKind.PendingAsync)
                return;

            FailLoad(generation, outcome.FallbackMessage);
        });
    }

    private void OnSessionKeyForwarded(IWindowsShellPreviewSession session, int generation, Key key)
    {
        PostToUi(() =>
        {
            if (_disposed || generation != _loadGeneration || !ReferenceEquals(_activeSession, session))
                return;
            _onKey?.Invoke(key);
        });
    }

    private void FailLoad(int generation, string? message)
    {
        if (_disposed || generation != _loadGeneration)
            return;

        TeardownActiveSession(restoreFocus: true);
        _state = WindowsShellPreviewLoadState.Failed;
        _failureMessage = string.IsNullOrWhiteSpace(message) ? null : message;

        if (!_failureNotified)
        {
            _failureNotified = true;
            PostToUi(() =>
            {
                if (_disposed || generation != _loadGeneration)
                    return;
                if (IsMounted) Invalidate();
                _onFailure?.Invoke();
            });
        }
        else if (IsMounted)
        {
            Invalidate();
        }
    }

    private void TeardownActiveSession(bool restoreFocus)
    {
        var session = _activeSession;
        var stateHandler = _activeSessionStateHandler;
        var keyHandler = _activeSessionKeyHandler;
        _activeSession = null;
        _activeSessionStateHandler = null;
        _activeSessionKeyHandler = null;
        if (session == null) return;

        if (stateHandler != null)
            session.StateChanged -= stateHandler;
        if (keyHandler != null)
            session.KeyForwarded -= keyHandler;

        if (restoreFocus)
        {
            try { session.RestoreHostFocus(); }
            catch { }
        }

        try { session.Dispose(); }
        catch { }
    }

    private IntPtr ResolveHostParentHwnd()
    {
        if (_hostParentHwndProvider != null)
            return _hostParentHwndProvider();

        try
        {
            var handle = Root?.Host?.TopLevel?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (handle != IntPtr.Zero)
                return handle;

            return App.DesktopLifetime?.MainWindow?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private void PostToUi(Action action)
    {
        if (_disposed) return;

        if (_uiDispatcherOverride != null)
        {
            _uiDispatcherOverride(action);
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                action();
        });
    }

    private static Div BuildStatusMessage(string statusKey, string message)
    {
        var div = new Div
        {
            Class = "win-shell-preview-status",
            Style = "flex:1;display:flex;align-items:center;justify-content:center;padding:20px;color:var(--text-muted);font-size:13px;",
            Children = { new Span(message) }
        };
        div.Attributes["data-status"] = statusKey;
        return div;
    }
}
