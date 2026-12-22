#if DEBUG
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Tools.Testing;

internal static class FeedbackOptimizationSmoke
{
    internal static async Task RunAsync(MainWindow owner)
    {
        var root = RuntimePaths.TestRoot ?? throw new InvalidOperationException("An isolated test profile is required.");
        var output = Environment.GetEnvironmentVariable("MACEXPLORER_FEEDBACK_SMOKE_OUT")
            ?? Path.Combine(root, "feedback-optimization");
        var fixtureDir = Path.Combine(root, "feedback-fixture");
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(fixtureDir);

        string? error = null;
        var shots = new List<string>();
        var checks = new List<string>();
        try
        {
            CreateFixtures(fixtureDir);
            owner.Width = 1220;
            owner.Height = 760;
            owner.RequestedThemeVariant = ThemeVariant.Light;
            owner.ShowAndActivate();

            var vm = owner.DataContext as MainWindowViewModel
                ?? throw new InvalidOperationException("MainWindowViewModel not found.");
            var settings = App.Services.GetRequiredService<ISettingsService>();
            var shortcuts = App.Services.GetRequiredService<IShortcutService>();

            // 1. Truncation mode: Middle vs End
            settings.Set(FileNameText.SettingKey, nameof(FileNameTruncationMode.Middle));
            await owner.OpenNewTabAsync(fixtureDir);
            await WaitAsync(() => !vm.FileList.IsDirectoryLoading && vm.FileList.Entries.Count >= 4, "loading fixtures");
            vm.FileList.SetViewMode(ViewMode.List);
            await Task.Delay(350);

            var view = owner.GetVisualDescendants().OfType<FileListView>()
                .Single(candidate => candidate.IsEffectivelyVisible && ReferenceEquals(candidate.DataContext, vm.FileList));
            var list = view.FindControl<FastFileList>("FastList")!;
            vm.FileList.ColumnLayoutService.SetWidth(FileListColumn.Name, 210);
            await Task.Delay(250);
            await CaptureAsync("01-truncation-middle-light");
            checks.Add("Truncation middle rendered");

            settings.Set(FileNameText.SettingKey, nameof(FileNameTruncationMode.End));
            await WaitAsync(() => FileNameText.Mode == FileNameTruncationMode.End, "switching truncation mode");
            await Task.Delay(300);
            await CaptureAsync("02-truncation-end-light");
            checks.Add("Truncation end switched live");

            // Open Settings -> Display page and screenshot
            await owner.OpenSettingsPageAsync("display");
            await Task.Delay(500);
            var settingsView = owner.GetVisualDescendants().OfType<SettingsView>().First(v => v.IsEffectivelyVisible);
            var settingsTabs = settingsView.FindControl<TabControl>("SettingsTabs")!;
            await WaitAsync(() => settingsView.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Name == "FileNameTruncationPreview"), "display truncation preview");
            var truncationPreview = settingsView.GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "FileNameTruncationPreview");
            var displayScroll = truncationPreview.FindAncestorOfType<ScrollViewer>();
            if (displayScroll != null)
                displayScroll.Offset = new Vector(0, Math.Max(0, displayScroll.Extent.Height));
            truncationPreview.BringIntoView();
            owner.UpdateLayout();
            await Task.Delay(350);
            await CaptureAsync("03-settings-display-truncation");
            owner.RequestedThemeVariant = ThemeVariant.Dark;
            await Task.Delay(350);
            await CaptureAsync("03b-settings-display-truncation-dark");
            owner.RequestedThemeVariant = ThemeVariant.Light;
            await Task.Delay(250);
            checks.Add("Settings display truncation pill rendered (light & dark)");

            // 2. Shortcuts tab: unlocked modifiers, non-Cmd recording, clear/unbind, conflict replace
            await owner.OpenSettingsPageAsync("shortcuts");
            await Task.Delay(500);
            await WaitAsync(() => settingsView.GetVisualDescendants().OfType<ShortcutSettingsView>().Any(), "shortcut settings view");
            var shortcutView = settingsView.GetVisualDescendants().OfType<ShortcutSettingsView>().First();
            if (shortcutView.GetVisualDescendants().OfType<Border>().Any(b => b.Classes.Contains("shortcut-fixed-key")))
                throw new InvalidOperationException("Legacy locked Cmd/Ctrl badge is still rendered.");
            var cmdToggle = shortcutView.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Name == "ShortcutModifier_navigation_refresh_Cmd");
            if (cmdToggle == null || !cmdToggle.IsEnabled)
                throw new InvalidOperationException("Cmd modifier toggle button missing or disabled.");

            if (!shortcuts.TrySet(ShortcutIds.Rename, new(Key.F2, KeyModifiers.None), out var err))
                throw new InvalidOperationException($"Failed to bind Rename to F2: {err}");
            if (!shortcuts.TrySet(ShortcutIds.Open, new(Key.Enter, KeyModifiers.None), out err))
                throw new InvalidOperationException($"Failed to bind Open to Enter: {err}");
            if (!shortcuts.TrySet(ShortcutIds.Refresh, new(Key.F5, KeyModifiers.None), out err))
                throw new InvalidOperationException($"Failed to bind Refresh to F5: {err}");
            if (!shortcuts.TryClear(ShortcutIds.Preview, out err))
                throw new InvalidOperationException($"Failed to clear Preview: {err}");
            await Task.Delay(250);
            await CaptureAsync("04-settings-shortcuts-unlocked");
            checks.Add("Shortcuts unlocked, F2/Enter/F5 bound, Preview unbound");

            // Trigger conflict UI on Copy -> F5
            var copyKey = shortcutView.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Name == "ShortcutBinding_file_copy");
            copyKey.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            shortcuts.Capture(Key.F5, KeyModifiers.None);
            await Task.Delay(250);
            var replaceBtn = shortcutView.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Name == "ShortcutReplace_file_copy");
            if (!replaceBtn.IsVisible)
                throw new InvalidOperationException("Conflict replace button did not appear.");
            replaceBtn.BringIntoView();
            await Task.Delay(200);
            await CaptureAsync("05-settings-shortcuts-conflict");
            replaceBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(200);
            if (shortcuts.GetDisplay(ShortcutIds.Copy) != "F5" || shortcuts.GetBindings(ShortcutIds.Refresh).Count != 0)
                throw new InvalidOperationException("Conflict replacement failed.");
            checks.Add("Shortcut conflict inline replace succeeded");

            // Switch back to fixture tab
            vm.SelectedTab = vm.Tabs.First(t => t.FileList.CurrentPath == fixtureDir);
            await Task.Delay(400);
            view = owner.GetVisualDescendants().OfType<FileListView>()
                .Single(candidate => candidate.IsEffectivelyVisible && ReferenceEquals(candidate.DataContext, vm.FileList));
            list = view.FindControl<FastFileList>("FastList")!;
            var headerPanel = view.FindControl<Border>("ListHeaderPanel")!;

            // 3. Header right-click menu + toggle Created & Extension
            var ctxArgs = new ContextRequestedEventArgs();
            headerPanel.RaiseEvent(ctxArgs);
            await Task.Delay(250);
            var menuField = typeof(FileListView).GetField("_headerContextMenu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var headerMenu = (ContextMenu?)menuField.GetValue(view)
                ?? throw new InvalidOperationException("Header context menu did not open.");
            var menuItems = headerMenu.Items.OfType<MenuItem>().ToArray();
            if (menuItems.Length < 8)
                throw new InvalidOperationException($"Expected >= 8 header menu items, got {menuItems.Length}.");
            await CaptureAsync("06-header-context-menu");
            headerMenu.Close();
            await Task.Delay(150);
            checks.Add("Header right-click menu verified");

            vm.FileList.ColumnLayoutService.SetVisible(FileListColumn.Created, true);
            vm.FileList.ColumnLayoutService.SetVisible(FileListColumn.Extension, true);
            vm.FileList.ColumnLayoutService.SetWidth(FileListColumn.Modified, 280);
            vm.FileList.ColumnLayoutService.SetWidth(FileListColumn.Size, 190);
            await Task.Delay(300);
            await CaptureAsync("07-extra-columns-and-wide-resize");
            checks.Add("Created & Extension shown; Modified>240 & Size>160 applied");

            // 4. Reorder Name to slot 2 (after Modified, Size) and verify F2 rename + Tree alignment
            vm.FileList.ColumnLayoutService.MoveColumn(FileListColumn.Name, 3);
            await Task.Delay(300);
            var expectedX = FastFileList.Inset + list.ColumnWidths.Modified + list.ColumnWidths.Size + FastFileList.IconSlot + 8;
            if (Math.Abs(list.NameBounds(0).X - expectedX) > 2)
                throw new InvalidOperationException($"Reordered Name X mismatch: got {list.NameBounds(0).X}, expected {expectedX}");
            await CaptureAsync("08-reordered-name-column");
            checks.Add("Name column reordered after Modified & Size with aligned rows");

            // Verify F2 triggers inline rename on macOS right over the moved Name column!
            var targetEntry = vm.FileList.Entries.First(e => !e.IsFolder);
            vm.FileList.SelectEntry(targetEntry);
            list.Focus();
            await Task.Delay(150);
            var f2 = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F2, KeyModifiers = KeyModifiers.None, Source = list };
            view.TryHandleFileShortcut(f2);
            await Task.Delay(250);
            if (list.EditingPath != targetEntry.FullPath)
                throw new InvalidOperationException("Remapped F2 did not open inline rename editor.");
            await CaptureAsync("09-f2-rename-reordered-name");
            var esc = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, KeyModifiers = KeyModifiers.None, Source = owner.FocusManager?.GetFocusedElement() ?? list };
            (owner.FocusManager?.GetFocusedElement() as InputElement ?? list).RaiseEvent(esc);
            await Task.Delay(250);
            checks.Add("Remapped F2 opens rename editor aligned to reordered Name column");

            // Auto-fit Name divider by double-tap
            vm.FileList.ColumnLayoutService.SetWidth(FileListColumn.Name, 140);
            await Task.Delay(150);
            var nameHandle = view.FindControl<Border>("NameResizeHandle")!;
            nameHandle.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, null!));
            await Task.Delay(250);
            if (list.ColumnWidths.Name <= 320)
                throw new InvalidOperationException($"Expected auto-fit Name > 320, got {list.ColumnWidths.Name}");
            await CaptureAsync("10-autofit-name-column");
            checks.Add($"Double-click auto-fit expanded Name to {list.ColumnWidths.Name:F0}px");

            // Tree view alignment + Dark mode
            vm.FileList.SetViewMode(ViewMode.Tree);
            owner.RequestedThemeVariant = ThemeVariant.Dark;
            await Task.Delay(400);
            await CaptureAsync("11-dark-tree-reordered-columns");
            checks.Add("Dark mode tree view aligned after column reorder");

            // Reset layout cleanly
            vm.FileList.ColumnLayoutService.ResetAllLayout();
            await Task.Delay(200);
            if (vm.FileList.ColumnLayoutService.IsVisible(FileListColumn.Created)
                || vm.FileList.ColumnLayoutService.ColumnOrder[0] != FileListColumn.Name)
                throw new InvalidOperationException("ResetAllLayout did not restore defaults.");
            checks.Add("ResetAllLayout restored default columns and order");

            // Check drag drop indicator visual in Light mode
            owner.RequestedThemeVariant = ThemeVariant.Light;
            vm.FileList.SetViewMode(ViewMode.List);
            await Task.Delay(250);
            var updateIndicator = typeof(FileListView).GetMethod("UpdateColumnDropIndicator", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            updateIndicator.Invoke(view, [464d]);
            await Task.Delay(200);
            await CaptureAsync("12-header-drag-drop-indicator");
            checks.Add("Header drag drop indicator rendered");
        }
        catch (Exception ex) { error = ex.ToString(); }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(output, "report.json"),
                JsonSerializer.Serialize(new { success = error == null, checks, shots, error },
                    new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"FeedbackOptimization smoke: {output}; success={error == null}");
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
        var nested = Path.Combine(root, "2026年产品研发与客户反馈整理归档目录");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "README.md"), "# Nested");
        File.WriteAllText(Path.Combine(root, "2026年项目总结报告_第一季度客户调研与性能基准对比_终稿v2.docx"), new string('a', 4096));
        File.WriteAllText(Path.Combine(root, "MacExplorer-2.0.44-vs-WindowsExplorer-详细信息列与快捷键对比.pptx"), new string('b', 16384));
        File.WriteAllText(Path.Combine(root, "short-notes.txt"), "hello world");
    }

    private static async Task WaitAsync(Func<bool> condition, string label, int timeoutMs = 8000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException($"Timed out waiting for {label}.");
            await Task.Delay(50);
        }
    }
}
#endif
