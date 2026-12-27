using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

public partial class HomeView : UserControl, IWorkspaceTabChangeAware
{
    private CancellationTokenSource? _suggestionCancellation;
    private bool _suppressSearchRefresh;
    private bool _syncingCustomize;

    public HomeView()
    {
        InitializeComponent();
    }

    public void FocusOmnibox()
    {
        HomeSearchBox.Focus();
        HomeSearchBox.SelectAll();
    }

    internal void SetWindowVisible(bool visible) => Dashboard.SetWindowVisible(visible);

    private FileListViewModel? ViewModel => DataContext as FileListViewModel;

    private void OnHomeSearchGotFocus(object? sender, RoutedEventArgs e)
        => _ = RefreshHomeSuggestionsAsync();

    private void OnHomeSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        var hasText = !string.IsNullOrEmpty(HomeSearchBox.Text);
        HomeSearchClearButton.IsVisible = hasText;
        HomeSearchShortcutBadge.IsVisible = !hasText;
        if (!_suppressSearchRefresh && HomeSearchBox.IsKeyboardFocusWithin)
            _ = RefreshHomeSuggestionsAsync();
    }

    private void OnHomeSearchClear(object? sender, RoutedEventArgs e)
    {
        HomeSearchBox.Text = "";
        CloseHomeSuggestions();
        HomeSearchBox.Focus();
    }

    private void OnHomeSearchLostFocus(object? sender, RoutedEventArgs e)
    {
        DispatcherTimer.RunOnce(() =>
        {
            if (!HomeSearchBox.IsKeyboardFocusWithin
                && !HomeSearchSuggestionList.IsKeyboardFocusWithin)
                CloseHomeSuggestions();
        }, TimeSpan.FromMilliseconds(120));
    }

    private async void OnHomeSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CloseHomeSuggestions();
            e.Handled = true;
            return;
        }

        if (e.Key is Key.Down or Key.Up)
        {
            MoveHomeSuggestionSelection(e.Key == Key.Down ? 1 : -1);
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Enter || string.IsNullOrWhiteSpace(HomeSearchBox.Text))
            return;

        var suggestion = HomeSearchSuggestionList.SelectedItem as OmniboxSuggestion;
        if (suggestion == null && !OmniboxService.IsNavigablePath(OmniboxService.NormalizePath(HomeSearchBox.Text.Trim())))
            suggestion = (HomeSearchSuggestionList.ItemsSource as IEnumerable<OmniboxSuggestion>)?.FirstOrDefault();
        if (suggestion != null)
            await ExecuteHomeSuggestionAsync(suggestion);
        else if (ViewModel != null)
        {
            CloseHomeSuggestions();
            await OmniboxService.ExecuteInputAsync(ViewModel, HomeSearchBox.Text);
        }
        e.Handled = true;
    }

    private void MoveHomeSuggestionSelection(int delta)
    {
        var count = HomeSearchSuggestionList.ItemCount;
        if (count == 0)
            return;

        var current = HomeSearchSuggestionList.SelectedIndex;
        var next = current < 0
            ? (delta > 0 ? 0 : count - 1)
            : (current + delta + count) % count;
        HomeSearchSuggestionList.SelectedIndex = next;
        if (HomeSearchSuggestionList.SelectedItem is { } item)
            HomeSearchSuggestionList.ScrollIntoView(item);
    }

    private async void OnHomeSuggestionTapped(object? sender, TappedEventArgs e)
    {
        var suggestion = (sender as Control)?.DataContext as OmniboxSuggestion;
        if (suggestion != null)
            await ExecuteHomeSuggestionAsync(suggestion);
        e.Handled = true;
    }

    private async Task ExecuteHomeSuggestionAsync(OmniboxSuggestion suggestion)
    {
        if (ViewModel == null)
            return;

        CloseHomeSuggestions();
        await OmniboxService.ExecuteAsync(ViewModel, suggestion);
    }

    private static readonly TimeSpan SearchSuggestionDebounce = TimeSpan.FromMilliseconds(70);

    private async Task RefreshHomeSuggestionsAsync()
    {
        _suggestionCancellation?.Cancel();
        _suggestionCancellation?.Dispose();
        _suggestionCancellation = new CancellationTokenSource();
        var token = _suggestionCancellation.Token;
        var text = HomeSearchBox.Text;
        HomeSearchSuggestionList.SelectedIndex = -1;

        try
        {
            if (ViewModel == null)
                return;

            await foreach (var suggestions in OmniboxService.GetSuggestionsProgressiveAsync(
                ViewModel,
                text,
                token,
                SearchSuggestionDebounce))
            {
                if (token.IsCancellationRequested || HomeSearchBox.Text != text)
                    return;

                HomeSearchSuggestionList.ItemsSource = suggestions;
                HomeSearchSuggestionList.SelectedIndex = -1;
                HomeSearchSurface.Width = HomeSearchContainer.Bounds.Width;
                HomeSearchPopup.IsOpen = suggestions.Count > 0 && HomeSearchBox.IsKeyboardFocusWithin;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
    }

    private void CloseHomeSuggestions()
    {
        _suggestionCancellation?.Cancel();
        HomeSearchPopup.IsOpen = false;
        HomeSearchSuggestionList.SelectedIndex = -1;
    }

    void IWorkspaceTabChangeAware.OnTabChanging(ExplorerTabViewModel? oldTab, ExplorerTabViewModel? newTab)
    {
        if (ReferenceEquals(oldTab, newTab)) return;
        CloseHomeSuggestions();
        CustomizePopup.IsOpen = false;
        if (!string.IsNullOrEmpty(HomeSearchBox.Text))
        {
            _suppressSearchRefresh = true;
            try { HomeSearchBox.Text = string.Empty; }
            finally { _suppressSearchRefresh = false; }
        }
    }

    private void OnCustomizeClick(object? sender, RoutedEventArgs e)
    {
        if (CustomizePopup.IsOpen)
        {
            CustomizePopup.IsOpen = false;
            return;
        }
        SyncCustomizeToggles();
        CustomizeButton.Classes.Add("active");
        CustomizePopup.IsOpen = true;
    }

    private void OnCustomizeClosed(object? sender, EventArgs e)
        => CustomizeButton.Classes.Remove("active");

    private void SyncCustomizeToggles()
    {
        var workspace = App.Services?.GetService<HomeWorkspaceService>();
        var prefs = workspace?.GetSectionPreferences() ?? new HomeSectionPreferences();
        _syncingCustomize = true;
        try
        {
            ShowStorageToggle.IsChecked = prefs.ShowStorage;
            ShowWorkspacesToggle.IsChecked = prefs.ShowWorkspaces;
            ShowInboxToggle.IsChecked = prefs.ShowInbox;
            ShowCollectionsToggle.IsChecked = prefs.ShowCollections;
        }
        finally
        {
            _syncingCustomize = false;
        }
    }

    private void OnSectionToggleChanged(object? sender, RoutedEventArgs e)
    {
        if (_syncingCustomize) return;
        var workspace = App.Services?.GetService<HomeWorkspaceService>();
        if (workspace == null) return;
        var current = workspace.GetSectionPreferences();
        workspace.SaveSectionPreferences(current with
        {
            ShowStorage = ShowStorageToggle.IsChecked == true,
            ShowWorkspaces = ShowWorkspacesToggle.IsChecked == true,
            ShowInbox = ShowInboxToggle.IsChecked == true,
            ShowCollections = ShowCollectionsToggle.IsChecked == true
        });
    }
}
