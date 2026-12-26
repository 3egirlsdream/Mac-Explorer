using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using MacExplorer.Controls;
using MacExplorer.Converters;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Search;

namespace MacExplorer.Views;

public partial class GlobalSearchOverlayView : UserControl
{
    private static readonly FileEntryToIconConverter PreviewIconConverter = new();
    private bool _hasActiveResults;

    internal event EventHandler<PointerPressedEventArgs>? BackdropPointerPressed;
    internal event EventHandler<SelectionChangedEventArgs>? ScopeSelectionChanged;
    internal event EventHandler<RoutedEventArgs>? AddFolderRequested;
    internal event EventHandler<TextChangedEventArgs>? SearchTextChanged;
    internal event EventHandler<KeyEventArgs>? SearchKeyDown;
    internal event EventHandler<SelectionChangedEventArgs>? ResultsSelectionChanged;
    internal event EventHandler<TappedEventArgs>? ResultDoubleTapped;
    internal event EventHandler<RoutedEventArgs>? LocateResultRequested;
    internal event EventHandler<RoutedEventArgs>? BackendBadgeClicked;
    internal event EventHandler<RoutedEventArgs>? OpenFullPreviewRequested;

    public GlobalSearchOverlayView()
    {
        InitializeComponent();
        ActualThemeVariantChanged += (_, _) =>
        {
            if (IsVisible && GlobalSearchOverlay.IsVisible)
                SearchHighlight.RefreshDescendants(this);
        };
        GlobalSearchResults.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty)
                SetHasActiveResults(GlobalSearchResults.IsVisible);
        };
        if (OperatingSystem.IsWindows())
        {
            var language = LocalizationService.Current;
            if (language is not null)
            {
                GlobalSearchThisDeviceItem.Bind(
                    ContentControl.ContentProperty,
                    LocExtension.ObserveCulture(language, new FuncValueConverter<CultureInfo, string>(_ => language["ui.662.windows"])));
            }
            else
            {
                GlobalSearchThisDeviceItem.Content = LocalizationCatalog.Get("ui.662.windows", CultureInfo.GetCultureInfo("zh-CN"));
            }
        }
    }

    internal Border Overlay => GlobalSearchOverlay;
    internal Border Panel => GlobalSearchPanel;
    internal Grid ContentGrid => GlobalSearchContentGrid;
    internal AppComboBox ScopeCombo => GlobalSearchScopeCombo;
    internal AppButton AddFolderButton => GlobalSearchAddFolderButton;
    internal TextBox SearchBox => GlobalSearchBox;
    internal TextBlock EmptyHint => GlobalSearchEmptyHint;
    internal ListBox Results => GlobalSearchResults;
    internal Border PreviewPanel => GlobalSearchPreviewPanel;
    internal Border PreviewHeader => GlobalSearchPreviewHeader;
    internal ContentControl PreviewHost => GlobalSearchPreviewHost;
    internal TextBlock ResultCount => GlobalSearchResultCount;
    internal AppButton BackendBadge => GlobalSearchBackendBadge;
    internal Border BackendDot => GlobalSearchBackendDot;
    internal TextBlock BackendLabel => GlobalSearchBackendLabel;
    internal AppButton OpenFullPreviewButton => GlobalSearchOpenFullPreviewButton;

    internal void SetHighlightQuery(string? query)
    {
        var (titleTerms, pathTerms) = SearchHighlightRanges.ExtractTerms(query);
        SearchHighlight.SetTerms(GlobalSearchResults, titleTerms);
        SearchHighlight.SetPathTerms(GlobalSearchResults, pathTerms);
        SearchHighlight.SetTerms(GlobalSearchPreviewTitle, titleTerms);
    }

    internal void SetHasActiveResults(bool hasResults)
    {
        _hasActiveResults = hasResults;
        UpdatePanelSizeConstraints(GlobalSearchOverlay.Bounds.Height);
    }

    internal void UpdatePreviewHeader(FileSystemEntry? entry)
    {
        if (entry == null)
        {
            GlobalSearchPreviewHeader.IsVisible = false;
            GlobalSearchPreviewIcon.Source = null;
            SearchHighlight.SetText(GlobalSearchPreviewTitle, string.Empty);
            GlobalSearchPreviewMeta.Text = string.Empty;
            ToolTip.SetTip(GlobalSearchPreviewTitle, null);
            return;
        }

        GlobalSearchPreviewIcon.Source = PreviewIconConverter.Convert(entry, typeof(IImage), 32, CultureInfo.CurrentCulture) as IImage;
        SearchHighlight.SetText(GlobalSearchPreviewTitle, entry.DisplayName);
        ToolTip.SetTip(GlobalSearchPreviewTitle, entry.DisplayName);
        GlobalSearchPreviewMeta.Text = entry.IsDirectory
            ? entry.KindText
            : string.IsNullOrWhiteSpace(entry.FormattedSize) ? entry.KindText : $"{entry.KindText} · {entry.FormattedSize}";
        GlobalSearchPreviewHeader.IsVisible = true;
    }

    private void OnOverlaySizeChanged(object? sender, SizeChangedEventArgs e)
        => UpdatePanelSizeConstraints(e.NewSize.Height);

    private void UpdatePanelSizeConstraints(double overlayHeight)
    {
        if (double.IsNaN(overlayHeight) || overlayHeight <= 0)
            return;

        var maxPanelHeight = Math.Clamp(overlayHeight - 64, 280, 540);
        GlobalSearchPanel.MaxHeight = maxPanelHeight;

        var maxContentHeight = Math.Max(140, maxPanelHeight - 96);
        GlobalSearchContentGrid.MinHeight = _hasActiveResults
            ? Math.Clamp(maxContentHeight, 200, 420)
            : Math.Min(160, maxContentHeight);
    }

    private void OnBackdropPointerPressed(object? sender, PointerPressedEventArgs e)
        => BackdropPointerPressed?.Invoke(sender, e);

    private void OnScopeSelectionChanged(object? sender, SelectionChangedEventArgs e)
        => ScopeSelectionChanged?.Invoke(sender, e);

    private void OnAddFolderClick(object? sender, RoutedEventArgs e)
        => AddFolderRequested?.Invoke(sender, e);

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
        => SearchTextChanged?.Invoke(sender, e);

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
        => SearchKeyDown?.Invoke(sender, e);

    private void OnResultsSelectionChanged(object? sender, SelectionChangedEventArgs e)
        => ResultsSelectionChanged?.Invoke(sender, e);

    private void OnResultDoubleTapped(object? sender, TappedEventArgs e)
        => ResultDoubleTapped?.Invoke(sender, e);

    private void OnLocateResultClick(object? sender, RoutedEventArgs e)
        => LocateResultRequested?.Invoke(sender, e);

    private void OnBackendBadgeClick(object? sender, RoutedEventArgs e)
        => BackendBadgeClicked?.Invoke(sender, e);

    private void OnOpenFullPreviewClick(object? sender, RoutedEventArgs e)
        => OpenFullPreviewRequested?.Invoke(sender, e);
}
