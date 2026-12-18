using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Views;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "InfoPanel")]
public sealed class InfoPanelXmpBadgeTests : FileListViewModelTestBase
{
    [AvaloniaFact]
    public async Task InfoPanelShowsXmpBadgeOnlyForXmpOnlyMetadataFields()
    {
        using var language = new LocalizationService(new StartupSettings(), () => AppLanguage.ChineseSimplified);
        var root = Path.Combine(Path.GetTempPath(), "fkfinder-info-xmp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "photo.jpg");
        await File.WriteAllBytesAsync(path, [0xFF, 0xD8, 0xFF, 0xD9], TestContext.Current.CancellationToken);

        using var vm = CreateViewModel(new FakeFileService(root));
        vm.IsInfoPanelVisible = true;
        vm.SelectedEntries.Add(new FileSystemEntry { FullPath = path, Name = "photo.jpg", Extension = ".jpg", Size = 4 });
        vm.CurrentMetadata = new FileMetadata
        {
            FullPath = path,
            Name = "photo.jpg",
            ImageInfo = new ImageMetadata
            {
                PixelWidth = 5749,
                PixelHeight = 3832,
                CameraMake = "SONY",
                CameraModel = "ILCE-7M2",
                LensModel = "Sony FE 24-105mm F4 G OSS",
                PhotoTakenDate = new DateTime(2020, 6, 27, 5, 34, 52),
                XmpOnlyFields = new HashSet<string>(StringComparer.Ordinal)
                {
                    nameof(ImageMetadata.CameraMake),
                    nameof(ImageMetadata.CameraModel),
                    nameof(ImageMetadata.PhotoTakenDate)
                }
            }
        };

        var panel = new InfoPanelView { DataContext = vm };
        var window = new Window { Width = 340, Height = 800, Content = panel };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var exifPanel = panel.FindControl<StackPanel>("ExifFieldsPanel")!;
            var rows = exifPanel.Children.OfType<Border>().ToList();
            Assert.Equal(5, rows.Count);

            var badges = exifPanel.GetVisualDescendants()
                .OfType<Border>()
                .Where(b => b.Classes.Contains("info-source-badge"))
                .ToList();
            Assert.Equal(3, badges.Count);

            foreach (var badge in badges)
            {
                var text = Assert.IsType<TextBlock>(badge.Child);
                Assert.Equal("XMP", text.Text);
                Assert.Equal("仅存在于 XMP 元数据，标准 EXIF 中不含此字段", ToolTip.GetTip(badge));
            }

            // LensModel was not in XmpOnlyFields -> its row must have no badge.
            var lensRow = rows.Single(r =>
                r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Sony FE 24-105mm F4 G OSS"));
            Assert.DoesNotContain(lensRow.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("info-source-badge"));

            // Switching language updates the tooltip on XMP badges.
            language.SetLanguage(AppLanguage.English);
            Dispatcher.UIThread.RunJobs();
            var englishBadges = exifPanel.GetVisualDescendants()
                .OfType<Border>()
                .Where(b => b.Classes.Contains("info-source-badge"))
                .ToList();
            Assert.Equal(3, englishBadges.Count);
            Assert.All(englishBadges, b =>
                Assert.Equal("Stored in XMP metadata only, not in standard EXIF", ToolTip.GetTip(b)));
        }
        finally
        {
            window.Close();
            Directory.Delete(root, true);
        }
    }
}
