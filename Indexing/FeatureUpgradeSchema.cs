using Microsoft.Data.Sqlite;

namespace MacExplorer.Indexing;

internal static class FeatureUpgradeSchema
{
    internal static void Ensure(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS directory_preferences(path TEXT PRIMARY KEY,preferences TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS document_index(path TEXT PRIMARY KEY,modified INTEGER NOT NULL,size INTEGER NOT NULL,status TEXT NOT NULL,error TEXT,retry_after INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS document_segments(path TEXT NOT NULL,ordinal INTEGER NOT NULL,text TEXT NOT NULL,location TEXT NOT NULL,PRIMARY KEY(path,ordinal));
            """;
        command.ExecuteNonQuery();
        EnsureAnalysisSize(connection, transaction);
        command.CommandText = "SELECT count(*) FROM pragma_table_info('document_index') WHERE name='retry_after'";
        if (Convert.ToInt64(command.ExecuteScalar()) == 0)
        {
            command.CommandText = "ALTER TABLE document_index ADD COLUMN retry_after INTEGER NOT NULL DEFAULT 0";
            command.ExecuteNonQuery();
        }
    }

    internal static void EnsureAnalysisSize(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT COUNT(*), SUM(name='file_size') FROM pragma_table_info('ai_analysis_status')";
        using (var reader = cmd.ExecuteReader())
            if (!reader.Read() || reader.GetInt32(0) == 0 || reader.GetInt32(1) != 0) return;
        cmd.CommandText = "ALTER TABLE ai_analysis_status ADD COLUMN file_size INTEGER";
        cmd.ExecuteNonQuery();
    }
}
