using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Copilot;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Plugins;
using MacExplorer.Views.Dialogs;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Area", "FileConversion")]
public sealed class ConversionOptionsDialogAndMenuTests : FileListViewModelTestBase
{
    [AvaloniaTheory(Explicit = true)]
    [Trait("Kind", "UI")]
    [InlineData(false, 460)]
    [InlineData(true, 460)]
    [InlineData(false, 360)]
    [InlineData(true, 360)]
    public void ConversionOptionsDialogRendersCleanlyAcrossThemesAndNarrowWidths(bool dark, double width)
    {
        var fluent = new FluentTheme();
        var components = (Styles)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(
            new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml"));
        Application.Current!.Styles.Insert(0, fluent);
        Application.Current.Styles.Add(components);
        var payload = new ConversionDialogPayload
        {
            Category = "image",
            AvailableFormats = ["Png", "Jpg", "Webp", "Heic", "Ico", "ImagesToPdf"],
            DefaultFormat = "Jpg",
            FileNames = ["vacation-photo-very-long-filename.heic"],
            FilePaths = ["/tmp/vacation-photo-very-long-filename.heic"],
            ImageWidth = 4032,
            ImageHeight = 3024
        };
        var dialog = new ConversionOptionsDialog(payload)
        {
            Width = width,
            RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light
        };
        dialog.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.True(dialog.FindControl<Border>("ImageOptionsGroup")!.IsVisible);
            Assert.True(dialog.FindControl<Border>("QualityRow")!.IsVisible);
            Assert.True(dialog.FindControl<Border>("ResizeModeRow")!.IsVisible);
            Assert.False(dialog.FindControl<Border>("PdfOptionsGroup")!.IsVisible);
            Assert.False(dialog.FindControl<Border>("MediaOptionsGroup")!.IsVisible);

            // All visible settings-group cards must remain borderless (0px solid border) and inside window width
            foreach (var group in dialog.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("settings-group") && b.IsVisible))
            {
                Assert.Equal(new Thickness(0), group.BorderThickness);
                Assert.True(group.Bounds.Width > 0 && group.Bounds.Width <= width);
            }

            // Confirm & Cancel buttons stay visible and unclipped in narrow window
            var confirm = dialog.FindControl<AppButton>("ConfirmButton")!;
            var cancel = dialog.FindControl<AppButton>("CancelButton")!;
            Assert.True(confirm.Bounds.Width > 40 && confirm.Bounds.Height > 20);
            Assert.True(cancel.Bounds.Width > 40 && cancel.Bounds.Height > 20);
            Assert.True(confirm.IsDefault);
            Assert.True(cancel.IsCancel);
        }
        finally
        {
            dialog.Close();
            Dispatcher.UIThread.RunJobs();
            Application.Current.Styles.Remove(components);
            Application.Current.Styles.Remove(fluent);
        }
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public void ConversionOptionsDialogSwitchesCategoriesValidatesPageRangeAndReordersFiles()
    {
        // PDF multi-file reorder + page range validation
        var pdfPayload = new ConversionDialogPayload
        {
            Category = "pdf",
            AvailableFormats = ["PdfMerge", "PdfToPng", "PdfCompress", "PdfToMarkdown"],
            DefaultFormat = "PdfMerge",
            FileNames = ["a.pdf", "b.pdf"],
            FilePaths = ["/tmp/a.pdf", "/tmp/b.pdf"],
            CanReorder = true
        };
        var pdfDialog = new ConversionOptionsDialog(pdfPayload);
        Assert.True(pdfDialog.FindControl<Border>("PdfOptionsGroup")!.IsVisible);
        Assert.True(pdfDialog.FindControl<Border>("PdfReorderRow")!.IsVisible);

        var initialParams = pdfDialog.BuildParameters();
        var initialOrder = initialParams["orderedSourcePaths"].Deserialize(PluginJsonContext.Default.StringArray)!;
        Assert.Equal(["/tmp/a.pdf", "/tmp/b.pdf"], initialOrder);

        // Switch to PdfToPng and verify invalid page range throws clear error
        pdfDialog.FindControl<AppComboBox>("FormatCombo")!.SelectedIndex = 1;
        Assert.True(pdfDialog.FindControl<Border>("PdfPageRangeRow")!.IsVisible);
        pdfDialog.FindControl<TextBox>("PdfPageRangeBox")!.Text = "invalid-range";
        Assert.Throws<InvalidOperationException>(() => pdfDialog.BuildParameters());

        pdfDialog.FindControl<TextBox>("PdfPageRangeBox")!.Text = "1-3, 5";
        var validPdfParams = pdfDialog.BuildParameters();
        Assert.Equal("PdfToPng", validPdfParams["targetFormat"].GetString());
        Assert.Equal("1-3, 5", validPdfParams["pageRange"].GetString());
        Assert.True(validPdfParams["outputToSubfolder"].GetBoolean());

        // Video category switches cleanly
        var videoDialog = new ConversionOptionsDialog(new ConversionDialogPayload
        {
            Category = "video",
            AvailableFormats = ["Mp4", "M4a", "Gif", "VideoFramePng"],
            DefaultFormat = "Mp4",
            FileNames = ["demo.mov"],
            FilePaths = ["/tmp/demo.mov"]
        });
        Assert.True(videoDialog.FindControl<Border>("MediaOptionsGroup")!.IsVisible);
        Assert.True(videoDialog.FindControl<Border>("VideoPresetRow")!.IsVisible);
        Assert.True(videoDialog.FindControl<Border>("VideoCodecRow")!.IsVisible);
        var videoParams = videoDialog.BuildParameters();
        Assert.Equal("Mp4", videoParams["targetFormat"].GetString());
        Assert.Equal("balanced", videoParams["videoPreset"].GetString());
        Assert.Equal("h264", videoParams["videoCodec"].GetString());
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public void ConversionOptionsDialogKeyboardEscapeCancelsAndEnterConfirms()
    {
        var fluent = new FluentTheme();
        var components = (Styles)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(
            new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml"));
        Application.Current!.Styles.Insert(0, fluent);
        Application.Current.Styles.Add(components);
        var payload = new ConversionDialogPayload
        {
            Category = "audio",
            AvailableFormats = ["M4a", "Wav"],
            DefaultFormat = "M4a",
            FileNames = ["voice.wav"],
            FilePaths = ["/tmp/voice.wav"]
        };
        try
        {
            var escapeDialog = new ConversionOptionsDialog(payload);
            var escapeClosed = false;
            escapeDialog.Closed += (_, _) => escapeClosed = true;
            escapeDialog.Show();
            Dispatcher.UIThread.RunJobs();
            escapeDialog.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.True(escapeClosed);

            var enterDialog = new ConversionOptionsDialog(payload);
            var enterClosed = false;
            enterDialog.Closed += (_, _) => enterClosed = true;
            enterDialog.Show();
            Dispatcher.UIThread.RunJobs();
            enterDialog.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.True(enterClosed);
        }
        finally
        {
            Application.Current.Styles.Remove(components);
            Application.Current.Styles.Remove(fluent);
        }
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task ContextMenuCoversAllCategoriesHidesRedundantFormatsAndRegistersCopilotCapabilities()
    {
        var root = Path.Combine(Path.GetTempPath(), "fkfinder-all-conv-menu-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var plugins = new PluginTestEnvironment();
        var files = new FakeFileService(root);
        FileSystemEntry Seed(string name)
        {
            var e = new FileSystemEntry { FullPath = Path.Combine(root, name), Name = name, Extension = Path.GetExtension(name) };
            files.Seed(e);
            return e;
        }
        var png = Seed("pic.png");
        var heic = Seed("photo.heic");
        var pdf1 = Seed("doc1.pdf");
        var pdf2 = Seed("doc2.pdf");
        var xlsx = Seed("data.xlsx");
        var json = Seed("cfg.json");
        var mov = Seed("screen.mov");
        var wav = Seed("sound.wav");
        var dmg = Seed("installer.dmg");

        using var vm = CreateViewModel(files, pluginManager: plugins.Manager);
        try
        {
            await vm.RefreshAsync();

            // PNG hides redundant "转为 PNG"
            vm.SetSelection([png]);
            var pngLabels = Assert.Single(await vm.LoadCompleteFileContextMenuAsync(png), a => a.Label == "文件转换").SubItems!.Select(i => i.Label).ToArray();
            Assert.DoesNotContain("转为 PNG", pngLabels);
            Assert.Contains("转为 JPG", pngLabels);
            Assert.Contains("转为 WebP", pngLabels);
            Assert.Contains("合并为 PDF", pngLabels);
            Assert.Contains("转换格式与设置…", pngLabels);

            // HEIC shows PNG/JPG/WebP/PDF + Configure
            vm.SetSelection([heic]);
            var heicLabels = Assert.Single(await vm.LoadCompleteFileContextMenuAsync(heic), a => a.Label == "文件转换").SubItems!.Select(i => i.Label).ToArray();
            Assert.Contains("转为 PNG", heicLabels);
            Assert.Contains("转为 JPG", heicLabels);
            Assert.Contains("转为 WebP", heicLabels);
            Assert.Contains("转换格式与设置…", heicLabels);

            // Single PDF does not show "合并为单个 PDF"; two PDFs do
            vm.SetSelection([pdf1]);
            var singlePdfLabels = Assert.Single(await vm.LoadCompleteFileContextMenuAsync(pdf1), a => a.Label == "文件转换").SubItems!.Select(i => i.Label).ToArray();
            Assert.DoesNotContain("合并为单个 PDF", singlePdfLabels);
            Assert.Contains("导出为图片（PNG）", singlePdfLabels);
            Assert.Contains("提取文字（.txt）", singlePdfLabels);
            Assert.Contains("压缩 PDF", singlePdfLabels);

            vm.SetSelection([pdf1, pdf2]);
            var multiPdfLabels = Assert.Single(await vm.LoadCompleteFileContextMenuAsync(pdf1), a => a.Label == "文件转换").SubItems!.Select(i => i.Label).ToArray();
            Assert.Contains("合并为单个 PDF", multiPdfLabels);

            // Excel, JSON, MOV, WAV
            vm.SetSelection([xlsx]);
            var xlsxLabels = Assert.Single(await vm.LoadCompleteFileContextMenuAsync(xlsx), a => a.Label == "文件转换").SubItems!.Select(i => i.Label).ToArray();
            Assert.Contains("转为 CSV（.csv）", xlsxLabels);
            Assert.Contains("转为 JSON（.json）", xlsxLabels);

            vm.SetSelection([json]);
            var jsonLabels = Assert.Single(await vm.LoadCompleteFileContextMenuAsync(json), a => a.Label == "文件转换").SubItems!.Select(i => i.Label).ToArray();
            Assert.Contains("转为 YAML（.yaml）", jsonLabels);
            Assert.Contains("转为 XML（.xml）", jsonLabels);

            vm.SetSelection([mov]);
            var movLabels = Assert.Single(await vm.LoadCompleteFileContextMenuAsync(mov), a => a.Label == "文件转换").SubItems!.Select(i => i.Label).ToArray();
            Assert.Contains("转为 MP4", movLabels);
            Assert.Contains("提取音频（M4A）", movLabels);
            Assert.Contains("转为 GIF", movLabels);

            vm.SetSelection([wav]);
            var wavLabels = Assert.Single(await vm.LoadCompleteFileContextMenuAsync(wav), a => a.Label == "文件转换").SubItems!.Select(i => i.Label).ToArray();
            Assert.Contains("转为 M4A", wavLabels);
            Assert.DoesNotContain("转为 WAV", wavLabels);

            // Unsupported binary file has no conversion menu
            vm.SetSelection([dmg]);
            Assert.DoesNotContain(await vm.LoadCompleteFileContextMenuAsync(dmg), a => a.Label == "文件转换");

            // Copilot capability registry exposes all new conversion commands
            var registry = new AppCapabilityRegistry(files, null!, null!, null!, plugins.Manager,
                null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);
            var ids = registry.Catalog.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var cmd in new[] { "to-webp", "images-to-pdf", "merge-pdf", "pdf-to-png", "pdf-to-txt", "compress-pdf",
                                        "to-md", "to-html", "to-csv", "to-xlsx", "to-json", "to-yaml", "to-xml",
                                        "to-mp4", "extract-audio", "to-gif", "to-m4a", "to-wav", "configure" })
                Assert.Contains(AppCapabilityRegistry.PluginCommandId(PluginManager.BuiltInId, cmd), ids);
        }
        finally { Directory.Delete(root, true); }
    }
}
