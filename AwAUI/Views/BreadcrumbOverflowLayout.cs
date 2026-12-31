using System;
using System.Collections.Generic;
using MacExplorer.Models;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// Result of 1:1 width-based breadcrumb overflow calculation matching Views/BreadcrumbOverflowPanel.cs.
/// </summary>
public readonly record struct BreadcrumbOverflowResult(
    int HiddenCount,
    bool ShowOverflowButton,
    float? LastSegmentLabelMaxWidth,
    float TotalNaturalWidth);

/// <summary>
/// Pure width-driven breadcrumb overflow calculator porting Views/BreadcrumbOverflowPanel.cs.
/// Keeps trailing path segments intact at their natural width, folds only left-end overflow into
/// the single overflow button, and truncates only the last segment when it alone exceeds available width.
/// </summary>
public static class BreadcrumbOverflowLayout
{
    public const float OverflowSlotWidth = 28f;
    public const float OverflowButtonWidth = 22f;
    public const float OverflowButtonMarginRight = 6f;
    public const float TrailingBlankWidth = 24f;
    public const float BarHorizontalPadding = 8f;
    public const float LabelHorizontalPadding = 12f;
    public const float DropdownWidth = 22f;
    public const float SeparatorWidth = 22f;
    public const float MinLastLabelWidth = 24f;
    public const float FontSizePx = 12f;

    public static string ResolveSegmentLabel(BreadcrumbSegment seg)
    {
        if (seg.FullPath == "/" && (string.IsNullOrWhiteSpace(seg.DisplayName) || seg.DisplayName == "/"))
            return "Macintosh HD";
        if (!string.IsNullOrWhiteSpace(seg.DisplayName))
            return seg.DisplayName;
        if (!string.IsNullOrWhiteSpace(seg.Name))
            return seg.Name;
        return seg.FullPath == "/" ? "Macintosh HD" : seg.FullPath;
    }

    public static float EstimateLabelTextWidth(string text, bool isLast, float fontSize = FontSizePx)
    {
        if (string.IsNullOrEmpty(text))
            return 0f;

        var width = 0f;
        foreach (var rune in text.EnumerateRunes())
        {
            var cp = rune.Value;
            if (IsWideGlyph(cp))
            {
                width += fontSize * 1.02f;
            }
            else if (cp <= 0x7F)
            {
                width += (char)cp switch
                {
                    'i' or 'j' or 'l' or 'I' or '.' or ',' or ':' or ';' or '\'' or '!' or '|' => fontSize * 0.30f,
                    'f' or 'r' or 't' or '(' or ')' or '[' or ']' or '/' or '\\' or ' ' => fontSize * 0.36f,
                    '-' => fontSize * 0.42f,
                    'm' or 'w' => fontSize * 0.86f,
                    'M' or 'W' => fontSize * 0.94f,
                    >= 'A' and <= 'Z' => fontSize * 0.68f,
                    _ => fontSize * 0.56f
                };
            }
            else
            {
                width += fontSize * 0.64f;
            }
        }

        if (isLast)
            width *= 1.04f;

        // Small subpixel buffer so natural segments do not clip on HarfBuzz/Skia rounding.
        return MathF.Ceiling(width + 2f);
    }

    public static float EstimateItemWidth(BreadcrumbSegment segment, bool isLast)
    {
        var label = ResolveSegmentLabel(segment);
        var labelWidth = EstimateLabelTextWidth(label, isLast);
        var trailingWidth = isLast ? 0f : (segment.HasDropdown ? DropdownWidth : SeparatorWidth);
        return labelWidth + LabelHorizontalPadding + trailingWidth;
    }

    public static BreadcrumbOverflowResult Compute(
        IReadOnlyList<BreadcrumbSegment> segments,
        float availableWidth,
        Func<int, float?>? measuredItemWidthProvider = null)
    {
        var count = segments.Count;
        if (count == 0)
            return new BreadcrumbOverflowResult(0, false, null, 0f);

        var widths = new float[count];
        var totalNaturalWidth = 0f;
        for (var i = 0; i < count; i++)
        {
            var isLast = i == count - 1;
            var measured = measuredItemWidthProvider?.Invoke(i);
            var w = measured is { } mw && mw > 0f && float.IsFinite(mw)
                ? mw
                : EstimateItemWidth(segments[i], isLast);
            widths[i] = w;
            totalNaturalWidth += w;
        }

        if (availableWidth <= 0f || !float.IsFinite(availableWidth) || totalNaturalWidth <= availableWidth)
            return new BreadcrumbOverflowResult(0, false, null, totalNaturalWidth);

        if (count == 1)
        {
            var maxSingleLabel = MathF.Max(MinLastLabelWidth, availableWidth - LabelHorizontalPadding);
            return new BreadcrumbOverflowResult(0, false, maxSingleLabel, totalNaturalWidth);
        }

        var availableAfterOverflow = MathF.Max(0f, availableWidth - OverflowSlotWidth);
        var lastNaturalWidth = widths[count - 1];
        var lastNeedsTruncation = lastNaturalWidth > availableAfterOverflow;
        var lastLabelMaxCandidate = MathF.Max(MinLastLabelWidth, availableAfterOverflow - LabelHorizontalPadding);
        var effectiveLastWidth = lastNeedsTruncation
            ? MathF.Min(lastNaturalWidth, lastLabelMaxCandidate + LabelHorizontalPadding)
            : lastNaturalWidth;

        var remaining = availableAfterOverflow;
        var hidden = count;
        for (var i = count - 1; i >= 0; i--)
        {
            var w = i == count - 1 ? effectiveLastWidth : widths[i];
            if (i != count - 1 && w > remaining)
                break;
            remaining -= w;
            hidden = i;
        }

        hidden = Math.Clamp(hidden, 1, count - 1);
        float? lastLabelMaxWidth = lastNeedsTruncation ? lastLabelMaxCandidate : null;
        return new BreadcrumbOverflowResult(hidden, true, lastLabelMaxWidth, totalNaturalWidth);
    }

    private static bool IsWideGlyph(int cp)
        => (cp >= 0x1100 && cp <= 0x115F)
           || (cp >= 0x2E80 && cp <= 0xA4CF)
           || (cp >= 0xAC00 && cp <= 0xD7A3)
           || (cp >= 0xF900 && cp <= 0xFAFF)
           || (cp >= 0xFE10 && cp <= 0xFE6F)
           || (cp >= 0xFF00 && cp <= 0xFF60)
           || (cp >= 0xFFE0 && cp <= 0xFFE6)
           || (cp >= 0x1F300 && cp <= 0x1FAFF)
           || (cp >= 0x20000 && cp <= 0x2FFFD);
}
