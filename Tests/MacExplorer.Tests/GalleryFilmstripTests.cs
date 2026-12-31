using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class GalleryFilmstripTests
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO7+8X8AAAAASUVORK5CYII=");

    [Fact]
    public void PortfolioStyle_FilmstripFolders_UseUniformEmptyFolderIconWithoutCoverFetch()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var emptyDir = Path.Combine(tempRoot, "EmptyFolder");
            var photoDir = Path.Combine(tempRoot, "PhotosFolder");
            var placeholderFile = Path.Combine(tempRoot, "notes.bin");
            Directory.CreateDirectory(emptyDir);
            Directory.CreateDirectory(photoDir);
            File.WriteAllBytes(Path.Combine(photoDir, "cover.png"), OnePixelPng);
            File.WriteAllBytes(placeholderFile, [1, 2, 3, 4]);

            var emptyEntry = new FileSystemEntry
            {
                Name = "EmptyFolder",
                FullPath = emptyDir,
                IsDirectory = true,
                IconKey = "folder",
                LastModified = DateTime.UtcNow
            };
            var photoEntry = new FileSystemEntry
            {
                Name = "PhotosFolder",
                FullPath = photoDir,
                IsDirectory = true,
                IconKey = "folder",
                LastModified = DateTime.UtcNow
            };
            var selectedFile = new FileSystemEntry
            {
                Name = "notes.bin",
                FullPath = placeholderFile,
                Extension = ".bin",
                IsDirectory = false,
                Size = 4,
                LastModified = DateTime.UtcNow
            };

            var (thumbService, proxy) = CreateRecordingThumbnailService();
            var view = new FileGalleryView
            {
                Entries = [selectedFile, emptyEntry, photoEntry],
                SelectedEntry = selectedFile,
                ThumbnailService = thumbService,
                FolderStyleOverride = FolderPhotoCoverStyle.Portfolio
            };

            var root = view.RenderNodeTree();

            Assert.Equal(0, view.FolderCoverFetchCount);
            Assert.Equal(0, proxy.CallCount);

            var emptyImg = Assert.IsType<Image>(FindByKey(root, $"gallery-tile-img:{emptyDir}"));
            var photoImg = Assert.IsType<Image>(FindByKey(root, $"gallery-tile-img:{photoDir}"));

            Assert.Equal("folder", GetAttr(emptyImg, "data-thumb-kind"));
            Assert.Equal("folder", GetAttr(photoImg, "data-thumb-kind"));
            Assert.Equal("folder", GetAttr(emptyImg, "data-icon-key"));
            Assert.Equal("folder", GetAttr(photoImg, "data-icon-key"));
            Assert.Equal("svg", GetAttr(emptyImg, "data-icon-source"));
            Assert.Equal("svg", GetAttr(photoImg, "data-icon-source"));
            Assert.NotNull(emptyImg.Source);
            Assert.Same(emptyImg.Source, photoImg.Source);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void Filmstrip_ApplicationAndProjectPackage_UseDedicatedIconsAndNeverFolderIcon()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var regularDir = Path.Combine(tempRoot, "RegularFolder");
            var appWithIconDir = Path.Combine(tempRoot, "Alpha.app");
            var appFallbackDir = Path.Combine(tempRoot, "Beta.app");
            var projectPkgDir = Path.Combine(tempRoot, "Sample.xcodeproj");
            var nativeIconPath = Path.Combine(tempRoot, "alpha-icon.png");
            Directory.CreateDirectory(regularDir);
            Directory.CreateDirectory(appWithIconDir);
            Directory.CreateDirectory(appFallbackDir);
            Directory.CreateDirectory(projectPkgDir);
            File.WriteAllBytes(nativeIconPath, OnePixelPng);

            var regularFolder = new FileSystemEntry
            {
                Name = "RegularFolder",
                FullPath = regularDir,
                IsDirectory = true,
                IconKey = "folder"
            };
            var appWithIcon = new FileSystemEntry
            {
                Name = "Alpha.app",
                FullPath = appWithIconDir,
                Extension = ".app",
                IsDirectory = true,
                IconKey = "folder",
                IconUrl = nativeIconPath
            };
            var appFallback = new FileSystemEntry
            {
                Name = "Beta.app",
                FullPath = appFallbackDir,
                Extension = ".app",
                IsDirectory = true,
                IconKey = "folder"
            };
            var projectPkg = new FileSystemEntry
            {
                Name = "Sample.xcodeproj",
                FullPath = projectPkgDir,
                Extension = ".xcodeproj",
                IsDirectory = true,
                IconKey = "folder"
            };

            Assert.True(appWithIcon.IsApplication);
            Assert.True(appFallback.IsApplication);
            Assert.False(projectPkg.IsApplication);
            Assert.False(projectPkg.DetailsIconSource.IsDirectory);

            var (thumbService, proxy) = CreateRecordingThumbnailService();
            var view = new FileGalleryView
            {
                Entries = [regularFolder, appWithIcon, appFallback, projectPkg],
                SelectedEntry = appWithIcon,
                ThumbnailService = thumbService,
                FolderStyleOverride = FolderPhotoCoverStyle.Portfolio
            };

            var root = view.RenderNodeTree();
            Assert.Equal(0, view.FolderCoverFetchCount);
            Assert.Equal(0, proxy.CallCount);

            var folderImg = Assert.IsType<Image>(FindByKey(root, $"gallery-tile-img:{regularDir}"));

            var appNativeImg = Assert.IsType<Image>(FindByKey(root, $"gallery-tile-img:{appWithIconDir}"));
            Assert.Equal("icon", GetAttr(appNativeImg, "data-thumb-kind"));
            Assert.Equal("app-bundle", GetAttr(appNativeImg, "data-icon-key"));
            Assert.Equal("native", GetAttr(appNativeImg, "data-icon-source"));
            Assert.NotNull(appNativeImg.Source);
            Assert.NotSame(folderImg.Source, appNativeImg.Source);

            var appSvgImg = Assert.IsType<Image>(FindByKey(root, $"gallery-tile-img:{appFallbackDir}"));
            Assert.Equal("icon", GetAttr(appSvgImg, "data-thumb-kind"));
            Assert.Equal("app-bundle", GetAttr(appSvgImg, "data-icon-key"));
            Assert.Equal("svg", GetAttr(appSvgImg, "data-icon-source"));
            Assert.NotNull(appSvgImg.Source);
            Assert.NotSame(folderImg.Source, appSvgImg.Source);

            var pkgImg = Assert.IsType<Image>(FindByKey(root, $"gallery-tile-img:{projectPkgDir}"));
            Assert.Equal("icon", GetAttr(pkgImg, "data-thumb-kind"));
            Assert.NotEqual("folder", GetAttr(pkgImg, "data-icon-key"));
            Assert.False(string.IsNullOrWhiteSpace(GetAttr(pkgImg, "data-icon-key")));
            Assert.Equal("svg", GetAttr(pkgImg, "data-icon-source"));
            Assert.NotNull(pkgImg.Source);
            Assert.NotSame(folderImg.Source, pkgImg.Source);

            var appTile = Assert.IsType<Div>(FindByKey(root, $"gallery-tile:{appWithIconDir}"));
            Assert.Equal("Alpha", GetAttr(appTile, "title"));
            Assert.Equal("Alpha", GetAttr(appTile, "aria-label"));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void Filmstrip_SelectingFolderAppAndProjectPackage_UpdatesSelectionAndAriaSelected()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var folderEntry = new FileSystemEntry
            {
                Name = "Docs",
                FullPath = Path.Combine(tempRoot, "Docs"),
                IsDirectory = true,
                IconKey = "folder"
            };
            var appEntry = new FileSystemEntry
            {
                Name = "Tool.app",
                FullPath = Path.Combine(tempRoot, "Tool.app"),
                Extension = ".app",
                IsDirectory = true,
                IconKey = "app-bundle"
            };
            var packageEntry = new FileSystemEntry
            {
                Name = "App.xcodeproj",
                FullPath = Path.Combine(tempRoot, "App.xcodeproj"),
                Extension = ".xcodeproj",
                IsDirectory = true,
                IconKey = "folder"
            };

            var selectedHistory = new List<string>();
            var view = new FileGalleryView
            {
                Entries = [folderEntry, appEntry, packageEntry],
                SelectedEntry = folderEntry,
                FolderStyleOverride = FolderPhotoCoverStyle.Portfolio,
                OnSelect = e => selectedHistory.Add(e.FullPath)
            };

            var tree1 = view.RenderNodeTree();
            AssertOptionSelected(tree1, folderEntry.FullPath, true);
            AssertOptionSelected(tree1, appEntry.FullPath, false);
            AssertOptionSelected(tree1, packageEntry.FullPath, false);

            view.SelectFilmstripEntry(appEntry);
            var tree2 = view.RenderNodeTree();
            Assert.Equal(appEntry.FullPath, view.SelectedEntry?.FullPath);
            AssertOptionSelected(tree2, folderEntry.FullPath, false);
            AssertOptionSelected(tree2, appEntry.FullPath, true);
            AssertOptionSelected(tree2, packageEntry.FullPath, false);

            view.SelectFilmstripEntry(packageEntry);
            var tree3 = view.RenderNodeTree();
            Assert.Equal(packageEntry.FullPath, view.SelectedEntry?.FullPath);
            AssertOptionSelected(tree3, folderEntry.FullPath, false);
            AssertOptionSelected(tree3, appEntry.FullPath, false);
            AssertOptionSelected(tree3, packageEntry.FullPath, true);

            Assert.Equal(new[] { appEntry.FullPath, packageEntry.FullPath }, selectedHistory);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void Filmstrip_OptionSizingAndPositionMetrics_MatchOriginalAvaloniaStrip()
    {
        // Original Views/FileListView.Gallery.cs & Assets/GalleryStyles.axaml at default 108px:
        // FrameHeight=60, FrameWidth=77, CellWidth=85, ImageSize=48,
        // ListBox Padding="12,4,12,6" + ListBoxItem Margin="3,0" Padding="2,4,2,2"
        // => OptionWidth=89, OptionGap=6, Stride=95 (CellWidth + 10), StripPaddingHorizontal=15.
        var metrics = FileGalleryView.CalculateFilmstripMetrics(108f);
        Assert.Equal(108, metrics.StripHeight);
        Assert.Equal(60, metrics.FrameHeight);
        Assert.Equal(77, metrics.FrameWidth);
        Assert.Equal(85, metrics.CellContentWidth);
        Assert.Equal(89, metrics.OptionWidth);
        Assert.Equal(48, metrics.ImageSize);
        Assert.Equal(6, metrics.OptionGap);
        Assert.Equal(95, metrics.Stride);
        Assert.Equal(15, metrics.StripPaddingHorizontal);
        Assert.Equal(4, metrics.StripPaddingTop);
        Assert.Equal(6, metrics.StripPaddingBottom);
        Assert.Equal(4, metrics.OptionPaddingTop);
        Assert.Equal(2, metrics.OptionPaddingRight);
        Assert.Equal(2, metrics.OptionPaddingBottom);
        Assert.Equal(2, metrics.OptionPaddingLeft);

        var entry = new FileSystemEntry
        {
            Name = "FolderA",
            FullPath = "/tmp/FolderA",
            IsDirectory = true,
            IconKey = "folder"
        };
        var view = new FileGalleryView
        {
            Entries = [entry],
            SelectedEntry = entry,
            FolderStyleOverride = FolderPhotoCoverStyle.Portfolio
        };

        var root = view.RenderNodeTree();
        var strip = Assert.IsType<Div>(FindByKey(root, "gallery-strip"));
        var tile = Assert.IsType<Div>(FindByKey(root, "gallery-tile:/tmp/FolderA"));
        var frame = Assert.IsType<Div>(FindByKey(root, "gallery-tile-frame:/tmp/FolderA"));

        Assert.Contains("gap:6px;", strip.Style.Text ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("padding:4px 15px 6px 15px;", strip.Style.Text ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(Role.Option, tile.Role);
        Assert.Contains("width:89px;", tile.Style.Text ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("padding:4px 2px 2px 2px;", tile.Style.Text ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("width:77px;height:60px;", frame.Style.Text ?? string.Empty, StringComparison.Ordinal);
    }

    private static (IThumbnailService Service, RecordingThumbnailService Proxy) CreateRecordingThumbnailService()
    {
        var service = new RecordingThumbnailService();
        return (service, service);
    }

    private sealed class RecordingThumbnailService : IThumbnailService
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        public Task<ThumbnailResult?> GetThumbnailResultAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _callCount);
            return Task.FromResult<ThumbnailResult?>(null);
        }

        public Task<byte[]?> GetThumbnailAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _callCount);
            return Task.FromResult<byte[]?>(null);
        }

        public Task<byte[]?> GetFaceCropAsync(string filePath, float bx, float by, float bw, float bh, int maxPixelSize = 128, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _callCount);
            return Task.FromResult<byte[]?>(null);
        }

        public bool IsImageFile(string extension)
        {
            Interlocked.Increment(ref _callCount);
            return false;
        }

        public void EvictFromCache(string filePath)
        {
            Interlocked.Increment(ref _callCount);
        }
    }

    private static void AssertOptionSelected(Node root, string fullPath, bool expected)
    {
        var tile = Assert.IsType<Div>(FindByKey(root, $"gallery-tile:{fullPath}"));
        Assert.Equal(expected ? "true" : "false", GetAttr(tile, "aria-selected"));
    }

    private static string? GetAttr(Node node, string name)
    {
        if (node is Div d)
            return d.Attributes[name];
        if (node is Image img)
            return img.Attributes[name];
        return null;
    }

    private static Node? FindByKey(Node? node, string key)
    {
        if (node == null) return null;
        if (string.Equals(node.Key?.ToString(), key, StringComparison.Ordinal))
            return node;
        if (node is Div div)
        {
            for (var i = 0; i < div.Children.Count; i++)
            {
                var found = FindByKey(div.Children[i], key);
                if (found != null) return found;
            }
            return null;
        }

        var type = node.GetType();
        if (type.GetProperty("Child")?.GetValue(node) is Node child)
        {
            var found = FindByKey(child, key);
            if (found != null) return found;
        }
        if (type.GetProperty("Content")?.GetValue(node) is Node content)
        {
            var found = FindByKey(content, key);
            if (found != null) return found;
        }
        if (type.GetProperty("Children")?.GetValue(node) is IEnumerable children)
        {
            foreach (var item in children)
            {
                if (item is Node childNode)
                {
                    var found = FindByKey(childNode, key);
                    if (found != null) return found;
                }
            }
        }
        return null;
    }

    private static string CreateTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"fkfinder-gallery-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { }
    }
}
