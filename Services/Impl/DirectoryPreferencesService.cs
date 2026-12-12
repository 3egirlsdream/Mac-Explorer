using MacExplorer.Serialization;
using System.Text.Json;

namespace MacExplorer.Services.Impl;

internal sealed class DirectoryPreferencesService(DatabaseConnectionFactory database) : IDirectoryPreferencesService
{
    private readonly object _sync = new();
    private Task _tail = Task.CompletedTask;
    private Task<T> Queue<T>(Func<T> work)
    {
        lock (_sync)
        {
            var next = _tail.ContinueWith(_ => work(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            _tail = next; return next;
        }
    }
    public Task<DirectoryPreferences?> ReadAsync(string path) => Queue(() =>
    {
        var normalized = DirectoryPreferencesPath.Normalize(path);
        using var connection = database.GetConnection();
        var json = ReadRaw(connection, normalized);
        if (json == null && !string.Equals(normalized, path, StringComparison.Ordinal))
            json = ReadRaw(connection, path);
        try { return json == null ? null : JsonSerializer.Deserialize(json, AppJsonContext.Default.DirectoryPreferences); }
        catch (JsonException) { return null; }
    });
    public Task SaveAsync(string path, DirectoryPreferences preferences) => Queue(() =>
    {
        var normalized = DirectoryPreferencesPath.Normalize(path);
        using var connection = database.GetConnection(); using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO directory_preferences(path,preferences) VALUES(@path,@json) ON CONFLICT(path) DO UPDATE SET preferences=excluded.preferences";
        command.Parameters.AddWithValue("@path", normalized); command.Parameters.AddWithValue("@json", JsonSerializer.Serialize(preferences, AppJsonContext.Default.DirectoryPreferences)); command.ExecuteNonQuery();
        if (!string.Equals(normalized, path, StringComparison.Ordinal))
            DeleteRaw(connection, path);
        return true;
    });
    public Task RemoveAsync(string path) => Queue(() =>
    {
        var normalized = DirectoryPreferencesPath.Normalize(path);
        using var connection = database.GetConnection();
        DeleteRaw(connection, normalized);
        if (!string.Equals(normalized, path, StringComparison.Ordinal))
            DeleteRaw(connection, path);
        return true;
    });
    public Task FlushAsync()
    {
        lock (_sync)
            return _tail;
    }
    private static string? ReadRaw(Microsoft.Data.Sqlite.SqliteConnection connection, string path)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT preferences FROM directory_preferences WHERE path=@path";
        command.Parameters.AddWithValue("@path", path);
        return command.ExecuteScalar() as string;
    }
    private static void DeleteRaw(Microsoft.Data.Sqlite.SqliteConnection connection, string path)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM directory_preferences WHERE path=@path";
        command.Parameters.AddWithValue("@path", path);
        command.ExecuteNonQuery();
    }
}
