#if DEBUG
using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace MacExplorer.Tools.Testing;

internal static class MillerColumnsSmoke
{
    internal static async Task RunAsync(MainWindow owner)
    {
        var root = RuntimePaths.TestRoot ?? throw new InvalidOperationException("An isolated test profile is required.");
        var output = Environment.GetEnvironmentVariable("MACEXPLORER_COLUMNS_SMOKE_OUT")
            ?? Path.Combine(root, "miller-columns");
        var fixtureDir = Path.Combine(root, "columns-fixture");
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(fixtureDir);

        string? error = null;
        var shots = new List<string>();
        try
        {
            CreateFixtures(fixtureDir);
            owner.Width = 1240;
            owner.Height = 760;
            owner.RequestedThemeVariant = ThemeVariant.Light;
            owner.ShowAndActivate();

            var vm = owner.DataContext as MainWindowViewModel
                ?? throw new InvalidOperationException("MainWindowViewModel not found.");
            var settings = App.Services.GetRequiredService<ISettingsService>();

            // 1. Apply non-default folder style ("Portfolio") BEFORE opening Column View as default mode.
            settings.Set(FolderPhotoCoverStyles.SettingKey, FolderPhotoCoverStyle.Portfolio.ToString());
            settings.Set("ViewMode", nameof(ViewMode.Column));

            // Create a brand-new tab whose initial saved ViewMode is Column (simulating app default = Column).
            await owner.OpenNewTabAsync(fixtureDir);
            await Task.Delay(350);
            var colFileList = vm.FileList;
            if (colFileList.ViewMode != ViewMode.Column)
                throw new InvalidOperationException($"Expected default ViewMode.Column, got {colFileList.ViewMode}");

            await WaitAsync(() => !colFileList.IsDirectoryLoading && colFileList.Entries.Count >= 5);
            await Task.Delay(500);
            await CaptureAsync("01-default-column-entry");

            // 2. Expand "FKFinder" folder -> select "XCODE_编译说明.md" -> verify inline tiled InfoPanelView on right blank space!
            var fkFolder = colFileList.MillerColumns[0].Entries.First(e => e.Name == "FKFinder");
            await colFileList.OpenColumnForFolderAsync(0, fkFolder);
            await WaitAsync(() => colFileList.MillerColumns.Count == 2 && !colFileList.MillerColumns[1].IsLoading);
            await Task.Delay(250);

            var mdFile = colFileList.MillerColumns[1].Entries.First(e => e.Name == "XCODE_编译说明.md");
            colFileList.SelectSingleColumnEntry(1, mdFile);
            await Task.Delay(700);
            await CaptureAsync("02-column-inline-detail-markdown");

            // 3. Select a photo file to verify image preview inside the inline tiled panel!
            var imgFile = colFileList.MillerColumns[1].Entries.First(e => e.Name == "cover-preview.jpg");
            colFileList.SelectSingleColumnEntry(1, imgFile);
            await Task.Delay(700);
            await CaptureAsync("03-column-inline-detail-image");

            // 4. Dark mode with inline tiled details panel + folder style!
            owner.RequestedThemeVariant = ThemeVariant.Dark;
            await Task.Delay(400);
            await CaptureAsync("04-column-dark-inline-detail");

            // 5. Switch default mode to Gallery and open a brand-new tab into fixtureDir/FKFinder -> verify NOT blank!
            owner.RequestedThemeVariant = ThemeVariant.Light;
            settings.Set("ViewMode", nameof(ViewMode.Gallery));
            await owner.OpenNewTabAsync(Path.Combine(fixtureDir, "FKFinder"));
            await Task.Delay(350);
            var galFileList = vm.FileList;
            if (galFileList.ViewMode != ViewMode.Gallery)
                throw new InvalidOperationException($"Expected default ViewMode.Gallery, got {galFileList.ViewMode}");

            await WaitAsync(() => !galFileList.IsDirectoryLoading && galFileList.Entries.Count >= 4);
            var galView = owner.GetVisualDescendants().OfType<FileListView>()
                .FirstOrDefault(v => ReferenceEquals(v.DataContext, galFileList));
            if (galView != null)
                await galView.GalleryPreviewReady;
            await Task.Delay(600);
            await CaptureAsync("05-default-gallery-entry");
        }
        catch (Exception ex) { error = ex.ToString(); }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(output, "report.json"),
                JsonSerializer.Serialize(new { success = error == null, shots, error }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"MillerColumns smoke: {output}; success={error == null}");
            if (error != null) Console.Error.WriteLine(error);
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
                lifetime.Shutdown(error == null ? 0 : 1);
        }

        async Task CaptureAsync(string name)
        {
            owner.UpdateLayout();
            await Task.Delay(250);
            var target = Path.Combine(output, name + ".png");
            var size = owner.Bounds.Size;
            var pixelSize = new PixelSize(Math.Max(1, (int)Math.Round(size.Width)), Math.Max(1, (int)Math.Round(size.Height)));
            using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
            bitmap.Render(owner);
            bitmap.Save(target);
            shots.Add(target);
        }
    }

    private static void CreateFixtures(string root)
    {
        var fk = Path.Combine(root, "FKFinder");
        var docs = Path.Combine(root, "DesignDocs");
        var views = Path.Combine(fk, "Views");
        var models = Path.Combine(fk, "Models");
        Directory.CreateDirectory(views);
        Directory.CreateDirectory(models);
        Directory.CreateDirectory(docs);

        File.WriteAllText(Path.Combine(root, "README.md"), "# Workspace Root");
        File.WriteAllText(Path.Combine(root, "notes.txt"), "Project notes");
        File.WriteAllText(Path.Combine(root, "package.json"), "{ \"name\": \"fkfinder\" }");
        File.WriteAllText(Path.Combine(docs, "spec.md"), "# Design Spec");

        File.WriteAllText(Path.Combine(fk, "XCODE_编译说明.md"),
            "# 使用 Xcode 编译\n\n1. 保持整个 Mac-Explorer 文件夹完整。\n2. 双击 `MacExplorer.xcodeproj`。\n3. 选择 `MacExplorer > My Mac` 并按 **Command-B**。\n4. 看到 Build Succeeded 后即可运行。\n");
        File.WriteAllText(Path.Combine(fk, "LICENSE"), "MIT License\n\nCopyright (c) 2026 FKFinder");
        File.WriteAllText(Path.Combine(fk, "MacExplorer.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        File.WriteAllText(Path.Combine(views, "MainWindow.axaml"), "<Window />");
        File.WriteAllText(Path.Combine(models, "MillerColumnState.cs"), "public sealed class MillerColumnState {}");
        WriteSampleJpg(Path.Combine(fk, "cover-preview.jpg"), 800, 520);
    }

    private static void WriteSampleJpg(string path, int w, int h)
    {
        using var bmp = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bmp);
        using var grad = SKShader.CreateLinearGradient(
            new SKPoint(0, 0), new SKPoint(w, h),
            [new SKColor(0x3B, 0x82, 0xF6), new SKColor(0x8B, 0x5C, 0xF6), new SKColor(0xEC, 0x48, 0x99)],
            SKShaderTileMode.Clamp);
        using var paint = new SKPaint { Shader = grad, IsAntialias = true };
        canvas.DrawRect(0, 0, w, h, paint);
        using var circle = new SKPaint { Color = new SKColor(255, 255, 255, 80), IsAntialias = true };
        canvas.DrawCircle(w * 0.72f, h * 0.32f, h * 0.24f, circle);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, 92);
        File.WriteAllBytes(path, data.ToArray());
    }

    private static async Task WaitAsync(Func<bool> condition, int timeoutMs = 8000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("Timed out waiting for MillerColumns smoke condition.");
    }
}
#endif
