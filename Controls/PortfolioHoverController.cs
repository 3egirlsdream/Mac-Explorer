using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using MacExplorer.Models;
using MacExplorer.Services.Impl;

namespace MacExplorer.Controls;

/// <summary>
/// Shared PP folder hover controller reused across grid, list, tree, column, and gallery views.
/// Ensures only one folder animates live at a time, caches the last 6 card stacks,
/// and renders via <see cref="FrostedFolderControl.CreateIconDrawOperation"/>.
/// </summary>
internal sealed class PortfolioHoverController
{
    private const int CardCacheLimit = 6;

    private readonly FrostedFolderControl.HoverMotion _motion = new();
    // Recently loaded cards keep re-hovering instant; a null value marks folders without the PP icon.
    private readonly List<(string Path, IReadOnlyList<FrostedFolderCard>? Cards)> _cardCache = [];
    private Control? _activeHost;
    private string? _activePath;
    private FolderPhotoCoverStyle _activeStyle;
    private IReadOnlyList<FrostedFolderCard>? _activeCards;
    private bool _wantExpanded;
    private CancellationTokenSource? _load;
    private bool _framePending;
    private int _frameGeneration;
    private TimeSpan? _lastFrame;

    internal Func<FileSystemEntry, int, CancellationToken, Task<IReadOnlyList<FrostedFolderCard>?>>? CardsProvider { get; set; }

    internal bool IsExpanded => _activePath != null && _motion.IsExpanded;

    internal bool IsLive(Control host, FileSystemEntry entry)
        => ReferenceEquals(_activeHost, host) && _activeCards != null && entry.FullPath == _activePath;

    internal void Update(Control host, FolderPhotoCoverStyle style, FileSystemEntry? target, int pixelSize)
    {
        if (target == null || CardsProvider == null || !FolderPhotoCoverStyles.IsPortfolio(style))
        {
            if (_activePath == null || !ReferenceEquals(_activeHost, host)) return;
            _wantExpanded = false;
            _load?.Cancel();
            if (_motion.IsExpanded) Animate(host, expanded: false);
            else if (_motion.IsSettled) ClearActive();
            return;
        }

        if (ReferenceEquals(_activeHost, host) && target.FullPath == _activePath && _activeStyle == style)
        {
            _wantExpanded = true;
            if (_activeCards != null && !_motion.IsExpanded) Animate(host, expanded: true);
            return;
        }

        // Moving to another folder or column hands live drawing over immediately; the previous one returns to its bitmap.
        var previousHost = _activeHost;
        _load?.Cancel();
        _frameGeneration++;
        _framePending = false;
        _lastFrame = null;
        _motion.SetExpanded(false, snap: true);
        _activeHost = host;
        _activePath = target.FullPath;
        _activeStyle = style;
        _activeCards = null;
        _wantExpanded = true;
        if (previousHost != null && !ReferenceEquals(previousHost, host))
            previousHost.InvalidateVisual();

        var cached = _cardCache.FindIndex(item => item.Path == target.FullPath);
        if (cached >= 0)
        {
            _activeCards = _cardCache[cached].Cards;
            if (_activeCards != null) Animate(host, expanded: true);
            host.InvalidateVisual();
            return;
        }

        _ = LoadCardsAsync(host, style, target, pixelSize);
        host.InvalidateVisual();
    }

    internal bool TryDraw(DrawingContext context, Control host, FileSystemEntry entry, Rect bounds, FolderPhotoCoverStyle style)
    {
        if (!IsLive(host, entry) || !FolderPhotoCoverStyles.IsPortfolio(style)) return false;
        context.Custom(FrostedFolderControl.CreateIconDrawOperation(bounds, _activeCards, _motion.Pose,
            FolderPhotoCoverStyles.ToFrostedTheme(style)));
        return true;
    }

    internal void Reset(Control? hostOnly = null)
    {
        if (hostOnly != null && !ReferenceEquals(_activeHost, hostOnly)) return;
        var previousHost = _activeHost;
        _load?.Cancel();
        _load = null;
        _frameGeneration++;
        _framePending = false;
        _lastFrame = null;
        _motion.SetExpanded(false, snap: true);
        if (hostOnly == null) _cardCache.Clear();
        _activeHost = null;
        _activePath = null;
        _activeCards = null;
        _wantExpanded = false;
        previousHost?.InvalidateVisual();
    }

    private async Task LoadCardsAsync(Control host, FolderPhotoCoverStyle style, FileSystemEntry entry, int pixelSize)
    {
        var load = _load = new CancellationTokenSource();
        IReadOnlyList<FrostedFolderCard>? cards;
        try
        {
            cards = await CardsProvider!(entry, pixelSize, load.Token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception)
        {
            if (ReferenceEquals(_activeHost, host) && entry.FullPath == _activePath) ClearActive();
            return;
        }
        finally
        {
            if (ReferenceEquals(_load, load)) _load = null;
            load.Dispose();
        }

        _cardCache.RemoveAll(item => item.Path == entry.FullPath);
        _cardCache.Insert(0, (entry.FullPath, cards));
        if (_cardCache.Count > CardCacheLimit) _cardCache.RemoveAt(_cardCache.Count - 1);

        if (!ReferenceEquals(_activeHost, host) || entry.FullPath != _activePath || _activeStyle != style || cards == null)
            return;

        _activeCards = cards;
        if (_wantExpanded) Animate(host, expanded: true);
        else ClearActive();
    }

    private void Animate(Control host, bool expanded)
    {
        var topLevel = TopLevel.GetTopLevel(host);
        var snap = !ViewMotion.ShouldAnimate(host) || topLevel == null;
        _motion.SetExpanded(expanded, snap);
        if (snap)
        {
            if (!expanded) ClearActive();
            host.InvalidateVisual();
            return;
        }
        RequestFrame(host, topLevel!);
    }

    private void RequestFrame(Control host, TopLevel topLevel)
    {
        if (_framePending) return;
        _framePending = true;
        var generation = _frameGeneration;
        topLevel.RequestAnimationFrame(time =>
        {
            if (generation != _frameGeneration || !ReferenceEquals(_activeHost, host)) return;
            _framePending = false;
            var dt = _lastFrame is { } previous && time > previous
                ? Math.Clamp((time - previous).TotalMilliseconds, 0.5, 50) : 16.666;
            _lastFrame = time;
            _motion.Advance(dt);
            host.InvalidateVisual();
            if (!_motion.IsSettled)
            {
                if (TopLevel.GetTopLevel(host) is { } currentTop) RequestFrame(host, currentTop);
                else { _lastFrame = null; if (!_motion.IsExpanded) ClearActive(); }
            }
            else
            {
                _lastFrame = null;
                if (!_motion.IsExpanded) ClearActive();
            }
        });
    }

    private void ClearActive()
    {
        var host = _activeHost;
        _activeHost = null;
        _activePath = null;
        _activeCards = null;
        _wantExpanded = false;
        host?.InvalidateVisual();
    }
}
