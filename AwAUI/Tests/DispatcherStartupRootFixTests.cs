using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class DispatcherStartupRootFixTests : IDisposable
{
    private static readonly FieldInfo AwDispatcherField = typeof(Dispatcher)
        .GetField("_awDispatcher", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("_awDispatcher field not found.");
    private static readonly FieldInfo UiThreadIdField = typeof(Dispatcher)
        .GetField("_uiThreadId", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("_uiThreadId field not found.");
    private static readonly FieldInfo PendingField = typeof(Dispatcher)
        .GetField("PendingBeforeAttach", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("PendingBeforeAttach field not found.");

    private readonly object? _savedAwDispatcher;
    private readonly int _savedUiThreadId;

    public DispatcherStartupRootFixTests()
    {
        _savedAwDispatcher = AwDispatcherField.GetValue(null);
        _savedUiThreadId = (int)(UiThreadIdField.GetValue(null) ?? 0);

        var pending = GetPendingQueue();
        while (pending.TryDequeue(out _)) { }

        AwDispatcherField.SetValue(null, null);
        UiThreadIdField.SetValue(null, 0);
    }

    public void Dispose()
    {
        var pending = GetPendingQueue();
        while (pending.TryDequeue(out _)) { }
        AwDispatcherField.SetValue(null, _savedAwDispatcher);
        UiThreadIdField.SetValue(null, _savedUiThreadId);
    }

    [Fact]
    public async Task BackgroundInvokeAsync_BeforeAttach_StaysQueued_ThenRunsOnlyOnUiThread()
    {
        Dispatcher.SetUiThread();
        var uiThreadId = Environment.CurrentManagedThreadId;
        Assert.True(Dispatcher.UIThread.CheckAccess());

        var executed = 0;
        var executedOnThreadId = 0;
        var backgroundThreadId = 0;
        var backgroundCheckAccess = true;
        Exception? backgroundError = null;
        DispatcherOperation? operation = null;
        var enqueued = new ManualResetEventSlim(false);

        var background = new Thread(() =>
        {
            try
            {
                backgroundThreadId = Environment.CurrentManagedThreadId;
                backgroundCheckAccess = Dispatcher.UIThread.CheckAccess();
                operation = Dispatcher.UIThread.InvokeAsync(() =>
                {
                    executedOnThreadId = Environment.CurrentManagedThreadId;
                    Interlocked.Increment(ref executed);
                });
            }
            catch (Exception ex)
            {
                backgroundError = ex;
            }
            finally
            {
                enqueued.Set();
            }
        })
        {
            IsBackground = true,
            Name = "DispatcherStartupRootFix-Background"
        };

        background.Start();
        Assert.True(enqueued.Wait(TimeSpan.FromSeconds(5)), "Background thread did not enqueue work.");
        Assert.True(background.Join(TimeSpan.FromSeconds(5)), "Background thread did not exit.");
        Assert.Null(backgroundError);

        Assert.NotEqual(uiThreadId, backgroundThreadId);
        Assert.False(backgroundCheckAccess, "A real non-UI thread must not report CheckAccess() == true.");
        Assert.NotNull(operation);
        Assert.Equal(0, Volatile.Read(ref executed));
        Assert.False(operation!.GetTask().IsCompleted, "InvokeAsync must stay queued before Attach.");

        var dispatcher = new QueuedUiDispatcher(uiThreadId);
        Dispatcher.Attach(dispatcher);

        Assert.Equal(1, dispatcher.PendingCount);
        Assert.Equal(0, Volatile.Read(ref executed));
        Assert.False(operation.GetTask().IsCompleted);

        dispatcher.DrainOnUiThread();
        await operation.GetTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, Volatile.Read(ref executed));
        Assert.Equal(uiThreadId, executedOnThreadId);
        Assert.True(operation.GetTask().IsCompletedSuccessfully);
    }

    [Fact]
    public void BackgroundPost_BeforeAttach_PreservesOrder_AndRunsOnlyOnUiThread()
    {
        Dispatcher.SetUiThread();
        var uiThreadId = Environment.CurrentManagedThreadId;
        var order = new List<int>();
        var enqueued = new ManualResetEventSlim(false);
        Exception? backgroundError = null;

        var background = new Thread(() =>
        {
            try
            {
                Dispatcher.UIThread.Post(() => order.Add(1));
                Dispatcher.UIThread.Post(() => order.Add(2));
                Dispatcher.UIThread.Post(() => order.Add(3));
            }
            catch (Exception ex)
            {
                backgroundError = ex;
            }
            finally
            {
                enqueued.Set();
            }
        })
        {
            IsBackground = true,
            Name = "DispatcherStartupRootFix-PostOrder"
        };

        background.Start();
        Assert.True(enqueued.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(background.Join(TimeSpan.FromSeconds(5)));
        Assert.Null(backgroundError);
        Assert.Empty(order);

        var dispatcher = new QueuedUiDispatcher(uiThreadId);
        Dispatcher.Attach(dispatcher);

        Assert.Equal(3, dispatcher.PendingCount);
        Assert.Empty(order);

        dispatcher.DrainOnUiThread();
        Assert.Equal(new[] { 1, 2, 3 }, order);
    }

    [Fact]
    public async Task BackgroundInvokeAsync_AfterAttach_DoesNotInline_AndRunsOnUiThread()
    {
        Dispatcher.SetUiThread();
        var uiThreadId = Environment.CurrentManagedThreadId;
        var dispatcher = new QueuedUiDispatcher(uiThreadId);
        Dispatcher.Attach(dispatcher);

        var executed = 0;
        var executedOnThreadId = 0;
        var backgroundCheckAccess = true;
        DispatcherOperation? operation = null;
        var enqueued = new ManualResetEventSlim(false);

        var background = new Thread(() =>
        {
            backgroundCheckAccess = Dispatcher.UIThread.CheckAccess();
            operation = Dispatcher.UIThread.InvokeAsync(() =>
            {
                executedOnThreadId = Environment.CurrentManagedThreadId;
                Interlocked.Increment(ref executed);
            });
            enqueued.Set();
        })
        {
            IsBackground = true,
            Name = "DispatcherStartupRootFix-AfterAttach"
        };

        background.Start();
        Assert.True(enqueued.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(background.Join(TimeSpan.FromSeconds(5)));

        Assert.False(backgroundCheckAccess);
        Assert.Equal(0, Volatile.Read(ref executed));
        Assert.Equal(1, dispatcher.PendingCount);
        Assert.False(operation!.GetTask().IsCompleted);

        dispatcher.DrainOnUiThread();
        await operation.GetTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, Volatile.Read(ref executed));
        Assert.Equal(uiThreadId, executedOnThreadId);
    }

    [Fact]
    public void SmokePath_NoAttach_QueuesBackgroundWorkWithoutInlineExecution()
    {
        Dispatcher.SetUiThread();
        var executed = 0;
        var backgroundCheckAccess = true;
        var enqueued = new ManualResetEventSlim(false);
        Exception? backgroundError = null;

        var background = new Thread(() =>
        {
            try
            {
                backgroundCheckAccess = Dispatcher.UIThread.CheckAccess();
                Dispatcher.UIThread.Post(() => Interlocked.Increment(ref executed));
                _ = Dispatcher.UIThread.InvokeAsync(() => Interlocked.Increment(ref executed));
            }
            catch (Exception ex)
            {
                backgroundError = ex;
            }
            finally
            {
                enqueued.Set();
            }
        })
        {
            IsBackground = true,
            Name = "DispatcherStartupRootFix-Smoke"
        };

        background.Start();
        Assert.True(enqueued.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(background.Join(TimeSpan.FromSeconds(5)));
        Assert.Null(backgroundError);

        Assert.False(backgroundCheckAccess);
        Assert.Equal(0, Volatile.Read(ref executed));

        var pending = GetPendingQueue();
        var queued = new List<Action>();
        while (pending.TryDequeue(out var action))
            queued.Add(action);
        Assert.Equal(2, queued.Count);
        Assert.Equal(0, Volatile.Read(ref executed));

        foreach (var action in queued)
            action();
        Assert.Equal(2, Volatile.Read(ref executed));
    }

    private static ConcurrentQueue<Action> GetPendingQueue()
        => PendingField.GetValue(null) as ConcurrentQueue<Action>
           ?? throw new InvalidOperationException("PendingBeforeAttach queue not found.");

    private sealed class QueuedUiDispatcher : global::AwAUI.Threading.IDispatcher
    {
        private readonly object _gate = new();
        private readonly Queue<Action> _queue = new();
        private readonly int _uiThreadId;

        public QueuedUiDispatcher(int uiThreadId) => _uiThreadId = uiThreadId;

        public int PendingCount
        {
            get { lock (_gate) return _queue.Count; }
        }

        public bool CheckAccess() => Environment.CurrentManagedThreadId == _uiThreadId;

        public void Post(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            lock (_gate) _queue.Enqueue(action);
        }

        public void DrainOnUiThread()
        {
            Assert.Equal(_uiThreadId, Environment.CurrentManagedThreadId);
            while (true)
            {
                Action action;
                lock (_gate)
                {
                    if (_queue.Count == 0)
                        return;
                    action = _queue.Dequeue();
                }
                action();
            }
        }
    }
}
