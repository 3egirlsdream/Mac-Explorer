using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class GalleryWindowsFilmstripParityTests
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO7+8X8AAAAASUVORK5CYII=");

    [Fact]
    public void TextSnippetFallbackPolicy_DisablesTextSnippetOnlyOnWindows()
    {
        Assert.False(FileGalleryView.ShouldUseFilmstripTextSnippetFallback(isTextEntry: true, isWindows: true));
        Assert.True(FileGalleryView.ShouldUseFilmstripTextSnippetFallback(isTextEntry: true, isWindows: false));
        Assert.False(FileGalleryView.ShouldUseFilmstripTextSnippetFallback(isTextEntry: false, isWindows: true));
        Assert.False(FileGalleryView.ShouldUseFilmstripTextSnippetFallback(isTextEntry: false, isWindows: false));

        var tempRoot = CreateTempDirectory();
        try
        {
            var txtEntry = CreateTempTextEntry(tempRoot, "notes.txt", ".txt", "plain text");
            var jsonEntry = CreateTempTextEntry(tempRoot, "config.json", ".json", "{\"ok\":true}");
            var mdEntry = CreateTempTextEntry(tempRoot, "readme.md", ".md", "# Heading");
            var pngPath = Path.Combine(tempRoot, "sample.png");
            File.WriteAllBytes(pngPath, OnePixelPng);
            var pngEntry = new FileSystemEntry
            {
                Name = "sample.png",
                FullPath = pngPath,
                Extension = ".png",
                IsDirectory = false,
                IconKey = "file",
                Size = OnePixelPng.Length,
                LastModified = DateTime.UtcNow
            };

            foreach (var entry in new[] { txtEntry, jsonEntry, mdEntry })
            {
                Assert.False(FileGalleryView.ShouldUseFilmstripTextSnippetFallback(entry, isWindows: true));
                Assert.True(FileGalleryView.ShouldUseFilmstripTextSnippetFallback(entry, isWindows: false));
            }

            Assert.False(FileGalleryView.ShouldUseFilmstripTextSnippetFallback(pngEntry, isWindows: true));
            Assert.False(FileGalleryView.ShouldUseFilmstripTextSnippetFallback(pngEntry, isWindows: false));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task WindowsFilmstrip_NullThumbnailServiceResult_FallsBackToFileTypeIconForTxtJsonAndMd()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var txtEntry = CreateTempTextEntry(tempRoot, "notes.txt", ".txt", "Line 1\nLine 2\nPlain text body");
            var jsonEntry = CreateTempTextEntry(tempRoot, "settings.json", ".json", "{\n  \"mode\": \"gallery\"\n}");
            var mdEntry = CreateTempTextEntry(tempRoot, "guide.md", ".md", "# Title\n\nMarkdown body");
            var entries = new[] { txtEntry, jsonEntry, mdEntry };

            var thumbService = new StubThumbnailService(bitmapBytes: null);
            var view = new FileGalleryView
            {
                Entries = entries,
                SelectedEntry = txtEntry,
                ThumbnailService = thumbService,
                FolderStyleOverride = FolderPhotoCoverStyle.Portfolio,
                IsWindowsPlatformOverrideForTests = true
            };

            Node root = view.RenderNodeTree();

            var ready = await WaitUntilAsync(() =>
            {
                root = view.RenderNodeTree();
                if (!view.HasFilmstripThumbnailMissForTests(txtEntry.FullPath)
                    || !view.HasFilmstripThumbnailMissForTests(jsonEntry.FullPath)
                    || !view.HasFilmstripThumbnailMissForTests(mdEntry.FullPath))
                {
                    return false;
                }

                var heroText = FindByKey(root, $"hero-text:{txtEntry.FullPath}");
                return heroText != null && GetAttr(heroText, "data-gallery-preview") == "text";
            });

            Assert.True(ready, "Timed out waiting for thumbnail misses and main text preview to settle.");

            // Re-render after both thumbnail misses and main-stage text cache warm-up.
            root = view.RenderNodeTree();

            Assert.True(thumbService.CallCount >= entries.Length);

            var heroNode = Assert.IsType<Div>(FindByKey(root, $"hero-text:{txtEntry.FullPath}"));
            Assert.Equal("text", GetAttr(heroNode, "data-gallery-preview"));

            foreach (var entry in entries)
            {
                Assert.Null(FindByKey(root, $"gallery-tile-text:{entry.FullPath}"));

                var iconImg = Assert.IsType<Image>(FindByKey(root, $"gallery-tile-img:{entry.FullPath}"));
                Assert.Equal("icon", GetAttr(iconImg, "data-thumb-kind"));
                Assert.Equal(FileIconResolver.ResolveIconKey(entry.Extension, entry.Name), GetAttr(iconImg, "data-icon-key"));
                Assert.Equal("svg", GetAttr(iconImg, "data-icon-source"));
                Assert.NotNull(iconImg.Source);
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task NonWindowsFilmstrip_NullThumbnailServiceResult_PreservesTextSnippetFallback()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var txtEntry = CreateTempTextEntry(tempRoot, "notes.txt", ".txt", "Line 1\nLine 2\nPlain text body");
            var jsonEntry = CreateTempTextEntry(tempRoot, "settings.json", ".json", "{\n  \"mode\": \"gallery\"\n}");
            var mdEntry = CreateTempTextEntry(tempRoot, "guide.md", ".md", "# Title\n\nMarkdown body");
            var entries = new[] { txtEntry, jsonEntry, mdEntry };

            var thumbService = new StubThumbnailService(bitmapBytes: null);
            var view = new FileGalleryView
            {
                Entries = entries,
                SelectedEntry = txtEntry,
                ThumbnailService = thumbService,
                FolderStyleOverride = FolderPhotoCoverStyle.Portfolio,
                IsWindowsPlatformOverrideForTests = false
            };

            Node root = view.RenderNodeTree();

            var ready = await WaitUntilAsync(() =>
            {
                root = view.RenderNodeTree();
                foreach (var entry in entries)
                {
                    var textNode = FindByKey(root, $"gallery-tile-text:{entry.FullPath}");
                    if (textNode == null || GetAttr(textNode, "data-thumb-kind") != "text-snippet")
                        return false;
                }
                return true;
            });

            Assert.True(ready, "Timed out waiting for non-Windows filmstrip text snippet fallback.");

            foreach (var entry in entries)
            {
                var textTile = Assert.IsType<Div>(FindByKey(root, $"gallery-tile-text:{entry.FullPath}"));
                Assert.Equal("text-snippet", GetAttr(textTile, "data-thumb-kind"));
                Assert.Null(FindByKey(root, $"gallery-tile-img:{entry.FullPath}"));
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task WindowsFilmstrip_RealThumbnailBitmap_TakesPriorityOverIconFallback()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var txtEntry = CreateTempTextEntry(tempRoot, "notes.txt", ".txt", "Line 1\nLine 2");
            var jsonEntry = CreateTempTextEntry(tempRoot, "settings.json", ".json", "{\"ok\":true}");
            var mdEntry = CreateTempTextEntry(tempRoot, "guide.md", ".md", "# Title");
            var entries = new[] { txtEntry, jsonEntry, mdEntry };

            var thumbService = new StubThumbnailService(bitmapBytes: OnePixelPng);
            var view = new FileGalleryView
            {
                Entries = entries,
                SelectedEntry = txtEntry,
                ThumbnailService = thumbService,
                FolderStyleOverride = FolderPhotoCoverStyle.Portfolio,
                IsWindowsPlatformOverrideForTests = true
            };

            Node root = view.RenderNodeTree();

            var ready = await WaitUntilAsync(() =>
            {
                root = view.RenderNodeTree();
                foreach (var entry in entries)
                {
                    var img = FindByKey(root, $"gallery-tile-img:{entry.FullPath}") as Image;
                    if (img == null || GetAttr(img, "data-thumb-kind") != "bitmap")
                        return false;
                }
                return true;
            });

            Assert.True(ready, "Timed out waiting for real thumbnail bitmaps on Windows filmstrip.");

            foreach (var entry in entries)
            {
                Assert.Null(FindByKey(root, $"gallery-tile-text:{entry.FullPath}"));
                var thumbImg = Assert.IsType<Image>(FindByKey(root, $"gallery-tile-img:{entry.FullPath}"));
                Assert.Equal("bitmap", GetAttr(thumbImg, "data-thumb-kind"));
                Assert.NotNull(thumbImg.Source);
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private static FileSystemEntry CreateTempTextEntry(string dir, string name, string extension, string content)
    {
        var fullPath = Path.Combine(dir, name);
        File.WriteAllText(fullPath, content);
        var info = new FileInfo(fullPath);
        return new FileSystemEntry
        {
            Name = name,
            FullPath = fullPath,
            Extension = extension,
            IsDirectory = false,
            IconKey = "file",
            Size = info.Length,
            LastModified = info.LastWriteTimeUtc
        };
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate())
                return true;
            await Task.Delay(15).ConfigureAwait(false);
        }
        return predicate();
    }

    private sealed class StubThumbnailService : IThumbnailService
    {
        private readonly byte[]? _bitmapBytes;
        private int _callCount;

        public StubThumbnailService(byte[]? bitmapBytes)
        {
            _bitmapBytes = bitmapBytes;
        }

        public int CallCount => Volatile.Read(ref _callCount);

        public Task<ThumbnailResult?> GetThumbnailResultAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _callCount);
            if (_bitmapBytes == null)
                return Task.FromResult<ThumbnailResult?>(null);
            return Task.FromResult<ThumbnailResult?>(new ThumbnailResult(_bitmapBytes, string.Empty));
        }

        public Task<byte[]?> GetThumbnailAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _callCount);
            return Task.FromResult(_bitmapBytes);
        }

        public Task<byte[]?> GetFaceCropAsync(string filePath, float bx, float by, float bw, float bh, int maxPixelSize = 128, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _callCount);
            return Task.FromResult<byte[]?>(null);
        }

        public Task<Avalonia.Media.Imaging.Bitmap?> GetThumbnailBitmapAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _callCount);
            if (_bitmapBytes == null) return Task.FromResult<Avalonia.Media.Imaging.Bitmap?>(null);
            using var bitmap = new SkiaSharp.SKBitmap(8, 8);
            bitmap.Erase(SkiaSharp.SKColors.Blue);
            using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
            using var png = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            using var stream = new MemoryStream(png.ToArray());
            return Task.FromResult<Avalonia.Media.Imaging.Bitmap?>(new Avalonia.Media.Imaging.Bitmap(stream));
        }

        public bool IsImageFile(string extension) => false;

        public void EvictFromCache(string filePath)
        {
        }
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
        var dir = Path.Combine(Path.GetTempPath(), $"fkfinder-gallery-win-parity-{Guid.NewGuid():N}");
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
