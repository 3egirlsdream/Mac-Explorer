using System;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace MacExplorer.Controls;

/// <summary>
/// Manages dynamic tooltips on custom-drawn single-control surfaces (such as
/// <see cref="FastFileList"/>, <see cref="FastColumnList"/>, and <see cref="MindMapCanvas"/>).
/// Avalonia's <see cref="ToolTipService"/> only repositions pointer-placed tooltips when the
/// hovered <see cref="Control"/> instance changes; updating <see cref="ToolTip.TipProperty"/>
/// on the same control updates its text in place without moving the popup.
/// This controller tracks logical sub-targets inside the control and closes/reopens the
/// tooltip whenever the hovered logical target changes so the popup follows the pointer.
/// </summary>
internal sealed class DynamicToolTipController
{
    private object? _targetKey;
    private long _lastClosedTick;
    private DispatcherTimer? _showTimer;

    public void Update(Control owner, object? targetKey, string? tip, bool allowImmediateReopen = true)
    {
        if (string.IsNullOrEmpty(tip))
        {
            Clear(owner, recordCloseTime: ToolTip.GetIsOpen(owner));
            return;
        }

        var targetChanged = !Equals(_targetKey, targetKey);
        var currentTip = ToolTip.GetTip(owner) as string;
        if (!targetChanged)
        {
            if (!string.Equals(currentTip, tip, StringComparison.Ordinal))
                ToolTip.SetTip(owner, tip);
            return;
        }

        var wasOpen = ToolTip.GetIsOpen(owner);
        StopTimer();
        _targetKey = targetKey;

        var canOpen = allowImmediateReopen && owner.IsEffectivelyVisible && owner.IsAttachedToVisualTree();
        var betweenShowMs = ToolTip.GetBetweenShowDelay(owner);
        var withinBetweenShow = !wasOpen
            && betweenShowMs >= 0
            && _lastClosedTick != 0
            && (Environment.TickCount64 - _lastClosedTick) <= betweenShowMs;

        if (wasOpen)
        {
            ToolTip.SetIsOpen(owner, false);
            _lastClosedTick = Environment.TickCount64;
            ToolTip.SetTip(owner, tip);
            if (canOpen)
                ToolTip.SetIsOpen(owner, true);
            return;
        }

        ToolTip.SetTip(owner, tip);
        if (canOpen && withinBetweenShow)
        {
            ToolTip.SetIsOpen(owner, true);
            return;
        }

        if (canOpen)
            ArmShowTimer(owner);
    }

    public void Clear(Control owner, bool recordCloseTime = false)
    {
        StopTimer();
        var wasOpen = ToolTip.GetIsOpen(owner);
        if (wasOpen)
        {
            ToolTip.SetIsOpen(owner, false);
            if (recordCloseTime)
                _lastClosedTick = Environment.TickCount64;
        }
        else if (!recordCloseTime)
        {
            _lastClosedTick = 0;
        }

        _targetKey = null;
        if (ToolTip.GetTip(owner) != null)
            ToolTip.SetTip(owner, null);
    }

    public void Stop()
    {
        StopTimer();
        _targetKey = null;
        _lastClosedTick = 0;
    }

    private void ArmShowTimer(Control owner)
    {
        var delayMs = ToolTip.GetShowDelay(owner);
        if (delayMs <= 0)
        {
            if (owner.IsPointerOver && owner.IsEffectivelyVisible && owner.IsAttachedToVisualTree()
                && ToolTip.GetTip(owner) != null && !ToolTip.GetIsOpen(owner))
            {
                ToolTip.SetIsOpen(owner, true);
            }
            return;
        }

        _showTimer ??= new DispatcherTimer();
        _showTimer.Stop();
        _showTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _showTimer.Tick -= OnShowTimerTick;
        _showTimer.Tag = owner;
        _showTimer.Tick += OnShowTimerTick;
        _showTimer.Start();
    }

    private void OnShowTimerTick(object? sender, EventArgs e)
    {
        var owner = _showTimer?.Tag as Control;
        StopTimer();
        if (owner == null || !owner.IsPointerOver || !owner.IsEffectivelyVisible || !owner.IsAttachedToVisualTree())
            return;
        if (ToolTip.GetTip(owner) != null && !ToolTip.GetIsOpen(owner))
            ToolTip.SetIsOpen(owner, true);
    }

    private void StopTimer()
    {
        if (_showTimer == null) return;
        _showTimer.Stop();
        _showTimer.Tick -= OnShowTimerTick;
        _showTimer.Tag = null;
    }
}
