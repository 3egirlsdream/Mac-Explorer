using System;
using System.Threading;
using System.Threading.Tasks;

namespace Avalonia.Threading;

public enum DispatcherPriority
{
    Invalid = -1,
    MinValue = 1,
    ApplicationIdle = 1,
    ContextIdle = 2,
    Background = 3,
    Input = 4,
    Loaded = 5,
    Render = 6,
    DataBind = 7,
    Normal = 8,
    Send = 9,
    MaxValue = 10
}

public sealed class DispatcherUnhandledExceptionEventArgs : EventArgs
{
    public DispatcherUnhandledExceptionEventArgs(Exception exception) => Exception = exception;
    public Exception Exception { get; }
    public bool Handled { get; set; }
}

public sealed class DispatcherOperation(Task task)
{
    public Task GetTask() => task;
    public System.Runtime.CompilerServices.TaskAwaiter GetAwaiter() => task.GetAwaiter();
    public System.Runtime.CompilerServices.ConfiguredTaskAwaitable ConfigureAwait(bool continueOnCapturedContext)
        => task.ConfigureAwait(continueOnCapturedContext);
}

public interface IDispatcher
{
    bool CheckAccess();
    void VerifyAccess();
    void Post(Action action, DispatcherPriority priority = DispatcherPriority.Normal);
    void Invoke(Action action, DispatcherPriority priority = DispatcherPriority.Normal);
    DispatcherOperation InvokeAsync(Action action, DispatcherPriority priority = DispatcherPriority.Normal);
    Task<T> InvokeAsync<T>(Func<T> func, DispatcherPriority priority = DispatcherPriority.Normal);
    Task InvokeAsync(Func<Task> func, DispatcherPriority priority = DispatcherPriority.Normal);
    Task<T> InvokeAsync<T>(Func<Task<T>> func, DispatcherPriority priority = DispatcherPriority.Normal);
}

public sealed class Dispatcher : IDispatcher
{
    public static Dispatcher UIThread { get; } = new();

    private static AwAUI.Threading.IDispatcher? _awDispatcher;
    private static readonly System.Collections.Concurrent.ConcurrentQueue<Action> PendingBeforeAttach = new();
    private static int _uiThreadId;

    public static void Attach(AwAUI.Threading.IDispatcher dispatcher)
    {
        _awDispatcher = dispatcher;
        if (dispatcher.CheckAccess())
            _uiThreadId = Environment.CurrentManagedThreadId;
        while (PendingBeforeAttach.TryDequeue(out var pending))
        {
            dispatcher.Post(() => UIThread.RunGuarded(pending));
        }
    }

    public static void SetUiThread() => _uiThreadId = Environment.CurrentManagedThreadId;

    public event EventHandler<DispatcherUnhandledExceptionEventArgs>? UnhandledException;

    public bool CheckAccess()
    {
        if (_awDispatcher != null)
            return _awDispatcher.CheckAccess();
        return _uiThreadId == 0 || Environment.CurrentManagedThreadId == _uiThreadId;
    }

    public void VerifyAccess()
    {
        if (!CheckAccess())
            throw new InvalidOperationException("Call from invalid thread.");
    }

    public void Post(Action action, DispatcherPriority priority = DispatcherPriority.Normal)
    {
        if (_awDispatcher != null)
        {
            _awDispatcher.Post(() => RunGuarded(action));
            return;
        }
        PendingBeforeAttach.Enqueue(action);
        if (_awDispatcher != null)
        {
            while (PendingBeforeAttach.TryDequeue(out var pending))
                _awDispatcher.Post(() => RunGuarded(pending));
        }
    }

    public void Invoke(Action action, DispatcherPriority priority = DispatcherPriority.Normal)
    {
        if (CheckAccess()) { RunGuarded(action); return; }
        InvokeAsync(action, priority).GetTask().GetAwaiter().GetResult();
    }

    public DispatcherOperation InvokeAsync(Action action, DispatcherPriority priority = DispatcherPriority.Normal)
    {
        if (CheckAccess())
        {
            RunGuarded(action);
            return new DispatcherOperation(Task.CompletedTask);
        }
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                if (!HandleException(ex))
                    tcs.TrySetException(ex);
                else
                    tcs.TrySetResult();
            }
        }, priority);
        return new DispatcherOperation(tcs.Task);
    }

    public Task<T> InvokeAsync<T>(Func<T> func, DispatcherPriority priority = DispatcherPriority.Normal)
        => InvokeAsync(func, priority, false);

    public Task<T> InvokeAsync<T>(Func<T> func, DispatcherPriority priority, bool _)
    {
        if (CheckAccess())
            return Task.FromResult(func());
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try { tcs.TrySetResult(func()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }, priority);
        return tcs.Task;
    }

    public Task InvokeAsync(Func<Task> func, DispatcherPriority priority = DispatcherPriority.Normal)
    {
        if (CheckAccess())
            return func();
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(async () =>
        {
            try
            {
                await func().ConfigureAwait(false);
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }, priority);
        return tcs.Task;
    }

    public Task<T> InvokeAsync<T>(Func<Task<T>> func, DispatcherPriority priority = DispatcherPriority.Normal)
    {
        if (CheckAccess())
            return func();
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(async () =>
        {
            try { tcs.TrySetResult(await func().ConfigureAwait(false)); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }, priority);
        return tcs.Task;
    }

    private void RunGuarded(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            if (!HandleException(ex))
                throw;
        }
    }

    private bool HandleException(Exception ex)
    {
        var args = new DispatcherUnhandledExceptionEventArgs(ex);
        UnhandledException?.Invoke(this, args);
        return args.Handled;
    }
}

public sealed class DispatcherTimer : IDisposable
{
    private Timer? _timer;
    private TimeSpan _interval = TimeSpan.FromSeconds(1);
    private bool _isEnabled;

    public DispatcherTimer() { }

    public DispatcherTimer(TimeSpan interval, DispatcherPriority priority, EventHandler callback)
    {
        _interval = interval;
        Tick += callback;
        Start();
    }

    public TimeSpan Interval
    {
        get => _interval;
        set
        {
            _interval = value;
            if (_isEnabled && _timer != null)
                _timer.Change(_interval, _interval);
        }
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value) return;
            if (value) Start(); else Stop();
        }
    }

    public event EventHandler? Tick;

    public void Start()
    {
        if (_isEnabled) return;
        _isEnabled = true;
        _timer ??= new Timer(_ => Dispatcher.UIThread.Post(() =>
        {
            if (_isEnabled) Tick?.Invoke(this, EventArgs.Empty);
        }), null, _interval, _interval);
        _timer.Change(_interval, _interval);
    }

    public void Stop()
    {
        _isEnabled = false;
        _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public static IDisposable RunOnce(Action action, TimeSpan interval, DispatcherPriority priority = DispatcherPriority.Normal)
    {
        Timer? timer = null;
        timer = new Timer(_ =>
        {
            timer?.Dispose();
            Dispatcher.UIThread.Post(action, priority);
        }, null, interval, Timeout.InfiniteTimeSpan);
        return timer;
    }

    public void Dispose()
    {
        Stop();
        _timer?.Dispose();
        _timer = null;
    }
}

public static class DispatcherTaskExtensions
{
    public static Task GetTask(this Task task) => task;
}
