using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MacExplorer.Models;

public class FileSystemEntry : INotifyPropertyChanged
{
    private const int IconDisplayNameMaxLength = 28;

    private string _iconKey = "file-generic";
    private string? _iconUrl;
    private string? _thumbnailUrl;
    private bool _isCut;
    private bool _isSelected;
    private GitFileStatus _gitStatus;
    private bool _hasGitChanges;
    private string? _pluginBadgeText;
    private string? _pluginBadgeColor;
    private string? _pluginBadgeTooltip;

    public string FullPath { get; init; } = string.Empty;
    internal string? ArchiveThumbnailVersion { get; init; }
    public string Name { get; init; } = string.Empty;
    public bool IsDirectory { get; init; }
    // Preserve physical directory semantics for recursive copy/delete operations.
    internal DirectoryPackage? Package { get; set; }
    public bool IsApplication => Package != null ? Package.ApplicationPath != null : IsDirectory && !IsVirtual && Path.IsPathRooted(FullPath)
        && Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase);
    public bool IsFolder => IsDirectory && !IsApplication;
    public long Size { get => Package?.ApplicationPath != null ? Package.ApplicationSize : field; init; }
    public DateTime LastModified { get; init; }
    public DateTime Created { get; init; }
    public string Extension { get; init; } = string.Empty;
    public IReadOnlyList<DocumentMatch> SearchMatches { get; init; } = [];
    public bool IsHidden { get; init; }
    public bool IsSymbolicLink { get; init; }
    public bool IsReadable { get; init; } = true;
    public bool IsWritable { get; init; } = true;
    public string IconKey { get => Package?.IconKey ?? _iconKey; init => _iconKey = value; }
    public string? IconUrl
    {
        get => _iconUrl;
        set
        {
            if (!SetField(ref _iconUrl, value)) return;
            RaiseIconBindingChanged();
        }
    }

    public string? ThumbnailUrl
    {
        get => _thumbnailUrl;
        set
        {
            if (!SetField(ref _thumbnailUrl, value)) return;
            GeneratedThumbnailPixelSize = 0;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(GridIconSource)));
        }
    }

    internal int GeneratedThumbnailPixelSize { get; set; }

    public bool IsCut
    {
        get => _isCut;
        set => SetField(ref _isCut, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetField(ref _isSelected, value);
    }

    // Virtual folder properties for AI view entries
    public bool IsVirtual { get; init; }
    public string? VirtualFolderType { get; init; }
    public string? VirtualFolderKey { get; init; }
    public int VirtualItemCount { get; init; }
    public string? GitRepoRoot { get; set; }
    public GitFileStatus GitStatus
    {
        get => _gitStatus;
        set
        {
            if (!SetField(ref _gitStatus, value)) return;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasGitBadge)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(GitBadgeText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(GitBadgeColor)));
        }
    }

    public bool HasGitChanges
    {
        get => _hasGitChanges;
        set
        {
            if (!SetField(ref _hasGitChanges, value)) return;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasGitBadge)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasStatusBadge)));
        }
    }

    public string? PluginBadgeText
    {
        get => _pluginBadgeText;
        set
        {
            if (!SetField(ref _pluginBadgeText, value)) return;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasStatusBadge)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusBadgeText)));
        }
    }

    public string? PluginBadgeColor
    {
        get => _pluginBadgeColor;
        set
        {
            if (!SetField(ref _pluginBadgeColor, value)) return;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusBadgeColor)));
        }
    }

    public string? PluginBadgeTooltip
    {
        get => _pluginBadgeTooltip;
        set => SetField(ref _pluginBadgeTooltip, value);
    }

    // Value descriptors keep icon invalidation independent of selection, cut and Git
    // notifications. These properties perform no I/O and do not own UI resources.
    public FileIconSource DetailsIconSource => CreateIconSource(IconUrl);
    public FileIconSource GridIconSource => CreateIconSource(string.IsNullOrWhiteSpace(ThumbnailUrl) ? IconUrl : ThumbnailUrl);

    private FileIconSource CreateIconSource(string? cachedPath)
    {
        if (IsApplication)
            return new("app-bundle", Extension, false, cachedPath);
        if (IsVirtual)
            return new(IconKey, Extension, IsDirectory, cachedPath);

        var extension = Extension.Length == 0 ? Path.GetExtension(Name) : Extension;
        if (IsDirectory && Package?.IsPackage != false && Path.IsPathRooted(FullPath)
            && Services.Impl.FileKindNames.GetPackageIconKey(extension.ToLowerInvariant()) is { } packageKey)
            return new(packageKey, extension, false, cachedPath);

        var iconKey = !IsDirectory && IconKey is "file" or "file-generic"
            ? Services.Impl.FileIconResolver.ResolveIconKey(extension, Name)
            : IconKey;
        return new(iconKey, extension, IsDirectory, cachedPath);
    }
    public string ModifiedText => LastModified.ToString("g", Services.Impl.LocalizationService.Current?.Culture
        ?? System.Globalization.CultureInfo.GetCultureInfo("zh-CN"));

    public void RefreshLocalizedText()
    {
        foreach (var property in new[] { nameof(ModifiedText), nameof(FormattedSize), nameof(KindText), nameof(VirtualCountText) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }

    private bool HidesDisplayNameExtension => IsApplication || IconKey == "app-bundle";
    public string DisplayName => HidesDisplayNameExtension ? Path.GetFileNameWithoutExtension(Name) : Name;
    internal ReadOnlySpan<char> DisplayNameSpan => HidesDisplayNameExtension
        ? Path.GetFileNameWithoutExtension(Name.AsSpan()) : Name.AsSpan();
    public string IconDisplayName => AbbreviateForIconView(DisplayName);
    public string FormattedSize => IsVirtual ? Services.Impl.LocalizationText.Get("{0} 项", VirtualItemCount) : FormatSize(Size, IsDirectory);
    public string KindText => IsVirtual ? VirtualFolderType switch
    {
        "face" => Services.Impl.LocalizationText.Get("人物"),
        "scene" => Services.Impl.LocalizationText.Get("场景"),
        "object" => Services.Impl.LocalizationText.Get("物品"),
        "animal" => Services.Impl.LocalizationText.Get("动物"),
        "location" => Services.Impl.LocalizationText.Get("地点"),
        "date" => Services.Impl.LocalizationText.Get("日期"),
        _ => Services.Impl.LocalizationText.Get("AI 分类")
    } : Services.Impl.FileKindNames.Get(this);
    public string VirtualCountText => IsVirtual ? Services.Impl.LocalizationText.Get("{0} 张照片", VirtualItemCount) : string.Empty;
    public bool HasGitBadge => GitStatus is not GitFileStatus.None and not GitFileStatus.Ignored
                               || IsDirectory && HasGitChanges;
    public bool HasStatusBadge => HasGitBadge || !string.IsNullOrEmpty(_pluginBadgeText);
    public string StatusBadgeText => HasGitBadge ? GitBadgeText : (_pluginBadgeText ?? string.Empty);
    public string StatusBadgeColor => HasGitBadge ? GitBadgeColor : (!string.IsNullOrEmpty(_pluginBadgeColor) ? _pluginBadgeColor : "#E2B714");
    public string GitBadgeText => GitStatus switch
    {
        GitFileStatus.Modified or GitFileStatus.Staged => "M",
        GitFileStatus.Added => "A",
        GitFileStatus.Deleted => "D",
        GitFileStatus.Renamed => "R",
        GitFileStatus.Untracked => "?",
        GitFileStatus.Conflicted => "!",
        _ => string.Empty
    };
    public string GitBadgeColor => GitStatus switch
    {
        GitFileStatus.Staged or GitFileStatus.Added or GitFileStatus.Unmodified => "#4CAF50",
        GitFileStatus.Deleted => "#F44336",
        GitFileStatus.Renamed => "#2196F3",
        GitFileStatus.Untracked => "#9E9E9E",
        GitFileStatus.Conflicted => "#FF5722",
        _ => "#E2B714"
    };

    internal void MeasureRetainedFields(Services.RetainedStateSize size, int depth)
    {
        size.AddScalars(15, depth); // Flags, sizes, dates, Git status and the virtual item count.
        size.Visit(_iconKey, depth);
        size.Visit(_iconUrl, depth);
        size.Visit(_thumbnailUrl, depth);
        size.Visit(FullPath, depth);
        size.Visit(ArchiveThumbnailVersion, depth);
        size.Visit(Name, depth);
        size.Visit(Extension, depth);
        size.Visit(Package, depth);
        size.Visit(SearchMatches, depth);
        size.Visit(VirtualFolderType, depth);
        size.Visit(VirtualFolderKey, depth);
        size.Visit(GitRepoRoot, depth);
        size.Visit(PropertyChanged, depth);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Invalidates only icon bindings after an asynchronous cache fill. Kept as a
    /// compatibility entry point for the existing native application-icon service.
    /// </summary>
    public void RaiseIconBindingChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DetailsIconSource)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(GridIconSource)));
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }

    internal static string FormatSize(long bytes, bool isDirectory = false)
    {
        if (bytes <= 0) return isDirectory ? "--" : "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int order = 0;
        double size = bytes;
        while (size >= 1024 && order < units.Length - 1)
        {
            order++;
            size /= 1024;
        }
        return size.ToString("0.##", Services.Impl.LocalizationService.Current?.Culture ?? System.Globalization.CultureInfo.GetCultureInfo("zh-CN")) + " " + units[order];
    }

    private static string AbbreviateForIconView(string name)
    {
        if (name.Length <= IconDisplayNameMaxLength) return name;

        var extensionStart = name.LastIndexOf('.');
        var extensionLength = name.Length - extensionStart - 1;
        var suffixLength = extensionStart > 0 && extensionLength is > 0 and <= 6
            ? extensionLength
            : (IconDisplayNameMaxLength - 1) / 2;
        var prefixLength = IconDisplayNameMaxLength - suffixLength - 1;

        return $"{name[..prefixLength]}…{name[^suffixLength..]}";
    }
}
