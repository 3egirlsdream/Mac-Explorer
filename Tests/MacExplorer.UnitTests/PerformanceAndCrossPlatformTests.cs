using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.Indexing;
using MacExplorer.Models;
using MacExplorer.Platforms.Shared;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Search;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.UnitTests;

public sealed class PerformanceAndCrossPlatformTests
{
    [Fact]
    public void BackgroundTaskOverlapsHandlesWindowsBackslashAndCase()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(BackgroundTaskManager.Overlaps(@"C:\Work\Repo", @"C:\Work\Repo\Sub\file.txt"));
        Assert.True(BackgroundTaskManager.Overlaps(@"C:\Work\Repo\Sub\file.txt", @"c:\work\repo"));
        Assert.False(BackgroundTaskManager.Overlaps(@"C:\Work\Repo", @"C:\Work\Repo2\file.txt"));
    }

#if WINDOWS
    [Fact]
    public async Task WindowsEnumerationPreservesLeadingDotExtensionAndLazyFullPath()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tempDir = Path.Combine(Path.GetTempPath(), "MExplorer_PerfExt_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "notes.PDF"), "pdf");
            File.WriteAllText(Path.Combine(tempDir, "code.cs"), "cs");
            Directory.CreateDirectory(Path.Combine(tempDir, "sub"));

            var svc = new Platforms.Windows.Services.WindowsFileService();
            var entries = await svc.GetDirectoryContentsAsync(tempDir, TestContext.Current.CancellationToken);

            var pdf = entries.Single(e => e.Name == "notes.PDF");
            Assert.Equal(".pdf", pdf.Extension);
            Assert.NotEqual("file-generic", pdf.IconKey);
            Assert.Equal(Path.Combine(tempDir, "notes.PDF"), pdf.FullPath);

            var cs = entries.Single(e => e.Name == "code.cs");
            Assert.Equal(".cs", cs.Extension);

            var sub = entries.Single(e => e.Name == "sub");
            Assert.True(sub.IsDirectory);
            Assert.Equal(string.Empty, sub.Extension);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
#endif

    [Theory]
    [InlineData(SortField.Name, true, SortPriority.Files)]
    [InlineData(SortField.Name, false, SortPriority.Files)]
    [InlineData(SortField.Name, true, SortPriority.Folders)]
    [InlineData(SortField.Name, false, SortPriority.Folders)]
    [InlineData(SortField.Name, true, SortPriority.None)]
    [InlineData(SortField.Size, true, SortPriority.Files)]
    [InlineData(SortField.Size, false, SortPriority.Folders)]
    [InlineData(SortField.Modified, true, SortPriority.Files)]
    [InlineData(SortField.Modified, false, SortPriority.None)]
    [InlineData(SortField.Type, true, SortPriority.Files)]
    [InlineData(SortField.Type, false, SortPriority.Files)]
    public void FastEntrySorterMatchesEntriesComparerExactly(SortField field, bool ascending, SortPriority priority)
    {
        var baseTime = new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);
        var entries = new List<FileSystemEntry>(600);
        for (var i = 0; i < 600; i++)
        {
            var isDir = i % 7 == 0;
            var prefix = (i % 5) switch
            {
                0 => "文档报告_",
                1 => "Alpha_",
                2 => "alpha_",
                3 => "item_",
                _ => "Zebra_"
            };
            var ext = isDir ? string.Empty : (i % 3 == 0 ? ".txt" : i % 3 == 1 ? ".jpg" : ".cs");
            entries.Add(new FileSystemEntry
            {
                ParentDirectory = @"C:\Bench",
                Name = $"{prefix}{(600 - i) % 120:D3}_{i:D4}{ext}",
                IsDirectory = isDir,
                Extension = ext,
                Size = isDir ? 0 : (i % 11) * 1024L,
                LastModified = baseTime.AddMinutes(i % 13)
            });
        }

        var vm = new SortFilterViewModel { SortField = field, SortAscending = ascending, SortPriority = priority };
        var expected = entries.OrderBy(e => e, vm.BuildEntriesComparer()).ToArray();
        var actual = FastEntrySorter.SortStable(entries, field, ascending, priority);

        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
            Assert.Same(expected[i], actual[i]);
    }

    [Fact]
    public void CompactNameIndexBuildsPersistsAndSearchesAccurately()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "MExplorer_CompactIdx_" + Guid.NewGuid().ToString("N"));
        var subDir = Path.Combine(tempDir, "docs");
        var hiddenDir = Path.Combine(tempDir, ".secret");
        Directory.CreateDirectory(subDir);
        Directory.CreateDirectory(hiddenDir);
        var snapFile = Path.Combine(tempDir, "snapshot.mxi");
        try
        {
            File.WriteAllText(Path.Combine(subDir, "文档报告_2026.pdf"), "a");
            File.WriteAllText(Path.Combine(subDir, "needle_target_99999.txt"), "b");
            File.WriteAllText(Path.Combine(tempDir, "readme.md"), "c");
            File.WriteAllText(Path.Combine(hiddenDir, "hidden_needle.txt"), "d");

            var config = new IndexConfiguration();
            var pinyin = new EmbeddedPinyinInitials();
            var snap = CompactNameIndex.Build(tempDir, config, pinyin, TestContext.Current.CancellationToken);
            Assert.True(snap.Count >= 6);

            CompactNameIndex.SaveSnapshot(snapFile, snap);
            var reloaded = CompactNameIndex.TryLoadSnapshot(snapFile);
            Assert.NotNull(reloaded);
            Assert.Equal(snap.Count, reloaded!.Count);

            var index = new CompactNameIndex();
            index.SetSnapshot(reloaded);

            var opts = new SearchOptions(HideSystemFiles: true, HideDotFiles: true, HideDotFolders: true, UsePinyin: true);

            var needleHits = index.Search(tempDir, SearchQuery.Parse("needle_target_99999"), opts, 50);
            Assert.Single(needleHits);
            Assert.Equal("needle_target_99999.txt", needleHits[0].Name);

            var pinyinHits = index.Search(tempDir, SearchQuery.Parse("wdbg"), opts, 50);
            Assert.Contains(pinyinHits, h => h.Name == "文档报告_2026.pdf");

            var extHits = index.Search(tempDir, SearchQuery.Parse("ext:pdf"), opts, 50);
            Assert.Single(extHits);
            Assert.Equal("文档报告_2026.pdf", extHits[0].Name);

            // Hidden folder descendants must be hidden when HideDotFolders = true
            var hiddenHits = index.Search(tempDir, SearchQuery.Parse("hidden_needle"), opts, 50);
            Assert.Empty(hiddenHits);

            // Subdirectory scoping excludes sibling files
            var scopedHits = index.Search(subDir, SearchQuery.Parse("readme"), opts, 50);
            Assert.Empty(scopedHits);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

#if WINDOWS
    [Fact]
    public void WindowsFastTreeDeleteRemovesNestedDirectoriesAndReadOnlyFiles()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tempDir = Path.Combine(Path.GetTempPath(), "MExplorer_FastDel_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            for (var d = 0; d < 10; d++)
            {
                var sub = Path.Combine(tempDir, $"dir_{d}");
                Directory.CreateDirectory(sub);
                for (var f = 0; f < 50; f++)
                {
                    var p = Path.Combine(sub, $"f_{f}.txt");
                    File.WriteAllText(p, "x");
                    if (f == 0) File.SetAttributes(p, FileAttributes.ReadOnly);
                }
            }

            Platforms.Windows.Native.WindowsFileOperationNative.DeleteTreeFast(tempDir);
            Assert.False(Directory.Exists(tempDir));
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
#endif
}
