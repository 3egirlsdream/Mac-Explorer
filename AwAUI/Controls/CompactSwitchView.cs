using System;
using System.Globalization;
using System.Text;
using AwAUI;
using AwAUI.UI;
using AwPointerButtons = global::AwAUI.Platform.PointerButtons;
using AwRole = global::AwAUI.UI.Role;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// 1:1 AwAUI implementation of Avalonia's CompactToggleSwitchTheme / CompactToggleSwitchTemplate
/// (Assets/ComponentStyles.axaml 485-549): 36x20 track, 16x16 knob, hover/pressed/focus/disabled
/// visual states, native Space keyboard toggle, ARIA switch semantics, and pointer drag with
/// midpoint commit, drag-back cancellation, and post-release click deduplication.
/// </summary>
public sealed class CompactSwitchView : global::AwAUI.UI.Component
{
    public const float TrackWidth = 36f;
    public const float TrackHeight = 20f;
    public const float KnobSize = 16f;
    public const float MaxKnobOffset = 16f;
    public const float MidpointOffset = MaxKnobOffset * 0.5f;
    public const float DragThresholdPx = 3f;
    private const long ClickSuppressWindowMs = 250L;

    private readonly Ref<Element> _trackRef = new();
    private bool _isHovered;
    private bool _isPressed;
    private bool _isDragging;
    private bool _isFocused;
    private long _activePointerId = -1L;
    private float _pressStartLocalX;
    private float _pressStartLocalY;
    private float _dragStartKnobOffset;
    private float _dragKnobOffset;
    private bool _suppressNextClick;
    private long _suppressClickUntilTick;

    public bool IsChecked { get; set; }
    public bool IsEnabled { get; set; } = true;
    public string? AriaLabel { get; set; }
    public string? Tooltip { get; set; }
    public Action<bool>? OnToggle { get; set; }

    internal bool IsHovered => _isHovered;
    internal bool IsPressed => _isPressed;
    internal bool IsDragging => _isDragging;
    internal bool IsFocused => _isFocused;
    internal float CurrentKnobOffset => _isDragging ? _dragKnobOffset : (IsChecked ? MaxKnobOffset : 0f);

    protected override bool CanAdoptProps(global::AwAUI.UI.Component next)
        => next is CompactSwitchView;

    protected override bool PropsEqual(global::AwAUI.UI.Component next)
    {
        if (next is not CompactSwitchView o) return false;
        return IsChecked == o.IsChecked
            && IsEnabled == o.IsEnabled
            && string.Equals(AriaLabel, o.AriaLabel, StringComparison.Ordinal)
            && string.Equals(Tooltip, o.Tooltip, StringComparison.Ordinal)
            && ReferenceEquals(OnToggle, o.OnToggle);
    }

    protected override void AdoptProps(global::AwAUI.UI.Component next)
    {
        if (next is not CompactSwitchView o) return;

        var visualChanged = IsChecked != o.IsChecked
            || IsEnabled != o.IsEnabled
            || !string.Equals(AriaLabel, o.AriaLabel, StringComparison.Ordinal)
            || !string.Equals(Tooltip, o.Tooltip, StringComparison.Ordinal);

        OnToggle = o.OnToggle;
        AriaLabel = o.AriaLabel;
        Tooltip = o.Tooltip;
        IsEnabled = o.IsEnabled;

        if (!_isDragging)
            IsChecked = o.IsChecked;

        if (!IsEnabled && (_isPressed || _isDragging || _isHovered || _isFocused))
        {
            ReleaseActiveCapture(_trackRef.Current);
            _isPressed = false;
            _isDragging = false;
            _isHovered = false;
            _isFocused = false;
            _activePointerId = -1L;
            _suppressNextClick = false;
            visualChanged = true;
        }

        if (visualChanged && IsMounted)
            Invalidate();
    }

    protected override void OnUnmount()
    {
        ReleaseActiveCapture(_trackRef.Current);
        _isPressed = false;
        _isDragging = false;
        _isHovered = false;
        _isFocused = false;
        _activePointerId = -1L;
        _suppressNextClick = false;
        base.OnUnmount();
    }

    protected override Node Build()
    {
        var track = new Div
        {
            Key = "compact-toggle-track",
            Ref = _trackRef,
            Class = BuildTrackClasses(),
            Role = AwRole.Switch,
            OnPointerEnter = _ => HandlePointerEnter(),
            OnPointerLeave = _ => HandlePointerLeave(),
            OnPointerDown = HandlePointerDown,
            OnPointerMove = HandlePointerMove,
            OnPointerUp = HandlePointerUp,
            OnPointerCancel = HandlePointerCancel,
            OnClick = HandleClick,
            OnKeyDown = HandleKeyDown,
            OnFocus = _ => HandleFocus(),
            OnBlur = _ => HandleBlur()
        };

        if (IsEnabled)
            track.TabIndex = 0;

        track.Attributes["role"] = "switch";
        track.Attributes["aria-checked"] = IsChecked ? "true" : "false";
        track.Attributes["aria-disabled"] = IsEnabled ? "false" : "true";
        if (!string.IsNullOrWhiteSpace(AriaLabel))
            track.Attributes["aria-label"] = AriaLabel;
        if (!string.IsNullOrWhiteSpace(Tooltip))
            track.Attributes["title"] = Tooltip;

        var knob = new Div { Class = "toggle-knob" };
        if (_isDragging && IsEnabled)
        {
            knob.Style = string.Create(
                CultureInfo.InvariantCulture,
                $"transform:translateX({_dragKnobOffset:0.##}px);transition:none;");
        }
        track.Children.Add(knob);
        return track;
    }

    internal Div BuildTrackForTest() => (Div)Build();

    private string BuildTrackClasses()
    {
        var sb = new StringBuilder("toggle-switch");
        if (IsChecked) sb.Append(" on");
        if (!IsEnabled)
        {
            sb.Append(" disabled");
            return sb.ToString();
        }
        if (_isHovered) sb.Append(" hovered");
        if (_isPressed) sb.Append(" pressed");
        if (_isDragging) sb.Append(" dragging");
        if (_isFocused) sb.Append(" focused");
        return sb.ToString();
    }

    private void HandlePointerEnter()
    {
        if (!IsEnabled || _isHovered) return;
        _isHovered = true;
        InvalidateIfMounted();
    }

    private void HandlePointerLeave()
    {
        if (!_isHovered) return;
        _isHovered = false;
        InvalidateIfMounted();
    }

    private void HandleFocus()
    {
        if (!IsEnabled || _isFocused) return;
        _isFocused = true;
        InvalidateIfMounted();
    }

    private void HandleBlur()
    {
        if (!_isFocused) return;
        _isFocused = false;
        InvalidateIfMounted();
    }

    private void HandlePointerDown(PointerEvent e)
    {
        if (!IsEnabled || e.Button != AwPointerButtons.Left) return;

        var local = ToLocal(e);
        _suppressNextClick = false;
        _isPressed = true;
        _isDragging = false;
        _activePointerId = e.PointerId;
        _pressStartLocalX = local.X;
        _pressStartLocalY = local.Y;
        _dragStartKnobOffset = IsChecked ? MaxKnobOffset : 0f;
        _dragKnobOffset = _dragStartKnobOffset;

        if (IsMounted && e.CurrentTarget != null)
            e.CurrentTarget.SetPointerCapture(e.PointerId);

        InvalidateIfMounted();
    }

    private void HandlePointerMove(PointerEvent e)
    {
        if (!IsEnabled || !_isPressed || e.PointerId != _activePointerId) return;

        var local = ToLocal(e);
        var dx = local.X - _pressStartLocalX;

        if (!_isDragging)
        {
            if (MathF.Abs(dx) < DragThresholdPx)
                return;
            _isDragging = true;
            _dragKnobOffset = Math.Clamp(_dragStartKnobOffset + dx, 0f, MaxKnobOffset);
            InvalidateIfMounted();
            return;
        }

        var nextOffset = Math.Clamp(_dragStartKnobOffset + dx, 0f, MaxKnobOffset);
        if (MathF.Abs(nextOffset - _dragKnobOffset) > 0.05f)
        {
            _dragKnobOffset = nextOffset;
            InvalidateIfMounted();
        }
    }

    private void HandlePointerUp(PointerEvent e)
    {
        if (!_isPressed || e.PointerId != _activePointerId) return;

        var wasDragging = _isDragging;
        var finalOffset = _dragKnobOffset;
        var local = ToLocal(e);

        ReleaseActiveCapture(e.CurrentTarget ?? _trackRef.Current);
        _isPressed = false;
        _isDragging = false;
        _activePointerId = -1L;

        // Suppress the trailing synthetic Click emitted by the UI framework after PointerUp.
        _suppressNextClick = true;
        _suppressClickUntilTick = Environment.TickCount64 + ClickSuppressWindowMs;

        if (!IsEnabled)
        {
            InvalidateIfMounted();
            return;
        }

        if (wasDragging)
        {
            var nextChecked = IsChecked
                ? finalOffset > MidpointOffset
                : finalOffset >= MidpointOffset;
            if (nextChecked != IsChecked)
                CommitChecked(nextChecked);
            else
                InvalidateIfMounted();
            return;
        }

        if (IsInsideHitBounds(e, local))
            CommitChecked(!IsChecked);
        else
            InvalidateIfMounted();
    }

    private void HandlePointerCancel(PointerEvent e)
    {
        if (!_isPressed || e.PointerId != _activePointerId) return;

        ReleaseActiveCapture(e.CurrentTarget ?? _trackRef.Current);
        _isPressed = false;
        _isDragging = false;
        _activePointerId = -1L;
        _suppressNextClick = false;
        InvalidateIfMounted();
    }

    private void HandleClick(PointerEvent _)
    {
        if (_suppressNextClick)
        {
            _suppressNextClick = false;
            if (Environment.TickCount64 <= _suppressClickUntilTick)
                return;
        }

        if (!IsEnabled) return;
        CommitChecked(!IsChecked);
    }

    private void HandleKeyDown(KeyEvent ke)
    {
        if (!IsEnabled || ke.HasPrimaryModifier) return;
        if (!IsSpaceKey(ke)) return;

        ke.PreventDefault();
        ke.StopPropagation();
        _suppressNextClick = false;

        if (_isPressed || _isDragging)
        {
            ReleaseActiveCapture(_trackRef.Current);
            _isPressed = false;
            _isDragging = false;
            _activePointerId = -1L;
        }

        CommitChecked(!IsChecked);
    }

    private void CommitChecked(bool nextChecked)
    {
        IsChecked = nextChecked;
        InvalidateIfMounted();
        OnToggle?.Invoke(nextChecked);
    }

    private void ReleaseActiveCapture(Element? target)
    {
        if (IsMounted && target != null && _activePointerId >= 0 && target.HasPointerCapture(_activePointerId))
            target.ReleasePointerCapture(_activePointerId);
    }

    private void InvalidateIfMounted()
    {
        if (IsMounted) Invalidate();
    }

    private static bool IsSpaceKey(KeyEvent ke)
        => ke.Key is " " or "Space" or "Spacebar";

    private static Point ToLocal(PointerEvent e)
    {
        if (e.CurrentTarget != null)
        {
            var r = e.CurrentTarget.GetBoundingClientRect();
            if (r.Width > 0f || r.Height > 0f || r.X != 0f || r.Y != 0f)
                return new Point(e.Position.X - r.X, e.Position.Y - r.Y);
        }
        return e.Position;
    }

    private bool IsInsideHitBounds(PointerEvent e, Point local)
    {
        if (e.CurrentTarget != null)
        {
            var r = e.CurrentTarget.GetBoundingClientRect();
            if (r.Width > 0.5f && r.Height > 0.5f)
                return local.X >= 0f && local.X <= r.Width && local.Y >= 0f && local.Y <= r.Height;
        }
        return MathF.Abs(local.Y - _pressStartLocalY) <= TrackHeight;
    }
}
