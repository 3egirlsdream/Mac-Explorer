using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Input.Platform;
using Avalonia.Platform;
using Avalonia.Platform.Storage;

namespace Avalonia
{
    public class Application
    {
        public static Application? Current { get; set; }
        public Controls.ApplicationLifetimes.IApplicationLifetime? ApplicationLifetime { get; set; }
        public Styling.ThemeVariant RequestedThemeVariant { get; set; } = Styling.ThemeVariant.Default;
        public Styling.ThemeVariant ActualThemeVariant { get; set; } = Styling.ThemeVariant.Light;
        public string? Name { get; set; }
    }
}

namespace Avalonia.Styling
{
    public sealed class ThemeVariant
    {
        public static readonly ThemeVariant Default = new("Default");
        public static readonly ThemeVariant Light = new("Light");
        public static readonly ThemeVariant Dark = new("Dark");
        public object Key { get; }
        public ThemeVariant(object key) => Key = key;
        public override string ToString() => Key.ToString() ?? "";
    }
}

namespace Avalonia.Controls
{
    public enum WindowState { Normal, Minimized, Maximized, FullScreen }
    public enum ShutdownMode { OnLastWindowClose, OnMainWindowClose, OnExplicitShutdown }

    public class TopLevel
    {
        public virtual AwAUI.UI.Window? AwWindow { get; protected set; }
        public virtual IStorageProvider? StorageProvider =>
            AwWindow?.StorageProvider is { } sp ? new AwStorageProviderAdapter(sp) : null;
        public virtual IClipboard? Clipboard =>
            AwWindow?.Platform?.Clipboard is { } cb ? new AwClipboardAdapter(cb) : null;
        public virtual double RenderScaling
        {
            get
            {
                var scale = AwWindow?.Host?.Window?.RenderScale ?? AwWindow?.Host?.EffectiveRenderScale ?? 0;
                if (scale > 0 && double.IsFinite(scale))
                    return scale;
                return AwWindow?.TryGetPlatformHandle() != null ? 2.0 : 1.0;
            }
        }
        public virtual IPlatformHandle? TryGetPlatformHandle()
        {
            var h = AwWindow?.TryGetPlatformHandle();
            return h.HasValue ? new PlatformHandle(h.Value.Handle, h.Value.HandleDescriptor) : null;
        }
    }

    public class Window : TopLevel
    {
        public string? Title
        {
            get => AwWindow?.Title;
            set { if (AwWindow != null) AwWindow.Title = value ?? ""; }
        }
        public virtual bool IsActive => AwWindow?.IsActive ?? false;
        public virtual bool IsVisible => AwWindow?.IsVisible ?? false;
        public virtual WindowState WindowState
        {
            get => AwWindow?.WindowState switch
            {
                AwAUI.Platform.WindowState.Minimized => WindowState.Minimized,
                AwAUI.Platform.WindowState.Maximized => WindowState.Maximized,
                AwAUI.Platform.WindowState.FullScreen => WindowState.FullScreen,
                _ => WindowState.Normal
            };
            set
            {
                if (AwWindow == null) return;
                AwWindow.WindowState = value switch
                {
                    WindowState.Minimized => AwAUI.Platform.WindowState.Minimized,
                    WindowState.Maximized => AwAUI.Platform.WindowState.Maximized,
                    WindowState.FullScreen => AwAUI.Platform.WindowState.FullScreen,
                    _ => AwAUI.Platform.WindowState.Normal
                };
            }
        }
        public bool ShowActivated { get; set; } = true;
        public object? DataContext { get; set; }
        public void Show() => AwWindow?.Show();
        public void Show(Window owner) { if (owner.AwWindow != null) AwWindow?.Show(owner.AwWindow); else AwWindow?.Show(); }
        public void Hide() => AwWindow?.Hide();
        public virtual void Close() => AwWindow?.Close();
        public virtual void Close(object? result) => AwWindow?.Close(result);
        public void Activate() => AwWindow?.Activate();
        public virtual Task ShowDialog(Window owner) =>
            owner.AwWindow != null && AwWindow != null ? AwWindow.ShowDialogAsync(owner.AwWindow) : Task.CompletedTask;
        public virtual Task<T> ShowDialog<T>(Window owner) =>
            owner.AwWindow != null && AwWindow != null ? AwWindow.ShowDialogAsync<T>(owner.AwWindow) : Task.FromResult<T>(default!);
        public void AttachAwWindow(AwAUI.UI.Window window) => AwWindow = window;
    }

    public static class Design
    {
        public static bool IsDesignMode => false;
    }

    internal sealed class AwClipboardAdapter(AwAUI.Platform.Clipboard inner) : IClipboard
    {
        public Task<string?> GetTextAsync() => inner.GetTextAsync();
        public Task SetTextAsync(string? text) => inner.SetTextAsync(text ?? "");
        public Task ClearAsync() => inner.ClearAsync();
    }
}

namespace Avalonia.Controls.ApplicationLifetimes
{
    public interface IApplicationLifetime { }

    public interface IClassicDesktopStyleApplicationLifetime : IApplicationLifetime
    {
        string[]? Args { get; }
        ShutdownMode ShutdownMode { get; set; }
        Window? MainWindow { get; set; }
        IReadOnlyList<Window> Windows { get; }
        void Shutdown(int exitCode = 0);
    }

    public sealed class ClassicDesktopLifetimeAdapter : IClassicDesktopStyleApplicationLifetime
    {
        public string[]? Args { get; set; }
        public ShutdownMode ShutdownMode { get; set; } = ShutdownMode.OnExplicitShutdown;
        public Window? MainWindow { get; set; }
        public List<Window> WindowList { get; } = [];
        public IReadOnlyList<Window> Windows => WindowList;
        public Action<int>? ShutdownAction { get; set; }
        public void Shutdown(int exitCode = 0) => ShutdownAction?.Invoke(exitCode);
    }
}
