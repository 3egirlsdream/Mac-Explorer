using System.ComponentModel;
using System.Reflection;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "FileOperationOutcome")]
public sealed class FileOperationErrorsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fk-op-errors-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void PermissionDeniedRecognizesPosixErrorsAndPreservesSandboxMessages()
    {
        var eacces = new IOException("raw", new Win32Exception(13));
        var eperm = new IOException("raw", new Win32Exception(1));
        var nested = new IOException("outer", new IOException("inner", new Win32Exception(13)));
        var rawUnauthorized = new UnauthorizedAccessException("Access to the path is denied.");
        var sandbox = new UnauthorizedAccessException("此位置尚未授权或授权已失效。请通过“选择文件夹”重新授权；离线磁盘请先连接。");
        var helper = new UnauthorizedAccessException("辅助程序的文件位置尚未授权或授权已失效。");
        var fda = new FullDiskAccessRequiredException();

        Assert.True(FileOperationErrors.IsPermissionDenied(eacces, forceMacOSForTests: true));
        Assert.True(FileOperationErrors.IsPermissionDenied(eperm, forceMacOSForTests: true));
        Assert.True(FileOperationErrors.IsPermissionDenied(nested, forceMacOSForTests: true));
        Assert.True(FileOperationErrors.IsPermissionDenied(rawUnauthorized, forceMacOSForTests: true));
        Assert.False(FileOperationErrors.IsPermissionDenied(sandbox, forceMacOSForTests: true));
        Assert.False(FileOperationErrors.IsPermissionDenied(helper, forceMacOSForTests: true));
        Assert.False(FileOperationErrors.IsPermissionDenied(fda, forceMacOSForTests: true));

        var wrapped = FileOperationErrors.CreateAdminPermissionException(new Win32Exception(13));
        Assert.Equal(FileOperationErrors.AdminPermissionMessage, wrapped.Message);
        Assert.Equal(13, Assert.IsType<Win32Exception>(wrapped.InnerException).NativeErrorCode);
        Assert.Equal(FileOperationErrors.AdminPermissionMessage, FileOperationErrors.FormatUserMessage(eacces, forceMacOSForTests: true));
        Assert.Equal(sandbox.Message, FileOperationErrors.FormatUserMessage(sandbox, forceMacOSForTests: true));
    }

    [Fact]
    public void ResolveRevealPathPrioritizesUnwritableSide()
    {
        var sourceDir = Path.Combine(_root, "src");
        var sourceFile = Path.Combine(sourceDir, "demo.txt");
        var destDir = Path.Combine(_root, "dst");

        Assert.Equal(destDir, FileOperationErrors.ResolveRevealPath(sourceFile, destDir, isDirectoryMove: false,
            isWritable: path => path != destDir));
        Assert.Equal(sourceFile, FileOperationErrors.ResolveRevealPath(sourceFile, destDir, isDirectoryMove: false,
            isWritable: path => path != sourceDir));
        Assert.Equal(sourceDir, FileOperationErrors.ResolveRevealPath(sourceDir, destDir, isDirectoryMove: true,
            isWritable: path => path != sourceDir));
        Assert.Equal(sourceFile, FileOperationErrors.ResolveRevealPath(sourceFile, VirtualPath.BuildRemotePath("srv", "/out"),
            isWritable: _ => true));
        Assert.Null(FileOperationErrors.ResolveRevealPath(VirtualPath.BuildRemotePath("srv", "/a"), VirtualPath.BuildRemotePath("srv", "/b")));
    }

    [Theory]
    [InlineData("29:40: execution error: “Finder”遇到一个错误：无法完成此操作。 (-128)", true)]
    [InlineData("29:40: execution error: Finder got an error: User canceled. (-128)", true)]
    [InlineData("execution error: Not authorized to send Apple events to Finder. (-1743)", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AppleScriptCancelDetectionMatchesOnlyUserCanceledCode(string? stderr, bool expected)
        => Assert.Equal(expected, MacFileService.IsAppleScriptUserCancelled(stderr));

    [Fact]
    public async Task EmptyTrashFromMenuHandlesCancellationMissingFdaAndErrorsWithoutThrowing()
    {
        var scenario = 0;
        var files = Proxy<IFileService>((method, _) => method.Name switch
        {
            "get_HomeDirectory" => _root,
            "get_RootDirectory" => _root,
            "get_TrashDirectory" => VirtualPath.SystemTrash,
            "get_CanEmptyTrashDirectly" => scenario != 2,
            nameof(IFileService.EmptyTrashAsync) => scenario switch
            {
                0 => Task.FromException(new OperationCanceledException("Finder 操作已取消。")),
                1 => Task.FromException(new IOException("disk busy")),
                _ => Task.CompletedTask
            },
            nameof(IFileService.GetDirectoryContentsAsync) => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]),
            nameof(IFileService.GetVolumes) => Array.Empty<string>(),
            nameof(IFileService.ExistsAsync) => Task.FromResult(false),
            _ => throw new NotSupportedException(method.Name)
        });
        var vm = new FileListViewModel(
            new NavigationViewModel(files) { CurrentPath = _root, IsHomePage = false },
            new FileOpsViewModel(fileService: files),
            new SearchViewModel(Proxy<ISearchService>((m, _) => throw new NotSupportedException(m.Name))),
            new ArchiveViewModel(fileService: files),
            new AiViewModel(fileService: files),
            new PinnedFoldersViewModel(null),
            new SortFilterViewModel(),
            files);

        await vm.EmptyTrashFromMenuAsync();
        Assert.DoesNotContain("失败", vm.StatusText ?? "");

        scenario = 1;
        await vm.EmptyTrashFromMenuAsync();
        Assert.Equal(LocalizationText.Get("operation.empty_trash_failed", "disk busy"), vm.StatusText);

        scenario = 2;
        await vm.EmptyTrashFromMenuAsync();
        Assert.Equal(LocalizationText.Get("operation.empty_trash_fda_message"), vm.StatusText);
    }

    [Fact]
    public async Task PermanentlyDeleteBatchDeletesMultipleLocalItemsAndReportsFirstFailure()
    {
        Directory.CreateDirectory(_root);
        var a = Path.Combine(_root, "a.txt");
        var b = Path.Combine(_root, "b.txt");
        var c = Path.Combine(_root, "c.txt");
        await File.WriteAllTextAsync(a, "a");
        await File.WriteAllTextAsync(b, "b");
        await File.WriteAllTextAsync(c, "c");

        var local = Proxy<IFileService>((method, args) => method.Name switch
        {
            "get_HomeDirectory" => _root,
            "get_RootDirectory" => _root,
            "get_TrashDirectory" => Path.Combine(_root, ".trash"),
            nameof(IFileService.DeletePermanentlyAsync) => DeleteOrFail((string)args![0]!),
            _ => throw new NotSupportedException(method.Name)
        });
        var remote = Proxy<IRemoteFileService>((method, _) => throw new NotSupportedException(method.Name));
        var manager = new BackgroundTaskManager();
        var service = new CompositeFileService(local, remote, manager);

        var error = await Assert.ThrowsAsync<IOException>(() => service.PermanentlyDeleteBatchAsync([a, b, c]));
        Assert.Equal("locked", error.Message);
        Assert.False(File.Exists(a));
        Assert.True(File.Exists(b));
        Assert.False(File.Exists(c));
        var task = Assert.Single(manager.Tasks);
        Assert.Equal(b, task.CurrentFile);

        static Task DeleteOrFail(string path)
        {
            if (Path.GetFileName(path) == "b.txt") throw new IOException("locked");
            File.Delete(path);
            return Task.CompletedTask;
        }
    }

    private static T Proxy<T>(Func<MethodInfo, object?[]?, object?> action) where T : class
    {
        var proxy = DispatchProxy.Create<T, TestProxy>();
        ((TestProxy)(object)proxy).Action = action;
        return proxy;
    }

    public class TestProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Action { get; set; } = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Action(targetMethod!, args);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
