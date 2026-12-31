using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Text;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Preview;
using MacExplorer.Styles;
using AwFontWeight = global::AwAUI.Graphics.Text.FontWeight;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// Full-parity GPU-accelerated MindMap preview backed by MacExplorer.Services.Preview.MindMapReader
/// supporting .xmind (JSON/XML), .mm (FreeMind XML), .opml, .mmap, and .pos (ProcessOn).
/// Includes multi-sheet picker, zoom/fit toolbar, collapse/expand disclosure circles,
/// cursor-anchored wheel zoom, drag pan, overview mode for large maps, and keyboard navigation.
/// </summary>
public sealed class MindMapPreviewView : global::AwAUI.UI.Component
{
    public sealed class MindNode
    {
        public string Title { get; init; } = "";
        public List<MindNode> Children { get; } = [];
        public float X;
        public float Y;
        public float SubtreeHeight;
    }

    private const float GapX = 52f;
    private const float GapY = 12f;
    private const float NodePadX = 12f;
    private const float MinZoom = 0.05f;
    private const float MaxZoom = 4f;
    private const float OverviewThreshold = 0.25f;

    private sealed class Topic(MindMapNode node, Topic? parent, int depth, int lines)
    {
        public MindMapNode Node { get; } = node;
        public Topic? Parent { get; } = parent;
        public int Depth { get; } = depth;
        public int Lines { get; } = lines;
        public Rect Bounds { get; set; }
        public bool HasChildren => Node.Children.Count > 0;
        public Rect Disclosure => new(Bounds.Right + 1f, Bounds.Top + Bounds.Height * 0.5f - 11f, 22f, 22f);
    }

    private string _filePath;
    private Action? _onNotMindMap;
    private CancellationTokenSource? _loadCts;
    private MindMapDocument? _document;
    private MindMapReader.Status? _status;
    private int _sheetIndex;
    private MindMapNode? _selected;
    private Topic? _hovered;
    private bool _hoveredDisclosure;
    private readonly HashSet<MindMapNode> _collapsed = new(ReferenceEqualityComparer.Instance);
    private readonly List<Topic> _topics = [];
    private readonly List<float> _columnWidths = [];

    private Rect _mapBounds;
    private float _viewportW;
    private float _viewportH;
    private float _scale = 1f;
    private float _offsetX;
    private float _offsetY;
    private bool _fitOnResize = true;
    private bool _needsInitialView = true;

    private bool _dragging;
    private bool _dragMoved;
    private Point _dragStart;
    private float _dragStartOffsetX;
    private float _dragStartOffsetY;
    private int _paintVersion;

    public bool IsSheetPickerOpen { get; private set; }

    public Action? OnNotMindMap
    {
        get => _onNotMindMap;
        set => _onNotMindMap = value;
    }

    public MindMapPreviewView(string filePath, Action? onNotMindMap = null)
    {
        _filePath = filePath;
        _onNotMindMap = onNotMindMap;
    }

    /// <summary>Preserved for compatibility with existing smoke tests.</summary>
    public static MindNode ParseOutline(string filePath)
    {
        var root = new MindNode { Title = Path.GetFileNameWithoutExtension(filePath) };
        if (!File.Exists(filePath)) return root;
        try
        {
            var ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (ext is ".md" or ".txt")
            {
                var stack = new Stack<(int Level, MindNode Node)>();
                stack.Push((0, root));
                foreach (var raw in File.ReadLines(filePath).Take(120))
                {
                    var line = raw.Trim();
                    if (line.Length == 0) continue;
                    int level = 0;
                    string text;
                    if (line.StartsWith('#'))
                    {
                        while (level < line.Length && line[level] == '#') level++;
                        text = line[level..].Trim();
                    }
                    else if (line.StartsWith("- ") || line.StartsWith("* "))
                    {
                        var indent = raw.TakeWhile(char.IsWhiteSpace).Count();
                        level = 2 + indent / 2;
                        text = line[2..].Trim();
                    }
                    else continue;
                    if (text.Length == 0) continue;
                    var node = new MindNode { Title = text.Length > 40 ? text[..40] + "…" : text };
                    while (stack.Count > 1 && stack.Peek().Level >= level) stack.Pop();
                    stack.Peek().Node.Children.Add(node);
                    stack.Push((level, node));
                }
            }
            if (root.Children.Count == 0)
            {
                root.Children.Add(new MindNode { Title = "节点预览" });
                root.Children.Add(new MindNode { Title = "支持拖拽平移" });
            }
        }
        catch { }
        return root;
    }

    public static bool LooksLikeXmlMindMap(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            Span<char> buffer = stackalloc char[512];
            var count = reader.ReadBlock(buffer);
            return buffer[..count].TrimStart().StartsWith("<", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    public bool TryCloseSheetPicker()
    {
        if (!IsSheetPickerOpen) return false;
        IsSheetPickerOpen = false;
        Invalidate();
        return true;
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is MindMapPreviewView;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
        => other is MindMapPreviewView next && string.Equals(_filePath, next._filePath, StringComparison.Ordinal);

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not MindMapPreviewView next) return;
        _onNotMindMap = next._onNotMindMap;
        if (!string.Equals(_filePath, next._filePath, StringComparison.Ordinal))
        {
            _filePath = next._filePath;
            _document = null;
            _status = null;
            _sheetIndex = 0;
            _selected = null;
            _hovered = null;
            _collapsed.Clear();
            _topics.Clear();
            IsSheetPickerOpen = false;
            StartLoad();
        }
        if (IsMounted) Invalidate();
    }

    protected override void OnMount()
    {
        base.OnMount();
        StartLoad();
    }

    protected override void OnUnmount()
    {
        CancelLoad();
        base.OnUnmount();
    }

    private void CancelLoad()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
    }

    private void StartLoad()
    {
        CancelLoad();
        var path = _filePath;
        var ext = PreviewExtensionHelper.NormalizeFromFileName(path);
        if (!MindMapReader.Supports(ext))
        {
            _status = MindMapReader.Status.NotMindMap;
            _onNotMindMap?.Invoke();
            return;
        }

        var cts = _loadCts = new CancellationTokenSource();
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                var (status, doc) = await MindMapReader.ReadAsync(path, ext, token).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsMounted || token.IsCancellationRequested || !ReferenceEquals(_loadCts, cts))
                        return;
                    _status = status;
                    if (status == MindMapReader.Status.NotMindMap)
                    {
                        _onNotMindMap?.Invoke();
                        return;
                    }
                    if (doc != null)
                    {
                        SetDocument(doc);
                    }
                    Invalidate();
                });
            }
            catch (OperationCanceledException) { }
            catch
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsMounted || token.IsCancellationRequested || !ReferenceEquals(_loadCts, cts))
                        return;
                    _status = MindMapReader.Status.Unavailable;
                    Invalidate();
                });
            }
        }, token);
    }

    private void SetDocument(MindMapDocument doc)
    {
        _document = doc;
        _collapsed.Clear();
        foreach (var sheet in doc.Sheets)
            foreach (var root in sheet.Roots)
                RecordInitialCollapse(root);
        SetSheet(0);

        void RecordInitialCollapse(MindMapNode node)
        {
            if (node.IsCollapsed && node.Children.Count > 0) _collapsed.Add(node);
            foreach (var child in node.Children) RecordInitialCollapse(child);
        }
    }

    private void SetSheet(int index)
    {
        if (_document == null || _document.Sheets.Count == 0) return;
        _sheetIndex = Math.Clamp(index, 0, _document.Sheets.Count - 1);
        _selected = null;
        _hovered = null;
        _hoveredDisclosure = false;
        RebuildLayout();
        _needsInitialView = true;
        _fitOnResize = true;
        if (_viewportW > 0 && _viewportH > 0)
            ApplyInitialView();
        _paintVersion++;
        Invalidate();
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var root = new Div
        {
            Style = "flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;position:relative;"
        };

        if (_status == null)
        {
            root.Children.Add(new Div
            {
                Style = "flex:1;display:flex;align-items:center;justify-content:center;color:var(--text-muted);font-size:13px;",
                Children = { new Span(LocalizationText.Get("preview.loading")) }
            });
            return root;
        }

        if (_status == MindMapReader.Status.TooLarge)
        {
            root.Children.Add(BuildMessage(LocalizationText.Get("preview.mind-map.too-large")));
            return root;
        }

        if (_status != MindMapReader.Status.Ready || _document == null)
        {
            root.Children.Add(BuildMessage(LocalizationText.Get("preview.mind-map.unavailable")));
            return root;
        }

        // Top compact toolbar matching Views/MindMapPreviewView.axaml
        var toolbar = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;padding:6px 12px 2px 12px;flex-shrink:0;position:relative;z-index:5;"
        };

        if (_document.Sheets.Count > 1)
        {
            var currentLabel = SheetLabel(_document.Sheets[_sheetIndex], _sheetIndex);
            var pickerWrap = new Div { Style = "position:relative;display:flex;align-items:center;" };
            var trigger = new Div
            {
                Class = "btn secondary compact",
                Style = "max-width:240px;height:26px;padding:0 10px;display:flex;flex-direction:row;align-items:center;gap:6px;cursor:pointer;",
                OnClick = e =>
                {
                    e.StopPropagation();
                    IsSheetPickerOpen = !IsSheetPickerOpen;
                    Invalidate();
                }
            };
            trigger.Children.Add(new Span(currentLabel)
            {
                Style = "font-size:12px;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;max-width:190px;"
            });
            trigger.Children.Add(FluentIcon.Create(IsSheetPickerOpen ? AppIcons.ChevronUp : AppIcons.ChevronDown, 12, "var(--text-muted)"));
            pickerWrap.Children.Add(trigger);

            if (IsSheetPickerOpen)
            {
                var menu = new Div
                {
                    Style = "position:absolute;top:30px;left:0;min-width:180px;max-width:260px;max-height:240px;overflow-y:auto;padding:4px;border-radius:10px;background:var(--surface-elevated);box-shadow:var(--shadow-popup);display:flex;flex-direction:column;gap:1px;z-index:20;"
                };
                for (var i = 0; i < _document.Sheets.Count; i++)
                {
                    var idx = i;
                    var selected = i == _sheetIndex;
                    var item = new Div
                    {
                        Class = selected ? "sidebar-item active" : "sidebar-item",
                        Style = "height:26px;min-height:26px;padding:0 10px;border-radius:6px;font-size:12px;cursor:pointer;display:flex;align-items:center;",
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            IsSheetPickerOpen = false;
                            SetSheet(idx);
                        },
                        Children =
                        {
                            new Span(SheetLabel(_document.Sheets[i], i))
                            {
                                Style = "overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                            }
                        }
                    };
                    menu.Children.Add(item);
                }
                pickerWrap.Children.Add(menu);
            }
            toolbar.Children.Add(pickerWrap);
        }
        else
        {
            toolbar.Children.Add(new Div { Style = "flex:1;" });
        }

        var zoomGroup = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;"
        };
        zoomGroup.Children.Add(GlobalControls.Button(null, () => Zoom(false), "ghost", compact: true, iconPath: AppIcons.Subtract, iconSize: 13, title: LocalizationText.Get("preview.mind-map.zoom-out"), isIconOnly: true));
        zoomGroup.Children.Add(new Span($"{(int)Math.Round(_scale * 100)}%")
        {
            Style = "min-width:40px;text-align:center;font-size:11px;color:var(--text-muted);font-variant-numeric:tabular-nums;"
        });
        zoomGroup.Children.Add(GlobalControls.Button(null, () => Zoom(true), "ghost", compact: true, iconPath: AppIcons.Plus, iconSize: 13, title: LocalizationText.Get("preview.action.zoom"), isIconOnly: true));
        zoomGroup.Children.Add(GlobalControls.Button(null, Fit, "ghost", compact: true, iconPath: AppIcons.ExpandPreview, iconSize: 13, title: LocalizationText.Get("preview.mind-map.fit"), isIconOnly: true));
        toolbar.Children.Add(zoomGroup);
        root.Children.Add(toolbar);

        // Interactive MindMap DrawingSurface
        var surface = new DrawingSurface
        {
            TabIndex = 0,
            Style = "flex:1;width:100%;height:100%;min-height:260px;outline:none;cursor:grab;",
            ClipToBounds = true,
            PaintVersion = _paintVersion,
            Draw = Paint,
            OnWheel = e =>
            {
                if (_topics.Count == 0 || Math.Abs(e.DeltaY) < 0.01f) return;
                e.StopPropagation();
                var factor = MathF.Pow(1.18f, -Math.Sign(e.DeltaY) * Math.Min(3f, Math.Abs(e.DeltaY) / 40f));
                ZoomAt(factor, e.Position);
            },
            OnPointerDown = e =>
            {
                if (IsSheetPickerOpen)
                {
                    IsSheetPickerOpen = false;
                    Invalidate();
                }
                if (_topics.Count == 0) return;
                e.StopPropagation();
                _dragging = true;
                _dragMoved = false;
                _dragStart = e.Position;
                _dragStartOffsetX = _offsetX;
                _dragStartOffsetY = _offsetY;
                e.CurrentTarget?.SetPointerCapture(e.PointerId);
            },
            OnPointerMove = e =>
            {
                if (_dragging)
                {
                    var dx = e.Position.X - _dragStart.X;
                    var dy = e.Position.Y - _dragStart.Y;
                    if (!_dragMoved && dx * dx + dy * dy < 16f) return;
                    _dragMoved = true;
                    _fitOnResize = false;
                    _offsetX = _dragStartOffsetX + dx;
                    _offsetY = _dragStartOffsetY + dy;
                    _hovered = null;
                    _hoveredDisclosure = false;
                    _paintVersion++;
                    Invalidate();
                    return;
                }
                var hit = HitTestTopic(e.Position);
                var disclosure = hit?.HasChildren == true && hit.Disclosure.Contains(ToMap(e.Position));
                if (!ReferenceEquals(hit, _hovered) || disclosure != _hoveredDisclosure)
                {
                    _hovered = hit;
                    _hoveredDisclosure = disclosure;
                    _paintVersion++;
                    Invalidate();
                }
            },
            OnPointerUp = e =>
            {
                if (!_dragging) return;
                _dragging = false;
                e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
                if (!_dragMoved)
                {
                    var hit = HitTestTopic(e.Position);
                    if (hit != null)
                    {
                        _selected = hit.Node;
                        if (hit.HasChildren && hit.Disclosure.Contains(ToMap(e.Position)))
                            ToggleNode(hit);
                        else
                        {
                            _paintVersion++;
                            Invalidate();
                        }
                    }
                    else
                    {
                        _selected = null;
                        _paintVersion++;
                        Invalidate();
                    }
                }
            },
            OnPointerLeave = _ =>
            {
                if (_hovered != null)
                {
                    _hovered = null;
                    _hoveredDisclosure = false;
                    _paintVersion++;
                    Invalidate();
                }
            },
            OnKeyDown = HandleKeyDown
        };
        if (_hovered != null)
            surface.Attributes["title"] = _hoveredDisclosure
                ? LocalizationText.Get(_collapsed.Contains(_hovered.Node) ? "preview.action.expand" : "preview.action.collapse")
                : TopicTitle(_hovered.Node);

        root.Children.Add(surface);
        return root;
    }

    private void HandleKeyDown(KeyEvent ke)
    {
        if (_topics.Count == 0) return;
        var index = _topics.FindIndex(t => ReferenceEquals(t.Node, _selected));
        switch (ke.Key)
        {
            case "ArrowUp":
            case "ArrowDown":
            {
                var nextIdx = index < 0 ? 0 : Math.Clamp(index + (ke.Key == "ArrowDown" ? 1 : -1), 0, _topics.Count - 1);
                _selected = _topics[nextIdx].Node;
                var center = CenterOf(_topics[nextIdx].Bounds);
                if (_scale < 0.65f)
                {
                    _scale = 0.9f;
                    _fitOnResize = false;
                    CenterAt(center.X, center.Y, _viewportW * 0.5f, _viewportH * 0.5f);
                }
                ke.PreventDefault();
                ke.StopPropagation();
                _paintVersion++;
                Invalidate();
                break;
            }
            case "Enter" when index >= 0 && _topics[index].HasChildren:
                ToggleNode(_topics[index]);
                ke.PreventDefault();
                ke.StopPropagation();
                break;
            case "+" or "=":
                Zoom(true);
                ke.PreventDefault();
                ke.StopPropagation();
                break;
            case "-":
                Zoom(false);
                ke.PreventDefault();
                ke.StopPropagation();
                break;
            case "0":
                Fit();
                ke.PreventDefault();
                ke.StopPropagation();
                break;
        }
    }

    private static Div BuildMessage(string message)
        => new()
        {
            Style = "flex:1;display:flex;align-items:center;justify-content:center;padding:20px;color:var(--text-muted);font-size:13px;",
            Children = { new Span(message) }
        };

    private static string SheetLabel(MindMapSheet sheet, int index)
        => string.IsNullOrWhiteSpace(sheet.Title)
            ? LocalizationText.Get("preview.mind-map.sheet", index + 1)
            : sheet.Title;

    private float HorizontalScale
        => _scale < OverviewThreshold && _mapBounds.Width > 0 && _viewportW > 0
            ? Math.Max(_scale, Math.Min(0.22f, Math.Max(1f, _viewportW - 48f) / _mapBounds.Width))
            : _scale;

    private Point ToMap(Point p)
        => new((p.X - _offsetX) / HorizontalScale, (p.Y - _offsetY) / _scale);

    private Point ToScreen(float x, float y)
        => new(x * HorizontalScale + _offsetX, y * _scale + _offsetY);

    private void CenterAt(float mapX, float mapY, float screenX, float screenY)
    {
        _offsetX = screenX - mapX * HorizontalScale;
        _offsetY = screenY - mapY * _scale;
    }

    private void Zoom(bool increase)
        => ZoomAt(increase ? 1.25f : 0.8f, new Point(_viewportW * 0.5f, _viewportH * 0.5f));

    private void ZoomAt(float factor, Point anchor)
    {
        var mapPos = ToMap(anchor);
        _fitOnResize = false;
        var next = _scale < 0.15f && factor > 1f ? Math.Max(0.55f, _scale * factor) : _scale * factor;
        _scale = Math.Clamp(next, Math.Min(_scale, MinZoom), MaxZoom);
        CenterAt(mapPos.X, mapPos.Y, anchor.X, anchor.Y);
        _paintVersion++;
        Invalidate();
    }

    private void Fit()
    {
        if (_topics.Count == 0 || _viewportW <= 1f || _viewportH <= 1f || _mapBounds.Width <= 0f || _mapBounds.Height <= 0f)
            return;
        _needsInitialView = false;
        _fitOnResize = true;
        _scale = Math.Min(1.05f, Math.Min(
            Math.Max(1f, _viewportW - 48f) / _mapBounds.Width,
            Math.Max(1f, _viewportH - 38f) / _mapBounds.Height));
        var center = CenterOf(_mapBounds);
        CenterAt(center.X, center.Y, _viewportW * 0.5f, _viewportH * 0.5f);
        _paintVersion++;
        Invalidate();
    }

    private void ApplyInitialView()
    {
        if (!_needsInitialView || _topics.Count == 0 || _viewportW <= 1f || _viewportH <= 1f)
            return;
        Fit();
        if (_scale >= 0.65f) return;
        _fitOnResize = false;
        _scale = 0.9f;
        var rootCenter = CenterOf(_topics[0].Bounds);
        CenterAt(rootCenter.X, rootCenter.Y, _viewportW * 0.32f, _viewportH * 0.5f);
    }

    private void ToggleNode(Topic topic)
    {
        if (!_collapsed.Remove(topic.Node)) _collapsed.Add(topic.Node);
        var before = CenterOf(topic.Bounds);
        var anchor = ToScreen(before.X, before.Y);
        _fitOnResize = false;
        RebuildLayout();
        if (_topics.Find(t => ReferenceEquals(t.Node, topic.Node)) is { } moved)
        {
            var after = CenterOf(moved.Bounds);
            CenterAt(after.X, after.Y, anchor.X, anchor.Y);
        }
        _paintVersion++;
        Invalidate();
    }

    private Topic? HitTestTopic(Point screen)
    {
        var map = ToMap(screen);
        return _topics.Find(t => t.Bounds.Contains(map)
                                 || (_scale >= OverviewThreshold && t.HasChildren && t.Disclosure.Contains(map)));
    }

    private void RebuildLayout()
    {
        _topics.Clear();
        _columnWidths.Clear();
        if (_document == null || _sheetIndex < 0 || _sheetIndex >= _document.Sheets.Count) return;
        var sheet = _document.Sheets[_sheetIndex];

        var top = 0f;
        foreach (var root in sheet.Roots)
            top += Place(root, null, 0, top) + GapY * 2f;

        var columns = new float[_columnWidths.Count];
        for (var d = 1; d < columns.Length; d++)
            columns[d] = columns[d - 1] + _columnWidths[d - 1] + GapX;

        var maxW = 0f;
        var maxH = 0f;
        foreach (var topic in _topics)
        {
            var b = topic.Bounds;
            topic.Bounds = new Rect(columns[topic.Depth], b.Y, b.Width, b.Height);
            maxW = Math.Max(maxW, topic.Bounds.Right + (topic.HasChildren ? 24f : 0f));
            maxH = Math.Max(maxH, topic.Bounds.Bottom);
        }
        _mapBounds = new Rect(0, 0, maxW, maxH);

        float Place(MindMapNode node, Topic? parent, int depth, float start)
        {
            var fontSize = depth == 0 ? 15f : 13f;
            var width = MeasureTopicWidth(TopicTitle(node), fontSize, out var lines);
            var height = MathF.Ceiling(fontSize * 1.35f) * lines + 14f;
            if (_columnWidths.Count <= depth) _columnWidths.Add(width);
            else _columnWidths[depth] = Math.Max(_columnWidths[depth], width);

            var topic = new Topic(node, parent, depth, lines);
            _topics.Add(topic);
            var next = start;
            if (!_collapsed.Contains(node))
            {
                foreach (var child in node.Children)
                    next += Place(child, topic, depth + 1, next) + GapY;
            }
            var extent = Math.Max(height, next - start - GapY);
            topic.Bounds = new Rect(0f, start + (extent - height) * 0.5f, width, height);
            return extent;
        }
    }

    private static float MeasureTopicWidth(string title, float fontSize, out int lines)
    {
        var width = 0f;
        var lineWidth = 0f;
        var lineCount = 1;
        foreach (var ch in title)
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                width = Math.Max(width, lineWidth);
                lineWidth = 0f;
                lineCount++;
                continue;
            }
            lineWidth += fontSize * (ch < 128 ? 0.62f : 1.0f);
        }
        width = Math.Max(width, lineWidth);
        lines = Math.Min(3, lineCount + (width > 230f ? 1 : 0) + (width > 460f ? 1 : 0));
        return Math.Clamp(width + NodePadX * 2f, 88f, 254f);
    }

    private static string TopicTitle(MindMapNode node)
        => node.Title.Length > 0 ? node.Title : LocalizationText.Get("preview.mind-map.untitled");

    private static Point CenterOf(Rect r) => new(r.X + r.Width * 0.5f, r.Y + r.Height * 0.5f);

    private static bool RectsIntersect(Rect a, Rect b)
        => a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;

    private void Paint(DrawingSurfacePaintContext ctx)
    {
        var dc = ctx.DrawingContext;
        var box = ctx.ContentBox;
        var resized = Math.Abs(box.Width - _viewportW) > 0.5f || Math.Abs(box.Height - _viewportH) > 0.5f;
        _viewportW = box.Width;
        _viewportH = box.Height;

        if (_topics.Count == 0) return;

        if (_needsInitialView)
            ApplyInitialView();
        else if (_fitOnResize && resized)
        {
            _scale = Math.Min(1.05f, Math.Min(
                Math.Max(1f, _viewportW - 48f) / Math.Max(1f, _mapBounds.Width),
                Math.Max(1f, _viewportH - 38f) / Math.Max(1f, _mapBounds.Height)));
            var c = CenterOf(_mapBounds);
            CenterAt(c.X, c.Y, _viewportW * 0.5f, _viewportH * 0.5f);
        }

        var dark = ThemeStylesheet.IsDark;
        var surface = dark ? Color.FromRgb(40, 42, 48) : Color.FromRgb(255, 255, 255);
        var rootFill = dark ? Color.FromRgba(59, 130, 246, 72) : Color.FromRgba(36, 99, 212, 34);
        var selectedFill = dark ? Color.FromRgba(96, 165, 250, 56) : Color.FromRgba(36, 99, 212, 26);
        var borderColor = dark ? Color.FromRgba(255, 255, 255, 34) : Color.FromRgba(15, 23, 42, 28);
        var accent = dark ? Color.FromRgb(96, 165, 250) : Color.FromRgb(36, 99, 212);
        var textFg = dark ? Color.FromRgb(243, 244, 246) : Color.FromRgb(29, 29, 31);
        var muted = dark ? Color.FromRgba(156, 163, 175, 160) : Color.FromRgba(100, 116, 139, 145);
        var shadowColor = dark ? Color.FromRgba(0, 0, 0, 110) : Color.FromRgba(15, 23, 42, 18);

        var tl = ToMap(new Point(0f, 0f));
        var br = ToMap(new Point(box.Width, box.Height));
        var viewport = new Rect(tl.X - 24f, tl.Y - 24f, br.X - tl.X + 48f, br.Y - tl.Y + 48f);

        if (_scale < OverviewThreshold)
        {
            DrawOverview(dc, viewport, accent, muted);
            return;
        }

        dc.Save();
        dc.Translate(_offsetX, _offsetY);
        var scaleMat = Matrix3x2.CreateScale(_scale);
        dc.Transform(in scaleMat);

        var accentStroke = new Stroke(1.5f);
        var lineStroke = new Stroke(1f);
        var edgeColor = dark ? Color.FromRgba(148, 163, 184, 120) : Color.FromRgba(100, 116, 139, 115);

        // Stepped orthogonal connectors
        foreach (var topic in _topics)
        {
            if (topic.Parent is not { } parent) continue;
            var sx = parent.Bounds.Right;
            var sy = parent.Bounds.Top + parent.Bounds.Height * 0.5f;
            var ex = topic.Bounds.Left;
            var ey = topic.Bounds.Top + topic.Bounds.Height * 0.5f;
            var minX = Math.Min(sx, ex) - 2f;
            var minY = Math.Min(sy, ey) - 2f;
            var edgeRect = new Rect(minX, minY, Math.Abs(ex - sx) + 4f, Math.Abs(ey - sy) + 4f);
            if (!RectsIntersect(edgeRect, viewport)) continue;

            var joinX = ex - GapX * 0.5f;
            var stroke = parent.Depth == 0 ? accentStroke : lineStroke;
            var c = parent.Depth == 0
                ? Color.FromRgba((byte)Math.Round(accent.R * 255f), (byte)Math.Round(accent.G * 255f), (byte)Math.Round(accent.B * 255f), 145)
                : edgeColor;
            dc.DrawLine(new Point(sx, sy), new Point(joinX, sy), c, stroke);
            dc.DrawLine(new Point(joinX, sy), new Point(joinX, ey), c, stroke);
            dc.DrawLine(new Point(joinX, ey), new Point(ex, ey), c, stroke);
        }

        // Topic nodes & collapse/expand disclosures
        foreach (var topic in _topics)
        {
            if (!RectsIntersect(topic.Bounds, viewport)) continue;
            var isRoot = topic.Depth == 0;
            var isSelected = ReferenceEquals(topic.Node, _selected);
            var rr = new RoundRect(topic.Bounds, 7f);
            var sh = new BoxShadow(0, 1, 4, 0, shadowColor, false);
            dc.DrawBoxShadow(in rr, in sh);
            dc.FillRoundRect(in rr, isRoot ? rootFill : surface);
            dc.StrokeRoundRect(in rr, isSelected ? accent : borderColor, isSelected ? accentStroke : lineStroke);

            if (_scale >= 0.32f)
            {
                var fontSize = isRoot ? 15f : 13f;
                var style = new ParagraphStyle
                {
                    TextAlign = TextAlign.Left,
                    MaxLines = topic.Lines,
                    Ellipsis = "…",
                    TextStyle = new TextStyle
                    {
                        FontSize = fontSize,
                        FontWeight = isRoot ? AwFontWeight.SemiBold : AwFontWeight.Normal,
                        Color = textFg
                    }
                };
                var maxTextW = Math.Max(12f, topic.Bounds.Width - NodePadX * 2f);
                var layout = ctx.TextEngine.CreateLayout(TopicTitle(topic.Node), style, maxTextW);
                var textY = topic.Bounds.Top + Math.Max(4f, (topic.Bounds.Height - fontSize * 1.25f * topic.Lines) * 0.5f);
                layout.Paint(dc, new Point(topic.Bounds.Left + NodePadX, textY), textFg);
            }

            if (topic.HasChildren)
            {
                var collapsed = _collapsed.Contains(topic.Node);
                var disc = topic.Disclosure;
                var cx = disc.Left + disc.Width * 0.5f;
                var cy = disc.Top + disc.Height * 0.5f;
                var pill = new RoundRect(new Rect(cx - 8f, cy - 8f, 16f, 16f), 8f);
                var discFill = collapsed || ReferenceEquals(topic, _hovered) ? selectedFill : surface;
                dc.FillRoundRect(in pill, discFill);
                dc.StrokeRoundRect(in pill, collapsed ? accent : borderColor, lineStroke);
                dc.DrawLine(new Point(cx - 3f, cy), new Point(cx + 3f, cy), textFg, lineStroke);
                if (collapsed)
                    dc.DrawLine(new Point(cx, cy - 3f), new Point(cx, cy + 3f), textFg, lineStroke);
            }
        }

        dc.Restore();
    }

    private void DrawOverview(DrawingContext dc, Rect viewport, Color accent, Color muted)
    {
        var stroke = new Stroke(0.75f);
        var hScale = HorizontalScale;
        foreach (var topic in _topics)
        {
            if (!RectsIntersect(topic.Bounds, viewport)) continue;
            var start = ToScreen(topic.Bounds.Left, topic.Bounds.Top + topic.Bounds.Height * 0.5f);
            if (topic.Parent is { } parent && topic.HasChildren)
            {
                var from = ToScreen(parent.Bounds.Right, parent.Bounds.Top + parent.Bounds.Height * 0.5f);
                var joinX = start.X - GapX * 0.5f * hScale;
                dc.DrawLine(from, new Point(joinX, from.Y), muted, stroke);
                dc.DrawLine(new Point(joinX, from.Y), new Point(joinX, start.Y), muted, stroke);
                dc.DrawLine(new Point(joinX, start.Y), start, muted, stroke);
            }
            var rect = new Rect(
                start.X,
                start.Y,
                Math.Max(1.5f, topic.Bounds.Width * hScale),
                Math.Max(1.5f, topic.Bounds.Height * _scale));
            dc.FillRect(rect, topic.Depth == 0 ? accent : muted);
        }
    }
}
