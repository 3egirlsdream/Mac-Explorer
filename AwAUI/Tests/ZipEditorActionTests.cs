using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Xunit;
using AppIcons = MacExplorer.Assets.Icons;

namespace MacExplorer.AwAUI.Tests;

public sealed class ZipEditorActionTests : IDisposable
{
    private static readonly PropertyInfo EntryLabelProperty = ResolveEntryProperty(0, typeof(string));
    private static readonly PropertyInfo EntryIconProperty = ResolveEntryProperty(1, typeof(string));
    private static readonly PropertyInfo EntryActionProperty = ResolveEntryProperty(2, typeof(Action));

    private readonly string _tempRoot;
    private readonly string _tempHome;
    private readonly string _tempTrash;
    private readonly List<string> _readOnlyFiles = [];
    private readonly List<FileListViewModel> _viewModels = [];

    public ZipEditorActionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "fkfinder-zip-editor-tests-" + Guid.NewGuid().ToString("N"));
        _tempHome = Path.Combine(_tempRoot, "home");
        _tempTrash = Path.Combine(_tempRoot, "trash");
        Directory.CreateDirectory(_tempHome);
        Directory.CreateDirectory(_tempTrash);
    }

    public void Dispose()
    {
        foreach (var vm in _viewModels)
        {
            try { vm.Dispose(); } catch { }
        }
        foreach (var path in _readOnlyFiles)
        {
            try
            {
                if (!File.Exists(path)) continue;
                if (OperatingSystem.IsWindows())
                    File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
                else
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch { }
        }
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public async Task WritableZipTextEntry_ShowsEditQuickAction_AndOpensArchiveEditor()
    {
        var zipPath = CreateTempZip(
            Path.Combine(_tempRoot, "editable.zip"),
            ("note.txt", Encoding.UTF8.GetBytes("hello zip\n")),
            ("readme.md", Encoding.UTF8.GetBytes("# Title\n")));

        var (vm, archiveService) = CreateViewModel();
        await EnterArchiveAsync(vm, zipPath);
        var entry = await GetArchiveEntryAsync(vm, archiveService, zipPath, "note.txt");

        string? localOpenedPath = null;
        string? archiveOpenedPath = null;
        Func<byte[], byte[], CancellationToken, Task>? archiveWriter = null;

        var ctx = CreateContext(vm, archiveService, entry,
            onOpenEditor: p => localOpenedPath = p,
            onOpenArchiveEditor: (p, w) =>
            {
                archiveOpenedPath = p;
                archiveWriter = w;
            });

        var items = AwContextMenuBuilder.BuildFileMenu(ctx);
        var editItem = FindEditItem(items);

        Assert.NotNull(editItem);
        Assert.True(editItem!.IsQuickAction);
        Assert.Equal(LocalizationText.Get("编辑"), GetEntryLabel(editItem));
        Assert.Equal(AppIcons.Edit, GetEntryIcon(editItem));

        InvokeEntryAction(editItem);

        Assert.Null(localOpenedPath);
        Assert.Equal(entry.FullPath, archiveOpenedPath);
        Assert.NotNull(archiveWriter);
    }

    [Fact]
    public async Task WritableZipTextEntry_HidesEditQuickAction_WhenArchiveEditorCallbackMissing()
    {
        var zipPath = CreateTempZip(
            Path.Combine(_tempRoot, "no-handler.zip"),
            ("note.txt", Encoding.UTF8.GetBytes("hello\n")));

        var (vm, archiveService) = CreateViewModel();
        await EnterArchiveAsync(vm, zipPath);
        var entry = await GetArchiveEntryAsync(vm, archiveService, zipPath, "note.txt");

        var ctx = CreateContext(vm, archiveService, entry,
            onOpenEditor: _ => { },
            onOpenArchiveEditor: null);

        var items = AwContextMenuBuilder.BuildFileMenu(ctx);

        Assert.Null(FindEditItem(items));
    }

    [Fact]
    public async Task WritableZipTextEntry_ArchiveWriter_SavesChangesAndPreservesSiblings()
    {
        var zipPath = CreateTempZip(
            Path.Combine(_tempRoot, "save-roundtrip.zip"),
            ("note.txt", Encoding.UTF8.GetBytes("original line\n")),
            ("keep.txt", Encoding.UTF8.GetBytes("do not touch\n")));

        var (vm, archiveService) = CreateViewModel();
        await EnterArchiveAsync(vm, zipPath);
        var entry = await GetArchiveEntryAsync(vm, archiveService, zipPath, "note.txt");

        string? capturedPath = null;
        Func<byte[], byte[], CancellationToken, Task>? capturedWriter = null;
        var ctx = CreateContext(vm, archiveService, entry,
            onOpenArchiveEditor: (p, w) =>
            {
                capturedPath = p;
                capturedWriter = w;
            });

        var editItem = FindEditItem(AwContextMenuBuilder.BuildFileMenu(ctx));
        Assert.NotNull(editItem);
        InvokeEntryAction(editItem!);

        Assert.NotNull(capturedPath);
        Assert.NotNull(capturedWriter);

        var writerInvocations = 0;
        Func<byte[], byte[], CancellationToken, Task> spyWriter = (a, b, ct) =>
        {
            writerInvocations++;
            return capturedWriter!(a, b, ct);
        };

        var (doc, initialText) = await OpenArchiveDocumentAsync(capturedPath!, spyWriter);
        Assert.Equal("original line\n", initialText);

        await SaveDocumentAsync(doc, "updated from AwAUI\n");

        Assert.Equal(1, writerInvocations);
        Assert.Equal("updated from AwAUI\n", ReadZipEntryText(zipPath, "note.txt"));
        Assert.Equal("do not touch\n", ReadZipEntryText(zipPath, "keep.txt"));
    }

    [Fact]
    public async Task WritableZipTextEntry_ArchiveWriter_RejectsStaleConflictWrite()
    {
        var zipPath = CreateTempZip(
            Path.Combine(_tempRoot, "conflict.zip"),
            ("note.txt", Encoding.UTF8.GetBytes("v1\n")));

        var (vm, archiveService) = CreateViewModel();
        await EnterArchiveAsync(vm, zipPath);
        var entry = await GetArchiveEntryAsync(vm, archiveService, zipPath, "note.txt");

        string? capturedPath = null;
        Func<byte[], byte[], CancellationToken, Task>? capturedWriter = null;
        var ctx = CreateContext(vm, archiveService, entry,
            onOpenArchiveEditor: (p, w) =>
            {
                capturedPath = p;
                capturedWriter = w;
            });

        var editItem = FindEditItem(AwContextMenuBuilder.BuildFileMenu(ctx));
        Assert.NotNull(editItem);
        InvokeEntryAction(editItem!);

        Assert.NotNull(capturedPath);
        Assert.NotNull(capturedWriter);

        var (doc1, text1) = await OpenArchiveDocumentAsync(capturedPath!, capturedWriter!);
        var (doc2, text2) = await OpenArchiveDocumentAsync(capturedPath!, capturedWriter!);
        Assert.Equal("v1\n", text1);
        Assert.Equal("v1\n", text2);

        await SaveDocumentAsync(doc1, "v2-winner\n");
        Assert.Equal("v2-winner\n", ReadZipEntryText(zipPath, "note.txt"));

        var conflictEx = await Assert.ThrowsAnyAsync<Exception>(() => SaveDocumentAsync(doc2, "v3-stale\n"));
        Assert.True(conflictEx is IOException or InvalidOperationException,
            $"Expected IOException or InvalidOperationException on stale write, got {conflictEx.GetType().FullName}: {conflictEx.Message}");
        Assert.Equal("v2-winner\n", ReadZipEntryText(zipPath, "note.txt"));
    }

    [Fact]
    public async Task ReadOnlyZip_AndNonZipArchive_HideEditQuickAction()
    {
        var readOnlyZip = CreateTempZip(
            Path.Combine(_tempRoot, "readonly.zip"),
            ("note.txt", Encoding.UTF8.GetBytes("locked\n")));
        MakeReadOnly(readOnlyZip);

        var (vm1, archiveService1) = CreateViewModel();
        await EnterArchiveAsync(vm1, readOnlyZip);
        var roEntry = await GetArchiveEntryAsync(vm1, archiveService1, readOnlyZip, "note.txt");
        var roItems = AwContextMenuBuilder.BuildFileMenu(CreateContext(
            vm1, archiveService1, roEntry,
            onOpenEditor: _ => { },
            onOpenArchiveEditor: (_, _) => { }));
        Assert.Null(FindEditItem(roItems));

        var tarGzPath = CreateTempTarGz(Path.Combine(_tempRoot, "bundle.tar.gz"), "note.txt", "tar content\n");
        var (vm2, archiveService2) = CreateViewModel();
        await EnterArchiveAsync(vm2, tarGzPath);
        var tarEntry = await GetArchiveEntryAsync(vm2, archiveService2, tarGzPath, "note.txt");
        var tarItems = AwContextMenuBuilder.BuildFileMenu(CreateContext(
            vm2, archiveService2, tarEntry,
            onOpenEditor: _ => { },
            onOpenArchiveEditor: (_, _) => { }));
        Assert.Null(FindEditItem(tarItems));
    }

    [Fact]
    public async Task WritableZip_FiltersDirectoryNonTextAndMultiSelection()
    {
        var zipPath = CreateTempZip(
            Path.Combine(_tempRoot, "filters.zip"),
            ("a.txt", Encoding.UTF8.GetBytes("a\n")),
            ("b.txt", Encoding.UTF8.GetBytes("b\n")),
            ("photo.png", new byte[] { 0x89, 0x50, 0x4E, 0x47 }),
            ("sub/", Array.Empty<byte>()));

        var (vm, archiveService) = CreateViewModel();
        await EnterArchiveAsync(vm, zipPath);

        var aEntry = await GetArchiveEntryAsync(vm, archiveService, zipPath, "a.txt");
        var bEntry = await GetArchiveEntryAsync(vm, archiveService, zipPath, "b.txt");
        var pngEntry = await GetArchiveEntryAsync(vm, archiveService, zipPath, "photo.png");
        var dirEntry = await GetArchiveEntryAsync(vm, archiveService, zipPath, "sub");

        Assert.Null(FindEditItem(AwContextMenuBuilder.BuildFileMenu(CreateContext(
            vm, archiveService, pngEntry, onOpenArchiveEditor: (_, _) => { }))));

        Assert.Null(FindEditItem(AwContextMenuBuilder.BuildFileMenu(CreateContext(
            vm, archiveService, dirEntry, onOpenArchiveEditor: (_, _) => { }))));

        var multiCtx = new ContextMenuContext
        {
            FileList = vm,
            Services = new SimpleServiceProvider(archiveService),
            TargetEntry = aEntry,
            SelectedEntries = [aEntry, bEntry],
            OnOpenEditor = _ => { },
            OnOpenArchiveEditor = (_, _) => { }
        };
        Assert.Null(FindEditItem(AwContextMenuBuilder.BuildFileMenu(multiCtx)));
    }

    [Fact]
    public void LocalWritableTextFile_ShowsEditQuickAction_AndOpensLocalEditor()
    {
        var localFile = Path.Combine(_tempRoot, "local.md");
        File.WriteAllText(localFile, "# local\n");

        var (vm, archiveService) = CreateViewModel();
        var entry = CreateLocalEntry(localFile, isWritable: true);

        string? localOpenedPath = null;
        string? archiveOpenedPath = null;
        var ctx = CreateContext(vm, archiveService, entry,
            onOpenEditor: p => localOpenedPath = p,
            onOpenArchiveEditor: (p, _) => archiveOpenedPath = p);

        var editItem = FindEditItem(AwContextMenuBuilder.BuildFileMenu(ctx));
        Assert.NotNull(editItem);
        Assert.True(editItem!.IsQuickAction);

        InvokeEntryAction(editItem);

        Assert.Equal(localFile, localOpenedPath);
        Assert.Null(archiveOpenedPath);
    }

    [Fact]
    public async Task LocalFilters_NonWritableRelativeVirtualRemoteTrashMultiSelectAndCloudBlocked_HideEditQuickAction()
    {
        var fileA = Path.Combine(_tempRoot, "a.txt");
        var fileB = Path.Combine(_tempRoot, "b.txt");
        File.WriteAllText(fileA, "a");
        File.WriteAllText(fileB, "b");

        var (vm, archiveService) = CreateViewModel();

        // 1. Non-writable local text file
        var readOnlyEntry = CreateLocalEntry(fileA, isWritable: false);
        Assert.Null(FindEditItem(AwContextMenuBuilder.BuildFileMenu(CreateContext(
            vm, archiveService, readOnlyEntry, onOpenEditor: _ => { }, onOpenArchiveEditor: (_, _) => { }))));

        // 2. Non-fully-qualified path
        var relativeEntry = new FileSystemEntry
        {
            FullPath = "relative/note.txt",
            Name = "note.txt",
            Extension = ".txt",
            IsDirectory = false,
            IsVirtual = false,
            IsWritable = true,
            IsReadable = true
        };
        Assert.Null(FindEditItem(AwContextMenuBuilder.BuildFileMenu(CreateContext(
            vm, archiveService, relativeEntry, onOpenEditor: _ => { }, onOpenArchiveEditor: (_, _) => { }))));

        // 3. Virtual entry
        var virtualEntry = CreateLocalEntry(fileA, isWritable: true, isVirtual: true);
        Assert.Null(FindEditItem(AwContextMenuBuilder.BuildFileMenu(CreateContext(
            vm, archiveService, virtualEntry, onOpenEditor: _ => { }, onOpenArchiveEditor: (_, _) => { }))));

        // 4. Multi-selection
        var entryA = CreateLocalEntry(fileA, isWritable: true);
        var entryB = CreateLocalEntry(fileB, isWritable: true);
        var multiCtx = new ContextMenuContext
        {
            FileList = vm,
            Services = new SimpleServiceProvider(archiveService),
            TargetEntry = entryA,
            SelectedEntries = [entryA, entryB],
            OnOpenEditor = _ => { },
            OnOpenArchiveEditor = (_, _) => { }
        };
        Assert.Null(FindEditItem(AwContextMenuBuilder.BuildFileMenu(multiCtx)));

        // 5. Missing OnOpenEditor callback (even if OnOpenArchiveEditor is set)
        Assert.Null(FindEditItem(AwContextMenuBuilder.BuildFileMenu(CreateContext(
            vm, archiveService, entryA, onOpenEditor: null, onOpenArchiveEditor: (_, _) => { }))));

        // 6. Remote path
        var remotePath = new[]
        {
            "sftp://example.local/note.txt",
            "remote://server/note.txt",
            "smb://server/share/note.txt",
            "webdav://example.local/note.txt"
        }.FirstOrDefault(VirtualPath.IsRemotePath);
        if (remotePath != null)
        {
            var remoteEntry = new FileSystemEntry
            {
                FullPath = remotePath,
                Name = "note.txt",
                Extension = ".txt",
                IsDirectory = false,
                IsVirtual = false,
                IsWritable = true,
                IsReadable = true
            };
            Assert.Null(FindEditItem(AwContextMenuBuilder.BuildFileMenu(CreateContext(
                vm, archiveService, remoteEntry, onOpenEditor: _ => { }, onOpenArchiveEditor: (_, _) => { }))));
        }

        // 7. Cloud edit protection preserved
        var cloudDownloadingEntry = CreateLocalEntry(fileA, isWritable: true);
        cloudDownloadingEntry.IsCloudDownloading = true;
        if (vm.CloudDrive.IsSupported && vm.CloudDrive.ShouldBlockAction(cloudDownloadingEntry, CloudFileAction.Edit))
        {
            Assert.Null(FindEditItem(AwContextMenuBuilder.BuildFileMenu(CreateContext(
                vm, archiveService, cloudDownloadingEntry, onOpenEditor: _ => { }, onOpenArchiveEditor: (_, _) => { }))));
        }

        // 8. Trash active
        var trashFile = Path.Combine(_tempTrash, "trashed.txt");
        File.WriteAllText(trashFile, "trashed");
        await vm.NavigateToAsync(_tempTrash).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(vm.IsTrashActive, "Expected FileListViewModel to be in Trash view.");
        var trashEntry = CreateLocalEntry(trashFile, isWritable: true);
        Assert.Null(FindEditItem(AwContextMenuBuilder.BuildFileMenu(CreateContext(
            vm, archiveService, trashEntry, onOpenEditor: _ => { }, onOpenArchiveEditor: (_, _) => { }))));
    }

    private (FileListViewModel ViewModel, ArchiveService ArchiveService) CreateViewModel()
    {
        var archiveService = new ArchiveService();
        var fileService = CreateFileServiceProxy(_tempHome, _tempTrash);
        var provided = new Dictionary<Type, object?>
        {
            [typeof(IFileService)] = fileService,
            [typeof(IArchiveService)] = archiveService,
            [typeof(ArchiveService)] = archiveService
        };

        var navigation = (NavigationViewModel)ConstructType(typeof(NavigationViewModel), provided);
        var fileOps = (FileOpsViewModel)ConstructType(typeof(FileOpsViewModel), provided);
        var search = (SearchViewModel)ConstructType(typeof(SearchViewModel), provided);
        var archive = (ArchiveViewModel)ConstructType(typeof(ArchiveViewModel), provided);
        var ai = (AiViewModel)ConstructType(typeof(AiViewModel), provided);
        var pinnedFolders = (PinnedFoldersViewModel)ConstructType(typeof(PinnedFoldersViewModel), provided);
        var sortFilter = (SortFilterViewModel)ConstructType(typeof(SortFilterViewModel), provided);

        var vm = new FileListViewModel(
            navigation,
            fileOps,
            search,
            archive,
            ai,
            pinnedFolders,
            sortFilter,
            fileService,
            archiveService: archiveService);
        _viewModels.Add(vm);
        return (vm, archiveService);
    }

    private static ContextMenuContext CreateContext(
        FileListViewModel vm,
        IArchiveService archiveService,
        FileSystemEntry entry,
        Action<string>? onOpenEditor = null,
        Action<string, Func<byte[], byte[], CancellationToken, Task>>? onOpenArchiveEditor = null)
    {
        return new ContextMenuContext
        {
            FileList = vm,
            Services = new SimpleServiceProvider(archiveService),
            TargetEntry = entry,
            SelectedEntries = [entry],
            OnOpenEditor = onOpenEditor,
            OnOpenArchiveEditor = onOpenArchiveEditor
        };
    }

    private static FileSystemEntry CreateLocalEntry(
        string path,
        bool isWritable,
        bool isDirectory = false,
        bool isVirtual = false)
    {
        var name = Path.GetFileName(path);
        return new FileSystemEntry
        {
            FullPath = path,
            Name = name,
            Extension = isDirectory ? string.Empty : Path.GetExtension(name),
            IsDirectory = isDirectory,
            IsVirtual = isVirtual,
            IsWritable = isWritable,
            IsReadable = true
        };
    }

    private static async Task EnterArchiveAsync(FileListViewModel vm, string archivePath)
    {
        var archiveRoot = ArchivePathHelper.Build(archivePath, string.Empty);
        await vm.NavigateToAsync(archiveRoot).WaitAsync(TimeSpan.FromSeconds(10));
        if (!vm.IsArchiveView)
            await vm.NavigateToAsync(archivePath).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(vm.IsArchiveView, $"Expected FileListViewModel to enter archive view for '{archivePath}'.");
    }

    private static async Task<FileSystemEntry> GetArchiveEntryAsync(
        FileListViewModel vm,
        ArchiveService archiveService,
        string archivePath,
        string entryName)
    {
        var fromVm = vm.Entries.FirstOrDefault(e => string.Equals(e.Name, entryName, StringComparison.Ordinal));
        if (fromVm != null) return fromVm;
        var entries = await archiveService.GetArchiveContentsAsync(archivePath);
        return entries.Single(e => string.Equals(e.Name, entryName, StringComparison.Ordinal));
    }

    private static ContextMenuEntry? FindEditItem(IEnumerable<ContextMenuEntry> items)
    {
        var expectedLabel = LocalizationText.Get("编辑");
        return items.FirstOrDefault(item =>
            item.IsQuickAction
            && string.Equals(GetEntryIcon(item), AppIcons.Edit, StringComparison.Ordinal)
            && string.Equals(GetEntryLabel(item), expectedLabel, StringComparison.Ordinal));
    }

    private static string? GetEntryLabel(ContextMenuEntry entry)
        => (string?)EntryLabelProperty.GetValue(entry);

    private static string? GetEntryIcon(ContextMenuEntry entry)
        => (string?)EntryIconProperty.GetValue(entry);

    private static void InvokeEntryAction(ContextMenuEntry entry)
    {
        var action = (Action?)EntryActionProperty.GetValue(entry);
        Assert.NotNull(action);
        action!();
    }

    private static PropertyInfo ResolveEntryProperty(int ctorIndex, Type expectedType)
    {
        var ctor = typeof(ContextMenuEntry).GetConstructors()
            .OrderByDescending(c => c.GetParameters().Length)
            .First();
        var param = ctor.GetParameters()[ctorIndex];
        var prop = typeof(ContextMenuEntry).GetProperty(param.Name!, BindingFlags.Public | BindingFlags.Instance);
        if (prop != null && expectedType.IsAssignableFrom(prop.PropertyType))
            return prop;
        throw new InvalidOperationException($"Could not resolve ContextMenuEntry parameter {ctorIndex} ({expectedType.Name}).");
    }

    private static async Task<(object Document, string Text)> OpenArchiveDocumentAsync(
        string archiveEntryPath,
        Func<byte[], byte[], CancellationToken, Task> writer,
        CancellationToken ct = default)
    {
        var docType = typeof(FileListViewModel).Assembly.GetType("MacExplorer.Services.Markdown.MarkdownDocument")
            ?? throw new InvalidOperationException("MarkdownDocument type not found.");
        var openMethod = docType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Single(m => m.Name == "OpenArchiveAsync"
                && m.GetParameters() is { Length: >= 3 } ps
                && ps[0].ParameterType == typeof(string)
                && ps[1].ParameterType == typeof(Func<byte[], byte[], CancellationToken, Task>)
                && ps[2].ParameterType == typeof(CancellationToken));

        Task task;
        try
        {
            task = (Task)openMethod.Invoke(null, BuildInvokeArgs(openMethod, archiveEntryPath, writer, ct))!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }

        await task.ConfigureAwait(false);
        var doc = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var text = (string)docType.GetProperty("Text", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(doc)!;
        return (doc, text);
    }

    private static async Task SaveDocumentAsync(object document, string newText, CancellationToken ct = default)
    {
        var docType = document.GetType();
        var saveMethod = docType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(m => m.Name == "SaveAsync"
                && m.GetParameters() is { Length: >= 2 } ps
                && ps[0].ParameterType == typeof(string)
                && ps[1].ParameterType == typeof(CancellationToken));

        Task task;
        try
        {
            task = (Task)saveMethod.Invoke(document, BuildInvokeArgs(saveMethod, newText, ct))!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }

        await task.ConfigureAwait(false);
    }

    private static object?[] BuildInvokeArgs(MethodInfo method, params object?[] prefix)
    {
        var parameters = method.GetParameters();
        var args = new object?[parameters.Length];
        for (var i = 0; i < prefix.Length; i++)
            args[i] = prefix[i];
        for (var i = prefix.Length; i < parameters.Length; i++)
            args[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue : null;
        return args;
    }

    private static string CreateTempZip(string zipPath, params (string Name, byte[] Content)[] entries)
    {
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            if (name.EndsWith('/'))
            {
                archive.CreateEntry(name);
                continue;
            }
            var entry = archive.CreateEntry(name, System.IO.Compression.CompressionLevel.Optimal);
            using var stream = entry.Open();
            stream.Write(content, 0, content.Length);
        }
        return zipPath;
    }

    private static string CreateTempTarGz(string tarGzPath, string entryName, string content)
    {
        using var fs = File.Create(tarGzPath);
        using var gz = new GZipStream(fs, System.IO.Compression.CompressionLevel.Fastest);
        using var tar = new TarWriter(gz, TarEntryFormat.Pax);
        var entry = new PaxTarEntry(TarEntryType.RegularFile, entryName)
        {
            DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content))
        };
        tar.WriteEntry(entry);
        return tarGzPath;
    }

    private static string ReadZipEntryText(string zipPath, string entryName)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var entry = archive.GetEntry(entryName);
        Assert.NotNull(entry);
        using var stream = entry!.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private void MakeReadOnly(string path)
    {
        _readOnlyFiles.Add(path);
        if (OperatingSystem.IsWindows())
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        else
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
    }

    private static object ConstructType(Type type, Dictionary<Type, object?> provided)
    {
        var ctor = type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .OrderByDescending(c => c.IsPublic)
            .ThenBy(c => c.GetParameters().Count(p => !provided.ContainsKey(p.ParameterType) && !p.HasDefaultValue))
            .ThenByDescending(c => c.GetParameters().Count(p => provided.ContainsKey(p.ParameterType)))
            .First();

        var parameters = ctor.GetParameters();
        var args = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var p = parameters[i];
            if (provided.TryGetValue(p.ParameterType, out var existing))
            {
                args[i] = existing;
            }
            else if (p.HasDefaultValue)
            {
                args[i] = p.DefaultValue;
            }
            else if (p.ParameterType.IsInterface)
            {
                var proxy = CreateInterfaceProxy(p.ParameterType);
                provided[p.ParameterType] = proxy;
                args[i] = proxy;
            }
            else if (p.ParameterType == typeof(string))
            {
                args[i] = string.Empty;
            }
            else if (typeof(Delegate).IsAssignableFrom(p.ParameterType))
            {
                args[i] = null;
            }
            else if (p.ParameterType.IsValueType)
            {
                args[i] = Activator.CreateInstance(p.ParameterType);
            }
            else
            {
                args[i] = ConstructType(p.ParameterType, provided);
            }
        }

        return ctor.Invoke(args);
    }

    private static IFileService CreateFileServiceProxy(string homeDir, string trashDir)
    {
        var proxy = CreateInterfaceProxy(typeof(IFileService));
        if (proxy is TestInterfaceProxy testProxy)
        {
            testProxy.HomeDirectory = homeDir;
            testProxy.TrashDirectory = trashDir;
        }
        return (IFileService)proxy;
    }

    private static object CreateInterfaceProxy(Type interfaceType)
    {
        var createMethod = typeof(DispatchProxy)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == nameof(DispatchProxy.Create)
                && m.GetGenericArguments().Length == 2
                && m.GetParameters().Length == 0);
        return createMethod.MakeGenericMethod(interfaceType, typeof(TestInterfaceProxy)).Invoke(null, null)!;
    }

    private sealed class SimpleServiceProvider(IArchiveService archiveService) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(IArchiveService) ? archiveService : null;
    }

    private sealed class NoOpDisposable : IDisposable, IAsyncDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class EmptyAsyncEnumerable<T> : IAsyncEnumerable<T>, IAsyncEnumerator<T>
    {
        public static readonly EmptyAsyncEnumerable<T> Instance = new();
        public T Current => default!;
        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;
        public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(false);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public class TestInterfaceProxy : DispatchProxy
    {
        public string HomeDirectory { get; set; } = string.Empty;
        public string TrashDirectory { get; set; } = string.Empty;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null) return null;
            var name = targetMethod.Name;
            if (name == "get_HomeDirectory") return HomeDirectory;
            if (name == "get_TrashDirectory") return TrashDirectory;
            if (name.StartsWith("add_", StringComparison.Ordinal) || name.StartsWith("remove_", StringComparison.Ordinal))
                return null;

            var returnType = targetMethod.ReturnType;
            if (returnType == typeof(void)) return null;

            if (args is { Length: >= 1 } && args[0] is string pathArg && name.Contains("Exists", StringComparison.Ordinal))
            {
                var exists = name.Contains("File", StringComparison.Ordinal)
                    ? File.Exists(pathArg)
                    : name.Contains("Directory", StringComparison.Ordinal)
                        ? Directory.Exists(pathArg)
                        : Directory.Exists(pathArg) || File.Exists(pathArg);
                if (returnType == typeof(bool)) return exists;
                if (returnType == typeof(Task<bool>)) return Task.FromResult(exists);
            }

            return CreateDefaultForReturnType(returnType);
        }

        private static object? CreateDefaultForReturnType(Type returnType)
        {
            if (returnType == typeof(Task)) return Task.CompletedTask;
            if (returnType == typeof(ValueTask)) return ValueTask.CompletedTask;
            if (returnType == typeof(IDisposable) || returnType == typeof(IAsyncDisposable))
                return NoOpDisposable.Instance;

            if (returnType.IsGenericType)
            {
                var def = returnType.GetGenericTypeDefinition();
                if (def == typeof(Task<>))
                {
                    var inner = returnType.GetGenericArguments()[0];
                    return typeof(Task).GetMethod(nameof(Task.FromResult))!
                        .MakeGenericMethod(inner)
                        .Invoke(null, [CreateDefaultValue(inner)]);
                }
                if (def == typeof(ValueTask<>))
                {
                    var inner = returnType.GetGenericArguments()[0];
                    return Activator.CreateInstance(returnType, CreateDefaultValue(inner));
                }
            }

            return CreateDefaultValue(returnType);
        }

        private static object? CreateDefaultValue(Type type)
        {
            if (type == typeof(string)) return string.Empty;
            if (type == typeof(IDisposable) || type == typeof(IAsyncDisposable))
                return NoOpDisposable.Instance;
            if (type.IsArray) return Array.CreateInstance(type.GetElementType()!, 0);
            if (type.IsGenericType)
            {
                var def = type.GetGenericTypeDefinition();
                var args = type.GetGenericArguments();
                if (def == typeof(IAsyncEnumerable<>))
                    return typeof(EmptyAsyncEnumerable<>).MakeGenericType(args[0])
                        .GetField(nameof(EmptyAsyncEnumerable<object>.Instance), BindingFlags.Public | BindingFlags.Static)!
                        .GetValue(null);
                if (def == typeof(IReadOnlyList<>)
                    || def == typeof(IList<>)
                    || def == typeof(ICollection<>)
                    || def == typeof(IReadOnlyCollection<>)
                    || def == typeof(IEnumerable<>))
                    return Array.CreateInstance(args[0], 0);
                if (def == typeof(List<>) || def == typeof(HashSet<>))
                    return Activator.CreateInstance(type);
                if (def == typeof(IReadOnlySet<>) || def == typeof(ISet<>))
                    return Activator.CreateInstance(typeof(HashSet<>).MakeGenericType(args[0]));
                if (def == typeof(IReadOnlyDictionary<,>) || def == typeof(IDictionary<,>) || def == typeof(Dictionary<,>))
                    return Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(args));
            }
            return type.IsValueType ? Activator.CreateInstance(type) : null;
        }
    }
}
