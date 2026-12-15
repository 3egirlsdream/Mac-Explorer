using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Rendering;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;

namespace LiquidGlassAvaloniaUI
{
    internal static class LiquidGlassBackdropProvider
    {
        // Target capture rate while visuals are being rendered. (Avoids constant polling when idle.)
        private static readonly long s_minCaptureIntervalTicks = TimeSpan.FromMilliseconds(33).Ticks;

        private sealed class BackdropState
        {
            public bool CaptureQueued;
            public bool CaptureForeground;
            public LiquidGlassBackdropSnapshot? Snapshot;
            public ulong SnapshotHash;
            public PixelSize SnapshotPixelSize;
            public PixelPoint SnapshotOriginInPixels;
            public double SnapshotScaling;
            public long LastCaptureTicksUtc;
            public bool HasLastClipRect;
            public Rect LastClipRect;
            public bool RequireFullPixelCheck;
            public bool HasSubscriberOnlyDirtyRect;
            public Rect SubscriberOnlyDirtyRect;
            public long SubscriberOnlyDirtyTicksUtc;
            public int ExcludedSceneSuppressionCount;
            public long ExcludedScrollSuppressUntilTicksUtc;
            public int TrailingScrollRecaptureScheduled;
            public List<WeakReference<Control>> Subscribers { get; } = new();
            public ConditionalWeakTable<Control, CapturedLayout> CapturedLayouts { get; } = new();

            public RenderTargetBitmap? ScratchBitmap;

            public object? Renderer;
            public EventHandler<SceneInvalidatedEventArgs>? SceneInvalidatedHandler;
            public TopLevel? SubscribedTopLevel;
            public EventHandler<AvaloniaPropertyChangedEventArgs>? TopLevelPropertyChangedHandler;
            public EventHandler? WindowClosedHandler;
        }

        private sealed class CapturedLayout
        {
            public Rect Bounds;
            public ThemeVariant? Theme;
        }

        private static readonly ConditionalWeakTable<TopLevel, BackdropState> s_states = new();
        private static readonly ConditionalWeakTable<TopLevel, BackdropState> s_foregroundStates = new();
        private static ConditionalWeakTable<TopLevel, BackdropState> GetStates(bool foreground) =>
            foreground ? s_foregroundStates : s_states;
        private static bool CapturesForeground(Control control) => control is LiquidGlassSurface { CaptureForeground: true };

        private static int s_captureDepth;
        private static int s_scrollHandlerRegistered;
        private static readonly long s_excludedScrollSuppressWindowTicks = TimeSpan.FromMilliseconds(250).Ticks;
        private const string RendererType = "Avalonia.Rendering.Composition.CompositingRenderer, Avalonia.Base";

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Renderer")]
        [return: UnsafeAccessorType(RendererType)]
        private static extern object GetRenderer(TopLevel topLevel);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "add_SceneInvalidated")]
        private static extern void SubscribeSceneInvalidated(
            [UnsafeAccessorType(RendererType)] object renderer, EventHandler<SceneInvalidatedEventArgs> handler);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "remove_SceneInvalidated")]
        private static extern void UnsubscribeSceneInvalidated(
            [UnsafeAccessorType(RendererType)] object renderer, EventHandler<SceneInvalidatedEventArgs> handler);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_DirtyRect")]
        private static extern Rect GetDirtyRect(SceneInvalidatedEventArgs args);

        public static bool IsCapturing
        {
            get => s_captureDepth > 0;
        }

        // Native popups are separate visual roots. Sample their owning window using screen
        // coordinates, so submenus keep native placement and can extend beyond the window.
        internal static TopLevel? ResolveBackdropRoot(TopLevel? root)
        {
            while (root is PopupRoot popup) root = popup.ParentTopLevel;
            return root;
        }

        internal static TopLevel? GetBackdropRoot(Control control)
        {
            return ResolveBackdropRoot(TopLevel.GetTopLevel(control));
        }

        public static void DetachSubscriber(Control control, TopLevel? backdropRoot = null)
        {
            TopLevel? topLevel = ResolveBackdropRoot(backdropRoot) ?? GetBackdropRoot(control);
            if (topLevel is null)
                return;

            if (!GetStates(CapturesForeground(control)).TryGetValue(topLevel, out BackdropState? state))
                return;

            for (int i = state.Subscribers.Count - 1; i >= 0; i--)
            {
                if (!state.Subscribers[i].TryGetTarget(out Control? existing)
                    || ReferenceEquals(existing, control)
                    || !existing.IsAttachedToVisualTree())
                {
                    state.Subscribers.RemoveAt(i);
                }
            }

            state.CapturedLayouts.Remove(control);

            if (state.Subscribers.Count == 0 && !IsCapturing)
                ReleaseBackdropResources(state, detachRenderer: true);
        }

        private static bool IsTopLevelHiddenOrMinimized(TopLevel topLevel)
        {
            return !topLevel.IsVisible
                   || (topLevel is Window window && window.WindowState == WindowState.Minimized);
        }

        private static void ReleaseBackdropResources(BackdropState state, bool detachRenderer)
        {
            if (detachRenderer)
                DetachRendererSubscription(state);

            DisposeAllSnapshots(state);
            state.ScratchBitmap?.Dispose();
            state.ScratchBitmap = null;
        }

        private static readonly long s_idleScratchReleaseTicks = TimeSpan.FromSeconds(5).Ticks;

        public static void TrimIdleResources()
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(TrimIdleResources, DispatcherPriority.Background);
                return;
            }

            if (IsCapturing)
                return;

            long nowTicks = DateTime.UtcNow.Ticks;
            TrimTable(s_states, nowTicks);
            TrimTable(s_foregroundStates, nowTicks);
        }

        private static void TrimTable(ConditionalWeakTable<TopLevel, BackdropState> table, long nowTicks)
        {
            foreach (KeyValuePair<TopLevel, BackdropState> entry in table)
            {
                BackdropState state = entry.Value;
                if (state.ScratchBitmap is not null
                    && !state.CaptureQueued
                    && nowTicks - state.LastCaptureTicksUtc >= s_idleScratchReleaseTicks)
                {
                    state.ScratchBitmap.Dispose();
                    state.ScratchBitmap = null;
                }
            }
        }

        internal static bool HasAllocatedBackdrop(TopLevel topLevel, bool foreground = false)
        {
            if (!GetStates(foreground).TryGetValue(topLevel, out BackdropState? state))
                return false;

            return state.ScratchBitmap is not null
                   || System.Threading.Volatile.Read(ref state.Snapshot) is not null;
        }

        internal static Matrix? GetBackdropTransform(Control control, TopLevel root)
        {
            var ownRoot = TopLevel.GetTopLevel(control);
            if (ownRoot is null) return null;
            var transform = control.TransformToVisual(ownRoot);
            if (ReferenceEquals(ownRoot, root) || transform is null) return transform;
            var origin = root.PointToClient(ownRoot.PointToScreen(default));
            var scale = ownRoot.RenderScaling / root.RenderScaling;
            return transform.Value * Matrix.CreateScale(scale, scale)
                * Matrix.CreateTranslation(origin.X, origin.Y);
        }

        public static LiquidGlassBackdropSnapshot? TryGetSnapshot(Control control)
        {
            TopLevel? topLevel = GetBackdropRoot(control);
            if (topLevel is null)
                return null;

            return GetStates(CapturesForeground(control)).TryGetValue(topLevel, out BackdropState? state)
                ? System.Threading.Volatile.Read(ref state.Snapshot)
                : null;
        }

        public static void EnsureSnapshot(Control control)
        {
            TopLevel? topLevel = GetBackdropRoot(control);
            if (topLevel is null)
                return;

            BackdropState state = GetStates(CapturesForeground(control)).GetOrCreateValue(topLevel);
            state.CaptureForeground = CapturesForeground(control);
            TrackSubscriber(state, control);
            CleanupSubscribers(state);
            EnsureRendererSubscription(topLevel, state);

            double scaling = topLevel.RenderScaling;

            bool layoutChanged = TryCalculateControlVisualBounds(control, topLevel, out Rect bounds)
                && (!state.CapturedLayouts.TryGetValue(control, out CapturedLayout? layout)
                    || layout.Bounds != bounds
                    || layout.Theme != control.ActualThemeVariant);
            bool shouldCapture =
                state.Snapshot is null
                || !state.SnapshotScaling.Equals(scaling)
                || layoutChanged;

            if (shouldCapture)
            {
                // A resized lens must never sample the previous layout for one frame.
                // Ordinary background updates still use the throttled frame capture below.
                if (Dispatcher.UIThread.CheckAccess())
                    Capture(topLevel, state, deferInvalidation: true);
                else
                    QueueCapture(topLevel, state);
            }
        }

        public static void NotifySubscriberOnlyInvalidation(Control control)
        {
            TopLevel? topLevel = GetBackdropRoot(control);
            if (topLevel is null)
                return;

            if (!GetStates(CapturesForeground(control)).TryGetValue(topLevel, out BackdropState? state))
                return;

            if (!TryCalculateControlVisualBounds(control, topLevel, out Rect bounds))
                return;

            bounds = bounds.Inflate(4.0);
            long nowTicks = DateTime.UtcNow.Ticks;
            if (state.HasSubscriberOnlyDirtyRect && nowTicks - state.SubscriberOnlyDirtyTicksUtc < TimeSpan.FromMilliseconds(100).Ticks)
                state.SubscriberOnlyDirtyRect = state.SubscriberOnlyDirtyRect.Union(bounds);
            else
                state.SubscriberOnlyDirtyRect = bounds;

            state.HasSubscriberOnlyDirtyRect = true;
            state.SubscriberOnlyDirtyTicksUtc = nowTicks;
        }

        public static IDisposable? BeginExcludedSceneSuppression(Visual? source)
        {
            if (source is null || !IsWithinExcludedSubtree(source))
                return null;

            TopLevel? topLevel = source is Control control ? GetBackdropRoot(control) : TopLevel.GetTopLevel(source);
            if (topLevel is null)
                return null;

            BackdropState state = s_states.GetOrCreateValue(topLevel);
            System.Threading.Interlocked.Increment(ref state.ExcludedSceneSuppressionCount);
            return new ExcludedSceneSuppressionToken(state);
        }

        private static bool IsWithinExcludedSubtree(Visual visual)
        {
            for (Visual? current = visual; current is not null; current = current.GetVisualParent())
            {
                if (LiquidGlassBackdrop.GetIsExcludedFromCapture(current))
                    return true;
            }
            return false;
        }

        private sealed class ExcludedSceneSuppressionToken : IDisposable
        {
            private readonly BackdropState _state;
            private int _disposed;

            public ExcludedSceneSuppressionToken(BackdropState state) => _state = state;

            public void Dispose()
            {
                if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 0)
                    System.Threading.Interlocked.Decrement(ref _state.ExcludedSceneSuppressionCount);
            }
        }

        private static void CleanupSubscribers(BackdropState state)
        {
            for (int i = state.Subscribers.Count - 1; i >= 0; i--)
            {
                if (!state.Subscribers[i].TryGetTarget(out var subscriber) || !subscriber.IsAttachedToVisualTree())
                    state.Subscribers.RemoveAt(i);
            }
        }

        private static void QueueCapture(TopLevel topLevel, BackdropState state)
        {
            LiquidGlassDiagnostics.RecordCaptureQueueRequest();

            if (state.CaptureQueued)
            {
                LiquidGlassDiagnostics.RecordCaptureQueueCoalesced();
                return;
            }

            state.CaptureQueued = true;

            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(() => ScheduleCaptureOnNextFrame(topLevel, state), DispatcherPriority.Background);
                return;
            }

            ScheduleCaptureOnNextFrame(topLevel, state);
        }

        private static void ScheduleCaptureOnNextFrame(TopLevel topLevel, BackdropState state)
        {
            topLevel.RequestAnimationFrame(_ =>
            {
                state.CaptureQueued = false;
                Capture(topLevel, state);
            });
        }

        private static void Capture(TopLevel topLevel, BackdropState state, bool deferInvalidation = false)
        {
            if (IsCapturing)
            {
                LiquidGlassDiagnostics.RecordCaptureSkippedReentrant();
                return;
            }

            LiquidGlassDiagnostics.RecordCaptureStarted();

            CleanupSubscribers(state);
            if (state.Subscribers.Count == 0)
            {
                LiquidGlassDiagnostics.RecordCaptureSkippedNoSubscribers();
                ReleaseBackdropResources(state, detachRenderer: true);
                return;
            }

            if (IsTopLevelHiddenOrMinimized(topLevel))
            {
                ReleaseBackdropResources(state, detachRenderer: false);
                return;
            }

            double scaling = topLevel.RenderScaling;
            BackdropClip clip = CalculateBackdropClip(topLevel, state, scaling);
            if (clip.DipRect.Width <= 0 || clip.DipRect.Height <= 0)
            {
                LiquidGlassDiagnostics.RecordCaptureSkippedEmptyClip();
                return;
            }

            PixelSize pixelSize = clip.PixelRect.Size;
            state.LastClipRect = clip.DipRect;
            state.HasLastClipRect = true;

            s_captureDepth++;
            try
            {
                Vector dpi = new(96 * scaling, 96 * scaling);
                if (state.ScratchBitmap is null || state.ScratchBitmap.PixelSize != pixelSize || !state.SnapshotScaling.Equals(scaling))
                {
                    state.ScratchBitmap?.Dispose();
                    state.ScratchBitmap = new RenderTargetBitmap(pixelSize, dpi);
                    LiquidGlassDiagnostics.RecordScratchBitmapRecreated();
                }

                long nowTicks = DateTime.UtcNow.Ticks;
                HashSet<Visual> excludedRoots = GetExcludedRoots(topLevel, state);
                RenderVisualWithClip(state.ScratchBitmap, topLevel, clip.DipRect, excludedRoots, state.CaptureForeground);

                PixelPoint originInPixels = clip.PixelRect.Position;

                LiquidGlassBackdropSnapshot? currentSnapshot = System.Threading.Volatile.Read(ref state.Snapshot);
                bool isSameConfig =
                    currentSnapshot is not null
                    && state.SnapshotScaling.Equals(scaling)
                    && state.SnapshotPixelSize == pixelSize
                    && state.SnapshotOriginInPixels == originInPixels;

                bool requireFullPixelCheck = state.RequireFullPixelCheck;
                state.RequireFullPixelCheck = false;

                (SKImage? snapshotImage, ulong hash) = CreateSkImageWithHash(state.ScratchBitmap, isSameConfig && !requireFullPixelCheck,
                    state.SnapshotHash, isSameConfig ? currentSnapshot?.Image : null);

                if (snapshotImage is null)
                {
                    state.LastCaptureTicksUtc = nowTicks;
                    RecordCapturedLayouts(topLevel, state);
                    LiquidGlassDiagnostics.RecordCaptureSkippedByHash();
                    return;
                }

                LiquidGlassBackdropSnapshot snapshot = new(snapshotImage, originInPixels, pixelSize, scaling);
                state.SnapshotHash = hash;
                state.SnapshotPixelSize = pixelSize;
                state.SnapshotOriginInPixels = originInPixels;
                state.SnapshotScaling = scaling;
                state.LastCaptureTicksUtc = nowTicks;

                // Publish the new snapshot before disposing the old one. Disposing first can leave a short
                // window where the render thread observes a disposed snapshot and falls back to a white fill.
                System.Threading.Volatile.Write(ref state.Snapshot, snapshot);
                currentSnapshot?.RequestDispose();
                RecordCapturedLayouts(topLevel, state);
                LiquidGlassDiagnostics.RecordCapturePublished();
            }
            finally
            {
                s_captureDepth--;
            }

            // EnsureSnapshot may run inside Render; Avalonia forbids invalidating visuals there.
            if (deferInvalidation)
                Dispatcher.UIThread.Post(() => InvalidateSubscribers(state), DispatcherPriority.Render);
            else
                InvalidateSubscribers(state);
        }

        private static void RecordCapturedLayouts(TopLevel topLevel, BackdropState state)
        {
            foreach (WeakReference<Control> subscriber in state.Subscribers)
            {
                if (!subscriber.TryGetTarget(out Control? control)) continue;
                if (TryCalculateControlVisualBounds(control, topLevel, out Rect bounds))
                {
                    CapturedLayout layout = state.CapturedLayouts.GetOrCreateValue(control);
                    layout.Bounds = bounds;
                    layout.Theme = control.ActualThemeVariant;
                }
                else
                    state.CapturedLayouts.Remove(control);
            }
        }

        private static void EnsureScrollHandlerRegistered()
        {
            if (System.Threading.Interlocked.Exchange(ref s_scrollHandlerRegistered, 1) != 0)
                return;

            ScrollViewer.ScrollChangedEvent.AddClassHandler<ScrollViewer>(OnScrollViewerScrollChanged);
        }

        private static void OnScrollViewerScrollChanged(ScrollViewer scrollViewer, ScrollChangedEventArgs e)
        {
            if (e.OffsetDelta == default || !IsWithinExcludedSubtree(scrollViewer))
                return;

            TopLevel? topLevel = GetBackdropRoot(scrollViewer);
            if (topLevel is null || !s_states.TryGetValue(topLevel, out BackdropState? state))
                return;

            if (System.Threading.Volatile.Read(ref state.Snapshot) is null)
                return;

            long until = DateTime.UtcNow.Ticks + s_excludedScrollSuppressWindowTicks;
            System.Threading.Volatile.Write(ref state.ExcludedScrollSuppressUntilTicksUtc, until);
        }

        private static bool IsExcludedSceneSuppressed(BackdropState state, TopLevel? topLevel = null)
        {
            if (state.CaptureForeground || System.Threading.Volatile.Read(ref state.Snapshot) is null)
                return false;

            if (System.Threading.Volatile.Read(ref state.ExcludedSceneSuppressionCount) > 0)
                return true;

            long until = System.Threading.Volatile.Read(ref state.ExcludedScrollSuppressUntilTicksUtc);
            if (until != 0 && DateTime.UtcNow.Ticks < until)
            {
                if (topLevel is not null)
                    ScheduleTrailingScrollRecapture(topLevel, state);
                return true;
            }
            return false;
        }

        private static void ScheduleTrailingScrollRecapture(TopLevel topLevel, BackdropState state)
        {
            if (System.Threading.Interlocked.Exchange(ref state.TrailingScrollRecaptureScheduled, 1) != 0)
                return;

            void ScheduleOnUi()
            {
                long until = System.Threading.Volatile.Read(ref state.ExcludedScrollSuppressUntilTicksUtc);
                long remainingTicks = Math.Max(TimeSpan.FromMilliseconds(30).Ticks, until - DateTime.UtcNow.Ticks + TimeSpan.FromMilliseconds(20).Ticks);
                DispatcherTimer.RunOnce(() =>
                {
                    System.Threading.Volatile.Write(ref state.TrailingScrollRecaptureScheduled, 0);
                    if (!topLevel.IsVisible)
                        return;
                    if (!GetStates(state.CaptureForeground).TryGetValue(topLevel, out BackdropState? current) || !ReferenceEquals(current, state))
                        return;
                    if (IsCapturing)
                    {
                        ScheduleTrailingScrollRecapture(topLevel, state);
                        return;
                    }
                    if (IsExcludedSceneSuppressed(state, topLevel))
                        return;
                    CleanupSubscribers(state);
                    if (state.Subscribers.Count == 0)
                        return;
                    state.RequireFullPixelCheck = true;
                    QueueCapture(topLevel, state);
                }, TimeSpan.FromTicks(remainingTicks), DispatcherPriority.Background);
            }

            if (Dispatcher.UIThread.CheckAccess())
                ScheduleOnUi();
            else
                Dispatcher.UIThread.Post(ScheduleOnUi, DispatcherPriority.Background);
        }

        private static void EnsureRendererSubscription(TopLevel topLevel, BackdropState state)
        {
            EnsureScrollHandlerRegistered();
            if (state.SceneInvalidatedHandler is not null)
                return;

            var renderer = GetRenderer(topLevel);
            EventHandler<SceneInvalidatedEventArgs> handler = (_, args) =>
            {
                LiquidGlassDiagnostics.RecordRendererInvalidation();

                if (IsCapturing)
                    return;

                if (!topLevel.IsVisible)
                    return;

                if (IsExcludedSceneSuppressed(state, topLevel))
                    return;

                var dirtyRect = GetDirtyRect(args);
                LiquidGlassDiagnostics.RecordDirtyRectAvailable();

                Dispatcher.UIThread.Post(() =>
                {
                    if (IsCapturing)
                        return;

                    if (!topLevel.IsVisible)
                        return;

                    if (IsExcludedSceneSuppressed(state, topLevel))
                        return;

                    if (!GetStates(state.CaptureForeground).TryGetValue(topLevel, out BackdropState? current) || !ReferenceEquals(current, state))
                        return;

                    CleanupSubscribers(state);
                    if (state.Subscribers.Count == 0)
                    {
                        ReleaseBackdropResources(state, detachRenderer: true);
                        return;
                    }

                    // If the required clip (inflated by blur/refraction) grows beyond the last capture,
                    // don't wait for the cadence timer — otherwise interactive slider drags can render
                    // with an undersized snapshot and appear to "shift" as the blur kernel clamps.
                    double scaling = topLevel.RenderScaling;
                    BackdropClip desiredClip = CalculateBackdropClip(topLevel, state, scaling);
                    bool needsClipGrowthCapture =
                        desiredClip.DipRect.Width > 0
                        && desiredClip.DipRect.Height > 0
                        && (!state.HasLastClipRect || !RectContains(state.LastClipRect, desiredClip.DipRect));

                    long nowTicks = DateTime.UtcNow.Ticks;
                    if (!needsClipGrowthCapture && nowTicks - state.LastCaptureTicksUtc < s_minCaptureIntervalTicks)
                    {
                        LiquidGlassDiagnostics.RecordCaptureSkippedByCadence();
                        return;
                    }

                    bool requireFullPixelCheck = false;
                    if (!needsClipGrowthCapture && state.HasLastClipRect)
                    {
                        if (!dirtyRect.Intersects(state.LastClipRect))
                        {
                            LiquidGlassDiagnostics.RecordCaptureSkippedByDirtyRect();
                            return;
                        }

                        if (IsKnownSubscriberOnlyDirtyRect(state, dirtyRect, nowTicks))
                        {
                            LiquidGlassDiagnostics.RecordCaptureSkippedByDirtyRect();
                            return;
                        }

                        requireFullPixelCheck = true;
                    }

                    if (requireFullPixelCheck)
                        state.RequireFullPixelCheck = true;

                    QueueCapture(topLevel, state);
                }, DispatcherPriority.Background);
            };

            state.Renderer = renderer;
            state.SceneInvalidatedHandler = handler;
            SubscribeSceneInvalidated(renderer, handler);

            state.SubscribedTopLevel = topLevel;
            EventHandler<AvaloniaPropertyChangedEventArgs> propertyHandler = (_, args) =>
            {
                if (IsCapturing)
                    return;

                if ((args.Property == Visual.IsVisibleProperty && !topLevel.IsVisible)
                    || (topLevel is Window w && args.Property == Window.WindowStateProperty && w.WindowState == WindowState.Minimized))
                {
                    ReleaseBackdropResources(state, detachRenderer: false);
                }
            };
            state.TopLevelPropertyChangedHandler = propertyHandler;
            topLevel.PropertyChanged += propertyHandler;

            if (topLevel is Window topWindow)
            {
                EventHandler closedHandler = (_, _) =>
                {
                    state.Subscribers.Clear();
                    if (!IsCapturing)
                        ReleaseBackdropResources(state, detachRenderer: true);
                };
                state.WindowClosedHandler = closedHandler;
                topWindow.Closed += closedHandler;
            }
        }

        private static void DetachRendererSubscription(BackdropState state)
        {
            if (state.Renderer is { } renderer && state.SceneInvalidatedHandler is { } handler)
                UnsubscribeSceneInvalidated(renderer, handler);

            if (state.SubscribedTopLevel is { } subscribedTopLevel)
            {
                if (state.TopLevelPropertyChangedHandler is { } propertyHandler)
                    subscribedTopLevel.PropertyChanged -= propertyHandler;

                if (subscribedTopLevel is Window topWindow && state.WindowClosedHandler is { } closedHandler)
                    topWindow.Closed -= closedHandler;
            }

            state.Renderer = null;
            state.SceneInvalidatedHandler = null;
            state.SubscribedTopLevel = null;
            state.TopLevelPropertyChangedHandler = null;
            state.WindowClosedHandler = null;
        }

        private static bool RectContains(Rect outer, Rect inner)
        {
            return inner.X >= outer.X
                   && inner.Y >= outer.Y
                   && inner.Right <= outer.Right
                   && inner.Bottom <= outer.Bottom;
        }

        private static bool IsKnownSubscriberOnlyDirtyRect(BackdropState state, Rect dirtyRect, long nowTicks)
        {
            if (!state.HasSubscriberOnlyDirtyRect)
                return false;

            if (nowTicks - state.SubscriberOnlyDirtyTicksUtc > TimeSpan.FromMilliseconds(100).Ticks)
            {
                state.HasSubscriberOnlyDirtyRect = false;
                state.SubscriberOnlyDirtyRect = default;
                state.SubscriberOnlyDirtyTicksUtc = 0;
                return false;
            }

            if (!RectContains(state.SubscriberOnlyDirtyRect, dirtyRect))
                return false;

            state.HasSubscriberOnlyDirtyRect = false;
            state.SubscriberOnlyDirtyRect = default;
            state.SubscriberOnlyDirtyTicksUtc = 0;
            return true;
        }

        private static BackdropClip CalculateBackdropClip(TopLevel topLevel, BackdropState state, double scaling)
        {
            Rect? union = null;
            TopLevel root = topLevel;
            Rect clientRect = new(topLevel.ClientSize);

            for (int i = state.Subscribers.Count - 1; i >= 0; i--)
            {
                if (!state.Subscribers[i].TryGetTarget(out Control? control))
                {
                    state.Subscribers.RemoveAt(i);
                    continue;
                }

                if (!TryCalculateControlBackdropBounds(control, root, out Rect globalBounds))
                    continue;

                union = union is null ? globalBounds : union.Value.Union(globalBounds);
            }

            if (union is null)
                return default;

            Rect clip = union.Value.Intersect(clientRect);
            if (clip.Width <= 0 || clip.Height <= 0)
                return default;

            // Snap to pixel grid to keep shader sampling stable and avoid shimmering on fractional DPI.
            int pixelLeft = (int)Math.Floor(clip.X * scaling);
            int pixelTop = (int)Math.Floor(clip.Y * scaling);
            int pixelRight = (int)Math.Ceiling(clip.Right * scaling);
            int pixelBottom = (int)Math.Ceiling(clip.Bottom * scaling);
            PixelRect pixelRect = new(new PixelPoint(pixelLeft, pixelTop), new PixelPoint(pixelRight, pixelBottom));

            Rect dipRect = new(
                pixelRect.X / scaling,
                pixelRect.Y / scaling,
                pixelRect.Width / scaling,
                pixelRect.Height / scaling);

            return new BackdropClip(dipRect, pixelRect);
        }

        private static bool TryCalculateControlBackdropBounds(Control control, TopLevel root, out Rect bounds)
        {
            bounds = default;

            if (!TryCalculateControlVisualBounds(control, root, out Rect globalBounds))
                return false;

            // Inflate by an approximate sampling margin (blur + refraction). We scale the inflation
            // by the visual's render transform to keep it conservative for interactive transforms.
            double localInflate = GetBackdropInflate(control);
            TransformedBounds? transformed = control.GetTransformedBounds();
            if (transformed is null)
                return false;

            double scaleX = Math.Sqrt(transformed.Value.Transform.M11 * transformed.Value.Transform.M11 + transformed.Value.Transform.M21 * transformed.Value.Transform.M21);
            double scaleY = Math.Sqrt(transformed.Value.Transform.M12 * transformed.Value.Transform.M12 + transformed.Value.Transform.M22 * transformed.Value.Transform.M22);
            double inflateX = localInflate * Math.Max(1.0, scaleX);
            double inflateY = localInflate * Math.Max(1.0, scaleY);

            bounds = globalBounds.Inflate(new Thickness(inflateX, inflateY));
            return true;
        }

        private static bool TryCalculateControlVisualBounds(Control control, TopLevel root, out Rect bounds)
        {
            bounds = default;

            if (!control.IsEffectivelyVisible || control.Bounds.Width <= 0 || control.Bounds.Height <= 0)
                return false;

            if (!ReferenceEquals(GetBackdropRoot(control), root))
                return false;

            var transform = GetBackdropTransform(control, root);
            if (transform is null)
                return false;

            bounds = new Rect(control.Bounds.Size).TransformToAABB(transform.Value);
            return true;
        }

        private readonly struct BackdropClip
        {
            public BackdropClip(Rect dipRect, PixelRect pixelRect)
            {
                DipRect = dipRect;
                PixelRect = pixelRect;
            }

            public Rect DipRect { get; }

            public PixelRect PixelRect { get; }
        }

        private static double GetBackdropInflate(Control control)
        {
            // Conservative but small default: enough for 2 DIP blur + 24 DIP refraction.
            const double minInflate = 32.0;

            switch (control)
            {
                case LiquidGlassSurface surface:
                    // Blur is applied as a Gaussian (sigma ~= BlurRadius), so sampling reaches ~3*sigma.
                    double zoomValue = surface.BackdropZoom;
                    if (zoomValue <= 0.0005 || double.IsNaN(zoomValue) || double.IsInfinity(zoomValue))
                        zoomValue = 1.0;

                    double zoom = Clamp(zoomValue, 0.1, 10.0);

                    // BackdropTransform can shift sampling outside the visible bounds (offset / zoom),
                    // and zoom < 1 expands the sampled region further beyond the control bounds.
                    Vector offset = surface.BackdropOffset;
                    double offsetMargin = Math.Max(Math.Abs(offset.X), Math.Abs(offset.Y)) / zoom;

                    double zoomOutMargin = 0.0;
                    if (zoom < 1.0)
                    {
                        double halfMaxSize = Math.Max(surface.Bounds.Width, surface.Bounds.Height) * 0.5;
                        zoomOutMargin = (1.0 / zoom - 1.0) * halfMaxSize;
                    }

                    // Chromatic aberration can sample up to ~2x refractionAmount in the worst case,
                    // so capture a wider border to avoid clamping artifacts.
                    double refractionMargin = Math.Abs(surface.RefractionAmount) * (surface.ChromaticAberration ? 2.0 : 1.0);

                    return Math.Max(
                        minInflate,
                        refractionMargin + surface.BlurRadius * 3.0 + 6.0 + offsetMargin + zoomOutMargin);
                default:
                    return minInflate;
            }
        }

        private static double Clamp(double value, double min, double max)
        {
            if (value < min)
                return min;
            if (value > max)
                return max;
            return value;
        }

        private static HashSet<Visual> GetExcludedRoots(TopLevel topLevel, BackdropState state)
        {
            HashSet<Visual> excluded = new();

            for (int i = state.Subscribers.Count - 1; i >= 0; i--)
            {
                if (!state.Subscribers[i].TryGetTarget(out Control? control))
                    continue;

                if (!control.IsEffectivelyVisible)
                    continue;

                if (!ReferenceEquals(TopLevel.GetTopLevel(control), topLevel))
                    continue;

                excluded.Add(control);
            }

            return excluded;
        }

        private static void RenderVisualWithClip(RenderTargetBitmap target, Visual visual, Rect clipRect, ISet<Visual>? excludedRoots, bool captureForeground)
        {
            using DrawingContext ctx = target.CreateDrawingContext();
            LiquidGlassVisualRenderer.Render(ctx, visual, clipRect, excludedRoots, captureForeground);
        }

        private static void TrackSubscriber(BackdropState state, Control control)
        {
            for (int i = state.Subscribers.Count - 1; i >= 0; i--)
            {
                if (!state.Subscribers[i].TryGetTarget(out Control? existing))
                {
                    state.Subscribers.RemoveAt(i);
                    continue;
                }

                if (ReferenceEquals(existing, control))
                    return;
            }

            state.Subscribers.Add(new WeakReference<Control>(control));
        }

        private static void DisposeAllSnapshots(BackdropState state)
        {
            System.Threading.Volatile.Read(ref state.Snapshot)?.RequestDispose();

            state.SnapshotHash = 0;
            state.SnapshotPixelSize = default;
            state.SnapshotOriginInPixels = default;
            state.SnapshotScaling = 0;
            System.Threading.Volatile.Write(ref state.Snapshot, null);
            state.HasLastClipRect = false;
            state.LastClipRect = default;
            state.RequireFullPixelCheck = false;
            state.HasSubscriberOnlyDirtyRect = false;
            state.SubscriberOnlyDirtyRect = default;
            state.SubscriberOnlyDirtyTicksUtc = 0;
        }

        private static void InvalidateSubscribers(BackdropState state)
        {
            for (int i = state.Subscribers.Count - 1; i >= 0; i--)
            {
                if (!state.Subscribers[i].TryGetTarget(out Control? control))
                {
                    state.Subscribers.RemoveAt(i);
                    continue;
                }

                control.InvalidateVisual();
                LiquidGlassDiagnostics.RecordSubscriberInvalidation();
            }
        }

        private static (SKImage? image, ulong hash) CreateSkImageWithHash(Bitmap bitmap, bool isSameConfig, ulong previousHash, SKImage? previousImage)
        {
            PixelFormat format = bitmap.Format ?? throw new NotSupportedException("Bitmap pixel format is not readable.");
            AlphaFormat alpha = bitmap.AlphaFormat ?? throw new NotSupportedException("Bitmap alpha format is not readable.");

            SKColorType colorType = format == PixelFormat.Bgra8888 ? SKColorType.Bgra8888 :
                format == PixelFormat.Rgba8888 ? SKColorType.Rgba8888 :
                throw new NotSupportedException($"Unsupported pixel format: {format}");

            SKAlphaType alphaType = alpha == AlphaFormat.Premul ? SKAlphaType.Premul :
                alpha == AlphaFormat.Unpremul ? SKAlphaType.Unpremul :
                SKAlphaType.Unpremul;

            SKImageInfo info = new(bitmap.PixelSize.Width, bitmap.PixelSize.Height, colorType, alphaType);

            if (isSameConfig)
            {
                // The fingerprint intentionally samples an 8x8 grid. For unchanged static scenes this avoids
                // copying the full rendered backdrop just to discover that the current snapshot is still valid.
                ulong sampledHash = ComputeBackdropHash(bitmap, info.BytesPerPixel, info.Width, info.Height);
                if (sampledHash == previousHash)
                    return (null, sampledHash);

                return (CreateSkImageFromBitmap(bitmap, info), sampledHash);
            }

            return CreateSkImageWithHashFromFullCopy(bitmap, info, previousImage, previousHash);
        }

        private static (SKImage? image, ulong hash) CreateSkImageWithHashFromFullCopy(Bitmap bitmap, SKImageInfo info, SKImage? previousImage, ulong previousHash)
        {
            if (info.Width <= 0 || info.Height <= 0)
                return (null, previousHash);

            int rowBytes = info.Width * info.BytesPerPixel;
            int length = rowBytes * info.Height;
            // Allocate native Skia pixel storage so large captures do not pin multi-MiB LOH arrays in ArrayPool.
            using SKBitmap skBitmap = new(info);
            IntPtr pixelsPtr = skBitmap.GetPixels();
            if (pixelsPtr == IntPtr.Zero)
                return (null, previousHash);

            bitmap.CopyPixels(new PixelRect(bitmap.PixelSize), pixelsPtr, length, skBitmap.RowBytes);
            LiquidGlassDiagnostics.RecordFullBitmapCopy(length);

            // CompositingRenderer reports the whole window as dirty, even for excluded
            // file-list scrolling. Compare every pixel before replacing the snapshot:
            // an 8x8 fingerprint alone can miss small text or background changes.
            ReadOnlySpan<byte> pixelSpan = skBitmap.GetPixelSpan();
            if (previousImage is not null && MatchesSnapshotPixelsSpan(pixelSpan, skBitmap.RowBytes, previousImage))
                return (null, previousHash);

            ulong hash = ComputeBackdropHash(pixelSpan, skBitmap.RowBytes, info.Width, info.Height);
            skBitmap.SetImmutable();
            return (SKImage.FromBitmap(skBitmap), hash);
        }

        private static bool MatchesSnapshotPixels(byte[] bytes, int length, int rowBytes, SKImage image)
            => MatchesSnapshotPixelsSpan(bytes.AsSpan(0, length), rowBytes, image);

        private static bool MatchesSnapshotPixelsSpan(ReadOnlySpan<byte> bytes, int rowBytes, SKImage image)
        {
            using SKPixmap? pixels = image.PeekPixels();
            return pixels is not null && pixels.RowBytes == rowBytes
                && bytes.SequenceEqual(pixels.GetPixelSpan());
        }

        private static SKImage? CreateSkImageFromBitmap(Bitmap bitmap, SKImageInfo info)
        {
            if (info.Width <= 0 || info.Height <= 0)
                return null;

            int rowBytes = info.Width * info.BytesPerPixel;
            int length = rowBytes * info.Height;
            using SKBitmap skBitmap = new(info);
            IntPtr pixelsPtr = skBitmap.GetPixels();
            if (pixelsPtr == IntPtr.Zero)
                return null;

            bitmap.CopyPixels(new PixelRect(bitmap.PixelSize), pixelsPtr, length, skBitmap.RowBytes);
            LiquidGlassDiagnostics.RecordFullBitmapCopy(length);
            skBitmap.SetImmutable();
            return SKImage.FromBitmap(skBitmap);
        }

        private static ulong ComputeBackdropHash(Bitmap bitmap, int bytesPerPixel, int width, int height)
        {
            const ulong fnvOffset = 14695981039346656037UL;
            const ulong fnvPrime = 1099511628211UL;

            ulong hash = fnvOffset;
            const int samplesX = 8;
            const int samplesY = 8;
            int maxX = Math.Max(1, width) - 1;
            int maxY = Math.Max(1, height) - 1;
            int rowBytes = width * bytesPerPixel;

            byte[]? row = ArrayPool<byte>.Shared.Rent(rowBytes);
            try
            {
                unsafe
                {
                    fixed (byte* ptr = row)
                    {
                        for (int sy = 0; sy < samplesY; sy++)
                        {
                            int y = samplesY == 1 ? 0 : (int)((long)sy * maxY / (samplesY - 1));
                            bitmap.CopyPixels(new PixelRect(0, y, width, 1), (IntPtr)ptr, rowBytes, rowBytes);
                            LiquidGlassDiagnostics.RecordSampledHash(rowBytes);

                            for (int sx = 0; sx < samplesX; sx++)
                            {
                                int x = samplesX == 1 ? 0 : (int)((long)sx * maxX / (samplesX - 1));
                                int offset = x * bytesPerPixel;

                                for (int i = 0; i < bytesPerPixel; i++)
                                    hash = (hash ^ row[offset + i]) * fnvPrime;
                            }
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(row);
            }

            hash = (hash ^ (ulong)width) * fnvPrime;
            hash = (hash ^ (ulong)height) * fnvPrime;
            return hash;
        }

        private static ulong ComputeBackdropHash(ReadOnlySpan<byte> bytes, int rowBytes, int width, int height)
        {
            // Fast, stable “good enough” fingerprint (8x8 samples) to avoid redundant invalidations.
            const ulong fnvOffset = 14695981039346656037UL;
            const ulong fnvPrime = 1099511628211UL;

            ulong hash = fnvOffset;
            const int samplesX = 8;
            const int samplesY = 8;
            int maxX = Math.Max(1, width) - 1;
            int maxY = Math.Max(1, height) - 1;

            for (int sy = 0; sy < samplesY; sy++)
            {
                int y = samplesY == 1 ? 0 : (int)((long)sy * maxY / (samplesY - 1));
                int row = y * rowBytes;

                for (int sx = 0; sx < samplesX; sx++)
                {
                    int x = samplesX == 1 ? 0 : (int)((long)sx * maxX / (samplesX - 1));
                    int offset = row + x * 4;

                    for (int i = 0; i < 4; i++)
                    {
                        hash = (hash ^ bytes[offset + i]) * fnvPrime;
                    }
                }
            }

            hash = (hash ^ (ulong)width) * fnvPrime;
            hash = (hash ^ (ulong)height) * fnvPrime;
            return hash;
        }
    }
}
