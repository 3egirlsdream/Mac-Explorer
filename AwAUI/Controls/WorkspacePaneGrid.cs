using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AwAUI.UI;
using MacExplorer.Styles;
using MacExplorer.ViewModels;

namespace MacExplorer.AwAUI.Controls;

public enum PaneLayoutMode { Single, SplitHorizontal, SplitVertical, ThreePanes, Quad }

/// <summary>
/// Split-pane workspace container with 1:1 parity to legacy Controls/WorkspacePaneGrid.cs:
/// supports all 12 <see cref="PaneLayout"/> topologies (columns, rows, asymmetric main+stacked, quad),
/// borderless rounded panes, active zero-offset shadow (+0.5px rim in dark), 15% inactive dimming,
/// and interactive transparent 24px drag splitters with per-group/per-layout weight persistence.
/// </summary>
public sealed class WorkspacePaneGrid : global::AwAUI.UI.Component
{
    private const float OuterInsetPx = 12f;
    private const float SplitterSizePx = 24f;
    private static readonly Dictionary<PaneLayout, (double[] Rows, double[] Columns)> SavedWeights = new();

    public PaneLayoutMode Layout { get; set; } = PaneLayoutMode.Single;
    public PaneLayout? FullLayout { get; set; }
    public TabGroupViewModel? Group { get; set; }
    public IReadOnlyList<Node> Panes { get; set; } = [];
    public IReadOnlyList<string>? PaneKeys { get; set; }
    public int ActiveIndex { get; set; }
    public Action<int>? OnActivate { get; set; }

    public PaneLayout EffectiveLayout => ResolveLayout(FullLayout, Layout);

    private readonly Ref<Element> _hostRef = new();
    private bool _dragging;
    private bool _dragIsRow;
    private int _dragFirstIndex;
    private PaneLayout _dragLayout;
    private float _dragStartCoord;
    private double[]? _dragStartRows;
    private double[]? _dragStartCols;
    private long _dragPointerId = -1L;
    private Element? _dragCaptureElement;

    public static PaneLayout ResolveLayout(PaneLayout? fullLayout, PaneLayoutMode fallback)
    {
        if (fullLayout.HasValue)
            return fullLayout.Value;

        return fallback switch
        {
            PaneLayoutMode.Single => PaneLayout.Single,
            PaneLayoutMode.SplitHorizontal => PaneLayout.TwoColumns,
            PaneLayoutMode.SplitVertical => PaneLayout.TwoRows,
            PaneLayoutMode.ThreePanes => PaneLayout.MainLeftTwoRowsRight,
            PaneLayoutMode.Quad => PaneLayout.FourGrid,
            _ => PaneLayout.Single
        };
    }

    public static PaneLayoutMode ToLegacyMode(PaneLayout layout) => layout switch
    {
        PaneLayout.Single => PaneLayoutMode.Single,
        PaneLayout.TwoColumns => PaneLayoutMode.SplitHorizontal,
        PaneLayout.TwoRows => PaneLayoutMode.SplitVertical,
        PaneLayout.ThreeColumns
            or PaneLayout.ThreeRows
            or PaneLayout.MainLeftTwoRowsRight
            or PaneLayout.MainRightTwoRowsLeft => PaneLayoutMode.ThreePanes,
        _ => PaneLayoutMode.Quad
    };

    protected override bool CanAdoptProps(global::AwAUI.UI.Component next)
        => next is WorkspacePaneGrid;

    protected override bool PropsEqual(global::AwAUI.UI.Component next) => false;

    protected override void AdoptProps(global::AwAUI.UI.Component next)
    {
        if (next is not WorkspacePaneGrid o) return;
        Layout = o.Layout;
        FullLayout = o.FullLayout;
        Group = o.Group;
        Panes = o.Panes;
        PaneKeys = o.PaneKeys;
        ActiveIndex = o.ActiveIndex;
        OnActivate = o.OnActivate;
        if (IsMounted) Invalidate();
    }

    protected override void OnUnmount()
    {
        EndDrag();
        base.OnUnmount();
    }

    internal Node BuildForTests() => Build();

    internal (double[] Rows, double[] Columns) GetCurrentWeightsForTests(PaneLayout? layoutOverride = null)
    {
        var layout = layoutOverride ?? EffectiveLayout;
        var def = MainWindowViewModel.GetPaneLayoutDefinition(layout);
        return ResolveWeights(layout, def);
    }

    internal void ApplySplitterDeltaForTests(bool isRow, int firstIndex, float deltaPx, float usableSize)
    {
        var layout = EffectiveLayout;
        var def = MainWindowViewModel.GetPaneLayoutDefinition(layout);
        var (rows, cols) = ResolveWeights(layout, def);
        ApplySplitterDelta(layout, isRow, firstIndex, rows, cols, deltaPx, usableSize);
    }

    internal static void ClearSavedWeightsForTests() => SavedWeights.Clear();

    private (double[] Rows, double[] Columns) ResolveWeights(PaneLayout layout, PaneLayoutDefinition def)
    {
        double[]? savedRows = null;
        double[]? savedCols = null;
        if (Group != null && Group.PaneWeights.TryGetValue(layout, out var groupWeights))
        {
            savedRows = groupWeights.Rows;
            savedCols = groupWeights.Columns;
        }
        else if (SavedWeights.TryGetValue(layout, out var fallbackWeights))
        {
            savedRows = fallbackWeights.Rows;
            savedCols = fallbackWeights.Columns;
        }

        var rows = new double[def.Rows];
        for (var r = 0; r < def.Rows; r++)
        {
            var value = savedRows != null && savedRows.Length == def.Rows
                ? savedRows[r]
                : (def.RowWeights != null && r < def.RowWeights.Count ? def.RowWeights[r] : 1.0);
            rows[r] = value > 0.01 ? value : 1.0;
        }

        var cols = new double[def.Columns];
        for (var c = 0; c < def.Columns; c++)
        {
            var value = savedCols != null && savedCols.Length == def.Columns
                ? savedCols[c]
                : (def.ColumnWeights != null && c < def.ColumnWeights.Count ? def.ColumnWeights[c] : 1.0);
            cols[c] = value > 0.01 ? value : 1.0;
        }

        return (rows, cols);
    }

    private void SaveWeights(PaneLayout layout, double[] rows, double[] cols)
    {
        var rowsCopy = rows.ToArray();
        var colsCopy = cols.ToArray();
        SavedWeights[layout] = (rowsCopy, colsCopy);
        if (Group != null)
            Group.PaneWeights[layout] = (rowsCopy.ToArray(), colsCopy.ToArray());
    }

    private void ApplySplitterDelta(
        PaneLayout layout,
        bool isRow,
        int firstIndex,
        double[] startRows,
        double[] startCols,
        float deltaPx,
        float usableSize)
    {
        var source = isRow ? startRows : startCols;
        if (firstIndex < 0 || firstIndex + 1 >= source.Length || usableSize <= 1f)
            return;

        var total = 0.0;
        for (var i = 0; i < source.Length; i++) total += source[i];
        if (total <= 0.0) return;

        var pairTotal = source[firstIndex] + source[firstIndex + 1];
        var minWeight = Math.Min(pairTotal * 0.45, Math.Max(0.15, total * 0.12));
        var deltaWeight = (deltaPx / usableSize) * total;
        var nextFirst = Math.Clamp(source[firstIndex] + deltaWeight, minWeight, pairTotal - minWeight);
        var nextSecond = pairTotal - nextFirst;

        var nextRows = startRows.ToArray();
        var nextCols = startCols.ToArray();
        if (isRow)
        {
            nextRows[firstIndex] = nextFirst;
            nextRows[firstIndex + 1] = nextSecond;
        }
        else
        {
            nextCols[firstIndex] = nextFirst;
            nextCols[firstIndex + 1] = nextSecond;
        }

        SaveWeights(layout, nextRows, nextCols);
    }

    protected override Node Build()
    {
        if (Panes.Count == 0) return new Div { Style = "flex:1;" };

        var requestedLayout = EffectiveLayout;
        var layout = Panes.Count < MainWindowViewModel.GetPaneCount(requestedLayout)
            ? MainWindowViewModel.FitLayout(requestedLayout, Panes.Count)
            : requestedLayout;

        if (layout == PaneLayout.Single || Panes.Count == 1)
            return WrapPane(Panes[0], 0, isActive: true, flexValue: 1.0, isSplit: false);

        var def = MainWindowViewModel.GetPaneLayoutDefinition(layout);
        var (rowWeights, colWeights) = ResolveWeights(layout, def);
        var paneCount = Math.Min(def.Slots.Count, Panes.Count);

        Node body = layout switch
        {
            PaneLayout.TwoColumns or PaneLayout.ThreeColumns or PaneLayout.FourColumns
                => BuildLinearStack(layout, isRow: false, paneCount, colWeights),
            PaneLayout.TwoRows or PaneLayout.ThreeRows or PaneLayout.FourRows
                => BuildLinearStack(layout, isRow: true, paneCount, rowWeights),
            PaneLayout.MainLeftTwoRowsRight
                => BuildAsymmetricMainAndStack(layout, mainOnRight: false, stackCount: 2, rowWeights, colWeights),
            PaneLayout.MainRightTwoRowsLeft
                => BuildAsymmetricMainAndStack(layout, mainOnRight: true, stackCount: 2, rowWeights, colWeights),
            PaneLayout.MainLeftThreeRowsRight
                => BuildAsymmetricMainAndStack(layout, mainOnRight: false, stackCount: 3, rowWeights, colWeights),
            PaneLayout.MainRightThreeRowsLeft
                => BuildAsymmetricMainAndStack(layout, mainOnRight: true, stackCount: 3, rowWeights, colWeights),
            PaneLayout.FourGrid
                => BuildFourGrid(layout, rowWeights, colWeights),
            _ => BuildFourGrid(layout, rowWeights, colWeights)
        };

        var root = new Div
        {
            Key = "workspace-pane-grid-root",
            Ref = _hostRef,
            Class = "workspace-pane-grid",
            Style = $"flex:1;min-width:0;min-height:0;padding:{OuterInsetPx:0.#}px;display:flex;flex-direction:column;overflow:visible;box-sizing:border-box;"
        };
        root.Attributes["data-pane-layout"] = layout.ToString();
        root.Attributes["data-pane-count"] = paneCount.ToString(CultureInfo.InvariantCulture);
        root.Attributes["data-pane-rows"] = def.Rows.ToString(CultureInfo.InvariantCulture);
        root.Attributes["data-pane-cols"] = def.Columns.ToString(CultureInfo.InvariantCulture);
        root.Children.Add(body);
        return root;
    }

    private Div BuildLinearStack(PaneLayout layout, bool isRow, int paneCount, double[] weights)
    {
        var direction = isRow ? "column" : "row";
        var container = new Div
        {
            Key = $"pane-linear:{layout}",
            Style = $"flex:1;display:flex;flex-direction:{direction};min-width:0;min-height:0;overflow:visible;"
        };
        container.Attributes["data-axis"] = direction;

        for (var i = 0; i < paneCount; i++)
        {
            if (i > 0)
                container.Children.Add(BuildSplitter(layout, isRow, i - 1, key: $"{(isRow ? "row" : "col")}-{i - 1}"));
            var weight = i < weights.Length ? weights[i] : 1.0;
            container.Children.Add(WrapPane(Panes[i], i, ActiveIndex == i, weight, isSplit: true));
        }

        return container;
    }

    private Div BuildAsymmetricMainAndStack(
        PaneLayout layout,
        bool mainOnRight,
        int stackCount,
        double[] rowWeights,
        double[] colWeights)
    {
        // Slot 0 is always the full-height main pane; slots 1..stackCount are stacked vertically on the opposite side.
        var mainWeight = mainOnRight ? colWeights[1] : colWeights[0];
        var stackWeight = mainOnRight ? colWeights[0] : colWeights[1];

        var mainPane = WrapPane(Panes[0], 0, ActiveIndex == 0, mainWeight, isSplit: true);
        var stackCol = new Div
        {
            Key = $"pane-stack:{layout}",
            Style = $"flex:{FormatFlex(stackWeight)} 1 0;min-width:0;min-height:0;display:flex;flex-direction:column;overflow:visible;"
        };
        stackCol.Attributes["data-axis"] = "column";
        stackCol.Attributes["data-role"] = "secondary-stack";

        for (var r = 0; r < stackCount; r++)
        {
            var paneIdx = r + 1;
            if (paneIdx >= Panes.Count) break;
            if (r > 0)
                stackCol.Children.Add(BuildSplitter(layout, isRow: true, r - 1, key: $"row-{r - 1}"));
            var rowWeight = r < rowWeights.Length ? rowWeights[r] : 1.0;
            stackCol.Children.Add(WrapPane(Panes[paneIdx], paneIdx, ActiveIndex == paneIdx, rowWeight, isSplit: true));
        }

        var row = new Div
        {
            Key = $"pane-asym:{layout}",
            Style = "flex:1;display:flex;flex-direction:row;min-width:0;min-height:0;overflow:visible;"
        };
        row.Attributes["data-axis"] = "row";
        row.Attributes["data-main-side"] = mainOnRight ? "right" : "left";

        if (mainOnRight)
        {
            row.Children.Add(stackCol);
            row.Children.Add(BuildSplitter(layout, isRow: false, firstIndex: 0, key: "col-0"));
            row.Children.Add(mainPane);
        }
        else
        {
            row.Children.Add(mainPane);
            row.Children.Add(BuildSplitter(layout, isRow: false, firstIndex: 0, key: "col-0"));
            row.Children.Add(stackCol);
        }

        return row;
    }

    private Div BuildFourGrid(PaneLayout layout, double[] rowWeights, double[] colWeights)
    {
        var outer = new Div
        {
            Key = $"pane-quad:{layout}",
            Style = "flex:1;display:flex;flex-direction:column;min-width:0;min-height:0;overflow:visible;"
        };
        outer.Attributes["data-axis"] = "column";

        var topRow = new Div
        {
            Key = "pane-quad-row-0",
            Style = $"flex:{FormatFlex(rowWeights[0])} 1 0;min-width:0;min-height:0;display:flex;flex-direction:row;overflow:visible;"
        };
        topRow.Attributes["data-axis"] = "row";
        topRow.Children.Add(WrapPane(Panes[0], 0, ActiveIndex == 0, colWeights[0], isSplit: true));
        topRow.Children.Add(BuildSplitter(layout, isRow: false, firstIndex: 0, key: "col-0-top"));
        topRow.Children.Add(WrapPane(Panes[Math.Min(1, Panes.Count - 1)], 1, ActiveIndex == 1, colWeights[1], isSplit: true));

        var bottomRow = new Div
        {
            Key = "pane-quad-row-1",
            Style = $"flex:{FormatFlex(rowWeights[1])} 1 0;min-width:0;min-height:0;display:flex;flex-direction:row;overflow:visible;"
        };
        bottomRow.Attributes["data-axis"] = "row";
        bottomRow.Children.Add(WrapPane(Panes[Math.Min(2, Panes.Count - 1)], 2, ActiveIndex == 2, colWeights[0], isSplit: true));
        bottomRow.Children.Add(BuildSplitter(layout, isRow: false, firstIndex: 0, key: "col-0-bottom"));
        bottomRow.Children.Add(WrapPane(Panes[Math.Min(3, Panes.Count - 1)], 3, ActiveIndex == 3, colWeights[1], isSplit: true));

        outer.Children.Add(topRow);
        outer.Children.Add(BuildSplitter(layout, isRow: true, firstIndex: 0, key: "row-0"));
        outer.Children.Add(bottomRow);
        return outer;
    }

    private void EndDrag()
    {
        if (!_dragging && _dragPointerId < 0) return;
        _dragging = false;
        _dragStartRows = null;
        _dragStartCols = null;
        if (_dragPointerId >= 0)
        {
            _dragCaptureElement?.ReleasePointerCapture(_dragPointerId);
            _dragPointerId = -1L;
            _dragCaptureElement = null;
        }
    }

    private Div BuildSplitter(PaneLayout layout, bool isRow, int firstIndex, string key)
    {
        var def = MainWindowViewModel.GetPaneLayoutDefinition(layout);
        var splitter = new Div
        {
            Key = $"workspace-splitter:{layout}:{key}",
            Class = isRow ? "workspace-splitter rows" : "workspace-splitter columns",
            Style = isRow
                ? $"height:{SplitterSizePx:0.#}px;min-height:{SplitterSizePx:0.#}px;background:transparent;cursor:ns-resize;display:flex;align-items:center;justify-content:center;flex-shrink:0;"
                : $"width:{SplitterSizePx:0.#}px;min-width:{SplitterSizePx:0.#}px;background:transparent;cursor:ew-resize;display:flex;align-items:center;justify-content:center;flex-shrink:0;",
            OnPointerDown = e =>
            {
                if (e.Button != global::AwAUI.Platform.PointerButtons.Left) return;
                e.StopPropagation();
                var (rows, cols) = ResolveWeights(layout, def);
                _dragging = true;
                _dragIsRow = isRow;
                _dragFirstIndex = firstIndex;
                _dragLayout = layout;
                _dragStartCoord = isRow ? e.Position.Y : e.Position.X;
                _dragStartRows = rows;
                _dragStartCols = cols;
                _dragPointerId = e.PointerId;
                _dragCaptureElement = e.CurrentTarget;
                e.CurrentTarget?.SetPointerCapture(e.PointerId);
            },
            OnPointerMove = e =>
            {
                if (!_dragging || _dragStartRows == null || _dragStartCols == null) return;
                if ((e.Buttons & global::AwAUI.Platform.PointerButtons.Left) == 0)
                {
                    EndDrag();
                    return;
                }
                var delta = (_dragIsRow ? e.Position.Y : e.Position.X) - _dragStartCoord;
                var usableSize = MeasureUsableAxisSize(_dragLayout, _dragIsRow);
                ApplySplitterDelta(_dragLayout, _dragIsRow, _dragFirstIndex, _dragStartRows, _dragStartCols, delta, usableSize);
                Invalidate();
            },
            OnPointerUp = _ => EndDrag(),
            OnPointerCancel = _ => EndDrag()
        };
        splitter.Attributes["title"] = isRow ? "拖动调整上下分屏比例" : "拖动调整左右分屏比例";
        splitter.Attributes["data-splitter"] = isRow ? "row" : "column";
        splitter.Attributes["data-splitter-index"] = firstIndex.ToString(CultureInfo.InvariantCulture);
        return splitter;
    }

    private float MeasureUsableAxisSize(PaneLayout layout, bool isRow)
    {
        var def = MainWindowViewModel.GetPaneLayoutDefinition(layout);
        var tracks = isRow ? def.Rows : def.Columns;
        var rect = _hostRef.Current?.GetBoundingClientRect();
        var raw = rect is { Width: > 1f, Height: > 1f }
            ? (isRow ? rect.Value.Height : rect.Value.Width)
            : (isRow ? 640f : 960f);
        var chrome = OuterInsetPx * 2f + SplitterSizePx * Math.Max(0, tracks - 1);
        return MathF.Max(120f, raw - chrome);
    }

    private Div WrapPane(Node content, int index, bool isActive, double flexValue, bool isSplit = false)
    {
        var paneKey = PaneKeys != null && index >= 0 && index < PaneKeys.Count && !string.IsNullOrWhiteSpace(PaneKeys[index])
            ? PaneKeys[index]
            : index.ToString(CultureInfo.InvariantCulture);

        if (!isSplit)
        {
            var single = new Div
            {
                Key = $"pane-host:{paneKey}",
                Style = $"flex:{FormatFlex(flexValue)} 1 0;min-width:0;min-height:0;position:relative;border-radius:0;background:transparent;display:flex;flex-direction:column;overflow:visible;"
            };
            single.Attributes["data-pane-index"] = index.ToString(CultureInfo.InvariantCulture);
            single.Attributes["data-pane-active"] = "true";
            single.Attributes["data-pane-key"] = paneKey;
            single.Children.Add(content);
            return single;
        }

        var dark = ThemeStylesheet.IsDark;
        var activeShadow = dark
            ? "0 0 0 0.5px rgba(255,255,255,0.14), 0 0 8px 0 rgba(0,0,0,0.45)"
            : "var(--shadow-workspace)";
        var shadow = isActive ? activeShadow : "none";

        // Outer .workspace-shadow host keeps overflow:visible so shadow renders cleanly into the 12px outer inset / 24px splitter gap.
        var shadowHost = new Div
        {
            Key = $"pane-host:{paneKey}",
            Class = isActive ? "workspace-surface split active workspace-shadow" : "workspace-surface split workspace-shadow",
            Style = $"flex:{FormatFlex(flexValue)} 1 0;margin:0;min-width:0;min-height:0;position:relative;border-radius:10px;background:var(--workspace-surface-bg);box-shadow:{shadow};overflow:visible;display:flex;flex-direction:column;transition:box-shadow 120ms ease;",
            OnPointerDown = _ => { if (!isActive) OnActivate?.Invoke(index); }
        };
        shadowHost.Attributes["data-pane-index"] = index.ToString(CultureInfo.InvariantCulture);
        shadowHost.Attributes["data-pane-active"] = isActive ? "true" : "false";
        shadowHost.Attributes["data-pane-key"] = paneKey;
        shadowHost.Attributes["data-pane-weight"] = FormatFlex(flexValue);

        // Inner .workspace-content clips children to the rounded surface independently of shadow.
        var clipInner = new Div
        {
            Class = "workspace-content",
            Style = "flex:1;min-width:0;min-height:0;position:relative;border-radius:10px;overflow:hidden;display:flex;flex-direction:column;"
        };
        clipInner.Children.Add(content);

        if (!isActive)
        {
            var dimBg = dark ? "#0D0F14" : "#E1E3E6";
            clipInner.Children.Add(new Div
            {
                Class = "workspace-inactive-overlay",
                Style = $"position:absolute;inset:0;background:{dimBg};opacity:0.15;pointer-events:none;border-radius:10px;transition:opacity 120ms ease;"
            });
        }

        shadowHost.Children.Add(clipInner);
        return shadowHost;
    }

    private static string FormatFlex(double value)
        => Math.Max(0.05, value).ToString("0.###", CultureInfo.InvariantCulture);
}
