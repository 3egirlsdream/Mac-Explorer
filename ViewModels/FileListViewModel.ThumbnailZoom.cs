using System.Globalization;
using MacExplorer.Models;
using MacExplorer.Services;

namespace MacExplorer.ViewModels;

public partial class FileListViewModel
{
    private const string ThumbnailZoomSetting = "file_list_thumbnail_zoom";
    private const string GridLayoutStyleSetting = "file_list_grid_layout";
    private const string GridDensitySetting = "file_list_grid_density";
    private int? _gridThumbnailSize;
    private GridLayoutStyle? _gridLayoutStyle;
    private GridDensity? _gridDensity;

    public int GridThumbnailSize => _gridThumbnailSize ??= ReadGridThumbnailSize();
    public int ThumbnailZoomLevel => FileThumbnailSizing.NearestGridLevel(GridThumbnailSize);
    public GridLayoutStyle GridLayoutStyle => _gridLayoutStyle ??= ReadGridLayoutStyle();
    public GridDensity GridDensity => _gridDensity ??= ReadGridDensity();
    public bool IsGalleryMode => ViewMode == ViewMode.Gallery && !IsBrowseOnly;

    private int ReadGridThumbnailSize()
    {
        var raw = _settingsService?.Get(ThumbnailZoomSetting, FileThumbnailSizing.DefaultGridSize)
            ?? FileThumbnailSizing.DefaultGridSize;
        return FileThumbnailSizing.NormalizeGridSize(raw);
    }

    private GridLayoutStyle ReadGridLayoutStyle()
    {
        if (_directoryPreferences != null) return ReadGlobalDirectoryDefaults().GridLayoutStyle;
        var raw = _settingsService?.Get(GridLayoutStyleSetting, (int)GridLayoutStyle.Standard) ?? 0;
        return Enum.IsDefined((GridLayoutStyle)raw) ? (GridLayoutStyle)raw : GridLayoutStyle.Standard;
    }

    private GridDensity ReadGridDensity()
    {
        if (_directoryPreferences != null) return ReadGlobalDirectoryDefaults().GridDensity;
        var raw = _settingsService?.Get(GridDensitySetting, (int)GridDensity.UltraCompact) ?? 0;
        return Enum.IsDefined((GridDensity)raw) ? (GridDensity)raw : GridDensity.UltraCompact;
    }

    internal void SetThumbnailZoomLevel(int level)
    {
        level = Math.Clamp(level, 0, FileThumbnailSizing.LargestGridLevel);
        CommitGridThumbnailSize(FileThumbnailSizing.GetGridSize(level));
    }

    internal void PreviewGridThumbnailSize(int size)
    {
        if (ViewMode != ViewMode.Grid || IsBrowseOnly) return;
        size = Math.Clamp(size, FileThumbnailSizing.MinGridSize, FileThumbnailSizing.MaxGridSize);
        if (size == GridThumbnailSize) return;
        _gridThumbnailSize = size;
        OnPropertyChanged(nameof(GridThumbnailSize));
        OnPropertyChanged(nameof(ThumbnailZoomLevel));
    }

    internal void CommitGridThumbnailSize(int size)
    {
        if (ViewMode != ViewMode.Grid || IsBrowseOnly) return;
        size = Math.Clamp(size, FileThumbnailSizing.MinGridSize, FileThumbnailSizing.MaxGridSize);
        var changed = size != GridThumbnailSize;
        _gridThumbnailSize = size;
        _settingsService?.SetDeferred(ThumbnailZoomSetting, size.ToString(CultureInfo.InvariantCulture));
        if (changed)
        {
            OnPropertyChanged(nameof(GridThumbnailSize));
            OnPropertyChanged(nameof(ThumbnailZoomLevel));
        }
    }

    internal void SetGridLayoutStyle(GridLayoutStyle style)
    {
        if (!Enum.IsDefined(style) || style == GridLayoutStyle) return;
        _gridLayoutStyle = style;
        OnPropertyChanged(nameof(GridLayoutStyle));
        if (_restoringDirectoryPreferences) return;
        if (_directoryPreferences == null)
            _settingsService?.SetDeferred(GridLayoutStyleSetting, ((int)style).ToString(CultureInfo.InvariantCulture));
        else if (!TrySyncGlobalDirectoryDefault(nameof(GridLayoutStyle)))
            SaveDirectoryPreferences();
    }

    internal void SetGridDensity(GridDensity density)
    {
        if (!Enum.IsDefined(density) || density == GridDensity) return;
        _gridDensity = density;
        OnPropertyChanged(nameof(GridDensity));
        if (_restoringDirectoryPreferences) return;
        if (_directoryPreferences == null)
            _settingsService?.SetDeferred(GridDensitySetting, ((int)density).ToString(CultureInfo.InvariantCulture));
        else if (!TrySyncGlobalDirectoryDefault(nameof(GridDensity)))
            SaveDirectoryPreferences();
    }
}
