using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Services.Preview;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Preview;

namespace MacExplorer.AwAUI.Controls.PluginUi;

/// <summary>
/// Host-owned paged PNG preview view for preview plugins (`contributions.previews`).
/// Supports both:
/// 1) Static `(Title, Pages)` mode (for test hooks &amp; pre-rendered results)
/// 2) Live stateless WASM worker-pool mode matching Services/Preview/PluginPagedPreviewView.cs
///    with AwPreviewHostPageCache (6 pages / 32 MiB LRU), AwPreviewDiskCache (128 MiB / 7d TTL),
///    latest-wins coalescing renders, zoom/rotate toolbar, isolated per-page errors + Retry, and cleanup.
/// </summary>
public sealed class PluginPagedPreviewView : global::AwAUI.UI.Component, IDisposable
{
    public IReadOnlyList<(int Page, byte[]? PngBytes, string? Error)> Pages { get; set; } = [];
    public string? Title { get; set; }

    // Live WASM worker-pool backing state (null in static Pages mode)
    private readonly PreviewPluginProvider? _provider;
    private readonly PreviewPluginWorkerPool? _pool;
    private readonly AwPreviewDiskCache? _diskCache;
    private readonly FileSystemEntry? _entry;
    private readonly string? _resolvedPath;
    private readonly long _fileSize;
    private readonly long _lastWriteUtcTicks;
    private readonly string? _sessionId;
    private readonly PluginPreviewOpenResult? _openResult;
    private readonly AwPreviewHostPageCache? _memoryCache;
    private readonly bool _compact;

    private int _currentPage;
    private bool _scrollAll;
    private string _jumpDraft = "1";
    private double _zoomFactor = 1.0;
    private int _rotationDegrees;

    private Bitmap? _liveBitmap;
    private bool _loading;
    private string? _errorMessage;
    private long _renderSeq;
    private bool _renderInFlight;
    private (int PageIndex, int W, int H)? _pendingRender;
    private double _viewportW;
    private double _viewportH;
    private int _lastQuantizedW;
    private int _lastQuantizedH;
    private CancellationTokenSource? _resizeDebounceCts;
    private bool _disposed;

    public PluginPagedPreviewView() { }

    internal PluginPagedPreviewView(
        PreviewPluginProvider provider,
        PreviewPluginWorkerPool pool,
        AwPreviewDiskCache diskCache,
        FileSystemEntry entry,
        string resolvedPath,
        long fileSize,
        long lastWriteUtcTicks,
        string sessionId,
        PluginPreviewOpenResult openResult,
        PreviewSessionCoordinator coordinator,
        bool compact = false)
    {
        _provider = provider;
        _pool = pool;
        _diskCache = diskCache;
        _entry = entry;
        _resolvedPath = resolvedPath;
        _fileSize = fileSize;
        _lastWriteUtcTicks = lastWriteUtcTicks;
        _sessionId = sessionId;
        _openResult = openResult;
        _compact = compact;
        _memoryCache = new AwPreviewHostPageCache(coordinator.TrackBitmapBytes);
        Title = entry.Name;
    }

    private bool IsLiveMode => _provider != null && _pool != null && _diskCache != null && _openResult != null;
    private int TotalPages => IsLiveMode ? Math.Max(1, _openResult!.PageCount) : Pages.Count;

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is PluginPagedPreviewView next && !IsLiveMode && !next.IsLiveMode;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
    {
        if (other is not PluginPagedPreviewView next || IsLiveMode || next.IsLiveMode) return false;
        if (!string.Equals(Title, next.Title, StringComparison.Ordinal)) return false;
        if (Pages.Count != next.Pages.Count) return false;
        for (var i = 0; i < Pages.Count; i++)
        {
            var a = Pages[i];
            var b = next.Pages[i];
            if (a.Page != b.Page || !string.Equals(a.Error, b.Error, StringComparison.Ordinal)) return false;
            if ((a.PngBytes?.Length ?? 0) != (b.PngBytes?.Length ?? 0)) return false;
            if (a.PngBytes != null && b.PngBytes != null && !ReferenceEquals(a.PngBytes, b.PngBytes))
            {
                if (ComputeQuickHash(a.PngBytes) != ComputeQuickHash(b.PngBytes)) return false;
            }
        }
        return true;
    }

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not PluginPagedPreviewView next) return;
        var docChanged = !string.Equals(Title, next.Title, StringComparison.Ordinal);
        Title = next.Title;
        Pages = next.Pages;
        if (docChanged)
        {
            _currentPage = 0;
            _jumpDraft = "1";
            _zoomFactor = 1.0;
            _rotationDegrees = 0;
        }
        else if (Pages.Count > 0)
        {
            _currentPage = Math.Clamp(_currentPage, 0, Pages.Count - 1);
            _jumpDraft = (_currentPage + 1).ToString();
        }
        if (IsMounted) Invalidate();
    }

    protected override void OnMount()
    {
        base.OnMount();
        if (IsLiveMode)
            QueueRenderCurrentPage(force: false);
    }

    protected override void OnUnmount()
    {
        Dispose();
        base.OnUnmount();
    }

    protected override Node Build()
    {
        var total = TotalPages;
        if (total > 0)
            _currentPage = Math.Clamp(_currentPage, 0, total - 1);
        else
            _currentPage = 0;

        var root = new Div
        {
            TabIndex = 0,
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;overflow:hidden;outline:none;",
            OnKeyDown = ke =>
            {
                if (total <= 1 || ShortcutDispatcher.IsTextInputElement(ke.Target)) return;
                if (ke.Key is "ArrowLeft" or "PageUp")
                {
                    if (_currentPage > 0)
                    {
                        GoToPage(_currentPage - 1);
                        ke.PreventDefault();
                        ke.StopPropagation();
                    }
                }
                else if (ke.Key is "ArrowRight" or "PageDown")
                {
                    if (_currentPage < total - 1)
                    {
                        GoToPage(_currentPage + 1);
                        ke.PreventDefault();
                        ke.StopPropagation();
                    }
                }
            }
        };

        // Top toolbar: title + zoom/rotate + pagination controls + scroll-all toggle (static mode)
        var bar = new Div
        {
            Style = "height:40px;min-height:40px;padding:0 12px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:10px;border-bottom:1px solid var(--dialog-divider);flex-shrink:0;"
        };
        bar.Children.Add(new Span(string.IsNullOrWhiteSpace(Title) ? "文档预览" : Title)
        {
            Style = "font-size:13px;font-weight:600;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;min-width:0;flex:1;"
        });

        if (total > 0)
        {
            var controls = new Div { Class = "pagination-bar", Style = "display:flex;flex-direction:row;align-items:center;gap:4px;" };

            if (!_compact && (!IsLiveMode || _openResult!.SupportsZoom))
            {
                controls.Children.Add(BuildPagerButton(AppIcons.Subtract, LocalizationText.Get("preview.plugin.zoom_out"), _zoomFactor > 0.5, () => SetZoom(_zoomFactor / 1.25)));
                controls.Children.Add(new Div
                {
                    Style = "height:22px;padding:0 6px;border-radius:5px;font-size:11px;color:var(--text-muted);display:flex;align-items:center;cursor:pointer;font-variant-numeric:tabular-nums;",
                    OnClick = e => { e.StopPropagation(); SetZoom(1.0); },
                    Children = { new Span($"{(int)Math.Round(_zoomFactor * 100)}%") }
                });
                controls.Children.Add(BuildPagerButton(AppIcons.Plus, LocalizationText.Get("preview.plugin.zoom_in"), _zoomFactor < 4.0, () => SetZoom(_zoomFactor * 1.25)));
                controls.Children.Add(BuildPagerButton(AppIcons.RotateClockwise, LocalizationText.Get("preview.plugin.rotate"), true, () =>
                {
                    _rotationDegrees = (_rotationDegrees + 90) % 360;
                    Invalidate();
                }));
            }

            if ((!_scrollAll || IsLiveMode) && total > 1)
            {
                controls.Children.Add(BuildPagerButton(AppIcons.Back, "上一页", _currentPage > 0, () => GoToPage(_currentPage - 1)));

                var jumpInput = new Input
                {
                    Class = "settings-inline-input",
                    Value = _jumpDraft,
                    Style = "width:38px;height:24px;padding:0 4px;border-radius:5px;background:var(--surface-muted);text-align:center;font-size:11.5px;color:var(--text-primary);font-variant-numeric:tabular-nums;",
                    OnInput = e => _jumpDraft = e.Value ?? "",
                    OnSubmit = _ => CommitPageJump(total),
                    OnBlur = _ => CommitPageJump(total)
                };
                jumpInput.Attributes["title"] = "输入页码并回车跳转";
                controls.Children.Add(jumpInput);

                controls.Children.Add(new Span($"/ {total}")
                {
                    Style = "font-size:11.5px;color:var(--text-muted);white-space:nowrap;font-variant-numeric:tabular-nums;margin-right:2px;"
                });

                controls.Children.Add(BuildPagerButton(AppIcons.Forward, "下一页", _currentPage < total - 1, () => GoToPage(_currentPage + 1)));
            }
            else if (!IsLiveMode)
            {
                controls.Children.Add(new Span($"共 {total} 页")
                {
                    Style = "font-size:11.5px;color:var(--text-muted);white-space:nowrap;"
                });
            }

            if (!IsLiveMode && total > 1)
            {
                controls.Children.Add(GlobalControls.Button(
                    _scrollAll ? "单页" : "全部滚动",
                    () => { _scrollAll = !_scrollAll; Invalidate(); },
                    "ghost",
                    compact: true,
                    title: _scrollAll ? "切换为单页翻阅" : "切换为连续滚动查看全部页面"));
            }

            bar.Children.Add(controls);
        }

        root.Children.Add(bar);

        // Scrollable page body
        var bodyPad = _compact ? 8 : 12;
        var body = new Div
        {
            Style = $"display:flex;flex-direction:column;gap:12px;padding:{bodyPad}px;flex:1;min-height:0;overflow:auto;align-items:center;"
        };

        if (IsLiveMode)
        {
            body.Children.Add(BuildLivePageContent());
            var bodyHost = new Div
            {
                Style = "position:relative;flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;",
                Children =
                {
                    body,
                    new DrawingSurface
                    {
                        Key = "plugin-paged-preview-viewport-probe",
                        Style = "position:absolute;inset:0;width:100%;height:100%;pointer-events:none;",
                        PaintVersion = 0,
                        Draw = ctx => OnViewportMeasured(ctx.ContentBox.Width, ctx.ContentBox.Height)
                    }
                }
            };
            root.Children.Add(bodyHost);
            return root;
        }
        else if (total == 0)
        {
            body.Children.Add(new Div
            {
                Style = "flex:1;min-height:160px;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;color:var(--text-muted);font-size:12.5px;",
                Children = { FluentIcon.Create(AppIcons.FileText, 28, "var(--text-muted)"), new Span("暂无可预览的页面") }
            });
        }
        else if (_scrollAll)
        {
            for (var i = 0; i < total; i++)
                body.Children.Add(BuildStaticPageCard(Pages[i]));
        }
        else
        {
            body.Children.Add(BuildStaticPageCard(Pages[_currentPage]));
        }

        root.Children.Add(body);
        return root;
    }

    private Node BuildLivePageContent()
    {
        var card = new Div { Class = "home-card-surface", Style = "align-items:center;width:100%;gap:8px;" };
        card.Children.Add(new Span($"第 {_currentPage + 1} / {TotalPages} 页") { Style = "font-size:11px;color:var(--text-muted);align-self:flex-start;" });

        if (!string.IsNullOrEmpty(_errorMessage))
        {
            card.Children.Add(new Div
            {
                Style = "padding:24px 16px;display:flex;flex-direction:column;align-items:center;gap:10px;",
                Children =
                {
                    new Span(_errorMessage) { Style = "font-size:12.5px;color:var(--danger);text-align:center;max-width:360px;" },
                    GlobalControls.Button(LocalizationText.Get("ui.093"), () => QueueRenderCurrentPage(force: true), "secondary", compact: true)
                }
            });
        }
        else if (_liveBitmap?.NativeBitmap is { } awBmp)
        {
            var rotate = _rotationDegrees != 0 ? $"transform:rotate({_rotationDegrees}deg);transition:transform 160ms ease;" : "";
            var widthCss = Math.Abs(_zoomFactor - 1.0) > 0.02
                ? $"width:{(int)Math.Round(_zoomFactor * 100)}%;max-width:none;"
                : "max-width:100%;";
            card.Children.Add(new Image
            {
                Source = ImageSource.FromBitmap(awBmp),
                Style = $"{widthCss}border-radius:6px;box-shadow:var(--shadow-sm);{rotate}"
            });
        }
        else
        {
            card.Children.Add(new Div
            {
                Style = "width:100%;min-height:220px;display:flex;align-items:center;justify-content:center;color:var(--text-muted);font-size:12.5px;border-radius:6px;background:var(--surface-muted);",
                Children = { new Span(_loading ? LocalizationText.Get("preview.loading") : "暂无可预览的页面") }
            });
        }

        return card;
    }

    private Node BuildStaticPageCard((int Page, byte[]? PngBytes, string? Error) item)
    {
        var (page, bytes, error) = item;
        var card = new Div { Class = "home-card-surface", Style = "align-items:center;width:100%;" };
        card.Children.Add(new Span($"第 {page + 1} 页") { Style = "font-size:11px;color:var(--text-muted);align-self:flex-start;" });
        if (error != null)
        {
            card.Children.Add(new Span($"渲染失败：{error}") { Style = "font-size:12px;color:var(--danger);padding:20px 8px;" });
        }
        else if (bytes is { Length: > 0 })
        {
            var cacheKey = $"preview:{Title}:{page}:{bytes.Length}:{ComputeQuickHash(bytes)}";
            var rotate = _rotationDegrees != 0 ? $"transform:rotate({_rotationDegrees}deg);transition:transform 160ms ease;" : "";
            var widthCss = Math.Abs(_zoomFactor - 1.0) > 0.02
                ? $"width:{(int)Math.Round(_zoomFactor * 100)}%;max-width:none;"
                : "max-width:100%;";
            card.Children.Add(new Image
            {
                Source = ImageSource.FromBytes(bytes, cacheKey),
                Style = $"{widthCss}border-radius:6px;box-shadow:var(--shadow-sm);{rotate}"
            });
        }
        else
        {
            card.Children.Add(new Div
            {
                Style = "width:100%;min-height:180px;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;color:var(--text-muted);font-size:12px;border-radius:6px;background:var(--surface-muted);",
                Children = { new Span("正在加载页面或页面内容为空…") }
            });
        }
        return card;
    }

    private static Div BuildPagerButton(string iconPath, string title, bool enabled, Action onClick)
    {
        var btn = new Div
        {
            Class = enabled ? "pagination-btn" : "pagination-btn disabled",
            TabIndex = enabled ? 0 : -1,
            OnClick = e =>
            {
                e.StopPropagation();
                if (enabled) onClick();
            }
        };
        btn.Attributes["title"] = title;
        if (!enabled) btn.Attributes["aria-disabled"] = "true";
        btn.Children.Add(FluentIcon.Create(iconPath, 13, "var(--text-secondary)"));
        return btn;
    }

    private void SetZoom(double next)
    {
        var clamped = Math.Clamp(next, 0.5, 4.0);
        if (Math.Abs(clamped - _zoomFactor) < 0.01) return;
        _zoomFactor = clamped;
        if (IsLiveMode) QueueRenderCurrentPage(force: false);
        else Invalidate();
    }

    private void GoToPage(int index)
    {
        if (TotalPages == 0) return;
        _currentPage = Math.Clamp(index, 0, TotalPages - 1);
        _jumpDraft = (_currentPage + 1).ToString();
        if (IsLiveMode) QueueRenderCurrentPage(force: false);
        else Invalidate();
    }

    private void CommitPageJump(int total)
    {
        if (int.TryParse(_jumpDraft.Trim(), out var parsed) && parsed >= 1 && parsed <= total)
            GoToPage(parsed - 1);
        else
        {
            _jumpDraft = (_currentPage + 1).ToString();
            Invalidate();
        }
    }

    private void OnViewportMeasured(float width, float height)
    {
        if (_disposed || !IsLiveMode || width <= 1f || height <= 1f) return;
        var pad = _compact ? 16.0 : 24.0;
        var nextW = Math.Max(1.0, width - pad);
        var nextH = Math.Max(1.0, height - pad);
        if (Math.Abs(nextW - _viewportW) < 2.0 && Math.Abs(nextH - _viewportH) < 2.0) return;

        _viewportW = nextW;
        _viewportH = nextH;

        var (qw, qh) = ComputeQuantizedTargetPixels();
        if (qw == _lastQuantizedW && qh == _lastQuantizedH) return;

        CancelResizeDebounce();
        var cts = new CancellationTokenSource();
        _resizeDebounceCts = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(180, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested && !_disposed)
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_disposed && IsMounted)
                            QueueRenderCurrentPage(force: false);
                    });
            }
            catch (OperationCanceledException) { }
        });
    }

    private void CancelResizeDebounce()
    {
        var cts = _resizeDebounceCts;
        _resizeDebounceCts = null;
        if (cts == null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    private (int W, int H) ComputeQuantizedTargetPixels()
    {
        var scaling = App.DesktopLifetime.MainWindow?.RenderScaling ?? 2.0;
        var fallbackW = _compact ? 360.0 : 960.0;
        var fallbackH = _compact ? 420.0 : 720.0;
        var baseW = _viewportW > 1.0 ? _viewportW : fallbackW;
        var baseH = _viewportH > 1.0 ? _viewportH : fallbackH;
        var rawW = (int)Math.Ceiling(Math.Max(baseW, 200.0) * scaling * Math.Min(_zoomFactor, 2.0));
        var rawH = (int)Math.Ceiling(Math.Max(baseH, 160.0) * scaling * Math.Min(_zoomFactor, 2.0));
        return (AwPreviewDiskCache.QuantizeDimension(rawW), AwPreviewDiskCache.QuantizeDimension(rawH));
    }

    private void QueueRenderCurrentPage(bool force)
    {
        if (_disposed || !IsLiveMode) return;
        var (qw, qh) = ComputeQuantizedTargetPixels();
        _lastQuantizedW = qw;
        _lastQuantizedH = qh;
        var memKey = new AwPreviewPageCacheKey(_currentPage, qw, qh);

        if (!force && _memoryCache!.TryGet(memKey, out var cached) && cached != null)
        {
            _errorMessage = null;
            _loading = false;
            _liveBitmap = cached;
            Invalidate();
            return;
        }

        _pendingRender = (_currentPage, qw, qh);
        if (!_renderInFlight)
            _ = DrainPendingRenderLoopAsync(force);
    }

    private async Task DrainPendingRenderLoopAsync(bool forceFirst)
    {
        _renderInFlight = true;
        var force = forceFirst;
        try
        {
            while (!_disposed && _pendingRender is { } job)
            {
                _pendingRender = null;
                var currentForce = force;
                force = false;
                await RenderSinglePageAsync(job.PageIndex, job.W, job.H, currentForce);
            }
        }
        finally
        {
            _renderInFlight = false;
        }
    }

    private async Task RenderSinglePageAsync(int pageIndex, int qw, int qh, bool force)
    {
        if (_disposed || !IsLiveMode) return;
        var seq = Interlocked.Increment(ref _renderSeq);
        var memKey = new AwPreviewPageCacheKey(pageIndex, qw, qh);
        var diskKey = AwPreviewDiskCache.ComputePageKey(
            _provider!.PluginId,
            _provider.PluginVersion,
            _resolvedPath!,
            _fileSize,
            _lastWriteUtcTicks,
            pageIndex,
            qw,
            qh);

        _errorMessage = null;
        _loading = true;
        if (IsMounted) Invalidate();

        try
        {
            if (!force)
            {
                var decoded = await AwPreviewImageLoader.LoadCachedAsync(
                    () => _diskCache!.GetPagePath(_provider.PluginId, diskKey, _resolvedPath!),
                    Math.Max(qw, qh),
                    CancellationToken.None);
                if (_disposed) { decoded?.Dispose(); return; }
                if (decoded != null)
                {
                    Dispatcher.UIThread.Post(() => ApplyRenderedBitmap(seq, memKey, pageIndex, decoded));
                    return;
                }
            }

            var scaling = App.DesktopLifetime.MainWindow?.RenderScaling ?? 2.0;
            var culture = LocalizationService.Current?.Culture.Name ?? "zh-CN";

            var loaded = await _pool!.RunAsync(_provider.PluginId, async (backend, _) =>
            {
                var file = backend.StageInput(_sessionId!, _resolvedPath!, _provider.MaxFileBytes);
                var req = new PluginPreviewRenderRequest(
                    _sessionId!,
                    _provider.ProviderId,
                    file,
                    pageIndex,
                    qw,
                    qh,
                    scaling,
                    $"/work/preview/{_sessionId}",
                    seq,
                    culture);
                var result = await backend.RenderAsync(req, PreviewLimits.PluginRenderTimeout, CancellationToken.None)
                    .ConfigureAwait(false);
                return await AwPreviewImageLoader.LoadContainedAsync(
                    backend.WorkDirectory,
                    _sessionId!,
                    result.Path,
                    Math.Max(qw, qh),
                    CancellationToken.None,
                    data => _diskCache!.PutPage(_provider.PluginId, diskKey, _resolvedPath!, data)).ConfigureAwait(false);
            });

            Dispatcher.UIThread.Post(() => ApplyRenderedBitmap(seq, memKey, pageIndex, loaded));
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || seq != Volatile.Read(ref _renderSeq)) return;
                _loading = false;
                _errorMessage = LocalizationText.Get("preview.plugin.page_failed", ex.Message);
                if (IsMounted) Invalidate();
            });
        }
    }

    private void ApplyRenderedBitmap(long seq, AwPreviewPageCacheKey memKey, int pageIndex, Bitmap bitmap)
    {
        if (_disposed)
        {
            bitmap.Dispose();
            return;
        }
        _memoryCache!.Put(memKey, bitmap);
        if (seq == Volatile.Read(ref _renderSeq) && pageIndex == _currentPage)
        {
            _loading = false;
            _errorMessage = null;
            _liveBitmap = bitmap;
            if (IsMounted) Invalidate();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelResizeDebounce();
        _pendingRender = null;
        _liveBitmap = null;
        _memoryCache?.Dispose();

        if (IsLiveMode && _sessionId != null)
        {
            var provider = _provider!;
            var pool = _pool!;
            var sessionId = _sessionId;
            _ = Task.Run(async () =>
            {
                try
                {
                    await pool.RunAsync(provider.PluginId, async (backend, _) =>
                    {
                        try
                        {
                            await backend.CloseAsync(
                                new PluginPreviewCloseRequest(sessionId, provider.ProviderId),
                                PreviewLimits.PluginCloseTimeout,
                                CancellationToken.None).ConfigureAwait(false);
                        }
                        finally { backend.CleanupSession(sessionId); }
                        return true;
                    }, CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            });
        }
    }

    private static ulong ComputeQuickHash(byte[] bytes)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offset;
        var step = bytes.Length <= 65536 ? 1 : Math.Max(1, bytes.Length / 4096);
        for (var i = 0; i < bytes.Length; i += step)
        {
            hash ^= bytes[i];
            hash *= prime;
        }
        var tailStart = Math.Max(0, bytes.Length - 64);
        for (var i = tailStart; i < bytes.Length; i++)
        {
            hash ^= bytes[i];
            hash *= prime;
        }
        return hash;
    }
}
