namespace MacExplorer.Services.Search;

public sealed partial class SearchIndexer
{
    private readonly List<SearchEntry> _scanBatch = new(16);
    internal Action<string>? EntryInspected { get; set; }

    private SearchEntry ReadEntry(FileSystemInfo entry, string parent, string parentKey)
    {
        Interlocked.Increment(ref _checkedEntries);
        var attributes = entry.Attributes;
        var directory = attributes.HasFlag(FileAttributes.Directory);
        var link = attributes.HasFlag(FileAttributes.ReparsePoint);
        var name = entry.Name;
        EntryInspected?.Invoke(name);
        return new(entry.FullName, name, parent, Path.GetExtension(name), SearchQuery.Fold(name),
            _pinyin.GetInitials(name), parentKey, directory || link ? 0 : ((FileInfo)entry).Length,
            directory, attributes.HasFlag(FileAttributes.Hidden), entry.CreationTimeUtc.Ticks,
            entry.LastWriteTimeUtc.Ticks, link);
    }

    private async Task UpdateEntriesAsync(RootState state, Generation generation, List<string> paths, CancellationToken ct)
    {
        var entries = new List<SearchEntry>(paths.Count);
        var missing = new List<string>();
        var parentKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        var reconcile = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string>? distinctPaths = null;
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            var parent = Path.GetDirectoryName(path);
            if (parent == null || IsExcludedUserLibrary(state, path) || !CanDescend(state, parent) || IsIndexArtifact(path)) continue;
            try
            {
                _access.EnsureAccess(path);
                var attributes = File.GetAttributes(path);
                var entryPath = path;
                // A case-only rename can still resolve under its old spelling on macOS.
                if (OperatingSystem.IsMacOS() && Platforms.MacOS.MacSandboxNative.DirectoryEntryName(path) is { } name
                    && !Path.GetFileName(path.AsSpan()).SequenceEqual(name))
                {
                    missing.Add(path);
                    entryPath = Path.Combine(parent, name);
                    distinctPaths ??= new HashSet<string>(paths, StringComparer.Ordinal);
                    if (!distinctPaths.Add(entryPath) || IsIndexArtifact(entryPath)
                        || entryPath.EndsWith(".fkfinder-tmp", StringComparison.OrdinalIgnoreCase)) continue;
                }
                FileSystemInfo info = attributes.HasFlag(FileAttributes.Directory) ? new DirectoryInfo(entryPath) : new FileInfo(entryPath);
                if (!parentKeys.TryGetValue(parent, out var key)) parentKeys[parent] = key = SearchQuery.Fold(parent);
                var entry = ReadEntry(info, parent, key); entries.Add(entry);
                if (entry.IsDirectory && !entry.IsSymbolicLink && CanDescend(state, entryPath)) reconcile.Add(entryPath);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException) { missing.Add(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { SetError(state, parent, path, ex); continue; }
            lock (_gate) if (state.DirectoryErrors.GetValueOrDefault(parent)?.Entry == path) reconcile.Add(parent);
        }
        if (entries.Count > 0 || missing.Count > 0)
        {
            try
            {
                foreach (var entry in entries) _access.EnsureAccess(entry.Path);
                foreach (var path in missing) _access.EnsureAccess(path);
                var writeResult = await _catalog.ApplyEntryChangesAsync(entries, missing, ct).ConfigureAwait(false);
                RecordWrites(writeResult);
                var lastPath = entries.Count > 0 ? entries[^1].Path : missing[^1];
                PublishProgress(state, 0, lastPath, writeResult.Inserted + writeResult.Updated + writeResult.Deleted);
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
            {
                foreach (var parent in entries.Select(entry => entry.ParentPath).Concat(missing.Select(path => Path.GetDirectoryName(path)!))
                    .Distinct(StringComparer.Ordinal)) SetError(state, parent, null, ex);
            }
        }
        foreach (var parent in reconcile) generation.Work.Enqueue(new(parent, SearchWorkKind.Directory));
    }

    private async Task<List<string>> ScanDirectoryAsync(RootState state, Generation generation,
        string current, bool recursive, CancellationToken ct)
    {
        var children = new List<string>();
        var batch = _scanBatch;
        batch.Clear();
        var complete = true;
        var checkedInDir = 0;
        var progressPending = 0;
        string? lastItemPath = current;
        PublishProgress(state, 0, current);
        lock (_gate)
        {
            _directoryScans++;
            if (state.DirectoryErrors.TryGetValue(current, out var failure) && IsRetryablePermissionFailure(state, failure))
                recursive = true;
        }
        try
        {
            _access.EnsureAccess(current);
            var attributes = File.GetAttributes(current);
            if (!attributes.HasFlag(FileAttributes.Directory)) throw new DirectoryNotFoundException(current);
            if (current != state.Root && attributes.HasFlag(FileAttributes.ReparsePoint)) return children;
            await using var scan = await _catalog.BeginDirectoryScanAsync(current, ct).ConfigureAwait(false);
            string? parentKey = null;
            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = false,
                AttributesToSkip = 0,
                BufferSize = 128 * 1024
            };
            var enumerable = new System.IO.Enumeration.FileSystemEnumerable<(string FullName, string Name, FileAttributes Attrs, long Length, long CreatedTicks, long ModifiedTicks)>(
                current,
                (ref System.IO.Enumeration.FileSystemEntry e) =>
                    (e.ToFullPath(), e.FileName.ToString(), e.Attributes, e.IsDirectory ? 0L : e.Length, e.CreationTimeUtc.UtcDateTime.Ticks, e.LastWriteTimeUtc.UtcDateTime.Ticks),
                enumOptions);

            foreach (var item in enumerable)
            {
                ct.ThrowIfCancellationRequested();
                var fullName = item.FullName;
                var name = item.Name;
                if (IsIndexArtifact(fullName) || name.EndsWith(".fkfinder-tmp", StringComparison.OrdinalIgnoreCase)) continue;
                if (!_access.CanAccess(fullName))
                {
                    complete = false;
                    SetError(state, current, fullName, new UnauthorizedAccessException());
                    continue;
                }
                try
                {
                    checkedInDir++;
                    var entryAttributes = item.Attrs;
                    var directory = (entryAttributes & FileAttributes.Directory) != 0;
                    var link = (entryAttributes & FileAttributes.ReparsePoint) != 0;
                    var hidden = (entryAttributes & FileAttributes.Hidden) != 0;
                    var size = directory || link ? 0 : item.Length;
                    var createdTicks = item.CreatedTicks;
                    var modifiedTicks = item.ModifiedTicks;
                    if (EntryInspected is { } inspect)
                    {
                        if (checkedInDir > 0) { Interlocked.Add(ref _checkedEntries, checkedInDir); checkedInDir = 0; }
                        inspect(name);
                    }
                    if (!scan.TryMarkUnchanged(fullName, size, createdTicks, modifiedTicks, directory, hidden, link))
                    {
                        parentKey ??= SearchQuery.Fold(current);
                        batch.Add(new SearchEntry(fullName, name, current, Path.GetExtension(name), SearchQuery.Fold(name),
                            _pinyin.GetInitials(name), parentKey, size, directory, hidden, createdTicks, modifiedTicks, link));
                    }
                    progressPending++;
                    lastItemPath = fullName;
                    if (recursive && directory && !link && CanDescend(state, fullName)) children.Add(fullName);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { complete = false; SetError(state, current, fullName, ex); }
                if (batch.Count >= 4096)
                {
                    var writeResult = await scan.RecordAsync(batch, ct).ConfigureAwait(false);
                    RecordWrites(writeResult);
                    PublishProgress(state, progressPending, lastItemPath, writeResult.Inserted + writeResult.Updated + writeResult.Deleted);
                    progressPending = 0;
                    batch.Clear();
                }
                else if (progressPending >= 256)
                {
                    PublishProgress(state, progressPending, lastItemPath);
                    progressPending = 0;
                }
            }
            if (batch.Count > 0)
            {
                _access.EnsureAccess(current);
                var writeResult = await scan.RecordAsync(batch, ct).ConfigureAwait(false);
                RecordWrites(writeResult);
                PublishProgress(state, progressPending, lastItemPath, writeResult.Inserted + writeResult.Updated + writeResult.Deleted);
                progressPending = 0;
            }
            else if (progressPending > 0)
            {
                PublishProgress(state, progressPending, lastItemPath);
            }
            _access.EnsureAccess(current);
            if (complete)
            {
                var completed = await scan.CompleteAsync(ct).ConfigureAwait(false);
                RecordWrites(completed);
                var delta = completed.Inserted + completed.Updated + completed.Deleted;
                if (delta > 0)
                    PublishProgress(state, 0, lastItemPath, delta);
                lock (_gate)
                    if (state.DirectoryErrors.Remove(current)) state.DirectoryErrorsRevision++;
            }
        }
        catch (Exception ex) when (current != state.Root && ex is DirectoryNotFoundException or FileNotFoundException)
        {
            lock (_gate)
                foreach (var path in state.DirectoryErrors.Keys.Where(path => IsWithinNoAlloc(path, current)).ToArray())
                    if (state.DirectoryErrors.Remove(path)) state.DirectoryErrorsRevision++;
            var parent = Path.GetDirectoryName(current);
            if (parent != null && CanDescend(state, parent)) generation.Work.Enqueue(new(parent, SearchWorkKind.Directory));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { SetError(state, current, null, ex); }
        finally
        {
            if (checkedInDir > 0) Interlocked.Add(ref _checkedEntries, checkedInDir);
            batch.Clear();
            if (batch.Capacity > 256) batch.Capacity = 16;
        }
        children.Sort(StringComparer.Ordinal);
        return children;
    }

    private void PublishProgress(RootState state, int count, string? currentPath = null, long changedDelta = 0)
    {
        lock (_gate)
        {
            if (state.Stopped) return;
            if (!string.IsNullOrEmpty(currentPath))
                state.CurrentPath = currentPath;
            if (changedDelta > 0)
                state.ChangedEntries += changedDelta;
            state.Status = state.Status with
            {
                IndexedEntries = state.Status.IndexedEntries + count,
                CurrentPath = state.CurrentPath,
                IsIncremental = state.IsIncremental,
                ChangedEntries = state.ChangedEntries
            };
            var now = _timeProvider.GetTimestamp();
            if (_timeProvider.GetElapsedTime(state.LastProgressTick, now) < TimeSpan.FromMilliseconds(100)) return;
            state.LastProgressTick = now; Pulse(state);
        }
    }
}
