using System;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// Compact floating drop target shown beneath the macOS menu bar File Delivery icon
/// whenever a file drag is detected anywhere on screen (1:1 match with Views/FileDeliveryDropWindow.axaml).
/// </summary>
public sealed class FileDeliveryDropView : global::AwAUI.UI.Component
{
    public const double DefaultWidth = 240;
    public static double HeightForWidth(double width) => width / Math.Sqrt(2);

    private readonly FileDeliveryService? _delivery;
    private ILocalizationService? _localization;
    private bool _dropHover;
    private readonly EventHandler _stagingChanged;
    private readonly Action _languageChanged;
    private readonly Action<bool> _themeChanged;

    public bool IsDropHovered => _dropHover;

    public FileDeliveryDropView(FileDeliveryService? delivery = null)
    {
        _delivery = delivery;
        _stagingChanged = (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (IsMounted) Invalidate();
        });
        _languageChanged = () => Dispatcher.UIThread.Post(() =>
        {
            if (IsMounted) Invalidate();
        });
        _themeChanged = _ => Dispatcher.UIThread.Post(() =>
        {
            if (IsMounted) Invalidate();
        });
    }

    public void SetDropHover(bool hover)
    {
        if (_dropHover == hover) return;
        _dropHover = hover;
        if (IsMounted) Invalidate();
    }

    protected override void OnMount()
    {
        base.OnMount();
        if (_delivery != null)
            _delivery.StagingChanged += _stagingChanged;
        _localization = LocalizationService.Current;
        if (_localization != null)
            _localization.LanguageChanged += _languageChanged;
        ThemeStylesheet.Changed += _themeChanged;
    }

    protected override void OnUnmount()
    {
        if (_delivery != null)
            _delivery.StagingChanged -= _stagingChanged;
        if (_localization != null)
        {
            _localization.LanguageChanged -= _languageChanged;
            _localization = null;
        }
        ThemeStylesheet.Changed -= _themeChanged;
        base.OnUnmount();
    }

    protected override Node Build()
    {
        var count = _delivery?.StagedPaths.Count ?? 0;
        var dropText = LocalizationText.Get("delivery.drop");
        var countText = LocalizationText.Get("delivery.count", count);

        var root = new Div
        {
            Class = _dropHover ? "delivery-drop-surface drag-over" : "delivery-drop-surface",
            Style = "width:100%;height:100%;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:10px;padding:16px;box-sizing:border-box;user-select:none;"
        };
        root.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Download, 28, "currentColor"));
        root.Children.Add(new Span(dropText)
        {
            Style = "font-size:var(--font-size-body, 13px);color:var(--text-primary);text-align:center;"
        });
        root.Children.Add(new Span(countText)
        {
            Style = "font-size:var(--font-size-caption, 11px);color:var(--text-secondary);text-align:center;"
        });
        return root;
    }
}
