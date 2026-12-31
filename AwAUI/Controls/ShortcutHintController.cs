using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Avalonia.Threading;
using global::AwAUI.UI;
using MacExplorer.AwAUI.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using AvaloniaKeyModifiers = Avalonia.Input.KeyModifiers;
using AwKeyEvent = global::AwAUI.UI.KeyEvent;
using AwPhysicalKey = global::AwAUI.Platform.PhysicalKey;

namespace MacExplorer.AwAUI.Controls;

internal sealed class ShortcutHoldState
{
    internal const long HoldDelayMs = 700;

    private readonly AvaloniaKeyModifiers _primary;
    private bool _commandDown;
    private bool _suppressed;
    private long _pressedAt;

    public bool IsWaiting { get; private set; }
    public bool ShouldShow { get; private set; }

    public ShortcutHoldState(AvaloniaKeyModifiers? primaryModifier = null)
    {
        _primary = primaryModifier ?? Platforms.Abstractions.PlatformShortcuts.PrimaryModifier;
    }

    public void ModifiersChanged(AvaloniaKeyModifiers modifiers, long now)
    {
        var down = modifiers.HasFlag(_primary);
        if (!down)
        {
            Reset();
            return;
        }

        if (!_commandDown)
        {
            _commandDown = true;
            _suppressed = modifiers != _primary;
            IsWaiting = !_suppressed;
            _pressedAt = now;
        }
        else if (modifiers != _primary)
        {
            Interrupt();
        }
    }

    public void Advance(long now)
    {
        if (IsWaiting && !_suppressed && now - _pressedAt >= HoldDelayMs)
        {
            IsWaiting = false;
            ShouldShow = true;
        }
    }

    public void Interrupt()
    {
        _suppressed = _commandDown;
        IsWaiting = false;
        ShouldShow = false;
    }

    public void Reset()
    {
        _commandDown = _suppressed = IsWaiting = ShouldShow = false;
    }
}

internal sealed class ShortcutHintController : IDisposable
{
    internal const ShortcutScope DefaultScope = ShortcutScope.All & ~ShortcutScope.Editor;
    internal const double ShowAnimationDurationMs = 160d;
    internal const double HideAnimationDurationMs = 120d;
    internal const double InitialOffsetY = 6d;
    private const int FrameIntervalMs = 16;

    private readonly IShortcutService _shortcuts;
    private readonly Action _invalidate;
    private readonly ILocalizationService? _language;
    private readonly ShortcutHoldState _hold;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Func<long> _now;
    private readonly int _uiThreadId;
    private readonly Timer? _timer;
    private bool _timerRunning;
    private int _tickPosted;

    private ShortcutScope _activeScope = DefaultScope;
    private double _viewportWidth = 1280d;
    private double _viewportHeight = 800d;
    private bool _isWindowActive = true;

    private bool _visible;
    private bool _showing;
    private long _animationStart;
    private double _startOpacity;
    private double _startY;
    private double _opacity;
    private double _offsetY;
    private bool _disposed;

    private int _dataVersion;
    private int _cachedVersion = -1;
    private ShortcutScope _cachedScope;
    private IReadOnlyList<ShortcutHintGroup>? _cachedGroups;

    internal bool IsVisible => _visible;
    internal bool IsShowing => _showing;
    internal bool IsWaiting => _hold.IsWaiting;
    internal double Opacity => _opacity;
    internal double OffsetY => _offsetY;
    internal int ColumnCount => ShortcutHintView.ComputeColumns(ShortcutHintView.ComputeCardWidth(ResolveViewportSize().Width));

    public ShortcutScope ActiveScope
    {
        get => _activeScope;
        set => SetActiveScope(value);
    }

    public Func<ShortcutScope>? ActiveScopeProvider { get; set; }

    public Func<ShortcutDefinition, bool>? DefinitionFilter { get; set; }

    public Func<(double Width, double Height)>? ViewportSizeProvider { get; set; }

    public ShortcutHintController(IShortcutService shortcuts, Action invalidate)
        : this(shortcuts, invalidate, scopeProvider: null, viewportSizeProvider: null, clock: null, enableTimer: true, primaryModifier: null)
    {
    }

    internal ShortcutHintController(
        IShortcutService shortcuts,
        Action invalidate,
        Func<ShortcutScope>? scopeProvider,
        Func<(double Width, double Height)>? viewportSizeProvider = null,
        Func<long>? clock = null,
        bool enableTimer = true,
        AvaloniaKeyModifiers? primaryModifier = null)
    {
        _shortcuts = shortcuts ?? throw new ArgumentNullException(nameof(shortcuts));
        _invalidate = invalidate ?? throw new ArgumentNullException(nameof(invalidate));
        ActiveScopeProvider = scopeProvider;
        ViewportSizeProvider = viewportSizeProvider;
        _now = clock ?? (() => _clock.ElapsedMilliseconds);
        _hold = new ShortcutHoldState(primaryModifier);
        _uiThreadId = Environment.CurrentManagedThreadId;

        if (enableTimer)
            _timer = new Timer(OnTimerCallback, null, Timeout.Infinite, Timeout.Infinite);

        _shortcuts.Changed += OnSettingsChanged;
        _shortcuts.RecordingChanged += OnRecordingChanged;
        _language = LocalizationService.Current;
        if (_language != null)
            _language.LanguageChanged += OnSettingsChanged;
    }

    public static ShortcutScope ResolvePageScope(
        string? activePage,
        bool isDeliveryOpen = false,
        bool isModalOpen = false,
        bool isTextInputFocused = false)
    {
        if (isModalOpen)
            return ShortcutScope.Dialog;
        if (isDeliveryOpen)
            return ShortcutScope.Delivery;
        if (string.Equals(activePage, "Editor", StringComparison.OrdinalIgnoreCase))
            return ShortcutScope.Editor | ShortcutScope.Text;
        if (string.Equals(activePage, "Git", StringComparison.OrdinalIgnoreCase))
            return ShortcutScope.Git;
        if (isTextInputFocused)
            return ShortcutScope.Text;
        return ShortcutScope.Browser;
    }

    public void SetActiveScope(ShortcutScope scope)
    {
        if (_activeScope == scope)
            return;
        _activeScope = scope;
        _cachedGroups = null;
        if (_visible && !_disposed)
            _invalidate();
    }

    public void SetViewportSize(double width, double height)
    {
        var changed = Math.Abs(_viewportWidth - width) >= 0.5 || Math.Abs(_viewportHeight - height) >= 0.5;
        _viewportWidth = width;
        _viewportHeight = height;
        if (changed && _visible && !_disposed)
            _invalidate();
    }

    public void SetWindowActive(bool isActive)
    {
        if (_isWindowActive == isActive)
            return;
        _isWindowActive = isActive;
        if (!isActive)
            Reset();
    }

    public void HandlePointerDown()
    {
        if (_disposed)
            return;
        _hold.Interrupt();
        UpdateAnimation();
        SyncTimerState();
    }

    public void HandleKeyDown(AwKeyEvent e)
    {
        if (_disposed || e == null)
            return;

        if (!_isWindowActive || _shortcuts.IsRecording || !_shortcuts.HintsEnabled)
        {
            Reset();
            return;
        }

        if (e.IsComposing)
        {
            _hold.Interrupt();
            UpdateAnimation();
            SyncTimerState();
            return;
        }

        var modifiers = ShortcutDispatcher.MapModifiers(e.Modifiers);
        if (TryGetModifierKey(e.Key, e.PhysicalKey, out var keyModifier))
        {
            _hold.ModifiersChanged(modifiers | keyModifier, _now());
        }
        else
        {
            _hold.Interrupt();
        }

        UpdateAnimation();
        SyncTimerState();
    }

    public void HandleKeyUp(AwKeyEvent e)
    {
        if (_disposed || e == null)
            return;

        if (!_isWindowActive || _shortcuts.IsRecording || !_shortcuts.HintsEnabled)
        {
            Reset();
            return;
        }

        if (!TryGetModifierKey(e.Key, e.PhysicalKey, out var keyModifier))
            return;

        var modifiers = ShortcutDispatcher.MapModifiers(e.Modifiers) & ~keyModifier;
        _hold.ModifiersChanged(modifiers, _now());
        UpdateAnimation();
        SyncTimerState();
    }

    public void Reset()
    {
        var wasVisible = _visible;
        _hold.Reset();
        StopTimer();
        RemoveView();
        if (wasVisible && !_disposed)
            _invalidate();
    }

    public Node? Build()
    {
        if (_disposed || !_visible)
            return null;

        var groups = GetCurrentGroups();
        if (groups.Count == 0)
            return null;

        var (width, height) = ResolveViewportSize();
        return ShortcutHintView.Build(groups, width, height, _opacity, _offsetY, _showing);
    }

    internal void AdvanceAnimation()
    {
        if (_disposed)
            return;

        _hold.Advance(_now());
        var changed = UpdateAnimation(notify: false);

        if (!_visible)
        {
            if (!_hold.IsWaiting)
                StopTimer();
            return;
        }

        var duration = _showing ? ShowAnimationDurationMs : HideAnimationDurationMs;
        var progress = Math.Clamp((_now() - _animationStart) / duration, 0d, 1d);
        var eased = 1d - Math.Pow(1d - progress, 3d);
        var nextOpacity = _startOpacity + ((_showing ? 1d : 0d) - _startOpacity) * eased;
        var nextOffsetY = _showing ? _startY * (1d - eased) : _startY;

        if (Math.Abs(nextOpacity - _opacity) > 0.0005 || Math.Abs(nextOffsetY - _offsetY) > 0.005)
        {
            _opacity = nextOpacity;
            _offsetY = nextOffsetY;
            changed = true;
        }

        if (progress >= 1d)
        {
            if (!_showing)
            {
                RemoveView();
                changed = true;
            }
            if (!_hold.IsWaiting)
                StopTimer();
        }

        if (changed)
            _invalidate();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _hold.Reset();
        StopTimer();
        RemoveView();

        _timer?.Dispose();
        _shortcuts.Changed -= OnSettingsChanged;
        _shortcuts.RecordingChanged -= OnRecordingChanged;
        if (_language != null)
            _language.LanguageChanged -= OnSettingsChanged;
    }

    private bool UpdateAnimation(bool notify = true)
    {
        var showing = _hold.ShouldShow;
        var changed = false;

        if (showing && !_visible)
        {
            var groups = GetCurrentGroups();
            if (groups.Count == 0)
                return false;

            _visible = true;
            _opacity = 0d;
            _offsetY = InitialOffsetY;
            changed = true;
        }

        if (!_visible || showing == _showing)
            return changed;

        _showing = showing;
        _startOpacity = _opacity;
        _startY = _offsetY;
        _animationStart = _now();
        StartTimer();
        if (notify)
            _invalidate();
        return true;
    }

    private void RemoveView()
    {
        _visible = false;
        _showing = false;
        _opacity = 0d;
        _offsetY = 0d;
    }

    private IReadOnlyList<ShortcutHintGroup> GetCurrentGroups()
    {
        var scope = ResolveActiveScope();
        if (_cachedGroups != null && _cachedVersion == _dataVersion && _cachedScope == scope && DefinitionFilter == null)
            return _cachedGroups;

        var groups = ShortcutHintView.CollectGroups(_shortcuts, scope, DefinitionFilter);
        if (DefinitionFilter == null)
        {
            _cachedGroups = groups;
            _cachedVersion = _dataVersion;
            _cachedScope = scope;
        }
        return groups;
    }

    private ShortcutScope ResolveActiveScope()
        => ActiveScopeProvider != null ? ActiveScopeProvider() : _activeScope;

    private (double Width, double Height) ResolveViewportSize()
    {
        if (ViewportSizeProvider != null)
        {
            var size = ViewportSizeProvider();
            if (size.Width > 0 && size.Height > 0)
                return size;
        }
        return (_viewportWidth, _viewportHeight);
    }

    private void OnSettingsChanged()
    {
        if (_disposed)
            return;

        if (Environment.CurrentManagedThreadId == _uiThreadId || Dispatcher.UIThread.CheckAccess())
            ApplySettingsChanged();
        else
            Dispatcher.UIThread.Post(ApplySettingsChanged);
    }

    private void ApplySettingsChanged()
    {
        if (_disposed)
            return;

        _dataVersion++;
        _cachedGroups = null;

        if (!_shortcuts.HintsEnabled)
            Reset();
        else if (_visible)
            _invalidate();
    }

    private void OnRecordingChanged()
    {
        if (_disposed)
            return;

        if (Environment.CurrentManagedThreadId == _uiThreadId || Dispatcher.UIThread.CheckAccess())
        {
            if (_shortcuts.IsRecording)
                Reset();
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && _shortcuts.IsRecording)
                    Reset();
            });
        }
    }

    private void SyncTimerState()
    {
        if (_hold.IsWaiting || _visible)
            StartTimer();
        else
            StopTimer();
    }

    private void StartTimer()
    {
        if (_disposed || _timer == null || _timerRunning)
            return;
        _timerRunning = true;
        try
        {
            _timer.Change(FrameIntervalMs, FrameIntervalMs);
        }
        catch (ObjectDisposedException)
        {
            _timerRunning = false;
        }
    }

    private void StopTimer()
    {
        _timerRunning = false;
        if (_timer == null)
            return;
        try
        {
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnTimerCallback(object? state)
    {
        if (_disposed || !_timerRunning)
            return;
        if (Interlocked.CompareExchange(ref _tickPosted, 1, 0) != 0)
            return;

        Dispatcher.UIThread.Post(OnUiTimerTick);
    }

    private void OnUiTimerTick()
    {
        Volatile.Write(ref _tickPosted, 0);
        if (_disposed || !_timerRunning)
            return;
        AdvanceAnimation();
    }

    internal static bool TryGetModifierKey(string? key, AwPhysicalKey physicalKey, out AvaloniaKeyModifiers modifier)
    {
        if (!string.IsNullOrEmpty(key))
        {
            switch (key.Trim())
            {
                case "Meta":
                case "MetaLeft":
                case "MetaRight":
                case "Super":
                case "SuperLeft":
                case "SuperRight":
                case "Command":
                case "OS":
                case "OSLeft":
                case "OSRight":
                    modifier = AvaloniaKeyModifiers.Meta;
                    return true;
                case "Control":
                case "ControlLeft":
                case "ControlRight":
                case "Ctrl":
                    modifier = AvaloniaKeyModifiers.Control;
                    return true;
                case "Shift":
                case "ShiftLeft":
                case "ShiftRight":
                    modifier = AvaloniaKeyModifiers.Shift;
                    return true;
                case "Alt":
                case "AltLeft":
                case "AltRight":
                case "Option":
                case "AltGraph":
                    modifier = AvaloniaKeyModifiers.Alt;
                    return true;
            }
        }

        if (physicalKey != default)
        {
            switch (physicalKey.ToString())
            {
                case "MetaLeft":
                case "MetaRight":
                case "SuperLeft":
                case "SuperRight":
                case "OSLeft":
                case "OSRight":
                    modifier = AvaloniaKeyModifiers.Meta;
                    return true;
                case "ControlLeft":
                case "ControlRight":
                    modifier = AvaloniaKeyModifiers.Control;
                    return true;
                case "ShiftLeft":
                case "ShiftRight":
                    modifier = AvaloniaKeyModifiers.Shift;
                    return true;
                case "AltLeft":
                case "AltRight":
                    modifier = AvaloniaKeyModifiers.Alt;
                    return true;
            }
        }

        modifier = AvaloniaKeyModifiers.None;
        return false;
    }
}
