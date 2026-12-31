using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
#if !WINDOWS
using MacExplorer.AwAUI.Platform.MacOS;
#endif

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Shared motion duration constants and easing helpers matching Controls/ViewMotion.cs,
/// TaskPanelMotion.cs, TabGroupStripMotion.cs, and HomeFolderTransition.cs.
/// </summary>
public static class MotionHelpers
{
    public const int FastDurationMs = 160;
    public const int StandardDurationMs = 200;
    public const int MorphDurationMs = 240;

    public const int ToolbarSlideDurationMs = 180;
    public const int TaskOpenDurationMs = 190;
    public const int TaskCloseDurationMs = 140;
    public const int TabGroupCollapseDurationMs = 200;
    public const int TabGroupExpandDurationMs = 230;
    public const int ToastInDurationMs = 180;
    public const int LaunchpadOpenDurationMs = 320;
    public const int LaunchpadCloseDurationMs = 240;

    public const string EaseOutCubicCss = "cubic-bezier(0.22, 1, 0.36, 1)";
    public const string EaseOutQuadCss = "cubic-bezier(0.25, 0.46, 0.45, 0.94)";
    public const string TaskOpenCss = "cubic-bezier(0.16, 1, 0.3, 1)";
    public const string ToolbarThumbCss = "cubic-bezier(0.2, 0.9, 0.3, 1)";

    public static bool? ForceReducedMotionForTesting { get; set; }

    public static bool PrefersReducedMotion
#if WINDOWS
        => ForceReducedMotionForTesting ?? false;
#else
        => ForceReducedMotionForTesting ?? (OperatingSystem.IsMacOS() && MacWindowChromeBridge.PrefersReducedMotion);
#endif

    public static double EaseOutQuad(double t)
    {
        var clamped = Math.Clamp(t, 0.0, 1.0);
        var inv = 1.0 - clamped;
        return 1.0 - inv * inv;
    }

    public static float EaseOutQuad(float t)
    {
        var clamped = Math.Clamp(t, 0f, 1f);
        var inv = 1f - clamped;
        return 1f - inv * inv;
    }

    public static double EaseOutQuart(double t)
    {
        var clamped = Math.Clamp(t, 0.0, 1.0);
        var inv = 1.0 - clamped;
        return 1.0 - inv * inv * inv * inv;
    }

    public static double EaseOutCubic(double t)
    {
        var clamped = Math.Clamp(t, 0.0, 1.0);
        var inv = 1.0 - clamped;
        return 1.0 - inv * inv * inv;
    }

    public static float EaseOutCubic(float t)
    {
        var clamped = Math.Clamp(t, 0f, 1f);
        var inv = 1f - clamped;
        return 1f - inv * inv * inv;
    }

    public static double EaseOutBack(double t)
    {
        const double c1 = 1.70158;
        const double c3 = c1 + 1.0;
        var clamped = Math.Clamp(t, 0.0, 1.0);
        var x = clamped - 1.0;
        return 1.0 + c3 * x * x * x + c1 * x * x;
    }

    public static float EaseOutBack(float t)
    {
        const float c1 = 1.70158f;
        const float c3 = c1 + 1f;
        var clamped = Math.Clamp(t, 0f, 1f);
        var x = clamped - 1f;
        return 1f + c3 * x * x * x + c1 * x * x;
    }

    public static double EaseInOutCubic(double t)
    {
        var clamped = Math.Clamp(t, 0.0, 1.0);
        if (clamped < 0.5)
            return 4.0 * clamped * clamped * clamped;
        var f = -2.0 * clamped + 2.0;
        return 1.0 - (f * f * f) / 2.0;
    }

    public static float EaseInOutCubic(float t)
    {
        var clamped = Math.Clamp(t, 0f, 1f);
        if (clamped < 0.5f)
            return 4f * clamped * clamped * clamped;
        var f = -2f * clamped + 2f;
        return 1f - (f * f * f) / 2f;
    }

    public static double Lerp(double from, double to, double t)
        => from + (to - from) * t;

    public static float Lerp(float from, float to, float t)
        => from + (to - from) * t;

    public static global::AwAUI.Rect LerpRect(
        global::AwAUI.Rect from,
        global::AwAUI.Rect to,
        double t)
    {
        var tf = (float)t;
        return new global::AwAUI.Rect(
            from.X + (to.X - from.X) * tf,
            from.Y + (to.Y - from.Y) * tf,
            Math.Max(0f, from.Width + (to.Width - from.Width) * tf),
            Math.Max(0f, from.Height + (to.Height - from.Height) * tf));
    }
}

/// <summary>
/// Shared math matching <c>Controls/TabGroupStripMotion.cs</c> for tab group collapse/expand slides.
/// Collapse = 200ms, expand = 230ms, scaled by <c>Math.Max(0.25, Math.Abs(to - from))</c>,
/// quadratic ease-out: <c>to + (from - to) * (1 - p)^2</c>.
/// </summary>
public static class TabGroupSlideMath
{
    public static double DurationMs(double from, double to)
    {
        var baseMs = to < from
            ? MotionHelpers.TabGroupCollapseDurationMs
            : MotionHelpers.TabGroupExpandDurationMs;
        return baseMs * Math.Max(0.25, Math.Abs(to - from));
    }

    public static double Evaluate(double from, double to, double progress)
    {
        var p = Math.Clamp(progress, 0.0, 1.0);
        var t = 1.0 - p;
        return to + (from - to) * t * t;
    }
}

/// <summary>
/// Drives per-group <see cref="TabGroupSlideMath"/> <c>Expansion</c> scalars with seamless
/// mid-flight reversal, reduced-motion bypass, and race-free cancellation on unmount.
/// </summary>
internal sealed class TabGroupSlideController : IDisposable
{
    private sealed class GroupState
    {
        public bool IsCollapsed;
        public double From;
        public double To;
        public double DurationMs;
        public long StartTimestamp;
        public double LiveExpansion;
        public bool IsAnimating;
        public int IsAnimatingFlag;
        public int Revision;
        public CancellationTokenSource? Cts;
    }

    private readonly Dictionary<string, GroupState> _states = new(StringComparer.Ordinal);
    private readonly Action _onFrame;
    private readonly Func<bool> _isMounted;
    private readonly Func<long> _nowTimestamp;
    private readonly double _ticksToMs;

    public TabGroupSlideController(
        Action onFrame,
        Func<bool> isMounted,
        Func<long>? nowTimestamp = null,
        double? ticksToMs = null)
    {
        _onFrame = onFrame;
        _isMounted = isMounted;
        _nowTimestamp = nowTimestamp ?? Stopwatch.GetTimestamp;
        _ticksToMs = ticksToMs ?? (1000.0 / Stopwatch.Frequency);
    }

    public double GetExpansion(string groupId)
    {
        if (string.IsNullOrEmpty(groupId) || !_states.TryGetValue(groupId, out var st))
            return 1.0;
        if (!st.IsAnimating)
            return st.To;
        var progress = st.DurationMs <= 0
            ? 1.0
            : Math.Clamp(ElapsedMs(st.StartTimestamp) / st.DurationMs, 0.0, 1.0);
        st.LiveExpansion = TabGroupSlideMath.Evaluate(st.From, st.To, progress);
        if (progress >= 1.0)
        {
            CancelState(st);
            st.LiveExpansion = st.To;
        }
        return st.LiveExpansion;
    }

    public bool IsAnimating(string groupId)
    {
        if (string.IsNullOrEmpty(groupId) || !_states.TryGetValue(groupId, out var st) || !st.IsAnimating)
            return false;
        if (st.DurationMs <= 0 || ElapsedMs(st.StartTimestamp) >= st.DurationMs)
        {
            CancelState(st);
            st.LiveExpansion = st.To;
            return false;
        }
        return true;
    }

    public void Sync(IReadOnlyDictionary<string, bool> currentStates)
    {
        List<string>? stale = null;
        foreach (var existingId in _states.Keys)
        {
            if (!currentStates.ContainsKey(existingId))
                (stale ??= []).Add(existingId);
        }
        if (stale != null)
        {
            foreach (var id in stale)
            {
                if (_states.Remove(id, out var removed))
                    CancelState(removed);
            }
        }

        foreach (var (gid, isCollapsed) in currentStates)
        {
            if (!_states.TryGetValue(gid, out var st))
            {
                var initial = isCollapsed ? 0.0 : 1.0;
                _states[gid] = new GroupState
                {
                    IsCollapsed = isCollapsed,
                    From = initial,
                    To = initial,
                    LiveExpansion = initial,
                    IsAnimating = false
                };
                continue;
            }

            if (st.IsCollapsed == isCollapsed)
                continue;

            var currentLive = st.IsAnimating
                ? TabGroupSlideMath.Evaluate(
                    st.From,
                    st.To,
                    st.DurationMs <= 0 ? 1.0 : Math.Clamp(ElapsedMs(st.StartTimestamp) / st.DurationMs, 0.0, 1.0))
                : st.To;

            CancelState(st);
            st.IsCollapsed = isCollapsed;
            var target = isCollapsed ? 0.0 : 1.0;

            if (MotionHelpers.PrefersReducedMotion)
            {
                st.From = target;
                st.To = target;
                st.DurationMs = 0;
                st.LiveExpansion = target;
                st.IsAnimating = false;
                continue;
            }

            st.From = currentLive;
            st.To = target;
            st.DurationMs = TabGroupSlideMath.DurationMs(currentLive, target);
            st.StartTimestamp = _nowTimestamp();
            st.LiveExpansion = currentLive;
            st.IsAnimating = true;
            Volatile.Write(ref st.IsAnimatingFlag, 1);
            var rev = ++st.Revision;

            if (_isMounted())
            {
                var cts = new CancellationTokenSource();
                st.Cts = cts;
                var task = RunLoopAsync(st, rev, cts);
                GC.KeepAlive(task);
            }
        }
    }

    public void CancelAll()
    {
        foreach (var st in _states.Values)
            CancelState(st);
    }

    public void Dispose() => CancelAll();

    private double ElapsedMs(long startTimestamp)
        => Math.Max(0.0, (_nowTimestamp() - startTimestamp) * _ticksToMs);

    private static void CancelState(GroupState state)
    {
        state.IsAnimating = false;
        Volatile.Write(ref state.IsAnimatingFlag, 0);
        var old = state.Cts;
        state.Cts = null;
        if (old != null)
        {
            try { old.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task RunLoopAsync(GroupState state, int revision, CancellationTokenSource cts)
    {
        var token = cts.Token;
        var pending = 0;
        try
        {
            while (!token.IsCancellationRequested
                && Volatile.Read(ref state.IsAnimatingFlag) != 0
                && state.Revision == revision)
            {
                await Task.Delay(8, token).ConfigureAwait(false);
                if (token.IsCancellationRequested
                    || Volatile.Read(ref state.IsAnimatingFlag) == 0
                    || state.Revision != revision)
                    return;

                if (Interlocked.CompareExchange(ref pending, 1, 0) != 0)
                    continue;

                Dispatcher.UIThread.Post(() =>
                {
                    Interlocked.Exchange(ref pending, 0);
                    if (state.Revision != revision
                        || !_isMounted()
                        || Volatile.Read(ref state.IsAnimatingFlag) == 0)
                        return;

                    var elapsed = ElapsedMs(state.StartTimestamp);
                    var progress = state.DurationMs <= 0 ? 1.0 : Math.Clamp(elapsed / state.DurationMs, 0.0, 1.0);
                    state.LiveExpansion = TabGroupSlideMath.Evaluate(state.From, state.To, progress);
                    if (progress >= 1.0)
                    {
                        state.IsAnimating = false;
                        Volatile.Write(ref state.IsAnimatingFlag, 0);
                        state.LiveExpansion = state.To;
                        if (ReferenceEquals(state.Cts, cts))
                            state.Cts = null;
                    }
                    _onFrame();
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            if (ReferenceEquals(state.Cts, cts))
                state.Cts = null;
            cts.Dispose();
        }
    }
}
