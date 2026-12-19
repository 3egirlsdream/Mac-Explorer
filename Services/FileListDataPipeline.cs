using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MacExplorer.Models;
using MacExplorer.Performance;
using MacExplorer.ViewModels;

namespace MacExplorer.Services;

/// <summary>Capture on the UI thread. Never read live sort settings on a worker.</summary>
public sealed record FileListQuery(
    SortField SortField,
    bool SortAscending,
    GroupField GroupField,
    bool HideSystemFiles,
    bool HideDotFiles,
    bool HideDotFolders)
{
    public SortPriority SortPriority { get; init; } = SortPriority.Files;
    public FileListFilterState ColumnFilters { get; init; } = FileListFilterState.Empty;
    public DateTime FilterDate { get; init; } = DateTime.Today;
}

public sealed record FileListGroupSnapshot(string Name, IReadOnlyList<FileSystemEntry> Entries);

/// <summary>
/// Membership/order is read-only and detached from the enumerator. Entry presentation
/// properties remain UI-owned; the producer only reads immutable file metadata.
/// Version changes only when membership changes. A final marker may reuse a version.
/// </summary>
public sealed record FileListSnapshot(
    long Version,
    FileListQuery Query,
    IReadOnlyList<FileSystemEntry> RawEntries,
    IReadOnlyList<FileSystemEntry> Entries,
    IReadOnlyList<FileListGroupSnapshot> Groups,
    bool IsFinal);

public sealed class FileListDataPipeline
{
    private readonly TimeSpan _publishInterval;
    private readonly TimeProvider _timeProvider;
    private readonly bool _publishIntermediateSnapshots;

    public FileListDataPipeline(TimeSpan? publishInterval = null, TimeProvider? timeProvider = null,
        bool publishIntermediateSnapshots = true)
    {
        _publishInterval = publishInterval ?? TimeSpan.FromMilliseconds(100);
        if (_publishInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(publishInterval));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _publishIntermediateSnapshots = publishIntermediateSnapshots;
    }

    public IAsyncEnumerable<FileListSnapshot> LoadAsync(
        IFileService service, string path, FileListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(path);
        var isSingleLocalDir = Path.IsPathFullyQualified(path) && !VirtualPath.IsRemotePath(path);
        return LoadCoreAsync(service.EnumerateDirectoryBatchesAsync(path, 1024, cancellationToken), query, deduplicate: !isSingleLocalDir, cancellationToken);
    }

    /// <summary>
    /// One queued snapshot and one consumer commit provide backpressure. All enumeration,
    /// filtering, sorting, merging and grouping run on a worker, including synchronous
    /// continuations of an enumerator. Disposing the consumer cancels/observes the producer.
    /// </summary>
    public IAsyncEnumerable<FileListSnapshot> LoadAsync(
        IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> batches,
        FileListQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batches);
        ArgumentNullException.ThrowIfNull(query);
        return LoadCoreAsync(batches, query, deduplicate: true, cancellationToken);
    }

    private async IAsyncEnumerable<FileListSnapshot> LoadCoreAsync(
        IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> batches,
        FileListQuery query,
        bool deduplicate,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var channel = Channel.CreateBounded<FileListSnapshot>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false
        });
        var producer = Task.Run(async () =>
        {
            try
            {
                await ProduceAsync(batches, query, deduplicate, channel.Writer, lifetime.Token).ConfigureAwait(false);
                channel.Writer.TryComplete();
            }
            catch (Exception error)
            {
                // Completion forwards enumeration errors to the consumer without an
                // unobserved fire-and-forget task or a reader waiting forever.
                channel.Writer.TryComplete(error);
            }
        }, CancellationToken.None);
        try
        {
            await foreach (var snapshot in channel.Reader.ReadAllAsync(lifetime.Token).ConfigureAwait(false))
            {
                // Queued snapshots must not leak after navigation has been cancelled.
                lifetime.Token.ThrowIfCancellationRequested();
                yield return snapshot;
            }
        }
        finally
        {
            lifetime.Cancel();
            await producer.ConfigureAwait(false);
        }
    }

    private async Task ProduceAsync(
        IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> batches,
        FileListQuery query,
        bool deduplicate,
        ChannelWriter<FileListSnapshot> writer,
        CancellationToken ct)
    {
        var processor = SortFilterViewModel.CreateSnapshotProcessor(query);
        var comparer = _publishIntermediateSnapshots ? processor.BuildEntriesComparer() : null;
        var seen = deduplicate ? new HashSet<string>(StringComparer.Ordinal) : null;
        var raw = new List<FileSystemEntry>(128);
        var pending = new List<FileSystemEntry>(128);
        FileSystemEntry[] sorted = [];
        FileListSnapshot? previous = null;
        long version = 0;
        var lastPublish = _timeProvider.GetTimestamp();
        var publishedRawCount = -1;

        FileListSnapshot Flush(bool final)
        {
            ct.ThrowIfCancellationRequested();
            var right = Services.Impl.FastEntrySorter.SortStable(pending, query.SortField, query.SortAscending, query.SortPriority, ct);
            ct.ThrowIfCancellationRequested();
            sorted = sorted.Length == 0
                ? right
                : MergeSorted(sorted, right, comparer ?? processor.BuildEntriesComparer(), ct);
            pending.Clear();
            var entries = Array.AsReadOnly(sorted);
            IReadOnlyList<FileSystemEntry> rawView = final && raw.Count == sorted.Length
                ? entries
                : Array.AsReadOnly(raw.ToArray());
            var snapshot = new FileListSnapshot(++version, query,
                rawView, entries,
                processor.BuildSnapshotGroups(entries), final);
            ct.ThrowIfCancellationRequested();
            publishedRawCount = raw.Count;
            previous = snapshot;
            return snapshot;
        }

        await foreach (var batch in batches.WithCancellation(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            FileListPerformanceMetrics.BatchReceived();
            if (batch.Count > 0)
            {
                if (raw.Capacity < raw.Count + batch.Count)
                    raw.EnsureCapacity(raw.Count + batch.Count);
                if (pending.Capacity < pending.Count + batch.Count)
                    pending.EnsureCapacity(pending.Count + batch.Count);
            }
            for (var i = 0; i < batch.Count; i++)
            {
                if ((i & 511) == 0) ct.ThrowIfCancellationRequested();
                var entry = batch[i];
                if (seen != null && !seen.Add(entry.FullPath)) continue;
                raw.Add(entry);
                if (processor.PassesSnapshotFilter(entry)) pending.Add(entry);
            }
            if (!_publishIntermediateSnapshots || raw.Count == publishedRawCount || raw.Count == 0) continue;
            if (previous != null && _timeProvider.GetElapsedTime(lastPublish) < _publishInterval) continue;

            var snapshot = Flush(final: false);
            await writer.WriteAsync(snapshot, ct).ConfigureAwait(false);
            FileListPerformanceMetrics.SnapshotPublished(snapshot.Entries.Count);
            // Include sorting/commit backpressure in the interval: never catch up by
            // emitting a burst of snapshots after a slow consumer resumes.
            lastPublish = _timeProvider.GetTimestamp();
        }

        ct.ThrowIfCancellationRequested();
        var finalHasChanges = previous == null || publishedRawCount != raw.Count;
        var finalSnapshot = !finalHasChanges && previous != null
            ? previous with { IsFinal = true }
            : Flush(final: true);
        await writer.WriteAsync(finalSnapshot, ct).ConfigureAwait(false);
        if (finalHasChanges)
            FileListPerformanceMetrics.SnapshotPublished(finalSnapshot.Entries.Count);
    }

    /// <summary>Stable O(left + right) merge. Left wins ties (earlier arrival).</summary>
    public static FileSystemEntry[] MergeSorted(
        IReadOnlyList<FileSystemEntry> left,
        IReadOnlyList<FileSystemEntry> right,
        IComparer<FileSystemEntry> comparer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(comparer);
        cancellationToken.ThrowIfCancellationRequested();
        var result = new FileSystemEntry[checked(left.Count + right.Count)];
        int i = 0, j = 0, k = 0;
        while (i < left.Count || j < right.Count)
        {
            if ((k & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            result[k++] = j >= right.Count || i < left.Count && comparer.Compare(left[i], right[j]) <= 0
                ? left[i++] : right[j++];
        }
        return result;
    }

    /// <summary>Re-project a detached raw snapshot when the user changes sort/filter mid-load.</summary>
    public static FileListSnapshot Reproject(FileListSnapshot snapshot, FileListQuery query, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var processor = SortFilterViewModel.CreateSnapshotProcessor(query);
        var filtered = new List<FileSystemEntry>(snapshot.RawEntries.Count);
        for (var i = 0; i < snapshot.RawEntries.Count; i++)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            var entry = snapshot.RawEntries[i];
            if (processor.PassesSnapshotFilter(entry)) filtered.Add(entry);
        }
        var sorted = Services.Impl.FastEntrySorter.SortStable(filtered, query.SortField, query.SortAscending, query.SortPriority, ct);
        ct.ThrowIfCancellationRequested();
        var entries = Array.AsReadOnly(sorted);
        var result = snapshot with { Query = query, Entries = entries, Groups = processor.BuildSnapshotGroups(entries) };
        ct.ThrowIfCancellationRequested();
        return result;
    }
}
