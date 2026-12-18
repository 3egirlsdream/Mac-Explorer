using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Controls;

/// <summary>
/// PP folder hover in grid view: only the hovered folder switches from its cached bitmap to live drawing,
/// opens with the shared <see cref="FrostedFolderControl.HoverMotion"/>, and returns to the bitmap once closed.
/// Selection and hover highlights keep the list's own styling.
/// </summary>
public sealed partial class FastFileList
{
    private const int PortfolioCardCacheLimit = 6;

    private readonly FrostedFolderControl.HoverMotion _portfolioMotion = new();
    // Recently loaded cards keep re-hovering instant; a null value marks folders without the PP icon.
    private readonly List<(string Path, IReadOnlyList<FrostedFolderCard>? Cards)> _portfolioCardCache = [];
    private string? _portfolioPath;
    private IReadOnlyList<FrostedFolderCard>? _portfolioCards;
    private CancellationTokenSource? _portfolioLoad;
    private bool _portfolioFramePending;
    private int _portfolioFrameGeneration;
    private TimeSpan? _portfolioLastFrame;
    private bool _deferPortfolioIcon;
    private (FileSystemEntry Entry, Rect Bounds)? _deferredPortfolioIcon;

    private Func<FileSystemEntry, int, CancellationToken, Task<IReadOnlyList<FrostedFolderCard>?>>? _portfolioCardsProvider;

    internal Func<FileSystemEntry, int, CancellationToken, Task<IReadOnlyList<FrostedFolderCard>?>>? PortfolioCardsProvider
    {
        get => _portfolioCardsProvider;
        set { _portfolioCardsProvider = value; ResetPortfolioHover(); }
    }

    internal bool IsPortfolioHoverExpanded => _portfolioPath != null && _portfolioMotion.IsExpanded;

    private bool IsPortfolioLive(FileSystemEntry entry)
        => IsGrid && !IsLayoutMorphActive && !_isSizing && _portfolioCards != null && entry.FullPath == _portfolioPath;

    private FileSystemEntry? PortfolioHoverTarget()
    {
        if (!IsGrid || IsLoading || IsLayoutMorphActive || _isSizing || DetailIcon != null || PortfolioCardsProvider == null
            || FolderIconStyle != FolderPhotoCoverStyle.Portfolio || _pointerPosition is not { } point) return null;
        var index = RowIndexAt(point);
        if (index < 0) return null;
        var targetBounds = IsCardGrid ? CardBounds(index) : GridIconTargetBounds(index);
        if (!targetBounds.Contains(point)) return null;
        var entry = _rows[index];
        return entry.IsDirectory ? entry : null;
    }

    private void UpdatePortfolioHover()
    {
        var target = PortfolioHoverTarget();
        if (target == null)
        {
            if (_portfolioPath == null) return;
            _portfolioLoad?.Cancel();
            if (_portfolioMotion.IsExpanded) AnimatePortfolio(expanded: false);
            else if (_portfolioMotion.IsSettled) ClearPortfolioPath();
            return;
        }
        if (target.FullPath == _portfolioPath)
        {
            if (_portfolioCards != null && !_portfolioMotion.IsExpanded) AnimatePortfolio(expanded: true);
            return;
        }

        // Moving to another folder hands the live drawing over immediately; the previous one returns to its bitmap.
        _portfolioLoad?.Cancel();
        _portfolioMotion.SetExpanded(false, snap: true);
        _portfolioPath = target.FullPath;
        _portfolioCards = null;
        var cached = _portfolioCardCache.FindIndex(item => item.Path == target.FullPath);
        if (cached >= 0)
        {
            _portfolioCards = _portfolioCardCache[cached].Cards;
            if (_portfolioCards != null) AnimatePortfolio(expanded: true);
            InvalidateVisual();
            return;
        }
        _ = LoadPortfolioCardsAsync(target);
        InvalidateVisual();
    }

    internal static int ComputeGridThumbnailPixelSize(int gridIconSize, bool isCardGrid, double scale)
        => isCardGrid || gridIconSize > 128
            ? FileThumbnailSizing.GetGridThumbnailPixelSize(gridIconSize, scale, isCardGrid)
            : FileThumbnailSizing.GetPixelSize(gridIconSize, scale);

    private int GetGridThumbnailPixelSize(double scale)
        => ComputeGridThumbnailPixelSize(GridIconSize, IsCardGrid, scale);

    private async Task LoadPortfolioCardsAsync(FileSystemEntry entry)
    {
        var load = _portfolioLoad = new CancellationTokenSource();
        IReadOnlyList<FrostedFolderCard>? cards;
        try
        {
            var scale = _topLevel?.RenderScaling ?? 1;
            var pixels = GetGridThumbnailPixelSize(scale);
            cards = await PortfolioCardsProvider!(entry, pixels, load.Token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception)
        {
            if (entry.FullPath == _portfolioPath) ClearPortfolioPath();
            return;
        }
        finally { if (ReferenceEquals(_portfolioLoad, load)) _portfolioLoad = null; load.Dispose(); }

        _portfolioCardCache.RemoveAll(item => item.Path == entry.FullPath);
        _portfolioCardCache.Insert(0, (entry.FullPath, cards));
        if (_portfolioCardCache.Count > PortfolioCardCacheLimit) _portfolioCardCache.RemoveAt(_portfolioCardCache.Count - 1);
        if (entry.FullPath != _portfolioPath || cards == null) return;
        _portfolioCards = cards;
        if (PortfolioHoverTarget()?.FullPath == entry.FullPath) AnimatePortfolio(expanded: true);
        else ClearPortfolioPath();
    }

    private void AnimatePortfolio(bool expanded)
    {
        var snap = !ViewMotion.ShouldAnimate(this) || _topLevel == null;
        _portfolioMotion.SetExpanded(expanded, snap);
        if (snap)
        {
            if (!expanded) ClearPortfolioPath();
            InvalidateVisual();
            return;
        }
        RequestPortfolioFrame();
    }

    private void RequestPortfolioFrame()
    {
        if (_portfolioFramePending || _topLevel is not { } topLevel) return;
        _portfolioFramePending = true;
        var generation = _portfolioFrameGeneration;
        topLevel.RequestAnimationFrame(time =>
        {
            if (generation != _portfolioFrameGeneration) return;
            _portfolioFramePending = false;
            var dt = _portfolioLastFrame is { } previous && time > previous
                ? Math.Clamp((time - previous).TotalMilliseconds, 0.5, 50) : 16.666;
            _portfolioLastFrame = time;
            _portfolioMotion.Advance(dt);
            InvalidateVisual();
            if (!_portfolioMotion.IsSettled) RequestPortfolioFrame();
            else
            {
                _portfolioLastFrame = null;
                if (!_portfolioMotion.IsExpanded) ClearPortfolioPath();
            }
        });
    }

    private void ClearPortfolioPath()
    {
        _portfolioPath = null;
        _portfolioCards = null;
        InvalidateVisual();
    }

    private void ResetPortfolioHover()
    {
        _portfolioLoad?.Cancel();
        _portfolioLoad = null;
        _portfolioFrameGeneration++;
        _portfolioFramePending = false;
        _portfolioLastFrame = null;
        _portfolioMotion.SetExpanded(false, snap: true);
        _portfolioCardCache.Clear();
        _portfolioPath = null;
        _portfolioCards = null;
        InvalidateVisual();
    }

    /// <summary>Returns true when the hovered folder is deferred so its fanned cards paint above neighbouring cells.</summary>
    private bool TryDeferPortfolioIcon(FileSystemEntry entry, Rect bounds)
    {
        if (!_deferPortfolioIcon || !IsPortfolioLive(entry)) return false;
        _deferredPortfolioIcon = (entry, bounds);
        return true;
    }

    private void DrawDeferredPortfolioIcon(DrawingContext context)
    {
        _deferPortfolioIcon = false;
        if (_deferredPortfolioIcon is not var (entry, bounds)) return;
        _deferredPortfolioIcon = null;
        using var opacity = context.PushOpacity(entry.IsCut ? 0.45 : 1);
        DrawIcon(context, entry, bounds);
    }

    private bool TryDrawPortfolioLive(DrawingContext context, FileSystemEntry entry, Rect bounds)
    {
        if (!IsPortfolioLive(entry)) return false;
        context.Custom(FrostedFolderControl.CreateIconDrawOperation(bounds, _portfolioCards, _portfolioMotion.Pose));
        return true;
    }
}
