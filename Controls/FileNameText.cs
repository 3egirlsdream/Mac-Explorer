using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;

namespace MacExplorer.Controls;

public enum FileNameTruncationMode
{
    Middle,
    End
}

/// <summary>Fits file names to their actual text layout using middle (macOS) or end (Windows) ellipsis.</summary>
public sealed class FileNameText : TextBlock
{
    internal const string SettingKey = "file_name_truncation_mode";

    private static FileNameTruncationMode _mode = FileNameTruncationMode.Middle;
    private FileNameTruncationMode _appliedMode = _mode;
    private bool _subscribed;

    public static FileNameTruncationMode Mode
    {
        get => _mode;
        set
        {
            var normalized = Enum.IsDefined(value) ? value : FileNameTruncationMode.Middle;
            if (_mode == normalized) return;
            _mode = normalized;
            ModeChanged?.Invoke();
        }
    }

    public static event Action? ModeChanged;

    public FileNameText() => TextTrimming = TextTrimming.CharacterEllipsis;

    protected override Type StyleKeyOverride => typeof(TextBlock);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_subscribed)
        {
            ModeChanged += OnTruncationModeChanged;
            _subscribed = true;
        }
        if (_appliedMode != _mode)
        {
            _appliedMode = _mode;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_subscribed)
        {
            ModeChanged -= OnTruncationModeChanged;
            _subscribed = false;
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void OnTruncationModeChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnTruncationModeChanged);
            return;
        }
        if (_appliedMode == _mode) return;
        _appliedMode = _mode;
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override TextLayout CreateTextLayout(string? text)
    {
        var activeMode = _mode;
        _appliedMode = activeMode;
        if (activeMode == FileNameTruncationMode.End && MaxLines == 1)
            return base.CreateTextLayout(text);

        using var original = base.CreateTextLayout(text);
        // TextBlock's run cache belongs to the original text, so abbreviated
        // candidates need their own shaped runs while sharing its constraints.
        return CreateLayout(text ?? "", value => new TextLayout(value,
            new Typeface(FontFamily, FontStyle, FontWeight, FontStretch), FontSize, Foreground,
            textAlignment: TextAlignment, textWrapping: TextWrapping,
            textDecorations: TextDecorations, flowDirection: FlowDirection,
            lineHeight: LineHeight, letterSpacing: LetterSpacing,
            maxWidth: original.MaxWidth, maxHeight: original.MaxHeight, maxLines: MaxLines,
            fontFeatures: FontFeatures), activeMode);
    }

    internal static TextLayout CreateLayout(string name, Func<string, TextLayout> format)
        => CreateLayout(name, format, _mode);

    internal static TextLayout CreateLayout(string name, Func<string, TextLayout> format, FileNameTruncationMode mode)
    {
        var full = format(name);
        if (Fits(full, name)) return full;
        var fullWidth = full.WidthIncludingTrailingWhitespace;
        var maxWidth = full.MaxWidth;
        full.Dispose();

        var ratio = fullWidth > 0 && maxWidth > 0 && double.IsFinite(fullWidth) && double.IsFinite(maxWidth)
            ? Math.Clamp(maxWidth / fullWidth, 0.05, 0.98)
            : 0.5;
        TextLayout? bestLayout = null;
        string? lastValue = null;
        var bestText = mode == FileNameTruncationMode.End
            ? AbbreviateEnd(name, value =>
            {
                lastValue = value;
                var layout = format(value);
                if (Fits(layout, value))
                {
                    bestLayout?.Dispose();
                    bestLayout = layout;
                    return true;
                }
                layout.Dispose();
                return false;
            }, ratio)
            : Abbreviate(name, value =>
            {
                lastValue = value;
                var layout = format(value);
                if (Fits(layout, value))
                {
                    bestLayout?.Dispose();
                    bestLayout = layout;
                    return true;
                }
                layout.Dispose();
                return false;
            }, ratio);
        if (bestLayout != null && string.Equals(lastValue, bestText, StringComparison.Ordinal))
            return bestLayout;
        bestLayout?.Dispose();
        return format(bestText);
    }

    internal static string AbbreviateEnd(string name, Func<string, bool> fits)
        => AbbreviateEnd(name, fits, 0.5);

    private static string AbbreviateEnd(string name, Func<string, bool> fits, double initialRatio)
    {
        var boundaries = StringInfo.ParseCombiningCharacters(name);
        var low = 0;
        var high = boundaries.Length - 1;
        var firstPivot = Math.Clamp((int)Math.Round(boundaries.Length * initialRatio), low, high);
        var hasPivot = true;
        var result = "…";
        while (low <= high)
        {
            var retained = hasPivot ? firstPivot : (low + high) / 2;
            hasPivot = false;
            var candidate = retained == 0 ? "…" : name[..boundaries[retained]] + "…";
            if (fits(candidate))
            {
                result = candidate;
                low = retained + 1;
            }
            else high = retained - 1;
        }
        return result;
    }

    internal static string Abbreviate(string name, Func<string, bool> fits)
        => Abbreviate(name, fits, 0.5);

    private static string Abbreviate(string name, Func<string, bool> fits, double initialRatio)
    {
        var boundaries = StringInfo.ParseCombiningCharacters(name);
        var extensionStart = name.LastIndexOf('.');
        var extensionLength = 0;
        if (extensionStart > 0)
        {
            for (var i = boundaries.Length - 1; i >= 0 && boundaries[i] >= extensionStart; i--)
                extensionLength++;
        }
        var low = extensionLength;
        var high = boundaries.Length - 1;
        var firstPivot = Math.Clamp((int)Math.Round(boundaries.Length * initialRatio), low, high);
        var hasPivot = true;
        var result = Candidate(low);
        while (low <= high)
        {
            var retained = hasPivot ? firstPivot : (low + high) / 2;
            hasPivot = false;
            var candidate = Candidate(retained);
            if (fits(candidate))
            {
                result = candidate;
                low = retained + 1;
            }
            else high = retained - 1;
        }
        return result;

        string Candidate(int retained)
        {
            var prefix = Math.Min((retained + 1) / 2, retained - extensionLength);
            var suffix = retained - prefix;
            return name[..(prefix == 0 ? 0 : boundaries[prefix])] + "…"
                + (suffix == 0 ? "" : name[boundaries[^suffix]..]);
        }
    }

    private static bool Fits(TextLayout layout, string value)
        => layout.WidthIncludingTrailingWhitespace <= layout.MaxWidth + 0.01
            && layout.TextLines.All(line => !line.HasCollapsed)
            && layout.TextLines.Sum(line => line.Length) >= value.Length;
}
