using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Controls;

public sealed record ToastItem(long Id, string Message, string Kind, DateTimeOffset ExpiresAt, Action? Activate = null);

/// <summary>
/// Global floating animated toast queue matching AGENTS.md AppToast rules.
/// </summary>
public static class ToastManager
{
    private static readonly object Gate = new();
    private static readonly List<ToastItem> Items = [];
    private static long _nextId;

    public static event Action? Changed;

    public static IReadOnlyList<ToastItem> Snapshot()
    {
        lock (Gate) return [.. Items];
    }

    public static void Show(string message, string kind = "info", int durationMs = 2800, Action? activate = null)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        var item = new ToastItem(Interlocked.Increment(ref _nextId), message, kind, DateTimeOffset.UtcNow.AddMilliseconds(durationMs), activate);
        lock (Gate)
        {
            if (Items.Count >= 4) Items.RemoveAt(0);
            Items.Add(item);
        }
        Notify();

        _ = Task.Delay(durationMs).ContinueWith(_ =>
        {
            var removed = false;
            lock (Gate) removed = Items.RemoveAll(t => t.Id == item.Id) > 0;
            if (removed) Notify();
        }, TaskScheduler.Default);
    }

    public static void Dismiss(long id)
    {
        var removed = false;
        lock (Gate) removed = Items.RemoveAll(t => t.Id == id) > 0;
        if (removed) Notify();
    }

    private static void Notify() => Dispatcher.UIThread.Post(() => Changed?.Invoke());
}

public sealed class ToastOverlay : global::AwAUI.UI.Component
{
    private readonly Action _handler;

    public ToastOverlay()
    {
        _handler = Invalidate;
    }

    protected override void OnMount()
    {
        base.OnMount();
        ToastManager.Changed += _handler;
    }

    protected override void OnUnmount()
    {
        ToastManager.Changed -= _handler;
        base.OnUnmount();
    }

    protected override Node Build()
    {
        var list = ToastManager.Snapshot();
        if (list.Count == 0) return new Div { Style = "display:none;" };

        var stack = new Div
        {
            Style = "position:fixed;left:50%;bottom:24px;transform:translateX(-50%);display:flex;flex-direction:column;align-items:center;gap:8px;z-index:9000;pointer-events:none;"
        };

        foreach (var item in list)
        {
            var (icon, color) = item.Kind switch
            {
                "success" => (AppIcons.CheckmarkCircle, ThemeStylesheet.IsDark ? "#34D399" : "#20A844"),
                "error" => (AppIcons.ErrorCircle, ThemeStylesheet.IsDark ? "#F87171" : "#E52636"),
                "warning" => (AppIcons.Warning, ThemeStylesheet.IsDark ? "#FBBF24" : "#CE7900"),
                _ => (AppIcons.Info, ThemeStylesheet.IsDark ? "#60A5FA" : "#007AFF")
            };

            var pill = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:8px;padding:8px 14px;border-radius:999px;background:var(--surface-elevated);color:var(--text-primary);font-size:12.5px;font-weight:500;box-shadow:var(--shadow-task);pointer-events:auto;cursor:pointer;max-width:520px;",
                OnClick = e =>
                {
                    e.StopPropagation();
                    ToastManager.Dismiss(item.Id);
                    item.Activate?.Invoke();
                }
            };
            pill.Children.Add(FluentIcon.Create(icon, 15, color));
            pill.Children.Add(new Span(item.Message) { Style = item.Activate == null ? "white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" : "white-space:pre-wrap;" });
            stack.Children.Add(pill);
        }

        return stack;
    }
}
