using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MacExplorer.Controls;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Preview;
using MacExplorer.Views;

namespace MacExplorer.Controls.PluginUi;

public sealed partial class PluginSurfaceRenderer
{
    private Control BuildImage(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var visual = new PluginVisualImage
        {
            Stretch = GetString(node, "fit", "contain") switch
            {
                "cover" => Stretch.UniformToFill,
                "fill" => Stretch.Fill,
                "none" => Stretch.None,
                _ => Stretch.Uniform
            },
            ShowCheckerboard = GetBool(node, "checkerboard", false),
            CornerRadiusValue = node.Style?.CornerRadius ?? GetDouble(node, "cornerRadius", 0),
            Opacity = Math.Clamp(node.Style?.Opacity ?? GetDouble(node, "opacity", 1.0), 0.0, 1.0),
            ClipLeft = GetDouble(node, "clipLeft", 0.0),
            ClipRight = GetDouble(node, "clipRight", 1.0)
        };

        bool adaptiveThumb = GetBool(node, "adaptiveThumbnail", false);
        string? currentPath = GetString(node, "path");
        string? currentUrl = GetString(node, "imageUrl");
        string? fallbackPath = GetString(node, "fallbackPath");
        string? diffPath = GetString(node, "blendDifferencePath");
        int generation = 0;
        CancellationTokenSource? activeLoad = null;

        void UpdateAdaptiveShape()
        {
            if (!adaptiveThumb || visual.Source is not Bitmap bmp || bmp.PixelSize.Height <= 0) return;
            var ratio = (double)bmp.PixelSize.Width / bmp.PixelSize.Height;
            bool isSquare = ratio >= 0.85 && ratio <= 1.15;
            visual.Width = isSquare ? 44 : 64;
            visual.Height = isSquare ? 44 : 48;
            visual.Stretch = isSquare ? Stretch.Uniform : Stretch.UniformToFill;
        }

        void CancelActiveLoad()
        {
            var cts = activeLoad;
            activeLoad = null;
            if (cts != null) { try { cts.Cancel(); } catch { } }
        }

        void ClearSource() => _bitmapCache.ClearVisual(visual);

        void LoadLocal(int expectedGen, string vpath)
        {
            var resolved = _resolveImagePath(vpath);
            if (resolved == null) { ClearSource(); return; }
            var key = "image::" + FileCacheIdentity(resolved);
            if (_bitmapCache.TryBind(visual, key)) { UpdateAdaptiveShape(); return; }
            ClearSource();
            var imageCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            activeLoad = imageCts;
            _ = LoadLocalImageAsync(expectedGen, key, resolved, imageCts);
        }

        void ReloadSource()
        {
            if (_disposed) return;
            if (!_active) { CancelActiveLoad(); ClearSource(); return; }
            var nextGen = Interlocked.Increment(ref generation);
            CancelActiveLoad();

            if (!string.IsNullOrEmpty(diffPath) && !string.IsNullOrEmpty(currentPath))
            {
                var realA = _resolveImagePath(currentPath);
                var realB = _resolveImagePath(diffPath);
                if (realA != null && realB != null)
                {
                    var diffKey = $"diff::{FileCacheIdentity(realA)}::{FileCacheIdentity(realB)}";
                    if (_bitmapCache.TryBind(visual, diffKey)) return;
                    ClearSource();
                    var loadCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                    activeLoad = loadCts;
                    _ = LoadDifferenceAsync(nextGen, diffKey, realA, realB, loadCts);
                    return;
                }
            }

            if (!string.IsNullOrWhiteSpace(currentPath))
            {
                LoadLocal(nextGen, currentPath);
                return;
            }

            if (!string.IsNullOrWhiteSpace(currentUrl))
            {
                if (!_allowNetworkImages || !PluginRemoteImageLoader.IsAllowedUrl(currentUrl))
                {
                    System.Diagnostics.Debug.WriteLine($"PluginSurfaceRenderer: blocked imageUrl '{currentUrl}' (network permission={_allowNetworkImages}).");
                    if (!string.IsNullOrWhiteSpace(fallbackPath)) LoadLocal(nextGen, fallbackPath);
                    else ClearSource();
                    return;
                }
                var urlKey = "url::" + currentUrl.Trim();
                if (_bitmapCache.TryBind(visual, urlKey)) { UpdateAdaptiveShape(); return; }
                ClearSource();
                var urlCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                activeLoad = urlCts;
                _ = LoadRemoteImageAsync(nextGen, urlKey, currentUrl.Trim(), urlCts);
                return;
            }

            ClearSource();
        }

        async Task LoadLocalImageAsync(int expectedGen, string key, string resolved, CancellationTokenSource cts)
        {
            bool entered = false;
            try
            {
                await _imageLoadGate.WaitAsync(cts.Token);
                entered = true;
                var bytes = await BoundedImageDecoder.ReadSourceAsync(resolved, cts.Token);
                if (bytes == null) return;
                int maxEdge = adaptiveThumb ? 128 : MaxSurfaceImageEdge;
                var bmp = await Task.Run(() => BoundedImageDecoder.Decode(bytes, maxEdge, cts.Token), cts.Token);
                if (bmp == null) return;
                if (_disposed || !_active || cts.IsCancellationRequested || expectedGen != Volatile.Read(ref generation))
                { bmp.Dispose(); return; }
                if (_bitmapCache.BindOrAdd(visual, key, bmp)) UpdateAdaptiveShape();
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                if (entered) _imageLoadGate.Release();
                if (ReferenceEquals(activeLoad, cts)) activeLoad = null;
                cts.Dispose();
            }
        }

        async Task LoadRemoteImageAsync(int expectedGen, string key, string url, CancellationTokenSource cts)
        {
            try
            {
                int maxEdge = adaptiveThumb ? 256 : MaxSurfaceImageEdge;
                var bmp = await PluginRemoteImageLoader.LoadAsync(url, maxEdge, cts.Token);
                if (bmp == null)
                {
                    if (!_disposed && _active && !cts.IsCancellationRequested && expectedGen == Volatile.Read(ref generation) && !string.IsNullOrWhiteSpace(fallbackPath))
                        RunOnUi(() => LoadLocal(expectedGen, fallbackPath));
                    return;
                }
                if (_disposed || !_active || cts.IsCancellationRequested || expectedGen != Volatile.Read(ref generation))
                { bmp.Dispose(); return; }
                RunOnUi(() => { if (_bitmapCache.BindOrAdd(visual, key, bmp)) UpdateAdaptiveShape(); });
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                if (ReferenceEquals(activeLoad, cts)) activeLoad = null;
                cts.Dispose();
            }
        }

        async Task LoadDifferenceAsync(int expectedGen, string key, string realA, string realB, CancellationTokenSource cts)
        {
            bool entered = false;
            try
            {
                await _imageLoadGate.WaitAsync(cts.Token);
                entered = true;
                var diffBmp = await PluginVisualImage.CreateDifferenceBitmapAsync(realA, realB, token: cts.Token);
                if (diffBmp == null) return;
                if (_disposed || !_active || cts.IsCancellationRequested || expectedGen != Volatile.Read(ref generation))
                { diffBmp.Dispose(); return; }
                _bitmapCache.BindOrAdd(visual, key, diffBmp);
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                if (entered) _imageLoadGate.Release();
                if (ReferenceEquals(activeLoad, cts)) activeLoad = null;
                cts.Dispose();
            }
        }

        void SuspendSource() { generation++; CancelActiveLoad(); ClearSource(); }
        scope.AddLifecycle(SuspendSource, ReloadSource);
        scope.Add(new DisposableAction(SuspendSource));

        // Initial bound values before first load
        if (TryGetBinding(node, "path", out var initPathBind) && initPathBind != null)
            currentPath = _model.EvaluateV2String(initPathBind, currentPath ?? "", bindingScope);
        if (TryGetBinding(node, "imageUrl", out var initUrlBind) && initUrlBind != null)
            currentUrl = _model.EvaluateV2String(initUrlBind, currentUrl ?? "", bindingScope);
        if (TryGetBinding(node, "blendDifferencePath", out var initDiffBind) && initDiffBind != null)
            diffPath = _model.EvaluateV2String(initDiffBind, diffPath ?? "", bindingScope);

        ReloadSource();

        bool? explicitPercent = TryGetBool(node, "percent");
        bool opacityPercent = explicitPercent ?? false;
        bool clipLeftPercent = explicitPercent ?? false;
        bool clipRightPercent = explicitPercent ?? false;
        double ToFraction(double v, ref bool isPercent)
        {
            if (explicitPercent.HasValue) return Math.Clamp(explicitPercent.Value ? v / 100.0 : v, 0.0, 1.0);
            if (v > 1.0) isPercent = true;
            return Math.Clamp(isPercent ? v / 100.0 : v, 0.0, 1.0);
        }

        BindString(node, "path", scope, bindingScope, p => { currentPath = p; ReloadSource(); });
        BindString(node, "imageUrl", scope, bindingScope, u => { currentUrl = u; ReloadSource(); });
        BindString(node, "blendDifferencePath", scope, bindingScope, p => { diffPath = p; ReloadSource(); });
        BindDouble(node, "opacity", scope, bindingScope, v => visual.Opacity = ToFraction(v, ref opacityPercent));
        BindDouble(node, "clipLeft", scope, bindingScope, v => visual.ClipLeft = ToFraction(v, ref clipLeftPercent));
        BindDouble(node, "clipRight", scope, bindingScope, v => visual.ClipRight = ToFraction(v, ref clipRightPercent));
        BindBool(node, "checkerboard", scope, bindingScope, v => visual.ShowCheckerboard = v);

        if (HasBinding(node, "flicker") || GetBool(node, "flicker", false))
        {
            int intervalMs = Math.Clamp((int)GetDouble(node, "flickerMs", 450), 150, 2000);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(intervalMs) };
            bool phase = true;
            bool requested = false;
            timer.Tick += (_, _) => { phase = !phase; visual.Opacity = phase ? 1.0 : 0.0; };
            scope.Add(new DisposableAction(() => timer.Stop()));

            void SetFlicker(bool active)
            {
                requested = active;
                if (active) { phase = true; visual.Opacity = 1.0; if (_active) timer.Start(); else timer.Stop(); }
                else
                {
                    timer.Stop();
                    if (TryGetBinding(node, "opacity", out var opBind) && opBind != null)
                        visual.Opacity = ToFraction(_model.EvaluateV2Double(opBind, opacityPercent ? 100.0 : 1.0, bindingScope), ref opacityPercent);
                    else
                        visual.Opacity = Math.Clamp(GetDouble(node, "opacity", 1.0), 0.0, 1.0);
                }
            }

            SetFlicker(TryGetBinding(node, "flicker", out var flBind) && flBind != null
                ? _model.EvaluateV2Bool(flBind, bindingScope)
                : GetBool(node, "flicker", false));
            BindBool(node, "flicker", scope, bindingScope, SetFlicker);
            scope.AddLifecycle(() => timer.Stop(), () => { if (requested) { phase = true; visual.Opacity = 1.0; timer.Start(); } });
        }

        return visual;
    }

    private Control BuildCanvas(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var canvas = new PluginLiveCanvas(_resolveImagePath);
        int width = TryGetInt(node, "width", out var cw) ? cw : (TryGetInt(node, "canvasWidth", out var caw) ? caw : 800);
        int height = TryGetInt(node, "height", out var ch) ? ch : (TryGetInt(node, "canvasHeight", out var cah) ? cah : 600);
        string bg = GetString(node, "backgroundColor", "#FFFFFFFF");
        string fit = GetString(node, "fit", "contain");
        bool checker = GetBool(node, "checkerboard", false);
        canvas.Configure(width, height, bg, fit, checker);

        JsonElement[] ResolveLayers()
        {
            if (TryGetBinding(node, "layers", out var lb) && lb != null && _model.EvaluateV2Element(lb, bindingScope) is { ValueKind: JsonValueKind.Array } boundArr)
                return ResolveLayerTemplates(boundArr.EnumerateArray().ToArray(), bindingScope);
            if (node.Props != null && node.Props.TryGetValue("layers", out var propArr) && propArr.ValueKind == JsonValueKind.Array)
                return ResolveLayerTemplates(propArr.EnumerateArray().ToArray(), bindingScope);
            return [];
        }

        canvas.SetLayers(ResolveLayers());
        scope.Add(canvas);

        // Subscribe to any dynamic binding or expr referenced inside `layers` JSON (`{ "$bind": ... }` or `{ "$expr": ... }`).
        if (node.Props != null && node.Props.TryGetValue("layers", out var layersEl))
        {
            var deps = new HashSet<string>(StringComparer.Ordinal);
            CollectLayerDeps(layersEl, deps);
            foreach (var dep in deps)
                scope.Add(_model.Subscribe(dep, _ => RunOnUi(() => canvas.SetLayers(ResolveLayers()))));
        }
        BindString(node, "backgroundColor", scope, bindingScope, nextBg => { bg = nextBg; canvas.Configure(width, height, bg, fit, checker); });
        BindBool(node, "checkerboard", scope, bindingScope, c => { checker = c; canvas.Configure(width, height, bg, fit, checker); });
        if (TryGetBinding(node, "layers", out var layersBind) && layersBind != null)
            SubscribeBinding(layersBind, scope, () => canvas.SetLayers(ResolveLayers()));

        // Support direct pointer drag watermark positioning (zero Wasm round-trip).
        var bindX = GetBindingPath(node, "pointerX") ?? GetString(node, "bindX");
        var bindY = GetBindingPath(node, "pointerY") ?? GetString(node, "bindY");
        canvas.PointerNormalized += (nx, ny, isDrag) =>
        {
            if (!string.IsNullOrEmpty(bindX)) _model.TrySetDouble(bindX, Math.Round(nx, 4));
            if (!string.IsNullOrEmpty(bindY)) _model.TrySetDouble(bindY, Math.Round(ny, 4));
            var eventName = isDrag ? "pointerDrag" : "pointerDown";
            var extra = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["x"] = JsonSerializer.SerializeToElement(Math.Round(nx, 4), PluginJsonContext.Default.Double),
                ["y"] = JsonSerializer.SerializeToElement(Math.Round(ny, 4), PluginJsonContext.Default.Double)
            };
            FireEvent(node, eventName, extraPayload: extra, bindingScope: bindingScope);
        };

        return WrapOptionalContainer(canvas, node, scope, bindingScope);
    }

    private JsonElement[] ResolveLayerTemplates(JsonElement[] rawLayers, PluginBindingScope? bindingScope)
    {
        var result = new JsonElement[rawLayers.Length];
        for (int i = 0; i < rawLayers.Length; i++)
            result[i] = ResolveJsonTemplate(rawLayers[i], bindingScope);
        return result;
    }

    private JsonElement ResolveJsonTemplate(JsonElement el, PluginBindingScope? bindingScope)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("$bind", out var bindEl) && bindEl.ValueKind == JsonValueKind.String)
                return _model.Get(bindEl.GetString()!, bindingScope) ?? el;
            if (el.TryGetProperty("$expr", out var exprEl) && exprEl.ValueKind == JsonValueKind.String &&
                PluginSafeExpression.TryCompile(exprEl.GetString(), out var compiled) && compiled != null)
                return compiled.Evaluate(p => _model.Get(p, bindingScope)) ?? el;

            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                foreach (var prop in el.EnumerateObject())
                {
                    w.WritePropertyName(prop.Name);
                    ResolveJsonTemplate(prop.Value, bindingScope).WriteTo(w);
                }
                w.WriteEndObject();
            }
            using var doc = JsonDocument.Parse(ms.ToArray());
            return doc.RootElement.Clone();
        }
        if (el.ValueKind == JsonValueKind.Array)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartArray();
                foreach (var item in el.EnumerateArray())
                    ResolveJsonTemplate(item, bindingScope).WriteTo(w);
                w.WriteEndArray();
            }
            using var doc = JsonDocument.Parse(ms.ToArray());
            return doc.RootElement.Clone();
        }
        return el.Clone();
    }

    private static void CollectLayerDeps(JsonElement el, HashSet<string> deps)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("$bind", out var b) && b.ValueKind == JsonValueKind.String)
            {
                var p = b.GetString()!;
                if (!p.StartsWith('$')) deps.Add(p.Split(['.', '['])[0]);
                return;
            }
            if (el.TryGetProperty("$expr", out var ex) && ex.ValueKind == JsonValueKind.String &&
                PluginSafeExpression.TryCompile(ex.GetString(), out var compiled) && compiled != null)
            {
                foreach (var d in compiled.Dependencies)
                    if (!d.StartsWith('$')) deps.Add(d.Split(['.', '['])[0]);
                return;
            }
            foreach (var prop in el.EnumerateObject()) CollectLayerDeps(prop.Value, deps);
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray()) CollectLayerDeps(item, deps);
        }
    }

    private Control BuildZoomViewport(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var vp = new PluginZoomViewport(GetDouble(node, "minZoom", 0.2), GetDouble(node, "maxZoom", 16.0));
        if (node.Children is { Length: 1 })
            vp.ViewportChild = RenderNode(node.Children[0], scope, bindingScope, vp);
        else if (node.Children is { Length: > 1 })
        {
            var overlay = new Panel();
            foreach (var c in node.Children) overlay.Children.Add(RenderNode(c, scope, bindingScope, overlay));
            vp.ViewportChild = overlay;
        }

        var zoomKey = GetBindingPath(node, "zoom");
        bool syncing = false;
        vp.ZoomChanged += z =>
        {
            if (syncing || zoomKey == null) return;
            syncing = true;
            try { _model.TrySetDouble(zoomKey, Math.Round(z * 100.0)); }
            finally { syncing = false; }
        };

        if (zoomKey != null)
        {
            BindDouble(node, "zoom", scope, bindingScope, v =>
            {
                if (syncing) return;
                double factor = v > 16.0 ? v / 100.0 : v;
                vp.SetZoom(factor, resetOffsetIfOne: true);
            });
        }
        if (GetBindingPath(node, "resetSeq") is { } resetKey)
            scope.Add(_model.Subscribe(resetKey, _ => RunOnUi(vp.ResetView)));

        return vp;
    }

    private Control BuildCompareSlider(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        bool asPercent = GetBool(node, "percent", true);
        var handle = new PluginCurtainHandle
        {
            Vertical = !string.Equals(GetString(node, "orientation"), "horizontal", StringComparison.OrdinalIgnoreCase),
            Split = NormalizeFraction(GetDouble(node, "value", asPercent ? 50.0 : 0.5), asPercent)
        };

        var boundKey = GetBindingPath(node, "value");
        if (TryGetBinding(node, "value", out var vb) && vb != null)
            handle.Split = NormalizeFraction(_model.EvaluateV2Double(vb, asPercent ? 50.0 : 0.5, bindingScope), asPercent);

        bool syncing = false;
        handle.SplitChanged += frac =>
        {
            if (syncing || boundKey == null) return;
            syncing = true;
            try { _model.TrySetDouble(boundKey, asPercent ? Math.Round(frac * 1000.0) / 10.0 : frac); }
            finally { syncing = false; }
        };

        if (boundKey != null)
            BindDouble(node, "value", scope, bindingScope, v => { if (!syncing) handle.Split = NormalizeFraction(v, asPercent); });

        return handle;
    }

    private Control BuildDiffViewer(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var diffView = new DiffPreviewView();
        var emptyBlock = new TextBlock
        {
            Text = GetString(node, "emptyText", "选择一个变更文件以查看差异"),
            Classes = { "settings-description" },
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var host = new Panel { Children = { diffView, emptyBlock } };

        string currentText = GetString(node, "text", "");
        bool unified = GetBool(node, "unified", false);
        if (TryGetBinding(node, "text", out var tb) && tb != null) currentText = _model.EvaluateV2String(tb, currentText, bindingScope);
        if (TryGetBinding(node, "unified", out var ub) && ub != null) unified = _model.EvaluateV2Bool(ub, bindingScope);

        void UpdateDiff()
        {
            if (string.IsNullOrWhiteSpace(currentText)) { diffView.IsVisible = false; emptyBlock.IsVisible = true; return; }
            diffView.IsVisible = true;
            emptyBlock.IsVisible = false;
            diffView.SetGitDocument(DiffPreviewDocument.Parse(currentText), unified);
        }

        UpdateDiff();
        BindString(node, "text", scope, bindingScope, t => { currentText = t; UpdateDiff(); });
        BindBool(node, "unified", scope, bindingScope, u => { unified = u; UpdateDiff(); });
        return host;
    }

    private Control BuildMarkdown(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var viewer = new MarkdownPreviewView();
        string basePath = GetString(node, "basePath", "");
        string text = GetString(node, "text", "");
        if (TryGetBinding(node, "text", out var tb) && tb != null)
            text = _model.EvaluateV2String(tb, text, bindingScope);
        viewer.SetDocument(text, basePath);
        BindString(node, "text", scope, bindingScope, t => viewer.SetDocument(t, basePath));
        scope.Add(new DisposableAction(viewer.Clear));
        return WrapOptionalContainer(viewer, node, scope, bindingScope);
    }

    private Control BuildCodeBlock(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        string text = GetString(node, "text", "");
        if (TryGetBinding(node, "text", out var tb) && tb != null)
            text = _model.EvaluateV2String(tb, text, bindingScope);
        string language = GetString(node, "language", "");
        bool showCopy = GetBool(node, "copyable", true);

        var codeText = new SelectableTextBlock
        {
            Text = text,
            FontFamily = new FontFamily("Menlo, SF Mono, Consolas, monospace"),
            FontSize = Math.Clamp(node.Style?.FontSize ?? GetDouble(node, "fontSize", 11.5), 9, 24),
            TextWrapping = GetBool(node, "wrap", true) ? TextWrapping.Wrap : TextWrapping.NoWrap
        };
        scope.Add(codeText.Bind(TextBlock.ForegroundProperty, codeText.GetResourceObservable("TextPrimaryBrush")));
        BindString(node, "text", scope, bindingScope, t => codeText.Text = t);

        var scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = GetBool(node, "wrap", true) ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto,
            Padding = new Thickness(12, 8),
            Content = codeText
        };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(10, 4, 6, 4) };
        if (!string.IsNullOrEmpty(language))
        {
            var langTb = new TextBlock { Text = language, FontSize = 11, FontFamily = new FontFamily("Menlo, SF Mono, Consolas, monospace"), VerticalAlignment = VerticalAlignment.Center };
            scope.Add(langTb.Bind(TextBlock.ForegroundProperty, langTb.GetResourceObservable("TextMutedBrush")));
            Grid.SetColumn(langTb, 0);
            header.Children.Add(langTb);
        }
        if (showCopy)
        {
            var copyIcon = new PathIcon { Data = Geometry.Parse(PluginIconCatalog.Resolve("copy")), Width = 12, Height = 12 };
            var copyBtn = new AppButton
            {
                Classes = { "ghost", "compact", "icon-action", "small" },
                Content = copyIcon
            };
            ToolTip.SetTip(copyBtn, "复制代码");
            DispatcherTimer? resetTimer = null;
            copyBtn.Click += (_, _) =>
            {
                _onCopyText?.Invoke(codeText.Text ?? "");
                copyIcon.Data = Geometry.Parse(PluginIconCatalog.Resolve("check"));
                ToolTip.SetTip(copyBtn, "已复制");
                resetTimer?.Stop();
                resetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
                resetTimer.Tick += (_, _) =>
                {
                    resetTimer?.Stop();
                    copyIcon.Data = Geometry.Parse(PluginIconCatalog.Resolve("copy"));
                    ToolTip.SetTip(copyBtn, "复制代码");
                };
                resetTimer.Start();
            };
            scope.Add(new DisposableAction(() => resetTimer?.Stop()));
            Grid.SetColumn(copyBtn, 1);
            header.Children.Add(copyBtn);
        }

        var container = new Grid { RowDefinitions = new RowDefinitions(showCopy || !string.IsNullOrEmpty(language) ? "Auto,*" : "*") };
        if (showCopy || !string.IsNullOrEmpty(language))
        {
            var headerBorder = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = header };
            scope.Add(headerBorder.Bind(Border.BorderBrushProperty, headerBorder.GetResourceObservable("WorkspaceDividerBrush")));
            Grid.SetRow(headerBorder, 0);
            Grid.SetRow(scroller, 1);
            container.Children.Add(headerBorder);
            container.Children.Add(scroller);
        }
        else
        {
            container.Children.Add(scroller);
        }

        var card = new Border
        {
            Classes = { "settings-group" },
            Padding = new Thickness(0),
            ClipToBounds = true,
            Child = container
        };
        return card;
    }
}
