using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Serialization;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class HomeDashboardCacheTests : IDisposable
{
    private readonly string _tempDir;

    public HomeDashboardCacheTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"fkfinder-home-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void GetAllCommandsSnapshot_ReusesCachedDictionaryUntilJsonChanges()
    {
        var dbPath = Path.Combine(_tempDir, "home-commands.db");
        var db = new DatabaseConnectionFactory(dbPath);
        var settings = new InMemorySettings();
        var tags = new StubFileTagService();
        using var workspace = new HomeWorkspaceService(db, settings, tags);

        var scriptPath = Path.Combine(_tempDir, "deploy.sh");
        File.WriteAllText(scriptPath, "#!/bin/zsh\necho ok\n");

        var cmd1 = new HomeScriptCommand("c1", "运行", "echo ok", HomeScriptCommand.DefaultShell);
        workspace.SaveCommands(scriptPath, [cmd1]);

        var snap1 = workspace.GetAllCommandsSnapshot();
        var snap2 = workspace.GetAllCommandsSnapshot();
        Assert.Same(snap1, snap2);
        Assert.Single(workspace.GetCommands(scriptPath));

        // Direct mutation of settings must invalidate the JSON-keyed cache cleanly.
        var externalMap = new Dictionary<string, HomeScriptCommand[]>(StringComparer.Ordinal)
        {
            [HomeWorkspaceService.NormalizePath(scriptPath)] =
            [
                cmd1,
                new HomeScriptCommand("c2", "停止", "echo stop", HomeScriptCommand.DefaultShell)
            ]
        };
        settings.Set(
            HomeWorkspaceService.CommandsKey,
            JsonSerializer.Serialize(externalMap, AppJsonContext.Default.DictionaryStringHomeScriptCommandArray));

        var snap3 = workspace.GetAllCommandsSnapshot();
        Assert.NotSame(snap1, snap3);
        Assert.Equal(2, workspace.GetCommands(scriptPath).Count);
    }

    [Fact]
    public void ColdUnmountedHome_WithRealServices_DoesNotShowPrematureEmptyHints()
    {
        var dbPath = Path.Combine(_tempDir, "home-cold.db");
        var db = new DatabaseConnectionFactory(dbPath);
        var settings = new InMemorySettings();
        var tags = new StubFileTagService();
        using var workspace = new HomeWorkspaceService(db, settings, tags);
        var fs = new NullFileService(_tempDir);

        var sc = new ServiceCollection();
        sc.AddSingleton<ISettingsService>(settings);
        sc.AddSingleton<IFileService>(fs);
        sc.AddSingleton<IFileTagService>(tags);
        sc.AddSingleton<IDiskInformationService>(new StubDiskInfoService([]));
        sc.AddSingleton(workspace);
        using var sp = sc.BuildServiceProvider();

        var vm = CreateFileListVm(fs, settings);
        var home = new HomeDashboardView(vm, sp, _ => { }, _ => { });
        var texts = CollectTexts(home.BuildForTests());

        Assert.DoesNotContain(texts, t => t.Contains("访问常用目录或保存工作组后", StringComparison.Ordinal));
        Assert.DoesNotContain(texts, t => t.Contains("暂时没有近期文件", StringComparison.Ordinal));
        Assert.DoesNotContain(texts, t => t.Contains("还没有收藏项目", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Prewarm_HydratesNewHomeDashboardImmediately_AndIsolatesServiceProviders()
    {
        var dbPath = Path.Combine(_tempDir, "home-warm.db");
        var db = new DatabaseConnectionFactory(dbPath);
        var settings = new InMemorySettings();

        var projectDir = Path.Combine(_tempDir, "AlphaProject");
        Directory.CreateDirectory(projectDir);
        var recentFile = Path.Combine(_tempDir, "notes.txt");
        File.WriteAllText(recentFile, "hello");
        var taggedFile = Path.Combine(_tempDir, "roadmap.md");
        File.WriteAllText(taggedFile, "# roadmap");

        var workTag = new FileTag("工作", "#2463D4", FileTagKind.Custom);
        var tags = new StubFileTagService([workTag], [("工作", taggedFile)]);
        using var workspace = new HomeWorkspaceService(db, settings, tags);
        await workspace.RecordUseAsync(projectDir, directoriesOnly: true);
        await workspace.RecordUseAsync(recentFile, directoriesOnly: false);

        var disk = new DiskInfo
        {
            Path = "/",
            Name = "WarmDisk",
            TotalBytes = 100_000_000,
            FreeBytes = 40_000_000,
            AvailableBytes = 40_000_000
        };
        var fs = new NullFileService(_tempDir);

        var sc = new ServiceCollection();
        sc.AddSingleton<ISettingsService>(settings);
        sc.AddSingleton<IFileService>(fs);
        sc.AddSingleton<IFileTagService>(tags);
        sc.AddSingleton<IDiskInformationService>(new StubDiskInfoService([disk]));
        sc.AddSingleton(workspace);
        using var sp = sc.BuildServiceProvider();

        var vm = CreateFileListVm(fs, settings);
        HomeDashboardView.Prewarm(sp, vm);

        // Wait briefly for the background prewarm to populate all slices.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        List<string> texts = [];
        while (DateTime.UtcNow < deadline)
        {
            var view = new HomeDashboardView(vm, sp, _ => { }, _ => { });
            texts = CollectTexts(view.BuildForTests());
            if (texts.Contains("WarmDisk")
                && texts.Contains("AlphaProject")
                && texts.Contains("notes.txt")
                && texts.Contains("roadmap.md"))
                break;
            await Task.Delay(25);
        }

        Assert.Contains("WarmDisk", texts);
        Assert.Contains("AlphaProject", texts);
        Assert.Contains("notes.txt", texts);
        Assert.Contains("roadmap.md", texts);

        // A freshly recreated HomeDashboardView for the same ServiceProvider (tab switch / return)
        // must immediately contain every section on frame 0 without empty hints.
        var reopened = new HomeDashboardView(vm, sp, _ => { }, _ => { });
        var reopenedTexts = CollectTexts(reopened.BuildForTests());
        Assert.Contains("WarmDisk", reopenedTexts);
        Assert.Contains("AlphaProject", reopenedTexts);
        Assert.Contains("notes.txt", reopenedTexts);
        Assert.Contains("roadmap.md", reopenedTexts);
        Assert.DoesNotContain(reopenedTexts, t => t.Contains("暂时没有近期文件", StringComparison.Ordinal));
        Assert.DoesNotContain(reopenedTexts, t => t.Contains("还没有收藏项目", StringComparison.Ordinal));

        // A separate ServiceProvider must NOT leak cached content from the first provider.
        var scOther = new ServiceCollection();
        scOther.AddSingleton<ISettingsService>(new InMemorySettings());
        scOther.AddSingleton<IFileService>(fs);
        scOther.AddSingleton<IFileTagService>(new StubFileTagService());
        scOther.AddSingleton<IDiskInformationService>(new StubDiskInfoService([]));
        using var spOther = scOther.BuildServiceProvider();
        var isolated = new HomeDashboardView(vm, spOther, _ => { }, _ => { });
        var isolatedTexts = CollectTexts(isolated.BuildForTests());
        Assert.DoesNotContain("WarmDisk", isolatedTexts);
        Assert.DoesNotContain("AlphaProject", isolatedTexts);
        Assert.DoesNotContain("notes.txt", isolatedTexts);
        Assert.DoesNotContain("roadmap.md", isolatedTexts);
    }

    [Fact]
    public void StartupSnapshot_ColdLaunch_RendersImmediatelyOnFrameZero()
    {
        var snapshotPath = Path.Combine(_tempDir, "startup_snapshot_v1.json");
        using var writerSnapshot = new StartupSnapshotService(snapshotPath);
        var now = DateTime.UtcNow;
        var fakeFolder = Path.Combine(_tempDir, "SnapRepo");
        var fakeInboxFile = Path.Combine(_tempDir, "snap-invoice.pdf");
        var fakeCollectionFile = Path.Combine(_tempDir, "snap-design.fig");
        var snapTag = new FileTag("设计", "#E5534B", FileTagKind.Custom);

        writerSnapshot.Update(_ => new StartupSnapshot
        {
            Disks =
            [
                new DiskInfo
                {
                    Path = "/",
                    Name = "SnapMacintoshHD",
                    TotalBytes = 500_000_000,
                    FreeBytes = 200_000_000,
                    AvailableBytes = 200_000_000
                }
            ],
            Presets =
            [
                new TabGroupPreset(Guid.NewGuid(), "SnapWorkgroup", new FolderTabSession([fakeFolder], 0))
            ],
            FrequentFolders =
            [
                new SnapshotFolderRow(
                    new SnapshotEntry(fakeFolder, "SnapRepo", "", IsDirectory: true, Size: 0, LastModifiedUtc: now, CreatedUtc: now),
                    now,
                    GitBranch: "main")
            ],
            InboxItems =
            [
                new SnapshotInboxRow(
                    new SnapshotEntry(fakeInboxFile, "snap-invoice.pdf", ".pdf", IsDirectory: false, Size: 2048, LastModifiedUtc: now, CreatedUtc: now),
                    now,
                    IsFromDownloads: true,
                    IsRecorded: false)
            ],
            CollectionTags = [snapTag],
            CollectionMemberships = [new SnapshotTagMembership("设计", fakeCollectionFile)],
            CollectionEntries =
            [
                new SnapshotEntry(fakeCollectionFile, "snap-design.fig", ".fig", IsDirectory: false, Size: 4096, LastModifiedUtc: now, CreatedUtc: now)
            ]
        });
        writerSnapshot.FlushNow();

        // Brand-new ServiceProvider simulating a cold launch with empty live DB/services.
        using var readerSnapshot = new StartupSnapshotService(snapshotPath);
        readerSnapshot.PreloadInBackground();
        var dbPath = Path.Combine(_tempDir, "home-snap-cold.db");
        var db = new DatabaseConnectionFactory(dbPath);
        var settings = new InMemorySettings();
        var tags = new StubFileTagService();
        using var workspace = new HomeWorkspaceService(db, settings, tags);
        var fs = new NullFileService(_tempDir);

        var sc = new ServiceCollection();
        sc.AddSingleton<ISettingsService>(settings);
        sc.AddSingleton<IFileService>(fs);
        sc.AddSingleton<IFileTagService>(tags);
        sc.AddSingleton<IDiskInformationService>(new StubDiskInfoService([]));
        sc.AddSingleton(workspace);
        sc.AddSingleton(readerSnapshot);
        using var sp = sc.BuildServiceProvider();

        var vm = CreateFileListVm(fs, settings);
        var home = new HomeDashboardView(vm, sp, _ => { }, _ => { });
        var texts = CollectTexts(home.BuildForTests());

        Assert.Contains("SnapMacintoshHD", texts);
        Assert.Contains("SnapWorkgroup", texts);
        Assert.Contains("SnapRepo", texts);
        Assert.Contains("main", texts);
        Assert.Contains("snap-invoice.pdf", texts);
        Assert.Contains("snap-design.fig", texts);
        Assert.DoesNotContain(texts, t => t.Contains("暂时没有近期文件", StringComparison.Ordinal));
        Assert.DoesNotContain(texts, t => t.Contains("还没有收藏项目", StringComparison.Ordinal));
    }

    private static FileListViewModel CreateFileListVm(IFileService fs, ISettingsService settings)
        => new(
            new NavigationViewModel(fs),
            new FileOpsViewModel(fileService: fs),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            fs, null, null, null, null, null, null, null,
            settings, null, null, null, null, null, null, null, null, null, null, null, null, null);

    private static List<string> CollectTexts(Node root)
    {
        var list = new List<string>();
        Walk(root, list);
        return list;

        static void Walk(Node? node, List<string> acc)
        {
            if (node == null) return;
            if (node is TextNode tn && !string.IsNullOrEmpty(tn.Text))
                acc.Add(tn.Text);
            if (node is Text t && !string.IsNullOrEmpty(t.Content))
                acc.Add(t.Content);
            if (node is AwAUI.Controls.AwBackdropGlassSurface glass && glass.Child != null)
                Walk(glass.Child, acc);
            if (node is ElementNode el)
            {
                foreach (var child in el.Children)
                    Walk(child, acc);
            }
        }
    }

    private sealed class InMemorySettings : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;
        public string? Get(string key) => _values.TryGetValue(key, out var v) ? v : null;
        public T Get<T>(string key, T defaultValue) => defaultValue;
        public void Set(string key, string value)
        {
            _values[key] = value;
            SettingChanged?.Invoke(key);
        }
        public void Set<T>(string key, T value) => Set(key, value?.ToString() ?? "");
        public Dictionary<string, string> GetAll() => new(_values, StringComparer.Ordinal);
    }

    private sealed class StubDiskInfoService(IReadOnlyList<DiskInfo> disks) : IDiskInformationService
    {
        public Task<IReadOnlyList<DiskInfo>> GetMountedDisksAsync(CancellationToken cancellationToken)
            => Task.FromResult(disks);
    }

    private sealed class StubFileTagService(
        IReadOnlyList<FileTag>? tags = null,
        IReadOnlyList<(string TagName, string FilePath)>? memberships = null) : IFileTagService
    {
        private readonly IReadOnlyList<FileTag> _tags = tags ?? [];
        private readonly IReadOnlyList<(string TagName, string FilePath)> _memberships = memberships ?? [];

        public event EventHandler? TagsChanged { add { } remove { } }
        public event EventHandler<TagRenamedEventArgs>? TagRenamed { add { } remove { } }

        public Task<FileTag> CreateTagAsync(string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FileTag> CreateChildTagAsync(string name, string? parentName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task MoveTagAsync(FileTag tag, string? parentName, int index, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RenameTagAsync(FileTag tag, string newName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteTagAsync(FileTag tag, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetTagColorAsync(FileTag tag, int colorId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetTagPinnedAsync(FileTag tag, bool pinned, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<FileTag>> GetFileTagsAsync(string filePath, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FileTag>>([]);
        public Task<TagSyncResult> SetTagAsync(IReadOnlyList<string> filePaths, FileTag tag, bool applied, CancellationToken cancellationToken = default) => Task.FromResult(new TagSyncResult(0, 0));
        public Task<TagSyncResult> MoveTagMembershipAsync(IReadOnlyList<string> filePaths, FileTag sourceTag, FileTag targetTag, CancellationToken cancellationToken = default) => Task.FromResult(new TagSyncResult(0, 0));
        public Task<TagSyncResult> RetryPendingAsync(CancellationToken cancellationToken = default) => Task.FromResult(new TagSyncResult(0, 0));
        public Task<IReadOnlyList<FileTag>> GetSidebarTagsAsync(CancellationToken cancellationToken = default) => Task.FromResult(_tags);
        public Task<IReadOnlyList<string>> FindFilePathsAsync(FileTag tag, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(_memberships.Where(m => string.Equals(m.TagName, tag.Name, StringComparison.OrdinalIgnoreCase)).Select(m => m.FilePath).ToArray());
        public Task<CachedTagCollectionsSnapshot> GetCachedCollectionsSnapshotAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new CachedTagCollectionsSnapshot(_tags, _memberships));
        public Task ReplaceFileTagsAsync(string filePath, IReadOnlyList<string> tags, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdatePathAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CopyPathAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeletePathAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NullFileService(string homeDir) : IFileService
    {
        public string HomeDirectory => homeDir;
        public string RootDirectory => "/";
        public string TrashDirectory => Path.Combine(homeDir, ".Trash");
        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);
        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path, int batchSize = 256, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
        public Task<FileSystemEntry?> GetEntryAsync(string path) => Task.FromResult<FileSystemEntry?>(null);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(File.Exists(path) || Directory.Exists(path));
        public Task<string> CreateFolderAsync(string parentPath, string name) => Task.FromResult(Path.Combine(parentPath, name));
        public Task<string> CreateFileAsync(string parentPath, string name) => Task.FromResult(Path.Combine(parentPath, name));
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => Task.FromResult(Path.Combine(parentPath, name));
        public Task DeleteAsync(string path, bool moveToTrash = true) => Task.CompletedTask;
        public Task RenameAsync(string path, string newName) => Task.CompletedTask;
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => Task.CompletedTask;
        public Task CopyAsync(string sourcePath, string destinationDirectory) => Task.CompletedTask;
        public string GetParentPath(string path) => Path.GetDirectoryName(path) ?? homeDir;
        public string CombinePath(string directory, string name) => Path.Combine(directory, name);
        public IReadOnlyList<string> GetVolumes() => ["/"];
        public Task DeletePermanentlyAsync(string path) => Task.CompletedTask;
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory,
            IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
    }
}
