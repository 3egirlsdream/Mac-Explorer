using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.VisualTree;
using MacExplorer.Services.Search;

namespace MacExplorer.Controls;

/// <summary>Attached properties that highlight matched search keywords in TextBlock inlines.</summary>
public static class SearchHighlight
{
    public static readonly AttachedProperty<string?> TextProperty =
        AvaloniaProperty.RegisterAttached<TextBlock, string?>("Text", typeof(SearchHighlight));

    public static readonly AttachedProperty<IReadOnlyList<string>?> TermsProperty =
        AvaloniaProperty.RegisterAttached<AvaloniaObject, IReadOnlyList<string>?>("Terms", typeof(SearchHighlight), inherits: true);

    public static readonly AttachedProperty<IReadOnlyList<string>?> PathTermsProperty =
        AvaloniaProperty.RegisterAttached<AvaloniaObject, IReadOnlyList<string>?>("PathTerms", typeof(SearchHighlight), inherits: true);

    public static readonly AttachedProperty<bool> IsPathProperty =
        AvaloniaProperty.RegisterAttached<TextBlock, bool>("IsPath", typeof(SearchHighlight));

    static SearchHighlight()
    {
        TextProperty.Changed.AddClassHandler<TextBlock>((tb, _) => UpdateInlines(tb));
        TermsProperty.Changed.AddClassHandler<TextBlock>((tb, _) =>
        {
            if (!GetIsPath(tb))
                UpdateInlines(tb);
        });
        PathTermsProperty.Changed.AddClassHandler<TextBlock>((tb, _) =>
        {
            if (GetIsPath(tb))
                UpdateInlines(tb);
        });
        IsPathProperty.Changed.AddClassHandler<TextBlock>((tb, _) => UpdateInlines(tb));
    }

    public static string? GetText(TextBlock element) => element.GetValue(TextProperty);
    public static void SetText(TextBlock element, string? value) => element.SetValue(TextProperty, value);

    public static IReadOnlyList<string>? GetTerms(AvaloniaObject element) => element.GetValue(TermsProperty);
    public static void SetTerms(AvaloniaObject element, IReadOnlyList<string>? value) => element.SetValue(TermsProperty, value);

    public static IReadOnlyList<string>? GetPathTerms(AvaloniaObject element) => element.GetValue(PathTermsProperty);
    public static void SetPathTerms(AvaloniaObject element, IReadOnlyList<string>? value) => element.SetValue(PathTermsProperty, value);

    public static bool GetIsPath(TextBlock element) => element.GetValue(IsPathProperty);
    public static void SetIsPath(TextBlock element, bool value) => element.SetValue(IsPathProperty, value);

    public static void RefreshDescendants(Visual root)
    {
        foreach (var tb in root.GetVisualDescendants().OfType<TextBlock>())
        {
            if (tb.IsSet(TextProperty))
                UpdateInlines(tb);
        }
    }

    private static void UpdateInlines(TextBlock textBlock)
    {
        var text = GetText(textBlock) ?? string.Empty;
        var terms = GetIsPath(textBlock) ? GetPathTerms(textBlock) : GetTerms(textBlock);
        var ranges = SearchHighlightRanges.FindRanges(text, terms);

        var inlines = textBlock.Inlines;
        if (ranges.Count == 0)
        {
            if (inlines is { Count: > 0 })
                inlines.Clear();
            textBlock.Text = text;
            return;
        }

        var highlightBg = ResolveBrush(textBlock, "SearchMatchHighlightBrush");
        var highlightFg = ResolveBrush(textBlock, "SearchMatchHighlightForegroundBrush");

        textBlock.Text = null;
        inlines ??= new InlineCollection();
        inlines.Clear();

        var cursor = 0;
        foreach (var range in ranges)
        {
            if (range.Start > cursor)
                inlines.Add(new Run(text[cursor..range.Start]));

            var matchRun = new Run(text.Substring(range.Start, range.Length))
            {
                FontWeight = FontWeight.SemiBold,
                Background = highlightBg
            };
            if (highlightFg != null)
                matchRun.Foreground = highlightFg;
            inlines.Add(matchRun);
            cursor = range.End;
        }

        if (cursor < text.Length)
            inlines.Add(new Run(text[cursor..]));

        textBlock.Inlines = inlines;
    }

    private static IBrush? ResolveBrush(TextBlock element, string key) =>
        element.TryFindResource(key, element.ActualThemeVariant, out var resource) && resource is IBrush brush
            ? brush
            : null;
}
