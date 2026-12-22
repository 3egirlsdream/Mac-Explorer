using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MacExplorer.Controls;
using MacExplorer.Indexing;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "FileList")]
public sealed class FileListViewModelFolderCoverViewModelTests : FileListViewModelTestBase
{
    [AvaloniaFact(Explicit = true)]
    public async Task ExplicitRefreshInvalidatesCoversEvenWhenDirectoryRowsAreUnchanged()
    {
        var root = Directory.CreateTempSubdirectory("FolderCoverRefresh_").FullName;
        try
        {
            using var model = CreateViewModel(new FakeFileService(root));
            var refreshes = 0;
            model.FolderCoversRefreshRequested += () => refreshes++;
            await model.RefreshAsync();
            Assert.Equal(1, refreshes);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact(Explicit = true)]
    public void FolderCoverSettingIsOffByDefaultAndUpdatesOpenViewsImmediately()
    {
        var root = Directory.CreateTempSubdirectory("FolderCoverSetting_").FullName;
        try
        {
            var databasePath = Path.Combine(root, "index.db");
            var factory = new DatabaseConnectionFactory(databasePath);
            SqliteSchema.EnsureInitialized(factory);
            using (var settings = new SettingsService(factory))
            {
                var files = new FakeFileService(root);
                using var first = CreateViewModel(files, settingsService: settings,
                    sortFilter: new SortFilterViewModel { ViewMode = ViewMode.Grid });
                using var second = CreateViewModel(files, settingsService: settings,
                    sortFilter: new SortFilterViewModel { ViewMode = ViewMode.Grid });
                var firstView = new FileListView { DataContext = first };
                var secondView = new FileListView { DataContext = second };
                var window = new Window
                {
                    Width = 900, Height = 600,
                    Content = new StackPanel { Children = { firstView, secondView } }
                };
                try
                {
                    window.Show();
                    Dispatcher.UIThread.RunJobs();
                    var firstList = firstView.FindControl<FastFileList>("FastList")!;
                    var secondList = secondView.FindControl<FastFileList>("FastList")!;
                    Assert.False(first.ShowFolderPhotoCovers);
                    Assert.True(firstList.FolderCoversEnabled);
                    Assert.Equal(FolderPhotoCoverStyles.DefaultForPlatform, first.PhotoCoverStyle);
                    Assert.Equal(FolderPhotoCoverStyles.DefaultForPlatform, firstList.FolderIconStyle);
                    Assert.Null(settings.Get<string?>(FolderPhotoCoverStyles.SettingKey, null));
                    var changed = new List<string?>();
                    first.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
                    settings.Set(FolderPhotoCoverStyles.SettingKey, "frosted");
                    Dispatcher.UIThread.RunJobs();
                    Assert.Contains(nameof(first.PhotoCoverStyle), changed);
                    Assert.Equal(Models.FolderPhotoCoverStyle.Frosted, first.PhotoCoverStyle);
                    Assert.Equal(first.PhotoCoverStyle, second.PhotoCoverStyle);
                    Assert.Equal(Models.FolderPhotoCoverStyle.Frosted, firstList.FolderIconStyle);
                    Assert.Equal(firstList.FolderIconStyle, secondList.FolderIconStyle);
                    Assert.False(first.ShowFolderPhotoCovers);
                    Assert.False(firstList.FolderCoversEnabled);

                    settings.Set(FolderPhotoCoverStyles.SettingKey, "skeuomorphic");
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(Models.FolderPhotoCoverStyle.Skeuomorphic, first.PhotoCoverStyle);
                    Assert.Equal(first.PhotoCoverStyle, second.PhotoCoverStyle);
                    Assert.Equal(first.PhotoCoverStyle, firstList.FolderIconStyle);
                    Assert.Equal(firstList.FolderIconStyle, secondList.FolderIconStyle);
                    Assert.False(first.ShowFolderPhotoCovers);

                    settings.Set(FileListViewModel.FolderPhotoCoverSettingKey, true);
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(firstList.FolderCoversEnabled);
                    Assert.True(secondList.FolderCoversEnabled);

                    first.SetViewMode(ViewMode.List);
                    Assert.False(firstList.FolderCoversEnabled);
                    settings.Set(FileListViewModel.FolderPhotoCoverSettingKey, false);
                    Dispatcher.UIThread.RunJobs();
                    Assert.False(secondList.FolderCoversEnabled);
                    Assert.Equal(Models.FolderPhotoCoverStyle.Skeuomorphic, secondList.FolderIconStyle);
                }
                finally { window.Close(); }
                settings.Set(FileListViewModel.FolderPhotoCoverSettingKey, true);
            }
            using var reopened = new SettingsService(new DatabaseConnectionFactory(databasePath));
            Assert.True(reopened.Get(FileListViewModel.FolderPhotoCoverSettingKey, false));
            Assert.Equal(Models.FolderPhotoCoverStyle.Skeuomorphic, FolderPhotoCoverStyles.Read(reopened));
            reopened.Set(FolderPhotoCoverStyles.SettingKey, "unknown-future-style");
            Assert.Equal(Models.FolderPhotoCoverStyle.Default, FolderPhotoCoverStyles.Read(reopened));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

}
