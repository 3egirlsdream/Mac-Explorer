using System.Xml.Linq;
using MacExplorer.Platforms.MacCatalyst.Services;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "MacDefaultAppService")]
public sealed class MacDefaultAppServiceTests
{
    private const string AppId = "com.thankful.top.macexplorer";
    private const string FinderId = "com.apple.finder";

    [Fact]
    public void FolderPreferenceUpdateReplacesDuplicatesAndPreservesOtherAssociations()
    {
        var handlers = XElement.Parse("""
            <array>
              <dict><key>LSHandlerContentType</key><string>public.plain-text</string><key>LSHandlerRoleAll</key><string>com.other.editor</string><key>LSHandlerPreferredVersions</key><dict><key>LSHandlerRoleAll</key><string>-</string></dict></dict>
              <dict><key>LSHandlerContentType</key><string>public.folder</string><key>LSHandlerRoleAll</key><string>com.apple.finder</string></dict>
              <dict><key>LSHandlerURLScheme</key><string>https</string><key>LSHandlerRoleAll</key><string>com.other.browser</string></dict>
              <dict><key>LSHandlerContentType</key><string>public.folder</string><key>LSHandlerRoleViewer</key><string>com.old.viewer</string></dict>
            </array>
            """);
        var original = new XElement(handlers);

        var updated = MacDefaultAppService.UpdateFolderHandlers(handlers, AppId);

        Assert.True(XNode.DeepEquals(original, handlers));
        Assert.Equal(3, updated.Elements().Count());
        Assert.True(XNode.DeepEquals(original.Elements().First(), updated.Elements().First()));
        Assert.True(XNode.DeepEquals(original.Elements().ElementAt(2), updated.Elements().ElementAt(1)));
        Assert.Equal(AppId, MacDefaultAppService.GetSavedFolderHandler(updated));
        var added = updated.Elements("dict").Last();
        var preferredVersions = added.Elements("key")
            .FirstOrDefault(k => k.Value == "LSHandlerPreferredVersions")?.NextNode as XElement;
        Assert.NotNull(preferredVersions);
        Assert.Equal("-", preferredVersions.Elements("key")
            .FirstOrDefault(k => k.Value == "LSHandlerRoleAll")?.NextNode is XElement versionValue ? versionValue.Value : null);
        Assert.True(XNode.DeepEquals(updated, MacDefaultAppService.UpdateFolderHandlers(updated, AppId)));
    }

    [Fact]
    public void MacInfoPlistDeclaresViewerForPublicItemSoSandboxedFileViewersCanRevealFiles()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "MacExplorer.csproj")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var plistPath = Path.Combine(dir.FullName, "Platforms", "MacOS", "Info.plist");
        var doc = XDocument.Load(plistPath);
        var docTypes = doc.Root!.Element("dict")!.Elements("key")
            .First(k => k.Value == "CFBundleDocumentTypes").NextNode as XElement;
        Assert.NotNull(docTypes);

        var entries = docTypes.Elements("dict").ToList();
        Assert.Contains(entries, d =>
            PlistString(d, "CFBundleTypeRole") == "Viewer"
            && PlistString(d, "LSHandlerRank") == "None"
            && PlistStringArray(d, "LSItemContentTypes").Contains("public.item"));
        Assert.Contains(entries, d =>
            PlistString(d, "CFBundleTypeRole") == "Viewer"
            && PlistString(d, "LSHandlerRank") == "Alternate"
            && PlistStringArray(d, "LSItemContentTypes").Contains("public.folder"));

        static string? PlistString(XElement dict, string key) =>
            dict.Elements("key").FirstOrDefault(k => k.Value == key)?.NextNode is XElement v && v.Name == "string"
                ? v.Value
                : null;

        static string[] PlistStringArray(XElement dict, string key) =>
            dict.Elements("key").FirstOrDefault(k => k.Value == key)?.NextNode is XElement v && v.Name == "array"
                ? v.Elements("string").Select(s => s.Value).ToArray()
                : [];
    }

    [Fact]
    public void SavedFolderPreferenceCanBeEnabledAndRestoredBeforeSystemCacheRefreshes()
    {
        var handlers = new XElement("array");
        Assert.Null(MacDefaultAppService.GetSavedFolderHandler(handlers));

        handlers = MacDefaultAppService.UpdateFolderHandlers(handlers, AppId);
        Assert.Equal(AppId, MacDefaultAppService.GetSavedFolderHandler(handlers));

        handlers = MacDefaultAppService.UpdateFolderHandlers(handlers, FinderId);
        Assert.Equal(FinderId, MacDefaultAppService.GetSavedFolderHandler(handlers));
        Assert.Single(handlers.Elements());
    }

    [Theory]
    [InlineData(AppId, null, false)]
    [InlineData(FinderId, AppId, false)]
    [InlineData(AppId, "com.other.viewer", false)]
    [InlineData(AppId, AppId, true)]
    public void DefaultStatusRequiresBothSystemPreferences(string folder, string? viewer, bool expected)
    {
        var service = new FakeService { Folder = folder, Viewer = viewer };

        Assert.Equal(expected, service.IsDefaultFolderHandler());
    }

    [Fact]
    public void EnableSetsBothPreferencesAndRequestsComputerRestart()
    {
        var service = new FakeService();

        var result = service.SetAsDefaultFolderHandler();

        Assert.True(result.Success, result.Message);
        Assert.True(service.IsDefaultFolderHandler());
        Assert.Contains("请重启电脑", result.Message);
    }

    [Fact]
    public void DisableRestoresFinderAndRemovesFileViewerOverride()
    {
        var service = new FakeService { Folder = AppId, Viewer = AppId };

        var result = service.ResetDefaultFolderHandler();

        Assert.True(result.Success, result.Message);
        Assert.Equal(FinderId, service.Folder);
        Assert.Null(service.Viewer);
        Assert.False(service.IsDefaultFolderHandler());
        Assert.Contains("请重启电脑", result.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedOrIgnoredViewerWriteRestoresPreviousPreferences(bool ignoreWrite)
    {
        var service = new FakeService
        {
            Folder = "com.other.manager", Viewer = "com.other.viewer",
            FailViewerWrite = !ignoreWrite, IgnoreViewerWrite = ignoreWrite
        };

        var result = service.SetAsDefaultFolderHandler();

        Assert.False(result.Success);
        Assert.Equal("com.other.manager", service.Folder);
        Assert.Equal("com.other.viewer", service.Viewer);
        Assert.DoesNotContain("请重启电脑", result.Message);
    }

    [Fact]
    public void FailedFolderWriteDoesNotLeaveViewerOverrideEnabled()
    {
        var service = new FakeService { FailFolderWrite = true };

        var result = service.SetAsDefaultFolderHandler();

        Assert.False(result.Success);
        Assert.Equal(FinderId, service.Folder);
        Assert.Null(service.Viewer);
    }

    [Theory]
    [InlineData(AppId, AppId, FinderId, true, true, false)]
    [InlineData(AppId, AppId, AppId, true, false, false)]
    [InlineData(FinderId, null, AppId, false, true, false)]
    [InlineData(FinderId, null, FinderId, false, false, false)]
    [InlineData(AppId, null, AppId, false, false, true)]
    [InlineData(FinderId, AppId, FinderId, false, false, true)]
    [InlineData(AppId, AppId, null, true, null, false)]
    public void StatusSeparatesSavedConfigurationFromEffectiveHandler(string folder, string? viewer,
        string? effective, bool enabled, bool? pending, bool partial)
    {
        var service = new FakeService { Folder = folder, Viewer = viewer, Effective = effective };
        var status = service.GetFolderHandlerStatus();
        Assert.Equal(enabled, status.IsDefault);
        Assert.Equal(pending, status.RequiresRestart);
        Assert.Equal(partial, status.IsPartial);
    }

    [Fact]
    public void StatusReadsExternalChangesAndDoesNotTreatReadFailureAsDisabled()
    {
        var service = new FakeService { Folder = AppId, Viewer = AppId };
        Assert.True(service.GetFolderHandlerStatus().RequiresRestart);
        service.Effective = AppId;
        Assert.False(service.GetFolderHandlerStatus().RequiresRestart);
        service.Folder = FinderId;
        service.Viewer = null;
        Assert.False(service.GetFolderHandlerStatus().IsDefault);
        Assert.True(service.GetFolderHandlerStatus().RequiresRestart);
        service.FailRead = true;
        Assert.Null(service.GetFolderHandlerStatus().IsDefault);
    }

    private sealed class FakeService : MacDefaultAppService
    {
        internal string Folder = FinderId;
        internal string? Effective = FinderId;
        internal bool FailRead;
        internal override string? ReadEffectiveFolderHandler() => Effective;
        internal string? Viewer;
        internal bool FailFolderWrite;
        internal bool FailViewerWrite;
        internal bool IgnoreViewerWrite;

        internal override string? ReadFolderHandler() => FailRead ? throw new InvalidOperationException("Read failed") : Folder;
        internal override string? ReadFileViewer() => Viewer;

        internal override void WriteFolderHandler(string bundleId)
        {
            if (bundleId == AppId && FailFolderWrite)
                throw new InvalidOperationException("Folder write failed");
            Folder = bundleId;
        }

        internal override void WriteFileViewer(string? bundleId)
        {
            if (bundleId == AppId && FailViewerWrite)
                throw new InvalidOperationException("Viewer write failed");
            if (bundleId == AppId && IgnoreViewerWrite) return;
            Viewer = bundleId;
        }
    }

}
