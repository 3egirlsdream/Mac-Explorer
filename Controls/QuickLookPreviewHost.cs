using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.Platforms.MacOS;
using MacExplorer.Services;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Inline macOS Quick Look preview host (backed by QLPreviewView inside MEDocumentPreview)
/// plus static helpers to open/close the system floating Quick Look panel via IQuickLookService.
/// </summary>
public sealed class AwQuickLookPreviewHost : global::AwAUI.UI.Component
{
    private static readonly HashSet<string> ExtraQuickLookExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".usdz", ".usd", ".usda", ".usdc", ".dae", ".scn", ".scnz", ".abc", ".stl", ".obj", ".ply",
        ".ics", ".vcf", ".webarchive", ".eml", ".msg", ".eps", ".ai"
    };

    private string _path;
    private Action<ushort>? _onKey;
    private Action<int>? _onLoadResult;
    private bool _themeAtBuild;

    public bool SquareCorners { get; set; }
    public bool RoundBottomLeft { get; set; } = true;
    public bool RoundBottomRight { get; set; } = true;
    public double BottomCornerRadius { get; set; }
    public bool IsOccluded { get; set; }

    public AwQuickLookPreviewHost(string path, Action<ushort>? onKey = null, Action<int>? onLoadResult = null)
    {
        _path = path;
        _onKey = onKey;
        _onLoadResult = onLoadResult;
        _themeAtBuild = Styles.ThemeStylesheet.IsDark;
    }

    public static bool IsExtraQuickLookExtension(string extension)
        => OperatingSystem.IsMacOS() && ExtraQuickLookExtensions.Contains(extension);

    public static async Task OpenSystemQuickLookAsync(string filePath)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(filePath))
            return;

        if (App.Services?.GetService<IQuickLookService>() is { } service)
        {
            await service.TryPreviewFileAsync(filePath).ConfigureAwait(false);
            return;
        }

        try { MacSandboxNative.QuickLook(filePath); }
        catch { }
    }

    public static void CloseSystemQuickLook()
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            if (App.Services?.GetService<IQuickLookService>() is IDisposable disposable)
                disposable.Dispose();
            else
                MacSandboxNative.CloseQuickLook();
        }
        catch { }
    }

    public static bool IsSystemQuickLookVisible()
    {
        if (!OperatingSystem.IsMacOS()) return false;
        try { return MacSandboxNative.QuickLookVisible; }
        catch { return false; }
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is AwQuickLookPreviewHost;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
        => other is AwQuickLookPreviewHost next
           && string.Equals(_path, next._path, StringComparison.Ordinal)
           && SquareCorners == next.SquareCorners
           && RoundBottomLeft == next.RoundBottomLeft
           && RoundBottomRight == next.RoundBottomRight
           && Math.Abs(BottomCornerRadius - next.BottomCornerRadius) < 0.1
           && IsOccluded == next.IsOccluded
           && _themeAtBuild == next._themeAtBuild;

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not AwQuickLookPreviewHost next) return;
        _path = next._path;
        _onKey = next._onKey;
        _onLoadResult = next._onLoadResult;
        _themeAtBuild = next._themeAtBuild;
        SquareCorners = next.SquareCorners;
        RoundBottomLeft = next.RoundBottomLeft;
        RoundBottomRight = next.RoundBottomRight;
        BottomCornerRadius = next.BottomCornerRadius;
        IsOccluded = next.IsOccluded;
        if (IsMounted) Invalidate();
    }

    protected override Node Build()
    {
        return new AwDocumentPreviewHost(_path, isPdf: false, _onKey)
        {
            SquareCorners = SquareCorners,
            RoundBottomLeft = RoundBottomLeft,
            RoundBottomRight = RoundBottomRight,
            BottomCornerRadius = BottomCornerRadius,
            IsOccluded = IsOccluded,
            OnLoadResult = _onLoadResult
        };
    }
}
