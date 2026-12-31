using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class SettingsStoreAccessParityTests
{
    [Fact]
    public async Task StoreGrantMultipleCancelRetryAndRevokeOnlyBookmark()
    {
        var root = Path.Combine(Path.GetTempPath(), "settings-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var services = new ServiceCollection().BuildServiceProvider();
            var folderA = Directory.CreateDirectory(Path.Combine(root, "A")).FullName;
            var folderB = Directory.CreateDirectory(Path.Combine(root, "B")).FullName;
            var original = Path.Combine(folderA, "original.txt");
            File.WriteAllText(original, "synthetic");
            var backend = new FakeBookmarks();
            using var access = new DirectoryAccess(Path.Combine(root, "bookmarks.json"), true, backend, []);
            using var scope = DirectoryAccess.UseForTests(access);
            var picker = new FakePicker { Folders = [new LocalStorageFolder(folderA), new LocalStorageFolder(folderB)] };
            var view = new AwSettingsView(null!, services, () => { })
            {
                IsAppStoreChannelOverride = () => true,
                IsWindowsPlatformOverride = () => false,
                StorageProviderOverride = () => picker
            };

            var page = view.BuildGeneralPageForTest();
            Assert.Empty(Find(page, "store-access-root"));
            Assert.Equal(0, picker.Calls);
            Only(page, "store-access-grant").OnClick!(null!);
            await view.LastStoreAccessActionForTest!;
            Assert.True(picker.LastOptions!.AllowMultiple);
            Assert.Equal(new[] { folderA, folderB }, backend.Created);
            Assert.Equal(2, Find(view.BuildGeneralPageForTest(), "store-access-root").Count());

            picker.Folders = [];
            Only(view.BuildGeneralPageForTest(), "store-access-grant").OnClick!(null!);
            await view.LastStoreAccessActionForTest!;
            Assert.Equal(2, backend.Created.Count);
            Assert.Equal(2, access.AuthorizedRoots.Count);

            backend.Unavailable.Add(folderB);
            access.RetryUnavailable();
            var unavailable = Find(view.BuildGeneralPageForTest(), "store-access-root")
                .Single(x => x.Attributes["data-path"] == folderB);
            Assert.Equal("true", unavailable.Attributes["data-unavailable"]);
            backend.Unavailable.Clear();
            Only(view.BuildGeneralPageForTest(), "store-access-retry").OnClick!(null!);
            await view.LastStoreAccessActionForTest!;
            Assert.Empty(access.UnavailableRoots);
            Assert.Contains(folderB, access.AuthorizedRoots);

            Find(view.BuildGeneralPageForTest(), "store-access-revoke")
                .Single(x => x.Attributes["data-path"] == folderA).OnClick!(null!);
            await view.LastStoreAccessActionForTest!;
            Assert.Equal(new[] { folderB }, access.AuthorizedRoots);
            Assert.True(Directory.Exists(folderA));
            Assert.Equal("synthetic", File.ReadAllText(original));
            Assert.Single(Find(view.BuildGeneralPageForTest(), "store-access-root"));
            access.RetryUnavailable();
            Assert.DoesNotContain(folderA, access.AuthorizedRoots);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task StoreManagementRequiresExplicitClickAndWebsiteHasNoEntry()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var store = false;
        var calls = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = new AwSettingsView(null!, services, () => { })
        {
            IsAppStoreChannelOverride = () => store,
            IsWindowsPlatformOverride = () => false,
            StorageProviderOverride = () => throw new InvalidOperationException("unexpected picker"),
            ManageStoreSubscriptionOverrideForTest = () => { calls++; return done.Task; }
        };
        Assert.Empty(Find(view.BuildGeneralPageForTest(), "store-access-section"));
        Assert.Empty(Find(view.BuildAboutPageForTest(), "store-subscription-manage"));
        store = true;
        var button = Only(view.BuildAboutPageForTest(), "store-subscription-manage");
        Assert.Equal(0, calls);
        button.OnClick!(null!);
        button.OnClick!(null!); // stale button cannot launch a second management flow
        Assert.Equal(1, calls);
        Assert.Null(Only(view.BuildAboutPageForTest(), "store-subscription-manage").OnClick);
        done.SetResult();
        await view.LastStoreSubscriptionActionForTest!;
        Assert.NotNull(Only(view.BuildAboutPageForTest(), "store-subscription-manage").OnClick);
        store = false;
        button.OnClick!(null!); // stale Store node cannot trigger from the Website channel
        Assert.Equal(1, calls);
    }

    private static Div Only(Node node, string role) => Assert.Single(Find(node, role));
    private static IEnumerable<Div> Find(Node node, string role)
    {
        if (node is Div div && div.Attributes["data-role"] == role) yield return div;
        if (node is ElementNode e)
            foreach (var child in e.Children)
                foreach (var found in Find(child, role)) yield return found;
    }

    private sealed class FakeBookmarks : IBookmarkAccess
    {
        public List<string> Created { get; } = [];
        public HashSet<string> Unavailable { get; } = new(StringComparer.Ordinal);
        public string Create(string path, bool explicitScope)
        {
            Assert.True(explicitScope);
            Created.Add(path);
            return path;
        }
        public (IntPtr Scope, string? Path, string? Refreshed, bool Stale) Open(string bookmark)
            => Unavailable.Contains(bookmark) ? (IntPtr.Zero, null, null, false) : (new IntPtr(1), bookmark, null, false);
        public void Close(IntPtr scope) { }
        public string RealPath(string path) => Path.GetFullPath(path);
    }

    private sealed class FakePicker : IStorageProvider
    {
        public IReadOnlyList<IStorageFolder> Folders { get; set; } = [];
        public int Calls { get; private set; }
        public FolderPickerOpenOptions? LastOptions { get; private set; }
        public bool CanOpen => true;
        public bool CanSave => true;
        public bool CanPickFolder => true;
        public Task<IReadOnlyList<IStorageFolder>> OpenFolderPickerAsync(FolderPickerOpenOptions options)
        {
            Calls++;
            LastOptions = options;
            return Task.FromResult(Folders);
        }
        public Task<IReadOnlyList<IStorageFile>> OpenFilePickerAsync(FilePickerOpenOptions options) => Task.FromResult<IReadOnlyList<IStorageFile>>([]);
        public Task<IStorageFile?> SaveFilePickerAsync(FilePickerSaveOptions options) => Task.FromResult<IStorageFile?>(null);
        public Task<IStorageFolder?> TryGetFolderFromPathAsync(Uri path) => Task.FromResult<IStorageFolder?>(null);
        public Task<IStorageFile?> TryGetFileFromPathAsync(Uri path) => Task.FromResult<IStorageFile?>(null);
    }
}
