using System.Runtime.CompilerServices;
using MacExplorer.Indexing;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Search;
using MacExplorer.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Area", "Search")]
public sealed class SearchOptimizationTests
{
    private static SearchEntry Entry(string path, string initials = "", bool directory = false, bool link = false)
    {
        var name = Path.GetFileName(path);
        var parent = Path.GetDirectoryName(path)!;
        return new(path, name, parent, Path.GetExtension(name), SearchQuery.Fold(name), initials,
            SearchQuery.Fold(parent), 12, directory, name.StartsWith('.'), DateTime.UnixEpoch.Ticks,
            DateTime.UnixEpoch.Ticks, link);
    }

    private sealed class Database : IDisposable
    {
        public string Folder { get; } = Path.Combine(
            RuntimePaths.TestRoot ?? Path.GetTempPath(), "mac-search-test-" + Guid.NewGuid().ToString("N"));
        public string PathName => Path.Combine(Folder, "index.db");
        public DatabaseConnectionFactory Factory { get; }
        public SearchCatalog Catalog { get; }
        public Database(bool ai = false)
        {
            Directory.CreateDirectory(Folder);
            Factory = new(PathName);
            if (ai)
            {
                using var connection = Factory.GetConnection();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "CREATE TABLE ai_tags(file_path TEXT,tag_value TEXT); CREATE INDEX tag_path ON ai_tags(file_path)";
                cmd.ExecuteNonQuery();
            }
            Catalog = new(Factory);
        }
        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(Folder, true);
        }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void ParserUsesAndTermsAndQuotedValues()
    {
        var q = SearchQuery.Parse("合同 2026 ext:pdf,PNG path:\"My Projects\" \"final version\"");
        Assert.Equal(new[] { "合同", "2026", "FINAL VERSION" }, q.NameTerms);
        Assert.Equal(new[] { "PDF", "PNG" }, q.Extensions);
        Assert.Equal(new[] { "MY PROJECTS" }, q.PathTerms);
    }

    [Theory]
    [InlineData("ext:")]
    [InlineData("path:")]
    [InlineData("  ")]
    [Trait("Kind", "Unit")]
    public void IncompleteOperatorsDoNotSearchEverything(string input) => Assert.True(SearchQuery.Parse(input).IsEmpty);

    [Theory]
    [InlineData("合同", null)]
    [InlineData("ht", null)]
    [InlineData("a", null)]
    [InlineData("😀中", null)]
    [Trait("Kind", "Unit")]
    public void ShortUnicodeTermsUseLiteralFallback(string input, string? expected) =>
        Assert.Equal(expected, SearchQuery.Parse(input).GetTrigramExpression(true));

    [Fact]
    [Trait("Kind", "Unit")]
    public void NamesFoldButPathIdentityDoesNot()
    {
        Assert.Equal(SearchQuery.Fold("café"), SearchQuery.Fold("cafe\u0301"));
        Assert.False(SearchPath.IsWithin("/scope-two/a", "/scope"));
        Assert.False(SearchPath.IsWithin("/Scope/a", "/scope"));
        Assert.True(SearchPath.IsWithin("/scope/a/b", "/scope"));
        Assert.True(SearchPath.IsWithin("/scope", "/"));
    }

    [Theory]
    [InlineData("/private/tmp/Work/a.pdf", "/private/tmp/Work", "/tmp/Work", "/tmp/Work/a.pdf")]
    [InlineData("/private/tmp/Work", "/private/tmp/Work", "/tmp/Work", "/tmp/Work")]
    [InlineData("/private/tmp/Work2/a", "/private/tmp/Work", "/tmp/Work", "/private/tmp/Work2/a")]
    [Trait("Kind", "Unit")]
    public void NativeEventPathsMapOnlyTheWatchedAlias(string path, string physical, string logical, string expected) =>
        Assert.Equal(expected, MacSearchChangeSource.MapEventPath(path, physical, logical));

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task DirectoryAndVisibilityAreAppliedBeforeTheLimit()
    {
        using var db = new Database();
        var records = Enumerable.Range(0, 600).Select(i => Entry($"/outside/a-report-{i}.pdf"))
            .Concat(Enumerable.Range(0, 600).Select(i => Entry($"/scope/.hidden/a-report-{i}.pdf")))
            .Append(Entry("/scope/zzz-report.pdf")).ToArray();
        await db.Catalog.ApplyEntriesAsync(records);
        var results = await db.Catalog.SearchAsync("/scope", SearchQuery.Parse("report"), new(), 1, false);
        Assert.Equal("/scope/zzz-report.pdf", Assert.Single(results).Path);
    }

    [Theory]
    [InlineData("100%_final", "100%_final.pdf")]
    [InlineData("a_b", "a_b.pdf")]
    [InlineData("100%", "100%_final.pdf")]
    [InlineData("合同", "项目合同.pdf")]
    [InlineData("目合同", "项目合同.pdf")]
    [InlineData("\"a\\\"b\"", "a\"b.pdf")]
    [Trait("Kind", "Unit")]
    public async Task LiteralsHaveIdenticalMembershipWithTrigramCandidates(string input, string expected)
    {
        using var db = new Database();
        await db.Catalog.ApplyEntriesAsync(new[] { "100%_final.pdf", "100XXfinal.pdf", "a_b.pdf", "axb.pdf", "项目合同.pdf", "a\"b.pdf" }
            .Select(name => Entry("/scope/" + name)).ToArray());
        var result = await db.Catalog.SearchAsync("/scope", SearchQuery.Parse(input), new(), 50, false);
        Assert.Equal(expected, Assert.Single(result).Name);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task PinyinAndMetadataUseOneQueryModel()
    {
        using var db = new Database();
        await db.Catalog.ApplyEntriesAsync([
            Entry("/scope/My Projects/合同2026.PDF", "HT2026.PDF"),
            Entry("/scope/Other/合同2026.PDF", "HT2026.PDF"),
            Entry("/scope/My Projects/合同2026.png", "HT2026.PNG")]);
        var query = SearchQuery.Parse("ht 2026 ext:pdf path:\"My Projects\"");
        var hit = Assert.Single(await db.Catalog.SearchAsync("/scope", query, new(), 10, false));
        Assert.Equal(".PDF", hit.Extension);
        Assert.True(query.Matches(hit.Name, hit.ParentPath, hit.Extension, hit.InitialsKey, true));
        Assert.Empty(await db.Catalog.SearchAsync("/scope", query, new(UsePinyin: false), 10, false));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task CaseDistinctPathsAreBothReturned()
    {
        using var db = new Database();
        await db.Catalog.ApplyEntriesAsync([Entry("/scope/Report.pdf"), Entry("/scope/report.pdf")]);
        Assert.Equal(2, (await db.Catalog.SearchAsync("/scope", SearchQuery.Parse("report"), new(), 20, false)).Count);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task RescanPreservesRowIdsAndFtsMembership()
    {
        using var db = new Database();
        var path = "/scope/report.pdf";
        await db.Catalog.ApplyEntriesAsync([Entry(path)]);
        long Id()
        {
            using var c = db.Factory.GetConnection();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id FROM search_entries LIMIT 1";
            return (long)cmd.ExecuteScalar()!;
        }
        var id = Id();
        await db.Catalog.ReconcileDirectoryAsync("/scope", [Entry(path) with { Size = 123 }]);
        Assert.Equal(id, Id());
        Assert.Single(await db.Catalog.SearchAsync("/scope", SearchQuery.Parse("report"), new(), 10, false));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task SuccessfulEmptyParentRemovesDeletedSubtrees()
    {
        using var db = new Database();
        await db.Catalog.ApplyEntriesAsync([Entry("/scope/old", directory: true), Entry("/scope/old/secret.pdf")]);
        await db.Catalog.ReconcileDirectoryAsync("/scope");
        Assert.Empty(await db.Catalog.SearchAsync("/scope", SearchQuery.Parse("secret"), new(), 10, false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Kind", "Unit")]
    public async Task ReplacingDirectoryWithFileOrLinkPrunesItsOldChildren(bool link)
    {
        using var db = new Database();
        await db.Catalog.ApplyEntriesAsync([Entry("/scope/item", directory: true), Entry("/scope/item/secret.pdf")]);
        await db.Catalog.ApplyEntriesAsync([Entry("/scope/item", directory: link, link: link)]);
        Assert.Empty(await db.Catalog.SearchAsync("/scope", SearchQuery.Parse("secret"), new(), 10, false));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task UnchangedExplicitLinkRootKeepsItsIndexedChildren()
    {
        using var db = new Database();
        await db.Catalog.ApplyEntriesAsync([Entry("/scope/link", directory: true, link: true), Entry("/scope/link/report.pdf")]);
        await db.Catalog.ApplyEntriesAsync([Entry("/scope/link", directory: true, link: true)]);
        Assert.Single(await db.Catalog.SearchAsync("/scope", SearchQuery.Parse("report"), new(), 10, false));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task InterruptedDirectoryScanDoesNotPruneOldRows()
    {
        using var db = new Database();
        await db.Catalog.ApplyEntriesAsync([Entry("/scope/old-report.pdf")]);
        await db.Catalog.ApplyEntriesAsync([Entry("/scope/new-report.pdf")]);
        // No CompleteDirectoryAsync: enumeration failed or was cancelled.
        Assert.Equal(2, (await db.Catalog.SearchAsync("/scope", SearchQuery.Parse("report"), new(), 10, false)).Count);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task AiTagsAreScopedBeforeLimitAndDoNotDuplicateNameHits()
    {
        using var db = new Database(ai: true);
        await db.Catalog.ApplyEntriesAsync([Entry("/other/photo.png"), Entry("/scope/photo.png"), Entry("/scope/sunset.png")]);
        using (var c = db.Factory.GetConnection())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO ai_tags VALUES('/other/photo.png','sunset'),('/scope/photo.png','sunset'),('/scope/sunset.png','sunset')";
            cmd.ExecuteNonQuery();
        }
        var results = await db.Catalog.SearchAsync("/scope", SearchQuery.Parse("sunset ext:png"), new(), 2, true);
        Assert.Equal(2, results.Count);
        Assert.All(results, entry => Assert.StartsWith("/scope/", entry.Path));
        Assert.Equal(2, results.Select(entry => entry.Path).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task NameAndAiTermsCanBeCombined()
    {
        using var db = new Database(ai: true);
        await db.Catalog.ApplyEntriesAsync([Entry("/scope/holiday.png"), Entry("/scope/other.png")]);
        using (var c = db.Factory.GetConnection())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO ai_tags VALUES('/scope/holiday.png','sunset'),('/scope/other.png','sunset')";
            cmd.ExecuteNonQuery();
        }
        var query = SearchQuery.Parse("holiday sunset");
        Assert.Equal("/scope/holiday.png", Assert.Single(await db.Catalog.SearchAsync("/scope", query, new(), 10, true)).Path);
        Assert.Empty(await db.Catalog.SearchAsync("/scope", query, new(), 10, false));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task CancellationIsNotReportedAsEmptyResults()
    {
        using var db = new Database();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            db.Catalog.SearchAsync("/scope", SearchQuery.Parse("report"), new(), 20, false, cts.Token));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task CheckpointPersistsUnsignedEventIdsWithoutLoss()
    {
        using var db = new Database();
        await db.Catalog.SaveCheckpointAsync("/scope", ulong.MaxValue - 1, SearchIndexPhase.Ready);
        var reopened = new SearchCatalog(db.Factory);
        Assert.Equal(ulong.MaxValue - 1, await reopened.GetCheckpointAsync("/scope"));
    }

    [Theory]
    [InlineData(1u, "/scope/deep", false)]
    [InlineData(2u, "/scope", false)]
    [InlineData(4u, "/scope", false)]
    [InlineData(8u, "/scope", true)]
    [InlineData(32u, "/scope", true)]
    [InlineData(128u, "/scope", true)]
    [Trait("Kind", "Unit")]
    public void RecoveryFlagsBecomeRecursiveWork(uint flags, string expected, bool restart)
    {
        var change = MacSearchChangeSource.Decode("/scope", "/scope/deep", flags, 123);
        Assert.True(change.MustRescan);
        Assert.Equal(expected, change.Path);
        Assert.Equal(restart, change.RestartWatcher);
        Assert.Equal(123ul, change.EventId);
    }

    private sealed class NoPinyin : IPinyinInitials { public string GetInitials(string name) => ""; }
    private sealed class Changes : ISearchChangeSource
    {
        public int Starts;
        public Action<SearchChange>? Publish;
        public IDisposable Watch(string root, ulong sinceEventId, Action<SearchChange> onChange, bool fullScanFollows)
        {
            Starts++;
            Publish = onChange;
            return new Registration();
        }
        private sealed class Registration : IDisposable { public void Dispose() { } }
    }

    private static async Task WaitReady(SearchIndexer indexer, string root)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var observation = indexer.Observe(root);
            if (!observation.Status.IsBusy)
            {
                Assert.Equal(SearchIndexPhase.Ready, observation.Status.Phase);
                return;
            }
            await observation.Changed.WaitAsync(deadline.Token);
        }
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task DeepEventsUpdateIndexWithoutASecondWatchOrPerQueryRescan()
    {
        using var db = new Database();
        var root = Path.Combine(db.Folder, "files");
        var deep = Path.Combine(root, "one", "two");
        Directory.CreateDirectory(deep);
        var changes = new Changes();
        await using var indexer = new SearchIndexer(db.Catalog, new() { DatabasePath = db.PathName }, new NoPinyin(), changes);
        indexer.EnsureRoot(root);
        await WaitReady(indexer, root);
        indexer.EnsureRoot(root);
        Assert.Equal(1, changes.Starts);
        var path = Path.Combine(deep, "new-report.txt");
        await File.WriteAllTextAsync(path, "hello");
        changes.Publish!(new(path, false, false, 10));
        await WaitReady(indexer, root);
        Assert.Single(await db.Catalog.SearchAsync(root, SearchQuery.Parse("report"), new(), 10, false));
        Assert.Equal(10ul, await db.Catalog.GetCheckpointAsync(root));
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task MissingRootIsUnavailableNotComplete()
    {
        using var db = new Database();
        var root = Path.Combine(db.Folder, "missing");
        await using var indexer = new SearchIndexer(db.Catalog, new() { DatabasePath = db.PathName }, new NoPinyin(), new Changes());
        indexer.EnsureRoot(root);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (indexer.Observe(root) is var observation && observation.Status.IsBusy)
            await observation.Changed.WaitAsync(deadline.Token);
        Assert.Equal(SearchIndexPhase.Unavailable, indexer.Observe(root).Status.Phase);
        Assert.Equal(0ul, await db.Catalog.GetCheckpointAsync(root));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void MacPinyinProducesCommonInitials()
    {
        Assert.SkipWhen(!OperatingSystem.IsMacOS(), "Requires macOS."); // The repository's test RID is osx-arm64.
        Assert.Equal("HT2026.PDF", new MacPinyinInitials().GetInitials("合同2026.pdf"));
    }

    private sealed class UncooperativeSearch : ISearchService
    {
        public TaskCompletionSource<bool> OldStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ReleaseOld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async IAsyncEnumerable<FileSystemEntry> SearchAsync(string directory, string pattern, int maxResults = 500,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (pattern == "old") { OldStarted.TrySetResult(true); await ReleaseOld.Task; }
            yield return new FileSystemEntry { Name = pattern, FullPath = "/scope/" + pattern };
        }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task OldQueryCannotOverwriteNewResultsEvenIfProviderIgnoresCancellation()
    {
        var service = new UncooperativeSearch();
        var vm = new SearchViewModel(service);
        IReadOnlyList<FileSystemEntry> visible = [];
        string status = "";
        var old = vm.SearchAsync("old", "/scope", "/scope", items => visible = items, text => status = text);
        await service.OldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await vm.SearchAsync("new", "/scope", "/scope", items => visible = items, text => status = text);
        service.ReleaseOld.TrySetResult(true);
        await old;
        Assert.Equal("new", Assert.Single(visible).Name);
        Assert.Contains("new", status);
        Assert.DoesNotContain("old", status);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task RootSlashQueryMatchesShortCjkTermsAndContentWithoutScopeRegression()
    {
        using var db = new Database(ai: true);
        var visible = Entry("/Users/tester/Documents/年度报告.pdf", "NDBG.PDF");
        var docFile = Entry("/Users/tester/Documents/notes.txt", "NOTES.TXT") with { Size = 42, ModifiedTicks = 123456 };
        var hidden = Entry("/Users/tester/.secret/隐藏报告.pdf", "YCBG.PDF");
        var libFile = Entry(Path.Combine(SearchPath.UserLibrary, "Caches", "系统报告.pdf"), "XTBG.PDF");
        await db.Catalog.ApplyEntriesAsync([visible, docFile, hidden, libFile]);
        using (var c = db.Factory.GetConnection())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO ai_tags VALUES('/Users/tester/Documents/notes.txt', '季度预算');
                INSERT INTO document_index(path, modified, size, status, error, retry_after)
                VALUES('/Users/tester/Documents/notes.txt', 123456, 42, 'Ready', NULL, 0);
                INSERT INTO document_segments(path, ordinal, text, location)
                VALUES('/Users/tester/Documents/notes.txt', 0, '包含关键词：财务复盘摘要', '{}');
                """;
            cmd.ExecuteNonQuery();
        }

        // 2-char Chinese query via root="/" uses covering index + skips ~/Library & hidden dots.
        var cjkHits = await db.Catalog.SearchAsync("/", SearchQuery.Parse("报告"), new(), 20, true);
        Assert.Equal(visible.Path, Assert.Single(cjkHits).Path);

        // AI tag hit via ReadContentMatches.
        var tagHits = await db.Catalog.SearchAsync("/", SearchQuery.Parse("预算"), new(), 20, true);
        Assert.Equal(docFile.Path, Assert.Single(tagHits).Path);

        // Document segment hit via ReadContentMatches.
        var docHits = await db.Catalog.SearchAsync("/", SearchQuery.Parse("财务复盘"), new(), 20, true);
        var docHit = Assert.Single(docHits);
        Assert.Equal(docFile.Path, docHit.Path);
        Assert.NotEmpty(docHit.ContentMatches);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task ShortPrefixPhaseRanksExactPrefixThenSubstringWithoutDuplicates()
    {
        using var db = new Database();
        await db.Catalog.ApplyEntriesAsync([
            Entry("/scope/z-ma-middle.txt"),
            Entry("/scope/ma"),
            Entry("/scope/ma-alpha.txt"),
            Entry("/scope/ma-beta.txt"),
            Entry("/scope/xx-ma.txt"),
            Entry("/scope/密码.txt", "MM.TXT")
        ]);

        var topTwo = await db.Catalog.SearchAsync("/", SearchQuery.Parse("ma"), new(), 2, false);
        Assert.Equal(["/scope/ma", "/scope/ma-alpha.txt"], topTwo.Select(e => e.Path).ToArray());

        var all = await db.Catalog.SearchAsync("/", SearchQuery.Parse("ma"), new(), 10, false);
        Assert.Equal(
            ["/scope/ma", "/scope/ma-alpha.txt", "/scope/ma-beta.txt", "/scope/xx-ma.txt", "/scope/z-ma-middle.txt"],
            all.Select(e => e.Path).ToArray());

        // Single-char query still finds pinyin initials when prefix slots remain.
        var pinyinCheck = await db.Catalog.SearchAsync("/", SearchQuery.Parse("m"), new(), 10, false);
        Assert.Contains(pinyinCheck, e => e.Path == "/scope/密码.txt");
        Assert.Equal(pinyinCheck.Count, pinyinCheck.Select(e => e.Path).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task ContentTrigramFtsMatchesMultiTermContentAndTracksUpdates()
    {
        using var db = new Database(ai: true);
        var doc = Entry("/scope/guide.pdf") with { Size = 99, ModifiedTicks = 555 };
        await db.Catalog.ApplyEntriesAsync([doc]);
        // Force catalog init before inserting content so triggers are exercised.
        _ = await db.Catalog.HasAnyEntriesAsync("/");
        using (var c = db.Factory.GetConnection())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO document_index(path, modified, size, status, error, retry_after)
                VALUES('/scope/guide.pdf', 555, 99, 'Ready', NULL, 0);
                INSERT INTO document_segments(path, ordinal, text, location)
                VALUES('/scope/guide.pdf', 0, '安装说明：打开 Mac Explorer.app 即可使用', '{}');
                """;
            cmd.ExecuteNonQuery();
        }

        var hit = Assert.Single(await db.Catalog.SearchAsync("/", SearchQuery.Parse("Mac Explorer.app"), new(), 20, true));
        Assert.Equal(doc.Path, hit.Path);
        Assert.NotEmpty(hit.ContentMatches);

        // Deleting the segment removes it from document_segments_fts via trigger.
        using (var c = db.Factory.GetConnection())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM document_segments WHERE path='/scope/guide.pdf'";
            cmd.ExecuteNonQuery();
        }
        Assert.Empty(await db.Catalog.SearchAsync("/", SearchQuery.Parse("Mac Explorer.app"), new(), 20, true));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task MixedLongEnglishAndShortCjkContentAndMultiShortNameQueriesWorkExactly()
    {
        using var db = new Database(ai: true);
        var doc = Entry("/scope/architecture.pdf") with { Size = 88, ModifiedTicks = 777 };
        var exactMulti = Entry("/scope/a b");
        var prefixMulti = Entry("/scope/alpha-b.txt");
        var middleMulti = Entry("/scope/z-a-b.txt");
        await db.Catalog.ApplyEntriesAsync([doc, exactMulti, prefixMulti, middleMulti]);
        _ = await db.Catalog.HasAnyEntriesAsync("/");
        using (var c = db.Factory.GetConnection())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO document_index(path, modified, size, status, error, retry_after)
                VALUES('/scope/architecture.pdf', 777, 88, 'Ready', NULL, 0);
                INSERT INTO document_segments(path, ordinal, text, location)
                VALUES('/scope/architecture.pdf', 0, '本文介绍 Agent 开发 的核心架构设计', '{}');
                """;
            cmd.ExecuteNonQuery();
        }

        // Mixed 5-char English + 2-char Chinese hits document via per-term FTS + native SQL instr.
        var mixedHit = Assert.Single(await db.Catalog.SearchAsync("/", SearchQuery.Parse("Agent 开发"), new(), 20, true));
        Assert.Equal(doc.Path, mixedHit.Path);
        Assert.NotEmpty(mixedHit.ContentMatches);

        // Multi-term all-short query ranks exact -> prefix-on-first -> substring without duplicates.
        var multiShort = await db.Catalog.SearchAsync("/", SearchQuery.Parse("a b"), new(), 10, false);
        Assert.Equal(
            [exactMulti.Path, prefixMulti.Path, middleMulti.Path],
            multiShort.Select(e => e.Path).ToArray());

        // NFD combining accent must still respect NFC folding semantics.
        Assert.False(SearchCatalog.ContainsFolded("cafe\u0301", "CAFE"));
        Assert.True(SearchCatalog.ContainsFolded("cafe\u0301", SearchQuery.Fold("café")));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task MacSearchServiceReturnsExistingIndexedResultsWithoutWaitingForRescan()
    {
        using var db = new Database();
        var root = Path.Combine(db.Folder, "workspace");
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "existing-report.pdf");
        await File.WriteAllTextAsync(file, "content");
        await db.Catalog.ApplyEntriesAsync([Entry(file)]);

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingWatch = new BlockingChanges(gate);
        await using var indexer = new SearchIndexer(db.Catalog, new() { DatabasePath = db.PathName }, new NoPinyin(), blockingWatch);
        var service = new MacSearchService(db.Catalog, indexer, new MacExplorer.Platforms.MacCatalyst.Services.MacFileService(), new NoPinyin());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var hits = new List<FileSystemEntry>();
        try
        {
            await foreach (var entry in service.SearchGlobalAsync(root, "existing-report", 10, cts.Token))
                hits.Add(entry);
        }
        finally
        {
            gate.TrySetResult(true);
        }

        Assert.Equal(file, Assert.Single(hits).FullPath);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task IncludeHiddenFoldersPersistsAndResumesAcrossRestart()
    {
        using var db = new Database();
        var root = Path.Combine(db.Folder, "files");
        var hidden = Directory.CreateDirectory(Path.Combine(root, ".config")).FullName;
        var file = Path.Combine(hidden, "hidden-report.txt");
        await File.WriteAllTextAsync(file, "ok");

        var firstChanges = new ResumeChanges(100);
        await using (var indexer = new SearchIndexer(db.Catalog, new() { DatabasePath = db.PathName }, new NoPinyin(), firstChanges))
        {
            indexer.EnsureRoot(root, includeHiddenFolders: true);
            await WaitReady(indexer, root);
        }

        var persisted = await db.Catalog.GetRootStateAsync(root);
        Assert.True(persisted.IncludeHidden);
        Assert.Equal(100ul, persisted.Checkpoint);

        var secondChanges = new ResumeChanges(100);
        await using (var reopened = new SearchIndexer(db.Catalog, new() { DatabasePath = db.PathName }, new NoPinyin(), secondChanges))
        {
            reopened.EnsureRoot(root, includeHiddenFolders: true);
            await WaitReady(reopened, root);
            Assert.Equal(1, reopened.GetStatistics().IncrementalStarts);
            Assert.Equal(0, reopened.GetStatistics().FullScans);
        }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void MacSearchChangeSourceBuildsBoundedExclusionPaths()
    {
        var rootExclusions = MacSearchChangeSource.BuildExclusionPaths("/", "/", "/Users/tester/Library");
        Assert.InRange(rootExclusions.Count, 1, MacSearchChangeSource.MaxExclusionPaths);
        Assert.Contains("/private/var", rootExclusions);
        Assert.Contains("/private/tmp", rootExclusions);
        Assert.Contains("/System", rootExclusions);
        Assert.Contains("/Library", rootExclusions);
        Assert.Contains("/Users/tester/Library", rootExclusions);

        var homeExclusions = MacSearchChangeSource.BuildExclusionPaths(
            "/Users/tester", "/Users/tester", "/Users/tester/Library", "/Users/tester/Library/Application Support/MacExplorer");
        Assert.Contains("/Users/tester/Library", homeExclusions);
        Assert.True(homeExclusions.Count <= MacSearchChangeSource.MaxExclusionPaths);
    }

    private sealed class BlockingChanges(TaskCompletionSource<bool> release) : ISearchChangeSource
    {
        public IDisposable Watch(string root, ulong sinceEventId, Action<SearchChange> onChange, bool fullScanFollows)
        {
            release.Task.Wait(TimeSpan.FromSeconds(10));
            return new Registration();
        }
        private sealed class Registration : IDisposable { public void Dispose() { } }
    }

    private sealed class ResumeChanges(ulong eventId) : ISearchChangeSource
    {
        public IDisposable Watch(string root, ulong sinceEventId, Action<SearchChange> onChange, bool fullScanFollows)
            => new Handle(eventId);
        private sealed class Handle(ulong id) : ISearchWatchHandle
        {
            public ulong InitialEventId => id;
            public bool RequiresFullScan => false;
            public void Dispose() { }
        }
    }

}
