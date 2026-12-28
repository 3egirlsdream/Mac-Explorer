using MacExplorer.Controls;
using System;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Automation;
using MacExplorer.ViewModels;

namespace MacExplorer.Views;

public partial class AiView : UserControl, IWorkspaceTabChangeAware
{
    private FileListViewModel? _subscribedViewModel;
    private bool _hasSearched;
    private Services.ILocalizationService? _language;

    public AiView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) =>
        {
            _language = Services.Impl.LocalizationService.Current;
            if (_language != null) _language.LanguageChanged += RefreshLanguage;
            AttachViewModel(ViewModel);
            RefreshLanguage();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (_language != null) _language.LanguageChanged -= RefreshLanguage;
            _language = null;
            DetachViewModel();
        };
    }

    private FileListViewModel? ViewModel => DataContext as FileListViewModel;

    public void FocusSearchBox()
    {
        AiSearchBox.Focus();
        AiSearchBox.SelectAll();
    }

    private async void OnRefreshClick(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (ViewModel != null)
            await ViewModel.RefreshCommand.ExecuteAsync(null);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        AttachViewModel(ViewModel);
        var activeQuery = _subscribedViewModel?.CurrentTextSearchQuery ?? string.Empty;
        _hasSearched = !string.IsNullOrWhiteSpace(activeQuery);
        if (!string.Equals(AiSearchBox.Text, activeQuery, StringComparison.Ordinal))
            AiSearchBox.Text = activeQuery;
        UpdateTextTokens();
        UpdateState();
    }

    private void AttachViewModel(FileListViewModel? next)
    {
        if (ReferenceEquals(_subscribedViewModel, next))
            return;
        DetachViewModel();
        _subscribedViewModel = next;
        if (_subscribedViewModel != null)
        {
            _subscribedViewModel.TextTokens.CollectionChanged += OnTextTokensChanged;
            _subscribedViewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void DetachViewModel()
    {
        if (_subscribedViewModel == null)
            return;
        _subscribedViewModel.TextTokens.CollectionChanged -= OnTextTokensChanged;
        _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _subscribedViewModel = null;
    }

    void IWorkspaceTabChangeAware.OnTabChanging(ExplorerTabViewModel? oldTab, ExplorerTabViewModel? newTab)
    {
        if (ReferenceEquals(oldTab, newTab)) return;
        var activeQuery = newTab?.FileList.CurrentTextSearchQuery ?? string.Empty;
        AiSearchBox.Text = activeQuery;
        _hasSearched = !string.IsNullOrWhiteSpace(activeQuery);
    }

    private void RefreshLanguage()
    {
        UpdateTextTokens();
        UpdateState();
    }

    private void OnTextTokensChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        UpdateTextTokens();
        UpdateState();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileListViewModel.Entries))
            UpdateState();
    }

    private void UpdateTextTokens()
    {
        TextTokensPanel.Children.Clear();
        if (ViewModel == null) return;

        foreach (var token in ViewModel.TextTokens)
        {
            var label = new TextBlock { Text = token.TagValue, Classes = { "tag-label" } };
            var count = new Border
            {
                Classes = { "tag-count" },
                Child = new TextBlock { Text = token.FileCount.ToString(), Classes = { "tag-count-text" } }
            };
            Grid.SetColumn(count, 1);
            var content = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 8,
                Children = { label, count }
            };
            var button = new AppButton
            {
                Content = content,
                Classes = { "ghost", "compact", "tag-chip" },
                Margin = new global::Avalonia.Thickness(0, 0, 6, 6),
                Tag = token.TagValue
            };
            var description = Services.Impl.LocalizationText.Get("{0}，{1} 个文件", token.TagValue, token.FileCount);
            AutomationProperties.SetName(button, description);
            ToolTip.SetTip(button, description);
            button.Click += async (_, _) =>
            {
                if (ViewModel == null || button.Tag is not string query) return;
                AiSearchBox.Text = query;
                await SearchAsync(query);
            };
            TextTokensPanel.Children.Add(button);
        }
    }

    private void UpdateState()
    {
        var hasResults = _hasSearched && ViewModel?.Entries.Count > 0;
        ResultsView.IsVisible = hasResults;
        TokenView.IsVisible = !hasResults;
        ClearSearchButton.IsVisible = _hasSearched || !string.IsNullOrEmpty(AiSearchBox.Text);

        if (_hasSearched && ViewModel?.Entries.Count == 0)
        {
            EmptyState.IsVisible = true;
            EmptyTitle.Text = MacExplorer.Services.Impl.LocalizationText.Get("未找到匹配结果");
            EmptyHint.Text = MacExplorer.Services.Impl.LocalizationText.Get("试试其他关键词");
        }
        else
        {
            EmptyState.IsVisible = ViewModel?.TextTokens.Count == 0;
            EmptyTitle.Text = MacExplorer.Services.Impl.LocalizationText.Get("还没有可搜索的识别内容");
            EmptyHint.Text = ViewModel?.IsAiAnalysisEnabled == true
                ? MacExplorer.Services.Impl.LocalizationText.Get("浏览包含图片与 PDF 的文件夹，完成识别后可在这里搜索文字")
                : MacExplorer.Services.Impl.LocalizationText.Get("AI 智能分析已关闭，可在设置中开启后浏览包含图片与 PDF 的文件夹");
        }
    }

    private async void OnAiSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !string.IsNullOrWhiteSpace(AiSearchBox.Text))
            await SearchAsync(AiSearchBox.Text.Trim());
        else if (e.Key == Key.Escape)
            await ClearSearchAsync();
    }

    private async Task SearchAsync(string query)
    {
        var target = ViewModel;
        if (target == null) return;
        await target.SearchAiTagsCommand.ExecuteAsync(query);
        if (!ReferenceEquals(ViewModel, target)) return;
        _hasSearched = !string.IsNullOrWhiteSpace(target.CurrentTextSearchQuery);
        UpdateState();
    }

    private async void ClearSearch(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e)
        => await ClearSearchAsync();

    private async Task ClearSearchAsync()
    {
        var target = ViewModel;
        if (target == null) return;
        AiSearchBox.Text = "";
        _hasSearched = false;
        target.ClearTextSearchQuery();
        await target.RefreshCommand.ExecuteAsync(null);
        if (!ReferenceEquals(ViewModel, target)) return;
        UpdateState();
    }
}
