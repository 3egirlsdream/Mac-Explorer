using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Plugins.Capabilities;
using MacExplorer.Services.Preview;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Controls.PluginUi;

public sealed partial class PluginSurfaceRenderer
{
    private const int MaxDiffRenderLines = 5000;

    private Node BuildImage(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var stretchMode = GetString(node, "fit", "contain").ToLowerInvariant() switch
        {
            "cover" or "uniformtofill" => "cover",
            "fill" => "fill",
            "none" => "none",
            _ => "contain"
        };

        var visual = new PluginVisualImage
        {
            Stretch = stretchMode,
            ShowCheckerboard = ResolveBool(node, "checkerboard", bindingScope, false),
            CornerRadiusValue = node.Style?.CornerRadius ?? GetDouble(node, "cornerRadius", 0),
            OpacityValue = Math.Clamp(node.Style?.Opacity ?? GetDouble(node, "opacity", 1.0), 0.0, 1.0),
            ClipLeft = GetDouble(node, "clipLeft", 0.0),
            ClipRight = GetDouble(node, "clipRight", 1.0),
            WidthPx = node.Style?.Width ?? (TryGetDouble(node, "width", out var pw) ? pw : null),
            HeightPx = node.Style?.Height ?? (TryGetDouble(node, "height", out var ph) ? ph : null)
        };

        var adaptiveThumb = GetBool(node, "adaptiveThumbnail", false);
        var currentPath = ResolveString(node, "path", bindingScope);
        if (string.IsNullOrEmpty(currentPath)) currentPath = ResolveString(node, "src", bindingScope);
        var currentUrl = ResolveString(node, "imageUrl", bindingScope);
        var fallbackPath = GetString(node, "fallbackPath", "");
        var diffPath = ResolveString(node, "blendDifferencePath", bindingScope);

        var generation = 0;
        CancellationTokenSource? activeLoad = null;

        void UpdateAdaptiveShape()
        {
            if (!adaptiveThumb || visual.Source is not { Height: > 0 } bmp) return;
            var ratio = (double)bmp.Width / bmp.Height;
            var isSquare = ratio >= 0.85 && ratio <= 1.15;
            visual.WidthPx = isSquare ? 44 : 64;
            visual.HeightPx = isSquare ? 44 : 48;
            visual.Stretch = isSquare ? "contain" : "cover";
        }

        void CancelActiveLoad()
        {
            var cts = Interlocked.Exchange(ref activeLoad, null);
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
        }

        void ClearSource()
        {
            visual.ImageSourceOverride = null;
            _bitmapCache.ClearVisual(visual);
        }

        void LoadLocal(int expectedGen, string vpath)
        {
            if (vpath.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var dataKey = "data::" + vpath.GetHashCode(StringComparison.Ordinal);
                if (_bitmapCache.TryBind(visual, dataKey)) { UpdateAdaptiveShape(); return; }
                var dataCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                activeLoad = dataCts;
                _ = LoadLocalImageAsync(expectedGen, dataKey, vpath, dataCts);
                return;
            }

            var resolved = _resolveImagePath(vpath);
            if (string.IsNullOrEmpty(resolved))
            {
                ClearSource();
                return;
            }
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
            if (!_active)
            {
                CancelActiveLoad();
                ClearSource();
                return;
            }
            var nextGen = Interlocked.Increment(ref generation);
            CancelActiveLoad();

            if (!string.IsNullOrEmpty(diffPath) && !string.IsNullOrEmpty(currentPath))
            {
                var realA = _resolveImagePath(currentPath);
                var realB = _resolveImagePath(diffPath);
                if (!string.IsNullOrEmpty(realA) && !string.IsNullOrEmpty(realB))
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
                var trimmed = currentUrl.Trim();
                var urlKey = "url::" + trimmed;
                if (_bitmapCache.TryBind(visual, urlKey)) { UpdateAdaptiveShape(); return; }
                ClearSource();
                var urlCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                activeLoad = urlCts;
                _ = LoadRemoteImageAsync(nextGen, urlKey, trimmed, urlCts);
                return;
            }

            ClearSource();
        }

        async Task LoadLocalImageAsync(int expectedGen, string key, string resolved, CancellationTokenSource cts)
        {
            var entered = false;
            try
            {
                await _imageLoadGate.WaitAsync(cts.Token).ConfigureAwait(false);
                entered = true;
                var maxEdge = adaptiveThumb ? 128 : MaxSurfaceImageEdge;
                using var sk = await Task.Run(() => BoundedImageDecoder.DecodeSkiaSource(resolved, maxEdge, cts.Token), cts.Token).ConfigureAwait(false);
                var bmp = PluginVisualImage.CopySkToAwBitmap(sk);
                if (bmp == null)
                {
                    if (resolved.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        var comma = resolved.IndexOf(',');
                        if (comma > 0)
                        {
                            try
                            {
                                var bytes = Convert.FromBase64String(resolved[(comma + 1)..]);
                                RunOnUi(() =>
                                {
                                    if (!_disposed && _active && !cts.IsCancellationRequested && expectedGen == Volatile.Read(ref generation))
                                        visual.ImageSourceOverride = ImageSource.FromBytes(bytes, key);
                                });
                            }
                            catch { }
                        }
                    }
                    return;
                }
                if (_disposed || !_active || cts.IsCancellationRequested || expectedGen != Volatile.Read(ref generation))
                {
                    bmp.Dispose();
                    return;
                }
                RunOnUi(() =>
                {
                    if (_disposed || !_active || expectedGen != Volatile.Read(ref generation))
                    {
                        bmp.Dispose();
                        return;
                    }
                    if (_bitmapCache.BindOrAdd(visual, key, bmp))
                        UpdateAdaptiveShape();
                });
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
                var maxEdge = adaptiveThumb ? 256 : MaxSurfaceImageEdge;
                var bmp = await PluginRemoteImageLoader.LoadAsync(url, maxEdge, cts.Token).ConfigureAwait(false);
                if (bmp == null)
                {
                    if (!_disposed && _active && !cts.IsCancellationRequested && expectedGen == Volatile.Read(ref generation) && !string.IsNullOrWhiteSpace(fallbackPath))
                        RunOnUi(() => LoadLocal(expectedGen, fallbackPath));
                    return;
                }
                if (_disposed || !_active || cts.IsCancellationRequested || expectedGen != Volatile.Read(ref generation))
                {
                    bmp.Dispose();
                    return;
                }
                RunOnUi(() =>
                {
                    if (_disposed || !_active || expectedGen != Volatile.Read(ref generation))
                    {
                        bmp.Dispose();
                        return;
                    }
                    if (_bitmapCache.BindOrAdd(visual, key, bmp))
                        UpdateAdaptiveShape();
                });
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
            var entered = false;
            try
            {
                await _imageLoadGate.WaitAsync(cts.Token).ConfigureAwait(false);
                entered = true;
                var diffBmp = await PluginVisualImage.CreateDifferenceBitmapAsync(realA, realB, token: cts.Token).ConfigureAwait(false);
                if (diffBmp == null) return;
                if (_disposed || !_active || cts.IsCancellationRequested || expectedGen != Volatile.Read(ref generation))
                {
                    diffBmp.Dispose();
                    return;
                }
                RunOnUi(() =>
                {
                    if (_disposed || !_active || expectedGen != Volatile.Read(ref generation))
                    {
                        diffBmp.Dispose();
                        return;
                    }
                    _bitmapCache.BindOrAdd(visual, key, diffBmp);
                });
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

        void SuspendSource()
        {
            Interlocked.Increment(ref generation);
            CancelActiveLoad();
            ClearSource();
        }
        scope.AddLifecycle(SuspendSource, ReloadSource);
        scope.Add(new DisposableAction(SuspendSource));

        // Apply percent-or-fraction normalized opacity / clipLeft / clipRight
        var explicitPercent = TryGetBool(node, "percent");
        var opacityPercent = explicitPercent ?? false;
        var clipLeftPercent = explicitPercent ?? false;
        var clipRightPercent = explicitPercent ?? false;
        double ToFraction(double v, ref bool isPercent)
        {
            if (explicitPercent.HasValue) return Math.Clamp(explicitPercent.Value ? v / 100.0 : v, 0.0, 1.0);
            if (v > 1.0) isPercent = true;
            return Math.Clamp(isPercent ? v / 100.0 : v, 0.0, 1.0);
        }

        if (HasBinding(node, "opacity"))
            visual.OpacityValue = ToFraction(ResolveDouble(node, "opacity", bindingScope, 1.0), ref opacityPercent);
        if (HasBinding(node, "clipLeft"))
            visual.ClipLeft = ToFraction(ResolveDouble(node, "clipLeft", bindingScope, 0.0), ref clipLeftPercent);
        if (HasBinding(node, "clipRight"))
            visual.ClipRight = ToFraction(ResolveDouble(node, "clipRight", bindingScope, 1.0), ref clipRightPercent);

        ReloadSource();

        // Reactive subscriptions
        if (TryGetBinding(node, "path", out var pathBind) && pathBind != null)
            SubscribeBinding(pathBind, scope, () => RunOnUi(() => { currentPath = _model.EvaluateV2String(pathBind, "", bindingScope); ReloadSource(); }));
        if (TryGetBinding(node, "src", out var srcBind) && srcBind != null)
            SubscribeBinding(srcBind, scope, () => RunOnUi(() => { currentPath = _model.EvaluateV2String(srcBind, "", bindingScope); ReloadSource(); }));
        if (TryGetBinding(node, "imageUrl", out var urlBind) && urlBind != null)
            SubscribeBinding(urlBind, scope, () => RunOnUi(() => { currentUrl = _model.EvaluateV2String(urlBind, "", bindingScope); ReloadSource(); }));
        if (TryGetBinding(node, "blendDifferencePath", out var diffBind) && diffBind != null)
            SubscribeBinding(diffBind, scope, () => RunOnUi(() => { diffPath = _model.EvaluateV2String(diffBind, "", bindingScope); ReloadSource(); }));
        if (TryGetBinding(node, "opacity", out var opBind) && opBind != null)
            SubscribeBinding(opBind, scope, () => RunOnUi(() => visual.OpacityValue = ToFraction(_model.EvaluateV2Double(opBind, opacityPercent ? 100.0 : 1.0, bindingScope), ref opacityPercent)));
        if (TryGetBinding(node, "clipLeft", out var clBind) && clBind != null)
            SubscribeBinding(clBind, scope, () => RunOnUi(() => visual.ClipLeft = ToFraction(_model.EvaluateV2Double(clBind, 0.0, bindingScope), ref clipLeftPercent)));
        if (TryGetBinding(node, "clipRight", out var crBind) && crBind != null)
            SubscribeBinding(crBind, scope, () => RunOnUi(() => visual.ClipRight = ToFraction(_model.EvaluateV2Double(crBind, 1.0, bindingScope), ref clipRightPercent)));
        if (TryGetBinding(node, "checkerboard", out var chkBind) && chkBind != null)
            SubscribeBinding(chkBind, scope, () => RunOnUi(() => visual.ShowCheckerboard = _model.EvaluateV2Bool(chkBind, bindingScope)));

        if (HasBinding(node, "flicker") || GetBool(node, "flicker", false))
        {
            var intervalMs = Math.Clamp((int)GetDouble(node, "flickerMs", 450), 150, 2000);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(intervalMs) };
            var phase = true;
            var requested = false;
            timer.Tick += (_, _) => { phase = !phase; visual.OpacityValue = phase ? 1.0 : 0.0; };
            scope.Add(new DisposableAction(() => timer.Stop()));

            void SetFlicker(bool active)
            {
                requested = active;
                if (active)
                {
                    phase = true;
                    visual.OpacityValue = 1.0;
                    if (_active) timer.Start(); else timer.Stop();
                }
                else
                {
                    timer.Stop();
                    if (TryGetBinding(node, "opacity", out var fopBind) && fopBind != null)
                        visual.OpacityValue = ToFraction(_model.EvaluateV2Double(fopBind, opacityPercent ? 100.0 : 1.0, bindingScope), ref opacityPercent);
                    else
                        visual.OpacityValue = Math.Clamp(GetDouble(node, "opacity", 1.0), 0.0, 1.0);
                }
            }

            SetFlicker(ResolveBool(node, "flicker", bindingScope, false));
            if (TryGetBinding(node, "flicker", out var flBind) && flBind != null)
                SubscribeBinding(flBind, scope, () => RunOnUi(() => SetFlicker(_model.EvaluateV2Bool(flBind, bindingScope))));
            scope.AddLifecycle(() => timer.Stop(), () => { if (requested) { phase = true; visual.OpacityValue = 1.0; timer.Start(); } });
        }

        return visual;
    }

    private void PruneUnusedLiveCanvases()
    {
        if (_liveCanvases.Count == _usedCanvasKeys.Count) return;
        List<string>? stale = null;
        foreach (var key in _liveCanvases.Keys)
        {
            if (!_usedCanvasKeys.Contains(key))
                (stale ??= []).Add(key);
        }
        if (stale == null) return;
        foreach (var key in stale)
        {
            if (_liveCanvases.Remove(key, out var canvas))
                canvas.Dispose();
        }
    }

    private Node BuildCanvas(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var canvasKey = StableNodeKey(node, "canvas", bindingScope);
        _usedCanvasKeys.Add(canvasKey);
        if (!_liveCanvases.TryGetValue(canvasKey, out var canvas))
        {
            canvas = new PluginLiveCanvas(_resolveImagePath) { Key = canvasKey };
            _liveCanvases[canvasKey] = canvas;
        }
        else
        {
            canvas.ClearPointerListeners();
        }
        var width = TryGetInt(node, "width", out var cw) ? cw : (TryGetInt(node, "canvasWidth", out var caw) ? caw : 800);
        var height = TryGetInt(node, "height", out var ch) ? ch : (TryGetInt(node, "canvasHeight", out var cah) ? cah : 600);
        var bg = ResolveString(node, "backgroundColor", bindingScope) ?? "#FFFFFFFF";
        var fit = GetString(node, "fit", "contain");
        var checker = ResolveBool(node, "checkerboard", bindingScope, false);
        canvas.Configure(width, height, bg, fit, checker);

        JsonElement[] ResolveLayers()
        {
            if (TryGetBinding(node, "layers", out var lb) && lb != null && _model.EvaluateV2Element(lb, bindingScope) is { ValueKind: JsonValueKind.Array } boundArr)
                return ResolveLayerTemplates(boundArr.EnumerateArray().ToArray(), bindingScope);
            if (node.Props != null && node.Props.TryGetValue("layers", out var propArr) && propArr.ValueKind == JsonValueKind.Array)
                return ResolveLayerTemplates(propArr.EnumerateArray().ToArray(), bindingScope);
            return [];
        }

        var initialLayers = ResolveLayers();
        var hasGrow = node.Style?.FlexGrow is > 0 || (TryGetDouble(node, "flexGrow", out var cfg) && cfg > 0);
        canvas.RequestedWidth = node.Style?.Width is > 0 ? (float)node.Style.Width.Value : 0f;
        canvas.RequestedHeight = node.Style?.Height is > 0 ? (float)node.Style.Height.Value : 0f;
        canvas.FallbackMinHeight = canvas.RequestedHeight <= 0f && !hasGrow ? 220f : 0f;
        if (initialLayers.Length > 0)
        {
            canvas.SetLayers(initialLayers);
        }
        else
        {
            var src = ResolveString(node, "src", bindingScope) ?? ResolveString(node, "image", bindingScope) ?? ResolveString(node, "path", bindingScope);
            canvas.Source = !string.IsNullOrEmpty(src) ? (_resolveImagePath(src) ?? src) : null;
        }

        if (node.Props != null && node.Props.TryGetValue("layers", out var layersEl))
        {
            var deps = new HashSet<string>(StringComparer.Ordinal);
            CollectLayerDeps(layersEl, deps);
            foreach (var dep in deps)
                scope.Add(_model.Subscribe(dep, _ => RunOnUi(() => canvas.SetLayers(ResolveLayers()))));
        }

        if (TryGetBinding(node, "backgroundColor", out var bgBind) && bgBind != null)
            SubscribeBinding(bgBind, scope, () => RunOnUi(() => { bg = _model.EvaluateV2String(bgBind, bg, bindingScope); canvas.Configure(width, height, bg, fit, checker); }));
        if (TryGetBinding(node, "checkerboard", out var chkBind) && chkBind != null)
            SubscribeBinding(chkBind, scope, () => RunOnUi(() => { checker = _model.EvaluateV2Bool(chkBind, bindingScope); canvas.Configure(width, height, bg, fit, checker); }));
        if (TryGetBinding(node, "layers", out var layersBind) && layersBind != null)
            SubscribeBinding(layersBind, scope, () => RunOnUi(() => canvas.SetLayers(ResolveLayers())));

        var bindX = GetBindingPath(node, "pointerX") ?? GetString(node, "bindX", "");
        var bindY = GetBindingPath(node, "pointerY") ?? GetString(node, "bindY", "");
        canvas.PointerNormalized += (nx, ny, isDrag) =>
        {
            var rx = Math.Round(nx, 4);
            var ry = Math.Round(ny, 4);
            if (!string.IsNullOrEmpty(bindX)) _model.TrySetDouble(bindX, rx);
            if (!string.IsNullOrEmpty(bindY)) _model.TrySetDouble(bindY, ry);
            var extra = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["x"] = ToJsonElement(rx),
                ["y"] = ToJsonElement(ry)
            };
            FireEvent(node, isDrag ? "pointerDrag" : "pointerDown", null, extra, bindingScope);
        };

        return canvas;
    }

    private JsonElement[] ResolveLayerTemplates(
        JsonElement[] rawLayers,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var result = new JsonElement[rawLayers.Length];
        for (var i = 0; i < rawLayers.Length; i++)
            result[i] = ResolveJsonTemplate(rawLayers[i], bindingScope);
        return result;
    }

    private JsonElement ResolveJsonTemplate(
        JsonElement el,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("$bind", out var bindEl) && bindEl.ValueKind == JsonValueKind.String)
                return _model.Get(bindEl.GetString()!, bindingScope) ?? el;
            if (el.TryGetProperty("$expr", out var exprEl) && exprEl.ValueKind == JsonValueKind.String &&
                MacExplorer.Controls.PluginUi.PluginSafeExpression.TryCompile(exprEl.GetString(), out var compiled) && compiled != null)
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
                MacExplorer.Controls.PluginUi.PluginSafeExpression.TryCompile(ex.GetString(), out var compiled) && compiled != null)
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

    private Node BuildZoomViewport(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var vp = new PluginZoomViewport(GetDouble(node, "minZoom", 0.2), GetDouble(node, "maxZoom", 16.0));
        if (node.Children is { Length: 1 })
        {
            vp.ViewportChild = StretchFillChild(RenderNode(node.Children[0], scope, bindingScope, vp), node.Children[0]);
        }
        else if (node.Children is { Length: > 1 })
        {
            var overlay = new Div { Style = "position:relative;display:grid;grid-template-columns:minmax(0,1fr);grid-template-rows:minmax(0,1fr);width:100%;height:100%;" };
            foreach (var c in node.Children)
            {
                var slot = new Div { Style = "grid-row:1;grid-column:1;display:flex;flex-direction:column;min-width:0;min-height:0;" };
                slot.Children.Add(StretchFillChild(RenderNode(c, scope, bindingScope, vp), c));
                overlay.Children.Add(slot);
            }
            vp.ViewportChild = overlay;
        }

        var zoomKey = GetBindingPath(node, "zoom");
        var syncing = false;
        vp.ZoomChanged += z =>
        {
            if (syncing || zoomKey == null) return;
            syncing = true;
            try { _model.TrySetDouble(zoomKey, Math.Round(z * 100.0)); }
            finally { syncing = false; }
        };

        if (zoomKey != null && TryGetBinding(node, "zoom", out var zb) && zb != null)
        {
            var init = _model.EvaluateV2Double(zb, 100.0, bindingScope);
            vp.SetZoom(init > 16.0 ? init / 100.0 : init, resetOffsetIfOne: true);
            SubscribeBinding(zb, scope, () => RunOnUi(() =>
            {
                if (syncing) return;
                var v = _model.EvaluateV2Double(zb, 100.0, bindingScope);
                vp.SetZoom(v > 16.0 ? v / 100.0 : v, resetOffsetIfOne: true);
            }));
        }

        if (GetBindingPath(node, "resetSeq") is { } resetKey)
            scope.Add(_model.Subscribe(resetKey, _ => RunOnUi(vp.ResetView)));

        return vp;
    }

    private Node BuildCompareSlider(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var left = ResolveString(node, "beforeSrc", bindingScope)
                   ?? ResolveString(node, "left", bindingScope)
                   ?? ResolveString(node, "leftPath", bindingScope);
        var right = ResolveString(node, "afterSrc", bindingScope)
                    ?? ResolveString(node, "right", bindingScope)
                    ?? ResolveString(node, "rightPath", bindingScope);

        // Backwards-compat: full standalone compare canvas ONLY when before/after paths are supplied without a curtain `value` binding.
        if ((!string.IsNullOrEmpty(left) || !string.IsNullOrEmpty(right)) && !HasBinding(node, "value"))
        {
            return new PluginCompareCanvas
            {
                BeforePath = left,
                AfterPath = right,
                ResolveImagePath = _resolveImagePath,
                VerticalSplit = !string.Equals(GetString(node, "orientation", "vertical"), "horizontal", StringComparison.OrdinalIgnoreCase),
                SplitRatio = (float)NormalizeFraction(GetDouble(node, "value", 50.0), GetBool(node, "percent", true)),
                OverlayOpacity = (float)Math.Clamp(GetDouble(node, "opacity", 0.5), 0.0, 1.0)
            };
        }

        var asPercent = GetBool(node, "percent", true);
        var handle = new PluginCurtainHandle
        {
            Vertical = !string.Equals(GetString(node, "orientation", "vertical"), "horizontal", StringComparison.OrdinalIgnoreCase),
            Split = NormalizeFraction(GetDouble(node, "value", asPercent ? 50.0 : 0.5), asPercent)
        };

        var boundKey = GetBindingPath(node, "value");
        if (TryGetBinding(node, "value", out var vb) && vb != null)
            handle.Split = NormalizeFraction(_model.EvaluateV2Double(vb, asPercent ? 50.0 : 0.5, bindingScope), asPercent);

        var syncing = false;
        handle.SplitChanged += frac =>
        {
            if (syncing || boundKey == null) return;
            syncing = true;
            try { _model.TrySetDouble(boundKey, asPercent ? Math.Round(frac * 1000.0) / 10.0 : frac); }
            finally { syncing = false; }
        };

        if (boundKey != null && TryGetBinding(node, "value", out var valueBind) && valueBind != null)
        {
            SubscribeBinding(valueBind, scope, () => RunOnUi(() =>
            {
                if (!syncing)
                    handle.Split = NormalizeFraction(_model.EvaluateV2Double(valueBind, asPercent ? 50.0 : 0.5, bindingScope), asPercent);
            }));
        }

        return handle;
    }

    private Node BuildDiffViewer(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        SubscribeIfBound(node, "text", scope);
        SubscribeIfBound(node, "diff", scope);
        SubscribeIfBound(node, "unified", scope);

        var diff = ResolveString(node, "text", bindingScope);
        if (string.IsNullOrEmpty(diff)) diff = ResolveString(node, "diff", bindingScope) ?? "";
        var unified = ResolveBool(node, "unified", bindingScope, true);
        var wrap = GetBool(node, "wrap", false);
        var scrollKey = StableNodeKey(node, "diff", bindingScope);

        if (string.IsNullOrWhiteSpace(diff))
        {
            return new Div
            {
                Style = "flex:1;width:100%;height:100%;min-height:0;min-width:0;background:var(--workspace-content-bg);display:flex;align-items:center;justify-content:center;padding:16px;",
                Children = { new Span(GetString(node, "emptyText", "选择一个变更文件以查看差异")) { Style = "font-size:12px;color:var(--text-muted);" } }
            };
        }

        var rawLines = diff.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var doc = DiffPreviewDocument.Parse(diff);
        var lineCount = Math.Min(rawLines.Length, MaxDiffRenderLines);
        var whiteSpace = wrap ? "white-space:pre-wrap;word-break:break-word;" : "white-space:pre;";

        var body = new Div
        {
            Style = "flex:1;width:100%;min-height:0;min-width:0;overflow:auto;padding-bottom:8px;background:var(--workspace-content-bg);font-family:var(--font-mono);font-size:11.5px;line-height:1.55;display:flex;flex-direction:column;"
        };

        static bool IsPreambleHeaderLine(string line, long oldLn, long newLn)
            => (oldLn == 0 && newLn == 0)
               || line.StartsWith("Index:", StringComparison.Ordinal)
               || line.StartsWith("====", StringComparison.Ordinal)
               || line.StartsWith("diff --git", StringComparison.Ordinal);

        if (!unified)
        {
            // Side-by-side layout pairing Removed lines with subsequent Added lines in each hunk.
            long oldLn = 0, newLn = 0;
            var removedBuf = new List<(long Num, string Text)>();
            var addedBuf = new List<(long Num, string Text)>();

            void FlushBuf()
            {
                var pairs = Math.Max(removedBuf.Count, addedBuf.Count);
                for (var p = 0; p < pairs; p++)
                {
                    var hasL = p < removedBuf.Count;
                    var hasR = p < addedBuf.Count;
                    var row = new Div { Style = "display:grid;grid-template-columns:minmax(0,1fr) minmax(0,1fr);flex-shrink:0;min-width:0;" };
                    row.Children.Add(BuildDiffSideCell(hasL ? removedBuf[p].Num : null, hasL ? removedBuf[p].Text : "", hasL ? DiffLineKind.Removed : DiffLineKind.Context, whiteSpace, left: true));
                    row.Children.Add(BuildDiffSideCell(hasR ? addedBuf[p].Num : null, hasR ? addedBuf[p].Text : "", hasR ? DiffLineKind.Added : DiffLineKind.Context, whiteSpace, left: false));
                    body.Children.Add(row);
                }
                removedBuf.Clear();
                addedBuf.Clear();
            }

            for (var i = 0; i < lineCount; i++)
            {
                var line = rawLines[i];
                var kind = i < doc.Lines.Length ? doc.Lines[i] : DiffLineKind.Context;
                if (kind == DiffLineKind.Hunk)
                {
                    FlushBuf();
                    if (DiffPreviewDocument.TryHunkStart(line, out var o, out var n)) { oldLn = o; newLn = n; }
                    body.Children.Add(new Div
                    {
                        Style = "padding:1px 10px;background:var(--diff-hunk-bg);color:var(--accent);flex-shrink:0;border-top:1px solid var(--workspace-divider);border-bottom:1px solid var(--workspace-divider);",
                        Children = { new Span(line) { Style = whiteSpace } }
                    });
                }
                else if (kind == DiffLineKind.Header || IsPreambleHeaderLine(line, oldLn, newLn))
                {
                    FlushBuf();
                    body.Children.Add(new Div
                    {
                        Style = "padding:1px 10px;background:var(--surface-muted);color:var(--text-muted);flex-shrink:0;overflow:hidden;",
                        Children = { new Span(line) { Style = whiteSpace } }
                    });
                }
                else if (kind == DiffLineKind.Removed)
                {
                    removedBuf.Add((oldLn++, line.Length > 0 ? line[1..] : ""));
                }
                else if (kind == DiffLineKind.Added)
                {
                    addedBuf.Add((newLn++, line.Length > 0 ? line[1..] : ""));
                }
                else
                {
                    FlushBuf();
                    var text = kind == DiffLineKind.Unchanged && line.Length > 0 ? line[1..] : line;
                    var row = new Div { Style = "display:grid;grid-template-columns:minmax(0,1fr) minmax(0,1fr);flex-shrink:0;min-width:0;" };
                    row.Children.Add(BuildDiffSideCell(oldLn++, text, DiffLineKind.Unchanged, whiteSpace, left: true));
                    row.Children.Add(BuildDiffSideCell(newLn++, text, DiffLineKind.Unchanged, whiteSpace, left: false));
                    body.Children.Add(row);
                }
            }
            FlushBuf();
        }
        else
        {
            long oldLn = 0, newLn = 0;
            for (var i = 0; i < lineCount; i++)
            {
                var line = rawLines[i];
                var kind = i < doc.Lines.Length ? doc.Lines[i] : DiffLineKind.Context;
                string bg;
                string gutterBg;
                string fg;
                string oNum = "";
                string nNum = "";

                if (kind == DiffLineKind.Hunk)
                {
                    if (DiffPreviewDocument.TryHunkStart(line, out var o, out var n)) { oldLn = o; newLn = n; }
                    bg = "var(--diff-hunk-bg)";
                    gutterBg = "var(--diff-hunk-bg)";
                    fg = "var(--accent)";
                }
                else if (kind == DiffLineKind.Header)
                {
                    bg = "var(--surface-muted)";
                    gutterBg = "var(--surface-muted)";
                    fg = "var(--text-muted)";
                }
                else if (kind == DiffLineKind.Added)
                {
                    bg = "var(--diff-added-bg)";
                    gutterBg = "var(--diff-added-gutter)";
                    fg = "var(--success)";
                    nNum = (newLn++).ToString(CultureInfo.InvariantCulture);
                }
                else if (kind == DiffLineKind.Removed)
                {
                    bg = "var(--diff-removed-bg)";
                    gutterBg = "var(--diff-removed-gutter)";
                    fg = "var(--danger)";
                    oNum = (oldLn++).ToString(CultureInfo.InvariantCulture);
                }
                else
                {
                    bg = "transparent";
                    gutterBg = "var(--diff-empty-bg)";
                    fg = "var(--text-primary)";
                    if (kind == DiffLineKind.Unchanged)
                    {
                        oNum = (oldLn++).ToString(CultureInfo.InvariantCulture);
                        nNum = (newLn++).ToString(CultureInfo.InvariantCulture);
                    }
                }

                var row = new Div
                {
                    Style = $"display:flex;flex-direction:row;align-items:stretch;background:{bg};flex-shrink:0;min-width:max-content;"
                };
                if (kind is not (DiffLineKind.Hunk or DiffLineKind.Header))
                {
                    row.Children.Add(new Span(oNum) { Style = $"width:40px;padding:0 6px;text-align:right;color:var(--text-subtle);background:{gutterBg};user-select:none;flex-shrink:0;" });
                    row.Children.Add(new Span(nNum) { Style = $"width:40px;padding:0 6px;text-align:right;color:var(--text-subtle);background:{gutterBg};border-right:1px solid var(--workspace-divider);user-select:none;flex-shrink:0;" });
                }
                row.Children.Add(new Span(line.Length == 0 ? " " : line)
                {
                    Style = $"padding:0 8px;color:{fg};user-select:text;{whiteSpace}"
                });
                body.Children.Add(row);
            }
        }

        if (rawLines.Length > MaxDiffRenderLines)
        {
            body.Children.Add(new Span($"… 已截断显示前 {MaxDiffRenderLines} 行（共 {rawLines.Length} 行）")
            {
                Style = "padding:6px 10px;font-family:var(--font-ui);font-size:11px;color:var(--text-muted);background:var(--surface-muted);"
            });
        }

        return AppScrollArea.Wrap(body, vertical: true, horizontal: !wrap, key: scrollKey);
    }

    private static Div BuildDiffSideCell(long? lineNo, string text, DiffLineKind kind, string whiteSpace, bool left)
    {
        var (bg, gutterBg, fg) = kind switch
        {
            DiffLineKind.Added => ("var(--diff-added-bg)", "var(--diff-added-gutter)", "var(--success)"),
            DiffLineKind.Removed => ("var(--diff-removed-bg)", "var(--diff-removed-gutter)", "var(--danger)"),
            DiffLineKind.Unchanged => ("transparent", "var(--diff-empty-bg)", "var(--text-primary)"),
            _ => ("var(--diff-empty-bg)", "var(--diff-empty-bg)", "var(--text-muted)")
        };
        var border = left ? "border-right:1px solid var(--workspace-divider);" : "";
        var cell = new Div { Style = $"display:flex;flex-direction:row;align-items:stretch;min-width:0;overflow:hidden;background:{bg};{border}" };
        cell.Children.Add(new Span(lineNo?.ToString(CultureInfo.InvariantCulture) ?? "")
        {
            Style = $"width:38px;padding:0 6px;text-align:right;color:var(--text-subtle);background:{gutterBg};border-right:1px solid var(--workspace-divider);user-select:none;flex-shrink:0;"
        });
        cell.Children.Add(new Span(text.Length == 0 ? " " : text)
        {
            Style = $"flex:1;min-width:0;padding:0 8px;color:{fg};user-select:text;{whiteSpace}"
        });
        return cell;
    }

    private Node BuildMarkdown(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        SubscribeIfBound(node, "text", scope);
        SubscribeIfBound(node, "markdown", scope);

        var text = ResolveString(node, "text", bindingScope);
        if (string.IsNullOrEmpty(text)) text = ResolveString(node, "markdown", bindingScope) ?? "";
        var fontSize = node.Style?.FontSize is > 0 ? node.Style.FontSize.Value : GetDouble(node, "fontSize", 13.0);

        var md = new global::AwA.Arc.Markdown
        {
            Text = text,
            FontSize = Math.Clamp(fontSize, 10.0, 28.0),
            StyleOverride = StreamMark.AwAUI.Rendering.MarkdownStyle.Default(ThemeStylesheet.IsDark),
            UseMonarchHighlighting = true,
            InlineStyle = "width:100%;"
        };

        var wrap = new Div { Style = AppendStyle("display:flex;flex-direction:column;width:100%;min-width:0;", ResolvePaddingCss(node, null)) };
        wrap.Children.Add(md);
        return WrapOptionalContainer(wrap, node, scope, bindingScope);
    }

    private Node BuildCodeBlock(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        SubscribeIfBound(node, "text", scope);
        SubscribeIfBound(node, "code", scope);

        var code = ResolveString(node, "text", bindingScope);
        if (string.IsNullOrEmpty(code)) code = ResolveString(node, "code", bindingScope) ?? "";
        var language = GetString(node, "language", "");
        var showCopy = GetBool(node, "copyable", true);
        var wrapLines = GetBool(node, "wrap", true);
        var fontSize = Math.Clamp(node.Style?.FontSize ?? GetDouble(node, "fontSize", 11.5), 9, 24);
        var whiteSpace = wrapLines ? "white-space:pre-wrap;word-break:break-word;" : "white-space:pre;";
        var codeKey = StableNodeKey(node, "code", bindingScope);
        var isCopied = _copiedCodeKeys.Contains(codeKey);

        var hasFlexOrHeight = node.Style?.FlexGrow is > 0
            || node.Style?.Height is > 0
            || (TryGetDouble(node, "flexGrow", out var cfg) && cfg > 0)
            || TryGetDouble(node, "height", out _);
        var card = new Div
        {
            Class = "settings-group",
            Style = hasFlexOrHeight
                ? "display:flex;flex-direction:column;flex:1;min-height:0;padding:0;overflow:hidden;min-width:0;width:100%;"
                : "display:flex;flex-direction:column;min-height:48px;padding:0;overflow:hidden;min-width:0;width:100%;"
        };

        if (showCopy || !string.IsNullOrEmpty(language))
        {
            var hdr = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;padding:4px 6px 4px 10px;border-bottom:1px solid var(--workspace-divider);flex-shrink:0;"
            };
            hdr.Children.Add(new Span(language)
            {
                Style = "font-family:var(--font-mono);font-size:11px;color:var(--text-muted);white-space:nowrap;"
            });
            if (showCopy)
            {
                var copyBtn = GlobalControls.Button(
                    null,
                    () =>
                    {
                        _onCopyText?.Invoke(code);
                        _copiedCodeKeys.Add(codeKey);
                        if (_copyResetTimers.TryGetValue(codeKey, out var old)) old.Stop();
                        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
                        timer.Tick += (_, _) =>
                        {
                            timer.Stop();
                            _copiedCodeKeys.Remove(codeKey);
                            if (!_disposed) ScheduleRebuild();
                        };
                        _copyResetTimers[codeKey] = timer;
                        timer.Start();
                        TriggerRebuildImmediate();
                    },
                    "ghost",
                    compact: true,
                    iconPath: MacExplorer.Controls.PluginUi.PluginIconCatalog.Resolve(isCopied ? "check" : "copy"),
                    iconSize: 12,
                    title: isCopied ? "已复制" : "复制代码",
                    isIconOnly: true);
                hdr.Children.Add(copyBtn);
            }
            card.Children.Add(hdr);
        }

        var body = new Div
        {
            Style = $"padding:8px 12px;overflow:auto;min-width:0;min-height:0;{whiteSpace}"
        };
        body.Children.Add(new Span(code)
        {
            Style = $"font-family:var(--font-mono);font-size:{FmtPx(fontSize)};line-height:1.45;color:var(--text-primary);user-select:text;{whiteSpace}"
        });
        card.Children.Add(AppScrollArea.Wrap(body, vertical: true, horizontal: !wrapLines, key: $"{codeKey}:scroll"));
        return card;
    }
}
