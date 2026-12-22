using Avalonia;
using Avalonia.Media;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Controls;

/// <summary>
/// PP folder hover in grid, list, and tree views: only the hovered folder switches from its cached bitmap
/// to live drawing via the shared <see cref="PortfolioHoverController"/>, and returns to the bitmap once closed.
/// Selection and hover highlights keep the list's own styling.
/// </summary>
public sealed partial class FastFileList
{
    private readonly PortfolioHoverController _portfolioHover = new();
    private bool _deferPortfolioIcon;
    private (FileSystemEntry Entry, Rect Bounds)? _deferredPortfolioIcon;

    internal Func<FileSystemEntry, int, CancellationToken, Task<IReadOnlyList<FrostedFolderCard>?>>? PortfolioCardsProvider
    {
        get => _portfolioHover.CardsProvider;
        set { _portfolioHover.CardsProvider = value; ResetPortfolioHover(); ScheduleVisibleUpdate(); }
    }

    internal bool IsPortfolioHoverExpanded => _portfolioHover.IsExpanded;

    // Keep FolderCoversEnabled unchanged for list/tree settings semantics while still loading PP folder cards.
    private bool ShouldLoadFolderCovers => (IsGrid && _folderCoversEnabled)
        || (!IsGrid && FolderPhotoCoverStyles.IsPortfolio(FolderIconStyle) && PortfolioCardsProvider != null
            && !NameOnly && DetailTextProvider == null);

    private bool IsPortfolioLive(FileSystemEntry entry)
        => !IsLayoutMorphActive && !_isSizing && _portfolioHover.IsLive(this, entry);

    private FileSystemEntry? PortfolioHoverTarget()
    {
        if (IsLoading || IsLayoutMorphActive || _isSizing || DetailIcon != null || NameOnly || DetailTextProvider != null
            || PortfolioCardsProvider == null || !FolderPhotoCoverStyles.IsPortfolio(FolderIconStyle)
            || _pointerPosition is not { } point)
            return null;
        var index = RowIndexAt(point);
        if (index < 0) return null;
        var targetBounds = IsGrid
            ? (IsCardGrid ? CardBounds(index) : GridIconTargetBounds(index))
            : RowBounds(index);
        if (!targetBounds.Contains(point)) return null;
        var entry = _rows[index];
        return entry.IsDirectory ? entry : null;
    }

    private void UpdatePortfolioHover()
    {
        var scale = _topLevel?.RenderScaling ?? 1;
        var pixels = IsGrid ? GetGridThumbnailPixelSize(scale) : FileThumbnailSizing.GetPixelSize(18, scale);
        _portfolioHover.Update(this, FolderIconStyle, PortfolioHoverTarget(), pixels);
    }

    internal static int ComputeGridThumbnailPixelSize(int gridIconSize, bool isCardGrid, double scale)
        => isCardGrid || gridIconSize > 128
            ? FileThumbnailSizing.GetGridThumbnailPixelSize(gridIconSize, scale, isCardGrid)
            : FileThumbnailSizing.GetPixelSize(gridIconSize, scale);

    private int GetGridThumbnailPixelSize(double scale)
        => ComputeGridThumbnailPixelSize(GridIconSize, IsCardGrid, scale);

    private void ResetPortfolioHover()
    {
        _deferredPortfolioIcon = null;
        _portfolioHover.Reset();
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
        => !IsLayoutMorphActive && !_isSizing && _portfolioHover.TryDraw(context, this, entry, bounds, FolderIconStyle);
}
