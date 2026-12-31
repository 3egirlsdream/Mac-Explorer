using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class ViewsAndDialogsParityTests : IDisposable
{
    private static readonly MethodInfo ComponentBuildMethod =
        typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.Build() not found.");

    private readonly string _tempDir;

    public ViewsAndDialogsParityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"macexplorer-c2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    public void Dispose()
    {
        AwModalHost.CloseAll();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    // ── Shared helpers & lightweight fakes ──

    private static Node BuildNode(Component component)
        => (Node)(ComponentBuildMethod.Invoke(component, null)
            ?? throw new InvalidOperationException($"{component.GetType().Name}.Build() returned null."));

    [Fact]
    public async Task LocalSendPin_CancellationAndInputLimit()
    {
        using var cancellation = new CancellationTokenSource();
        var open = AwLocalSendPinDialog.PromptPinAsync("", cancellation.Token);
        Assert.True(AwModalHost.HasOpenModal);
        cancellation.Cancel();
        Assert.Null(await open);
        Assert.Null(await AwLocalSendPinDialog.PromptPinAsync("", cancellation.Token));
        Assert.False(AwModalHost.HasOpenModal);

        var prompt = AwLocalSendPinDialog.PromptPinAsync("");
        var entry = Assert.Single(AwModalHost.Snapshot());
        var body = Assert.IsType<Div>(entry.ContentFactory(() => { }));
        var group = Assert.IsType<Div>(body.Children.First());
        var row = Assert.IsType<Div>(group.Children.Single());
        var pin = Assert.IsType<Input>(row.Children.Single());
        pin.OnInput!(new InputEvent("input", "12345678901234"));
        entry.OnEnterConfirm!();
        Assert.Equal("123456789012", await prompt);
        Assert.False(AwModalHost.HasOpenModal);
    }

    private sealed class TreeSnapshot
    {
        public List<string> Texts { get; } = [];
        public List<string> Styles { get; } = [];
        public List<string> Titles { get; } = [];
        public HashSet<string> Classes { get; } = new(StringComparer.Ordinal);
        public List<Component> Components { get; } = [];
        public string JoinedText => string.Join(" | ", Texts);
        public string JoinedStyles => string.Join(" ; ", Styles);
        public string JoinedTitles => string.Join(" | ", Titles);
    }

    private static TreeSnapshot Inspect(Node? root, bool expandChildComponents = true, int maxDepth = 40)
    {
        var snap = new TreeSnapshot();
        Walk(root, snap, expandChildComponents, 0, maxDepth);
        return snap;
    }

    private static void Walk(Node? node, TreeSnapshot snap, bool expandChildComponents, int depth, int maxDepth)
    {
        if (node == null || depth > maxDepth) return;

        if (node is Component comp)
        {
            snap.Components.Add(comp);
            if (expandChildComponents)
            {
                var built = BuildNode(comp);
                Walk(built, snap, true, depth + 1, maxDepth);
            }
            return;
        }

        if (node is TextNode tn && !string.IsNullOrEmpty(tn.Text))
            snap.Texts.Add(tn.Text);
        if (node is Text t && !string.IsNullOrEmpty(t.Content))
            snap.Texts.Add(t.Content);

        if (node is ElementNode el)
        {
            var cls = el.Class.Text;
            if (!string.IsNullOrWhiteSpace(cls))
            {
                foreach (var c in cls.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    snap.Classes.Add(c);
            }

            var style = el.Style.Text;
            if (!string.IsNullOrWhiteSpace(style))
                snap.Styles.Add(style);

            var titleVal = TryGetAttribute(el, "title");
            if (!string.IsNullOrWhiteSpace(titleVal))
                snap.Titles.Add(titleVal);

            foreach (var child in el.Children)
                Walk(child, snap, expandChildComponents, depth + 1, maxDepth);
        }
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;
        public string? Get(string key) => _values.TryGetValue(key, out var v) ? v : null;
        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var v)) return defaultValue;
            if (typeof(T) == typeof(string)) return (T)(object)v;
            if (typeof(T) == typeof(bool) && bool.TryParse(v, out var b)) return (T)(object)b;
            if (typeof(T) == typeof(int) && int.TryParse(v, out var i)) return (T)(object)i;
            if (typeof(T) == typeof(double) && double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out var d))
                return (T)(object)d;
            return defaultValue;
        }
        public void Set(string key, string value) { _values[key] = value; SettingChanged?.Invoke(key); }
        public void Set<T>(string key, T value) { _values[key] = value?.ToString() ?? ""; SettingChanged?.Invoke(key); }
        public Dictionary<string, string> GetAll() => new(_values, StringComparer.Ordinal);
    }

    private sealed class AppServicesScope : IDisposable
    {
        private readonly IServiceProvider? _previous;

        public AppServicesScope(IServiceProvider services)
        {
            _previous = App.Services;
            App.Services = services;
        }

        public void Dispose() => App.Services = _previous!;
    }

    private sealed class FakeClipboardService : IClipboardService
    {
        public List<string> CopiedTexts { get; } = [];
        public string? LastText { get; private set; }
        public bool HasClipboardFiles => false;
        public bool HasPasteableContent => false;

        public void CopyFiles(string[] paths) { }
        public void CutFiles(string[] paths, FileTag? sourceTag = null) { }
        public Task PasteFilesAsync(string targetDirectory) => Task.CompletedTask;
        public ClipboardPasteKind GetPasteKind() => ClipboardPasteKind.None;
        public bool TryAdoptExternalFiles() => false;
        public ClipboardImageData? ReadExternalImage() => null;
        public ClipboardEntry? GetClipboardEntry() => null;
        public void Clear() { }

        public Task CopyTextAsync(string text)
        {
            LastText = text;
            CopiedTexts.Add(text);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeFileTagService : IFileTagService
    {
        private readonly List<FileTag> _tags = [];
        private readonly Dictionary<string, HashSet<string>> _members = new(StringComparer.OrdinalIgnoreCase);

        public FakeFileTagService(params FileTag[] initialTags)
        {
            _tags.AddRange(initialTags);
        }

        public event EventHandler? TagsChanged;
#pragma warning disable CS0067
        public event EventHandler<TagRenamedEventArgs>? TagRenamed;
#pragma warning restore CS0067

        public Task<FileTag> CreateTagAsync(string name, CancellationToken cancellationToken = default)
            => CreateChildTagAsync(name, null, cancellationToken);

        public Task<FileTag> CreateChildTagAsync(string name, string? parentName, CancellationToken cancellationToken = default)
        {
            var tag = new FileTag(name, FileTagCatalog.CustomTagColor, FileTagKind.Custom, SortOrder: _tags.Count, ParentName: parentName);
            _tags.Add(tag);
            TagsChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(tag);
        }

        public Task MoveTagAsync(FileTag tag, string? parentName, int index, CancellationToken cancellationToken = default)
        {
            var idx = _tags.FindIndex(t => string.Equals(t.Name, tag.Name, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _tags[idx] = _tags[idx] with { ParentName = parentName, SortOrder = index };
                TagsChanged?.Invoke(this, EventArgs.Empty);
            }
            return Task.CompletedTask;
        }

        public Task RenameTagAsync(FileTag tag, string newName, CancellationToken cancellationToken = default)
        {
            var idx = _tags.FindIndex(t => string.Equals(t.Name, tag.Name, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _tags[idx] = _tags[idx] with { Name = newName };
                TagsChanged?.Invoke(this, EventArgs.Empty);
            }
            return Task.CompletedTask;
        }

        public Task DeleteTagAsync(FileTag tag, CancellationToken cancellationToken = default)
        {
            _tags.RemoveAll(t => string.Equals(t.Name, tag.Name, StringComparison.OrdinalIgnoreCase));
            _members.Remove(tag.Name);
            TagsChanged?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public Task SetTagColorAsync(FileTag tag, int colorId, CancellationToken cancellationToken = default)
        {
            var idx = _tags.FindIndex(t => string.Equals(t.Name, tag.Name, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _tags[idx] = _tags[idx] with { ColorId = colorId, ColorHex = FileTagCatalog.ColorHex(colorId) };
                TagsChanged?.Invoke(this, EventArgs.Empty);
            }
            return Task.CompletedTask;
        }

        public Task SetTagPinnedAsync(FileTag tag, bool pinned, CancellationToken cancellationToken = default)
        {
            var idx = _tags.FindIndex(t => string.Equals(t.Name, tag.Name, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _tags[idx] = _tags[idx] with { IsPinned = pinned };
                TagsChanged?.Invoke(this, EventArgs.Empty);
            }
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<FileTag>> GetFileTagsAsync(string filePath, CancellationToken cancellationToken = default)
        {
            var list = _tags.Where(t => _members.TryGetValue(t.Name, out var set) && set.Contains(filePath)).ToList();
            return Task.FromResult<IReadOnlyList<FileTag>>(list);
        }

        public Task<TagSyncResult> SetTagAsync(IReadOnlyList<string> filePaths, FileTag tag, bool applied, CancellationToken cancellationToken = default)
        {
            if (!_members.TryGetValue(tag.Name, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                _members[tag.Name] = set;
            }
            foreach (var p in filePaths)
            {
                if (applied) set.Add(p);
                else set.Remove(p);
            }
            TagsChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(new TagSyncResult(filePaths.Count, 0));
        }

        public Task<TagSyncResult> MoveTagMembershipAsync(IReadOnlyList<string> filePaths, FileTag sourceTag, FileTag targetTag, CancellationToken cancellationToken = default)
            => Task.FromResult(new TagSyncResult(filePaths.Count, 0));

        public Task<TagSyncResult> RetryPendingAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new TagSyncResult(0, 0));

        public Task<IReadOnlyList<FileTag>> GetSidebarTagsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileTag>>([.. _tags]);

        public Task<IReadOnlyList<string>> FindFilePathsAsync(FileTag tag, CancellationToken cancellationToken = default)
        {
            if (_members.TryGetValue(tag.Name, out var set))
                return Task.FromResult<IReadOnlyList<string>>([.. set]);
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        public Task ReplaceFileTagsAsync(string filePath, IReadOnlyList<string> tags, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task UpdatePathAsync(string oldPath, string newPath, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task CopyPathAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeletePathAsync(string path, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private class NullProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null) return null;
            var rt = targetMethod.ReturnType;
            if (rt == typeof(void)) return null;
            if (rt == typeof(Task)) return Task.CompletedTask;
            if (rt == typeof(string)) return "";
            if (rt == typeof(bool)) return false;
            if (rt == typeof(int)) return 0;
            return rt.IsValueType ? Activator.CreateInstance(rt) : null;
        }
    }

    private sealed class LocalTestFileService : IFileService
    {
        public string HomeDirectory => _root;
        public string RootDirectory => _root;
        public string TrashDirectory => Path.Combine(_root, ".trash");
        private readonly string _root;

        public LocalTestFileService(string root) => _root = root;

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
        {
            var list = new List<FileSystemEntry>();
            if (Directory.Exists(path))
            {
                foreach (var p in Directory.EnumerateFileSystemEntries(path))
                    list.Add(BuildEntry(p));
            }
            return Task.FromResult<IReadOnlyList<FileSystemEntry>>(list);
        }

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path, int batchSize = 256, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return await GetDirectoryContentsAsync(path, cancellationToken);
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path)
            => Task.FromResult<FileSystemEntry?>(File.Exists(path) || Directory.Exists(path) ? BuildEntry(path) : null);

        public Task<bool> ExistsAsync(string path)
            => Task.FromResult(File.Exists(path) || Directory.Exists(path));

        public Task<string> CreateFolderAsync(string parentPath, string name)
        {
            var p = Path.Combine(parentPath, name);
            Directory.CreateDirectory(p);
            return Task.FromResult(p);
        }

        public Task<string> CreateFileAsync(string parentPath, string name)
        {
            var p = Path.Combine(parentPath, name);
            File.WriteAllBytes(p, []);
            return Task.FromResult(p);
        }

        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content)
        {
            var p = Path.Combine(parentPath, name);
            File.WriteAllBytes(p, content);
            return Task.FromResult(p);
        }

        public Task DeleteAsync(string path, bool moveToTrash = true)
        {
            if (File.Exists(path)) File.Delete(path);
            else if (Directory.Exists(path)) Directory.Delete(path, true);
            return Task.CompletedTask;
        }

        public Task RenameAsync(string path, string newName)
        {
            var dir = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("No parent directory");
            var dest = Path.Combine(dir, newName);
            if (Directory.Exists(path)) Directory.Move(path, dest);
            else File.Move(path, dest);
            return Task.CompletedTask;
        }

        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false)
        {
            var dest = Path.Combine(destinationDirectory, Path.GetFileName(sourcePath));
            if (Directory.Exists(sourcePath)) Directory.Move(sourcePath, dest);
            else File.Move(sourcePath, dest, overwrite);
            return Task.CompletedTask;
        }

        public Task CopyAsync(string sourcePath, string destinationDirectory)
        {
            var dest = Path.Combine(destinationDirectory, Path.GetFileName(sourcePath));
            File.Copy(sourcePath, dest, overwrite: true);
            return Task.CompletedTask;
        }

        public string GetParentPath(string path) => Path.GetDirectoryName(path) ?? _root;
        public string CombinePath(string directory, string name) => Path.Combine(directory, name);
        public IReadOnlyList<string> GetVolumes() => [_root];
        public Task DeletePermanentlyAsync(string path) => DeleteAsync(path, false);
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public static FileSystemEntry BuildEntry(string fullPath)
        {
            var isDir = Directory.Exists(fullPath);
            if (isDir)
            {
                var di = new DirectoryInfo(fullPath);
                return new FileSystemEntry
                {
                    Name = di.Name,
                    FullPath = di.FullName,
                    IsDirectory = true,
                    Created = di.CreationTime,
                    LastModified = di.LastWriteTime
                };
            }
            var fi = new FileInfo(fullPath);
            return new FileSystemEntry
            {
                Name = fi.Name,
                FullPath = fi.FullName,
                IsDirectory = false,
                Extension = fi.Extension,
                Size = fi.Length,
                Created = fi.CreationTime,
                LastModified = fi.LastWriteTime
            };
        }
    }

    private (FileListViewModel Vm, ServiceProvider Services, FakeSettingsService Settings, PluginManager Plugins) CreateTestEnvironment(
        IFileService? fileService = null,
        Action<ServiceCollection>? configure = null)
    {
        var settings = new FakeSettingsService();
        var fs = fileService ?? new LocalTestFileService(_tempDir);
        var sc = new ServiceCollection();
        sc.AddSingleton<ISettingsService>(settings);
        sc.AddSingleton<IFileService>(fs);
        sc.AddSingleton<PluginManager>();
        configure?.Invoke(sc);
        var sp = sc.BuildServiceProvider();
        var pm = sp.GetRequiredService<PluginManager>();
        var vm = new FileListViewModel(
            new NavigationViewModel(fs),
            new FileOpsViewModel(fileService: fs),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            fs, null, null, null, null, null, null, null,
            settings, null, null, null, null, null, null, null, null, null, null, null, null, pm);
        return (vm, sp, settings, pm);
    }

    private string CreateTempPng(string fileName, int width = 32, int height = 32)
    {
        var path = Path.Combine(_tempDir, fileName);
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(0, 0, 0, 0));
        using var paint = new SKPaint { Color = new SKColor(36, 99, 212, 255), IsAntialias = true };
        canvas.DrawRect(4, 4, width - 8, height - 8, paint);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        encoded.SaveTo(fs);
        return path;
    }

    private static void RunGit(string workDir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git");
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(15_000);
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({p.ExitCode}): {stdout}\n{stderr}");
    }

    // ── Test 1: Miller Columns ──

    private static List<DrawingSurface> CollectColumnSurfaces(Node? root)
    {
        var list = new List<DrawingSurface>();
        void Walk(Node? n)
        {
            if (n is DrawingSurface ds && ds.Role == global::AwAUI.UI.Role.List)
                list.Add(ds);
            if (n is ElementNode en)
                foreach (var ch in en.Children) Walk(ch);
        }
        Walk(root);
        return list;
    }

    [Fact]
    public void MillerColumns_RendersSingleRootColumn_PersistsWidth_AndEmbedsInfoPanel()
    {
        var parentDir = Path.Combine(_tempDir, "miller_parent");
        var childDir = Path.Combine(parentDir, "miller_child");
        Directory.CreateDirectory(childDir);
        var filePath = Path.Combine(childDir, "report.txt");
        File.WriteAllText(filePath, "hello miller");

        var settings = new FakeSettingsService();
        settings.Set("column_view_width", 280);
        var tagService = new FakeFileTagService(new FileTag("工作", "#007AFF", FileTagKind.Custom, ColorId: 4));
        var metaService = DispatchProxy.Create<IMetadataService, NullProxy>();

        var entry = LocalTestFileService.BuildEntry(filePath);
        var rootState = new MillerColumnState
        {
            Index = 0,
            DirectoryPath = childDir,
            Entries = [entry],
            RawEntries = [entry]
        };

        var view = new MillerColumnsView
        {
            Columns = [rootState],
            ActiveColumnIndex = 0,
            SelectedEntry = entry,
            SelectedPaths = new HashSet<string>(StringComparer.Ordinal) { entry.FullPath },
            IsInlineDetailVisible = true,
            Settings = settings,
            TagService = tagService,
            MetadataService = metaService
        };

        var built = BuildNode(view);
        var snap = Inspect(built);

        // Zero fabricated ancestor columns: [rootState] renders EXACTLY 1 column surface!
        Assert.True(view.UsesSingleSurfacePerColumn);
        Assert.Equal(1, view.ColumnCount);
        var surfaces = CollectColumnSurfaces(built);
        Assert.Single(surfaces);
        Assert.Equal(0, surfaces[0].TabIndex);

        // Persisted column_view_width applied
        Assert.Contains("width:280px", snap.JoinedStyles);
        Assert.Equal(280, settings.Get("column_view_width", 0));

        // Resize handle tooltip exists
        Assert.Contains(snap.Titles, t => t.Contains("拖动调整列宽"));

        // Borderless embedded InfoPanelView rendered in right space
        Assert.True(view.IsInlineDetailShowing);
        Assert.Contains(snap.Components, c => c is InfoPanelView);
        Assert.Contains("min-width:320px", snap.JoinedStyles);
        Assert.Contains("border:none", snap.JoinedStyles);

        // Verify persistence helper writes back to column_view_width
        var persistMethod = typeof(MillerColumnsView).GetMethod("PersistColumnWidth", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(persistMethod);
        persistMethod!.Invoke(view, [312f]);
        Assert.Equal(312, settings.Get("column_view_width", 0));
    }

    [Fact]
    public void MillerColumns_EmptyColumns_And_HierarchySwitch_ReflectsBoundState()
    {
        var emptyView = new MillerColumnsView { Columns = [] };
        var emptyBuilt = BuildNode(emptyView);
        Assert.Equal(0, emptyView.ColumnCount);
        Assert.Empty(CollectColumnSurfaces(emptyBuilt));
        Assert.False(emptyView.IsInlineDetailShowing);

        var rootDir = Path.Combine(_tempDir, "m_root");
        var childA = Path.Combine(rootDir, "alpha");
        var childB = Path.Combine(rootDir, "beta");
        Directory.CreateDirectory(childA);
        Directory.CreateDirectory(childB);
        var entryA = LocalTestFileService.BuildEntry(childA);
        var entryB = LocalTestFileService.BuildEntry(childB);
        var fileA = Path.Combine(childA, "a.txt");
        var fileB = Path.Combine(childB, "b.txt");
        File.WriteAllText(fileA, "a");
        File.WriteAllText(fileB, "b");
        var fileEntryA = LocalTestFileService.BuildEntry(fileA);
        var fileEntryB = LocalTestFileService.BuildEntry(fileB);

        var rootState = new MillerColumnState
        {
            Index = 0,
            DirectoryPath = rootDir,
            Entries = [entryA, entryB],
            RawEntries = [entryA, entryB],
            ExpandedChildPath = childA
        };
        var stateA = new MillerColumnState
        {
            Index = 1,
            DirectoryPath = childA,
            Entries = [fileEntryA],
            RawEntries = [fileEntryA]
        };

        var view = new MillerColumnsView
        {
            Columns = [rootState, stateA],
            ActiveColumnIndex = 1,
            SelectedEntry = fileEntryA,
            IsInlineDetailVisible = false
        };
        var built2 = BuildNode(view);
        Assert.Equal(2, view.ColumnCount);
        Assert.Equal(2, CollectColumnSurfaces(built2).Count);
        Assert.False(view.IsInlineDetailShowing);

        // Switching expanded branch updates column count & active state cleanly without disk walking
        rootState.ExpandedChildPath = childB;
        var stateB = new MillerColumnState
        {
            Index = 1,
            DirectoryPath = childB,
            Entries = [fileEntryB],
            RawEntries = [fileEntryB]
        };
        var adopt = typeof(MillerColumnsView).GetMethod("AdoptProps", BindingFlags.Instance | BindingFlags.NonPublic)!;
        adopt.Invoke(view, [new MillerColumnsView
        {
            Columns = [rootState, stateB],
            ActiveColumnIndex = 1,
            SelectedEntry = fileEntryB
        }]);
        Assert.Equal(2, CollectColumnSurfaces(BuildNode(view)).Count);
        Assert.Equal(childB, view.Columns[1].DirectoryPath);

        // Truncating back to root yields exactly 1 column
        adopt.Invoke(view, [new MillerColumnsView
        {
            Columns = [rootState],
            ActiveColumnIndex = 0
        }]);
        Assert.Single(CollectColumnSurfaces(BuildNode(view)));
    }

    [Fact]
    public void MillerColumns_RowAndBlankCallbacks_PassExactColumnIndexAndEntry()
    {
        var rootDir = Path.Combine(_tempDir, "cb_root");
        var childDir = Path.Combine(rootDir, "cb_child");
        Directory.CreateDirectory(childDir);
        var filePath = Path.Combine(childDir, "note.txt");
        File.WriteAllText(filePath, "hello");
        var folderEntry = LocalTestFileService.BuildEntry(childDir);
        var fileEntry = LocalTestFileService.BuildEntry(filePath);

        var selected = new List<(int Col, FileSystemEntry Entry)>();
        var blankClicks = new List<int>();
        var contextMenus = new List<(int Col, FileSystemEntry? Entry, global::AwAUI.Point Pos)>();

        var col0 = new MillerColumnState { Index = 0, DirectoryPath = rootDir, Entries = [folderEntry], RawEntries = [folderEntry], ExpandedChildPath = childDir };
        var col1 = new MillerColumnState { Index = 1, DirectoryPath = childDir, Entries = [fileEntry], RawEntries = [fileEntry] };
        var view = new MillerColumnsView
        {
            Columns = [col0, col1],
            ActiveColumnIndex = 1,
            OnSelectEntry = (c, e) => selected.Add((c, e)),
            OnBlankClick = c => blankClicks.Add(c),
            OnContextMenu = (c, e, p) => contextMenus.Add((c, e, p))
        };

        var built = BuildNode(view);
        var surfaces = CollectColumnSurfaces(built);
        Assert.Equal(2, surfaces.Count);

        static PointerEvent MakePtr(global::AwAUI.Platform.PointerButtons btn, global::AwAUI.Point pos)
        {
            var e = new PointerEvent("pointerdown");
            var t = typeof(PointerEvent);
            void Set(string name, object val)
            {
                var p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (p?.CanWrite == true) { p.SetValue(e, val); return; }
                var f = t.GetField($"<{name}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
                f?.SetValue(e, val);
            }
            Set("Button", btn);
            Set("Position", pos);
            Set("ClickCount", 1);
            return e;
        }

        // Simulate left click on row 0 in column 0
        surfaces[0].OnPointerDown!(MakePtr(global::AwAUI.Platform.PointerButtons.Left, new global::AwAUI.Point(20f, 10f)));
        Assert.Single(selected);
        Assert.Equal(0, selected[0].Col);
        Assert.Equal(childDir, selected[0].Entry.FullPath);

        // Simulate left click on blank space in column 1
        surfaces[1].OnPointerDown!(MakePtr(global::AwAUI.Platform.PointerButtons.Left, new global::AwAUI.Point(20f, 200f)));
        Assert.Equal([1], blankClicks);

        // Simulate right click on row 0 in column 1
        var rowPos = new global::AwAUI.Point(25f, 12f);
        surfaces[1].OnPointerDown!(MakePtr(global::AwAUI.Platform.PointerButtons.Right, rowPos));
        // Simulate right click on blank space in column 0
        var blankPos = new global::AwAUI.Point(25f, 260f);
        surfaces[0].OnPointerDown!(MakePtr(global::AwAUI.Platform.PointerButtons.Right, blankPos));

        Assert.Equal(2, contextMenus.Count);
        Assert.Equal(1, contextMenus[0].Col);
        Assert.Equal(filePath, contextMenus[0].Entry?.FullPath);
        Assert.Equal(rowPos, contextMenus[0].Pos);
        Assert.Equal(0, contextMenus[1].Col);
        Assert.Null(contextMenus[1].Entry);
        Assert.Equal(blankPos, contextMenus[1].Pos);
    }

    [Fact]
    public void MillerColumns_ComputeStackedLayout_MatchesAvaloniaFoldingMath()
    {
        // Plenty of room: flat step (width - 8px overlap), detail fills remaining width
        var (wideX, wideDetail) = MillerColumnsView.ComputeStackedLayout([240f, 240f], detailVisible: true, viewportWidth: 1000f);
        Assert.Equal(3, wideX.Length);
        Assert.Equal(0f, wideX[0]);
        Assert.Equal(232f, wideX[1]);
        Assert.Equal(464f, wideX[2]);
        Assert.Equal(536f, wideDetail);

        // Constrained viewport with rightmost pane focused: left-heavy folding, zero horizontal overflow
        var (narrowX, narrowDetail) = MillerColumnsView.ComputeStackedLayout([240f, 240f, 240f], detailVisible: true, viewportWidth: 600f);
        Assert.Equal(4, narrowX.Length);
        Assert.True(narrowX[1] < 232f);
        Assert.True(narrowX[1] >= MillerColumnsView.MinFoldedSpineWidth - 0.1f);
        Assert.True(narrowX[^1] + narrowDetail <= 600.5f);

        // Peeking an earlier column keeps active step wide and folds deeper panes right-heavy
        // (paneX stays within viewport with >= MinFoldedSpineWidth visible; detailWidth keeps full card width, matching Avalonia)
        var (peekX, peekDetail) = MillerColumnsView.ComputeStackedLayout([240f, 240f, 240f], detailVisible: true, viewportWidth: 600f, activePaneIndex: 1);
        Assert.True(peekX[2] - peekX[1] >= 220f);
        Assert.True(peekX[^1] < 600f);
        Assert.True(peekX[3] - peekX[2] >= MillerColumnsView.MinFoldedSpineWidth - 0.1f);
        Assert.True(peekDetail >= 220f);
    }

    [Fact]
    public void MillerColumns_FormatEntryName_MiddleTruncationPreservesFullExtension()
    {
        // Simple monotonic width model (10px per code unit)
        static float Measure(string s) => s.Length * 10f;

        var full = "sample-preview-extension-1.0.0.mexplug";
        Assert.Equal(full, MillerColumnsView.FormatEntryName(full, 500f, Measure, middleMode: true));

        var mid = MillerColumnsView.FormatEntryName(full, 200f, Measure, middleMode: true);
        Assert.Contains("…", mid);
        Assert.EndsWith(".mexplug", mid);
        Assert.True(Measure(mid) <= 200.01f);

        var html = "very-long-quarterly-architecture-report-document.html";
        var midHtml = MillerColumnsView.FormatEntryName(html, 180f, Measure, middleMode: true);
        Assert.Contains("…", midHtml);
        Assert.EndsWith(".html", midHtml);
        Assert.True(Measure(midHtml) <= 180.01f);

        var end = MillerColumnsView.FormatEntryName(full, 200f, Measure, middleMode: false);
        Assert.EndsWith("…", end);
        Assert.DoesNotContain(".mexplug", end);
        Assert.True(Measure(end) <= 200.01f);
    }

    [Fact]
    public void MillerColumns_PropsEqual_DetectsInPlaceMillerColumnStateMutation()
    {
        var dirA = Path.Combine(_tempDir, "inplace_a");
        var dirB = Path.Combine(_tempDir, "inplace_b");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        var f1 = Path.Combine(dirA, "one.txt");
        var f2 = Path.Combine(dirB, "two.txt");
        File.WriteAllText(f1, "1");
        File.WriteAllText(f2, "2");

        var state = new MillerColumnState();
        typeof(MillerColumnState).GetProperty(nameof(MillerColumnState.DirectoryPath))!.SetValue(state, dirA);
        typeof(MillerColumnState).GetProperty(nameof(MillerColumnState.Entries))!.SetValue(state, new[] { LocalTestFileService.BuildEntry(f1) });

        var current = new MillerColumnsView { Columns = [state] };
        _ = BuildNode(current);

        // Mutate the exact same MillerColumnState instance in-place (mirrors FileListViewModel.SyncRootColumnFromEntries)
        typeof(MillerColumnState).GetProperty(nameof(MillerColumnState.DirectoryPath))!.SetValue(state, dirB);
        typeof(MillerColumnState).GetProperty(nameof(MillerColumnState.Entries))!.SetValue(state, new[] { LocalTestFileService.BuildEntry(f2) });

        var next = new MillerColumnsView { Columns = [state] };
        var propsEqual = (bool)typeof(MillerColumnsView)
            .GetMethod("PropsEqual", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(current, [next])!;
        Assert.False(propsEqual);
    }

    [Fact]
    public void MillerColumns_StackedCards_AreBorderless_WithRealRestrainedShadow_AndFrostedGlass()
    {
        var dirA = Path.Combine(_tempDir, "stack_borderless_a");
        var dirB = Path.Combine(dirA, "stack_borderless_b");
        Directory.CreateDirectory(dirB);
        var filePath = Path.Combine(dirB, "spec.md");
        File.WriteAllText(filePath, "# Spec");

        var entryDirB = LocalTestFileService.BuildEntry(dirB);
        var entryFile = LocalTestFileService.BuildEntry(filePath);
        var col0 = new MillerColumnState();
        typeof(MillerColumnState).GetProperty(nameof(MillerColumnState.DirectoryPath))!.SetValue(col0, dirA);
        typeof(MillerColumnState).GetProperty(nameof(MillerColumnState.Entries))!.SetValue(col0, new[] { entryDirB });
        var col1 = new MillerColumnState();
        typeof(MillerColumnState).GetProperty(nameof(MillerColumnState.DirectoryPath))!.SetValue(col1, dirB);
        typeof(MillerColumnState).GetProperty(nameof(MillerColumnState.Entries))!.SetValue(col1, new[] { entryFile });

        var miller = new MillerColumnsView
        {
            Columns = [col0, col1],
            ActiveColumnIndex = 1,
            SelectedEntry = entryFile,
            IsInlineDetailVisible = true
        };
        var root = BuildNode(miller);
        var snap = Inspect(root);

        // Old Avalonia ColumnBrowserStyles.axaml has BorderThickness="0" everywhere — zero border-left!
        Assert.DoesNotContain("border-left:", snap.JoinedStyles, StringComparison.OrdinalIgnoreCase);

        // Both stacked column 1 and inline detail card carry frosted glass (LeftCornersOnly + ForceLiveBlur + BlurRadius=18, no rim).
        var glassNodes = new List<AwBackdropGlassSurface>();
        void CollectGlass(Node n)
        {
            if (n is AwBackdropGlassSurface g) glassNodes.Add(g);
            if (n is ElementNode el)
            {
                foreach (var c in el.Children) CollectGlass(c);
            }
        }
        CollectGlass(root);
        Assert.Equal(2, glassNodes.Count);
        Assert.All(glassNodes, g =>
        {
            Assert.True(g.LeftCornersOnly);
            Assert.True(g.ForceLiveBlur);
            Assert.False(g.DrawRim);
            Assert.Equal(18f, g.BlurRadius);
        });

        // Left shadow strip uses single-pass alpha (no double-alpha crush) and clears card interior cleanly.
        var (lightPeak, lightInterior) = MillerColumnsView.MeasureLeftShadowStripForTesting(dark: false);
        var (darkPeak, darkInterior) = MillerColumnsView.MeasureLeftShadowStripForTesting(dark: true);
        Assert.InRange(lightPeak, (byte)10, (byte)26);
        Assert.Equal((byte)0, lightInterior);
        Assert.InRange(darkPeak, (byte)24, (byte)70);
        Assert.Equal((byte)0, darkInterior);

        // Selection renders borderless on mouse click (focus ring only appears on keyboard :focus-visible navigation).
        Assert.False(miller.IsKeyboardFocusVisibleForTesting);
    }

    // ── Test 2: File Gallery ──

    [Fact]
    public void FileGallery_RendersHeroControls_RotationCheckerboardAndVideo()
    {
        var imgPath = CreateTempPng("gallery_sample.png", 32, 32);
        var subFolder = Path.Combine(_tempDir, "gallery_folder");
        Directory.CreateDirectory(subFolder);
        var videoPath = Path.Combine(_tempDir, "clip.mp4");
        File.WriteAllBytes(videoPath, [0x00, 0x00, 0x00, 0x18]);

        var imgEntry = LocalTestFileService.BuildEntry(imgPath);
        var folderEntry = LocalTestFileService.BuildEntry(subFolder);
        var videoEntry = LocalTestFileService.BuildEntry(videoPath);
        var entries = new[] { imgEntry, folderEntry, videoEntry };

        // 1. Image hero: Fit/Zoom + Rotate + Checkerboard + active filmstrip outline
        var imgGallery = new FileGalleryView { Entries = entries, SelectedEntry = imgEntry };
        var imgSnap = Inspect(BuildNode(imgGallery));
        // Views/PreviewActionBar.axaml uses one zoom toggle and one clockwise rotation action.
        Assert.Contains(imgSnap.Titles, t => t.Contains("放大查看"));
        Assert.DoesNotContain(imgSnap.Titles, t => t.Contains("向左旋转 90°"));
        Assert.Contains(imgSnap.Titles, t => t.Contains("向右旋转 90°"));
        Assert.Contains(imgSnap.Titles, t => t.Contains("切换透明背景格"));
        Assert.Contains("linear-gradient(45deg,", imgSnap.JoinedStyles);
        Assert.Contains("border:2px solid #2463D4", imgSnap.JoinedStyles);

        // 2. Folder hero renders cleanly
        var folderGallery = new FileGalleryView { Entries = entries, SelectedEntry = folderEntry };
        var folderSnap = Inspect(BuildNode(folderGallery));
        Assert.Contains(folderSnap.Components.OfType<GalleryFileName>(),
            label => Equals(label.Key, "gallery-folder-name") && label.Text == "gallery_folder");
        Assert.Contains("border:2px solid #2463D4", folderSnap.JoinedStyles);

        // 3. Video hero renders Play card with format badge
        var videoGallery = new FileGalleryView { Entries = entries, SelectedEntry = videoEntry };
        var videoSnap = Inspect(BuildNode(videoGallery));
        Assert.Contains("MP4", videoSnap.Texts);
        Assert.Contains(videoSnap.Titles, t => t.Contains("点击播放视频"));
    }

    // ── Test 3: SuperPreview ──

    [Fact]
    public void SuperPreview_HeaderActionBar_AllFormats_AndZipFolderSplit()
    {
        var clipboard = new FakeClipboardService();
        using var clipboardServices = new ServiceCollection()
            .AddSingleton<IClipboardService>(clipboard)
            .BuildServiceProvider();
        using var appServices = new AppServicesScope(clipboardServices);

        var pngPath = CreateTempPng("preview.png", 32, 32);
        var mdPath = Path.Combine(_tempDir, "notes.md");
        File.WriteAllText(mdPath, "# Hello\n\nSome markdown.");
        var csPath = Path.Combine(_tempDir, "Program.cs");
        File.WriteAllText(csPath, "namespace Demo; class Program { }");
        var diffPath = Path.Combine(_tempDir, "patch.diff");
        File.WriteAllText(diffPath, "@@ -1,2 +1,2 @@\n-old line\n+new line\n");
        var zipPath = Path.Combine(_tempDir, "bundle.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("inside.txt");
            using var w = new StreamWriter(e.Open());
            w.Write("zip payload content");
        }
        var dirPath = Path.Combine(_tempDir, "preview_dir");
        Directory.CreateDirectory(dirPath);
        File.WriteAllText(Path.Combine(dirPath, "child.txt"), "dir child");
        var mp4Path = Path.Combine(_tempDir, "demo.mp4");
        File.WriteAllBytes(mp4Path, [0x00, 0x00, 0x00, 0x18]);
        var dwgPath = Path.Combine(_tempDir, "blueprint.dwg");
        File.WriteAllBytes(dwgPath, [0x41, 0x43, 0x31, 0x30]);

        // Image: centered header action bar, rotate/zoom/checkerboard, no bottom 68px overlay
        var imgView = new SuperPreviewView(LocalTestFileService.BuildEntry(pngPath), () => { }, _ => { });
        var imgSnap = Inspect(BuildNode(imgView));
        Assert.Contains("打开项目 (Enter)", imgSnap.Titles);
        Assert.Contains("定位", imgSnap.Titles);
        Assert.DoesNotContain("在访达中显示", imgSnap.Texts);
        Assert.Contains("复制路径", imgSnap.Titles);
        Assert.Contains(imgSnap.Titles, t => t.Contains("向左旋转 90°"));
        Assert.Contains(imgSnap.Titles, t => t.Contains("切换适应 / 放大"));
        Assert.Contains(imgSnap.Titles, t => t.Contains("切换透明背景格"));
        var imgBar = Assert.Single(imgSnap.Components.OfType<PreviewActionBar>());
        imgBar.CopyPathClicked!();
        Assert.Equal(pngPath, clipboard.LastText);
        Assert.DoesNotContain("height:68px", imgSnap.JoinedStyles);
        Assert.Contains("preview-step-prev", imgSnap.Classes);
        Assert.Contains("preview-step-next", imgSnap.Classes);

        // Markdown
        var mdSnap = Inspect(BuildNode(new SuperPreviewView(LocalTestFileService.BuildEntry(mdPath), () => { })));
        Assert.Contains("notes.md", mdSnap.Texts);
        Assert.Contains("复制路径", mdSnap.Titles);
        var mdBar = Assert.Single(mdSnap.Components.OfType<PreviewActionBar>());
        mdBar.CopyPathClicked!();
        Assert.Equal(new[] { pngPath, mdPath }, clipboard.CopiedTexts);

        // Code .cs
        var csSnap = Inspect(BuildNode(new SuperPreviewView(LocalTestFileService.BuildEntry(csPath), () => { })));
        Assert.Contains(csSnap.Texts, t => t.Contains("namespace Demo"));

        // Diff viewer
        var diffSnap = Inspect(BuildNode(new SuperPreviewView(LocalTestFileService.BuildEntry(diffPath), () => { })));
        Assert.Contains(diffSnap.Texts, t => t.Contains("+new line"));
        Assert.Contains(diffSnap.Texts, t => t.Contains("-old line"));
        Assert.Contains(diffSnap.Texts, t => t.Contains("@@ -1,2 +1,2 @@"));

        // Zip split entry list + inner .txt live preview
        var zipSnap = Inspect(BuildNode(new SuperPreviewView(LocalTestFileService.BuildEntry(zipPath), () => { })));
        Assert.Contains("压缩包内容", zipSnap.Texts);
        Assert.Contains("inside.txt", zipSnap.Texts);
        Assert.Contains(zipSnap.Texts, t => t.Contains("zip payload content"));

        // Directory split entry list
        var dirSnap = Inspect(BuildNode(new SuperPreviewView(LocalTestFileService.BuildEntry(dirPath), () => { })));
        Assert.Contains("目录内容", dirSnap.Texts);
        Assert.Contains("child.txt", dirSnap.Texts);

        // Media card (.mp4)
        var mp4Snap = Inspect(BuildNode(new SuperPreviewView(LocalTestFileService.BuildEntry(mp4Path), () => { })));
        Assert.Contains("MP4", mp4Snap.Texts);
        Assert.Contains("视频文件", mp4Snap.Texts);
        Assert.Contains("播放 / 打开", mp4Snap.Texts);

        // Unsupported .dwg shows "查找预览插件" when Website channel + callback wired
        var dwgSnap = Inspect(BuildNode(new SuperPreviewView(
            LocalTestFileService.BuildEntry(dwgPath),
            () => { },
            onFindPreviewPlugin: _ => { })));
        Assert.Contains("blueprint.dwg", dwgSnap.Texts);
        Assert.Contains("查找预览插件", dwgSnap.Texts);
    }

    // ── Test 4: Global Search ──

    [Fact]
    public async Task GlobalSearch_TwoPaneLayout_WithLiveRightPreviewAndLocateButton()
    {
        var sampleFile = Path.Combine(_tempDir, "findme.txt");
        File.WriteAllText(sampleFile, "spotlight preview body");
        var entry = LocalTestFileService.BuildEntry(sampleFile);

        var (vm, sp, _, _) = CreateTestEnvironment();
        await using var _ = sp;

        var overlay = new GlobalSearchOverlayView(vm, _ => { }, () => { });

        // Inject a real file suggestion into _results to verify both panes + locate button
        var resultsField = typeof(GlobalSearchOverlayView).GetField("_results", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(resultsField);
        var queryField = typeof(GlobalSearchOverlayView).GetField("_query", BindingFlags.Instance | BindingFlags.NonPublic);
        queryField?.SetValue(overlay, "findme");
        resultsField!.SetValue(overlay, new List<OmniboxSuggestion>
        {
            new(
                OmniboxSuggestionKind.Result,
                "findme.txt",
                _tempDir,
                sampleFile,
                "",
                "",
                Entry: entry)
        });

        var snap = Inspect(BuildNode(overlay));
        Assert.Contains("这台 Mac", snap.Texts);
        Assert.Contains("findme.txt", snap.Texts);
        Assert.Contains("grid-template-columns:minmax(0, 1fr) minmax(0, 1.15fr)", snap.JoinedStyles);
        Assert.Contains(snap.Titles, t => t.Contains("定位所在文件夹"));
        Assert.Contains("↑↓ 选择 · ↵ 打开", snap.Texts);
    }

    [Fact]
    public async Task GlobalSearch_InputHasFocusRef_AndRightPreviewUsesCompactSuperPreviewWithOcclusion()
    {
        var xlsxFile = Path.Combine(_tempDir, "report.xlsx");
        File.WriteAllBytes(xlsxFile, [0x50, 0x4B, 0x03, 0x04]);
        var entry = LocalTestFileService.BuildEntry(xlsxFile);

        var (vm, sp, _, _) = CreateTestEnvironment();
        await using var _ = sp;

        var overlay = new GlobalSearchOverlayView(vm, _ => { }, () => { });
        typeof(GlobalSearchOverlayView).GetField("_query", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(overlay, "report");
        typeof(GlobalSearchOverlayView).GetField("_results", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(overlay, new List<OmniboxSuggestion>
        {
            new(OmniboxSuggestionKind.Result, "report.xlsx", _tempDir, xlsxFile, "", "", Entry: entry)
        });
        typeof(GlobalSearchOverlayView).GetField("_scopeMenuOpen", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(overlay, true);

        var root = BuildNode(overlay);
        Input? searchInput = null;
        SuperPreviewView? compactPreview = null;
        void Walk(Node node)
        {
            if (node is Input inp) searchInput = inp;
            if (node is SuperPreviewView spv) compactPreview = spv;
            if (node is ElementNode el)
            {
                foreach (var child in el.Children) Walk(child);
            }
        }
        Walk(root);

        Assert.NotNull(searchInput);
        Assert.NotNull(searchInput!.Ref);
        Assert.Equal("global-search-input", searchInput.Key);

        Assert.NotNull(compactPreview);
        Assert.True(compactPreview!.IsOccluded);

        var compactSnap = Inspect(BuildNode(compactPreview));
        Assert.DoesNotContain("modal-overlay", compactSnap.Classes);

        if (OperatingSystem.IsMacOS())
        {
            var qlHost = compactSnap.Components.OfType<AwQuickLookPreviewHost>().SingleOrDefault();
            Assert.NotNull(qlHost);
            Assert.True(qlHost!.IsOccluded);
        }
    }

    [Fact]
    public async Task GlobalSearch_ArrowAndEscapeKeys_StopPropagationToAvoidDoubleHandling()
    {
        var fileA = Path.Combine(_tempDir, "a.txt");
        var fileB = Path.Combine(_tempDir, "b.txt");
        File.WriteAllText(fileA, "A");
        File.WriteAllText(fileB, "B");

        var (vm, sp, _, _) = CreateTestEnvironment();
        await using var _ = sp;

        var closed = 0;
        var overlay = new GlobalSearchOverlayView(vm, _ => { }, () => closed++);
        typeof(GlobalSearchOverlayView).GetField("_query", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(overlay, "txt");
        typeof(GlobalSearchOverlayView).GetField("_results", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(overlay, new List<OmniboxSuggestion>
        {
            new(OmniboxSuggestionKind.Result, "a.txt", _tempDir, fileA, "", "", Entry: LocalTestFileService.BuildEntry(fileA)),
            new(OmniboxSuggestionKind.Result, "b.txt", _tempDir, fileB, "", "", Entry: LocalTestFileService.BuildEntry(fileB))
        });

        var root = BuildNode(overlay);
        Input? searchInput = null;
        void Walk(Node node)
        {
            if (node is Input inp) searchInput = inp;
            if (node is ElementNode el)
            {
                foreach (var child in el.Children) Walk(child);
            }
        }
        Walk(root);
        Assert.NotNull(searchInput);

        static KeyEvent MakeKey(string key)
        {
            var e = new KeyEvent("keydown");
            typeof(KeyEvent).GetField("<Key>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(e, key);
            return e;
        }

        var downKey = MakeKey("ArrowDown");
        searchInput!.OnKeyDown?.Invoke(downKey);
        Assert.True(downKey.DefaultPrevented);
        Assert.True(downKey.IsPropagationStopped);
        var selectedIndex = (int)typeof(GlobalSearchOverlayView).GetField("_selectedIndex", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(overlay)!;
        Assert.Equal(1, selectedIndex);

        var escKey = MakeKey("Escape");
        searchInput.OnKeyDown?.Invoke(escKey);
        Assert.True(escKey.DefaultPrevented);
        Assert.True(escKey.IsPropagationStopped);
        Assert.Equal(1, closed);
    }

    // ── Test 5: Collection Manager Dialog ──

    [Fact]
    public async Task CollectionManagerDialog_RendersHierarchicalTreeAndCrudActions()
    {
        var parentTag = new FileTag("设计项目", "#007AFF", FileTagKind.Custom, ItemCount: 5, ColorId: 4, IsPinned: true, SortOrder: 0);
        var childTag = new FileTag("品牌手册", "#34C759", FileTagKind.Custom, ItemCount: 2, ColorId: 2, SortOrder: 1, ParentName: "设计项目");
        var colorTag = new FileTag("红色", "#FF3B30", FileTagKind.FinderColor, ItemCount: 1, ColorId: 6, SortOrder: 2);
        var tagService = new FakeFileTagService(parentTag, childTag, colorTag);

        var contentNode = CollectionManagerDialog.BuildContentForTest(tagService);
        var comp = Assert.IsAssignableFrom<Component>(contentNode);

        // Populate loaded tags from the real in-memory service and expand the parent node
        var loaded = (await tagService.GetSidebarTagsAsync()).ToArray();
        var t = comp.GetType();
        t.GetField("_tags", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(comp, loaded);
        t.GetField("_selectedName", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(comp, "品牌手册");
        var expanded = (HashSet<string>)t.GetField("_expanded", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(comp)!;
        expanded.Add("设计项目");

        var snap = Inspect(BuildNode(comp));

        Assert.Contains("cm-root", snap.Classes);
        Assert.Contains("cm-tree-scroll", snap.Classes);
        Assert.Contains("cm-row", snap.Classes);
        Assert.Contains("cm-color-dot", snap.Classes);
        Assert.Contains("设计项目", snap.Texts);
        Assert.Contains("品牌手册", snap.Texts);
        Assert.Contains("新建收藏夹", snap.Texts);
        Assert.Contains("新建子收藏夹", snap.Texts);
        Assert.Contains(snap.Titles, x => x.Contains("上移"));
        Assert.Contains(snap.Titles, x => x.Contains("下移"));
        Assert.Contains(snap.Titles, x => x.Contains("缩进为子级"));
        Assert.Contains(snap.Titles, x => x.Contains("移至上一级"));
        Assert.Contains(snap.Titles, x => x.Contains("重命名"));
        Assert.Contains(snap.Titles, x => x.Contains("删除收藏夹"));
        Assert.Contains(snap.Texts, x => x.Contains("不会删除磁盘文件"));

        // Verify color dot & picker bar does not touch disk
        Assert.Equal(3, (await tagService.GetSidebarTagsAsync()).Count);
    }

    // ── Test 6: Specialized Dialogs ──

    [Fact]
    public async Task SpecializedDialogs_FileOps_RemoteEdit_LocalSend_GitAdd_Consent_RenderAndDismiss()
    {
        try
        {
            // 1. AwFileOperationWindow (empty state)
            var taskMgr = new BackgroundTaskManager();
            var opsEmptySnap = Inspect(BuildNode(Assert.IsAssignableFrom<Component>(AwFileOperationWindow.BuildContentForTest(taskMgr))));
            Assert.Contains("当前没有文件操作任务", opsEmptySnap.Texts);

            // 2. AwRemoteEditDialog across syncing / synced / conflict / error + multi-file switcher
            var items = new[]
            {
                new RemoteEditItem("1", "app.json", "/srv/app.json", "/tmp/app.json", "syncing"),
                new RemoteEditItem("2", "readme.md", "/srv/readme.md", "/tmp/readme.md", "synced", LastSynced: DateTime.Now),
                new RemoteEditItem("3", "config.yaml", "/srv/config.yaml", "/tmp/config.yaml", "conflict"),
                new RemoteEditItem("4", "secret.env", "/srv/secret.env", "/tmp/secret.env", "error", ErrorMessage: "Permission denied")
            };
            var reComp = Assert.IsAssignableFrom<Component>(AwRemoteEditDialog.BuildContentForTest(items));
            var reSnap = Inspect(BuildNode(reComp));
            Assert.Contains("segmented-control", reSnap.Classes);
            Assert.Contains("app.json", reSnap.Texts);
            Assert.Contains("readme.md", reSnap.Texts);
            Assert.Contains("config.yaml", reSnap.Texts);
            Assert.Contains("secret.env", reSnap.Texts);
            Assert.Contains("停止同步", reSnap.Texts);
            Assert.Contains("dialog-location", reSnap.Classes);
            // Initial focus prioritizes conflict/error ("config.yaml")
            Assert.Contains("检测到版本冲突", reSnap.Texts);

            // Switch to each status and assert heading
            var idxField = reComp.GetType().GetField("_selectedIndex", BindingFlags.Instance | BindingFlags.NonPublic)!;
            idxField.SetValue(reComp, 0);
            Assert.Contains("正在同步…", Inspect(BuildNode(reComp)).Texts);
            idxField.SetValue(reComp, 1);
            Assert.Contains("已同步到远程", Inspect(BuildNode(reComp)).Texts);
            idxField.SetValue(reComp, 3);
            var errSnap = Inspect(BuildNode(reComp));
            Assert.Contains("同步失败", errSnap.Texts);
            Assert.Contains("Permission denied", errSnap.Texts);

            // 3. AwLocalSendPinDialog modal open/dismiss
            AwModalHost.CloseAll();
            var pinTask = AwLocalSendPinDialog.PromptPinAsync("iPhone 16 Pro");
            Assert.True(AwModalHost.HasOpenModal);
            var pinSnap = Inspect(BuildNode(new AwModalOverlay()));
            Assert.Contains("输入 PIN 码", pinSnap.Texts);
            Assert.Contains(pinSnap.Texts, t => t.Contains("iPhone 16 Pro"));
            AwModalHost.DismissTop();
            Assert.Null(await pinTask);
            Assert.False(AwModalHost.HasOpenModal);

            // 4. AwLocalSendListeningDialog open/dismiss
            AwLocalSendListeningDialog.Show(service: null, port: 53317, deviceAlias: "TestMac");
            Assert.True(AwModalHost.HasOpenModal);
            var listenSnap = Inspect(BuildNode(new AwModalOverlay()));
            Assert.Contains("LocalSend 接收", listenSnap.Texts);
            Assert.Contains("TestMac", listenSnap.Texts);
            AwModalHost.DismissTop();
            Assert.False(AwModalHost.HasOpenModal);

            // 5. AwGitAddRepositoryDialog modal open/dismiss
            var gitAddTask = AwGitAddRepositoryDialog.ShowAsync();
            Assert.True(AwModalHost.HasOpenModal);
            var gitAddSnap = Inspect(BuildNode(new AwModalOverlay()));
            Assert.Contains("添加 Git 仓库", gitAddSnap.Texts);
            Assert.Contains("添加仓库", gitAddSnap.Texts);
            AwModalHost.DismissTop();
            Assert.Null(await gitAddTask);
            Assert.False(AwModalHost.HasOpenModal);

            // 6. AwConsentDialogs: Copilot privacy, SFTP key, PrivacyPolicy text, DatabaseOptimization
            var copilotTask = AwConsentDialogs.ShowCopilotPrivacyConsentAsync("OpenAI", "https://api.openai.com/v1");
            Assert.True(AwModalHost.HasOpenModal);
            var copilotSnap = Inspect(BuildNode(new AwModalOverlay()));
            Assert.Contains("OpenAI", copilotSnap.Texts);
            Assert.Contains("https://api.openai.com/v1", copilotSnap.Texts);
            Assert.Contains("允许发送", copilotSnap.Texts);
            AwModalHost.DismissTop();
            Assert.False(await copilotTask);

            var sftpTask = AwConsentDialogs.ShowSftpPrivateKeyConsentAsync("prod.example.com", "/Users/test/.ssh/id_ed25519");
            Assert.True(AwModalHost.HasOpenModal);
            var sftpSnap = Inspect(BuildNode(new AwModalOverlay()));
            Assert.Contains("prod.example.com", sftpSnap.Texts);
            Assert.Contains("/Users/test/.ssh/id_ed25519", sftpSnap.Texts);
            Assert.Contains("允许并连接", sftpSnap.Texts);
            AwModalHost.DismissTop();
            Assert.False(await sftpTask);

            var ppId = AwConsentDialogs.ShowPrivacyPolicyDialog();
            Assert.True(AwModalHost.HasOpenModal);
            var ppSnap = Inspect(BuildNode(new AwModalOverlay()));
            Assert.Contains("隐私政策", ppSnap.Texts);
            Assert.DoesNotContain("未找到随包隐私政策文本", ppSnap.JoinedText);
            AwModalHost.Close(ppId);
            Assert.False(AwModalHost.HasOpenModal);

            var dbId = AwConsentDialogs.ShowDatabaseOptimizationDialog(null);
            Assert.True(AwModalHost.HasOpenModal);
            var dbSnap = Inspect(BuildNode(new AwModalOverlay()));
            Assert.Contains("数据库空间优化", dbSnap.Texts);
            Assert.Contains("开始优化", dbSnap.Texts);
            AwModalHost.Close(dbId);
            Assert.False(AwModalHost.HasOpenModal);
        }
        finally
        {
            AwModalHost.CloseAll();
        }
    }

    // ── Test 7: Conversion Options + Real SkiaSharp ──

    [Fact]
    public void ConversionOptions_RealSkiaSharp_ConvertsPngToJpegAndWebp()
    {
        var pngPath = CreateTempPng("source_icon.png", 32, 32);
        var jpegPath = Path.Combine(_tempDir, "source_icon.jpg");
        var webpPath = Path.Combine(_tempDir, "source_icon.webp");

        try
        {
            // Verify dialog opens cleanly inside AwModalHost with all 4 formats
            AwCoreDialogs.ShowConversionOptionsDialog([pngPath]);
            Assert.True(AwModalHost.HasOpenModal);
            var modalSnap = Inspect(BuildNode(new AwModalOverlay()));
            Assert.Contains("格式转换", modalSnap.Texts);
            Assert.Contains("PNG", modalSnap.Texts);
            Assert.Contains("JPEG", modalSnap.Texts);
            Assert.Contains("WebP", modalSnap.Texts);
            Assert.Contains("BMP", modalSnap.Texts);
            Assert.Contains("开始转换", modalSnap.Texts);
        }
        finally
        {
            AwModalHost.CloseAll();
        }

        // Real SkiaSharp decode & encode to JPEG and WebP on disk
        using (var srcBmp = SKBitmap.Decode(pngPath))
        {
            Assert.NotNull(srcBmp);
            Assert.Equal(32, srcBmp!.Width);
            Assert.Equal(32, srcBmp.Height);

            using var img = SKImage.FromBitmap(srcBmp);
            using (var jpgData = img.Encode(SKEncodedImageFormat.Jpeg, 90))
            {
                Assert.NotNull(jpgData);
                using var fs = File.Create(jpegPath);
                jpgData!.SaveTo(fs);
            }
            using (var webpData = img.Encode(SKEncodedImageFormat.Webp, 90))
            {
                Assert.NotNull(webpData);
                using var fs = File.Create(webpPath);
                webpData!.SaveTo(fs);
            }
        }

        // Validate real output bytes & re-decode dimensions
        var jpgBytes = File.ReadAllBytes(jpegPath);
        Assert.True(jpgBytes.Length > 100);
        Assert.Equal(0xFF, jpgBytes[0]);
        Assert.Equal(0xD8, jpgBytes[1]);
        Assert.Equal(0xFF, jpgBytes[2]);

        var webpBytes = File.ReadAllBytes(webpPath);
        Assert.True(webpBytes.Length > 50);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(webpBytes, 0, 4));
        Assert.Equal("WEBP", System.Text.Encoding.ASCII.GetString(webpBytes, 8, 4));

        using var decodedJpg = SKBitmap.Decode(jpegPath);
        using var decodedWebp = SKBitmap.Decode(webpPath);
        Assert.Equal(32, decodedJpg?.Width);
        Assert.Equal(32, decodedWebp?.Width);
    }

    // ── Test 8: BatchRename & Compress Real Disk Verification ──

    [Fact]
    public async Task BatchRename_And_Compress_RealDiskVerification()
    {
        var workDir = Path.Combine(_tempDir, "ops_work");
        Directory.CreateDirectory(workDir);
        var f1 = Path.Combine(workDir, "alpha_one.txt");
        var f2 = Path.Combine(workDir, "alpha_two.txt");
        File.WriteAllText(f1, "payload-1");
        File.WriteAllText(f2, "payload-2");

        var fs = new LocalTestFileService(workDir);
        var entries = new[] { LocalTestFileService.BuildEntry(f1), LocalTestFileService.BuildEntry(f2) };

        var previousAccess = FeatureAccess.Current;
        using var allowedAccess = new FeatureAccessService(subscription: null, store: null, enabled: false);
        FeatureAccess.Current = allowedAccess;

        try
        {
            // 1. Real AwBatchRenameDialog async preview + rule chain + safe disk execution via services
            var renameSvc = new BatchRenameService(fs);
            var historySvc = new FileOperationHistoryService(fs, batchRename: renameSvc);
            var operationSvc = new BatchRenameOperationService(renameSvc, historySvc, new BackgroundTaskManager(null));

            var (modalId, content) = AwBatchRenameDialog.ShowForTest(
                renameSvc, operationSvc, historySvc, settingsService: null,
                entries, postToUi: static action => action(), previewDebounceMs: 0);
            Assert.NotEqual(0, modalId);
            Assert.NotNull(content);
            Assert.True(AwModalHost.HasOpenModal);

            if (content!.InFlightPreviewTask is { } initialPreview)
                await initialPreview;

            var initialSnap = Inspect(BuildNode(new AwModalOverlay()));
            Assert.Contains("批量重命名", initialSnap.Texts);
            Assert.Contains("重命名 0 项", initialSnap.Texts);
            Assert.False(content.CanApply);

            content.SetSelectedRuleType(BatchRenameRuleType.FindReplace);
            content.MutateSelectedRule(r =>
            {
                r.FindText = "alpha";
                r.ReplaceText = "beta";
            });
            if (content.InFlightPreviewTask is { } updatedPreview)
                await updatedPreview;

            Assert.NotNull(content.CurrentPlan);
            Assert.True(content.CurrentPlan!.CanExecute);
            Assert.True(content.CanApply);

            var readySnap = Inspect(BuildNode(new AwModalOverlay()));
            Assert.Contains("批量重命名", readySnap.Texts);
            Assert.Contains("重命名 2 项", readySnap.Texts);
            Assert.Contains("取消", readySnap.Texts);

            var renameResult = await content.ExecuteAsync();
            Assert.NotNull(renameResult);
            Assert.Equal(2, renameResult!.SuccessCount);
            Assert.Equal(0, renameResult.FailedCount);
            Assert.True(content.CanUndo);

            var doneSnap = Inspect(BuildNode(new AwModalOverlay()));
            Assert.Contains("撤销本次重命名", doneSnap.Texts);
            Assert.Contains("完成", doneSnap.Texts);
            AwModalHost.CloseAll();

            var r1 = Path.Combine(workDir, "beta_one.txt");
            var r2 = Path.Combine(workDir, "beta_two.txt");
            Assert.False(File.Exists(f1));
            Assert.False(File.Exists(f2));
            Assert.True(File.Exists(r1));
            Assert.True(File.Exists(r2));
            Assert.Equal("payload-1", File.ReadAllText(r1));
            Assert.Equal("payload-2", File.ReadAllText(r2));

            // 2. Real ArchiveService CompressAsync on disk
            IArchiveService archiveSvc = new ArchiveService();
            var zipPath = await archiveSvc.CompressAsync(new CompressOptions
            {
                Format = ArchiveFormat.Zip,
                ArchiveName = "renamed_bundle",
                OutputDirectory = workDir,
                SourcePaths = [r1, r2]
            });
            Assert.True(File.Exists(zipPath));
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                Assert.Equal(2, zip.Entries.Count);
                var e1 = zip.GetEntry("beta_one.txt");
                var e2 = zip.GetEntry("beta_two.txt");
                Assert.NotNull(e1);
                Assert.NotNull(e2);
                using var s1 = new StreamReader(e1!.Open());
                Assert.Equal("payload-1", s1.ReadToEnd());
            }

            // 3. Verify public AwCoreDialogs entry points & PremiumFeature gating in AwModalHost
            AwCoreDialogs.ShowBatchRenameDialog(renameSvc, [LocalTestFileService.BuildEntry(r1)]);
            Assert.True(AwModalHost.HasOpenModal);
            var brSnap = Inspect(BuildNode(new AwModalOverlay()));
            Assert.Contains("批量重命名", brSnap.Texts);
            Assert.Contains("原名称", brSnap.Texts);
            Assert.Contains("新名称", brSnap.Texts);
            Assert.Contains("重命名 0 项", brSnap.Texts);
            Assert.Contains("取消", brSnap.Texts);
            AwModalHost.CloseAll();

            using (var deniedAccess = new FeatureAccessService(subscription: null, store: null, enabled: true))
            {
                FeatureAccess.Current = deniedAccess;
                AwCoreDialogs.ShowBatchRenameDialog(renameSvc, [LocalTestFileService.BuildEntry(r1)]);
                Assert.False(AwModalHost.HasOpenModal);
            }
            FeatureAccess.Current = allowedAccess;

            AwCoreDialogs.ShowCompressDialog(archiveSvc, [r1, r2]);
            Assert.True(AwModalHost.HasOpenModal);
            var cpSnap = Inspect(BuildNode(new AwModalOverlay()));
            Assert.Contains("压缩文件", cpSnap.Texts);
            Assert.Contains("开始压缩", cpSnap.Texts);
        }
        finally
        {
            AwModalHost.CloseAll();
            FeatureAccess.Current = previousAccess;
        }
    }

    // ── Test 9: All Workspaces ──

    [Fact]
    public async Task AllWorkspaces_Home_Disks_Network_Git_AiFiveModes_Copilot_FileDelivery_Subscription()
    {
        var repoDir = Path.Combine(_tempDir, "sample_repo");
        Directory.CreateDirectory(repoDir);
        RunGit(repoDir, "init");
        RunGit(repoDir, "config", "user.email", "test@example.com");
        RunGit(repoDir, "config", "user.name", "Test User");
        var readme = Path.Combine(repoDir, "README.md");
        File.WriteAllText(readme, "# Initial\n");
        RunGit(repoDir, "add", "README.md");
        RunGit(repoDir, "commit", "-m", "initial commit");
        File.AppendAllText(readme, "\nmodified line\n");

        var gitStatus = new GitStatusService();
        var (vm, sp, settings, _) = CreateTestEnvironment(configure: sc =>
        {
            sc.AddSingleton<IGitStatusService>(gitStatus);
            sc.AddSingleton<IGitWorkspaceService>(s => new GitWorkspaceService(s.GetRequiredService<ISettingsService>(), gitStatus));
        });
        await using var _ = sp;
        using var __ = gitStatus;

        // 1. HomeDashboardView
        var home = new HomeDashboardView(vm, sp, _ => { }, _ => { });
        var homeSnap = Inspect(BuildNode(home));
        Assert.NotEmpty(homeSnap.Texts);
        Assert.Contains("search-input", homeSnap.Classes);

        // 2. DiskManagementView
        var disks = new DiskManagementView(vm, _ => { });
        var disksSnap = Inspect(BuildNode(disks));
        Assert.Contains("disk-list-pane", disksSnap.Classes);

        // 3. NetworkView
        var network = new NetworkView(sp, _ => { });
        var netSnap = Inspect(BuildNode(network));
        Assert.Contains("网络", netSnap.Texts);
        Assert.Contains("连接服务器", netSnap.Texts);
        Assert.Contains("net-card", netSnap.Classes);

        // 4. GitWorkspaceView with real temp git repo
        var gitWsSvc = sp.GetRequiredService<IGitWorkspaceService>();
        await gitWsSvc.AddRepositoriesAsync([repoDir]);
        var repos = gitWsSvc.Repositories;
        Assert.Contains(repos, r => r.Root.TrimEnd('/') == repoDir.TrimEnd('/'));

        var gitView = new GitWorkspaceView(sp, repoDir) { OnAddRepositoryRequest = () => { } };
        var gitType = gitView.GetType();
        gitType.GetField("_repos", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(gitView, repos.ToList());
        gitType.GetField("_selectedRoot", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(gitView, repos[0].Root);
        gitType.GetField("_loaded", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(gitView, true);
        var gitSnap = Inspect(BuildNode(gitView));
        Assert.Contains("sample_repo", gitSnap.Texts);
        Assert.Contains(gitSnap.Texts, t => t.Contains("历史"));
        Assert.NotNull(gitView.OnAddRepositoryRequest);

        // 5. AiSearchView across ALL 5 modes
        foreach (var mode in new[] { "faces", "category", "location", "time", "text" })
        {
            var ai = new AiSearchView(_ => { }, sp, initialMode: mode);
            Assert.Equal(mode, ai.ActiveMode);
            var aiSnap = Inspect(BuildNode(ai));
            Assert.Contains("ai-mode-track", aiSnap.Classes);
            Assert.Contains("人物", aiSnap.Texts);
            Assert.Contains("分类", aiSnap.Texts);
            Assert.Contains("地点", aiSnap.Texts);
            Assert.Contains("时间", aiSnap.Texts);
            Assert.Contains("文字搜索", aiSnap.Texts);
        }

        // 6. CopilotPanelView
        var copilot = new CopilotPanelView(() => { }, sp);
        var copilotSnap = Inspect(BuildNode(copilot));
        Assert.Contains("copilot-floating-panel", copilotSnap.Classes);
        Assert.Contains("copilot-composer-box", copilotSnap.Classes);

        // 7. FileDeliveryView: staging does NOT delete original file on disk
        var stagedFile = Path.Combine(_tempDir, "keep_me.txt");
        File.WriteAllText(stagedFile, "do not delete");
        var delivery = new FileDeliveryView(initialItems: []);
        Assert.Equal(1, delivery.AddFilesToStaging([stagedFile]));
        Assert.Single(delivery.StagingPaths);
        Assert.Equal(stagedFile, delivery.StagingPaths[0]);
        var deliverySnap = Inspect(BuildNode(delivery));
        Assert.Contains("暂存", deliverySnap.Texts);
        delivery.ClearStaging();
        Assert.Empty(delivery.StagingPaths);
        Assert.True(File.Exists(stagedFile));
        Assert.Equal("do not delete", File.ReadAllText(stagedFile));

        // 8. SubscriptionView
        var closed = false;
        var featureAccess = new FeatureAccessService(null, null, enabled: false);
        var subView = new SubscriptionView(featureAccess, () => closed = true, PremiumFeature.BatchRename);
        var subNode = BuildNode(subView);
        var subSnap = Inspect(subNode);
        Assert.Contains("settings-group", subSnap.Classes);
        Assert.Contains(subSnap.Texts, t => t.Contains("Pro"));
        // Verify close callback button exists and works
        var closeBtn = FindByTitle(subNode, "关闭 (Esc)");
        Assert.NotNull(closeBtn);
        closeBtn!.OnClick?.Invoke(new PointerEvent("click", false));
        Assert.True(closed);
    }

    private static string? TryGetAttribute(ElementNode el, string name)
    {
        try
        {
            return el.Attributes[name]?.ToString();
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    private static ElementNode? FindByTitle(Node? node, string title)
    {
        if (node is ElementNode el)
        {
            if (string.Equals(TryGetAttribute(el, "title"), title, StringComparison.Ordinal))
                return el;
            foreach (var child in el.Children)
            {
                var found = FindByTitle(child, title);
                if (found != null) return found;
            }
        }
        return null;
    }

    // ── Test 10: Settings (12 pages × Light/Dark/ThemedBackdrop × 4 locales) ──

    [Fact]
    public async Task Settings_AllTwelvePages_LightDarkThemedBackdrop_AndFourLocales()
    {
        var (vm, sp, _, _) = CreateTestEnvironment(configure: sc =>
        {
            sc.AddSingleton<ILocalizationService>(s => new LocalizationService(s.GetRequiredService<ISettingsService>()));
        });
        await using var _ = sp;

        // Verify known alias normalizes cleanly onto the 12 canonical AwSettingsView sections.
        // Note: "network" currently falls back to "general" (reported as a production gap).
        Assert.Equal("integrations", AwSettingsView.NormalizeSectionKey("localsend"));

        string[] sections =
        [
            "general", "appearance", "display", "sidebar", "files", "search",
            "openwith", "integrations", "plugins", "copilot", "shortcuts", "about"
        ];
        Assert.Equal(12, sections.Length);

        var themes = new (bool Dark, bool ThemedBackdrop)[]
        {
            (false, false),
            (true, false),
            (false, true),
            (true, true)
        };

        var settingsView = new AwSettingsView(vm, sp, () => { });

        foreach (var (dark, themed) in themes)
        {
            ThemeStylesheet.Apply(dark, themed);
            foreach (var section in sections)
            {
                settingsView.SelectSection(section);
                var snap = Inspect(BuildNode(settingsView));
                Assert.True(snap.Texts.Count > 0, $"Empty Settings section '{section}' for dark={dark}, themed={themed}");
                Assert.Contains("settings-nav-item", snap.Classes);
                Assert.Contains("active", snap.Classes);
                if (!themed)
                    Assert.Contains("--settings-card-css-shadow: var(--shadow-settings)", dark ? ThemeStylesheet.DarkTokens : ThemeStylesheet.LightTokens);
                else
                    Assert.Contains("backdrop-filter:blur(var(--themed-card-glass-blur))", snap.JoinedStyles);
            }
        }

        // Verify all 4 locales load core keys cleanly without throwing
        string[] locales = ["zh-CN", "zh-TW", "en-US", "fr-FR"];
        string[] keys = ["settings.title", "preview.plugin.find", "app.name", "common.cancel"];
        foreach (var locale in locales)
        {
            var culture = CultureInfo.GetCultureInfo(locale);
            foreach (var key in keys)
            {
                var value = LocalizationCatalog.Get(key, culture);
                Assert.False(string.IsNullOrWhiteSpace(value), $"Empty localization for '{key}' in {locale}");
            }
            Assert.NotEqual("preview.plugin.find", LocalizationCatalog.Get("preview.plugin.find", culture));
        }
    }

    // ── Test 11: BreadcrumbBar, Toolbar Popovers, StatusBar ──

    [Fact]
    public async Task BreadcrumbBar_And_ToolbarPopovers_And_StatusBar_BuildCleanly()
    {
        var (vm, sp, _, _) = CreateTestEnvironment();
        await using var _ = sp;

        // 1. BreadcrumbBarView
        var bc = new BreadcrumbBarView(vm, _ => { });
        var bcSnap = Inspect(BuildNode(bc));
        Assert.NotEmpty(bcSnap.Styles);

        // 2. FinderToolbarView with all 3 popovers ("new", "sort", "more") + RemoteEditButton visible
        var toolbar = new FinderToolbarView(vm)
        {
            IsRemoteEditVisible = true,
            OnRemoteEditClick = () => { }
        };
        foreach (var dd in new[] { "sort", "more", "new" })
        {
            toolbar.ForceOpenDropdown = dd;
            var tbSnap = Inspect(BuildNode(toolbar));
            Assert.NotEmpty(tbSnap.Texts);
            Assert.Contains("toolbar-popup", tbSnap.Classes);
        }

        // Also cover the fallback layout before a view model is available.
        var fallbackToolbar = new FinderToolbarView(null) { ForceOpenDropdown = "new" };
        var newSnap = Inspect(BuildNode(fallbackToolbar));
        Assert.Contains("toolbar-popup", newSnap.Classes);
        Assert.Contains("新建文件夹", newSnap.Texts);

        // RemoteEdit button visible when IsRemoteEditVisible = true and OnRemoteEditClick is wired
        toolbar.ForceOpenDropdown = null;
        var baseTbSnap = Inspect(BuildNode(toolbar));
        Assert.Contains("编辑同步", baseTbSnap.Texts);
        Assert.Contains(baseTbSnap.Titles, t => t.Contains("查看远程文件编辑同步状态"));

        // 3. WorkspaceStatusBarView: summary + zero engine watermark
        var status = new WorkspaceStatusBarView(vm) { SummaryOverride = "共 42 项" };
        var stSnap = Inspect(BuildNode(status));
        Assert.Contains("ws-status-bar", stSnap.Classes);
        Assert.Contains("共 42 项", stSnap.Texts);
        Assert.DoesNotContain("AwAUI", stSnap.JoinedText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Avalonia", stSnap.JoinedText, StringComparison.OrdinalIgnoreCase);
    }

    // ── Test 12: WorkspacePaneGrid All 5 Layouts ──

    [Fact]
    public void WorkspacePaneGrid_AllFiveLayouts_BuildCleanly()
    {
        static Node MakePane(string label) => new Div { Children = { new Span(label) } };

        var expectedCounts = new (PaneLayoutMode Mode, int Panes, int Splitters)[]
        {
            (PaneLayoutMode.Single, 1, 0),
            (PaneLayoutMode.SplitHorizontal, 2, 1),
            (PaneLayoutMode.SplitVertical, 2, 1),
            (PaneLayoutMode.ThreePanes, 3, 2),
            (PaneLayoutMode.Quad, 4, 3)
        };

        foreach (var (mode, paneCount, splitterCount) in expectedCounts)
        {
            var panes = Enumerable.Range(0, 4).Select(i => MakePane($"pane-{i}")).ToArray();
            var grid = new WorkspacePaneGrid { Layout = mode, Panes = panes, ActiveIndex = 0 };
            var snap = Inspect(BuildNode(grid));

            for (var i = 0; i < paneCount; i++)
                Assert.Contains($"pane-{i}", snap.Texts);
            if (paneCount < 4)
                Assert.DoesNotContain($"pane-{paneCount}", snap.Texts);

            var actualSplitters = snap.Titles.Count(t => t.Contains("拖动调整"));
            Assert.Equal(splitterCount, actualSplitters);

            if (mode != PaneLayoutMode.Single)
            {
                var activeSurfaceCount = snap.Classes.Contains("active") ? 1 : 0;
                Assert.Equal(1, activeSurfaceCount);
                Assert.Contains("workspace-inactive-overlay", snap.Classes);
            }
        }
    }

    private sealed class ScopeLifetimeSpy : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task BreadcrumbBarView_PropsEqualAndAdoptProps_ReactToPathEditRequestSeq()
    {
        var (vm, sp, _, _) = CreateTestEnvironment();
        await using var _ = sp;

        var a = new BreadcrumbBarView(vm, _ => { }) { PathEditRequestSeq = 0 };
        var b = new BreadcrumbBarView(vm, _ => { }) { PathEditRequestSeq = 1 };

        var propsEqual = typeof(BreadcrumbBarView).GetMethod("PropsEqual", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var adoptProps = typeof(BreadcrumbBarView).GetMethod("AdoptProps", BindingFlags.Instance | BindingFlags.NonPublic)!;

        Assert.False((bool)propsEqual.Invoke(a, [b])!);
        adoptProps.Invoke(a, [b]);
        Assert.Equal(1, a.PathEditRequestSeq);
        Assert.True((bool)propsEqual.Invoke(a, [b])!);
    }

    [Fact]
    public async Task MainShellView_TabScopes_RemainAliveUntilCloseTabCore()
    {
        var createdSpies = new List<ScopeLifetimeSpy>();
        var (initialVm, sp, _, _) = CreateTestEnvironment(configure: sc =>
        {
            sc.AddScoped(_ =>
            {
                var spy = new ScopeLifetimeSpy();
                createdSpies.Add(spy);
                return spy;
            });
            sc.AddScoped(provider =>
            {
                provider.GetRequiredService<ScopeLifetimeSpy>();
                var fs = new LocalTestFileService(_tempDir);
                var settings = provider.GetRequiredService<ISettingsService>();
                var pm = provider.GetRequiredService<PluginManager>();
                return new FileListViewModel(
                    new NavigationViewModel(fs),
                    new FileOpsViewModel(fileService: fs),
                    new SearchViewModel(),
                    new ArchiveViewModel(),
                    new AiViewModel(),
                    new PinnedFoldersViewModel(),
                    new SortFilterViewModel(),
                    fs, null, null, null, null, null, null, null,
                    settings, null, null, null, null, null, null, null, null, null, null, null, null, pm);
            });
        });
        await using var _ = sp;

        var mainVm = new MainWindowViewModel(initialVm);
        var shell = new MainShellView(mainVm, sp);
        var createTab = typeof(MainShellView).GetMethod("CreateAndAddTab", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var closeTab = typeof(MainShellView).GetMethod("CloseTabCore", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var tab1 = (ExplorerTabViewModel)createTab.Invoke(shell, [_tempDir, false, false, null, false, null, null, false])!;
        var tab2 = (ExplorerTabViewModel)createTab.Invoke(shell, [_tempDir, false, false, null, false, null, null, false])!;

        Assert.Equal(2, createdSpies.Count);
        Assert.All(createdSpies, spy => Assert.False(spy.Disposed));

        // Ensure navigating/refreshing does not hit a disposed DI scope / CTS
        await tab1.FileList.RefreshAsync();
        await tab2.FileList.RefreshAsync();

        closeTab.Invoke(shell, [tab1]);
        Assert.True(createdSpies[0].Disposed);
        Assert.False(createdSpies[1].Disposed);

        closeTab.Invoke(shell, [tab2]);
        Assert.True(createdSpies[1].Disposed);
    }

    [Fact]
    public async Task FinderToolbarView_TagOverflow_RendersMoreButtonAndOverflowPopover()
    {
        var (vm, sp, _, _) = CreateTestEnvironment();
        await using var _ = sp;

        vm.ShowToolbarTags = true;
        vm.SidebarTags.Clear();
        for (var i = 1; i <= 10; i++)
        {
            vm.SidebarTags.Add(new FileTag($"标签收藏夹{i}", "#0284C7", FileTagKind.Custom, ColorId: (i % 6) + 1));
        }

        var toolbar = new FinderToolbarView(vm);
        var snap = Inspect(BuildNode(toolbar));
        Assert.Contains("tag-toolbar-more", snap.Classes);

        vm.IsInfoPanelVisible = true;
        var infoOpenSnap = Inspect(BuildNode(toolbar));
        Assert.Contains("tag-toolbar-item", infoOpenSnap.Classes);
        Assert.Contains("tag-toolbar-more", infoOpenSnap.Classes);
        vm.IsInfoPanelVisible = false;

        toolbar.ForceOpenDropdown = "tags-overflow";
        var overflowSnap = Inspect(BuildNode(toolbar));
        Assert.Contains("tags-overflow-popup", overflowSnap.Classes);
        Assert.Contains("收藏夹", overflowSnap.Texts);
        Assert.Contains("管理", overflowSnap.Texts);
        Assert.Contains("标签收藏夹10", overflowSnap.Texts);
    }

    [Fact]
    public async Task BreadcrumbBarView_SuggestionRow_MatchesAvaloniaTypographyAndMetrics()
    {
        var (vm, sp, _, _) = CreateTestEnvironment();
        await using var _ = sp;
        await vm.NavigateToAsync(_tempDir);

        var bc = new BreadcrumbBarView(vm, _ => { }) { ForceEditing = true };
        var suggestionsField = typeof(BreadcrumbBarView).GetField("_suggestions", BindingFlags.Instance | BindingFlags.NonPublic)!;
        suggestionsField.SetValue(bc, new OmniboxSuggestion[]
        {
            new(OmniboxSuggestionKind.Path, "Desktop", "/Users/demo/Desktop", "/Users/demo/Desktop", MacExplorer.Assets.Icons.Folder, "#0284C7")
        });

        var snap = Inspect(BuildNode(bc));
        Assert.Contains("omnibox-popup", snap.Classes);
        Assert.Contains("Desktop", snap.Texts);
        Assert.Contains("/Users/demo/Desktop", snap.Texts);
        Assert.Contains(snap.Styles, s => s.Contains("min-height:44px"));
        Assert.Contains(snap.Styles, s => s.Contains("font-size:13px"));
        Assert.Contains(snap.Styles, s => s.Contains("font-size:11px"));
    }

    [Fact]
    public async Task HeaderFilterVm_UsesAllRawOptionsAndKeepsAlternativesAfterSelection()
    {
        var (vm, sp, _, _) = CreateTestEnvironment();
        await using var _ = sp;
        for (var i = 0; i < 32; i++)
            File.WriteAllText(Path.Combine(_tempDir, $"Alpha{i:D2}.f{i:D2}"), "synthetic");
        File.WriteAllText(Path.Combine(_tempDir, "Beta.txt"), "synthetic");
        await vm.NavigateToAsync(_tempDir);
        Assert.Equal(33, vm.Entries.Count);

        var legacyCallbackCalls = 0;
        var header = new FileListHeaderView(vm)
        {
            Entries = vm.Entries,
            OnFilterChanged = (_, _) => legacyCallbackCalls++
        };
        header.OpenFilterPopupForTest("Type");
        var options = Options(header);
        Assert.Equal(33, options.Count);
        var txt = Assert.Single(options, n => TryGetAttribute(n, "data-filter-key") == ".txt");
        ((Div)txt).OnClick!(new PointerEvent("click", false));
        Assert.Equal("Beta.txt", Assert.Single(vm.Entries).Name);
        Assert.True(vm.ColumnFilters.Selection(SortField.Type).Contains(".txt"));
        Assert.Equal(0, legacyCallbackCalls);

        options = Options(header);
        Assert.Equal(33, options.Count);
        var other = Assert.Single(options, n => TryGetAttribute(n, "data-filter-key") == ".f31");
        ((Div)other).OnClick!(new PointerEvent("click", false));
        Assert.Equal(2, vm.Entries.Count);
        vm.ClearColumnFilter(SortField.Type);
        Assert.Equal(33, vm.Entries.Count);
        Assert.Equal(0, legacyCallbackCalls);
        Assert.All(Options(header), node => Assert.Equal("false", TryGetAttribute(node, "aria-checked")));

        static List<ElementNode> Options(FileListHeaderView view)
        {
            var nodes = new List<ElementNode>();
            Walk(view.BuildForTest());
            return nodes;
            void Walk(Node? node)
            {
                if (node is AwBackdropGlassSurface glass) { Walk(glass.Child); return; }
                if (node is not ElementNode element) return;
                if (TryGetAttribute(element, "data-filter-key") is not null) nodes.Add(element);
                foreach (var child in element.Children) Walk(child);
            }
        }
    }

    [Fact]
    public void MacNativeContextMenuHost_PositionsExtendOutsideParentWindowAndClampToScreen()
    {
        // Parent window ends at x=1280, y=800; screen visible frame is 1920x1080.
        var screen = new global::AwAUI.Rect(0f, 25f, 1920f, 1055f);
        var (x, y) = MacExplorer.AwAUI.Platform.MacOS.MacNativeContextMenuHost.ComputePopupPosition(
            screen, anchorX: 1220f, anchorY: 650f, contentWidth: 232f, contentHeight: 380f);

        // Must NOT be clamped back inside 1280x800 parent window!
        Assert.Equal(1220f, x);
        Assert.Equal(650f, y);
        Assert.True(x + 232f > 1280f);
        Assert.True(y + 380f > 800f);

        // Near actual screen bottom-right edge, must clamp to screen visible frame (8px margin).
        var (cx, cy) = MacExplorer.AwAUI.Platform.MacOS.MacNativeContextMenuHost.ComputePopupPosition(
            screen, anchorX: 1850f, anchorY: 1000f, contentWidth: 232f, contentHeight: 380f);
        Assert.Equal(1920f - 232f - 8f, cx);
        Assert.Equal(1080f - 380f - 8f, cy);

        // Submenu opens to the right of parent menu when screen has space, flips left at screen edge.
        var (srx, _) = MacExplorer.AwAUI.Platform.MacOS.MacNativeContextMenuHost.ComputeSubmenuPosition(
            screen, parentMenuLeft: 1220f, parentMenuRight: 1452f, parentRowTopScreen: 740f, submenuWidth: 200f, submenuHeight: 160f);
        Assert.Equal(1456f, srx);

        var (slx, _) = MacExplorer.AwAUI.Platform.MacOS.MacNativeContextMenuHost.ComputeSubmenuPosition(
            screen, parentMenuLeft: 1680f, parentMenuRight: 1912f, parentRowTopScreen: 740f, submenuWidth: 200f, submenuHeight: 160f);
        Assert.Equal(1476f, slx);
    }

    [Fact]
    public void SidebarRailMargins_AndWindowOutline_MatchOldAvaloniaParity()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var sidebarSrc = File.ReadAllText(Path.Combine(repoRoot, "Views", "FinderSidebarView.axaml.cs"));
        var shellSrc = File.ReadAllText(Path.Combine(repoRoot, "Views", "MainWindow.axaml.cs"));
        var themeSrc = File.ReadAllText(Path.Combine(repoRoot, "Styles", "ThemeStylesheet.cs"));

        // Expanded sidebar: 4,8,12,4 inside 8px host -> left 12px, right 8px, bottom 12px
        Assert.Contains("margin: 4px 8px 12px 4px;", sidebarSrc);
        // Rail sidebar: 4,0,12,0 inside 8px host -> left 8px, right 0px, bottom 12px
        Assert.Matches(@"\.fsb-root\.rail-mode\s*\{[^}]*margin:\s*4px 0 12px 0;", sidebarSrc);

        // Workspace host restores PaneLayoutHost 8px horizontal inset (and 8px bottom in split mode)
        Assert.Contains("var hostPad = isMultiPane ? \"0 8px 8px 8px\" : \"0 8px 0 8px\";", shellSrc);

        // macOS window outline uses DrawingSurface subpixel stroke rather than CSS border:0.5px Div
        Assert.DoesNotContain("border:0.5px solid var(--window-border);", shellSrc);
        Assert.Contains("ctx.DrawingContext.StrokeRoundRect(in shape, strokeColor, new global::AwAUI.Graphics.Stroke(strokeThickness));", shellSrc);

        // .app-shell stays borderless and shadowless
        Assert.Matches(@"\.app-shell\s*\{[^}]*border:\s*none;[^}]*box-shadow:\s*none;", themeSrc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MillerColumns_StackedColumnsAndInlineDetail_AlwaysUseLiveFrostedGlass_EvenWithoutWallpaper(bool dark)
    {
        var prevDark = ThemeStylesheet.IsDark;
        var prevThemed = ThemeStylesheet.IsThemedBackdrop;
        try
        {
            ThemeStylesheet.Apply(dark: dark, themedBackdrop: false);
            Assert.False(ThemeStylesheet.IsThemedBackdrop);

            var rootDir = Path.Combine(_tempDir, dark ? "glass_dark_root" : "glass_light_root");
            var childDir = Path.Combine(rootDir, "sub");
            Directory.CreateDirectory(childDir);
            var filePath = Path.Combine(childDir, "readme.txt");
            File.WriteAllText(filePath, "glass");

            var folderEntry = LocalTestFileService.BuildEntry(childDir);
            var fileEntry = LocalTestFileService.BuildEntry(filePath);
            var col0 = new MillerColumnState { Index = 0, DirectoryPath = rootDir, Entries = [folderEntry], RawEntries = [folderEntry], ExpandedChildPath = childDir };
            var col1 = new MillerColumnState { Index = 1, DirectoryPath = childDir, Entries = [fileEntry], RawEntries = [fileEntry] };

            var view = new MillerColumnsView
            {
                Columns = [col0, col1],
                ActiveColumnIndex = 1,
                SelectedEntry = fileEntry,
                IsInlineDetailVisible = true
            };
            view.SetViewportWidthForTesting(960f);

            var built = BuildNode(view);

            // Collect all AwBackdropGlassSurface instances in tree
            var glasses = new List<AwBackdropGlassSurface>();
            void CollectGlass(Node? n)
            {
                if (n is AwBackdropGlassSurface g) glasses.Add(g);
                if (n is ElementNode en)
                    foreach (var ch in en.Children) CollectGlass(ch);
            }
            CollectGlass(built);

            // Column 0 has NO glass; Column 1 (stacked) + Inline Detail pane BOTH ALWAYS have live frosted glass!
            Assert.Equal(2, glasses.Count);
            var expectedTint = dark
                ? global::AwAUI.Color.FromRgba(27, 29, 33, 204)    // #CC1B1D21
                : global::AwAUI.Color.FromRgba(255, 255, 255, 214); // #D6FFFFFF

            foreach (var g in glasses)
            {
                Assert.True(g.ForceLiveBlur);
                Assert.True(g.LeftCornersOnly);
                Assert.Equal(18f, g.BlurRadius);
                Assert.Equal(12f, g.CornerRadius);
                Assert.False(g.DrawRim);
                Assert.Equal(expectedTint, g.TintColor);

                // Verify LeftCornersOnly emits 12px 0 0 12px border-radius on root & clipHost
                var glassNode = BuildNode(g);
                var glassSnap = Inspect(glassNode);
                Assert.Contains("border-radius:12px 0 0 12px", glassSnap.JoinedStyles);
            }

            // Confirm column 0 wrapper contains no AwBackdropGlassSurface
            var rootDiv = Assert.IsType<Div>(built);
            var col0Wrap = rootDiv.Children.OfType<Div>().First(d => Equals(d.Key, "miller-col-wrap:0"));
            var col0Glasses = new List<AwBackdropGlassSurface>();
            void CollectCol0(Node? n)
            {
                if (n is AwBackdropGlassSurface g) col0Glasses.Add(g);
                if (n is ElementNode en)
                    foreach (var ch in en.Children) CollectCol0(ch);
            }
            CollectCol0(col0Wrap);
            Assert.Empty(col0Glasses);
        }
        finally
        {
            ThemeStylesheet.Apply(dark: prevDark, themedBackdrop: prevThemed);
        }
    }

    [Fact]
    public void MillerColumns_StepSpring_ConvergesMonotonicallyToExactTarget()
    {
        float x = 320f;
        float v = 0f;
        const float target = 232f;
        float prevX = x;
        var steps = 0;

        while (MillerColumnsView.StepSpring(ref x, ref v, target, 16f, 1f / 60f) && steps < 300)
        {
            // Critically-damped spring starting from v=0 must decay monotonically without overshoot!
            Assert.True(x <= prevX + 0.001f, $"Expected monotonic decay: prev={prevX}, cur={x}");
            Assert.True(x >= target - 0.001f, $"Expected zero overshoot: x={x}, target={target}");
            prevX = x;
            steps++;
        }

        Assert.True(steps > 5 && steps < 120, $"Unexpected step count: {steps}");
        Assert.Equal(target, x);
        Assert.Equal(0f, v);
    }

    [Fact]
    public void MillerColumns_SpringAnimations_OpenPeekTruncateAndReducedMotion()
    {
        var prevReduced = MotionHelpers.ForceReducedMotionForTesting;
        try
        {
            var dir0 = Path.Combine(_tempDir, "anim_root");
            var dir1 = Path.Combine(dir0, "sub1");
            var dir2 = Path.Combine(dir1, "sub2");
            Directory.CreateDirectory(dir2);
            var f1 = Path.Combine(dir1, "a.txt");
            var f2 = Path.Combine(dir2, "b.txt");
            File.WriteAllText(f1, "a");
            File.WriteAllText(f2, "b");

            var eDir1 = LocalTestFileService.BuildEntry(dir1);
            var eDir2 = LocalTestFileService.BuildEntry(dir2);
            var eFile1 = LocalTestFileService.BuildEntry(f1);
            var eFile2 = LocalTestFileService.BuildEntry(f2);

            var col0 = new MillerColumnState { Index = 0, DirectoryPath = dir0, Entries = [eDir1], RawEntries = [eDir1] };
            var col1 = new MillerColumnState { Index = 1, DirectoryPath = dir1, Entries = [eDir2, eFile1], RawEntries = [eDir2, eFile1] };
            var col2 = new MillerColumnState { Index = 2, DirectoryPath = dir2, Entries = [eFile2], RawEntries = [eFile2] };

            var view = new MillerColumnsView
            {
                Columns = [col0],
                ActiveColumnIndex = 0,
                ReducedMotionOverrideForTesting = false
            };
            view.SetViewportWidthForTesting(520f);

            // 1. Initial layout snaps with zero animation
            _ = BuildNode(view);
            Assert.False(view.IsStackAnimating);
            Assert.Single(view.AnimSlots);
            Assert.Equal(0f, view.AnimSlots[0].CurrentX);

            // Selection-only update without changing targets/column count must NOT trigger animation
            view.SelectedEntry = eDir1;
            _ = BuildNode(view);
            Assert.False(view.IsStackAnimating);

            // 2. Opening a 2nd column spawns it right of TargetX and animates smoothly to TargetX
            col0.ExpandedChildPath = dir1;
            view.Columns = [col0, col1];
            view.ActiveColumnIndex = 1;
            _ = BuildNode(view);
            Assert.True(view.IsStackAnimating);
            Assert.Equal(2, view.AnimSlots.Count);
            Assert.True(view.AnimSlots[1].CurrentX > view.AnimSlots[1].TargetX + 20f);

            var guard = 0;
            while (view.IsStackAnimating && guard++ < 150)
                view.AdvanceAnimationStep(1f / 60f);
            Assert.False(view.IsStackAnimating);
            Assert.Equal(view.AnimSlots[1].TargetX, view.AnimSlots[1].CurrentX);

            // 3. Open 3rd column (folds column 0/1 in 520px viewport) then peek column 0
            col1.ExpandedChildPath = dir2;
            view.Columns = [col0, col1, col2];
            view.ActiveColumnIndex = 2;
            _ = BuildNode(view);
            guard = 0;
            while (view.IsStackAnimating && guard++ < 150)
                view.AdvanceAnimationStep(1f / 60f);
            Assert.False(view.IsStackAnimating);
            var foldedCol1X = view.AnimSlots[1].CurrentX;

            view.PeekingColumnIndex = 0;
            _ = BuildNode(view);
            Assert.True(view.IsStackAnimating);
            Assert.True(view.AnimSlots[1].TargetX > foldedCol1X + 20f);
            guard = 0;
            while (view.IsStackAnimating && guard++ < 150)
                view.AdvanceAnimationStep(1f / 60f);
            Assert.False(view.IsStackAnimating);
            Assert.Equal(view.AnimSlots[1].TargetX, view.AnimSlots[1].CurrentX);

            // 4. Truncating from 3 columns back to 1 moves col1 & col2 into exiting panes sliding off right
            view.PeekingColumnIndex = -1;
            col0.ExpandedChildPath = null;
            view.Columns = [col0];
            view.ActiveColumnIndex = 0;
            var exitBuilt = BuildNode(view);
            Assert.True(view.IsStackAnimating);
            Assert.Equal(2, view.ExitingPaneCount);
            // Exiting panes render as pointer-events:none cards
            var exitSnap = Inspect(exitBuilt);
            Assert.Contains("pointer-events:none", exitSnap.JoinedStyles);

            guard = 0;
            while (view.IsStackAnimating && guard++ < 150)
                view.AdvanceAnimationStep(1f / 60f);
            Assert.False(view.IsStackAnimating);
            Assert.Equal(0, view.ExitingPaneCount);

            // 4b. Opening & closing inline detail pane animates smoothly with exit slide-out
            view.SelectedEntry = eFile1;
            view.IsInlineDetailVisible = true;
            _ = BuildNode(view);
            Assert.True(view.IsStackAnimating);
            Assert.True(view.DetailCurrentX > view.DetailTargetX + 20f);
            guard = 0;
            while (view.IsStackAnimating && guard++ < 150)
                view.AdvanceAnimationStep(1f / 60f);
            Assert.False(view.IsStackAnimating);
            Assert.Equal(view.DetailTargetX, view.DetailCurrentX);

            view.IsInlineDetailVisible = false;
            var detailExitBuilt = BuildNode(view);
            Assert.True(view.IsStackAnimating);
            Assert.True(view.IsDetailExiting);
            Assert.Contains(Inspect(detailExitBuilt).Components, c => c is InfoPanelView);
            guard = 0;
            while (view.IsStackAnimating && guard++ < 150)
                view.AdvanceAnimationStep(1f / 60f);
            Assert.False(view.IsStackAnimating);
            Assert.False(view.IsDetailExiting);

            // 5. Reduced motion forces instant snap and IsStackAnimating == false (via MotionHelpers.ForceReducedMotionForTesting)
            view.ReducedMotionOverrideForTesting = null;
            void BuildWithReducedMotion()
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    MotionHelpers.ForceReducedMotionForTesting = true;
                    _ = BuildNode(view);
                    if (MotionHelpers.ForceReducedMotionForTesting == true)
                        return;
                }
            }

            col0.ExpandedChildPath = dir1;
            view.Columns = [col0, col1];
            view.ActiveColumnIndex = 1;
            BuildWithReducedMotion();
            Assert.False(view.IsStackAnimating);
            Assert.Equal(2, view.AnimSlots.Count);
            Assert.Equal(view.AnimSlots[1].TargetX, view.AnimSlots[1].CurrentX);

            // Truncating under reduced motion creates zero exiting panes
            col0.ExpandedChildPath = null;
            view.Columns = [col0];
            view.ActiveColumnIndex = 0;
            BuildWithReducedMotion();
            Assert.False(view.IsStackAnimating);
            Assert.Equal(0, view.ExitingPaneCount);
        }
        finally
        {
            MotionHelpers.ForceReducedMotionForTesting = prevReduced;
        }
    }

    [Fact]
    public void MillerColumns_AndFastFileList_FolderCoverCacheCapacity512_AndRepaintCoalescing()
    {
        // Shared static folder cover cache holds >= 512 entries without 64-entry LRU thrash
        Assert.True(MillerColumnsView.SharedFolderCoverCacheCapacity >= 512);
        var prefix = $"test-cover-{Guid.NewGuid():N}:";
        for (var i = 0; i < 200; i++)
            MillerColumnsView.SharedFolderCoverCache.Set($"{prefix}{i}", null);
        Assert.True(MillerColumnsView.SharedFolderCoverCache.Count >= 200);
        for (var i = 0; i < 200; i++)
            Assert.True(MillerColumnsView.SharedFolderCoverCache.TryGetValue($"{prefix}{i}", out _));

        // FastFileListView _folderCoverCache capacity is also >= 512
        var fastList = new FastFileListView();
        var cacheField = typeof(FastFileListView).GetField("_folderCoverCache", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var cacheObj = cacheField.GetValue(fastList)!;
        var maxEntriesField = cacheObj.GetType().GetField("_maxEntries", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True((int)maxEntriesField.GetValue(cacheObj)! >= 512);

        // Coalescing PostRepaintAllIfMounted turns 20 rapid calls into 1 posted repaint
        var miller = new MillerColumnsView();
        for (var i = 0; i < 20; i++)
            miller.PostRepaintAllIfMounted();
        Assert.Equal(1, miller.CoalescedRepaintPostCount);
    }

    [Fact]
    public void AiSearchView_AndSidebar_SwitchAcrossAllFiveModes_WithPropAdoption()
    {
        Assert.Equal("faces", AiSearchView.NormalizeMode("people"));
        Assert.Equal("category", AiSearchView.NormalizeMode("categories"));
        Assert.Equal("location", AiSearchView.NormalizeMode("locations"));
        Assert.Equal("time", AiSearchView.NormalizeMode("dates"));
        Assert.Equal("time", AiSearchView.NormalizeMode("日期"));
        Assert.Equal("text", AiSearchView.NormalizeMode("textsearch"));

        var sp = new ServiceCollection().BuildServiceProvider();
        string? notifiedMode = null;
        var current = new AiSearchView(_ => { }, sp, initialMode: "text", onModeChanged: m => notifiedMode = m);
        Assert.Equal("text", current.ActiveMode);

        var canAdopt = typeof(AiSearchView).GetMethod("CanAdoptProps", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var propsEqual = typeof(AiSearchView).GetMethod("PropsEqual", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var adoptProps = typeof(AiSearchView).GetMethod("AdoptProps", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var switchMode = typeof(AiSearchView).GetMethod("SwitchMode", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Adopting a new initialMode from parent (e.g. clicking sidebar AI items) must detect change and switch mode
        foreach (var (mode, key) in new[]
        {
            (AiViewMode.People, "faces"),
            (AiViewMode.Categories, "category"),
            (AiViewMode.Locations, "location"),
            (AiViewMode.Dates, "time"),
            (AiViewMode.TextSearch, "text")
        })
        {
            Assert.Equal(key, AiSearchView.FromAiViewMode(mode));
            Assert.Equal(mode, AiSearchView.ToAiViewMode(key));

            var next = new AiSearchView(_ => { }, sp, initialMode: key, onModeChanged: m => notifiedMode = m);
            Assert.True((bool)canAdopt.Invoke(current, [next])!);
            if (current.ActiveMode != key)
                Assert.False((bool)propsEqual.Invoke(current, [next])!);

            adoptProps.Invoke(current, [next]);
            Assert.Equal(key, current.ActiveMode);
            Assert.True((bool)propsEqual.Invoke(current, [next])!);
        }

        // Switching mode internally notifies parent shell so sidebar active highlight stays synced
        switchMode.Invoke(current, ["faces", true, true]);
        Assert.Equal("faces", current.ActiveMode);
        Assert.Equal("faces", notifiedMode);
    }
}
