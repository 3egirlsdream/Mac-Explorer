using MacExplorer.Indexing;
using MacExplorer.Models;
using Microsoft.Data.Sqlite;

namespace MacExplorer.Services.Impl;

public class PinnedFolderService : IPinnedFolderService, IDisposable
{
    private readonly DatabaseConnectionFactory _connectionFactory;
    private SqliteConnection? _connectionInstance;
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private bool _disposed;
    public event EventHandler? Changed;

    private SqliteConnection _connection
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _connectionInstance ??= _connectionFactory.GetConnection();
        }
    }

    public PinnedFolderService(DatabaseConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<IReadOnlyList<PinnedFolder>> GetAllAsync()
    {
        await _connectionLock.WaitAsync();
        try
        {
            var folders = new List<PinnedFolder>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT id, folder_path, display_name, sort_order, pinned_at, group_id FROM pinned_folders ORDER BY group_id, sort_order, pinned_at";

            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                folders.Add(new PinnedFolder
                {
                    Id = reader.GetInt32(0),
                    GroupId = reader.GetInt32(5),
                    FolderPath = reader.GetString(1),
                    DisplayName = reader.GetString(2),
                    SortOrder = reader.GetInt32(3),
                    PinnedAt = new DateTime(reader.GetInt64(4), DateTimeKind.Utc).ToLocalTime()
                });
            }
            return folders;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task PinAsync(string folderPath, string displayName, int groupId = 0)
    {
        await _connectionLock.WaitAsync();
        try
        {
            await RequireGroupAsync(groupId);
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
            INSERT OR IGNORE INTO pinned_folders (folder_path, display_name, sort_order, pinned_at, group_id)
            SELECT @path, @displayName, (SELECT COALESCE(MAX(sort_order), 0) + 1 FROM pinned_folders WHERE group_id = @group), @pinnedAt, @group
            WHERE @group = 0 OR EXISTS (SELECT 1 FROM pinned_folder_groups WHERE id = @group)
            """;
            cmd.Parameters.AddWithValue("@path", folderPath);
            cmd.Parameters.AddWithValue("@group", groupId);
            cmd.Parameters.AddWithValue("@displayName", displayName);
            cmd.Parameters.AddWithValue("@pinnedAt", DateTime.UtcNow.Ticks);
            await cmd.ExecuteNonQueryAsync();
        }
        finally
        {
            _connectionLock.Release();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task PinAtAsync(string folderPath, string displayName, int groupId, int? anchorId, bool afterAnchor)
    {
        await _connectionLock.WaitAsync();
        try
        {
            await RequireGroupAsync(groupId);
            using var transaction = _connection.BeginTransaction();

            int pinId;
            using (var existingCmd = _connection.CreateCommand())
            {
                existingCmd.Transaction = transaction;
                existingCmd.CommandText = "SELECT id FROM pinned_folders WHERE folder_path = @path AND group_id = @group";
                existingCmd.Parameters.AddWithValue("@path", folderPath);
                existingCmd.Parameters.AddWithValue("@group", groupId);
                var existing = await existingCmd.ExecuteScalarAsync();
                if (existing != null && existing != DBNull.Value)
                {
                    pinId = Convert.ToInt32(existing);
                }
                else
                {
                    using var insertCmd = _connection.CreateCommand();
                    insertCmd.Transaction = transaction;
                    insertCmd.CommandText = """
                        INSERT INTO pinned_folders (folder_path, display_name, sort_order, pinned_at, group_id)
                        VALUES (@path, @displayName, (SELECT COALESCE(MAX(sort_order), 0) + 1 FROM pinned_folders WHERE group_id = @group), @pinnedAt, @group);
                        SELECT last_insert_rowid();
                        """;
                    insertCmd.Parameters.AddWithValue("@path", folderPath);
                    insertCmd.Parameters.AddWithValue("@displayName", displayName);
                    insertCmd.Parameters.AddWithValue("@pinnedAt", DateTime.UtcNow.Ticks);
                    insertCmd.Parameters.AddWithValue("@group", groupId);
                    pinId = Convert.ToInt32(await insertCmd.ExecuteScalarAsync());
                }
            }

            if (anchorId != pinId)
            {
                using var read = _connection.CreateCommand();
                read.Transaction = transaction;
                read.CommandText = "SELECT id FROM pinned_folders WHERE group_id = @group ORDER BY sort_order, pinned_at, id";
                read.Parameters.AddWithValue("@group", groupId);
                var order = new List<int>();
                using (var reader = await read.ExecuteReaderAsync())
                    while (await reader.ReadAsync()) order.Add(reader.GetInt32(0));

                var previousIndex = order.IndexOf(pinId);
                if (previousIndex >= 0) order.RemoveAt(previousIndex);

                var index = order.Count;
                if (anchorId is int anchor)
                {
                    var anchorIndex = order.IndexOf(anchor);
                    if (anchorIndex >= 0)
                        index = afterAnchor ? anchorIndex + 1 : anchorIndex;
                }

                order.Insert(Math.Clamp(index, 0, order.Count), pinId);

                using var update = _connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = "UPDATE pinned_folders SET sort_order = @order WHERE id = @id AND sort_order <> @order";
                var idParam = update.Parameters.Add("@id", SqliteType.Integer);
                var orderParam = update.Parameters.Add("@order", SqliteType.Integer);
                for (var i = 0; i < order.Count; i++)
                {
                    idParam.Value = order[i];
                    orderParam.Value = i + 1;
                    await update.ExecuteNonQueryAsync();
                }
            }

            transaction.Commit();
        }
        finally
        {
            _connectionLock.Release();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task UnpinAsync(string folderPath, int groupId = 0)
    {
        await _connectionLock.WaitAsync();
        try
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM pinned_folders WHERE folder_path = @path AND group_id = @group";
            cmd.Parameters.AddWithValue("@path", folderPath);
            cmd.Parameters.AddWithValue("@group", groupId);
            await cmd.ExecuteNonQueryAsync();
        }
        finally
        {
            _connectionLock.Release();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<bool> IsPinnedAsync(string folderPath, int groupId = 0)
    {
        await _connectionLock.WaitAsync();
        try
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(1) FROM pinned_folders WHERE folder_path = @path AND group_id = @group";
            cmd.Parameters.AddWithValue("@path", folderPath);
            cmd.Parameters.AddWithValue("@group", groupId);
            var result = await cmd.ExecuteScalarAsync();
            return Convert.ToInt64(result) > 0;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task UpdateFolderPathAsync(string oldPath, string newPath, string newDisplayName)
    {
        await _connectionLock.WaitAsync();
        try
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = $"""
            UPDATE OR REPLACE pinned_folders
            SET folder_path = @newPath || substr(folder_path, length(@root) + 1),
                display_name = CASE WHEN folder_path = @root THEN @newDisplayName ELSE display_name END
            WHERE {SqlitePathScope.Match("folder_path")}
            """;
            cmd.Parameters.AddWithValue("@newPath", newPath);
            cmd.Parameters.AddWithValue("@newDisplayName", newDisplayName);
            SqlitePathScope.Bind(cmd, oldPath);
            await cmd.ExecuteNonQueryAsync();
        }
        finally
        {
            _connectionLock.Release();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task MoveAsync(int pinId, int sourceGroupId, int targetGroupId, int? anchorId, bool afterAnchor)
    {
        await _connectionLock.WaitAsync();
        try
        {
            using var transaction = _connection.BeginTransaction();
            using var check = _connection.CreateCommand();
            check.Transaction = transaction;
            check.CommandText = """
                SELECT 1 FROM pinned_folders AS source
                WHERE source.id = @pin AND source.group_id = @source
                  AND (@target = 0 OR EXISTS (SELECT 1 FROM pinned_folder_groups WHERE id = @target))
                  AND NOT EXISTS (SELECT 1 FROM pinned_folders AS other WHERE other.group_id = @target
                                  AND other.folder_path = source.folder_path AND other.id <> source.id)
                """;
            check.Parameters.AddWithValue("@pin", pinId);
            check.Parameters.AddWithValue("@source", sourceGroupId);
            check.Parameters.AddWithValue("@target", targetGroupId);
            if (anchorId == pinId || await check.ExecuteScalarAsync() == null) return;

            using var read = _connection.CreateCommand();
            read.Transaction = transaction;
            read.CommandText = "SELECT id FROM pinned_folders WHERE group_id = @group ORDER BY sort_order, pinned_at, id";
            read.Parameters.AddWithValue("@group", targetGroupId);
            var order = new List<int>();
            using (var reader = await read.ExecuteReaderAsync())
                while (await reader.ReadAsync()) order.Add(reader.GetInt32(0));

            var previousIndex = order.IndexOf(pinId);
            if (previousIndex >= 0) order.RemoveAt(previousIndex);
            var index = order.Count;
            if (anchorId is int anchor)
            {
                index = order.IndexOf(anchor);
                if (index < 0) return;
                if (afterAnchor) index++;
            }
            if (index == previousIndex) return;
            order.Insert(index, pinId);

            using var update = _connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE pinned_folders SET group_id = @group, sort_order = @order
                WHERE id = @id AND (group_id <> @group OR sort_order <> @order)
                """;
            update.Parameters.AddWithValue("@group", targetGroupId);
            var id = update.Parameters.Add("@id", SqliteType.Integer);
            var position = update.Parameters.Add("@order", SqliteType.Integer);
            for (var i = 0; i < order.Count; i++)
            {
                id.Value = order[i];
                position.Value = i + 1;
                await update.ExecuteNonQueryAsync();
            }
            transaction.Commit();
        }
        finally
        {
            _connectionLock.Release();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task ReorderAsync(IReadOnlyList<string> orderedFolderPaths, int groupId = 0)
    {
        await _connectionLock.WaitAsync();
        try
        {
            using var transaction = _connection.BeginTransaction();
            for (var index = 0; index < orderedFolderPaths.Count; index++)
            {
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "UPDATE pinned_folders SET sort_order = @order WHERE folder_path = @path AND group_id = @group";
                cmd.Parameters.AddWithValue("@order", index + 1);
                cmd.Parameters.AddWithValue("@path", orderedFolderPaths[index]);
                cmd.Parameters.AddWithValue("@group", groupId);
                await cmd.ExecuteNonQueryAsync();
            }
            transaction.Commit();
        }
        finally
        {
            _connectionLock.Release();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<IReadOnlyList<PinnedFolderGroup>> GetGroupsAsync()
    {
        await _connectionLock.WaitAsync();
        try { return await ReadGroupsAsync(); }
        finally { _connectionLock.Release(); }
    }

    private async Task<List<PinnedFolderGroup>> ReadGroupsAsync()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT id, name, sort_order FROM pinned_folder_groups ORDER BY sort_order, id";
        using var reader = await cmd.ExecuteReaderAsync();
        var groups = new List<PinnedFolderGroup>();
        while (await reader.ReadAsync())
            groups.Add(new PinnedFolderGroup { Id = reader.GetInt32(0), Name = reader.GetString(1), SortOrder = reader.GetInt32(2) });
        return groups;
    }

    public async Task MoveGroupAsync(int groupId, int? anchorGroupId, bool afterAnchor)
    {
        await _connectionLock.WaitAsync();
        try
        {
            using var transaction = _connection.BeginTransaction();
            if (anchorGroupId == groupId) return;

            using var read = _connection.CreateCommand();
            read.Transaction = transaction;
            read.CommandText = "SELECT id FROM pinned_folder_groups ORDER BY sort_order, id";
            var order = new List<int>();
            using (var reader = await read.ExecuteReaderAsync())
                while (await reader.ReadAsync()) order.Add(reader.GetInt32(0));

            var previousIndex = order.IndexOf(groupId);
            if (previousIndex < 0) return;
            order.RemoveAt(previousIndex);

            var index = order.Count;
            if (anchorGroupId is int anchor)
            {
                index = order.IndexOf(anchor);
                if (index < 0) return;
                if (afterAnchor) index++;
            }
            if (index == previousIndex) return;
            order.Insert(index, groupId);

            using var update = _connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE pinned_folder_groups SET sort_order = @order WHERE id = @id";
            var idParam = update.Parameters.Add("@id", SqliteType.Integer);
            var orderParam = update.Parameters.Add("@order", SqliteType.Integer);
            for (var i = 0; i < order.Count; i++)
            {
                idParam.Value = order[i];
                orderParam.Value = i + 1;
                await update.ExecuteNonQueryAsync();
            }
            transaction.Commit();
        }
        finally
        {
            _connectionLock.Release();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async Task RequireGroupAsync(int groupId)
    {
        if (groupId == 0) return;
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM pinned_folder_groups WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", groupId);
        if (Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 0)
            throw new InvalidOperationException(LocalizationText.Get("sidebar.groups.not_found"));
    }

    private async Task<string> ValidateGroupNameAsync(string name, int groupId = 0)
    {
        name = name.Trim();
        if (name.Length is 0 or > 80)
            throw new ArgumentException(LocalizationText.Get("sidebar.groups.invalid_name"));
        if ((await ReadGroupsAsync()).Any(group => group.Id != groupId
            && string.Equals(group.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(LocalizationText.Get("sidebar.groups.duplicate_name"));
        return name;
    }

    public async Task<int> CreateGroupAsync(string name)
    {
        int id;
        await _connectionLock.WaitAsync();
        try
        {
            name = await ValidateGroupNameAsync(name);
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO pinned_folder_groups(name, sort_order)
                VALUES (@name, (SELECT COALESCE(MAX(sort_order), 0) + 1 FROM pinned_folder_groups));
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("@name", name);
            id = Convert.ToInt32(await cmd.ExecuteScalarAsync());
        }
        finally { _connectionLock.Release(); }
        Changed?.Invoke(this, EventArgs.Empty);
        return id;
    }

    public async Task RenameGroupAsync(int groupId, string name)
    {
        await _connectionLock.WaitAsync();
        try
        {
            await RequireGroupAsync(groupId);
            name = await ValidateGroupNameAsync(name, groupId);
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE pinned_folder_groups SET name = @name WHERE id = @id";
            cmd.Parameters.AddWithValue("@name", name);
            cmd.Parameters.AddWithValue("@id", groupId);
            await cmd.ExecuteNonQueryAsync();
        }
        finally { _connectionLock.Release(); }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task DeleteGroupAsync(int groupId)
    {
        if (groupId <= 0) throw new ArgumentOutOfRangeException(nameof(groupId));
        await _connectionLock.WaitAsync();
        try
        {
            using var transaction = _connection.BeginTransaction();
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "DELETE FROM pinned_folders WHERE group_id = @id; DELETE FROM pinned_folder_groups WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", groupId);
            await cmd.ExecuteNonQueryAsync();
            transaction.Commit();
        }
        finally { _connectionLock.Release(); }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _connectionInstance?.Close();
            _connectionInstance?.Dispose();
            _connectionInstance = null;
            _connectionLock.Dispose();
            _disposed = true;
        }
    }
}
