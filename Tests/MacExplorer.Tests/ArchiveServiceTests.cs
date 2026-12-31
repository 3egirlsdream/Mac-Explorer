using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "Archive")]
public sealed class ArchiveServiceTests
{
    [Fact]
    public async Task TarGzArchive_ListsItsTarContents()
    {
        var root = Path.Combine(Path.GetTempPath(), "MacExplorer-archive-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "sample.tar.gz");
        try
        {
            using (var output = File.Create(path))
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
            using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
            {
                var file = new PaxTarEntry(TarEntryType.RegularFile, "docs/readme.txt")
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes("super preview"))
                };
                tar.WriteEntry(file);
            }

            var service = new ArchiveService();
            var rootEntries = await service.GetArchiveContentsAsync(path);
            var docs = Assert.Single(rootEntries);
            Assert.True(docs.IsDirectory);
            Assert.Equal("docs", docs.Name);

            var nestedEntries = await service.GetArchiveContentsAsync(path, "docs");
            var readme = Assert.Single(nestedEntries);
            Assert.False(readme.IsDirectory);
            Assert.Equal("readme.txt", readme.Name);

            var previewPath = await service.ExtractEntryToTempAsync(path, "docs/readme.txt", null, TestContext.Current.CancellationToken);
            try
            {
                Assert.Equal("super preview", await File.ReadAllTextAsync(previewPath, TestContext.Current.CancellationToken));
            }
            finally
            {
                Directory.Delete(Path.GetDirectoryName(previewPath)!, recursive: true);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PreviewExtractionFailure_PreservesOriginalErrorAndKeepsFailedCleanupTracked()
    {
        var root = Path.Combine(Path.GetTempPath(), "MacExplorer-archive-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var archivePath = Path.Combine(root, "unsafe.tar");
        try
        {
            using (var output = File.Create(archivePath))
            using (var tar = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true))
            {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "../outside.txt")
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes("unsafe"))
                });
            }

            var failDelete = true;
            string? temporaryRoot = null;
            var service = new ArchiveService(null, null, null, verifiedRoot =>
            {
                temporaryRoot = verifiedRoot;
                if (failDelete)
                    throw new IOException("temporary root is busy");
                if (Directory.Exists(verifiedRoot))
                    Directory.Delete(verifiedRoot, recursive: true);
            });

            var error = await Assert.ThrowsAsync<IOException>(() =>
                service.ExtractEntryToTempAsync(archivePath, "../outside.txt"));
            Assert.Equal(LocalizationText.Get("压缩包包含越界路径。"), error.Message);
            Assert.NotNull(temporaryRoot);
            Assert.True(Directory.Exists(temporaryRoot));

            failDelete = false;
            Assert.True(service.TryReleaseTemporaryPreviewFile(temporaryRoot!));
            Assert.False(Directory.Exists(temporaryRoot));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

}
