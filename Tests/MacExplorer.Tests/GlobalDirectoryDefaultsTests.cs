using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using MacExplorer.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "Settings")]
[Trait("Area", "FileList")]
public sealed class GlobalDirectoryDefaultsTests : FileListViewModelTestBase
{
    [AvaloniaFact(Explicit = true)]
    public async Task GlobalDefaultsFallbackAndOverrideRespectLocalPreferencesAndSyncTabs()
    {
        using var root = new TestDirectory();
        var dirA = Directory.CreateDirectory(Path.Combine(root.Path, "DirA")).FullName;
        var dirB = Directory.CreateDirectory(Path.Combine(root.Path, "DirB")).FullName;

        var files = new FakeFileService(root.Path);
        files.Seed(new() { FullPath = Path.Combine(dirA, "b.txt"), Name = "b.txt", Extension = ".txt", Size = 200 });
        files.Seed(new() { FullPath = Path.Combine(dirA, "a.txt"), Name = "a.txt", Extension = ".txt", Size = 100 });
        files.Seed(new() { FullPath = Path.Combine(dirB, "d.txt"), Name = "d.txt", Extension = ".txt", Size = 400 });
        files.Seed(new() { FullPath = Path.Combine(dirB, "c.txt"), Name = "c.txt", Extension = ".txt", Size = 50 });

        var settings = new InMemorySettingsService();
        var directories = new DirectoryPreferencesStub();

        DirectoryDefaultsSettings.SetViewMode(settings, ViewMode.Grid);
        DirectoryDefaultsSettings.SetGridLayoutStyle(settings, GridLayoutStyle.CompactGrid);
        DirectoryDefaultsSettings.SetGridDensity(settings, GridDensity.Comfortable);
        DirectoryDefaultsSettings.SetSortField(settings, SortField.Size);
        DirectoryDefaultsSettings.SetSortAscending(settings, false);
        DirectoryDefaultsSettings.SetSortPriority(settings, SortPriority.Folders);
        DirectoryDefaultsSettings.SetGroupField(settings, GroupField.Type);

        using var vmA = CreateViewModel(files, sortFilter: new SortFilterViewModel(settings), settingsService: settings);
        using var vmB = CreateViewModel(files, sortFilter: new SortFilterViewModel(settings), settingsService: settings);
        vmA.UseDirectoryPreferences(directories);
        vmB.UseDirectoryPreferences(directories);

        // 1. Override OFF: unconfigured folders fall back to global defaults.
        await vmA.NavigateToAsync(dirA);
        await vmB.NavigateToAsync(dirB);
        Assert.Equal(ViewMode.Grid, vmA.ViewMode);
        Assert.Equal(GridLayoutStyle.CompactGrid, vmA.GridLayoutStyle);
        Assert.Equal(GridDensity.Comfortable, vmA.GridDensity);
        Assert.Equal(SortField.Size, vmA.SortField);
        Assert.False(vmA.SortAscending);
        Assert.Equal(SortPriority.Folders, vmA.SortPriority);
        Assert.Equal(GroupField.Type, vmA.GroupField);
        Assert.Equal(ViewMode.Grid, vmB.ViewMode);

        // 2. Customize DirA locally -> DirA becomes local > global; DirB stays unconfigured.
        vmA.SetViewMode(ViewMode.List);
        vmA.SetSort(SortField.Name, true);
        vmA.GroupField = GroupField.None;
        Assert.True(directories.Stored.ContainsKey(DirectoryPreferencesPath.Normalize(dirA)));
        Assert.False(directories.Stored.ContainsKey(DirectoryPreferencesPath.Normalize(dirB)));
        Assert.Equal(ViewMode.Grid, DirectoryDefaultsSettings.Read(settings).ViewMode);

        // Changing global defaults while Override OFF updates unconfigured DirB, leaves customized DirA untouched.
        DirectoryDefaultsSettings.SetViewMode(settings, ViewMode.Column);
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(20);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(ViewMode.List, vmA.ViewMode);
        Assert.Equal(ViewMode.Column, vmB.ViewMode);

        // 3. Turn Override ON -> global > local; DirA switches to global defaults without erasing its local DB record.
        DirectoryDefaultsSettings.SetOverrideLocal(settings, true);
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(20);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(ViewMode.Column, vmA.ViewMode);
        Assert.Equal(SortField.Size, vmA.SortField);
        Assert.Equal(GroupField.Type, vmA.GroupField);
        Assert.Equal(ViewMode.List, directories.Stored[DirectoryPreferencesPath.Normalize(dirA)].ViewMode);

        // 4. While Override ON, changing view/sort/group in vmA updates global defaults AND syncs vmB without touching DirA local record.
        var saveCountBefore = directories.Saves.Count;
        vmA.SetViewMode(ViewMode.Tree);
        vmA.SetSort(SortField.Modified, true);
        vmA.GroupField = GroupField.Size;
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(20);
        Dispatcher.UIThread.RunJobs();

        var updatedGlobal = DirectoryDefaultsSettings.Read(settings);
        Assert.Equal(ViewMode.Tree, updatedGlobal.ViewMode);
        Assert.Equal(SortField.Modified, updatedGlobal.SortField);
        Assert.True(updatedGlobal.SortAscending);
        Assert.Equal(GroupField.Size, updatedGlobal.GroupField);
        Assert.Equal(ViewMode.Tree, vmB.ViewMode);
        Assert.Equal(SortField.Modified, vmB.SortField);
        Assert.Equal(GroupField.Size, vmB.GroupField);
        Assert.Equal(saveCountBefore, directories.Saves.Count);
        Assert.Equal(ViewMode.List, directories.Stored[DirectoryPreferencesPath.Normalize(dirA)].ViewMode);

        // 5. Turn Override OFF -> DirA restores its preserved local config, DirB stays on updated global defaults.
        DirectoryDefaultsSettings.SetOverrideLocal(settings, false);
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(20);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(ViewMode.List, vmA.ViewMode);
        Assert.Equal(SortField.Name, vmA.SortField);
        Assert.Equal(GroupField.None, vmA.GroupField);
        Assert.Equal(ViewMode.Tree, vmB.ViewMode);
        Assert.Equal(SortField.Modified, vmB.SortField);
    }

    [AvaloniaFact(Explicit = true)]
    public void SettingsDisplayPageBottomRendersGlobalDefaultsAndRemovesToolbarResetButton()
    {
        var settings = new InMemorySettingsService();
        var root = Directory.CreateTempSubdirectory("fk-settings-defaults-");
        var previousServices = App.Services;
        using var provider = new ServiceCollection()
            .AddSingleton(new PhotoLocationConsent(settings, Path.Combine(root.FullName, "consent")))
            .BuildServiceProvider();
        App.Services = provider;

        using var theme = new FastListTestTheme();
        using var language = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var dialog = new SettingsDialog(
            new AppUpdateTests.DefaultAppServiceStub(),
            settings,
            new AppUpdateTests.ThemeServiceStub(),
            new AppUpdateTests.TypographyServiceStub(),
            new AppUpdateTests.OpenWithAppServiceStub(),
            new NoOpUpdateService(),
            localizationService: language)
        {
            Width = 920,
            Height = 760
        };

        try
        {
            dialog.Show();
            var settingsView = dialog.GetLogicalDescendants().OfType<SettingsView>().Single();
            settingsView.SelectPage("display");
            Dispatcher.UIThread.RunJobs();
            dialog.UpdateLayout();

            var panel = dialog.FindControl<StackPanel>("DirectoryDefaultsPanel")!;
            var folderPicker = dialog.FindControl<ListBox>("FolderCoverStylePicker")!;
            var toggle = dialog.FindControl<ToggleSwitch>("GlobalDirectoryDefaultsOverrideToggle")!;
            var gridLayoutRow = dialog.FindControl<Border>("DefaultGridLayoutRow")!;
            var gridDensityRow = dialog.FindControl<Border>("DefaultGridDensityRow")!;

            // Positioned at the bottom of the Display page, below FolderCoverStylePicker.
            var panelTop = panel.TranslatePoint(default, dialog)?.Y ?? 0;
            var pickerBottom = (folderPicker.TranslatePoint(default, dialog)?.Y ?? 0) + folderPicker.Bounds.Height;
            Assert.True(panelTop >= pickerBottom, $"Expected DirectoryDefaultsPanel ({panelTop}) below FolderCoverStylePicker ({pickerBottom})");

            Assert.False(toggle.IsChecked == true);
            Assert.False(gridLayoutRow.IsVisible);
            Assert.False(gridDensityRow.IsVisible);

            // Click Grid view pill -> reveals GridLayoutRow; Standard layout hides GridDensityRow.
            var gridBtn = panel.GetLogicalDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("dir-default-view") && (string?)b.Tag == "Grid");
            gridBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(ViewMode.Grid, DirectoryDefaultsSettings.Read(settings).ViewMode);
            Assert.Contains("active", gridBtn.Classes);
            Assert.True(gridLayoutRow.IsVisible);
            Assert.False(gridDensityRow.IsVisible);

            // Click CompactGrid -> reveals GridDensityRow.
            var compactBtn = panel.GetLogicalDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("dir-default-grid-layout") && (string?)b.Tag == "CompactGrid");
            compactBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(GridLayoutStyle.CompactGrid, DirectoryDefaultsSettings.Read(settings).GridLayoutStyle);
            Assert.True(gridDensityRow.IsVisible);

            // External setting update refreshes pill active states live.
            DirectoryDefaultsSettings.SetOverrideLocal(settings, true);
            DirectoryDefaultsSettings.SetSortField(settings, SortField.Size);
            Dispatcher.UIThread.RunJobs();
            Assert.True(toggle.IsChecked == true);
            var sizeBtn = panel.GetLogicalDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("dir-default-sort") && (string?)b.Tag == "Size");
            Assert.Contains("active", sizeBtn.Classes);

            // FinderToolbar no longer contains ResetSortPreferencesButton.
            var toolbar = new FinderToolbar();
            Assert.Null(toolbar.FindControl<Button>("ResetSortPreferencesButton"));
        }
        finally
        {
            dialog.Close();
            App.Services = previousServices;
            root.Delete(true);
        }
    }

    private sealed class DirectoryPreferencesStub : IDirectoryPreferencesService
    {
        internal List<DirectoryPreferences> Saves { get; } = [];
        internal Dictionary<string, DirectoryPreferences> Stored { get; } = [];
        public Task<DirectoryPreferences?> ReadAsync(string path) => Task.FromResult(Stored.GetValueOrDefault(DirectoryPreferencesPath.Normalize(path)));
        public Task SaveAsync(string path, DirectoryPreferences preferences)
        { var key = DirectoryPreferencesPath.Normalize(path); Saves.Add(preferences); Stored[key] = preferences; return Task.CompletedTask; }
        public Task RemoveAsync(string path) { Stored.Remove(DirectoryPreferencesPath.Normalize(path)); return Task.CompletedTask; }
    }

    private sealed class TestDirectory : IDisposable
    {
        internal string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "global-dir-defaults-" + Guid.NewGuid().ToString("N"))).FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }

    private sealed class NoOpUpdateService : IAppUpdateService
    {
        public string CurrentVersion => "2.0.28";
        public Uri? UpdatePageUri => null;
        public Task<VersionInfo?> CheckVersionAsync(CancellationToken ct = default) => Task.FromResult<VersionInfo?>(null);
        public Task<VersionInfo?> GetVersionDetailsAsync(CancellationToken ct = default) => Task.FromResult<VersionInfo?>(null);
        public Task DownloadAndInstallAsync(VersionInfo versionInfo, IProgress<(double Progress, string Status)>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
    }
}
