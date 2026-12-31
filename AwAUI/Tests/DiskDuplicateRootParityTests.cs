using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Services;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "Sidebar")]
public sealed class DiskDuplicateRootParityTests
{
    [Fact]
    public void RefreshLocalDiskTreeItems_DuplicateSystemRoot_RepairsStateAndKeepsFirstItem()
    {
        using var viewModel = CreateViewModel();
        var systemRoot = SystemRoot();
        var original = viewModel.LocalDiskTreeItems.Single(
            item => PlatformPath.PathsEqual(item.Path, systemRoot));
        original.IsExpanded = true;

        viewModel.LocalDiskTreeItems.Add(new SidebarDiskTreeItem
        {
            Path = systemRoot,
            DisplayName = "Duplicate system root",
            IsSystemDisk = true
        });

        viewModel.RefreshLocalDiskTreeItems();

        var repaired = Assert.Single(viewModel.LocalDiskTreeItems);
        Assert.Same(original, repaired);
        Assert.True(repaired.IsExpanded);
        Assert.Same(original, viewModel.SystemDiskTreeItem);
    }

    [Fact]
    public void RefreshLocalDiskTreeItems_DuplicateLocalVolumePaths_KeepsFirstAndRemainsStable()
    {
        using var viewModel = CreateViewModel();
        var systemRoot = SystemRoot();
        var duplicateRoot = OperatingSystem.IsWindows() ? @"D:\" : "/Volumes/Round91DuplicateRoot";
        var duplicateAlias = OperatingSystem.IsWindows() ? @"d:\" : "/Volumes/Round91DuplicateRoot/";

        viewModel.LocalVolumes.Add(new VolumeInfo
        {
            Path = duplicateRoot,
            DisplayName = "First duplicate"
        });
        viewModel.LocalVolumes.Add(new VolumeInfo
        {
            Path = duplicateAlias,
            DisplayName = "Second duplicate"
        });
        viewModel.LocalVolumes.Add(new VolumeInfo
        {
            Path = systemRoot,
            DisplayName = "System root duplicate"
        });

        viewModel.RefreshLocalDiskTreeItems();
        viewModel.RefreshLocalDiskTreeItems();

        Assert.Equal(2, viewModel.LocalDiskTreeItems.Count);
        Assert.True(PlatformPath.PathsEqual(systemRoot, viewModel.LocalDiskTreeItems[0].Path));
        Assert.True(viewModel.LocalDiskTreeItems[0].IsSystemDisk);

        var extra = Assert.Single(viewModel.AdditionalLocalDiskTreeItems);
        Assert.Equal(PlatformPath.Normalize(duplicateRoot), extra.Path);
        Assert.Equal("First duplicate", extra.DisplayName);

        var paths = viewModel.LocalDiskTreeItems
            .Select(item => PlatformPath.Normalize(item.Path))
            .ToArray();
        Assert.Equal(paths.Length, paths.Distinct(PlatformPath.Comparer).Count());
    }

    private static string SystemRoot() => PlatformPath.Normalize(
        OperatingSystem.IsWindows()
            ? (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\")
            : "/");

    private static FileListViewModel CreateViewModel()
    {
        var files = new FakeFileService();
        var navigation = new NavigationViewModel(files)
        {
            CurrentPath = files.HomeDirectory,
            IsHomePage = true
        };
        return new FileListViewModel(
            navigation,
            new FileOpsViewModel(fileService: files),
            new SearchViewModel(),
            new ArchiveViewModel(fileService: files),
            new AiViewModel(fileService: files),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            files);
    }

    private sealed class FakeFileService : IFileService
    {
        public string HomeDirectory { get; } =
            Path.Combine(Path.GetTempPath(), "fkfinder-round91-home");
        public string RootDirectory => SystemRoot();
        public string TrashDirectory => Path.Combine(HomeDirectory, ".Trash");

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(
            string path,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path,
            int batchSize = 256,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path)
            => Task.FromResult<FileSystemEntry?>(null);

        public Task<bool> ExistsAsync(string path) => Task.FromResult(false);

        public Task<string> CreateFolderAsync(string parentPath, string name)
            => Task.FromResult(CombinePath(parentPath, name));

        public Task<string> CreateFileAsync(string parentPath, string name)
            => Task.FromResult(CombinePath(parentPath, name));

        public Task<string> CreateFileWithContentAsync(
            string parentPath,
            string name,
            byte[] content)
            => Task.FromResult(CombinePath(parentPath, name));

        public Task DeleteAsync(string path, bool moveToTrash = true) => Task.CompletedTask;

        public Task RenameAsync(string path, string newName) => Task.CompletedTask;

        public Task MoveAsync(
            string sourcePath,
            string destinationDirectory,
            bool overwrite = false)
            => Task.CompletedTask;

        public Task CopyAsync(string sourcePath, string destinationDirectory)
            => Task.CompletedTask;

        public string GetParentPath(string path)
            => Path.GetDirectoryName(path) ?? string.Empty;

        public string CombinePath(string directory, string name)
            => Path.Combine(directory, name);

        public IReadOnlyList<string> GetVolumes() => [];

        public Task DeletePermanentlyAsync(string path) => Task.CompletedTask;

        public Task EmptyTrashAsync() => Task.CompletedTask;

        public Task ResolveAppIconsAsync(
            IEnumerable<FileSystemEntry> entries,
            Action? onBatchResolved = null,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;

        public Task MoveWithProgressAsync(
            IReadOnlyList<string> sourcePaths,
            string destinationDirectory,
            IProgress<FileOperationProgress>? progress = null,
            CancellationToken ct = default)
            => Task.CompletedTask;
    }
}
