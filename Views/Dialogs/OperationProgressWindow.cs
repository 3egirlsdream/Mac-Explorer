using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using Microsoft.Extensions.DependencyInjection;
using AppIcons = MacExplorer.Assets.Icons;

namespace MacExplorer.AwAUI.Views.Dialogs;

/// <summary>
/// Independent non-modal AwAUI window displaying real-time file operation progress,
/// rate/ETA, pause/resume/cancel controls, and per-item failure diagnostics &amp; locate actions.
/// 1:1 behavioral and visual counterpart to Avalonia Views/Dialogs/FileOperationWindow.
/// </summary>
public sealed class OperationProgressWindow : IDisposable
{
    // Scale the 977 px reference window by the shared small button (24 DIP / 38 px).
    private const double ReferenceScale = 24d / 38;
    public static readonly double DefaultWidth = Math.Round(977 * ReferenceScale);
    internal const double SpeedVisibilityMinWidth = 500d;
    internal static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);
    private const double IndeterminateStepPercent = 8d;

    private static readonly ConcurrentDictionary<string, OperationObserver> ActiveObservers = new(StringComparer.Ordinal);
    private static volatile bool _shuttingDown;

    /// <summary>
    /// Optional host-supplied shutdown probe (e.g., <c>() =&gt; App.IsShuttingDown</c>).
    /// Combined with <see cref="CloseAll"/> shutdown flag.
    /// </summary>
    public static Func<bool>? IsShuttingDownProvider { get; set; }

    private readonly IBackgroundTaskManager _manager;
    private readonly BackgroundTaskInfo _task;
    private readonly FileOperationDisplay _display;
    private readonly IApplicationLauncherService? _launcher;
    private readonly TimeProvider _clock;
    private readonly Func<bool> _isShuttingDown;
    private readonly Action<string>? _onError;
    private readonly IOperationWindowSurface _surface;
    private readonly OperationProgressView _view;

    private double _fromProgress;
    private double _targetProgress;
    private double _displayedProgress;
    private long _progressStart;
    private long _sampleTime;
    private double _sampleAmount;
    private double _rate;
    private double _indeterminatePhase;
    private double _currentWidth;
    private bool _dismissed;
    private bool _disposed;
    private bool _isHiddenForConfirmation;
    private bool _wasShown;
    private string? _revealFeedbackError;
    private Snapshot _snapshot;

    internal sealed record Snapshot(
        string Heading,
        string Route,
        string Current,
        string CurrentTooltip,
        string Percent,
        double Progress,
        bool IsIndeterminate,
        double IndeterminateOffset,
        string Amount,
        string Speed,
        bool IsSpeedVisible,
        string Eta,
        bool ShowPause,
        bool PauseEnabled,
        string PauseLabel,
        bool ShowStop,
        bool StopEnabled,
        string StopLabel,
        bool ShowRevealInFinder,
        string RevealInFinderLabel,
        bool ShowRetry,
        string RetryLabel,
        bool ShowFailureSummary,
        string ErrorText,
        string? RevealFeedbackError,
        IReadOnlyList<FileTaskItemResult> Items,
        bool IsDeletion,
        string OperationIconPath,
        bool CanRevealItems);

    internal interface IOperationWindowSurface : IDisposable
    {
        bool IsVisible { get; }
        bool IsMinimized { get; }
        void AttachContent(Node content);
        void Show(string title, double width, double minHeight, double initialHeight);
        void Hide();
        void Minimize();
        void Close();
    }

    internal OperationProgressWindow(
        IBackgroundTaskManager manager,
        BackgroundTaskInfo task,
        IApplicationLauncherService? launcher = null,
        TimeProvider? clock = null,
        IOperationWindowSurface? surface = null,
        Func<bool>? isShuttingDown = null,
        Action<string>? onError = null)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        _task = task ?? throw new ArgumentNullException(nameof(task));
        _display = task.Request?.Operation
            ?? throw new ArgumentException("BackgroundTaskInfo must carry a FileOperationDisplay.", nameof(task));
        _launcher = launcher ?? ResolveLauncher();
        _clock = clock ?? TimeProvider.System;
        _isShuttingDown = isShuttingDown ?? IsApplicationShuttingDown;
        _onError = onError;
        _surface = surface ?? new AwWindowSurface(HandleClosingRequest);

        MinHeight = ComputeMinHeight(_task.Kind, _display.Kind);
        _currentWidth = DefaultWidth;
        Title = L("operation." + _display.Kind);
        RouteText = BuildRouteText(_task, _display);

        _view = new OperationProgressView(this);
        _surface.AttachContent(_view);
        _snapshot = BuildSnapshot(initial: true);
        Refresh();
    }

    /// <summary>
    /// Subscribes an independent non-modal progress window lifecycle to a queued file operation.
    /// Intended for wiring <c>BackgroundTaskManager.OperationQueued</c>.
    /// </summary>
    public static void Observe(IBackgroundTaskManager manager, BackgroundTaskInfo task)
    {
        if (manager == null || task?.Request?.Operation == null)
            return;

        var observer = new OperationObserver(
            manager,
            task,
            () => new OperationProgressWindow(manager, task),
            IsApplicationShuttingDown,
            onStopped: () => ActiveObservers.TryRemove(task.Id, out _));

        if (ActiveObservers.TryGetValue(task.Id, out var existing))
            existing.Dispose();
        ActiveObservers[task.Id] = observer;
        observer.Start();
    }

    /// <summary>
    /// Closes and releases all active progress windows (call during application shutdown).
    /// </summary>
    public static void CloseAll()
    {
        _shuttingDown = true;
        foreach (var kv in ActiveObservers.ToArray())
        {
            if (ActiveObservers.TryRemove(kv.Key, out var observer))
                observer.Dispose();
        }
    }

    internal static void ResetShutdownStateForTests() => _shuttingDown = false;

    internal static OperationObserver CreateObserverForTests(
        IBackgroundTaskManager manager,
        BackgroundTaskInfo task,
        Func<OperationProgressWindow> windowFactory,
        Func<bool>? isShuttingDown = null)
        => new(manager, task, windowFactory, isShuttingDown ?? (() => false), onStopped: null);

    internal static double ComputeMinHeight(BackgroundTaskKind taskKind, FileOperationPresentation presentation)
        => Math.Round((taskKind == BackgroundTaskKind.Delete ? 269
            : presentation == FileOperationPresentation.Paste ? 275
            : 279) * ReferenceScale);

    public string Title { get; }
    public string RouteText { get; }
    public double MinHeight { get; }
    public double CurrentWidth => _currentWidth;
    public bool IsVisible => !_disposed && _surface.IsVisible;
    public bool IsDismissed => _dismissed;
    public bool IsDisposed => _disposed;
    internal Snapshot CurrentSnapshot => _snapshot;
    internal OperationProgressView ContentView => _view;
    internal double DisplayedProgress => _displayedProgress;
    internal double TargetProgress => _targetProgress;

    internal void Show()
    {
        if (_disposed || _dismissed) return;
        _isHiddenForConfirmation = false;
        _wasShown = true;
        var initialHeight = ComputeInitialHeight();
        _surface.Show(Title, DefaultWidth, MinHeight, initialHeight);
        Refresh();
    }

    internal void HideForConfirmation()
    {
        if (_disposed) return;
        _isHiddenForConfirmation = true;
        if (_surface.IsVisible)
            _surface.Hide();
    }

    public void DismissAndClose()
    {
        if (_dismissed && _disposed) return;
        _dismissed = true;
        Dispose();
    }

    /// <summary>
    /// Mirrors Avalonia <c>FileOperationWindow.OnClosing</c>.
    /// Returns <c>true</c> when the close attempt must be cancelled (active task cancels or minimizes instead).
    /// </summary>
    internal bool HandleClosingRequest()
    {
        if (!_dismissed && !_isShuttingDown() && _task.IsActive && _task.State != BackgroundTaskState.NeedsAttention)
        {
            if (_task.CanCancel)
            {
                _manager.CancelTask(_task.Id);
                Refresh();
            }
            else
            {
                _surface.Minimize();
            }
            return true;
        }

        _dismissed = true;
        if (_task.State is BackgroundTaskState.Failed or BackgroundTaskState.NeedsAttention)
            _manager.RemoveTask(_task.Id);
        Dispose();
        return false;
    }

    /// <summary>
    /// Reconciles external native close if the host window was closed outside a cancelable Closing event.
    /// Returns <c>true</c> if observation should terminate.
    /// </summary>
    internal bool DetectExternalClose()
    {
        if (_disposed || _dismissed) return true;
        if (!_wasShown || _isHiddenForConfirmation || _surface.IsVisible || _surface.IsMinimized)
            return false;

        if (!_isShuttingDown() && _task.IsActive && _task.State != BackgroundTaskState.NeedsAttention)
        {
            if (_task.CanCancel)
            {
                _manager.CancelTask(_task.Id);
                Refresh();
            }
            return false;
        }

        _dismissed = true;
        if (_task.State is BackgroundTaskState.Failed or BackgroundTaskState.NeedsAttention)
            _manager.RemoveTask(_task.Id);
        Dispose();
        return true;
    }

    internal void SetViewportWidth(double width)
    {
        if (width <= 1d || Math.Abs(width - _currentWidth) < 0.5d)
            return;
        _currentWidth = width;
        var showSpeed = _currentWidth >= SpeedVisibilityMinWidth;
        if (showSpeed != _snapshot.IsSpeedVisible)
        {
            _snapshot = _snapshot with { IsSpeedVisible = showSpeed };
            _view.RequestRender();
        }
    }

    public void Refresh()
    {
        if (_disposed) return;

        var state = _task.State;
        var failure = IsFailureState(state);
        var uncertain = _display.Preparing || _display.FinderRunning || state == BackgroundTaskState.Waiting;
        var done = _display.ByItems ? _display.DoneItems : _display.DoneBytes;
        var total = _display.ByItems ? _display.TotalItems : _display.TotalBytes;
        var isIndeterminate = uncertain && state is BackgroundTaskState.Running or BackgroundTaskState.Waiting;
        var archiveUpdate = _display.Kind == FileOperationPresentation.ArchiveUpdate;
        var progress = archiveUpdate
            ? _task.Progress
            : total > 0 ? Math.Clamp(done * 100d / total, 0, 100) : 0;
        var visibleProgress = state == BackgroundTaskState.Running ? Math.Min(99d, progress) : progress;

        AdvanceProgress();
        UpdateProgress(visibleProgress, !uncertain && state == BackgroundTaskState.Running);

        if (isIndeterminate)
            _indeterminatePhase = (_indeterminatePhase + IndeterminateStepPercent) % 134d;
        else
            _indeterminatePhase = 0d;

        UpdateRate(done, total, !archiveUpdate && !uncertain && state == BackgroundTaskState.Running);

        if (!failure)
            _revealFeedbackError = null;

        _snapshot = BuildSnapshot(initial: false, state, failure, uncertain, isIndeterminate, done, total, progress, archiveUpdate);
        _view.RequestRender();
    }

    internal void AdvanceProgress()
    {
        if (!IsVisible || _surface.IsMinimized || _task.State != BackgroundTaskState.Running
            || _fromProgress == _targetProgress)
            return;

        // Smooth interpolation across ProgressInterval without ever surpassing confirmed work.
        var fraction = Math.Min(1d, _clock.GetElapsedTime(_progressStart) / ProgressInterval);
        _displayedProgress = _fromProgress + (_targetProgress - _fromProgress) * fraction;
    }

    private void UpdateProgress(double progress, bool running)
    {
        if (!running || !IsVisible || _surface.IsMinimized || progress < _targetProgress)
        {
            _fromProgress = _targetProgress = _displayedProgress = progress;
            return;
        }
        if (Math.Abs(progress - _targetProgress) < double.Epsilon)
            return;

        _fromProgress = _displayedProgress;
        _targetProgress = progress;
        _progressStart = _clock.GetTimestamp();
    }

    private void UpdateRate(long done, long total, bool running)
    {
        if (!running)
        {
            _sampleTime = 0;
            _rate = 0;
        }
        else if (_sampleTime == 0)
        {
            _sampleTime = _clock.GetTimestamp();
            _sampleAmount = done;
        }
        else if (_clock.GetElapsedTime(_sampleTime).TotalSeconds is >= 0.5 and var seconds)
        {
            _rate = Math.Max(0, done - _sampleAmount) / seconds;
            _sampleTime = _clock.GetTimestamp();
            _sampleAmount = done;
        }
    }

    private Snapshot BuildSnapshot(
        bool initial,
        BackgroundTaskState state = BackgroundTaskState.Waiting,
        bool failure = false,
        bool uncertain = true,
        bool isIndeterminate = false,
        long done = 0,
        long total = 0,
        double progress = 0,
        bool archiveUpdate = false)
    {
        var deletion = _task.Kind == BackgroundTaskKind.Delete;
        var iconPath = deletion
            ? AppIcons.Delete
            : _display.Kind == FileOperationPresentation.Copy ? AppIcons.DocumentCopy : AppIcons.Folder;

        if (initial)
        {
            return new Snapshot(
                Heading: Title,
                Route: RouteText,
                Current: "",
                CurrentTooltip: "",
                Percent: "",
                Progress: 0,
                IsIndeterminate: false,
                IndeterminateOffset: 0,
                Amount: "",
                Speed: "",
                IsSpeedVisible: _currentWidth >= SpeedVisibilityMinWidth,
                Eta: "",
                ShowPause: !deletion,
                PauseEnabled: false,
                PauseLabel: L("operation.pause"),
                ShowStop: _task.CanCancel,
                StopEnabled: true,
                StopLabel: L("operation.stop"),
                ShowRevealInFinder: false,
                RevealInFinderLabel: L("operation.reveal_in_finder"),
                ShowRetry: false,
                RetryLabel: L("operation.retry"),
                ShowFailureSummary: false,
                ErrorText: "",
                RevealFeedbackError: null,
                Items: Array.Empty<FileTaskItemResult>(),
                IsDeletion: deletion,
                OperationIconPath: iconPath,
                CanRevealItems: _launcher != null);
        }

        var percentText = uncertain
            ? ""
            : $"{(state == BackgroundTaskState.Running ? Math.Min(99, Math.Floor(progress)) : Math.Round(progress))}%";

        var currentText = failure
            ? _task.CurrentFile ?? ""
            : state switch
            {
                BackgroundTaskState.Paused or BackgroundTaskState.Pausing or BackgroundTaskState.Cancelling or BackgroundTaskState.Waiting =>
                    StateText(_task),
                _ when _display.Preparing => L("operation.calculating"),
                _ => string.IsNullOrEmpty(_task.CurrentFile) ? "" : L("operation.current", SafeFileName(_task.CurrentFile))
            };

        var amountText = archiveUpdate || _display.Preparing || _display.FinderRunning
            ? ""
            : _display.ByItems
                ? L("operation.processed", done, total)
                : FormatBytes(done) + " / " + FormatBytes(total);

        var speedText = _rate > 0 && !_display.ByItems ? FormatBytes(_rate) + "/s" : "";
        var etaText = _rate > 0 && total > done ? L("operation.eta", Math.Ceiling((total - done) / _rate)) : "";
        var pauseLabel = L(state is BackgroundTaskState.Paused or BackgroundTaskState.Pausing
            ? "operation.resume"
            : "operation.pause");

        return new Snapshot(
            Heading: Title,
            Route: RouteText,
            Current: currentText,
            CurrentTooltip: _task.CurrentFile ?? "",
            Percent: percentText,
            Progress: Math.Clamp(_displayedProgress, 0d, 100d),
            IsIndeterminate: isIndeterminate,
            IndeterminateOffset: _indeterminatePhase - 34d,
            Amount: amountText,
            Speed: speedText,
            IsSpeedVisible: _currentWidth >= SpeedVisibilityMinWidth,
            Eta: etaText,
            ShowPause: !deletion && !failure,
            PauseEnabled: state is BackgroundTaskState.Running or BackgroundTaskState.Waiting
                or BackgroundTaskState.Paused or BackgroundTaskState.Pausing,
            PauseLabel: pauseLabel,
            ShowStop: !failure && _task.CanCancel,
            StopEnabled: state != BackgroundTaskState.Cancelling,
            StopLabel: L("operation.stop"),
            ShowRevealInFinder: failure && _launcher != null && !string.IsNullOrEmpty(_task.RevealPath),
            RevealInFinderLabel: L("operation.reveal_in_finder"),
            ShowRetry: failure && _task.CanRetry,
            RetryLabel: L("operation.retry"),
            ShowFailureSummary: failure,
            ErrorText: failure ? (_task.ErrorMessage ?? "") : "",
            RevealFeedbackError: _revealFeedbackError,
            Items: failure ? _task.Items : Array.Empty<FileTaskItemResult>(),
            IsDeletion: deletion,
            OperationIconPath: iconPath,
            CanRevealItems: _launcher != null);
    }

    internal void PauseOrResume()
    {
        if (_disposed) return;
        if (_task.State is BackgroundTaskState.Paused or BackgroundTaskState.Pausing)
            _manager.ResumeTask(_task.Id);
        else
            _manager.PauseTask(_task.Id);
        Refresh();
    }

    internal void StopOperation()
    {
        if (_disposed) return;
        _manager.CancelTask(_task.Id);
        Refresh();
    }

    internal void RetryOperation()
    {
        if (_disposed) return;
        _revealFeedbackError = null;
        _manager.RetryTask(_task.Id);
        Refresh();
    }

    internal Task RevealTargetInFinderAsync() => RevealPathAsync(_task.RevealPath);

    internal Task RevealItemAsync(FileTaskItemResult item)
        => RevealPathAsync(GetItemRevealPath(item));

    internal static string? GetItemRevealPath(FileTaskItemResult item)
    {
        if (item == null) return null;
        if (item.State == FileTaskItemState.Completed)
            return !string.IsNullOrEmpty(item.Destination) ? item.Destination : item.Source;
        return !string.IsNullOrEmpty(item.Source) ? item.Source : item.Destination;
    }

    internal async Task RevealPathAsync(string? rawPath)
    {
        if (_launcher == null || string.IsNullOrWhiteSpace(rawPath))
            return;

        var target = rawPath;
        if (!File.Exists(target) && !Directory.Exists(target))
        {
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(target));
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
            {
                ReportRevealError(LocalizationText.Get("项目或所在目录已不存在"));
                return;
            }
            target = parent;
        }

        try
        {
            _revealFeedbackError = null;
            await _launcher.RevealInFinderAsync(target);
            if (!_disposed)
            {
                _snapshot = _snapshot with { RevealFeedbackError = null };
                _view.RequestRender();
            }
        }
        catch (Exception ex)
        {
            ReportRevealError(ex.Message);
        }
    }

    private void ReportRevealError(string message)
    {
        _revealFeedbackError = message;
        _onError?.Invoke(message);
        if (!_disposed)
        {
            _snapshot = _snapshot with { RevealFeedbackError = message };
            _view.RequestRender();
        }
    }

    private double ComputeInitialHeight()
    {
        if (!IsFailureState(_task.State))
            return MinHeight;
        var extra = 44d + Math.Min(136d, _task.Items.Count * 28d);
        return MinHeight + Math.Min(180d, extra);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _dismissed = true;
        try { _surface.Close(); } catch { }
        try { _surface.Dispose(); } catch { }
    }

    private static bool IsFailureState(BackgroundTaskState state)
        => state is BackgroundTaskState.NeedsAttention or BackgroundTaskState.Failed;

    private static bool IsApplicationShuttingDown()
        => _shuttingDown || (IsShuttingDownProvider?.Invoke() ?? false);

    private static IApplicationLauncherService? ResolveLauncher()
    {
        try { return App.Services?.GetService<IApplicationLauncherService>(); }
        catch { return null; }
    }

    private static string BuildRouteText(BackgroundTaskInfo task, FileOperationDisplay display)
    {
        var deletion = task.Kind == BackgroundTaskKind.Delete;
        var sources = task.Request?.Sources ?? Array.Empty<string>();
        var first = sources.FirstOrDefault() ?? "";
        var name = sources.Count == 1 ? SafeFileName(first) : L("operation.count", sources.Count);
        var destination = SafeFileName(task.Request?.Destination);
        return display.Kind switch
        {
            FileOperationPresentation.Paste => L("operation.to", destination),
            FileOperationPresentation.EmptyTrash => L("operation.trash-location"),
            FileOperationPresentation.ArchiveUpdate => destination,
            _ when deletion => L("operation.cleaning", name),
            _ => name + " → " + destination
        };
    }

    private static string SafeFileName(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        return Path.GetFileName(trimmed);
    }

    private static string L(string key, params object?[] args) => LocalizationText.Get(key, args);

    internal static string FormatBytes(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var index = 0;
        while (bytes >= 1024 && index < units.Length - 1) { bytes /= 1024; index++; }
        return $"{bytes:0.#} {units[index]}";
    }

    internal static string StateText(BackgroundTaskInfo task)
    {
        if (DisplayKind(task) is BackgroundTaskKind.RemoteDownload or BackgroundTaskKind.RemoteUpload
            && task.State == BackgroundTaskState.NeedsAttention
            && new[] { "connection", "disconnect", "socket", "连接", "断开" }.Any(word =>
                (task.ErrorDetail ?? task.ErrorMessage ?? "").Contains(word, StringComparison.OrdinalIgnoreCase)))
            return LocalizationText.Get("连接已断开");

        return LocalizationText.Get(task.State switch
        {
            BackgroundTaskState.Running => "进行中",
            BackgroundTaskState.Waiting => "等待开始",
            BackgroundTaskState.Pausing => "正在暂停",
            BackgroundTaskState.Paused => "已暂停",
            BackgroundTaskState.Cancelling => "正在取消",
            BackgroundTaskState.Cancelled => "已取消",
            BackgroundTaskState.NeedsAttention => "需要处理",
            BackgroundTaskState.Failed => "失败",
            _ => "已完成"
        });
    }

    private static BackgroundTaskKind DisplayKind(BackgroundTaskInfo task)
    {
        if (task.Kind != BackgroundTaskKind.Copy || task.Request is not { } request) return task.Kind;
        if (request.Destination is { } destination && VirtualPath.IsRemotePath(destination))
            return BackgroundTaskKind.RemoteUpload;
        return request.Sources.Any(VirtualPath.IsRemotePath) ? BackgroundTaskKind.RemoteDownload : task.Kind;
    }

    /// <summary>
    /// Polls <see cref="FileOperationDisplay.ShouldShow"/> and <see cref="FileOperationDisplay.Confirming"/>
    /// at 100ms intervals, lazily creating the window, hiding during confirmation, and releasing upon terminal state.
    /// </summary>
    internal sealed class OperationObserver : IDisposable
    {
        private readonly IBackgroundTaskManager _manager;
        private readonly BackgroundTaskInfo _task;
        private readonly Func<OperationProgressWindow> _windowFactory;
        private readonly Func<bool> _isShuttingDown;
        private readonly Action? _onStopped;
        private OperationProgressWindow? _window;
        private Timer? _timer;
        private int _tickScheduled;
        private int _stopped;

        internal OperationObserver(
            IBackgroundTaskManager manager,
            BackgroundTaskInfo task,
            Func<OperationProgressWindow> windowFactory,
            Func<bool> isShuttingDown,
            Action? onStopped)
        {
            _manager = manager;
            _task = task;
            _windowFactory = windowFactory;
            _isShuttingDown = isShuttingDown;
            _onStopped = onStopped;
        }

        internal OperationProgressWindow? Window => _window;
        internal bool IsStopped => Volatile.Read(ref _stopped) != 0;

        internal void Start()
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (IsStopped) return;
                if (Tick())
                {
                    _timer = new Timer(OnTimerElapsed, null, ProgressInterval, ProgressInterval);
                }
            });
        }

        private void OnTimerElapsed(object? state)
        {
            if (IsStopped) return;
            if (Interlocked.Exchange(ref _tickScheduled, 1) != 0) return;
            try
            {
                Dispatcher.UIThread.Post(() =>
                {
                    Interlocked.Exchange(ref _tickScheduled, 0);
                    if (IsStopped) return;
                    if (!Tick())
                        Stop();
                });
            }
            catch
            {
                Interlocked.Exchange(ref _tickScheduled, 0);
            }
        }

        internal bool Tick()
        {
            if (IsStopped) return false;

            if (_task.State is BackgroundTaskState.Completed or BackgroundTaskState.Cancelled || _isShuttingDown())
            {
                CloseWindowAndStop();
                return false;
            }

            if (_window?.IsDismissed == true)
            {
                CloseWindowAndStop();
                return false;
            }

            if (_window != null && _window.DetectExternalClose())
            {
                CloseWindowAndStop();
                return false;
            }

            var operation = _task.Request?.Operation;
            if (operation == null)
            {
                CloseWindowAndStop();
                return false;
            }

            if (operation.Confirming)
            {
                _window?.HideForConfirmation();
                return true;
            }

            if (!operation.ShouldShow(_task.State))
                return true;

            _window ??= _windowFactory();
            if (!_window.IsVisible)
                _window.Show();
            _window.Refresh();
            return true;
        }

        private void CloseWindowAndStop()
        {
            var w = _window;
            _window = null;
            w?.DismissAndClose();
            Stop();
        }

        private void Stop()
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
            try { _timer?.Dispose(); } catch { }
            _timer = null;
            _onStopped?.Invoke();
        }

        public void Dispose()
        {
            CloseWindowAndStop();
        }
    }

    /// <summary>
    /// Concrete host wrapping a genuine independent non-modal <see cref="global::AwAUI.UI.Window"/>.
    /// </summary>
    private sealed class AwWindowSurface(Func<bool> cancelClose) : IOperationWindowSurface
    {
        private global::AwAUI.UI.Window? _window;
        private Node? _content;
        private bool _closing;

        public bool IsVisible => _window?.IsVisible == true;
        public bool IsMinimized => _window?.WindowState == WindowState.Minimized;

        public void AttachContent(Node content)
        {
            _content = content;
            if (_window != null)
                _window.Content = content;
        }

        public void Show(string title, double width, double minHeight, double initialHeight)
        {
            if (_window == null)
            {
                _window = new global::AwAUI.UI.Window(new WindowOptions
                {
                    Title = title,
                    Size = new Size((float)width, (float)initialHeight),
                    MinWidth = 360f,
                    MinHeight = (float)minHeight,
                    Decorations = WindowDecorations.ExtendClientArea,
                    StartupLocation = WindowStartupLocation.CenterScreen,
                    Resizable = true,
                    ShowInTaskbar = true,
                    Topmost = false,
                    Theme = ThemeStylesheet.IsDark ? WindowTheme.Dark : WindowTheme.Light
                })
                {
                    Content = _content
                };
                _window.ClosingRequested += OnClosing;
            }
            if (!_window.IsVisible && !IsMinimized)
            {
                if (App.DesktopLifetime.MainWindow?.AwWindow is { IsVisible: true } owner)
                    _window.Show(owner);
                else
                    _window.Show();
            }
        }

        private void OnClosing(WindowClosingEventArgs args)
        {
            if (args.Cancel) return;
            _closing = true;
            try { args.Cancel = cancelClose(); }
            finally { _closing = false; }
        }

        public void Hide()
        {
            if (_window?.IsVisible == true)
                _window.Hide();
        }

        public void Minimize()
        {
            _window?.Minimize();
        }

        public void Close()
        {
            var window = _window;
            _window = null;
            if (window != null)
            {
                window.ClosingRequested -= OnClosing;
                if (!_closing && !window.IsClosed) window.Close();
            }
        }

        public void Dispose()
        {
            Close();
            _content = null;
        }
    }

    /// <summary>
    /// Pure AwAUI Component rendering the exact FileOperationWindow layout,
    /// using global theme CSS tokens and <see cref="GlobalControls"/>.
    /// </summary>
    internal sealed class OperationProgressView : global::AwAUI.UI.Component
    {
        private readonly OperationProgressWindow _owner;
        private readonly Action<bool> _themeChanged;
        private readonly Action _languageChanged;
        private ILocalizationService? _localization;
        private readonly Ref<Element> _rootElement = new();

        internal OperationProgressView(OperationProgressWindow owner)
        {
            _owner = owner;
            _themeChanged = _ => Dispatcher.UIThread.Post(() =>
            {
                if (IsMounted) Invalidate();
            });
            _languageChanged = () => Dispatcher.UIThread.Post(() =>
            {
                if (IsMounted) _owner.Refresh();
            });
        }

        internal void RequestRender()
        {
            SyncViewportWidth();
            if (IsMounted) Invalidate();
        }

        internal Node BuildForTest() => Build();

        protected override void OnMount()
        {
            base.OnMount();
            ThemeStylesheet.Changed += _themeChanged;
            _localization = LocalizationService.Current;
            if (_localization != null)
                _localization.LanguageChanged += _languageChanged;
        }

        protected override void OnUnmount()
        {
            ThemeStylesheet.Changed -= _themeChanged;
            if (_localization != null)
            {
                _localization.LanguageChanged -= _languageChanged;
                _localization = null;
            }
            base.OnUnmount();
        }

        private void SyncViewportWidth()
        {
            if (_rootElement.Current is not { } root) return;
            try
            {
                var rect = root.GetBoundingClientRect();
                if (rect.Width > 1f)
                    _owner.SetViewportWidth(rect.Width);
            }
            catch { }
        }

        protected override Node Build()
        {
            var s = _owner.CurrentSnapshot;
            var iconBg = s.IsDeletion ? "var(--surface-muted)" : "var(--interaction-selected)";
            var iconHex = s.IsDeletion
                ? (ThemeStylesheet.IsDark ? "#9CA3AF" : "#59606B")
                : (ThemeStylesheet.IsDark ? "#4C8BF5" : "#2463D4");

            var root = new Div
            {
                Ref = _rootElement,
                Class = "operation-progress-window",
                Style = "width:100%;height:100%;display:flex;flex-direction:column;box-sizing:border-box;"
                      + "padding:32px 15px 8px 18px;background:var(--dialog-content-bg);color:var(--text-primary);"
                      + "font-family:var(--font-ui);user-select:none;overflow:hidden;"
            };

            // Row 0: Header (44px IconTile + Heading/Route/Current + Percent)
            var header = new Div
            {
                Class = "operation-header",
                Style = "display:flex;flex-direction:row;align-items:flex-start;gap:13px;margin:0 4px 7px 1px;flex-shrink:0;"
            };

            var iconTile = new Div
            {
                Class = "operation-icon-tile",
                Style = $"width:44px;height:44px;border-radius:var(--radius-lg, 10px);background:{iconBg};"
                      + "display:flex;align-items:center;justify-content:center;margin-top:3px;flex-shrink:0;"
            };
            iconTile.Children.Add(FluentIcon.Create(s.OperationIconPath, 26, iconHex));
            header.Children.Add(iconTile);

            var titleCol = new Div
            {
                Style = "display:flex;flex-direction:column;gap:1px;flex:1;min-width:0;"
            };
            var heading = new Span(s.Heading)
            {
                Class = "operation-heading",
                Style = "font-size:var(--font-size-title, 18px);font-weight:600;color:var(--text-primary);"
                      + "overflow:hidden;text-overflow:ellipsis;white-space:nowrap;display:block;"
            };
            heading.Attributes["title"] = s.Heading;
            titleCol.Children.Add(heading);

            var route = new Span(s.Route)
            {
                Class = "operation-meta operation-route",
                Style = "font-size:var(--font-size-body, 13px);color:var(--text-secondary);"
                      + "overflow:hidden;text-overflow:ellipsis;white-space:nowrap;display:block;"
            };
            route.Attributes["title"] = s.Route;
            titleCol.Children.Add(route);

            var current = new Span(s.Current)
            {
                Class = "operation-meta operation-current",
                Style = "font-size:var(--font-size-body, 13px);color:var(--text-secondary);"
                      + "overflow:hidden;text-overflow:ellipsis;white-space:nowrap;display:block;min-height:18px;"
            };
            if (!string.IsNullOrEmpty(s.CurrentTooltip))
                current.Attributes["title"] = s.CurrentTooltip;
            titleCol.Children.Add(current);
            header.Children.Add(titleCol);

            var percent = new Span(s.Percent)
            {
                Class = "operation-percent",
                Style = "font-size:var(--font-size-display, 24px);font-weight:600;color:var(--text-primary);"
                      + "margin-top:6px;flex-shrink:0;white-space:nowrap;"
            };
            header.Children.Add(percent);
            root.Children.Add(header);

            // Row 1: ProgressBar (6px height, 3px corner radius)
            var barTrack = new Div
            {
                Class = s.IsIndeterminate ? "operation-progress-track indeterminate" : "operation-progress-track",
                Style = "height:6px;border-radius:3px;background:var(--border-color);margin:0 5px 0 0;"
                      + "position:relative;overflow:hidden;flex-shrink:0;"
            };
            if (s.IsIndeterminate)
            {
                var leftPct = s.IndeterminateOffset.ToString("0.##", CultureInfo.InvariantCulture);
                barTrack.Children.Add(new Div
                {
                    Class = "operation-progress-fill indeterminate",
                    Style = $"position:absolute;top:0;bottom:0;left:{leftPct}%;width:34%;border-radius:3px;background:var(--accent);"
                });
            }
            else
            {
                var widthPct = s.Progress.ToString("0.##", CultureInfo.InvariantCulture);
                barTrack.Children.Add(new Div
                {
                    Class = "operation-progress-fill",
                    Style = $"height:100%;width:{widthPct}%;border-radius:3px;background:var(--accent);"
                });
            }
            root.Children.Add(barTrack);

            // Row 2: Metrics (Amount | Speed | Eta)
            var metrics = new Div
            {
                Class = "operation-metrics",
                Style = "display:flex;flex-direction:row;align-items:center;margin:4px 5px 0 0;min-height:18px;flex-shrink:0;"
            };
            metrics.Children.Add(new Span(s.Amount)
            {
                Class = "operation-meta operation-amount",
                Style = "flex:1;min-width:0;font-size:var(--font-size-body, 13px);color:var(--text-secondary);"
                      + "overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            if (s.IsSpeedVisible)
            {
                metrics.Children.Add(new Span(s.Speed)
                {
                    Class = "operation-meta operation-speed",
                    Style = "flex-shrink:0;font-size:var(--font-size-body, 13px);color:var(--text-secondary);"
                          + "text-align:center;padding:0 8px;white-space:nowrap;"
                });
            }
            metrics.Children.Add(new Span(s.Eta)
            {
                Class = "operation-meta operation-eta",
                Style = "flex:1;min-width:0;font-size:var(--font-size-body, 13px);color:var(--text-secondary);"
                      + "text-align:right;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            root.Children.Add(metrics);

            // Row 3: Action buttons (Pause/Resume, Stop, RevealInFinder, Retry)
            var actions = new Div
            {
                Class = "operation-actions",
                Style = "display:flex;flex-direction:row;justify-content:flex-end;align-items:center;"
                      + "gap:9px;margin-top:3px;flex-shrink:0;"
            };

            if (s.ShowPause)
            {
                var pauseBtn = GlobalControls.Button(
                    s.PauseLabel,
                    _owner.PauseOrResume,
                    variant: "secondary",
                    compact: true,
                    enabled: s.PauseEnabled,
                    extraClass: "small");
                pauseBtn.Style = "min-width:66px;justify-content:center;";
                actions.Children.Add(pauseBtn);
            }

            if (s.ShowStop)
            {
                var stopBtn = GlobalControls.Button(
                    s.StopLabel,
                    _owner.StopOperation,
                    variant: "secondary",
                    compact: true,
                    enabled: s.StopEnabled,
                    extraClass: "small");
                stopBtn.Style = "min-width:66px;justify-content:center;";
                actions.Children.Add(stopBtn);
            }

            if (s.ShowRevealInFinder)
            {
                var revealBtn = GlobalControls.Button(
                    s.RevealInFinderLabel,
                    () => _ = _owner.RevealTargetInFinderAsync(),
                    variant: "secondary",
                    compact: true,
                    extraClass: "small");
                revealBtn.Style = "min-width:66px;justify-content:center;";
                actions.Children.Add(revealBtn);
            }

            if (s.ShowRetry)
            {
                var retryBtn = GlobalControls.Button(
                    s.RetryLabel,
                    _owner.RetryOperation,
                    variant: "secondary",
                    compact: true,
                    extraClass: "small");
                retryBtn.Style = "min-width:66px;justify-content:center;";
                actions.Children.Add(retryBtn);
            }

            root.Children.Add(actions);

            // Row 4: Failure summary (Error + Per-item Results with locate actions)
            if (s.ShowFailureSummary)
            {
                var failureBox = new Div
                {
                    Class = "operation-failure-summary",
                    Style = "display:flex;flex-direction:column;gap:4px;max-height:172px;margin-top:8px;"
                          + "flex:1;min-height:0;overflow:hidden;"
                };

                var combinedError = !string.IsNullOrEmpty(s.RevealFeedbackError)
                    ? (string.IsNullOrEmpty(s.ErrorText)
                        ? s.RevealFeedbackError
                        : s.ErrorText + Environment.NewLine + s.RevealFeedbackError)
                    : s.ErrorText;

                if (!string.IsNullOrEmpty(combinedError))
                {
                    var errEl = new Span(combinedError)
                    {
                        Class = "operation-error",
                        Style = "font-size:var(--font-size-body, 13px);color:var(--danger);max-height:64px;"
                              + "overflow-y:auto;white-space:pre-wrap;word-break:break-word;user-select:text;flex-shrink:0;"
                    };
                    errEl.Attributes["title"] = combinedError;
                    failureBox.Children.Add(errEl);
                }

                if (s.Items.Count > 0)
                {
                    var list = new Div
                    {
                        Class = "operation-results",
                        Style = "display:flex;flex-direction:column;gap:2px;flex:1;min-height:0;overflow-y:auto;"
                    };
                    foreach (var item in s.Items)
                    {
                        var captured = item;
                        var row = new Div
                        {
                            Class = "operation-result-row",
                            Style = "display:flex;flex-direction:row;align-items:center;gap:10px;"
                                  + "padding:2px 4px;border-radius:var(--radius-sm, 4px);min-height:24px;flex-shrink:0;"
                        };

                        var stateColor = captured.State == FileTaskItemState.Failed
                            ? "var(--danger)"
                            : "var(--text-secondary)";
                        row.Children.Add(new Span(captured.StateLabel)
                        {
                            Class = "operation-result-state",
                            Style = $"font-size:var(--font-size-label, 12px);color:{stateColor};flex-shrink:0;white-space:nowrap;"
                        });

                        var sourceSpan = new Span(captured.Source)
                        {
                            Class = "operation-result-source",
                            Style = "flex:1;min-width:0;font-size:var(--font-size-label, 12px);color:var(--text-primary);"
                                  + "overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                        };
                        if (!string.IsNullOrEmpty(captured.Detail))
                            sourceSpan.Attributes["title"] = captured.Detail;
                        row.Children.Add(sourceSpan);

                        if (s.CanRevealItems && !string.IsNullOrEmpty(GetItemRevealPath(captured)))
                        {
                            var locateBtn = GlobalControls.Button(
                                null,
                                () => _ = _owner.RevealItemAsync(captured),
                                variant: "ghost",
                                compact: true,
                                iconPath: AppIcons.Location,
                                iconSize: 14,
                                title: s.RevealInFinderLabel,
                                isIconOnly: true,
                                extraClass: "operation-item-locate");
                            locateBtn.Style = "width:22px;height:22px;padding:0;flex-shrink:0;";
                            row.Children.Add(locateBtn);
                        }

                        list.Children.Add(row);
                    }
                    failureBox.Children.Add(list);
                }

                root.Children.Add(failureBox);
            }

            return root;
        }
    }
}
