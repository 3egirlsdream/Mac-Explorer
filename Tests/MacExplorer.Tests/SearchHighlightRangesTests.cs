using MacExplorer.Models;
using MacExplorer.Services.Search;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "Search")]
public sealed class SearchHighlightRangesTests
{
    [Fact]
    public void ExtractTermsSplitsWordsQuotesAndIgnoresExtensions()
    {
        var (titleTerms, pathTerms) = SearchHighlightRanges.ExtractTerms("ext:pdf,xlsx path:Downloads \"AI 工具\" 蒋炊吉");

        Assert.Equal(["AI 工具", "蒋炊吉"], titleTerms);
        Assert.Equal(["DOWNLOADS", "AI 工具", "蒋炊吉"], pathTerms);
    }

    [Fact]
    public void FindRangesMatchesCaseInsensitivelyAndCjk()
    {
        var (titleTerms, _) = SearchHighlightRanges.ExtractTerms("ai 蒋炊吉");
        var text = "蒋炊吉-56862-AI工具使用分享-ai.xlsx";

        var ranges = SearchHighlightRanges.FindRanges(text, titleTerms);

        Assert.Equal(
        [
            new HighlightRange(0, 3),
            new HighlightRange(10, 2),
            new HighlightRange(19, 2)
        ], ranges);
    }

    [Fact]
    public void FindRangesMergesOverlappingAndAdjacentMatches()
    {
        var (titleTerms, _) = SearchHighlightRanges.ExtractTerms("ab bc abc");
        var ranges = SearchHighlightRanges.FindRanges("xabcy", titleTerms);

        Assert.Equal([new HighlightRange(1, 3)], ranges);
    }

    [Fact]
    public void FindRangesHandlesDecomposedUnicodeFilenames()
    {
        var (titleTerms, _) = SearchHighlightRanges.ExtractTerms("é");
        const string decomposed = "e\u0301clair.pdf";

        var ranges = SearchHighlightRanges.FindRanges(decomposed, titleTerms);

        var match = Assert.Single(ranges);
        Assert.Equal("e\u0301", decomposed.Substring(match.Start, match.Length));
    }

    [Fact]
    public void FindRangesReturnsEmptyForBlankOrMissingQuery()
    {
        Assert.Empty(SearchHighlightRanges.FindRanges("report.pdf", []));
        Assert.Empty(SearchHighlightRanges.FindRanges("", ["REPORT"]));
        Assert.Empty(SearchHighlightRanges.ExtractTerms("   ").TitleTerms);
        Assert.Empty(SearchHighlightRanges.ExtractTerms("ext:pdf").TitleTerms);
    }

    [Fact]
    public void OmniboxSuggestionDisplayPathCollapsesHomeAndStripsFileName()
    {
        var home = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var file = new FileSystemEntry
        {
            FullPath = Path.Combine(home, "Downloads", "report.xlsx"),
            Name = "report.xlsx",
            Extension = ".xlsx"
        };
        var dir = new FileSystemEntry
        {
            FullPath = Path.Combine(home, "Documents", "MeetingNotes"),
            Name = "MeetingNotes",
            IsDirectory = true
        };

        var fileSuggestion = new OmniboxSuggestion(OmniboxSuggestionKind.Result, file.Name, file.FullPath, file.FullPath, "", "", file);
        var dirSuggestion = new OmniboxSuggestion(OmniboxSuggestionKind.Result, dir.Name, dir.FullPath, dir.FullPath, "", "", dir);
        var commandSuggestion = new OmniboxSuggestion(OmniboxSuggestionKind.Command, "Cmd", "Run action", "cmd", "", "");

        Assert.Equal(Path.Combine("~", "Downloads"), fileSuggestion.DisplayPath);
        Assert.Equal(file.FullPath, fileSuggestion.Subtitle);
        Assert.Equal(Path.Combine("~", "Documents"), dirSuggestion.DisplayPath);
        Assert.Equal("Run action", commandSuggestion.DisplayPath);
    }

    [Fact]
    public void OmniboxSuggestionMatchBadgeSummarizesLocations()
    {
        var file = new FileSystemEntry
        {
            FullPath = "/tmp/report.xlsx",
            Name = "report.xlsx",
            Extension = ".xlsx",
            SearchMatches =
            [
                new DocumentMatch("hit 1", new DocumentLocation("cell", Sheet: "Sheet1", Cell: "B4")),
                new DocumentMatch("hit 2", new DocumentLocation("cell", Sheet: "Sheet2", Cell: "A1"))
            ]
        };

        var suggestion = new OmniboxSuggestion(OmniboxSuggestionKind.Result, file.Name, file.FullPath, file.FullPath, "", "", file);
        Assert.True(suggestion.HasMatchBadge);
        Assert.Equal("Sheet1 · B4 · +1", suggestion.MatchBadgeText);
    }
}
