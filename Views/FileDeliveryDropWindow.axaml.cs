using Avalonia.Input;
using MacExplorer.Controls;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Views;

public partial class FileDeliveryDropWindow : AppWindow
{
    private readonly FileDeliveryService _delivery;
    private readonly ILocalizationService? _localization;

    public FileDeliveryDropWindow(FileDeliveryService delivery)
    {
        InitializeComponent();
        _delivery = delivery;
        _localization = LocalizationService.Current;
        _delivery.StagingChanged += OnStagingChanged;
        if (_localization != null) _localization.LanguageChanged += UpdateCount;
        Closed += (_, _) =>
        {
            _delivery.StagingChanged -= OnStagingChanged;
            if (_localization != null) _localization.LanguageChanged -= UpdateCount;
        };
        if (OperatingSystem.IsWindows())
            EnableWindowsDragDrop();
        UpdateCount();
    }

    private void EnableWindowsDragDrop()
    {
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnWindowsDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnWindowsDragLeave);
        AddHandler(DragDrop.DropEvent, OnWindowsDrop);
    }

    private void OnWindowsDragOver(object? sender, DragEventArgs e)
    {
#if WINDOWS
        var paths = Platforms.Windows.Services.WindowsFileDeliveryHost.ExtractDroppedLocalPaths(e);
        var hasFiles = paths.Length > 0;
        e.DragEffects = hasFiles ? DragDropEffects.Copy : DragDropEffects.None;
        SetDropHover(hasFiles);
        e.Handled = true;
#endif
    }

    private void OnWindowsDragLeave(object? sender, DragEventArgs e)
    {
        SetDropHover(false);
    }

    private void OnWindowsDrop(object? sender, DragEventArgs e)
    {
#if WINDOWS
        SetDropHover(false);
        var paths = Platforms.Windows.Services.WindowsFileDeliveryHost.ExtractDroppedLocalPaths(e);
        if (paths.Length > 0)
        {
            try { _delivery.StagePaths(paths); } catch { }
            e.Handled = true;
        }
#endif
    }

    private void OnStagingChanged(object? sender, EventArgs e) => UpdateCount();
    private void UpdateCount() => CountText.Text = LocalizationText.Get("delivery.count", _delivery.StagedPaths.Count);
    internal void SetDropHover(bool hover) => DropSurface.Classes.Set("drag-over", hover);
}
