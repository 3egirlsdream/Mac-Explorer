using System.Globalization;
using Avalonia;
using Avalonia.Media;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using MacExplorer.Services.Preview;

namespace MacExplorer.Views;

internal partial class DiffPreviewView
{
    private sealed class NumberMargin(DiffPreviewView owner, Pane pane) : AbstractMargin
    {
        private const double LeftPad = 8;
        private const double ColGap = 8;
        private const double SignWidth = 16;

        internal string? GetNumber(int documentLine) => pane.Lines is { } lines && documentLine > 0 && documentLine <= lines.Length
            ? lines[documentLine - 1]?.Number?.ToString(CultureInfo.InvariantCulture) : null;

        protected override Size MeasureOverride(Size availableSize)
        {
            var digitSize = Math.Max(10, pane.Editor.FontSize - 1);
            if (pane.UnifiedLines is { } unified)
            {
                var maxOld = unified.Select(line => line.OldNumber ?? 0).DefaultIfEmpty(0).Max();
                var maxNew = unified.Select(line => line.NewNumber ?? 0).DefaultIfEmpty(0).Max();
                var oldDigits = Math.Max(2, maxOld.ToString(CultureInfo.InvariantCulture).Length);
                var newDigits = Math.Max(2, maxNew.ToString(CultureInfo.InvariantCulture).Length);
                var wOld = Format(new string('9', oldDigits), digitSize, Brushes.Gray).Width;
                var wNew = Format(new string('9', newDigits), digitSize, Brushes.Gray).Width;
                return new Size(LeftPad + wOld + ColGap + wNew + ColGap + SignWidth, 0);
            }
            var max = pane.Lines?.Select(line => line?.Number ?? 0).DefaultIfEmpty(0).Max() ?? 0;
            var numWidth = Format(new string('9', Math.Max(2, max.ToString(CultureInfo.InvariantCulture).Length)),
                owner._gitStyle ? digitSize : pane.Editor.FontSize, Brushes.Gray).Width;
            return owner._gitStyle
                ? new Size(LeftPad + numWidth + ColGap + SignWidth, 0)
                : new Size(numWidth + LeftPad, 0);
        }

        public override void Render(DrawingContext context)
        {
            if (TextView is not { VisualLinesValid: true } view) return;
            var muted = owner.Brush("TextDisabledBrush") ?? owner.Brush("TextMutedBrush") ?? Brushes.Gray;
            var success = owner.Brush("SuccessBrush") ?? Brushes.Green;
            var danger = owner.Brush("DangerBrush") ?? Brushes.Red;
            var fontSize = owner._gitStyle ? Math.Max(10, pane.Editor.FontSize - 1) : pane.Editor.FontSize;

            if (pane.UnifiedLines is { } unified)
            {
                var maxOld = unified.Select(line => line.OldNumber ?? 0).DefaultIfEmpty(0).Max();
                var maxNew = unified.Select(line => line.NewNumber ?? 0).DefaultIfEmpty(0).Max();
                var wOld = Format(new string('9', Math.Max(2, maxOld.ToString(CultureInfo.InvariantCulture).Length)), fontSize, muted).Width;
                var wNew = Format(new string('9', Math.Max(2, maxNew.ToString(CultureInfo.InvariantCulture).Length)), fontSize, muted).Width;
                foreach (var line in view.VisualLines)
                {
                    var index = line.FirstDocumentLine.LineNumber - 1;
                    if (index < 0 || index >= unified.Length) continue;
                    var row = unified[index];
                    DrawGutterBackground(context, view, line, row.Kind, false);
                    var numBrush = row.Kind == DiffLineKind.Added ? success : row.Kind == DiffLineKind.Removed ? danger : muted;
                    var top = line.GetTextLineVisualYPosition(line.TextLines[0], VisualYPosition.TextTop) - view.VerticalOffset;
                    if (row.OldNumber is { } oldNum)
                    {
                        var t = Format(oldNum.ToString(CultureInfo.InvariantCulture), fontSize, numBrush);
                        context.DrawText(t, new Point(LeftPad + wOld - t.Width, top));
                    }
                    if (row.NewNumber is { } newNum)
                    {
                        var t = Format(newNum.ToString(CultureInfo.InvariantCulture), fontSize, numBrush);
                        context.DrawText(t, new Point(LeftPad + wOld + ColGap + wNew - t.Width, top));
                    }
                    DrawSign(context, row.Kind, LeftPad + wOld + ColGap + wNew + ColGap, top, fontSize, success, danger);
                }
                return;
            }

            foreach (var line in view.VisualLines)
            {
                var index = line.FirstDocumentLine.LineNumber - 1;
                var kind = pane.Kind(index);
                if (owner._gitStyle)
                    DrawGutterBackground(context, view, line, kind, pane.IsEmptyPadding(index));
                var top = line.GetTextLineVisualYPosition(line.TextLines[0], VisualYPosition.TextTop) - view.VerticalOffset;
                var number = GetNumber(line.FirstDocumentLine.LineNumber);
                if (number != null)
                {
                    var numBrush = owner._gitStyle
                        ? (kind == DiffLineKind.Added ? success : kind == DiffLineKind.Removed ? danger : muted)
                        : (owner.Brush("TextMutedBrush") ?? Brushes.Gray);
                    var text = Format(number, fontSize, numBrush);
                    var numRight = owner._gitStyle ? Bounds.Width - SignWidth - 4 : Bounds.Width;
                    context.DrawText(text, new Point(Math.Max(0, numRight - text.Width), top));
                }
                if (owner._gitStyle)
                    DrawSign(context, kind, Bounds.Width - SignWidth, top, fontSize, success, danger);
            }
        }

        private void DrawGutterBackground(DrawingContext context, TextView view, VisualLine line, DiffLineKind kind, bool empty)
        {
            var bgKey = kind switch
            {
                DiffLineKind.Added => "DiffAddedGutterBrush",
                DiffLineKind.Removed => "DiffRemovedGutterBrush",
                DiffLineKind.Hunk => "DiffHunkBgBrush",
                _ => empty ? "DiffEmptyBgBrush" : null
            };
            if (bgKey == null || owner.Brush(bgKey) is not { } bg) return;
            var rect = new Rect(0, line.VisualTop - view.VerticalOffset, Bounds.Width + Margin.Right, line.Height);
            context.FillRectangle(bg, rect);
        }

        private void DrawSign(DrawingContext context, DiffLineKind kind, double x, double top, double fontSize, IBrush success, IBrush danger)
        {
            var sign = kind == DiffLineKind.Added ? "+" : kind == DiffLineKind.Removed ? "−" : null;
            if (sign == null) return;
            var brush = kind == DiffLineKind.Added ? success : danger;
            var text = Format(sign, fontSize, brush, FontWeight.SemiBold);
            context.DrawText(text, new Point(x + (SignWidth - text.Width) / 2, top));
        }

        private FormattedText Format(string text, double fontSize, IBrush brush, FontWeight weight = FontWeight.Normal) => new(
            text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(pane.Editor.FontFamily, FontStyle.Normal, weight), fontSize, brush);
    }
}
