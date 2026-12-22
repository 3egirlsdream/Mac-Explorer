using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using MacExplorer.Models;

namespace MacExplorer.Controls;

/// <summary>Compact grid and equal-height waterfall card painting, matching Watermark.Win's photo wall styling.</summary>
public sealed partial class FastFileList
{
    private static readonly IBrush CardLightMatte = new SolidColorBrush(Color.Parse("#F2F3F6"));
    private static readonly IBrush CardDarkMatte = new SolidColorBrush(Color.Parse("#23252A"));
    private static readonly IBrush CardTypeBadgeFill = new SolidColorBrush(Color.FromArgb(164, 15, 18, 24));
    private static readonly IBrush CardSelectedTint = new SolidColorBrush(Color.FromArgb(24, 36, 99, 212));
    private static readonly Pen CardLightHairlinePen = new(new SolidColorBrush(Color.FromArgb(22, 15, 23, 42)), 1);
    private static readonly Pen CardDarkHairlinePen = new(new SolidColorBrush(Color.FromArgb(36, 255, 255, 255)), 1);
    private static readonly Pen CardHoverPen = new(new SolidColorBrush(Color.FromArgb(120, 36, 99, 212)), 1.5);
    private static readonly Pen CardSelectedPen = new(new SolidColorBrush(Color.Parse("#2463D4")), 2);
    private static readonly Pen CardSelectedInnerPen = new(new SolidColorBrush(Color.FromArgb(148, 255, 255, 255)), 1);
    private static readonly BoxShadows CardHoverShadow = BoxShadows.Parse("0 3 10 -2 #1F0F172A, 0 1 3 0 #140F172A");
    private static readonly BoxShadows CardSelectedShadow = BoxShadows.Parse("0 3 12 -2 #362463D4, 0 1 4 0 #1E2463D4");
    private static readonly IBrush CardNameGradient = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Colors.Transparent, 0),
            new GradientStop(Color.FromArgb(115, 0, 0, 0), 0.45),
            new GradientStop(Color.FromArgb(196, 0, 0, 0), 1)
        }
    };

    private readonly record struct CardTextKey(string Text, int Width, double Size, bool LightInk, FontWeight Weight);

    private readonly Dictionary<CardTextKey, TextLayout> _cardTextLayouts = [];
    private readonly Queue<CardTextKey> _cardTextOrder = new();

    private double CardCornerRadius => GridDensity == GridDensity.UltraCompact ? 5.0 : 8.0;

    internal Rect CardBounds(int index) => RowBounds(index).Deflate(1);

    private static Rect CardCaptionBoundsFromRect(Rect card)
    {
        var bandHeight = Math.Min(card.Height, card.Height <= 96 ? 22 : 26);
        return new Rect(card.X, card.Bottom - bandHeight, card.Width, bandHeight);
    }

    private Rect CardCaptionBounds(int index) => CardCaptionBoundsFromRect(CardBounds(index));

    private static Rect CardIconBounds(Rect card, bool showCaption)
    {
        var captionReserve = showCaption ? (card.Height <= 96 ? 18 : 22) : 0;
        var iconArea = new Rect(card.X, card.Y, card.Width, Math.Max(16, card.Height - captionReserve));
        var iconEdge = Math.Clamp(Math.Min(iconArea.Width, iconArea.Height) * 0.64, 18, 128);
        return new Rect(
            iconArea.Center.X - iconEdge / 2,
            iconArea.Center.Y - iconEdge / 2,
            iconEdge,
            iconEdge);
    }

    private void ClearCardTextLayouts()
    {
        foreach (var layout in _cardTextLayouts.Values) layout.Dispose();
        _cardTextLayouts.Clear();
        _cardTextOrder.Clear();
    }

    private TextLayout FormatCardText(string text, double maxWidth, double fontSize, bool whiteInk, FontWeight weight, bool quantizeWidth = true)
    {
        var raw = Math.Max(1, (int)Math.Floor(maxWidth));
        var width = quantizeWidth && raw >= 16 ? (raw / 8) * 8 : raw;
        var key = new CardTextKey(text, width, fontSize, whiteInk, weight);
        if (_cardTextLayouts.TryGetValue(key, out var existing)) return existing;
        var brush = whiteInk ? Brushes.White : (Foreground ?? Brushes.Black);
        var layout = new TextLayout(text, new Typeface(FontFamily, weight: weight), fontSize, brush,
            textTrimming: TextTrimming.CharacterEllipsis, maxWidth: width, maxLines: 1);
        _cardTextLayouts[key] = layout;
        _cardTextOrder.Enqueue(key);
        if (_cardTextLayouts.Count > TextCacheLimit && _cardTextLayouts.Remove(_cardTextOrder.Dequeue(), out var expired))
            expired.Dispose();
        return layout;
    }

    private static string ResolveCardFormatBadge(FileSystemEntry entry)
    {
        if (entry.IsDirectory || entry.IsVirtual) return string.Empty;
        var ext = string.IsNullOrEmpty(entry.Extension) ? Path.GetExtension(entry.Name) : entry.Extension;
        if (string.IsNullOrEmpty(ext)) return string.Empty;
        var trimmed = ext.TrimStart('.').ToUpperInvariant();
        if (trimmed.Length == 0 || trimmed.Length > 5) return string.Empty;
        return trimmed == "JPG" ? "JPEG" : trimmed;
    }

    private static void DrawCardFilledImage(DrawingContext context, Bitmap image, Rect frame)
    {
        var width = image.Size.Width;
        var height = image.Size.Height;
        if (frame.Width <= 0 || frame.Height <= 0 || width <= 0 || height <= 0) return;
        var scale = Math.Max(frame.Width / width, frame.Height / height);
        var srcWidth = frame.Width / scale;
        var srcHeight = frame.Height / scale;
        var srcX = (width - srcWidth) / 2;
        var srcY = (height - srcHeight) / 2;
        context.DrawImage(image, new Rect(srcX, srcY, srcWidth, srcHeight), frame);
    }

    private void RenderCardGridEntry(DrawingContext context, int index)
        => RenderCardGridEntryAt(context, index, CardBounds(index), drawShadow: !_isSizing, chromeAlpha: 1.0, drawText: true);

    private void RenderCardGridEntryAt(DrawingContext context, int index, Rect card, bool drawShadow, double chromeAlpha, bool drawText = true)
    {
        var entry = _rows[index];
        if (card.Width <= 1 || card.Height <= 1) return;

        var dark = ActualThemeVariant == ThemeVariant.Dark;
        var radius = CardCornerRadius;
        var shape = new RoundedRect(card, radius);
        var selected = IsRowSelected(entry);
        var hovered = drawShadow && _pointerPosition is { } point && card.Contains(point);
        var isDrop = entry.FullPath == _dropPath;
        var matte = dark ? CardDarkMatte : CardLightMatte;

        using var opacity = entry.IsCut ? context.PushOpacity(0.45) : default;
        var shadow = drawShadow ? (selected ? CardSelectedShadow : hovered ? CardHoverShadow : default) : default;
        if (chromeAlpha >= 0.999)
        {
            context.DrawRectangle(matte, null, shape, shadow);
        }
        else if (chromeAlpha > 0.01)
        {
            using var matteOpacity = context.PushOpacity(chromeAlpha);
            context.DrawRectangle(matte, null, shape);
        }

        var image = _images.Get(entry, _folderCoversEnabled, out var isThumbnail);
        var isFullBleedThumbnail = image != null && isThumbnail && !entry.IsDirectory;
        var showCaption = drawText && card.Height >= 42 && entry.FullPath != EditingPath;
        var needsClip = isFullBleedThumbnail || selected || isDrop;

        using (needsClip ? context.PushClip(shape) : default)
        {
            if (isFullBleedThumbnail)
            {
                DrawCardFilledImage(context, image!, card);
            }
            else
            {
                var iconRect = CardIconBounds(card, card.Height >= 42 && entry.FullPath != EditingPath);
                if (TryDeferPortfolioIcon(entry, iconRect))
                {
                    // Portfolio hover animates unclipped above neighbouring cards at the end of Render.
                }
                else if (TryDrawPortfolioLive(context, entry, iconRect))
                {
                }
                else if (image != null)
                {
                    var scale = Math.Min(iconRect.Width / image.Size.Width, iconRect.Height / image.Size.Height);
                    var size = new Size(image.Size.Width * scale, image.Size.Height * scale);
                    var destination = new Rect(iconRect.Center - new Vector(size.Width / 2, size.Height / 2), size);
                    context.DrawImage(image, destination);
                }
                else
                {
                    using var transform = context.PushTransform(
                        Matrix.CreateScale(iconRect.Width / 24, iconRect.Height / 24)
                        * Matrix.CreateTranslation(iconRect.X, iconRect.Y));
                    context.DrawGeometry(Secondary, null, entry.DetailsIconSource.IsDirectory ? _folderFallback : _fileFallback);
                }
            }

            if (entry.IsCloudDownloading)
            {
                var waveBounds = isFullBleedThumbnail
                    ? card
                    : CardIconBounds(card, card.Height >= 42 && entry.FullPath != EditingPath);
                CloudIconOverlay.DrawWaveOverlay(
                    context, waveBounds, _cloudWavePhase,
                    CloudIconOverlay.ResolveAccentColor(this),
                    isCompact: Math.Min(waveBounds.Width, waveBounds.Height) < 28);
            }
            else if (entry.IsCloudOnly && card.Width >= 28 && card.Height >= 28)
            {
                var badgeBounds = isFullBleedThumbnail
                    ? card.Deflate(6)
                    : CardIconBounds(card, card.Height >= 42 && entry.FullPath != EditingPath);
                CloudIconOverlay.DrawCloudBadge(
                    context, badgeBounds,
                    isLarge: Math.Min(badgeBounds.Width, badgeBounds.Height) >= 36,
                    isDark: dark,
                    avoidTopRight: !NameOnly && entry.HasStatusBadge);
            }

            if (selected)
                context.DrawRectangle(CardSelectedTint, null, card);
            if (isDrop && DropBrush != null)
                context.DrawRectangle(DropBrush, null, card);

            if (drawText && chromeAlpha > 0.01)
            {
                using var chromeOpacity = chromeAlpha < 0.999 ? context.PushOpacity(chromeAlpha) : default;

                // Top-left format badge (constant width cache key so JPEG/PNG shape once per view).
                if (card.Width >= 56 && card.Height >= 56)
                {
                    var badgeText = ResolveCardFormatBadge(entry);
                    if (badgeText.Length > 0)
                    {
                        var maxBadgeWidth = Math.Max(0, card.Width - (entry.HasStatusBadge ? 34 : 14));
                        if (maxBadgeWidth >= 24)
                        {
                            var badgeLayout = FormatCardText(badgeText, 64, 10, whiteInk: true, FontWeight.SemiBold, quantizeWidth: false);
                            var badgeWidth = Math.Min(maxBadgeWidth, Math.Ceiling(badgeLayout.Width) + 10);
                            var badgeRect = new Rect(card.X + 6, card.Y + 6, badgeWidth, 16);
                            context.DrawRectangle(CardTypeBadgeFill, null, new RoundedRect(badgeRect, 4));
                            badgeLayout.Draw(context, new Point(badgeRect.X + 5, badgeRect.Center.Y - badgeLayout.Height / 2));
                        }
                    }
                }

                // Bottom filename overlay (gradient + white ink on thumbnails; clean theme ink on icon cards).
                if (showCaption && card.Width >= 28)
                {
                    var fontSize = card.Height <= 96 ? 10.5 : card.Height <= 140 ? 11.5 : 12.5;
                    var paddingX = card.Width <= 64 ? 4.0 : 8.0;
                    var textMaxWidth = Math.Max(1, card.Width - paddingX * 2);
                    if (isFullBleedThumbnail)
                    {
                        var gradientHeight = Math.Min(card.Height, card.Height <= 96 ? 26 : 34);
                        var band = new Rect(card.X, card.Bottom - gradientHeight, card.Width, gradientHeight);
                        context.DrawRectangle(CardNameGradient, null, band);
                        var text = FormatCardText(entry.DisplayName, textMaxWidth, fontSize, whiteInk: true, FontWeight.Medium);
                        var bottomPad = card.Height <= 96 ? 4 : 5;
                        text.Draw(context, new Point(card.X + paddingX, card.Bottom - text.Height - bottomPad));
                    }
                    else
                    {
                        var text = FormatCardText(entry.DisplayName, textMaxWidth, fontSize, whiteInk: false, FontWeight.Medium);
                        var bottomPad = card.Height <= 96 ? 4 : 6;
                        var textX = card.X + Math.Max(paddingX, Math.Round((card.Width - Math.Min(textMaxWidth, text.Width)) / 2));
                        text.Draw(context, new Point(textX, card.Bottom - text.Height - bottomPad));
                    }
                }

                // Top-right status badge (Git or plugin decoration) inside card.
                if (!NameOnly && entry.HasStatusBadge && card.Width >= 40 && card.Height >= 40)
                {
                    const double badgeSize = 16;
                    var badgeRect = new Rect(card.Right - badgeSize - 6, card.Y + 6, badgeSize, badgeSize);
                    var colorKey = entry.StatusBadgeColor;
                    if (!GitBadgeBrushes.TryGetValue(colorKey, out var badgeBrush))
                    {
                        try { badgeBrush = Brush.Parse(colorKey); } catch { badgeBrush = Brush.Parse("#E2B714"); }
                        GitBadgeBrushes[colorKey] = badgeBrush;
                    }
                    context.DrawRectangle(badgeBrush, GitBadgePenGrid,
                        badgeRect.Deflate(0.75), (badgeSize - 1.5) / 2, (badgeSize - 1.5) / 2);
                    var badgeText = entry.StatusBadgeText;
                    var badgeKey = (true, badgeText);
                    if (!_badges.TryGetValue(badgeKey, out var glyph))
                        _badges[badgeKey] = glyph = Format(badgeText, 9, Brushes.White, double.PositiveInfinity, weight: FontWeight.Bold);
                    glyph.Draw(context, new Point(
                        Math.Round(badgeRect.Center.X - Math.Ceiling(glyph.Width) / 2),
                        Math.Round(badgeRect.Center.Y - Math.Ceiling(glyph.Height) / 2)));
                }
            }
        }

        // Card border & selection/focus ring.
        if (selected)
        {
            context.DrawRectangle(null, CardSelectedPen, new RoundedRect(card.Deflate(1), radius));
            context.DrawRectangle(null, CardSelectedInnerPen, new RoundedRect(card.Deflate(2.5), Math.Max(0, radius - 2)));
        }
        else if (chromeAlpha > 0.01 && (hovered || GridDensity != GridDensity.UltraCompact))
        {
            var pen = hovered ? CardHoverPen : (dark ? CardDarkHairlinePen : CardLightHairlinePen);
            using var borderOpacity = chromeAlpha < 0.999 ? context.PushOpacity(chromeAlpha) : default;
            context.DrawRectangle(null, pen, new RoundedRect(card.Deflate(0.5), radius));
        }

        if (drawShadow && HasKeyboardFocus(entry) && FocusRing != null)
            context.DrawRectangle(null, new Pen(FocusRing, 2), new RoundedRect(card.Deflate(0.5), radius));
    }

    private void RenderCardSkeleton(DrawingContext context)
    {
        var gap = Math.Max(4, FastFileListLayout.GetGap(GridDensity));
        var side = FastFileListLayout.CardSidePadding;
        var innerWidth = Math.Max(1, Bounds.Width - side * 2);
        var edge = Math.Min(innerWidth, Math.Max(32, GridIconSize));
        var columns = Math.Max(1, (int)Math.Floor((innerWidth + gap) / (edge + gap)));
        var tileWidth = (innerWidth - gap * (columns - 1)) / columns;
        var tileHeight = GridLayoutStyle == GridLayoutStyle.Waterfall ? edge : tileWidth;
        var radius = CardCornerRadius;
        var rows = 0;
        for (var y = FastFileListLayout.CardTopPadding; y < Bounds.Height; y += tileHeight + gap)
        {
            rows++;
            for (var col = 0; col < columns; col++)
            {
                var rect = new Rect(side + col * (tileWidth + gap), y, tileWidth, tileHeight).Deflate(1);
                if (rect.Width > 0 && rect.Height > 0)
                    context.DrawRectangle(Secondary, null, new RoundedRect(rect, radius));
            }
        }
        LastRenderedSkeletonRowCount = rows;
    }
}
