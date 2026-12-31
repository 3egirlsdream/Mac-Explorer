using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Avalonia.Platform.Storage;

public interface IStorageItem : IDisposable
{
    string Name { get; }
    Uri Path { get; }
    string? TryGetLocalPath() => Path.IsFile ? Path.LocalPath : Path.OriginalString;
    Task DeleteAsync() => Task.CompletedTask;
}

public interface IStorageFile : IStorageItem { }
public interface IStorageFolder : IStorageItem { }

public sealed class LocalStorageFile(string localPath) : IStorageFile
{
    public string Name => System.IO.Path.GetFileName(localPath);
    public Uri Path { get; } = new Uri(System.IO.Path.GetFullPath(localPath));
    public string? TryGetLocalPath() => localPath;
    public void Dispose() { }
}

public sealed class LocalStorageFolder(string localPath) : IStorageFolder
{
    public string Name => System.IO.Path.GetFileName(localPath.TrimEnd('/', '\\'));
    public Uri Path { get; } = new Uri(System.IO.Path.GetFullPath(localPath));
    public string? TryGetLocalPath() => localPath;
    public void Dispose() { }
}

public sealed class FilePickerFileType(string name)
{
    public string Name { get; } = name;
    public IReadOnlyList<string>? Patterns { get; set; }
    public IReadOnlyList<string>? AppleUniformTypeIdentifiers { get; set; }
    public IReadOnlyList<string>? MimeTypes { get; set; }
}

public sealed class FilePickerOpenOptions
{
    public string? Title { get; set; }
    public bool AllowMultiple { get; set; }
    public IReadOnlyList<FilePickerFileType>? FileTypeFilter { get; set; }
    public IStorageFolder? SuggestedStartLocation { get; set; }
}

public sealed class FolderPickerOpenOptions
{
    public string? Title { get; set; }
    public bool AllowMultiple { get; set; }
    public IStorageFolder? SuggestedStartLocation { get; set; }
}

public sealed class FilePickerSaveOptions
{
    public string? Title { get; set; }
    public string? SuggestedFileName { get; set; }
    public string? DefaultExtension { get; set; }
    public IReadOnlyList<FilePickerFileType>? FileTypeChoices { get; set; }
    public IStorageFolder? SuggestedStartLocation { get; set; }
    public bool? ShowOverwritePrompt { get; set; }
}

public interface IStorageProvider
{
    bool CanOpen { get; }
    bool CanSave { get; }
    bool CanPickFolder { get; }
    Task<IReadOnlyList<IStorageFile>> OpenFilePickerAsync(FilePickerOpenOptions options);
    Task<IStorageFile?> SaveFilePickerAsync(FilePickerSaveOptions options);
    Task<IReadOnlyList<IStorageFolder>> OpenFolderPickerAsync(FolderPickerOpenOptions options);
    Task<IStorageFolder?> TryGetFolderFromPathAsync(Uri folderPath);
    Task<IStorageFile?> TryGetFileFromPathAsync(Uri filePath);
}

public static class AwHostBridge
{
    public static AwAUI.UI.Window? MainWindow { get; set; }
    public static AwAUI.Platform.StorageProvider? StorageProvider =>
        MainWindow?.StorageProvider;
}

public sealed class AwStorageProviderAdapter(AwAUI.Platform.StorageProvider inner) : IStorageProvider
{
    public bool CanOpen => inner.IsSupported;
    public bool CanSave => inner.IsSupported;
    public bool CanPickFolder => inner.IsSupported;

    public async Task<IReadOnlyList<IStorageFile>> OpenFilePickerAsync(FilePickerOpenOptions options)
    {
        var awOpts = new AwAUI.Platform.FilePickerOptions
        {
            Title = options.Title,
            AllowMultiple = options.AllowMultiple
        };
        CopyFileTypes(options.FileTypeFilter, awOpts.FileTypes);
        // Note: AwAUI.Platform.FilePickerOptions (0.3.32) does not expose SuggestedStartLocation.
        var picked = await inner.PickFilesAsync(awOpts);
        if (!picked.IsOk) return [];
        return picked.Value
            .Select(f => f.Path)
            .Where(p => !string.IsNullOrEmpty(p))
            .Select(p => (IStorageFile)new LocalStorageFile(p))
            .ToArray();
    }

    public async Task<IStorageFile?> SaveFilePickerAsync(FilePickerSaveOptions options)
    {
        var awOpts = new AwAUI.Platform.FilePickerOptions
        {
            Title = options.Title,
            SuggestedFileName = options.SuggestedFileName,
            DefaultExtension = options.DefaultExtension
        };
        CopyFileTypes(options.FileTypeChoices, awOpts.FileTypes);
        // Note: AwAUI.Platform.FilePickerOptions (0.3.32) does not expose SuggestedStartLocation or ShowOverwritePrompt.
        var saved = await inner.PickSaveFileAsync(awOpts);
        var path = saved.IsOk ? saved.Value.Path : null;
        return string.IsNullOrEmpty(path) ? null : new LocalStorageFile(path);
    }

    public async Task<IReadOnlyList<IStorageFolder>> OpenFolderPickerAsync(FolderPickerOpenOptions options)
    {
        var awOpts = new AwAUI.Platform.FilePickerOptions
        {
            Title = options.Title,
            AllowMultiple = options.AllowMultiple
        };
        // Note: AwAUI.Platform.StorageProvider.PickFolderAsync (0.3.32) returns a single StorageFolder.
        var folder = await inner.PickFolderAsync(awOpts);
        var path = folder.IsOk ? folder.Value.Path : null;
        return string.IsNullOrEmpty(path) ? [] : [new LocalStorageFolder(path)];
    }

    private static void CopyFileTypes(
        IReadOnlyList<FilePickerFileType>? source,
        IList<AwAUI.Platform.FilePickerFileType> target)
    {
        if (source is not { Count: > 0 }) return;
        foreach (var f in source)
        {
            var mapped = new AwAUI.Platform.FilePickerFileType(f.Name);
            if (f.Patterns != null)
            {
                foreach (var p in f.Patterns) mapped.Patterns.Add(p);
            }
            if (f.MimeTypes != null)
            {
                foreach (var m in f.MimeTypes) mapped.MimeTypes.Add(m);
            }
            if (f.AppleUniformTypeIdentifiers != null)
            {
                foreach (var uti in f.AppleUniformTypeIdentifiers) mapped.AppleUniformTypeIdentifiers.Add(uti);
            }
            target.Add(mapped);
        }
    }

    public Task<IStorageFolder?> TryGetFolderFromPathAsync(Uri folderPath)
    {
        var path = folderPath.IsFile ? folderPath.LocalPath : folderPath.OriginalString;
        return Task.FromResult<IStorageFolder?>(System.IO.Directory.Exists(path) ? new LocalStorageFolder(path) : null);
    }

    public Task<IStorageFile?> TryGetFileFromPathAsync(Uri filePath)
    {
        var path = filePath.IsFile ? filePath.LocalPath : filePath.OriginalString;
        return Task.FromResult<IStorageFile?>(System.IO.File.Exists(path) ? new LocalStorageFile(path) : null);
    }
}

public static class StorageProviderExtensions
{
    public static string? TryGetLocalPath(this IStorageItem item) => item.TryGetLocalPath();

    public static async Task<IReadOnlyList<IStorageFolder>> OpenAuthorizedFolderPickerAsync(
        this IStorageProvider provider, FolderPickerOpenOptions options)
    {
        var folders = await provider.OpenFolderPickerAsync(options);
        foreach (var folder in folders)
            RememberItem(folder);
        return folders;
    }

    public static async Task<IReadOnlyList<IStorageFile>> OpenAuthorizedFilePickerAsync(
        this IStorageProvider provider, FilePickerOpenOptions options)
    {
        var files = await provider.OpenFilePickerAsync(options);
        foreach (var file in files)
            RememberItem(file);
        return files;
    }

    public static async Task<IStorageFile?> SaveAuthorizedFilePickerAsync(
        this IStorageProvider provider, FilePickerSaveOptions options)
    {
        var file = await provider.SaveFilePickerAsync(options);
        if (file != null)
            RememberItem(file);
        return file;
    }

    private static void RememberItem(IStorageItem item)
    {
        if (item.Path is { IsFile: true } uri && !string.IsNullOrWhiteSpace(uri.LocalPath))
            MacExplorer.Services.DirectoryAccess.Current.RememberSelection(uri.LocalPath);
    }
}
