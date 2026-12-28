using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Preview;
using MacExplorer.Services.Subscriptions;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

public partial class SuperPreviewView
{
    private INativeEmbeddedPreviewView? _documentPreview;
    private Action<PreviewOutcome>? _documentStateChangedHandler;
    private AppWindow? _documentWindow;
    private DialogHost? _documentDialog;
    private SubscriptionService? _documentSubscription;

    internal static bool IsDocumentFile(string name)
        => PreviewFileClassifier.IsDocument(PreviewExtensionHelper.NormalizeFromFileName(name));

    private PreviewHostKind CurrentHostKind
        => _isGalleryPreview ? PreviewHostKind.Gallery
            : _isCompactPreview ? PreviewHostKind.CompactOverlay
            : PreviewHostKind.FullOverlay;

    private PreviewRequest BuildNativeRequest(string path, FileSystemEntry entry, string extension, bool navigationKeys, bool squareCorners)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        var scaling = topLevel?.RenderScaling ?? 1.0;
        var w = Math.Max(1, (int)Math.Ceiling(Math.Max(PreviewHost.Bounds.Width, 320) * scaling));
        var h = Math.Max(1, (int)Math.Ceiling(Math.Max(PreviewHost.Bounds.Height, 240) * scaling));
        return new PreviewRequest(
            entry,
            path,
            extension,
            CurrentHostKind,
            navigationKeys,
            _isCompactPreview && !_isGalleryPreview ? 720 : 1800,
            ActualThemeVariant == ThemeVariant.Dark,
            scaling,
            w,
            h,
            topLevel,
            squareCorners);
    }

    private async Task<bool> TryShowDocumentPreviewAsync(string path, FileSystemEntry entry, string extension, CancellationToken token, int version)
    {
        var service = App.Services?.GetService<INativeEmbeddedPreviewService>();
        if (service == null || !service.CanPreview(path, extension, CurrentHostKind))
            return false;
        if (PreviewFileClassifier.IsVideo(entry))
            return false;

        INativeEmbeddedPreviewView? view = null;
        try
        {
            var req = BuildNativeRequest(path, entry, extension, !_isCompactPreview || _isGalleryPreview, squareCorners: !_isCompactPreview);
            view = await service.TryCreateAsync(req, token);
            if (version != _operationVersion || token.IsCancellationRequested || !IsVisible)
            {
                view?.Dispose();
                return true;
            }
            if (view == null)
                return false;

            if (view.InitialOutcome is { Kind: PreviewOutcomeKind.BuiltInTerminalError } terminal)
            {
                view.Dispose();
                ShowPlaceholder(LocalizationService.Current?.Get(terminal.MessageKey ?? "ui.preview-document-unreadable")
                    ?? terminal.FallbackMessage ?? "无法读取此文档");
                return true;
            }

            _documentPreview = view;
            _documentStateChangedHandler = outcome => OnNativeDocumentStateChanged(view, path, entry, extension, token, version, outcome);
            view.KeyForwarded += OnNativePreviewKeyForwarded;
            view.StateChanged += _documentStateChangedHandler;
            PreviewHost.Children.Add(view.View);
            PreviewPlaceholder.IsVisible = false;
            PreviewImage.IsVisible = false;
            PreviewTextScroll.IsVisible = false;
            FolderSummary.IsVisible = false;
            _documentWindow = TopLevel.GetTopLevel(this) as AppWindow;
            _documentDialog = _documentWindow?.GetVisualDescendants().OfType<DialogHost>().FirstOrDefault();
            if (_documentWindow != null) _documentWindow.PropertyChanged += OnDocumentOverlayChanged;
            if (_documentDialog != null) _documentDialog.PropertyChanged += OnDocumentOverlayChanged;
            _documentSubscription = SubscriptionAccess.Current;
            if (_documentSubscription != null) _documentSubscription.Changed += UpdateDocumentVisibility;
            UpdateDocumentVisibility();
            UpdatePreviewToolbar();
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Native document preview: {ex.Message}");
            if (view != null && ReferenceEquals(_documentPreview, view)) ClearDocumentPreview();
            else view?.Dispose();
            return false;
        }
    }

    private void OnNativePreviewKeyForwarded(Key key)
        => RaiseEvent(new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = key });

    private void OnNativeDocumentStateChanged(
        INativeEmbeddedPreviewView sender,
        string path,
        FileSystemEntry entry,
        string extension,
        CancellationToken token,
        int version,
        PreviewOutcome outcome)
    {
        if (!ReferenceEquals(_documentPreview, sender) || version != _operationVersion || token.IsCancellationRequested || !IsVisible)
            return;
        if (outcome.Kind == PreviewOutcomeKind.Ready)
        {
            PreviewPlaceholder.IsVisible = false;
            UpdateDocumentVisibility();
            return;
        }
        if (outcome.Kind is PreviewOutcomeKind.Failed or PreviewOutcomeKind.Unsupported)
        {
            ClearDocumentPreview();
            _ = FallbackAfterNativeFailureAsync(path, entry, extension, token, version);
        }
    }

    private void OnDocumentOverlayChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == AppWindow.IsModalInteractionBlockedProperty || e.Property == AppWindow.IsUpgradeOpenProperty
            || e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty)
            UpdateDocumentVisibility();
    }

    private void UpdateDocumentVisibility()
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(UpdateDocumentVisibility);
            return;
        }
        var occluded = _documentWindow?.IsModalInteractionBlocked == true
            || _documentWindow?.IsUpgradeOpen == true
            || _documentDialog?.IsVisible == true
            || (_documentWindow?.WindowState == WindowState.Minimized);
        _documentPreview?.SetOccluded(occluded);
        UpdatePreviewToolbarPlacement();
    }

    private void ClearDocumentPreview()
    {
        if (_documentWindow != null) _documentWindow.PropertyChanged -= OnDocumentOverlayChanged;
        if (_documentDialog != null) _documentDialog.PropertyChanged -= OnDocumentOverlayChanged;
        if (_documentSubscription != null) _documentSubscription.Changed -= UpdateDocumentVisibility;
        _documentSubscription = null;
        _documentWindow = null;
        _documentDialog = null;
        if (_documentPreview == null) return;
        _documentPreview.KeyForwarded -= OnNativePreviewKeyForwarded;
        if (_documentStateChangedHandler != null)
        {
            _documentPreview.StateChanged -= _documentStateChangedHandler;
            _documentStateChangedHandler = null;
        }
        var view = _documentPreview;
        _documentPreview = null;
        view.Dispose();
        PreviewHost.Children.Remove(view.View);
    }
}
