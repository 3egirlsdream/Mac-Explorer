using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.OpenGL;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using SkiaSharp;

namespace MacExplorer.Services;

internal interface IIdleMemoryCache
{
    void TrimMemory(DateTime unusedBefore);
}

internal static class MemoryCacheMaintenance
{
    private static readonly List<WeakReference<IIdleMemoryCache>> Caches = [];
    private static readonly Timer Timer = CreateTimer();
    private static int _pending;
    private static WeakReference<GRContext>? _observedGrContext;
    private static int _hasObservedGrContext;
    // 0 = none, 1 = scratch only, 2 = full
    private static int _pendingDeferredGpuPurge;
    private static TaskCompletionSource<bool>? _pendingDeferredGpuPurgeTcs;
    private static long _gpuPurgeExecutionCount;

    internal static Func<bool, Task>? GpuPurgeOverrideForTesting { get; set; }
    internal static bool LastGpuPurgeTouchedGrContext { get; private set; }
    internal static long GpuPurgeExecutionCount => Volatile.Read(ref _gpuPurgeExecutionCount);
    internal static long LastGpuCacheBytesBefore { get; private set; }
    internal static long LastGpuCacheBytesAfter { get; private set; }
    internal static long TotalGpuCacheBytesFreed { get; private set; }

    internal static void AttachGpuPurgeHook(DrawingContext context)
    {
        if (Volatile.Read(ref _hasObservedGrContext) != 0
            && Volatile.Read(ref _pendingDeferredGpuPurge) == 0)
            return;

        context.Custom(GpuObserverDrawOperation.Instance);
    }

    private static Timer CreateTimer()
    {
        // The process-wide timer must not capture the first caller's task/AsyncLocal state.
        if (ExecutionContext.IsFlowSuppressed()) return new(_ => ScheduleTrim(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        using (ExecutionContext.SuppressFlow())
            return new(_ => ScheduleTrim(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    internal static void Register(IIdleMemoryCache cache)
    {
        lock (Caches) Caches.Add(new(cache));
        GC.KeepAlive(Timer);
    }

    private static void ScheduleTrim()
    {
        lock (Caches)
        {
            if (Caches.Count == 0) return;
        }
        if (Interlocked.Exchange(ref _pending, 1) != 0) return;
        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                try { TrimNow(); }
                finally { Volatile.Write(ref _pending, 0); }
            }, DispatcherPriority.Background);
        }
        catch { Volatile.Write(ref _pending, 0); }
    }

    internal static void TrimNow(DateTime? cutoff = null, bool purgeGpuCache = false, bool purgeFullGpuCache = false)
    {
        TrimRegisteredCaches(cutoff);
        if (purgeGpuCache || purgeFullGpuCache)
            _ = PurgeGpuCachesAsync(purgeFullGpuCache, ResolveCompositor());
    }

    internal static async Task TrimNowAsync(DateTime? cutoff = null, bool purgeGpuCache = false, bool purgeFullGpuCache = false)
    {
        var compositor = purgeGpuCache || purgeFullGpuCache ? ResolveCompositor() : null;
        TrimRegisteredCaches(cutoff);
        if (purgeGpuCache || purgeFullGpuCache)
            await PurgeGpuCachesAsync(purgeFullGpuCache, compositor).ConfigureAwait(false);
    }

    internal static void TrimRegisteredCaches(DateTime? cutoff = null)
    {
        List<IIdleMemoryCache>? alive = null;
        lock (Caches)
        {
            var write = 0;
            for (var i = 0; i < Caches.Count; i++)
            {
                var reference = Caches[i];
                if (reference.TryGetTarget(out var cache))
                {
                    Caches[write++] = reference;
                    (alive ??= new List<IIdleMemoryCache>(Caches.Count)).Add(cache);
                }
            }
            if (write < Caches.Count) Caches.RemoveRange(write, Caches.Count - write);
        }
        if (alive != null && alive.Count > 0)
        {
            var effectiveCutoff = cutoff ?? DateTime.UtcNow.AddMinutes(-1);
            for (var i = 0; i < alive.Count; i++)
            {
                var cache = alive[i];
                try { cache.TrimMemory(effectiveCutoff); }
                catch (Exception ex)
                {
                    if (MemoryDiagnostics.IsEnabled)
                        MemoryDiagnostics.Record("memory.trim_failed",
                            new MemorySourceFailure(cache.GetType().Name, ex.GetType().Name));
                }
            }
        }
    }

    internal static async Task PurgeGpuCachesAsync(bool full, Compositor? compositor = null)
    {
        if (GpuPurgeOverrideForTesting is { } testOverride)
        {
            await testOverride(full).ConfigureAwait(false);
            return;
        }

        compositor ??= ResolveCompositor();
        if (compositor != null)
        {
            try
            {
                var commit = compositor.RequestCommitAsync();
                await Task.WhenAny(commit, Task.Delay(500)).ConfigureAwait(false);
            }
            catch { }
        }

        try
        {
            if (full) SKGraphics.PurgeAllCaches();
            else SKGraphics.PurgeResourceCache();
        }
        catch { }

        if (compositor == null)
            return;

        try
        {
            if (await TryPurgeObservedGrContextAsync(compositor, full).ConfigureAwait(false))
                return;

            // On macOS Metal, IOpenGlTextureSharingRenderInterfaceContextFeature is unavailable and
            // CreateCompositionVisualSnapshot renders on a software surface (GrContext == null).
            // Triggering a real window render pass runs GpuObserverDrawOperation on the actual Metal GRContext.
            if (await TryPurgeViaWindowRenderPassAsync(compositor, full).ConfigureAwait(false))
                return;

            await PurgeCompositorGpuCacheAsync(compositor, full).ConfigureAwait(false);
        }
        catch { }
    }

    internal static Compositor? ResolveCompositor()
    {
        try
        {
            if (Compositor.TryGetDefaultCompositor() is { } defaultCompositor)
                return defaultCompositor;
        }
        catch { }

        if (Dispatcher.UIThread.CheckAccess()
            && Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            foreach (var window in desktop.Windows)
            {
                if (ElementComposition.GetElementVisual(window)?.Compositor is { } windowCompositor)
                    return windowCompositor;
            }
        }
        return null;
    }

    private static async Task<bool> TryPurgeObservedGrContextAsync(Compositor compositor, bool full)
    {
        if (_observedGrContext?.TryGetTarget(out var grContext) != true || grContext == null || grContext.Handle == IntPtr.Zero)
            return false;

        try
        {
            var featureTask = compositor
                .TryGetRenderInterfaceFeature(typeof(IOpenGlTextureSharingRenderInterfaceContextFeature))
                .AsTask();
            var completed = await Task.WhenAny(featureTask, Task.Delay(1000)).ConfigureAwait(false);
            if (!ReferenceEquals(completed, featureTask))
                return false;

            if (await featureTask.ConfigureAwait(false) is not IPlatformGraphicsContext graphicsContext
                || graphicsContext.IsLost)
                return false;

            using (graphicsContext.EnsureCurrent())
            {
                if (grContext.Handle == IntPtr.Zero)
                    return false;
                PurgeGrContextCore(grContext, full);
                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    private static void PurgeGrContextCore(GRContext grContext, bool full)
    {
        LastGpuPurgeTouchedGrContext = true;
        Interlocked.Increment(ref _gpuPurgeExecutionCount);
        grContext.GetResourceCacheUsage(out _, out var beforeBytes);
        LastGpuCacheBytesBefore = beforeBytes;

        if (full)
        {
            grContext.PurgeUnlockedResources(scratchResourcesOnly: false);
            grContext.PurgeResources();
        }
        else
        {
            // Evict textures unused for >= 30s and scratch render targets while preserving
            // active glyph atlases and currently visible thumbnails (zero UI stutter).
            grContext.PurgeUnusedResources(30_000);
            grContext.PurgeUnlockedResources(scratchResourcesOnly: true);
        }

        // Flush so Skia submits pending texture/resource releases to Metal/OpenGL promptly.
        grContext.Flush();

        grContext.GetResourceCacheUsage(out _, out var afterBytes);
        LastGpuCacheBytesAfter = afterBytes;
        if (beforeBytes > afterBytes)
            TotalGpuCacheBytesFreed += beforeBytes - afterBytes;
    }

    private static async Task<bool> TryPurgeViaWindowRenderPassAsync(Compositor compositor, bool full)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = Interlocked.Exchange(ref _pendingDeferredGpuPurgeTcs, tcs);
        previous?.TrySetResult(false);
        RequestDeferredGpuPurge(full);

        try
        {
            var invalidated = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var window = FindVisibleMainWindow();
                if (window == null)
                    return false;
                window.InvalidateVisual();
                return true;
            }, DispatcherPriority.Background).GetTask().ConfigureAwait(false);

            if (!invalidated)
                return false;

            try
            {
                var commit = compositor.RequestCommitAsync();
                await Task.WhenAny(commit, Task.Delay(400)).ConfigureAwait(false);
            }
            catch { }

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(500)).ConfigureAwait(false);
            return ReferenceEquals(completed, tcs.Task) && await tcs.Task.ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
        finally
        {
            Interlocked.CompareExchange(ref _pendingDeferredGpuPurgeTcs, null, tcs);
        }
    }

    private static Avalonia.Controls.Window? FindVisibleMainWindow()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return null;

        Avalonia.Controls.Window? fallback = null;
        foreach (var window in desktop.Windows)
        {
            if (!window.IsVisible)
                continue;
            if (window is MacExplorer.Views.MainWindow)
                return window;
            fallback ??= window;
        }
        return fallback;
    }

    private static async Task PurgeCompositorGpuCacheAsync(Compositor compositor, bool full)
    {
        CompositionContainerVisual? host = null;
        CompositionCustomVisual? visual = null;
        var handler = new GpuCachePurgeVisualHandler(full);
        try
        {
            (host, visual) = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var container = FindRootedWindowVisual();
                if (container == null)
                    return ((CompositionContainerVisual?)null, (CompositionCustomVisual?)null);

                var custom = container.Compositor.CreateCustomVisual(handler);
                custom.Size = new Vector(1, 1);
                // Keep Opacity = 1 so the compositor does not cull OnRender; the handler draws nothing.
                custom.Opacity = 1;
                container.Children.Add(custom);
                return (container, custom);
            }, DispatcherPriority.Background).GetTask().ConfigureAwait(false);

            if (host == null || visual == null)
            {
                RequestDeferredGpuPurge(full);
                return;
            }

            var snapshotTask = host.Compositor.CreateCompositionVisualSnapshot(visual, 1);
            var completed = await Task.WhenAny(snapshotTask, Task.Delay(1500)).ConfigureAwait(false);
            if (ReferenceEquals(completed, snapshotTask))
            {
                using var snapshot = await snapshotTask.ConfigureAwait(false);
            }
            if (!handler.TouchedGrContext)
                RequestDeferredGpuPurge(full);
        }
        catch
        {
            RequestDeferredGpuPurge(full);
        }
        finally
        {
            if (host != null && visual != null)
            {
                var h = host;
                var v = visual;
                try
                {
                    await Dispatcher.UIThread.InvokeAsync(() => h.Children.Remove(v), DispatcherPriority.Background)
                        .GetTask().ConfigureAwait(false);
                }
                catch { }
            }
        }
    }

    private static void RequestDeferredGpuPurge(bool full)
    {
        var desired = full ? 2 : 1;
        while (true)
        {
            var current = Volatile.Read(ref _pendingDeferredGpuPurge);
            if (current >= desired) return;
            if (Interlocked.CompareExchange(ref _pendingDeferredGpuPurge, desired, current) == current)
                return;
        }
    }

    private static CompositionContainerVisual? FindRootedWindowVisual()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return null;

        foreach (var window in desktop.Windows)
        {
            if (window.IsVisible && ElementComposition.GetElementVisual(window) is CompositionContainerVisual container)
                return container;
        }
        return null;
    }

    private sealed class GpuObserverDrawOperation : ICustomDrawOperation
    {
        internal static readonly GpuObserverDrawOperation Instance = new();
        public Rect Bounds => default;
        public void Dispose() { }
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public bool HitTest(Point p) => false;

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } leaseFeature)
                return;

            using var lease = leaseFeature.Lease();
            if (lease.GrContext is not { } grContext)
                return;

            if (_observedGrContext?.TryGetTarget(out var existing) != true || !ReferenceEquals(existing, grContext))
                _observedGrContext = new WeakReference<GRContext>(grContext);
            Volatile.Write(ref _hasObservedGrContext, 1);

            var pendingPurge = Interlocked.Exchange(ref _pendingDeferredGpuPurge, 0);
            if (pendingPurge != 0)
            {
                PurgeGrContextCore(grContext, full: pendingPurge == 2);
                Interlocked.Exchange(ref _pendingDeferredGpuPurgeTcs, null)?.TrySetResult(true);
            }
        }
    }

    private sealed class GpuCachePurgeVisualHandler(bool full) : CompositionCustomVisualHandler
    {
        internal bool TouchedGrContext { get; private set; }

        public override void OnRender(ImmediateDrawingContext drawingContext)
        {
            if (drawingContext.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } leaseFeature)
                return;

            using var lease = leaseFeature.Lease();
            if (lease.GrContext is not { } grContext)
                return;

            TouchedGrContext = true;
            if (_observedGrContext?.TryGetTarget(out var existing) != true || !ReferenceEquals(existing, grContext))
                _observedGrContext = new WeakReference<GRContext>(grContext);
            Volatile.Write(ref _hasObservedGrContext, 1);
            PurgeGrContextCore(grContext, full);
        }
    }
}
