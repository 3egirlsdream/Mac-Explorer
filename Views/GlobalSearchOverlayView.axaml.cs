using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using MacExplorer.Controls;
using MacExplorer.Services.Impl;

namespace MacExplorer.Views;

public partial class GlobalSearchOverlayView : UserControl
{
    internal event EventHandler<PointerPressedEventArgs>? BackdropPointerPressed;
    internal event EventHandler<SelectionChangedEventArgs>? ScopeSelectionChanged;
    internal event EventHandler<RoutedEventArgs>? AddFolderRequested;
    internal event EventHandler<TextChangedEventArgs>? SearchTextChanged;
    internal event EventHandler<KeyEventArgs>? SearchKeyDown;
    internal event EventHandler<SelectionChangedEventArgs>? ResultsSelectionChanged;
    internal event EventHandler<TappedEventArgs>? ResultDoubleTapped;
    internal event EventHandler<RoutedEventArgs>? LocateResultRequested;

    public GlobalSearchOverlayView()
    {
        InitializeComponent();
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
    internal AppComboBox ScopeCombo => GlobalSearchScopeCombo;
    internal AppButton AddFolderButton => GlobalSearchAddFolderButton;
    internal TextBox SearchBox => GlobalSearchBox;
    internal TextBlock EmptyHint => GlobalSearchEmptyHint;
    internal ListBox Results => GlobalSearchResults;
    internal ContentControl PreviewHost => GlobalSearchPreviewHost;
    internal TextBlock ResultCount => GlobalSearchResultCount;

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
}
