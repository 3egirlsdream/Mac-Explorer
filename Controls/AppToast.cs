using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using MacExplorer.Assets;
using MacExplorer.Services.Impl;

namespace MacExplorer.Controls;

internal static class AppToast
{
    private static readonly ConditionalWeakTable<Window, WindowNotificationManager> Managers = new();

    internal static void EnsureStyles(WindowNotificationManager manager)
    {
        if (!manager.Styles.OfType<ToastStyles>().Any())
            manager.Styles.Add(new ToastStyles());
    }

    internal static WindowNotificationManager For(Window window) => Managers.GetValue(window, owner =>
    {
        var manager = new WindowNotificationManager(owner)
        {
            Position = NotificationPosition.BottomRight,
            MaxItems = 3
        };
        EnsureStyles(manager);
        manager.ApplyTemplate();
        return manager;
    });

    internal static void CloseAllIfCreated(Window window)
    {
        if (Managers.TryGetValue(window, out var manager))
            manager.CloseAll();
    }

    internal static void ShowError(Window window, string message) => For(window).Show(
        new Notification(LocalizationText.Get("操作失败"), message, NotificationType.Error, TimeSpan.FromSeconds(8)));

    internal static void ShowSuccess(Window window, string message) => For(window).Show(
        new Notification(message, string.Empty, NotificationType.Success, TimeSpan.FromSeconds(2.5)));
}
