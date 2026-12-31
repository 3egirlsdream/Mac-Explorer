using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using SkiaSharp;

namespace MacExplorer.AwAUI.Controls;

/// <summary>Hover progress [0..1] of the folder lift, three peeking cards, and front flap.</summary>
public readonly record struct FolderPose(float Folder, float Card1, float Card2, float Card3, float Flap);

/// <summary>
/// Smooth hover fan-out animation state machine for AwAUI frosted PP folder icons.
/// Drives the exact <see cref="FrostedFolderRenderer.HoverMotion"/> state machine,
/// loads real 3-card photo stacks via <see cref="FolderPhotoCoverService"/> when available,
/// renders live frames via <see cref="FrostedFolderRenderer.RenderIconImage"/>,
/// and invalidates cleanly on <see cref="SvgIconCache.FolderStyleChanged"/>.
/// </summary>
public sealed class PortfolioHoverMotion : IDisposable
{
    public const int CardCacheLimit = 6;
    private const double FallbackFrameIntervalMs = 8.0;

    private static readonly ConcurrentDictionary<(int Size, FrostedFolderTheme Theme), Avalonia.Media.Imaging.Bitmap> RestingBitmapCache = new();
    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".webp", ".heic", ".heif", ".gif", ".bmp", ".tif", ".tiff"];

    private sealed class ClosingFolderState
    {
        public required string Path { get; init; }
        public required FolderPhotoCoverStyle Style { get; init; }
        public required IReadOnlyList<FrostedFolderCard> Cards { get; init; }
        public required FrostedFolderRenderer.HoverMotion Motion { get; init; }
        public Avalonia.Media.Imaging.Bitmap? FrameBitmap { get; set; }
        public int FrameSize { get; set; }
        public FrostedFolderTheme FrameTheme { get; set; }
        public float FramePoseHash { get; set; } = -1f;

        public void DisposeBitmap()
        {
            var old = FrameBitmap;
            FrameBitmap = null;
            FramePoseHash = -1f;
            old?.Dispose();
        }
    }

    private FrostedFolderRenderer.HoverMotion _motion = new();
    private readonly List<ClosingFolderState> _closingSlots = [];
    private const int MaxClosingSlots = 4;
    private readonly List<(string Path, IReadOnlyList<FrostedFolderCard>? Cards)> _cardCache = [];
    private FolderPhotoCoverService? _ownedPhotoCoverService;
    private IThumbnailService? _ownedPhotoCoverThumbService;
    private string? _activePath;
    private FolderPhotoCoverStyle _activeStyle;
    private IReadOnlyList<FrostedFolderCard>? _activeCards;
    private bool _wantExpanded;
    private CancellationTokenSource? _loadCts;
    private IDisposable? _frameSubscription;
    private Timer? _timer;
    private Action? _onFrame;
    private long _lastTickTimestamp;
    private TimeSpan _lastClockNow;
    private bool _hasClockNow;
    private int _generation;
    private bool _disposed;

    // Cached current animation frame bitmap so repaint doesn't re-allocate if pose hasn't moved
    private Avalonia.Media.Imaging.Bitmap? _frameBitmap;
    private int _frameSize;
    private FrostedFolderTheme _frameTheme;
    private float _framePoseHash = -1f;
    private string? _framePath;

    // Cached fully-expanded preview bitmap for deterministic smoke screenshots
    private Avalonia.Media.Imaging.Bitmap? _previewBitmap;
    private string? _previewPath;
    private int _previewSize;
    private FrostedFolderTheme _previewTheme;

    /// <summary>Optional external provider returning up to 3 preview cards for a folder.</summary>
    public Func<FileSystemEntry, int, CancellationToken, Task<IReadOnlyList<FrostedFolderCard>?>>? CardsProvider { get; set; }

    /// <summary>Optional thumbnail service used to load real 3-card photo stacks via <see cref="FolderPhotoCoverService"/>.</summary>
    public IThumbnailService? ThumbnailService { get; set; }

    /// <summary>Optional shared <see cref="FolderPhotoCoverService"/> instance.</summary>
    internal FolderPhotoCoverService? PhotoCoverService { get; set; }

    /// <summary>Optional display-linked <see cref="UIClock"/> provider so ticks lock to VSync (75Hz/120Hz).</summary>
    internal Func<UIClock?>? ClockProvider { get; set; }

    /// <summary>Current eased hover fan-out progress in [0..1].</summary>
    public float HoverProgress => _motion.Pose.Flap;

    /// <summary>Full staggered pose across folder lift, three peeking cards, and front flap.</summary>
    public FolderPose Pose
    {
        get
        {
            var p = _motion.Pose;
            return new FolderPose(p.Folder, p.Card1, p.Card2, p.Card3, p.Flap);
        }
    }

    public string? ActivePath => _activePath;
    public int ClosingCount => _closingSlots.Count;
    public bool IsExpanded => _motion.IsExpanded;
    public bool IsSettled => _motion.IsSettled && _closingSlots.Count == 0;
    public bool IsAtRest => _motion.IsAtRest && _closingSlots.Count == 0;

    public PortfolioHoverMotion()
    {
        SvgIconCache.FolderStyleChanged += OnFolderStyleChanged;
    }

    public bool IsLive(FileSystemEntry entry)
    {
        if (!entry.IsDirectory) return false;
        if (_activePath != null && _activeCards != null && string.Equals(entry.FullPath, _activePath, StringComparison.Ordinal))
            return true;
        for (var i = 0; i < _closingSlots.Count; i++)
        {
            if (string.Equals(_closingSlots[i].Path, entry.FullPath, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns a cached resting 3D frosted PP portfolio folder bitmap for crisp non-hovered display.
    /// </summary>
    public static Avalonia.Media.Imaging.Bitmap GetRestingPortfolioBitmap(int size, FolderPhotoCoverStyle style)
    {
        var theme = FolderPhotoCoverStyles.ToFrostedTheme(style);
        var px = Math.Clamp(size, 16, 256);
        return RestingBitmapCache.GetOrAdd((px, theme), static key =>
        {
            var png = FrostedFolderRenderer.RenderPng(key.Size, key.Theme);
            using var ms = new MemoryStream(png);
            return new Avalonia.Media.Imaging.Bitmap(ms);
        });
    }

    public void Update(FileSystemEntry? target, int pixelSize, FolderPhotoCoverStyle style, Action onFrame)
    {
        if (_disposed) return;
        _onFrame = onFrame;

        if (target == null || !target.IsDirectory || target.IsApplication || !FolderPhotoCoverStyles.IsPortfolio(style))
        {
            if (_activePath == null) return;
            _wantExpanded = false;
            _loadCts?.Cancel();
            if (_motion.IsExpanded) StartTransition(expanded: false);
            else if (_motion.IsSettled) ClearActive();
            return;
        }

        if (string.Equals(target.FullPath, _activePath, StringComparison.Ordinal) && _activeStyle == style)
        {
            _wantExpanded = true;
            if (_activeCards != null && !_motion.IsExpanded) StartTransition(expanded: true);
            return;
        }

        // Hand off live animation smoothly: demote the previously open folder into _closingSlots
        // so moving horizontally from folder A to folder B animates folder A closing instead of snapping.
        _loadCts?.Cancel();
        _loadCts = null;
        _generation++;
        DemoteActiveToClosing();

        // If the newly hovered folder is currently mid-close, promote it seamlessly without a jump.
        var closingIdx = _closingSlots.FindIndex(s => string.Equals(s.Path, target.FullPath, StringComparison.Ordinal) && s.Style == style);
        if (closingIdx >= 0)
        {
            var promoted = _closingSlots[closingIdx];
            _closingSlots.RemoveAt(closingIdx);
            promoted.DisposeBitmap();
            _motion = promoted.Motion;
            _activePath = promoted.Path;
            _activeStyle = promoted.Style;
            _activeCards = promoted.Cards;
            _wantExpanded = true;
            InvalidateFrameBitmap();
            StartTransition(expanded: true);
            _onFrame?.Invoke();
            return;
        }

        _motion = new FrostedFolderRenderer.HoverMotion();
        _activePath = target.FullPath;
        _activeStyle = style;
        _activeCards = null;
        _wantExpanded = true;
        InvalidateFrameBitmap();

        var cachedIdx = _cardCache.FindIndex(item => string.Equals(item.Path, target.FullPath, StringComparison.Ordinal));
        if (cachedIdx >= 0)
        {
            var entry = _cardCache[cachedIdx];
            _cardCache.RemoveAt(cachedIdx);
            _cardCache.Insert(0, entry);
            _activeCards = entry.Cards;
            if (_activeCards != null) StartTransition(expanded: true);
            else if (_closingSlots.Count > 0) EnsureAnimationRunning();
            _onFrame?.Invoke();
            return;
        }

        if (_closingSlots.Count > 0)
            EnsureAnimationRunning();
        _ = LoadCardsAsync(target, Math.Clamp(pixelSize, 48, 256), style, _generation);
    }

    /// <summary>Advances the animation state machine by <paramref name="dtMs"/> milliseconds.</summary>
    public void Advance(double dtMs)
    {
        var clampedDt = Math.Clamp(dtMs, 0.5, 50.0);
        if (_activePath != null)
        {
            _motion.Advance(clampedDt);
            if (_motion.IsSettled && !_motion.IsExpanded)
                ClearActive(stopTimerIfIdle: false);
        }

        for (var i = _closingSlots.Count - 1; i >= 0; i--)
        {
            var slot = _closingSlots[i];
            slot.Motion.Advance(clampedDt);
            if (slot.Motion.IsSettled && !slot.Motion.IsExpanded)
            {
                slot.DisposeBitmap();
                _closingSlots.RemoveAt(i);
            }
        }

        if ((_activePath == null || _motion.IsSettled) && _closingSlots.Count == 0)
            StopTimer();
    }

    /// <summary>
    /// Gets or renders the current 3D frosted PP folder frame for the specified entry
    /// (supports both the active opening folder and any smoothly closing neighbor folders).
    /// </summary>
    public Avalonia.Media.Imaging.Bitmap? GetFrameBitmap(FileSystemEntry entry, int size, FolderPhotoCoverStyle style)
    {
        if (_activePath != null && string.Equals(entry.FullPath, _activePath, StringComparison.Ordinal))
            return GetFrameBitmap(size, style);

        for (var i = 0; i < _closingSlots.Count; i++)
        {
            var slot = _closingSlots[i];
            if (!string.Equals(slot.Path, entry.FullPath, StringComparison.Ordinal)) continue;
            return GetClosingFrameBitmap(slot, size, style);
        }
        return null;
    }

    private static Avalonia.Media.Imaging.Bitmap? GetClosingFrameBitmap(
        ClosingFolderState slot,
        int size,
        FolderPhotoCoverStyle style)
    {
        var px = Math.Clamp(size, 24, 256);
        var theme = FolderPhotoCoverStyles.IsPortfolio(style)
            ? FolderPhotoCoverStyles.ToFrostedTheme(style)
            : FrostedFolderTheme.Warm;
        var pose = slot.Motion.Pose;
        var poseHash = pose.Folder * 1000f + pose.Card1 * 100f + pose.Card2 * 10f + pose.Card3 + pose.Flap * 0.1f;

        if (slot.FrameBitmap != null
            && slot.FrameSize == px
            && slot.FrameTheme == theme
            && Math.Abs(slot.FramePoseHash - poseHash) < 0.002f)
        {
            return slot.FrameBitmap;
        }

        using var img = FrostedFolderRenderer.RenderLiveIconImage(px, slot.Cards, default, pose, theme);
        using var skBmp = SKBitmap.FromImage(img);
        if (skBmp == null) return null;

        var old = slot.FrameBitmap;
        slot.FrameBitmap = Avalonia.Media.Imaging.Bitmap.FromSkBitmap(skBmp);
        slot.FrameSize = px;
        slot.FrameTheme = theme;
        slot.FramePoseHash = poseHash;
        old?.Dispose();
        return slot.FrameBitmap;
    }

    /// <summary>
    /// Gets or renders the current 3D frosted PP folder frame for the active hovered entry.
    /// Reuses the cached bitmap when pose, size, and theme are unchanged.
    /// </summary>
    public Avalonia.Media.Imaging.Bitmap? GetFrameBitmap(int size, FolderPhotoCoverStyle style)
    {
        if (_activeCards == null || _activePath == null) return null;
        var px = Math.Clamp(size, 24, 256);
        var theme = FolderPhotoCoverStyles.IsPortfolio(style)
            ? FolderPhotoCoverStyles.ToFrostedTheme(style)
            : FrostedFolderTheme.Warm;
        var pose = _motion.Pose;
        var poseHash = pose.Folder * 1000f + pose.Card1 * 100f + pose.Card2 * 10f + pose.Card3 + pose.Flap * 0.1f;

        if (_frameBitmap != null
            && _frameSize == px
            && _frameTheme == theme
            && string.Equals(_framePath, _activePath, StringComparison.Ordinal)
            && Math.Abs(_framePoseHash - poseHash) < 0.002f)
        {
            return _frameBitmap;
        }

        using var img = FrostedFolderRenderer.RenderLiveIconImage(px, _activeCards, default, pose, theme);
        using var skBmp = SKBitmap.FromImage(img);
        if (skBmp == null) return null;

        var old = _frameBitmap;
        _frameBitmap = Avalonia.Media.Imaging.Bitmap.FromSkBitmap(skBmp);
        _frameSize = px;
        _frameTheme = theme;
        _framePath = _activePath;
        _framePoseHash = poseHash;
        old?.Dispose();
        return _frameBitmap;
    }

    /// <summary>
    /// Renders a fully expanded (pose = 1.0) unclipped 3D frosted PP folder frame into an oversized bleed bitmap.
    /// Uses real cards when provided; otherwise still draws the tilted back plate and open hinged flap cleanly.
    /// </summary>
    public static Avalonia.Media.Imaging.Bitmap? RenderExpandedPreviewBitmap(
        int iconPixels,
        IReadOnlyList<FrostedFolderCard>? cards,
        FolderPhotoCoverStyle style)
    {
        var px = Math.Clamp(iconPixels, 24, 256);
        var theme = FolderPhotoCoverStyles.IsPortfolio(style)
            ? FolderPhotoCoverStyles.ToFrostedTheme(style)
            : FrostedFolderTheme.Warm;
        var pose = new FrostedFolderPose(1f, 1f, 1f, 1f, 1f);
        using var img = FrostedFolderRenderer.RenderLiveIconImage(px, cards, default, pose, theme);
        using var skBmp = SKBitmap.FromImage(img);
        return skBmp == null ? null : Avalonia.Media.Imaging.Bitmap.FromSkBitmap(skBmp);
    }

    /// <summary>
    /// Returns a cached fully-expanded (pose = 1.0) unclipped preview bitmap for <paramref name="entry"/>,
    /// reusing cached real cards or scanning the folder when invoked for deterministic preview capture.
    /// </summary>
    public Avalonia.Media.Imaging.Bitmap? GetExpandedPreviewBitmap(
        FileSystemEntry entry,
        int size,
        FolderPhotoCoverStyle style)
    {
        if (_disposed || !entry.IsDirectory || entry.IsApplication) return null;
        var px = Math.Clamp(size, 24, 256);
        var theme = FolderPhotoCoverStyles.IsPortfolio(style)
            ? FolderPhotoCoverStyles.ToFrostedTheme(style)
            : FrostedFolderTheme.Warm;

        if (_previewBitmap != null
            && _previewSize == px
            && _previewTheme == theme
            && string.Equals(_previewPath, entry.FullPath, StringComparison.Ordinal))
        {
            return _previewBitmap;
        }

        IReadOnlyList<FrostedFolderCard>? cards = null;
        if (string.Equals(_activePath, entry.FullPath, StringComparison.Ordinal) && _activeCards != null)
        {
            cards = _activeCards;
        }
        else
        {
            var cachedIdx = _cardCache.FindIndex(item => string.Equals(item.Path, entry.FullPath, StringComparison.Ordinal));
            if (cachedIdx >= 0)
            {
                cards = _cardCache[cachedIdx].Cards;
            }
            else
            {
                cards = ScanDefaultCards(entry.FullPath, Math.Clamp(px, 64, 144), CancellationToken.None);
                InsertCache(entry.FullPath, cards);
            }
        }

        var next = RenderExpandedPreviewBitmap(px, cards, style);
        var old = _previewBitmap;
        _previewBitmap = next;
        _previewPath = entry.FullPath;
        _previewSize = px;
        _previewTheme = theme;
        old?.Dispose();
        return _previewBitmap;
    }

    public void Reset(bool clearCache = false)
    {
        _loadCts?.Cancel();
        _loadCts = null;
        _generation++;
        StopTimer();
        ClearClosingSlots();
        _motion.SetExpanded(false, snap: true);
        _activePath = null;
        _activeCards = null;
        _wantExpanded = false;
        InvalidateFrameBitmap();
        if (clearCache)
            ClearCardCache();
        _onFrame?.Invoke();
    }

    private void DemoteActiveToClosing()
    {
        if (_activePath == null || _activeCards == null || _motion.IsAtRest)
            return;

        for (var i = _closingSlots.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_closingSlots[i].Path, _activePath, StringComparison.Ordinal))
            {
                _closingSlots[i].DisposeBitmap();
                _closingSlots.RemoveAt(i);
            }
        }

        var closingMotion = _motion;
        closingMotion.SetExpanded(false, snap: false);
        _closingSlots.Add(new ClosingFolderState
        {
            Path = _activePath,
            Style = _activeStyle,
            Cards = _activeCards,
            Motion = closingMotion
        });
        while (_closingSlots.Count > MaxClosingSlots)
        {
            _closingSlots[0].DisposeBitmap();
            _closingSlots.RemoveAt(0);
        }
    }

    private void ClearClosingSlots()
    {
        for (var i = 0; i < _closingSlots.Count; i++)
            _closingSlots[i].DisposeBitmap();
        _closingSlots.Clear();
    }

    private bool IsCardListInUse(IReadOnlyList<FrostedFolderCard>? cards)
    {
        if (cards == null) return false;
        if (ReferenceEquals(cards, _activeCards)) return true;
        for (var i = 0; i < _closingSlots.Count; i++)
            if (ReferenceEquals(_closingSlots[i].Cards, cards)) return true;
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SvgIconCache.FolderStyleChanged -= OnFolderStyleChanged;
        _ownedPhotoCoverService?.ClearPortfolioCache();
        _ownedPhotoCoverService = null;
        _ownedPhotoCoverThumbService = null;
        Reset(clearCache: true);
    }

    private void OnFolderStyleChanged()
    {
        if (_disposed) return;
        _ownedPhotoCoverService?.ClearPortfolioCache();
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            Reset(clearCache: true);
        });
    }

    private FolderPhotoCoverService? GetPhotoCoverService()
    {
        if (PhotoCoverService != null) return PhotoCoverService;
        if (ThumbnailService == null) return null;
        if (_ownedPhotoCoverService == null || !ReferenceEquals(_ownedPhotoCoverThumbService, ThumbnailService))
        {
            _ownedPhotoCoverService?.ClearPortfolioCache();
            _ownedPhotoCoverThumbService = ThumbnailService;
            _ownedPhotoCoverService = new FolderPhotoCoverService(ThumbnailService);
        }
        return _ownedPhotoCoverService;
    }

    private void ClearCardCache()
    {
        foreach (var (_, cards) in _cardCache)
        {
            if (cards == null) continue;
            foreach (var c in cards) c.Image?.Dispose();
        }
        _cardCache.Clear();
    }

    private void InvalidateFrameBitmap()
    {
        var old = _frameBitmap;
        _frameBitmap = null;
        _framePoseHash = -1f;
        _framePath = null;
        old?.Dispose();

        var oldPreview = _previewBitmap;
        _previewBitmap = null;
        _previewPath = null;
        oldPreview?.Dispose();
    }

    private async Task LoadCardsAsync(FileSystemEntry entry, int pixelSize, FolderPhotoCoverStyle style, int gen)
    {
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        IReadOnlyList<FrostedFolderCard>? cards = null;
        try
        {
            if (CardsProvider != null)
            {
                cards = await CardsProvider(entry, pixelSize, cts.Token).ConfigureAwait(false);
            }
            else if (GetPhotoCoverService() is { } coverService)
            {
                cards = await coverService.LoadPortfolioCardsAsync(entry.FullPath, pixelSize, cts.Token).ConfigureAwait(false);
            }
            else
            {
                cards = await Task.Run(() => ScanDefaultCards(entry.FullPath, pixelSize, cts.Token), cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            cards = null;
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts)) _loadCts = null;
            cts.Dispose();
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
            {
                if (cards != null)
                    foreach (var c in cards) c.Image?.Dispose();
                return;
            }

            if (gen != _generation || !string.Equals(entry.FullPath, _activePath, StringComparison.Ordinal) || _activeStyle != style)
            {
                InsertCache(entry.FullPath, cards);
                return;
            }

            InsertCache(entry.FullPath, cards);
            if (cards == null || cards.Count == 0)
            {
                ClearActive();
                return;
            }

            _activeCards = cards;
            if (_wantExpanded) StartTransition(expanded: true);
            else ClearActive();
        });
    }

    private void InsertCache(string path, IReadOnlyList<FrostedFolderCard>? cards)
    {
        var existing = _cardCache.FindIndex(x => string.Equals(x.Path, path, StringComparison.Ordinal));
        if (existing >= 0)
        {
            var old = _cardCache[existing].Cards;
            _cardCache.RemoveAt(existing);
            if (old != null && !ReferenceEquals(old, cards) && !IsCardListInUse(old))
            {
                foreach (var c in old) c.Image?.Dispose();
            }
        }
        _cardCache.Insert(0, (path, cards));
        while (_cardCache.Count > CardCacheLimit)
        {
            var removed = _cardCache[^1];
            _cardCache.RemoveAt(_cardCache.Count - 1);
            if (removed.Cards != null && !IsCardListInUse(removed.Cards))
            {
                foreach (var c in removed.Cards) c.Image?.Dispose();
            }
        }
    }

    private static IReadOnlyList<FrostedFolderCard>? ScanDefaultCards(string folderPath, int pixelSize, CancellationToken ct)
    {
        if (!Directory.Exists(folderPath)) return null;
        List<string> images = [];
        var hasAnyChild = false;
        try
        {
            foreach (var file in Directory.EnumerateFiles(folderPath))
            {
                ct.ThrowIfCancellationRequested();
                hasAnyChild = true;
                var name = Path.GetFileName(file);
                if (name.StartsWith('.')) continue;
                var ext = Path.GetExtension(file);
                if (IsImageExtension(ext))
                {
                    images.Add(file);
                    if (images.Count >= 3) break;
                }
            }
            if (!hasAnyChild)
            {
                foreach (var _ in Directory.EnumerateDirectories(folderPath))
                {
                    hasAnyChild = true;
                    break;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }

        if (!hasAnyChild) return null;

        var cards = new List<FrostedFolderCard>(3);
        var decodeSize = Math.Clamp(pixelSize, 64, 144);
        foreach (var imgPath in images)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var stream = File.OpenRead(imgPath);
                using var codec = SKCodec.Create(stream);
                if (codec == null) continue;
                var info = codec.Info;
                var scale = Math.Min(1f, (float)decodeSize / Math.Max(1, Math.Max(info.Width, info.Height)));
                var tw = Math.Max(1, (int)(info.Width * scale));
                var th = Math.Max(1, (int)(info.Height * scale));
                using var bmp = new SKBitmap(new SKImageInfo(tw, th, SKColorType.Bgra8888, SKAlphaType.Premul));
                if (codec.GetPixels(bmp.Info, bmp.GetPixels()) == SKCodecResult.Success)
                {
                    var skImg = SKImage.FromBitmap(bmp);
                    if (skImg != null)
                        cards.Add(new FrostedFolderCard { Title = Path.GetFileName(imgPath), Image = skImg });
                }
            }
            catch { }
        }

        // Fill remaining slots up to 3 with subtle archival mount cards
        while (cards.Count < 3)
            cards.Add(FrostedFolderCard.CreateArchivalPlaceholder(cards.Count));

        return cards;
    }

    private static bool IsImageExtension(string ext)
    {
        if (string.IsNullOrEmpty(ext)) return false;
        foreach (var candidate in ImageExtensions)
            if (ext.Equals(candidate, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private void StartTransition(bool expanded)
    {
        _motion.SetExpanded(expanded, snap: false);
        EnsureAnimationRunning();
    }

    private void EnsureAnimationRunning()
    {
        StopTimer();
        _lastTickTimestamp = Stopwatch.GetTimestamp();
        if (ClockProvider?.Invoke() is { } clock)
        {
            _lastClockNow = clock.Now;
            _hasClockNow = true;
        }
        else
        {
            _hasClockNow = false;
        }
        ScheduleNextFrame(_generation);
    }

    private void ScheduleNextFrame(int gen)
    {
        if (_disposed || gen != _generation) return;
        if (ClockProvider?.Invoke() is { } clock)
        {
            _frameSubscription?.Dispose();
            _frameSubscription = clock.ScheduleFrame(() => OnTick(gen, useFrameClock: true));
            return;
        }
        if (_timer == null)
        {
            _timer = new Timer(_ =>
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() => OnTick(gen, useFrameClock: false));
            }, null, TimeSpan.FromMilliseconds(FallbackFrameIntervalMs), TimeSpan.FromMilliseconds(FallbackFrameIntervalMs));
        }
    }

    private void OnTick(int gen, bool useFrameClock)
    {
        if (_disposed || gen != _generation) return;
        if (useFrameClock)
            _frameSubscription = null;
        double dt;
        if (useFrameClock && ClockProvider?.Invoke() is { } clock)
        {
            var cur = clock.Now;
            dt = _hasClockNow ? Math.Max(0.5, (cur - _lastClockNow).TotalMilliseconds) : 8.0;
            _lastClockNow = cur;
            _hasClockNow = true;
        }
        else
        {
            var now = Stopwatch.GetTimestamp();
            dt = Math.Max(0.5, Stopwatch.GetElapsedTime(_lastTickTimestamp, now).TotalMilliseconds);
            _lastTickTimestamp = now;
        }
        Advance(dt);
        _onFrame?.Invoke();
        if ((_activePath == null || _motion.IsSettled) && _closingSlots.Count == 0)
        {
            StopTimer();
            return;
        }
        if (useFrameClock)
            ScheduleNextFrame(gen);
    }

    private void StopTimer()
    {
        var sub = _frameSubscription;
        _frameSubscription = null;
        sub?.Dispose();

        var t = _timer;
        _timer = null;
        t?.Dispose();
    }

    private void ClearActive(bool stopTimerIfIdle = true)
    {
        _activePath = null;
        _activeCards = null;
        _wantExpanded = false;
        InvalidateFrameBitmap();
        if (stopTimerIfIdle && _closingSlots.Count == 0)
            StopTimer();
        _onFrame?.Invoke();
    }

    /// <summary>
    /// Renders an animated 3D frosted PP folder frame driven by <see cref="FolderPose"/>.
    /// Delegates verbatim to <see cref="FrostedFolderRenderer.RenderIconImage"/>.
    /// </summary>
    public static SKImage RenderPoseImage(
        int size,
        IReadOnlyList<FrostedFolderCard>? cards,
        FolderPose pose,
        FrostedFolderTheme theme = FrostedFolderTheme.MacBlue)
        => FrostedFolderRenderer.RenderIconImage(
            size,
            cards,
            default,
            new FrostedFolderPose(pose.Folder, pose.Card1, pose.Card2, pose.Card3, pose.Flap),
            theme);
}
