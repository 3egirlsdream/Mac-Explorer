using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.UI;
#if WINDOWS
using MacExplorer.AwAUI.Platform.Windows;
#else
using MacExplorer.AwAUI.Platform.MacOS;
#endif
using MacExplorer.Services.Impl;
using SkiaSharp;

namespace MacExplorer.AwAUI.Services;

/// <summary>
/// Concrete local file wrapper for <see cref="DataTransfer.Files"/> so AwAUI's native
/// MacDragItems writes real <c>public.file-url</c> pasteboard objects for Finder interop.
/// </summary>
public sealed class LocalDragStorageFile : StorageFile
{
    public LocalDragStorageFile(string fullPath)
    {
        Path = fullPath;
        Name = System.IO.Path.GetFileName(fullPath.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(Name)) Name = fullPath;
    }

    public override string Name { get; }
    public override string Path { get; }

    public override Task<Stream> OpenReadAsync()
        => Task.FromResult<Stream>(File.OpenRead(Path));

    public override Task<Stream> OpenWriteAsync()
        => Task.FromResult<Stream>(File.Create(Path));
}

/// <summary>
/// Shared drag-and-drop, spring-load hover timer, ghost badge renderer, double-click tracker,
/// and Space-key helpers for the AwAUI shell.
/// Supports both internal view-to-view drag/drop and Finder ↔ AwAUI native NSDragging sessions.
/// </summary>
public static class FileDragService
{
    public const int DragStartThresholdPx = 5;
    public const int HoverOpenDelayMs = 600;
    public const int DoubleClickMaxDistancePx = 6;
    public const string CustomPathsFormat = "com.thankful.macexplorer.paths";
    public const string CustomPinFormat = "com.thankful.macexplorer.sidebar-pin";
    public const string CustomGroupFormat = "com.thankful.macexplorer.sidebar-group";

    private static string[] _activeDragPaths = [];
    private static int _activeDragToken;

    /// <summary>Window that originated the active drag session, when known.</summary>
    public static global::AwAUI.UI.Window? ActiveDragWindow { get; private set; }

    /// <summary>
    /// Global shell callback invoked when any AwAUI view drops file paths onto a target directory.
    /// Signature: (sourcePaths, targetDirectory, forceCopy) -> success.
    /// </summary>
    public static Func<IReadOnlyList<string>, string, bool, Task<bool>>? ExecuteFileDropAsync { get; set; }

    /// <summary>Optional notification raised whenever an internal drag starts or ends.</summary>
    public static event Action<bool>? DragStateChanged;

    /// <summary>
    /// Optional native macOS drag-session phase stream (<c>0=Started</c>, <c>1=Moved</c>, <c>2=Ended</c>)
    /// with raw AppKit screen coordinates and resolved drop effect.
    /// </summary>
    public static event Action<int, double, double, DragDropEffects>? DragPhaseChanged;

    /// <summary>Currently active internal drag paths (empty when idle).</summary>
    public static IReadOnlyList<string> ActiveDragPaths => _activeDragPaths;

    public static bool IsInternalDragActive => _activeDragPaths.Length > 0;

    /// <summary>
    /// Unified Space key detection covering AwAUI KeyNames (" "), named keys ("Space"/"Spacebar"),
    /// and PhysicalKey.Space fallback.
    /// </summary>
    public static bool IsSpaceKey(KeyEvent ke)
        => ke.Key is " " or "Space" or "Spacebar" || ke.PhysicalKey == PhysicalKey.Space;

    /// <summary>
    /// Unified double-click time interval synced to OS double-click preference.
    /// </summary>
#if WINDOWS
    public static int DoubleClickIntervalMs => WindowsMetricsBridge.SystemDoubleClickIntervalMs;
#else
    public static int DoubleClickIntervalMs => MacWindowChromeBridge.SystemDoubleClickIntervalMs;
#endif

    /// <summary>
    /// Creates an AwAUI <see cref="DataTransfer"/> carrying real <see cref="StorageFile"/> items,
    /// <c>file://</c> URIs, newline-delimited text, and a JSON custom payload for internal targets.
    /// </summary>
    public static DataTransfer CreateDragData(IReadOnlyList<string> paths)
    {
        var clean = paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var data = new DataTransfer();
        if (clean.Length == 0) return data;

        var localPaths = clean.Where(p => p.StartsWith('/')).ToArray();
        if (localPaths.Length == clean.Length)
        {
            // Keep ONLY DataTransfer.Files for pure local selections:
            // AwAUI.MacOS.MacDragItems creates extra NSDraggingItems for Uris/Text/Custom,
            // which causes Finder to emit unwanted .webloc / .textClipping items.
            data.Files = localPaths.Select(p => (StorageFile)new LocalDragStorageFile(p)).ToArray();
            return data;
        }

        if (localPaths.Length > 0)
            data.Files = localPaths.Select(p => (StorageFile)new LocalDragStorageFile(p)).ToArray();

        data.Custom[CustomPathsFormat] = Encoding.UTF8.GetBytes(string.Join("\0", clean));
        return data;
    }

    /// <summary>
    /// Extracts local or virtual paths from an AwAUI <see cref="DataTransfer"/> payload
    /// (supports internal drags, Finder file-url drops, and multi-file selections).
    /// </summary>
    public static IReadOnlyList<string> ExtractPaths(DataTransfer? data)
    {
        if (data == null)
            return _activeDragPaths;

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddPath(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            var trimmed = p.Trim();
            if (seen.Add(trimmed)) result.Add(trimmed);
        }

        if (data.Files != null)
        {
            for (var i = 0; i < data.Files.Count; i++)
                AddPath(data.Files[i]?.Path);
        }

        if (result.Count == 0 && data.Custom.TryGetValue(CustomPathsFormat, out var rawBytes) && rawBytes is { Length: > 0 })
        {
            var decoded = Encoding.UTF8.GetString(rawBytes);
            foreach (var p in decoded.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                AddPath(p);
        }

        if (result.Count == 0 && data.Uris != null)
        {
            for (var i = 0; i < data.Uris.Count; i++)
            {
                var uri = data.Uris[i];
                if (uri != null && uri.IsFile)
                    AddPath(uri.LocalPath);
            }
        }

        if (result.Count == 0 && _activeDragPaths.Length > 0)
            return _activeDragPaths;

        return result;
    }

    /// <summary>
    /// Resolves the authentic file/folder icon bitmap for a drag preview using the shared
    /// <see cref="FileIconResolver"/> and <see cref="SvgIconCache"/> (respecting the current folder style).
    /// </summary>
    public static Avalonia.Media.Imaging.Bitmap? ResolvePrimaryIcon(
        string primaryPath,
        bool primaryIsDirectory,
        int size = 96)
    {
        if (string.IsNullOrWhiteSpace(primaryPath))
            return null;
        try
        {
            var isApp = primaryPath.EndsWith(".app", StringComparison.OrdinalIgnoreCase);
            if (!isApp && (primaryIsDirectory || Directory.Exists(primaryPath)))
                return SvgIconCache.GetFolderIcon(size, SvgIconCache.FolderStyle);

            var trimmed = primaryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var name = Path.GetFileName(trimmed);
            var ext = isApp ? ".app" : Path.GetExtension(name);
            var iconKey = isApp ? "app" : FileIconResolver.ResolveIconKey(ext, name);
            return SvgIconCache.GetFileIcon(iconKey, ext, size);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Renders a crisp 96×96 RGBA drag ghost matching FileListView.CreateDragPreviewBitmap:
    /// authentic file/folder icon centered at (48, 44) max 68×68, plus a macOS blue pill count
    /// badge ("99+" when count > 99) for multi-selection. Native stacking is handled by AppKit.
    /// </summary>
    public static DragVisual? CreateDragVisual(
        IReadOnlyList<string> paths,
        Avalonia.Media.Imaging.Bitmap? primaryIcon = null,
        bool primaryIsDirectory = false)
    {
        var count = Math.Max(1, paths.Count);
        const int size = 96;
        try
        {
            if (primaryIcon == null && paths.Count > 0)
                primaryIcon = ResolvePrimaryIcon(paths[0], primaryIsDirectory, size);

            var info = new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            using var surface = SKSurface.Create(info);
            if (surface == null) return null;
            var canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);

            // Primary icon centered at (48, 44), max 68×68
            var drawn = false;
            if (primaryIcon?.NativeBitmap is { } nativeBmp)
            {
                var rgba = nativeBmp.ToRgbaUnpremultiplied();
                var srcInfo = new SKImageInfo(nativeBmp.Width, nativeBmp.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
                using var skBmp = new SKBitmap(srcInfo);
                var handle = System.Runtime.InteropServices.GCHandle.Alloc(rgba, System.Runtime.InteropServices.GCHandleType.Pinned);
                try
                {
                    skBmp.InstallPixels(srcInfo, handle.AddrOfPinnedObject(), srcInfo.RowBytes);
                    using var skImg = SKImage.FromBitmap(skBmp);
                    if (skImg != null)
                    {
                        var scale = Math.Min(68f / Math.Max(1, skBmp.Width), 68f / Math.Max(1, skBmp.Height));
                        var dw = skBmp.Width * scale;
                        var dh = skBmp.Height * scale;
                        var dst = new SKRect(48f - dw * 0.5f, 44f - dh * 0.5f, 48f + dw * 0.5f, 44f + dh * 0.5f);
                        using var paint = new SKPaint { IsAntialias = true };
                        canvas.DrawImage(skImg, dst, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
                        drawn = true;
                    }
                }
                finally
                {
                    handle.Free();
                }
            }

            if (!drawn)
            {
                var fillColor = primaryIsDirectory ? new SKColor(41, 197, 246) : new SKColor(36, 99, 212);
                using var paint = new SKPaint { Color = fillColor, IsAntialias = true, Style = SKPaintStyle.Fill };
                var rr = new SKRoundRect(new SKRect(20f, 16f, 76f, 72f), 10f);
                canvas.DrawRoundRect(rr, paint);
                using var inner = new SKPaint { Color = new SKColor(255, 255, 255, 215), IsAntialias = true };
                canvas.DrawRoundRect(new SKRoundRect(new SKRect(30f, 32f, 66f, 36f), 2f), inner);
                canvas.DrawRoundRect(new SKRoundRect(new SKRect(30f, 42f, 58f, 46f), 2f), inner);
                canvas.DrawRoundRect(new SKRoundRect(new SKRect(30f, 52f, 62f, 56f), 2f), inner);
            }

            // Blue pill count badge matching FileListView.CreateDragPreviewBitmap: Rect(56, 54, 32, 28), r=14
            if (count > 1)
            {
                var text = count > 99 ? "99+" : count.ToString();
                var badgeW = text.Length > 2 ? 36f : 32f;
                var badgeRect = new SKRect(90f - badgeW, 54f, 90f, 82f);
                var badgeRr = new SKRoundRect(badgeRect, 14f);

                using var shadowPaint = new SKPaint
                {
                    Color = new SKColor(0, 0, 0, 72),
                    IsAntialias = true,
                    ImageFilter = SKImageFilter.CreateDropShadowOnly(0, 1.5f, 3f, 3f, new SKColor(0, 0, 0, 80))
                };
                canvas.DrawRoundRect(badgeRr, shadowPaint);

                using var badgePaint = new SKPaint { Color = new SKColor(0, 122, 255), IsAntialias = true };
                canvas.DrawRoundRect(badgeRr, badgePaint);

                using var ringPaint = new SKPaint
                {
                    Color = SKColors.White,
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.5f
                };
                canvas.DrawRoundRect(badgeRr, ringPaint);

                using var textPaint = new SKPaint
                {
                    Color = SKColors.White,
                    IsAntialias = true
                };
                using var font = new SKFont(SKTypeface.Default, text.Length > 2 ? 12f : 15f)
                {
                    Embolden = true
                };
                var metrics = font.Metrics;
                var baseline = badgeRect.MidY - (metrics.Ascent + metrics.Descent) * 0.5f;
                canvas.DrawText(text, badgeRect.MidX, baseline, SKTextAlign.Center, font, textPaint);
            }

            using var snapshot = surface.Snapshot();
            var pixels = new byte[size * size * 4];
            var handleOut = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
            try
            {
                snapshot.ReadPixels(info, handleOut.AddrOfPinnedObject(), info.RowBytes, 0, 0);
            }
            finally
            {
                handleOut.Free();
            }

            var awBmp = global::AwAUI.Graphics.Bitmap.FromRgbaUnpremultiplied(pixels, new PixelSize(size, size), PixelFormat.Rgba8888);
            return new DragVisual
            {
                Image = awBmp,
                Anchor = new Point(48f, 44f)
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Initiates a native drag session (supporting both internal targets and Finder) from <paramref name="source"/>.
    /// Safe to call without awaiting inside UI lambdas by routing through this helper.
    /// </summary>
    public static void BeginFileDrag(
        Element source,
        IReadOnlyList<string> paths,
        bool copyOnly = false,
        Avalonia.Media.Imaging.Bitmap? primaryIcon = null,
        bool primaryIsDirectory = false,
        Action<DragDropEffects>? onCompleted = null)
    {
        var clean = paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (clean.Length == 0) return;

        var token = Interlocked.Increment(ref _activeDragToken);
        _activeDragPaths = clean;
        ActiveDragWindow = source.Root?.Host?.TopLevel;
        DragStateChanged?.Invoke(true);

        var data = CreateDragData(clean);
        var allowed = copyOnly
            ? DragDropEffects.Copy
            : (DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);

#if !WINDOWS
        // On macOS, prefer the battle-tested NativeFileDrag.mm NSDraggingSession for local paths:
        // - writes real NSURL pasteboard writers (100% Finder compatible, zero .webloc/.textClipping)
        // - calls MacExplorerBrowserPrepareDrag (preserves background z-order below Finder)
        // - notifies MacExplorerDeliveryDragStarted/Ended (auto-shows menu bar drop target)
        // - handles Escape cancellation cleanly with DragDropEffects.None
        if (OperatingSystem.IsMacOS() && clean.All(p => p.StartsWith('/')))
        {
            var nativeVisual = CreateDragVisual(clean, primaryIcon, primaryIsDirectory);
            if (DragPhaseChanged != null
                && source.Root?.Host?.TopLevel is global::AwAUI.UI.Window topLevel
                && topLevel.Host?.Window is global::AwAUI.MacOS.MacWindow macWindow)
            {
                var mouse = MacWindowChromeBridge.CurrentMouseScreenCg();
                var winRect = MacWindowChromeBridge.GetWindowFrameScreenCg(macWindow);
                var localPoint = new Point(mouse.X - winRect.X, mouse.Y - winRect.Y);
                if (MacWindowChromeBridge.TryBeginNativeFileDrag(
                    topLevel,
                    clean,
                    copyOnly,
                    localPoint,
                    (phase, x, y, effect) =>
                    {
                        DragPhaseChanged?.Invoke(phase, x, y, effect);
                        if (phase == 2 && Volatile.Read(ref _activeDragToken) == token)
                        {
                            _activeDragPaths = [];
                            ActiveDragWindow = null;
                            Dispatcher.UIThread.Post(() =>
                            {
                                DragStateChanged?.Invoke(false);
                                onCompleted?.Invoke(effect);
                            });
                        }
                    },
                    nativeVisual))
                {
                    return;
                }
            }

            if (MacWindowChromeBridge.TryBeginNativeFileDrag(source, clean, nativeVisual, allowed, effect =>
            {
                if (Volatile.Read(ref _activeDragToken) == token)
                {
                    _activeDragPaths = [];
                    ActiveDragWindow = null;
                    Dispatcher.UIThread.Post(() =>
                    {
                        DragStateChanged?.Invoke(false);
                        onCompleted?.Invoke(effect);
                    });
                }
            }))
            {
                return;
            }

            var fallbackTask = RunDragAsync(source, data, allowed, nativeVisual, token, onCompleted);
            GC.KeepAlive(fallbackTask);
            return;
        }
#endif

        var visual = CreateDragVisual(clean, primaryIcon, primaryIsDirectory);
        var task = RunDragAsync(source, data, allowed, visual, token, onCompleted);
        GC.KeepAlive(task);
    }

    /// <summary>
    /// Marks the active internal drag cancelled (e.g. Escape key pressed).
    /// </summary>
    public static void CancelActiveDrag()
    {
        if (_activeDragPaths.Length == 0) return;
        Interlocked.Increment(ref _activeDragToken);
        _activeDragPaths = [];
        ActiveDragWindow = null;
        DragStateChanged?.Invoke(false);
    }

    private static async Task RunDragAsync(
        Element source,
        DataTransfer data,
        DragDropEffects allowed,
        DragVisual? visual,
        int token,
        Action<DragDropEffects>? onCompleted)
    {
        var effect = DragDropEffects.None;
        try
        {
            effect = visual != null
                ? await source.StartDragAsync(data, allowed, visual).ConfigureAwait(false)
                : await source.StartDragAsync(data, allowed).ConfigureAwait(false);
        }
        catch
        {
            effect = DragDropEffects.None;
        }
        finally
        {
            visual?.Image?.Dispose();
            if (Volatile.Read(ref _activeDragToken) == token)
            {
                _activeDragPaths = [];
                ActiveDragWindow = null;
                Dispatcher.UIThread.Post(() =>
                {
                    DragStateChanged?.Invoke(false);
                    onCompleted?.Invoke(effect);
                });
            }
        }
    }

    /// <summary>
    /// Executes a resolved file drop through <see cref="ExecuteFileDropAsync"/> safely.
    /// </summary>
    public static void DispatchFileDrop(
        IReadOnlyList<string> sources,
        string targetDirectory,
        bool forceCopy,
        Action<bool>? onDone = null)
    {
        var handler = ExecuteFileDropAsync;
        if (handler == null || sources.Count == 0 || string.IsNullOrWhiteSpace(targetDirectory))
        {
            onDone?.Invoke(false);
            return;
        }
        var copy = sources.ToArray();
        var task = RunDropAsync(handler, copy, targetDirectory, forceCopy, onDone);
        GC.KeepAlive(task);
    }

    private static async Task RunDropAsync(
        Func<IReadOnlyList<string>, string, bool, Task<bool>> handler,
        string[] sources,
        string targetDirectory,
        bool forceCopy,
        Action<bool>? onDone)
    {
        var ok = false;
        try
        {
            ok = await handler(sources, targetDirectory, forceCopy).ConfigureAwait(false);
        }
        catch
        {
            ok = false;
        }
        if (onDone != null)
            Dispatcher.UIThread.Post(() => onDone(ok));
    }

    /// <summary>
    /// Tracks consecutive left-clicks to guarantee reliable double-click detection even when
    /// AwAUI <see cref="PointerEvent.ClickCount"/> stays 1 on pointerdown or rows re-render.
    /// </summary>
    public sealed class DoubleClickTracker
    {
        private string? _lastKey;
        private long _lastTickMs;
        private Point _lastPos;
        private string? _lastOpenedKey;
        private long _lastOpenedTickMs;
        private Point _lastOpenedPos;
        private bool _lastOpenedFromPointerDown;
        private long _navigationTickMs;

        public bool RegisterClick(string key, Point pos, int clickCountFromEvent = 1)
        {
            var now = Environment.TickCount64;
            var interval = DoubleClickIntervalMs;
            var sameTargetRapidClick = string.Equals(_lastKey, key, StringComparison.Ordinal)
                && now - _lastTickMs <= interval
                && Math.Abs(pos.X - _lastPos.X) <= DoubleClickMaxDistancePx
                && Math.Abs(pos.Y - _lastPos.Y) <= DoubleClickMaxDistancePx;

            // Never treat a trailing clickCount>=2/3 from a folder-open gesture (or immediately
            // after directory navigation) as a double-click on a brand-new item at the same spot.
            var suppressEventDoubleClick =
                (_lastOpenedTickMs > 0
                    && now - _lastOpenedTickMs <= interval
                    && !string.Equals(_lastOpenedKey, key, StringComparison.Ordinal)
                    && Math.Abs(pos.X - _lastOpenedPos.X) <= DoubleClickMaxDistancePx
                    && Math.Abs(pos.Y - _lastOpenedPos.Y) <= DoubleClickMaxDistancePx)
                || (_navigationTickMs > 0
                    && now - _navigationTickMs <= interval
                    && !string.Equals(_lastKey, key, StringComparison.Ordinal));

            var isDouble = sameTargetRapidClick
                || (clickCountFromEvent >= 2 && !suppressEventDoubleClick);

            if (isDouble)
            {
                _lastKey = null;
                _lastTickMs = 0;
                if (TryClaimOpen(key, now))
                {
                    _lastOpenedPos = pos;
                    _lastOpenedFromPointerDown = true;
                    return true;
                }
                return false;
            }

            _lastKey = key;
            _lastTickMs = now;
            _lastPos = pos;
            return false;
        }

        public bool TryClaimOpenFromDoubleClick(string key, Point pos, long nowMs = 0)
        {
            var now = nowMs > 0 ? nowMs : Environment.TickCount64;
            // Suppress the paired native OnDoubleClick fired right after PointerDown already
            // opened a folder/entry at this cursor position — even when the directory swapped
            // synchronously and a different file now occupies the same coordinates.
            if (_lastOpenedFromPointerDown
                && _lastOpenedTickMs > 0
                && now - _lastOpenedTickMs < 400
                && Math.Abs(pos.X - _lastOpenedPos.X) <= DoubleClickMaxDistancePx
                && Math.Abs(pos.Y - _lastOpenedPos.Y) <= DoubleClickMaxDistancePx)
            {
                _lastOpenedFromPointerDown = false;
                return false;
            }

            if (_navigationTickMs > 0
                && now - _navigationTickMs < 400
                && !string.Equals(_lastKey, key, StringComparison.Ordinal))
            {
                return false;
            }

            if (TryClaimOpen(key, now))
            {
                _lastOpenedPos = pos;
                _lastOpenedFromPointerDown = false;
                return true;
            }
            return false;
        }

        public bool TryClaimOpen(string key, long nowMs = 0)
        {
            var now = nowMs > 0 ? nowMs : Environment.TickCount64;
            if (string.Equals(_lastOpenedKey, key, StringComparison.Ordinal) && now - _lastOpenedTickMs < 350)
                return false;
            _lastOpenedKey = key;
            _lastOpenedTickMs = now;
            return true;
        }

        public void NotifyNavigation(long nowMs = 0)
        {
            _lastKey = null;
            _lastTickMs = 0;
            _navigationTickMs = nowMs > 0 ? nowMs : Environment.TickCount64;
        }

        public void Reset()
        {
            _lastKey = null;
            _lastTickMs = 0;
            _lastOpenedFromPointerDown = false;
        }
    }

    /// <summary>
    /// Reusable 600ms spring-load hover timer for sidebar folders, tabs, and Miller Columns.
    /// </summary>
    public sealed class HoverOpenScheduler : IDisposable
    {
        private readonly int _delayMs;
        private CancellationTokenSource? _cts;
        private string? _targetKey;

        public HoverOpenScheduler(int delayMs = HoverOpenDelayMs)
        {
            _delayMs = Math.Max(0, delayMs);
        }

        public string? CurrentTargetKey => _targetKey;

        public void Schedule(string targetKey, Action onFire)
        {
            if (string.Equals(_targetKey, targetKey, StringComparison.Ordinal))
                return;
            Cancel();
            _targetKey = targetKey;
            if (_delayMs == 0)
            {
                onFire();
                return;
            }
            var cts = new CancellationTokenSource();
            _cts = cts;
            var token = cts.Token;
            var task = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(_delayMs, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested) return;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (token.IsCancellationRequested || !string.Equals(_targetKey, targetKey, StringComparison.Ordinal))
                            return;
                        _targetKey = null;
                        onFire();
                    });
                }
                catch (OperationCanceledException) { }
            }, token);
            GC.KeepAlive(task);
        }

        public void Cancel()
        {
            _targetKey = null;
            var old = _cts;
            _cts = null;
            if (old != null)
            {
                old.Cancel();
                old.Dispose();
            }
        }

        public void Dispose() => Cancel();
    }
}
