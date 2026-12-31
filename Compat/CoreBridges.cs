using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Lang.Avalonia
{
    public static class I18nManager
    {
        public static CultureInfo Culture { get; set; } = CultureInfo.CurrentUICulture;
        public static readonly I18nManagerInstance Instance = new();
    }

    public sealed class I18nManagerInstance
    {
        public CultureInfo Culture
        {
            get => I18nManager.Culture;
            set => I18nManager.Culture = value;
        }
    }
}

namespace Avalonia.Controls
{
    public class Control : Avalonia.Input.IInputElement { }
    public class UserControl : Control { }
}

namespace MacExplorer.Services
{
    public interface IIdleMemoryCache
    {
        void TrimMemory(DateTime unusedBefore);
    }

    internal sealed class WindowRenderDiagnostics
    {
        public void Capture(string reason) { }
    }

    internal static class MemoryCacheMaintenance
    {
        private static readonly List<WeakReference<IIdleMemoryCache>> Caches = [];
        private static readonly object Sync = new();

        public static void Register(IIdleMemoryCache cache)
        {
            lock (Sync) Caches.Add(new WeakReference<IIdleMemoryCache>(cache));
        }

        public static void TrimAll(TimeSpan maxAge)
        {
            IIdleMemoryCache[] snapshot;
            lock (Sync)
            {
                Caches.RemoveAll(r => !r.TryGetTarget(out _));
                snapshot = Caches
                    .Select(r => r.TryGetTarget(out var c) ? c : null)
                    .Where(c => c != null)
                    .ToArray()!;
            }
            var now = DateTime.UtcNow;
            foreach (var c in snapshot)
            {
                try { c.TrimMemory(now - maxAge); } catch { }
            }
        }
    }

    internal sealed class MemoryPressureRelief
    {
        public static MemoryPressureRelief Current { get; } = new();
        public void Start() { }
        public void Stop() { }
        public void NotifyTabClosed() => MemoryCacheMaintenance.TrimAll(TimeSpan.FromSeconds(15));
        public void NotifyPreviewClosed(long releasedBitmapBytes = 0, bool allPreviewsClosed = false) => MemoryCacheMaintenance.TrimAll(TimeSpan.FromSeconds(10));
        public void NotifyLargeDirectoryLeft(int itemCount = 0) => MemoryCacheMaintenance.TrimAll(TimeSpan.FromSeconds(5));
        public Task NotifyEnteredTrayResidentAsync(CancellationToken ct = default)
        {
            MemoryCacheMaintenance.TrimAll(TimeSpan.Zero);
            GC.Collect(2, GCCollectionMode.Aggressive, false, true);
            return Task.CompletedTask;
        }
    }
}

namespace MacExplorer.Services.Preview
{
    internal sealed class PreviewDiskCache : IDisposable
    {
        public static PreviewDiskCache Default { get; } = new();
        private readonly MacExplorer.AwAUI.Services.Preview.AwPreviewDiskCache _inner;

        public PreviewDiskCache()
        {
            _inner = MacExplorer.AwAUI.Services.Preview.AwPreviewDiskCache.Default;
        }

        public PreviewDiskCache(string rootPath)
        {
            _inner = new MacExplorer.AwAUI.Services.Preview.AwPreviewDiskCache(rootPath);
        }

        public void PurgePlugin(string pluginId) => _inner.PurgePlugin(pluginId);
        public void Dispose() { }
    }
}

namespace MacExplorer.TextShaping
{
    public static class PohTextShaping
    {
        public static bool IsActive => false;
        public static bool TryInstall() => false;
    }
}
