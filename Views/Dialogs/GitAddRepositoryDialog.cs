using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using MacExplorer.Assets;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Views.Dialogs;

internal sealed partial class GitAddRepositoryDialog : DialogWindow
{
    private readonly IGitWorkspaceService? _workspace;
    private readonly IPinnedFolderService? _pinnedFolders;
    private readonly ObservableCollection<ScanRow> _rows = [];
    private readonly TextBox _path = new() { Classes = { "search-input" }, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock _status = AppTypography.BindFontSize(new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center }, AppTypography.Caption);
    private readonly ListBox _list = new() { Classes = { "git-scan-list" } };
    private readonly AppButton _add = new() { Classes = { "primary", "compact" }, IsEnabled = false };
    private readonly AppButton _rescan = new() { Classes = { "secondary", "compact" } };
    private readonly AppButton _choose = new() { Classes = { "secondary", "compact" } };
    private readonly AppButton _manualAdd = new() { Classes = { "secondary", "compact" } };
    private readonly AppButton _toggleAll = new() { Classes = { "ghost", "compact" }, IsVisible = false };
    private CancellationTokenSource? _scan;
    private bool _closed;
    private bool _opened;

    internal GitAddRepositoryDialog(IGitWorkspaceService? workspace, IPinnedFolderService? pinnedFolders = null)
    {
        _workspace = workspace;
        _pinnedFolders = pinnedFolders;
        Title = LocalizationText.Get("gitw.add-dialog-title");
        TitleBarContent = new TextBlock { Text = Title, Classes = { "dialog-window-title" } };
        Resources["TitleBarBackgroundBrush"] = Brushes.Transparent;
        Styles.Add(new DialogSettingsStyles());
        Width = 600; Height = 480; MinWidth = 460; MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _path.PlaceholderText = LocalizationText.Get("gitw.scan-folder-placeholder");
        _path.Text = DefaultRoot;
        _rescan.Content = LocalizationText.Get("gitw.rescan");
        _choose.Content = LocalizationText.Get("gitw.choose-folder");
        _manualAdd.Content = LocalizationText.Get("gitw.add-manual");
        _add.Content = LocalizationText.Get("gitw.add-selected");
        _status.Classes.Add("settings-description");
        _status.Bind(TextBlock.ForegroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("TextMutedBrush"));
        _status.Text = LocalizationText.Get("gitw.scan-idle");

        _list.ItemsSource = _rows;
        _list.SelectionMode = SelectionMode.Single;
        _list.ItemTemplate = new FuncDataTemplate<ScanRow>((row, _) =>
        {
            if (row == null) return new TextBlock();
            var check = new CheckBox { IsChecked = row.IsChecked, VerticalAlignment = VerticalAlignment.Center };
            check.Click += (_, _) => { row.IsChecked = check.IsChecked == true; UpdateAddState(); };
            void SyncCheck(object? _, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(ScanRow.IsChecked) && check.IsChecked != row.IsChecked)
                    check.IsChecked = row.IsChecked;
            }
            row.PropertyChanged += SyncCheck;
            check.DetachedFromVisualTree += (_, _) => row.PropertyChanged -= SyncCheck;

            var name = AppTypography.BindFontSize(new TextBlock
            {
                Text = row.Item.Name,
                FontWeight = FontWeight.Medium,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            }, AppTypography.Body);

            var detail = AppTypography.BindFontSize(new TextBlock
            {
                Text = row.Item.Root,
                TextTrimming = TextTrimming.CharacterEllipsis
            }, AppTypography.Caption);
            detail.Bind(TextBlock.ForegroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("TextMutedBrush"));

            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { name } };
            if (row.FromPinned)
            {
                var pinTag = new Border
                {
                    Padding = new Thickness(5, 1),
                    CornerRadius = new CornerRadius(4),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = AppTypography.BindFontSize(new TextBlock
                    {
                        Text = LocalizationText.Get("gitw.from-pinned"),
                        VerticalAlignment = VerticalAlignment.Center
                    }, AppTypography.Meta)
                };
                pinTag.Bind(Border.BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("InteractionSelectedBrush"));
                ((TextBlock)pinTag.Child).Bind(TextBlock.ForegroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("AccentBrush"));
                titleRow.Children.Add(pinTag);
            }

            var info = new StackPanel { Spacing = 2, Children = { titleRow, detail } };
            Grid.SetColumn(info, 1);

            var branchText = AppTypography.BindFontSize(new TextBlock
            {
                Text = row.Item.Branch ?? "—",
                FontFamily = Application.Current?.TryFindResource("FontFamilyMono", out var mono) == true && mono is FontFamily ff ? ff : FontFamily.Default,
                VerticalAlignment = VerticalAlignment.Center
            }, AppTypography.Caption);
            branchText.Bind(TextBlock.ForegroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("TextSecondaryBrush"));

            var branchChip = new Border
            {
                Padding = new Thickness(7, 2),
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    Children =
                    {
                        new PathIcon { Data = Geometry.Parse(Assets.Icons.GitBranch), Width = 11, Height = 11, VerticalAlignment = VerticalAlignment.Center },
                        branchText
                    }
                }
            };
            branchChip.Bind(Border.BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("WorkspaceContentBrush"));
            Grid.SetColumn(branchChip, 2);

            var content = new Grid
            {
                ColumnDefinitions = new("Auto,*,Auto"),
                ColumnSpacing = 10,
                Margin = new Thickness(8, 6),
                Background = Brushes.Transparent,
                Children = { check, info, branchChip }
            };
            content.PointerPressed += (_, e) =>
            {
                if (e.Source is CheckBox) return;
                row.IsChecked = !row.IsChecked;
                UpdateAddState();
            };
            return content;
        });

        _rescan.Click += async (_, _) => await ScanAsync();
        _choose.Click += async (_, _) => await ChooseFolderAsync();
        _manualAdd.Click += async (_, _) => await ManualPickRepositoryAsync();
        _toggleAll.Click += (_, _) => ToggleAllSelection();
        _add.Click += (_, _) => Close(SelectedRoots());
        _path.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            await ScanAsync();
        };

        var cancel = new AppButton { Content = LocalizationText.Get("gitw.cancel"), Classes = { "secondary", "compact" }, IsCancel = true };
        cancel.Click += (_, _) => Close(null);

        var header = new Grid { ColumnDefinitions = new("Auto,*,Auto,Auto"), ColumnSpacing = 8 };
        header.Children.Add(new TextBlock { Text = LocalizationText.Get("gitw.scan-folder"), Classes = { "settings-label" }, VerticalAlignment = VerticalAlignment.Center });
        var pathBox = new Border { Classes = { "git-search-box" }, Child = _path, Height = 30 };
        Grid.SetColumn(pathBox, 1);
        header.Children.Add(pathBox);
        Grid.SetColumn(_choose, 2); header.Children.Add(_choose);
        Grid.SetColumn(_rescan, 3); header.Children.Add(_rescan);

        var statusBar = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
        statusBar.Children.Add(_status);
        Grid.SetColumn(_toggleAll, 1);
        statusBar.Children.Add(_toggleAll);

        var footer = new Grid { ColumnDefinitions = new("Auto,*,Auto,Auto"), ColumnSpacing = 8 };
        footer.Children.Add(_manualAdd);
        Grid.SetColumn(cancel, 2); footer.Children.Add(cancel);
        Grid.SetColumn(_add, 3); footer.Children.Add(_add);

        var body = new Grid
        {
            RowDefinitions = new("Auto,Auto,*,Auto"),
            RowSpacing = 10,
            Children = { header, statusBar, _list, footer }
        };
        Grid.SetRow(statusBar, 1);
        Grid.SetRow(_list, 2);
        Grid.SetRow(footer, 3);

        Content = new Border
        {
            Padding = new Thickness(16),
            Child = body
        };

        Opened += async (_, _) =>
        {
            _opened = true;
            _path.Focus();
            await ScanAsync();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _scan?.Cancel();
            _scan?.Dispose();
        };
    }

    private static string DefaultRoot
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var candidate in new[]
                     {
                         Path.Combine(home, "Documents", "Projects"),
                         Path.Combine(home, "Projects"),
                         Path.Combine(home, "Developer"),
                         Path.Combine(home, "Documents"),
                         home
                     })
                if (Directory.Exists(candidate)) return candidate;
            return home;
        }
    }

    private async Task ChooseFolderAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = LocalizationText.Get("gitw.scan-folder"),
            AllowMultiple = false
        });
        if (folders.Count == 0) return;
        var selected = folders[0].Path.LocalPath;
        if (string.IsNullOrEmpty(selected)) return;
        DirectoryAccess.Current.RememberSelection(selected);
        _path.Text = selected;
        await ScanAsync();
    }

    private async Task ManualPickRepositoryAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = LocalizationText.Get("gitw.add-manual"),
            AllowMultiple = true
        });
        if (folders.Count == 0) return;
        var paths = folders.Select(f => f.Path.LocalPath).Where(p => !string.IsNullOrEmpty(p)).ToArray();
        foreach (var path in paths) DirectoryAccess.Current.RememberSelection(path);
        var valid = paths.Select(GitWorkspaceService.ResolveRepositoryRoot).Where(r => r != null).Distinct(StringComparer.Ordinal).ToArray()!;
        if (valid.Length == 0)
        {
            _status.Text = LocalizationText.Get("git.no-repository");
            return;
        }
        Close(valid!);
    }

    private async Task ScanAsync()
    {
        if (!_opened || _closed) return;
        var root = _path.Text?.Trim();
        _scan?.Cancel(); _scan?.Dispose();
        var request = new CancellationTokenSource(); _scan = request;
        _status.Text = LocalizationText.Get("gitw.scanning");
        _rescan.IsEnabled = false;
        try
        {
            var discovered = new List<ScanRow>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            if (_pinnedFolders != null && _workspace != null)
            {
                try
                {
                    var pins = await _pinnedFolders.GetAllAsync();
                    var pinnedRepos = await _workspace.DiscoverPinnedAsync(pins.Select(p => p.FolderPath), request.Token);
                    foreach (var item in pinnedRepos)
                        if (seen.Add(item.Root)) discovered.Add(new ScanRow(item, fromPinned: true));
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
            {
                var found = await (_workspace?.ScanAsync(root, 3, request.Token) ?? Task.FromResult<IReadOnlyList<GitRepositoryScanItem>>([]));
                foreach (var item in found)
                    if (seen.Add(item.Root)) discovered.Add(new ScanRow(item, fromPinned: false));
            }

            if (request.IsCancellationRequested || _closed) return;
            _rows.Clear();
            foreach (var row in discovered) _rows.Add(row);
            _status.Text = _rows.Count == 0
                ? (!string.IsNullOrEmpty(root) && !Directory.Exists(root)
                    ? LocalizationText.Get("gitw.scan-invalid")
                    : LocalizationText.Get("gitw.scan-empty"))
                : LocalizationText.Get("gitw.scan-found", _rows.Count);
            UpdateAddState();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closed) _status.Text = ex.Message;
        }
        finally
        {
            if (!_closed) _rescan.IsEnabled = true;
        }
    }

    private void ToggleAllSelection()
    {
        var allSelected = _rows.Count > 0 && _rows.All(row => row.IsChecked);
        foreach (var row in _rows) row.IsChecked = !allSelected;
        UpdateAddState();
    }

    private void UpdateAddState()
    {
        var selectedCount = _rows.Count(row => row.IsChecked);
        _add.IsEnabled = selectedCount > 0;
        _add.Content = selectedCount > 0
            ? LocalizationText.Get("gitw.add-selected-count", selectedCount)
            : LocalizationText.Get("gitw.add-selected");
        _toggleAll.IsVisible = _rows.Count > 1;
        _toggleAll.Content = LocalizationText.Get(_rows.All(row => row.IsChecked) ? "gitw.deselect-all" : "gitw.select-all");
    }

    private IReadOnlyList<string> SelectedRoots() => _rows.Where(row => row.IsChecked).Select(row => row.Item.Root).ToArray();

    private sealed partial class ScanRow : ObservableObject
    {
        internal ScanRow(GitRepositoryScanItem item, bool fromPinned)
        {
            Item = item;
            FromPinned = fromPinned;
            _isChecked = true;
        }

        public GitRepositoryScanItem Item { get; }
        public bool FromPinned { get; }
        [ObservableProperty] private bool _isChecked;
    }
}
