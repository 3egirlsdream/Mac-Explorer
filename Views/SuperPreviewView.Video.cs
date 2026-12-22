using Avalonia;
using Avalonia.Controls;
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
    private INativeEmbeddedPreviewView? _videoPreview;
    private AppWindow? _videoWindow;
    private DialogHost? _videoDialog;
    private SubscriptionService? _videoSubscription;
    private bool _videoReady;
    private string? _galleryVideoPath;
    private FileSystemEntry? _galleryVideoEntry;

    internal bool CanPlayGalleryVideo => _isGalleryPreview && _galleryVideoPath != null && _videoPreview == null
        && OperatingSystem.IsMacOS()
        && App.Services?.GetService<INativeEmbeddedPreviewService>() != null;

    internal void StartGalleryVideoPlayback()
    {
        if (!CanPlayGalleryVideo || _galleryVideoPath is not { } path || _galleryVideoEntry is not { } entry) return;
        SetPreviewBitmap(null);
        PreviewImage.IsVisible = false;
        GalleryImageCanvas.IsVisible = false;
        PreviewPlaceholder.IsVisible = false;
        var req = BuildNativeRequest(path, entry, PreviewFileClassifier.GetExtension(entry), navigationKeys: true, squareCorners: true);
        var host = Platforms.MacOS.Services.MacEmbeddedPreviewService.CreateVideoViewForGallery(req);
        if (host != null && MountNativeVideoView(host, CancellationToken.None, _operationVersion))
            GalleryImageStateChanged?.Invoke();
    }

    private async Task<bool> TryShowVideoPreviewAsync(string path, FileSystemEntry entry, string extension, CancellationToken token, int version)
    {
        if (!IsVideoFile(entry)) return false;
        if (_isGalleryPreview)
        {
            _galleryVideoPath = path;
            _galleryVideoEntry = entry;
            // Stay fast with static thumbnail until the user explicitly clicks Play.
            return false;
        }
        if (_isCompactPreview) return false;

        var service = App.Services?.GetService<INativeEmbeddedPreviewService>();
        if (service == null || !service.CanPreview(path, extension, CurrentHostKind))
            return false;

        var req = BuildNativeRequest(path, entry, extension, navigationKeys: true, squareCorners: true);
        var view = await service.TryCreateAsync(req, token);
        if (version != _operationVersion || token.IsCancellationRequested || !IsVisible)
        {
            view?.Dispose();
            return true;
        }
        if (view == null) return false;
        return MountNativeVideoView(view, token, version);
    }

    private bool MountNativeVideoView(INativeEmbeddedPreviewView view, CancellationToken token, int version)
    {
        try
        {
            _videoPreview = view;
            _videoReady = view.IsReady;
            view.KeyForwarded += OnNativePreviewKeyForwarded;
            view.StateChanged += outcome =>
            {
                if (token.IsCancellationRequested || version != _operationVersion || !ReferenceEquals(_videoPreview, view)) return;
                if (outcome.Kind == PreviewOutcomeKind.Failed || outcome.Kind == PreviewOutcomeKind.Unsupported)
                {
                    ShowVideoError();
                    return;
                }
                _videoReady = true;
                PreviewPlaceholder.IsVisible = false;
                UpdateVideoVisibility();
                if (_isGalleryPreview) GalleryImageStateChanged?.Invoke();
            };
            PreviewHost.Children.Add(view.View);
            _videoWindow = TopLevel.GetTopLevel(this) as AppWindow;
            _videoDialog = _videoWindow?.GetVisualDescendants().OfType<DialogHost>().FirstOrDefault();
            if (_videoWindow != null)
            {
                _videoWindow.PropertyChanged += OnVideoOverlayChanged;
                _videoWindow.Closed += OnVideoWindowClosed;
            }
            if (_videoDialog != null) _videoDialog.PropertyChanged += OnVideoOverlayChanged;
            _videoSubscription = SubscriptionAccess.Current;
            if (_videoSubscription != null) _videoSubscription.Changed += UpdateVideoVisibility;
            UpdateVideoVisibility();
            UpdatePreviewToolbar();
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Native video preview: {ex.Message}");
            ShowVideoError();
            return true;
        }
    }

    private void ShowVideoError() => ShowPlaceholder(LocalizationText.Get("ui.preview-video-unplayable"));

    private void OnVideoWindowClosed(object? sender, EventArgs e) => ClearVideoPreview();

    private void OnVideoOverlayChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == AppWindow.IsModalInteractionBlockedProperty || e.Property == AppWindow.IsUpgradeOpenProperty
            || e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty) UpdateVideoVisibility();
    }

    private void UpdateVideoVisibility()
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(UpdateVideoVisibility);
            return;
        }
        var occluded = !_videoReady
            || _videoWindow?.IsModalInteractionBlocked == true
            || _videoWindow?.IsUpgradeOpen == true
            || _videoDialog?.IsVisible == true
            || _videoWindow?.WindowState == WindowState.Minimized;
        _videoPreview?.SetOccluded(occluded);
        UpdatePreviewToolbarPlacement();
    }

    private void ClearVideoPreview()
    {
        if (_videoWindow != null)
        {
            _videoWindow.PropertyChanged -= OnVideoOverlayChanged;
            _videoWindow.Closed -= OnVideoWindowClosed;
        }
        if (_videoDialog != null) _videoDialog.PropertyChanged -= OnVideoOverlayChanged;
        if (_videoSubscription != null) _videoSubscription.Changed -= UpdateVideoVisibility;
        _videoWindow = null;
        _videoDialog = null;
        _videoSubscription = null;
        _videoReady = false;
        if (_videoPreview == null) return;
        _videoPreview.KeyForwarded -= OnNativePreviewKeyForwarded;
        var view = _videoPreview;
        _videoPreview = null;
        view.Dispose();
        PreviewHost.Children.Remove(view.View);
    }
}
