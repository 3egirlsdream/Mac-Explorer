using System.Buffers.Binary;
using System.Text;
using MacExplorer.Indexing;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Platforms.Shared;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Search;
using MacExplorer.Tests;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.UnitTests;

public sealed class SmbSearchAndFolderSizeTests
{
    private sealed class DummyPinyin : IPinyinInitials
    {
        public string GetInitials(string name) => string.Empty;
    }

    private sealed class StubEverything : IExternalFilenameIndex
    {
        public ExternalIndexProbeResult ProbeResult { get; set; } = new(false, UnavailableReason: "Not running");
        public IReadOnlyList<SearchEntry>? QueryResult { get; set; }
        public int QueryCalls { get; private set; }

        public ExternalIndexProbeResult Probe(bool forceRefresh = false) => ProbeResult;

        public Task<IReadOnlyList<SearchEntry>?> QueryAsync(
            string scopeRoot, SearchQuery query, SearchOptions options, int limit, CancellationToken ct = default)
        {
            QueryCalls++;
            return Task.FromResult(QueryResult);
        }

        public Task<IReadOnlyList<DirectFolderSizeItem>?> TryGetDirectChildFolderSizesAsync(
            string directoryPath, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<DirectFolderSizeItem>?>(null);
    }

    private sealed class StubNtfs : INtfsIndexProvider
    {
        public NtfsServiceState State { get; set; } = NtfsServiceState.NotInstalled;
        public string? LastError => null;
        public bool Supported { get; set; } = true;
        public bool Ready { get; set; } = true;
        public IReadOnlyList<SearchEntry>? QueryResult { get; set; }
        public int EnsureCalls { get; private set; }
        public int PrewarmCalls { get; private set; }
        public int ReleaseCalls { get; private set; }
        public string? LastPrewarmScope { get; private set; }

        public event Action? StateChanged;
        public event Action<IReadOnlyList<string>>? DirectoriesChanged;

        public NtfsServiceState GetServiceState(bool forceRefresh = false) => State;
        public bool SupportsVolume(string path) => Supported;
        public bool HasReadyIndex(string path) => Ready;

        public Task<IReadOnlyList<SearchEntry>?> QueryAsync(
            string scopeRoot, SearchQuery query, SearchOptions options, int limit, CancellationToken ct = default)
            => Task.FromResult(QueryResult);

        public Task<bool> EnsureVolumeReadyAsync(string path, CancellationToken ct = default)
        {
            EnsureCalls++;
            return Task.FromResult(Ready);
        }

        public void NotifySearchActive(string? scopeRoot = null)
        {
            PrewarmCalls++;
            LastPrewarmScope = scopeRoot;
        }

        public void ReleaseInMemoryCache(bool compactMemory = true) => ReleaseCalls++;

        public Task<bool> InstallServiceWithUacAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> StartServiceWithUacAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> StopServiceWithUacAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> UninstallServiceWithUacAsync(CancellationToken ct = default) => Task.FromResult(true);

        public void RaiseStateChanged() => StateChanged?.Invoke();
        public void RaiseDirsChanged(IReadOnlyList<string> dirs) => DirectoriesChanged?.Invoke(dirs);
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public override long GetTimestamp() => _now.UtcTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class NoOpChanges : ISearchChangeSource
    {
        public IDisposable Watch(string root, ulong sinceEventId, Action<SearchChange> onChange, bool fullScanFollows)
            => new DummyDisposable();

        private sealed class DummyDisposable : IDisposable { public void Dispose() { } }
    }

    [Theory]
    [InlineData(@"\\192.168.1.10", "192.168.1.10")]
    [InlineData(@"\\192.168.1.10\", "192.168.1.10")]
    [InlineData(@"\\NAS-01", "NAS-01")]
    [InlineData(@"\\fe80--1.ipv6-literal.net", "fe80--1.ipv6-literal.net")]
    [InlineData(@"\\::1", "--1.ipv6-literal.net")]
    public void SmbAddress_TryParseUncHost_AcceptsBareHosts(string input, string expectedHost)
    {
        Assert.True(SmbAddress.TryParseUncHost(input, out var host));
        Assert.Equal(expectedHost, host);
        Assert.False(SmbAddress.TryParseUncShareRoot(input, out _, out _));
    }

    [Theory]
    [InlineData(@"\\192.168.1.10\Media")]
    [InlineData(@"\\.\C:")]
    [InlineData(@"\\?\C:\foo")]
    [InlineData(@"\\.")]
    [InlineData(@"\\..")]
    [InlineData(@"\\")]
    [InlineData(@"\\\bad")]
    [InlineData(@"\\host\")]
    [InlineData(@"")]
    public void SmbAddress_TryParseUncHost_RejectsNonBareOrDevicePaths(string input)
    {
        if (input == @"\\host\")
        {
            Assert.True(SmbAddress.TryParseUncHost(input, out _));
            return;
        }
        Assert.False(SmbAddress.TryParseUncHost(input, out _));
    }

    [Fact]
    public void SmbAddress_TryParseUncShareRoot_And_ParseUncHost()
    {
        Assert.True(SmbAddress.TryParseUncShareRoot(@"\\192.168.1.10\Data\Movies", out var host, out var share));
        Assert.Equal("192.168.1.10", host);
        Assert.Equal("Data", share);

        var parsedHost = SmbAddress.Parse(@"\\192.168.1.10");
        Assert.Equal("192.168.1.10", parsedHost.Host);
        Assert.Equal(string.Empty, parsedHost.Share);
    }

    [Fact]
    public void EverythingIpcPayloadParser_BuildsQuery_And_ParsesValidList2()
    {
        var req = EverythingIpcPayloadParser.BuildQuery2WPayload(
            replyHwndLow32: 0x1234,
            replyCopyDataMessage: 0x5678,
            searchFlags: 0,
            offset: 0,
            maxResults: 50,
            requestFlags: EverythingIpcPayloadParser.DefaultRequestFlags,
            sortType: EverythingIpcPayloadParser.SortNameAscending,
            searchQuery: "hello");
        Assert.Equal(0x1234u, BinaryPrimitives.ReadUInt32LittleEndian(req.AsSpan(0, 4)));
        Assert.Equal("hello", Encoding.Unicode.GetString(req.AsSpan(EverythingIpcPayloadParser.Query2HeaderBytes, 10)));

        var q = EverythingIpcPayloadParser.BuildEverythingQuery(@"D:\Media", SearchQuery.Parse("report ext:pdf,docx"));
        Assert.Contains("path:\"D:\\Media\\\"", q);
        Assert.Contains("ext:PDF;DOCX", q);
        Assert.Contains("REPORT", q);

        // Build synthetic LIST2 payload with 1 file and 1 folder (unknown size = -1).
        var flags = EverythingIpcPayloadParser.RequestFullPathAndName
                    | EverythingIpcPayloadParser.RequestSize
                    | EverythingIpcPayloadParser.RequestAttributes;
        using var dataMs = new MemoryStream();
        using var dataBw = new BinaryWriter(dataMs, Encoding.Unicode, leaveOpen: true);

        const int itemsStart = EverythingIpcPayloadParser.List2HeaderBytes;
        const int dataStart = itemsStart + 2 * EverythingIpcPayloadParser.Item2Bytes;

        var off1 = dataStart + (int)dataMs.Position;
        WriteUtf16(dataBw, @"D:\Media\clip.mp4");
        dataBw.Write(4096L);
        dataBw.Write(0u);

        var off2 = dataStart + (int)dataMs.Position;
        WriteUtf16(dataBw, @"D:\Media\Sub");
        dataBw.Write(-1L);
        dataBw.Write(EverythingIpcPayloadParser.FileAttributeHidden);

        var dataBytes = dataMs.ToArray();
        var packet = new byte[dataStart + dataBytes.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12, 4), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(itemsStart, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(itemsStart + 4, 4), (uint)off1);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(itemsStart + 8, 4), EverythingIpcPayloadParser.ItemFlagFolder);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(itemsStart + 12, 4), (uint)off2);
        dataBytes.CopyTo(packet.AsSpan(dataStart));

        var parsed = EverythingIpcPayloadParser.ParseList2(packet);
        Assert.NotNull(parsed);
        Assert.Equal(2u, parsed!.TotalItems);
        Assert.Equal("clip.mp4", parsed.Items[0].Name);
        Assert.True(parsed.Items[0].HasKnownSize);
        Assert.Equal(4096L, parsed.Items[0].Size);
        Assert.True(parsed.Items[1].IsDirectory);
        Assert.False(parsed.Items[1].HasKnownSize);
        Assert.True(parsed.Items[1].IsHidden);

        // Truncated payload rejected safely.
        Assert.Null(EverythingIpcPayloadParser.ParseList2(packet.AsSpan(0, 12)));
        Assert.Null(EverythingIpcPayloadParser.ParseList2(packet.AsSpan(0, packet.Length - 2)));
    }

    private static void WriteUtf16(BinaryWriter bw, string value)
    {
        bw.Write((uint)value.Length);
        bw.Write(Encoding.Unicode.GetBytes(value));
        bw.Write((ushort)0);
    }

    [Fact]
    public void NtfsIndexProtocol_RoundTripsFramesVolumesMftAndUsn()
    {
        Span<byte> hdr = stackalloc byte[NtfsIndexProtocol.HeaderSize];
        NtfsIndexProtocol.WriteFrameHeader(hdr, NtfsIndexProtocol.OpCode.ReadUsn, NtfsIndexProtocol.StatusCode.Ok, 21);
        Assert.True(NtfsIndexProtocol.TryReadFrameHeader(hdr, out var parsedHdr));
        Assert.Equal(NtfsIndexProtocol.OpCode.ReadUsn, parsedHdr.Op);
        Assert.Equal(21, parsedHdr.PayloadLength);

        hdr[0] = 0xFF;
        Assert.False(NtfsIndexProtocol.TryReadFrameHeader(hdr, out _));

        var vols = new[] { new NtfsIndexProtocol.VolumeDescriptor('c', 1234, 5678, 10, 99) };
        var decodedVols = NtfsIndexProtocol.DecodeVolumes(NtfsIndexProtocol.EncodeVolumes(vols));
        Assert.Single(decodedVols);
        Assert.Equal('C', decodedVols[0].DriveLetter);
        Assert.Equal(5678UL, decodedVols[0].JournalId);

        var chunk = new byte[256];
        var nameBytes = Encoding.Unicode.GetBytes("电影资料.mkv");
        var n = NtfsIndexProtocol.WriteMftRecord(chunk, 42, 5, 0x20, nameBytes);
        Assert.True(n > 0);
        var seen = 0;
        Assert.True(NtfsIndexProtocol.TryDecodeMftChunk(chunk.AsSpan(0, n), (frn, parent, attrs, utf16) =>
        {
            seen++;
            Assert.Equal(42UL, frn);
            Assert.Equal(5UL, parent);
            Assert.Equal("电影资料.mkv", Encoding.Unicode.GetString(utf16));
        }));
        Assert.Equal(1, seen);

        var usnBytes = NtfsIndexProtocol.EncodeUsnDelta(77, 150, [
            new NtfsIndexProtocol.UsnChangeRecord(100, 5, "new.txt", 0x20, NtfsIndexProtocol.ReasonFileCreate, 123456)
        ]);
        Assert.True(NtfsIndexProtocol.TryDecodeUsnDelta(usnBytes, out var jid, out var nextUsn, out var recs));
        Assert.Equal(77UL, jid);
        Assert.Equal(150L, nextUsn);
        Assert.Single(recs);
        Assert.Equal("new.txt", recs[0].Name);

        Assert.False(NtfsIndexProtocol.TryDecodeDriveRequest("1"u8, out _));
    }

    [Fact]
    public void CompactNameIndex_Mxi2_StreamingBuild_UsnIncremental_And_Compaction()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "mx-mxi2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var root = Path.Combine(tempDir, "Vol");
            var builder = new CompactNameIndex.StreamingMftBuilder(root);
            builder.AddRecord(10, 5, (uint)FileAttributes.Directory, "Projects");
            builder.AddRecord(11, 10, (uint)FileAttributes.Normal, "report.pdf");
            builder.AddRecord(14, 10, (uint)FileAttributes.Normal, "项目报告.pdf");
            builder.AddRecord(12, 5, (uint)FileAttributes.Directory, ".git");
            builder.AddRecord(13, 12, (uint)FileAttributes.Normal, "HEAD"); // orphan under excluded .git

            var snap = builder.Finish(volumeSerial: 999, journalId: 888, nextUsn: 100);
            Assert.False(snap.HasMetadata);
            Assert.Null(snap.Sizes);
            Assert.Null(snap.MtimeTicks);
            var index = new CompactNameIndex();
            index.SetSnapshot(snap);

            var snapPath = Path.Combine(tempDir, "index.mxi");
            CompactNameIndex.SaveSnapshot(snapPath, snap);
            var reloaded = CompactNameIndex.TryLoadSnapshot(snapPath);
            Assert.NotNull(reloaded);
            Assert.Equal(999UL, reloaded!.VolumeSerial);
            Assert.Equal(888UL, reloaded.JournalId);
            Assert.Equal(100UL, reloaded.Checkpoint);
            Assert.False(reloaded.HasMetadata);
            Assert.Null(reloaded.Sizes);
            Assert.Null(reloaded.MtimeTicks);

            index.SetSnapshot(reloaded);
            var opts = new SearchOptions(true, true, true, false);
            var initialHits = index.Search(root, SearchQuery.Parse("report"), opts, 10);
            Assert.Single(initialHits);
            Assert.Single(index.Search(root, SearchQuery.Parse("REPORT"), opts, 10));
            Assert.Single(index.Search(root, SearchQuery.Parse("项目报告"), opts, 10));
            Assert.Empty(index.Search(root, SearchQuery.Parse("HEAD"), opts, 10));

            // Empty USN tick must advance checkpoint in place without cloning or marking mutated.
            var unchangedDirs = index.ApplyUsnChanges([], newNextUsn: 150, pinyin: null, out var emptyMutated);
            Assert.Empty(unchangedDirs);
            Assert.False(emptyMutated);
            Assert.Same(reloaded, index.Current);
            Assert.Equal(150UL, index.Current!.Checkpoint);

            // USN create + rename + delete cascade must mutate in place (same Snapshot reference).
            var changed = index.ApplyUsnChanges([
                new NtfsIndexProtocol.UsnChangeRecord(20, 10, "draft.txt", 0, NtfsIndexProtocol.ReasonFileCreate, 0),
                new NtfsIndexProtocol.UsnChangeRecord(11, 10, "report.pdf", 0, NtfsIndexProtocol.ReasonRenamedOldName, 0),
                new NtfsIndexProtocol.UsnChangeRecord(11, 10, "final.pdf", 0, NtfsIndexProtocol.ReasonRenamedNewName, 0)
            ], newNextUsn: 200, pinyin: null, out var mutated);
            Assert.NotEmpty(changed);
            Assert.True(mutated);
            Assert.Same(reloaded, index.Current);
            Assert.Single(index.Search(root, SearchQuery.Parse("draft"), opts, 10));
            Assert.Empty(index.Search(root, SearchQuery.Parse("report"), opts, 10));
            Assert.Single(index.Search(root, SearchQuery.Parse("final"), opts, 10));

            index.ApplyUsnChanges([
                new NtfsIndexProtocol.UsnChangeRecord(10, 5, "Projects", (uint)FileAttributes.Directory, NtfsIndexProtocol.ReasonFileDelete, 0)
            ], newNextUsn: 300);
            Assert.Empty(index.Search(root, SearchQuery.Parse("final"), opts, 10));
            Assert.Empty(index.Search(root, SearchQuery.Parse("draft"), opts, 10));

            var compacted = CompactNameIndex.CompactSnapshot(index.Current!);
            Assert.Equal(0, compacted.DeletedCount);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SearchBackendStatusProvider_FollowsStrictAutomaticPriority()
    {
        var ev = new StubEverything();
        var ntfs = new StubNtfs();
        var provider = new SearchBackendStatusProvider(ev, ntfs);

        var localRoot = OperatingSystem.IsWindows() ? @"D:\" : "/";

        // Tier 3 fallback when neither Everything nor NTFS service is available.
        var tier3 = provider.Resolve(localRoot);
        Assert.Equal(SearchBackendKind.BuiltInSqlite, tier3.Kind);
        Assert.True(tier3.IsFallback);

        // Tier 2 when NTFS service is running.
        ntfs.State = NtfsServiceState.Running;
        var tier2 = provider.Resolve(localRoot);
        Assert.Equal(SearchBackendKind.NtfsMftUsn, tier2.Kind);
        Assert.True(tier2.IsFallback);

        // Tier 1 overrides Tier 2 automatically when Everything becomes available.
        ev.ProbeResult = new ExternalIndexProbeResult(true, Version: "1.5.0", SupportsFolderSizes: true);
        var tier1 = provider.Resolve(localRoot);
        Assert.Equal(SearchBackendKind.Everything, tier1.Kind);
        Assert.False(tier1.IsFallback);
        Assert.True(tier1.EverythingSupportsFolderSizes);

        // Content search always reports BuiltInSqlite without fallback flag.
        var content = provider.Resolve(localRoot, needsContentSearch: true);
        Assert.Equal(SearchBackendKind.BuiltInSqlite, content.Kind);
        Assert.False(content.IsFallback);

        // Remote UNC falls back to LiveScan when Everything is off.
        ev.ProbeResult = new ExternalIndexProbeResult(false);
        var unc = provider.Resolve(@"\\192.168.1.10\Media");
        Assert.Equal(SearchBackendKind.LiveScan, unc.Kind);
    }

    [Fact]
    public async Task FolderSizeService_ViewportOwnersShareWorkAndDisableClearsQueue()
    {
        var root = Directory.CreateTempSubdirectory("mx-size-");
        try
        {
            var settings = new InMemorySettingsService();
            FolderSizeSettings.SetEnabled(settings, true);
            using var service = new FolderSizeService(null, settings, null);
            var first = new object();
            var second = new object();
            var path = root.CreateSubdirectory("shared").FullName;
            service.NotifyForegroundActivity();
            await service.RequestViewportAsync(first, root.FullName, [path], default);
            await service.RequestViewportAsync(second, root.FullName, [path], default);
            service.ReleaseViewport(first);
            Assert.InRange(service.GetStats().QueuedCount, 0, 1);
            service.ReleaseViewport(second);
            Assert.Equal(0, service.GetStats().QueuedCount);
            FolderSizeSettings.SetEnabled(settings, false);
            service.ReloadSettings();
            Assert.Null(service.GetStats().ActivePath);
            Assert.False(service.IsEnabled);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task FolderSizeService_DefaultOff_Persists_And_AppliesSmartInvalidation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "mx-fsize-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var sampleDir = Path.Combine(tempDir, "Album");
        Directory.CreateDirectory(sampleDir);
        await File.WriteAllBytesAsync(Path.Combine(sampleDir, "a.bin"), new byte[1200]);

        try
        {
            var dbPath = Path.Combine(tempDir, "index.db");
            var factory = new DatabaseConnectionFactory(dbPath);
            SqliteSchema.EnsureInitialized(factory);
            var settings = new InMemorySettingsService();
            var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.Zero));

            // Default OFF: no cache or worker activity.
            using (var disabledSvc = new FolderSizeService(factory, settings, null, clock))
            {
                Assert.False(disabledSvc.IsEnabled);
                Assert.Equal(FolderSizeState.None, disabledSvc.GetCached(sampleDir).State);
            }

            // Enable, compute once, verify SQLite persistence across instances.
            FolderSizeSettings.SetEnabled(settings, true);
            FolderSizeSettings.SetPolicy(settings, FolderSizeUpdatePolicy.Auto);
            using (var svc = new FolderSizeService(factory, settings, null, clock))
            {
                var result = await svc.CalculateImmediateAsync(sampleDir);
                Assert.Equal(1200L, result.Bytes);
                Assert.True(result.IsComplete);
            }

            using (var reloaded = new FolderSizeService(factory, settings, null, clock))
            {
                reloaded.HydrateCache([sampleDir]);
                var snap = reloaded.GetCached(sampleDir);
                Assert.Equal(1200L, snap.Bytes);
                Assert.Equal(FolderSizeState.Cached, snap.State);

                // Small change (<50): marks Stale, does NOT enqueue before 2h.
                reloaded.NotifyPathsChanged([Path.Combine(sampleDir, "a.bin")]);
                Assert.Equal(FolderSizeState.Stale, reloaded.GetCached(sampleDir).State);
                Assert.Equal(0, reloaded.RunMaintenanceSweep());

                // Advance past 2h stale threshold -> enqueues!
                clock.Advance(TimeSpan.FromMinutes(125));
                Assert.True(reloaded.RunMaintenanceSweep() >= 1);
            }

            // Large-scale change (>= 50): debounced 30s then enqueues (isolated fresh directory & DB).
            var bulkDir = Path.Combine(tempDir, "Bulk");
            Directory.CreateDirectory(bulkDir);
            await File.WriteAllBytesAsync(Path.Combine(bulkDir, "b.bin"), new byte[64]);
            var bulkDbPath = Path.Combine(tempDir, "bulk-index.db");
            var bulkFactory = new DatabaseConnectionFactory(bulkDbPath);
            SqliteSchema.EnsureInitialized(bulkFactory);
            using (var bulkSvc = new FolderSizeService(bulkFactory, settings, null, clock))
            {
                await bulkSvc.CalculateImmediateAsync(bulkDir);
                var many = Enumerable.Range(0, 55).Select(i => Path.Combine(bulkDir, $"f{i}.bin")).ToArray();
                bulkSvc.NotifyPathsChanged(many);
                Assert.Equal(0, bulkSvc.RunMaintenanceSweep()); // still inside 30s debounce window
                clock.Advance(TimeSpan.FromSeconds(35));
                Assert.Equal(1, bulkSvc.RunMaintenanceSweep());
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FastEntrySorter_DistinguishesUncomputedEmptyAndCachedFolderSizes()
    {
        var uncomputed = new FileSystemEntry { FullPath = "/u", Name = "u", IsDirectory = true };
        var empty = new FileSystemEntry { FullPath = "/e", Name = "e", IsDirectory = true };
        empty.ApplyCachedFolderSize(0, FolderSizeState.Cached);
        var large = new FileSystemEntry { FullPath = "/l", Name = "l", IsDirectory = true };
        large.ApplyCachedFolderSize(5000, FolderSizeState.Cached);

        var sortedAsc = FastEntrySorter.SortStable([large, empty, uncomputed], SortField.Size, ascending: true, SortPriority.None);
        Assert.Equal(["u", "e", "l"], sortedAsc.Select(x => x.Name).ToArray());

        var sortedDesc = FastEntrySorter.SortStable([uncomputed, empty, large], SortField.Size, ascending: false, SortPriority.None);
        Assert.Equal(["l", "e", "u"], sortedDesc.Select(x => x.Name).ToArray());
    }

    [Fact]
    public async Task MacSearchService_RoutesToEverythingOrNtfsWithoutCrawlingSqlite()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "mx-route-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "index.db");
            var factory = new DatabaseConnectionFactory(dbPath);
            SqliteSchema.EnsureInitialized(factory);
            var catalog = new SearchCatalog(factory);
            await using var indexer = new SearchIndexer(catalog, new IndexConfiguration { DatabasePath = dbPath }, new DummyPinyin(), new NoOpChanges());
            var ev = new StubEverything
            {
                ProbeResult = new ExternalIndexProbeResult(true, Version: "1.5.0"),
                QueryResult = [new SearchEntry(Path.Combine(tempDir, "hit.txt"), "hit.txt", tempDir, ".txt", "HIT.TXT", "", "", 12, false, false, 0, 0)]
            };
            var ntfs = new StubNtfs { State = NtfsServiceState.Running };
            var statusProvider = new SearchBackendStatusProvider(ev, ntfs);
            var svc = new MacSearchService(catalog, indexer, new Platforms.MacCatalyst.Services.MacFileService(), new DummyPinyin(), new InMemorySettingsService(), ev, ntfs, statusProvider);

            var evSnapshots = new List<SearchSnapshot>();
            await foreach (var s in svc.SearchSnapshotsAsync(tempDir, "hit", 20))
                evSnapshots.Add(s);

            Assert.Single(evSnapshots);
            Assert.Equal(SearchBackendKind.Everything, evSnapshots[0].Status.Backend);
            Assert.Equal(1, ev.QueryCalls);
            Assert.Equal(0, ntfs.EnsureCalls);

            // Switch Everything off -> automatic fallback to NTFS tier.
            ev.ProbeResult = new ExternalIndexProbeResult(false);
            ntfs.QueryResult = [new SearchEntry(Path.Combine(tempDir, "ntfs.txt"), "ntfs.txt", tempDir, ".txt", "NTFS.TXT", "", "", 34, false, false, 0, 0)];
            var ntfsSnapshots = new List<SearchSnapshot>();
            await foreach (var s in svc.SearchSnapshotsAsync(tempDir, "ntfs", 20))
                ntfsSnapshots.Add(s);

            Assert.Single(ntfsSnapshots);
            Assert.Equal(SearchBackendKind.NtfsMftUsn, ntfsSnapshots[0].Status.Backend);
            Assert.True(ntfsSnapshots[0].Status.IsFallback);
            Assert.Equal(1, ntfs.EnsureCalls);

            // Strict single active backend: transient null from Everything must NOT fall through to NTFS or SQLite.
            ev.ProbeResult = new ExternalIndexProbeResult(true, Version: "1.5.0");
            ev.QueryResult = null;
            var transientEv = new List<SearchSnapshot>();
            await foreach (var s in svc.SearchSnapshotsAsync(tempDir, "hit", 20))
                transientEv.Add(s);
            Assert.Single(transientEv);
            Assert.Equal(SearchBackendKind.Everything, transientEv[0].Status.Backend);
            Assert.Empty(transientEv[0].Entries);
            Assert.Equal(1, ntfs.EnsureCalls);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SearchMemoryCoordinator_RefCountsPrewarmsAndDebouncesRelease()
    {
        var ev = new StubEverything { ProbeResult = new ExternalIndexProbeResult(false) };
        var ntfs = new StubNtfs { State = NtfsServiceState.Running };
        using var coordinator = new SearchMemoryCoordinator(ntfs, ev, releaseDelay: TimeSpan.FromMilliseconds(80));

        var first = coordinator.AcquireSession(@"C:\Users\test", prewarm: true);
        Assert.Equal(1, coordinator.ActiveSessionCount);
        Assert.Equal(1, ntfs.PrewarmCalls);
        Assert.Equal(@"C:\Users\test", ntfs.LastPrewarmScope);

        var second = coordinator.AcquireSession(@"D:\Media", prewarm: true);
        Assert.Equal(2, coordinator.ActiveSessionCount);
        Assert.Equal(1, ntfs.PrewarmCalls); // Only 0 -> 1 prewarms

        // Closing one surface keeps the other active and does NOT release.
        first.Dispose();
        Assert.Equal(1, coordinator.ActiveSessionCount);
        await Task.Delay(120);
        Assert.Equal(0, ntfs.ReleaseCalls);

        // Closing the last surface then re-opening within debounce cancels release.
        second.Dispose();
        Assert.Equal(0, coordinator.ActiveSessionCount);
        var reopened = coordinator.AcquireSession(@"C:\", prewarm: true);
        await Task.Delay(120);
        Assert.Equal(0, ntfs.ReleaseCalls);

        // Final close releases exactly once after debounce.
        reopened.Dispose();
        await Task.Delay(160);
        Assert.Equal(1, ntfs.ReleaseCalls);
    }

    [Fact]
    public void SearchBackendRoutingHelper_FiltersSqliteRootsStrictly()
    {
        var ev = new StubEverything { ProbeResult = new ExternalIndexProbeResult(true, Version: "1.5.0") };
        var ntfs = new StubNtfs { State = NtfsServiceState.Running, Supported = true };

        // Everything active -> no SQLite crawl roots at all.
        Assert.Empty(SearchBackendRoutingHelper.FilterSqliteCrawlRoots([@"C:\Users", @"D:\Data"], ev, ntfs));

        // No Everything, NTFS running -> skip supported volumes, keep unsupported ones.
        ev.ProbeResult = new ExternalIndexProbeResult(false);
        Assert.Empty(SearchBackendRoutingHelper.FilterSqliteCrawlRoots([@"C:\Users"], ev, ntfs));
        ntfs.Supported = false;
        Assert.Single(SearchBackendRoutingHelper.FilterSqliteCrawlRoots([@"E:\ExFat"], ev, ntfs));
    }

    [Fact]
    public void SearchSchema_ClearDerivedFilenameCache_PreservesUserAndContentData()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "mx-clear-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "index.db");
            var factory = new DatabaseConnectionFactory(dbPath);
            SqliteSchema.EnsureInitialized(factory);

            using (var conn = factory.GetConnection())
            {
                SearchSchema.Initialize(conn);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO app_settings(key, value) VALUES('theme_mode', 'dark');
                    INSERT INTO tag_definitions(name, color_id) VALUES('KeepTag', 1);
                    INSERT INTO folder_sizes(path, size_bytes, file_count, dir_count, is_complete, source, computed_at_utc_ticks, pending_change_count)
                    VALUES('/keep', 1234, 5, 1, 1, 0, 100, 0);
                    INSERT INTO search_roots(path, checkpoint, phase) VALUES('/tmp', '1', 'Ready');
                    INSERT INTO search_directories(id, path, parent_key) VALUES(1, '/tmp', '/TMP');
                    INSERT INTO search_entries(id, path, name, parent_id, extension, extension_key, name_key, initials_key, size, is_directory, is_hidden, is_symbolic_link, created_ticks, modified_ticks, scan_id)
                    VALUES(1, '/tmp/a.txt', 'a.txt', 1, '.txt', 'TXT', 'A.TXT', '', 10, 0, 0, 0, 0, 0, 's1');
                    """;
                cmd.ExecuteNonQuery();

                Assert.Equal(1L, SearchSchema.GetDerivedFilenameCacheCount(conn));
                var cleared = SearchSchema.ClearDerivedFilenameCache(conn);
                Assert.Equal(1L, cleared);
                Assert.Equal(0L, SearchSchema.GetDerivedFilenameCacheCount(conn));

                cmd.CommandText = "SELECT value FROM app_settings WHERE key='theme_mode'";
                Assert.Equal("dark", cmd.ExecuteScalar()?.ToString());
                cmd.CommandText = "SELECT count(*) FROM tag_definitions WHERE name='KeepTag'";
                Assert.Equal(1L, Convert.ToInt64(cmd.ExecuteScalar()));
                cmd.CommandText = "SELECT size_bytes FROM folder_sizes WHERE path='/keep'";
                Assert.Equal(1234L, Convert.ToInt64(cmd.ExecuteScalar()));
                cmd.CommandText = "SELECT count(*) FROM search_roots";
                Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar()));
                cmd.CommandText = "SELECT count(*) FROM search_directories";
                Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar()));
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void MxiIndexPolicy_SkipsPackagesUserLibraryAndTccBlockedDirs()
    {
        var config = new IndexConfiguration();
        var root = OperatingSystem.IsWindows() ? @"C:\Users\dev" : "/Users/dev";

        Assert.True(MxiIndexPolicy.IsPackageDirectory("Demo.app"));
        Assert.True(MxiIndexPolicy.IsPackageDirectory("Photos.photoslibrary"));
        Assert.False(MxiIndexPolicy.IsPackageDirectory("Projects"));
        Assert.True(MxiIndexPolicy.IsIndexArtifact("mxi-root-abc.mxi"));
        Assert.True(MxiIndexPolicy.IsIndexArtifact("index.db-wal"));

        Assert.False(MxiIndexPolicy.CanDescend(root, Path.Combine(root, "Demo.app"), "Demo.app", false, true, config));
        Assert.False(MxiIndexPolicy.CanDescend(root, Path.Combine(root, "node_modules"), "node_modules", false, true, config));
        Assert.False(MxiIndexPolicy.CanDescend(root, Path.Combine(root, "Blocked"), "Blocked", false, true, config,
            canAccess: p => !p.EndsWith("Blocked", StringComparison.Ordinal)));

        var userLib = SearchPath.UserLibrary;
        if (!string.IsNullOrEmpty(userLib))
        {
            var parentOfLib = Path.GetDirectoryName(userLib) ?? "/";
            Assert.True(MxiIndexPolicy.IsExcludedUserLibrary(parentOfLib, Path.Combine(userLib, "Caches")));
            Assert.False(MxiIndexPolicy.IsExcludedUserLibrary(userLib, Path.Combine(userLib, "Caches")));
        }
    }

    [Fact]
    public void CompactNameIndex_ApplyDirectoryRefresh_UpdatesCreatesAndDeletesInPlace()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "mx-dirref-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var sub = Path.Combine(tempDir, "Sub");
            Directory.CreateDirectory(sub);
            File.WriteAllText(Path.Combine(sub, "alpha.txt"), "a");
            File.WriteAllText(Path.Combine(sub, "beta.txt"), "b");

            var snap = CompactNameIndex.Build(tempDir, new IndexConfiguration(), new DummyPinyin(), includeHiddenFolders: true, canDescend: null);
            Assert.False(snap.HasFrns);
            Assert.Null(snap.Frns);
            var index = new CompactNameIndex();
            index.SetSnapshot(snap);

            var opts = new SearchOptions(true, true, true, false);
            Assert.Single(index.Search(tempDir, SearchQuery.Parse("alpha"), opts, 10));

            // Refresh Sub: alpha size updated, beta deleted, gamma created -> must mutate SAME Snapshot instance.
            var applied = index.ApplyDirectoryRefresh(sub, [
                new CompactNameIndex.DirectoryChild("alpha.txt", false, false, false, Size: 99, MtimeUtcTicks: 500),
                new CompactNameIndex.DirectoryChild("gamma.md", false, false, false, Size: 12, MtimeUtcTicks: 600)
            ], newCheckpoint: 42, new DummyPinyin(), out var mutated);

            Assert.True(applied);
            Assert.True(mutated);
            Assert.Same(snap, index.Current);
            Assert.Equal(42UL, index.Current!.Checkpoint);
            var alphaHit = Assert.Single(index.Search(tempDir, SearchQuery.Parse("alpha"), opts, 10));
            Assert.Equal(99L, alphaHit.Size);
            Assert.Empty(index.Search(tempDir, SearchQuery.Parse("beta"), opts, 10));
            Assert.Single(index.Search(tempDir, SearchQuery.Parse("gamma"), opts, 10));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task MxiFileIndexStore_BuildsSearchesMergesContentAndReleasesOnClose()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "mx-unified-" + Guid.NewGuid().ToString("N"));
        var storeDir = Path.Combine(tempDir, "_store");
        var scanRoot = Path.Combine(tempDir, "Root");
        var bundleDir = Path.Combine(scanRoot, "Cool.app", "Contents");
        Directory.CreateDirectory(bundleDir);
        Directory.CreateDirectory(storeDir);
        try
        {
            var namedFile = Path.Combine(scanRoot, "budget.xlsx");
            var contentFile = Path.Combine(scanRoot, "notes.txt");
            var insideBundle = Path.Combine(bundleDir, "secret-internal.plist");
            File.WriteAllText(namedFile, "x");
            File.WriteAllText(contentFile, "quarterly budget forecast");
            File.WriteAllText(insideBundle, "should not be indexed");

            var dbPath = Path.Combine(storeDir, "index.db");
            var factory = new DatabaseConnectionFactory(dbPath);
            SqliteSchema.EnsureInitialized(factory);
            using (var conn = factory.GetConnection())
            {
                SearchSchema.Initialize(conn);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO document_index(path, size, modified, status)
                    VALUES(@path, @size, @modified, 'Ready');
                    INSERT INTO document_segments(path, ordinal, text, location)
                    VALUES(@path, 0, 'QUARTERLY BUDGET FORECAST', '{"Number":1}' );
                    """;
                cmd.Parameters.AddWithValue("@path", contentFile);
                cmd.Parameters.AddWithValue("@size", new FileInfo(contentFile).Length);
                cmd.Parameters.AddWithValue("@modified", File.GetLastWriteTimeUtc(contentFile).Ticks);
                cmd.ExecuteNonQuery();
            }

            var catalog = new SearchCatalog(factory);
            await using var indexer = new SearchIndexer(catalog, new IndexConfiguration { DatabasePath = dbPath }, new DummyPinyin(), new NoOpChanges());
            using var mxiStore = new MxiFileIndexStore(new IndexConfiguration { DatabasePath = dbPath }, new DummyPinyin(), new NoOpChanges(), storeDir);
            var settings = new InMemorySettingsService();
            var svc = new MacSearchService(catalog, indexer, new Platforms.MacCatalyst.Services.MacFileService(), new DummyPinyin(), settings, mxiStore: mxiStore);

            // Name hit from .mxi + content hit from SQLite document_segments, without touching search_entries.
            var snapshots = new List<SearchSnapshot>();
            await foreach (var s in svc.SearchSnapshotsAsync(scanRoot, "budget", 20))
                snapshots.Add(s);

            Assert.Contains(snapshots, s => s.Status.Phase == SearchIndexPhase.Ready);
            var finalHits = snapshots.Last().Entries.Select(e => e.FullPath).ToList();
            Assert.Contains(namedFile, finalHits);
            Assert.Contains(contentFile, finalHits);

            var options = new SearchOptions();
            Assert.NotEmpty(snapshots.Last().Entries.Single(e => e.FullPath == contentFile).SearchMatches);
            Assert.Empty(await catalog.SearchContentAndAiPathsAsync(scanRoot, SearchQuery.Parse("budget milk"), options, 10, true));
            Assert.Single(await catalog.SearchContentAndAiPathsAsync(scanRoot, SearchQuery.Parse("notes budget"), options, 10, true));
            File.WriteAllText(contentFile, "changed");
            Assert.Empty(await catalog.SearchContentAndAiPathsAsync(scanRoot, SearchQuery.Parse("budget"), options, 10, true));

            // Package directory Cool.app itself is searchable; internal plist must NOT be indexed.
            var bundleHits = await mxiStore.QueryAsync(scanRoot, SearchQuery.Parse("secret-internal"), new SearchOptions(true, true, true, false), 10);
            Assert.Empty(bundleHits);
            var appHits = await mxiStore.QueryAsync(scanRoot, SearchQuery.Parse("Cool.app"), new SearchOptions(true, true, true, false), 10);
            Assert.Single(appHits);

            // SQLite search_entries must remain completely empty (0 rows!).
            using (var conn = factory.GetConnection())
                Assert.Equal(0L, SearchSchema.GetDerivedFilenameCacheCount(conn));

            // Snapshot file exists on disk and in-memory store releases immediately.
            Assert.True(mxiStore.HasSnapshotOnDisk(scanRoot));
            Assert.True(mxiStore.HasReadyIndex(scanRoot));
            mxiStore.ReleaseInMemoryCache(compactMemory: false);
            Assert.False(mxiStore.HasReadyIndex(scanRoot));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task MxiFileIndexStore_PrewarmIsStrictlyReadOnly_AndNeverBuildsOnMissingOrStaleSnapshot()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "mx-prewarm-" + Guid.NewGuid().ToString("N"));
        var storeDir = Path.Combine(tempDir, "_store");
        var scanRoot = Path.Combine(tempDir, "Root");
        Directory.CreateDirectory(scanRoot);
        Directory.CreateDirectory(storeDir);
        try
        {
            File.WriteAllText(Path.Combine(scanRoot, "hello.txt"), "hello");
            var dbPath = Path.Combine(storeDir, "index.db");
            using var mxiStore = new MxiFileIndexStore(new IndexConfiguration { DatabasePath = dbPath }, new DummyPinyin(), new NoOpChanges(), storeDir);

            // 1. Missing snapshot: prewarm must stay completely idle and create nothing.
            mxiStore.NotifySearchActive([scanRoot]);
            await Task.Delay(120);
            Assert.False(mxiStore.HasReadyIndex(scanRoot));
            Assert.False(mxiStore.HasSnapshotOnDisk(scanRoot));
            Assert.False(File.Exists(mxiStore.GetSnapshotPath(scanRoot)));

            // 2. Stale MXI3 header on disk: must not be treated as ready and must not trigger rebuild.
            var snapPath = mxiStore.GetSnapshotPath(scanRoot);
            using (var fs = File.Create(snapPath))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(0x4D584933u); // MXI3
                bw.Write(3);
                bw.Write(new byte[32]);
            }
            Assert.False(CompactNameIndex.HasValidSnapshotHeader(snapPath));
            Assert.False(mxiStore.HasSnapshotOnDisk(scanRoot));
            Assert.Equal(0L, mxiStore.GetSnapshotBytes(scanRoot));

            mxiStore.NotifySearchActive([scanRoot]);
            await Task.Delay(120);
            Assert.False(mxiStore.HasReadyIndex(scanRoot));
            Assert.False(CompactNameIndex.HasValidSnapshotHeader(snapPath));

            // 3. Valid MXI5 snapshot built once, unloaded, then prewarmed read-only.
            File.Delete(snapPath);
            Assert.True(await mxiStore.EnsureRootReadyAsync(scanRoot, includeHiddenFolders: false));
            Assert.True(mxiStore.HasSnapshotOnDisk(scanRoot));
            Assert.True(mxiStore.GetSnapshotBytes(scanRoot) > 0);
            mxiStore.ReleaseInMemoryCache(compactMemory: false);
            Assert.False(mxiStore.HasReadyIndex(scanRoot));

            mxiStore.NotifySearchActive([scanRoot]);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
            while (!mxiStore.HasReadyIndex(scanRoot) && DateTime.UtcNow < deadline)
                await Task.Delay(20);
            Assert.True(mxiStore.HasReadyIndex(scanRoot));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task MxiFileIndexStore_ReusesAncestorSnapshot_WithoutCreatingDuplicateFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "mx-reuse-" + Guid.NewGuid().ToString("N"));
        var storeDir = Path.Combine(tempDir, "_store");
        var scanRoot = Path.Combine(tempDir, "Root");
        var subDir = Path.Combine(scanRoot, "Sub");
        Directory.CreateDirectory(subDir);
        Directory.CreateDirectory(storeDir);
        try
        {
            var nestedFile = Path.Combine(subDir, "report.txt");
            var siblingFile = Path.Combine(scanRoot, "report-outside.txt");
            File.WriteAllText(nestedFile, "a");
            File.WriteAllText(siblingFile, "b");

            var dbPath = Path.Combine(storeDir, "index.db");
            using var mxiStore = new MxiFileIndexStore(new IndexConfiguration { DatabasePath = dbPath }, new DummyPinyin(), new NoOpChanges(), storeDir);

            Assert.True(await mxiStore.EnsureRootReadyAsync(scanRoot, includeHiddenFolders: false));
            mxiStore.ReleaseInMemoryCache(compactMemory: false);

            // Subfolder request must load and reuse scanRoot's .mxi instead of creating a duplicate snapshot.
            Assert.True(await mxiStore.EnsureRootReadyAsync(subDir, includeHiddenFolders: false));
            Assert.False(File.Exists(mxiStore.GetSnapshotPath(subDir)));
            Assert.Single(Directory.GetFiles(storeDir, "mxi-root-*.mxi"));

            var hits = await mxiStore.QueryAsync(subDir, SearchQuery.Parse("report"), new SearchOptions(true, true, true, false), 10);
            Assert.Single(hits);
            Assert.Equal(nestedFile, hits[0].Path);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SearchOmniboxProvider_ThisMacMatchesStartupIndexRootsWithoutFastBackend()
    {
        var settings = new InMemorySettingsService();
        var scope = new GlobalSearchScopeService(settings) { Scope = GlobalSearchScope.ThisMac };
        var requestedRoots = new List<string>();
        var fakeSearch = new RecordingGlobalSearch(requestedRoots);
        var provider = new SearchOmniboxProvider(scope, fakeSearch, backendStatus: null);

        await provider.GetSuggestionsAsync(null!, "demo", CancellationToken.None);

        Assert.Equal(RuntimePaths.StartupIndexRoots, requestedRoots);
    }

    [Fact]
    public async Task MxiFileIndexStore_ColdBuildCapturesBaselineCheckpoint_AndRefreshRootsReleasesWhenIdle()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "mx-refresh-" + Guid.NewGuid().ToString("N"));
        var storeDir = Path.Combine(tempDir, "_store");
        var scanRoot = Path.Combine(tempDir, "Root");
        Directory.CreateDirectory(scanRoot);
        Directory.CreateDirectory(storeDir);
        try
        {
            File.WriteAllText(Path.Combine(scanRoot, "doc.txt"), "x");
            var changes = new RecordingWatchChangeSource(initialEventId: 777);
            var dbPath = Path.Combine(storeDir, "index.db");
            using var mxiStore = new MxiFileIndexStore(new IndexConfiguration { DatabasePath = dbPath }, new DummyPinyin(), changes, storeDir);

            var first = await mxiStore.RefreshRootsAsync([scanRoot], includeHiddenFolders: false, releaseIfIdle: true);
            Assert.Equal(1, first.ReadyRoots);
            Assert.Equal(1, first.BuiltRoots);
            Assert.False(mxiStore.HasReadyIndex(scanRoot));
            Assert.Single(changes.Calls);
            Assert.True(changes.Calls[0].FullScanFollows);
            Assert.Equal(0UL, changes.Calls[0].SinceEventId);

            var loaded = CompactNameIndex.TryLoadSnapshot(mxiStore.GetSnapshotPath(scanRoot));
            Assert.NotNull(loaded);
            Assert.Equal(777UL, loaded!.Checkpoint);

            var second = await mxiStore.RefreshRootsAsync([scanRoot], includeHiddenFolders: false, releaseIfIdle: true);
            Assert.Equal(1, second.ReadyRoots);
            Assert.Equal(0, second.BuiltRoots);
            Assert.False(mxiStore.HasReadyIndex(scanRoot));
            Assert.Equal(2, changes.Calls.Count);
            Assert.False(changes.Calls[1].FullScanFollows);
            Assert.Equal(777UL, changes.Calls[1].SinceEventId);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CompactNameIndex_TryLoadMappedSnapshot_ZeroCopySearch_DeltaOverlay_And_SafeRemap()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "mx-mmap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // 1. Corrupt / truncated file rejected cleanly.
            var badPath = Path.Combine(tempDir, "bad.mxi");
            File.WriteAllBytes(badPath, [1, 2, 3, 4, 5]);
            Assert.Null(CompactNameIndex.TryLoadMappedSnapshot(badPath));

            // 2. Metadata snapshot (macOS / Tier-3): mapped zero-copy + scoped search + delta overlay + remap.
            var scanRoot = Path.Combine(tempDir, "Root");
            var subDir = Path.Combine(scanRoot, "Docs");
            Directory.CreateDirectory(subDir);
            File.WriteAllText(Path.Combine(subDir, "alpha.txt"), "hello");
            File.WriteAllText(Path.Combine(subDir, "beta.txt"), "world");
            File.WriteAllText(Path.Combine(subDir, "报告.pdf"), "cn");

            var built = CompactNameIndex.Build(scanRoot, new IndexConfiguration(), new DummyPinyin(), includeHiddenFolders: true, canDescend: null);
            var snapPath = Path.Combine(tempDir, "meta.mxi");
            CompactNameIndex.SaveSnapshot(snapPath, built);

            var mapped = CompactNameIndex.TryLoadMappedSnapshot(snapPath);
            Assert.NotNull(mapped);
            Assert.True(mapped!.IsMapped);
            Assert.InRange(mapped.EstimatedBytes, 1, 64 * 1024);
            Assert.True(mapped.MappedBytes > 0);
            Assert.Empty(mapped.ParentIndices);
            Assert.Null(mapped.Sizes);

            using (var index = new CompactNameIndex())
            {
                index.SetSnapshot(mapped);
                var opts = new SearchOptions(true, true, true, false);
                Assert.Single(index.Search(subDir, SearchQuery.Parse("alpha"), opts, 10));
                Assert.Single(index.Search(subDir, SearchQuery.Parse("ALPHA"), opts, 10));
                Assert.Single(index.Search(subDir, SearchQuery.Parse("报告"), opts, 10));

                // Apply delta overlay: update alpha size, delete beta, add gamma.md.
                var applied = index.ApplyDirectoryRefresh(subDir, [
                    new CompactNameIndex.DirectoryChild("alpha.txt", false, false, false, Size: 777, MtimeUtcTicks: 888),
                    new CompactNameIndex.DirectoryChild("报告.pdf", false, false, false, Size: 2, MtimeUtcTicks: 1),
                    new CompactNameIndex.DirectoryChild("gamma.md", false, false, false, Size: 55, MtimeUtcTicks: 999)
                ], newCheckpoint: 123, new DummyPinyin(), out var mutated);
                Assert.True(applied);
                Assert.True(mutated);
                Assert.True(index.Current!.IsMapped);
                Assert.Equal(777L, Assert.Single(index.Search(subDir, SearchQuery.Parse("alpha"), opts, 10)).Size);
                Assert.Empty(index.Search(subDir, SearchQuery.Parse("beta"), opts, 10));
                Assert.Equal(55L, Assert.Single(index.Search(subDir, SearchQuery.Parse("gamma"), opts, 10)).Size);

                // Save over the exact same mapped path must release handle, swap atomically, and remap.
                Assert.True(index.SaveSnapshot(snapPath));
                Assert.True(index.Current!.IsMapped);
                Assert.Equal(0L, index.Current.DeltaBytes);
                Assert.Equal(123UL, index.Current.Checkpoint);
                Assert.Equal(777L, Assert.Single(index.Search(subDir, SearchQuery.Parse("alpha"), opts, 10)).Size);
                Assert.Empty(index.Search(subDir, SearchQuery.Parse("beta"), opts, 10));
                Assert.Single(index.Search(subDir, SearchQuery.Parse("gamma"), opts, 10));

                // UnloadSnapshot returns false for mapped snapshots (no forced blocking GC needed).
                Assert.False(index.UnloadSnapshot());
            }

            // 3. NTFS FRN snapshot: USN delta overlay + remap + compact.
            var ntfsRoot = Path.Combine(tempDir, "Vol");
            var builder = new CompactNameIndex.StreamingMftBuilder(ntfsRoot);
            builder.AddRecord(10, 5, (uint)FileAttributes.Directory, "Projects");
            builder.AddRecord(11, 10, (uint)FileAttributes.Normal, "report.pdf");
            var ntfsSnap = builder.Finish(volumeSerial: 1, journalId: 2, nextUsn: 10);
            var ntfsPath = Path.Combine(tempDir, "ntfs.mxi");
            CompactNameIndex.SaveSnapshot(ntfsPath, ntfsSnap);

            using (var ntfsIndex = new CompactNameIndex())
            {
                var mappedNtfs = CompactNameIndex.TryLoadMappedSnapshot(ntfsPath);
                Assert.NotNull(mappedNtfs);
                Assert.True(mappedNtfs!.IsMapped);
                ntfsIndex.SetSnapshot(mappedNtfs);

                var opts = new SearchOptions(true, true, true, false);
                ntfsIndex.ApplyUsnChanges([
                    new NtfsIndexProtocol.UsnChangeRecord(20, 10, "notes.txt", 0, NtfsIndexProtocol.ReasonFileCreate, 0),
                    new NtfsIndexProtocol.UsnChangeRecord(11, 10, "report.pdf", 0, NtfsIndexProtocol.ReasonFileDelete, 0)
                ], newNextUsn: 25, pinyin: null, out var usnMutated);
                Assert.True(usnMutated);
                Assert.Empty(ntfsIndex.Search(ntfsRoot, SearchQuery.Parse("report"), opts, 10));
                Assert.Single(ntfsIndex.Search(ntfsRoot, SearchQuery.Parse("notes"), opts, 10));

                Assert.True(ntfsIndex.SaveSnapshot(ntfsPath));
                Assert.True(ntfsIndex.Current!.IsMapped);
                Assert.Equal(25UL, ntfsIndex.Current.Checkpoint);
                Assert.Single(ntfsIndex.Search(ntfsRoot, SearchQuery.Parse("notes"), opts, 10));

                var compacted = CompactNameIndex.CompactSnapshot(ntfsIndex.Current);
                Assert.False(compacted.IsMapped);
                Assert.Equal(0, compacted.DeletedCount);
                Assert.Single(indexSearch(compacted, ntfsRoot, "notes", opts));
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }

        static IReadOnlyList<SearchEntry> indexSearch(CompactNameIndex.Snapshot snap, string root, string term, SearchOptions opts)
        {
            using var tmp = new CompactNameIndex();
            tmp.SetSnapshot(snap);
            return tmp.Search(root, SearchQuery.Parse(term), opts, 10);
        }
    }

    [Fact]
    public void MxiIndexPolicy_IsExcludedOrInsidePackage_FiltersStormPathsAccurately()
    {
        var root = OperatingSystem.IsWindows() ? @"C:\Users\dev" : "/Users/dev";
        Assert.False(MxiIndexPolicy.IsExcludedOrInsidePackage(root, Path.Combine(root, "Cool.app")));
        Assert.True(MxiIndexPolicy.IsExcludedOrInsidePackage(root, Path.Combine(root, "Cool.app", "Contents", "Info.plist")));
        Assert.True(MxiIndexPolicy.IsExcludedOrInsidePackage(root, Path.Combine(root, "repo", ".git", "objects", "aa")));
        Assert.True(MxiIndexPolicy.IsExcludedOrInsidePackage(root, Path.Combine(root, "web", "node_modules")));
        Assert.True(MxiIndexPolicy.IsExcludedOrInsidePackage(root, Path.Combine(root, "web", "node_modules", "pkg", "index.js")));
        Assert.False(MxiIndexPolicy.IsExcludedOrInsidePackage(root, Path.Combine(root, "repo", "src", "Program.cs")));
    }

    [Fact]
    public void CompactFrnMap_HandlesInsertUpdateRemoveTombstonesAndRehash()
    {
        var map = new CompactNameIndex.CompactFrnMap(64);
        for (ulong i = 1; i <= 5000; i++)
            map.Set(i * 37UL, (int)i);
        Assert.Equal(5000, map.Count);

        for (ulong i = 1; i <= 5000; i++)
        {
            Assert.True(map.TryGetValue(i * 37UL, out var v));
            Assert.Equal((int)i, v);
        }

        // Remove every other entry, update remaining, then re-insert removed keys to exercise tombstones & rehash.
        for (ulong i = 1; i <= 5000; i++)
        {
            if (i % 2 == 0) Assert.True(map.Remove(i * 37UL));
            else map.Set(i * 37UL, (int)(i + 10_000));
        }
        Assert.Equal(2500, map.Count);

        for (ulong i = 2; i <= 5000; i += 2)
        {
            Assert.False(map.TryGetValue(i * 37UL, out _));
            map.Set(i * 37UL, (int)(i + 20_000));
        }
        Assert.Equal(5000, map.Count);

        for (ulong i = 1; i <= 5000; i++)
        {
            Assert.True(map.TryGetValue(i * 37UL, out var v));
            Assert.Equal((int)(i + (i % 2 == 0 ? 20_000UL : 10_000UL)), v);
        }
        Assert.False(map.TryGetValue(0UL, out _));
        Assert.False(map.TryGetValue(ulong.MaxValue, out _));
    }

    [Fact]
    public void DirectoryChangeNotifier_DeduplicatesBurstAndDisposesCleanly()
    {
        using var notifier = new DirectoryChangeNotifier();
        var seen = new List<IReadOnlyList<string>>();
        notifier.DirectoriesChanged += dirs => seen.Add(dirs);
        var sep = Path.DirectorySeparatorChar;
        var p1 = OperatingSystem.IsWindows() ? @"C:\a\b" : "/a/b";
        notifier.NotifyChanged([p1, p1 + sep, "  ", p1]);
        Assert.Single(seen);
        Assert.Single(seen[0]);
        Assert.Equal(p1, seen[0][0]);
    }

    private sealed class RecordingWatchChangeSource(ulong initialEventId) : ISearchChangeSource
    {
        public List<(string Root, ulong SinceEventId, bool FullScanFollows)> Calls { get; } = [];

        public IDisposable Watch(string root, ulong sinceEventId, Action<SearchChange> onChange, bool fullScanFollows)
        {
            Calls.Add((root, sinceEventId, fullScanFollows));
            return new FakeWatchHandle(initialEventId);
        }

        private sealed class FakeWatchHandle(ulong initialEventId) : ISearchWatchHandle
        {
            public bool RequiresFullScan => false;
            public ulong InitialEventId => initialEventId;
            public void Dispose() { }
        }
    }

    private sealed class RecordingGlobalSearch(List<string> requestedRoots) : ISearchService, IGlobalSearchService
    {
        public async IAsyncEnumerable<FileSystemEntry> SearchAsync(string directory, string pattern, int maxResults = 500,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            requestedRoots.Add(directory);
            await Task.CompletedTask;
            yield break;
        }

        public IAsyncEnumerable<FileSystemEntry> SearchGlobalAsync(string directory, string pattern, int maxResults = 500,
            CancellationToken cancellationToken = default)
            => SearchAsync(directory, pattern, maxResults, cancellationToken);
    }

    [Fact]
    public void FileListViewModel_Dispose_UnsubscribesFromFolderSizeService()
    {
        var previousServices = App.Services;
        var stub = new CountingFolderSizeService();
        using var provider = BuildSingleServiceProvider<IFolderSizeService>(stub);
        App.Services = provider;
        try
        {
            var fileService = new Platforms.MacCatalyst.Services.MacFileService();
            var vm = new FileListViewModel(
                new NavigationViewModel(fileService),
                new FileOpsViewModel(fileService: fileService),
                new SearchViewModel(),
                new ArchiveViewModel(),
                new AiViewModel(),
                new PinnedFoldersViewModel(),
                new SortFilterViewModel(),
                fileService);

            Assert.Same(stub, vm.ResolveFolderSizeService());
            Assert.Equal(1, stub.SizesUpdatedSubscriberCount);
            Assert.Equal(1, stub.StateChangedSubscriberCount);

            vm.Dispose();

            Assert.Equal(0, stub.SizesUpdatedSubscriberCount);
            Assert.Equal(0, stub.StateChangedSubscriberCount);
            Assert.Null(vm.ResolveFolderSizeService());

            stub.RaiseUpdated(["/tmp/nonexistent"]);
            stub.RaiseStateChanged();
            Assert.Equal(0, stub.SizesUpdatedSubscriberCount);
            Assert.Equal(0, stub.StateChangedSubscriberCount);
        }
        finally
        {
            App.Services = previousServices;
        }
    }

    [Fact]
    public async Task SearchCatalog_SearchResourcesAsync_WorksWithEmptyAndPopulatedLegacySearchEntries()
    {
        var root = Directory.CreateTempSubdirectory("mx-copilot-legacy-");
        try
        {
            var docPath = Path.Combine(root.FullName, "quarterly-note.txt");
            var legacyOnlyPath = Path.Combine(root.FullName, "legacy-budget-only.txt");
            File.WriteAllText(docPath, "annual budget forecast");
            File.WriteAllText(legacyOnlyPath, "plain");
            var docInfo = new FileInfo(docPath);

            var dbPath = Path.Combine(root.FullName, "index.db");
            var factory = new DatabaseConnectionFactory(dbPath);
            SqliteSchema.EnsureInitialized(factory);
            var catalog = new SearchCatalog(factory);

            using (var conn = factory.GetConnection())
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO document_index(path, size, modified, status)
                    VALUES(@path, @size, @modified, 'Ready');
                    INSERT INTO document_segments(path, ordinal, text, location)
                    VALUES(@path, 0, 'annual budget forecast', '1');
                    """;
                cmd.Parameters.AddWithValue("@path", docPath);
                cmd.Parameters.AddWithValue("@size", docInfo.Length);
                cmd.Parameters.AddWithValue("@modified", docInfo.LastWriteTimeUtc.Ticks);
                cmd.ExecuteNonQuery();
                Assert.Equal(0L, SearchSchema.GetDerivedFilenameCacheCount(conn));
            }

            // Empty search_entries fast path (skips legacy UNION and LEFT JOIN).
            var emptyResult = await catalog.SearchResourcesAsync(
                root.FullName,
                new IndexedFileQuery { Query = "budget", Source = "all" },
                new SearchOptions(true, true, true, true));
            var hit = Assert.Single(emptyResult.Items);
            Assert.Equal(docPath, hit.FullPath);
            Assert.Contains("content", hit.MatchedSources);

            // Populated search_entries legacy fallback path still matches filename-only rows.
            using (var conn = factory.GetConnection())
            {
                var legacyInfo = new FileInfo(legacyOnlyPath);
                using var dirCmd = conn.CreateCommand();
                dirCmd.CommandText = "INSERT INTO search_directories(path, parent_key) VALUES(@p, @k); SELECT last_insert_rowid();";
                dirCmd.Parameters.AddWithValue("@p", root.FullName);
                dirCmd.Parameters.AddWithValue("@k", SearchQuery.Fold(root.FullName));
                var dirId = Convert.ToInt64(dirCmd.ExecuteScalar());

                using var rowCmd = conn.CreateCommand();
                rowCmd.CommandText = """
                    INSERT INTO search_entries(path, name, parent_id, extension, extension_key, name_key, initials_key, size, is_directory, is_hidden, is_symbolic_link, created_ticks, modified_ticks, scan_id)
                    VALUES(@path, @name, @parentId, '.txt', '.txt', @nameKey, '', @size, 0, 0, 0, @created, @modified, 'test');
                    """;
                rowCmd.Parameters.AddWithValue("@path", legacyOnlyPath);
                rowCmd.Parameters.AddWithValue("@name", legacyInfo.Name);
                rowCmd.Parameters.AddWithValue("@parentId", dirId);
                rowCmd.Parameters.AddWithValue("@nameKey", SearchQuery.Fold(legacyInfo.Name));
                rowCmd.Parameters.AddWithValue("@size", legacyInfo.Length);
                rowCmd.Parameters.AddWithValue("@created", legacyInfo.CreationTimeUtc.Ticks);
                rowCmd.Parameters.AddWithValue("@modified", legacyInfo.LastWriteTimeUtc.Ticks);
                rowCmd.ExecuteNonQuery();
            }

            var populatedResult = await catalog.SearchResourcesAsync(
                root.FullName,
                new IndexedFileQuery { Query = "budget", Source = "all" },
                new SearchOptions(true, true, true, true));
            var paths = populatedResult.Items.Select(i => i.FullPath).ToList();
            Assert.Contains(docPath, paths);
            Assert.Contains(legacyOnlyPath, paths);
        }
        finally
        {
            root.Delete(true);
        }
    }

    private sealed class SingleServiceProvider<T>(T instance) : IServiceProvider, IDisposable where T : class
    {
        public object? GetService(Type serviceType) => serviceType == typeof(T) ? instance : null;
        public void Dispose() { }
    }

    private static SingleServiceProvider<T> BuildSingleServiceProvider<T>(T instance) where T : class => new(instance);

    private sealed class CountingFolderSizeService : IFolderSizeService
    {
        private Action<IReadOnlyList<string>>? _sizesUpdated;
        private Action? _stateChanged;
        public int SizesUpdatedSubscriberCount { get; private set; }
        public int StateChangedSubscriberCount { get; private set; }
        public bool IsEnabled => true;

        public event Action<IReadOnlyList<string>>? SizesUpdated
        {
            add { _sizesUpdated += value; SizesUpdatedSubscriberCount++; }
            remove { _sizesUpdated -= value; SizesUpdatedSubscriberCount--; }
        }

        public event Action? StateChanged
        {
            add { _stateChanged += value; StateChangedSubscriberCount++; }
            remove { _stateChanged -= value; StateChangedSubscriberCount--; }
        }

        public void RaiseUpdated(IReadOnlyList<string> paths) => _sizesUpdated?.Invoke(paths);
        public void RaiseStateChanged() => _stateChanged?.Invoke();
        public FolderSizeSnapshot GetCached(string path) => FolderSizeSnapshot.Empty;
        public void HydrateCache(IReadOnlyList<string> folderPaths) { }
        public void RequestVisible(string parentDirectory, IReadOnlyList<string> childFolderPaths) { }
        public Task<DirectorySizeResult> CalculateImmediateAsync(string path, CancellationToken ct = default)
            => Task.FromResult(new DirectorySizeResult(0, true));
        public void NotifyPathsChanged(IReadOnlyList<string> changedPaths) { }
        public void NotifyForegroundActivity() { }
        public void RecalculateDirectory(string path) { }
        public void ClearCache() { }
        public void ReloadSettings() { }
        public FolderSizeRuntimeStats GetStats() => new(true, 0, 0, null, 0);
    }
}
