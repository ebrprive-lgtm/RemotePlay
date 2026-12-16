using System.IO;
using Microsoft.Data.Sqlite;

namespace RemotePlay;

internal enum BrowseCatalogEntryKind
{
    Folder,
    File,
}

internal sealed record BrowseCatalogEntry(
    BrowseCatalogEntryKind Kind,
    string Name,
    string Path,
    bool IsLink = false,
    string? LinkSourcePath = null,
    string VirtualPath = "",
    long SizeBytes = 0);

internal sealed record BrowseCatalogSnapshot(
    BrowseCatalogEntry[] Folders,
    BrowseCatalogEntry[] Files,
    int TotalFiles);

internal sealed class BrowseCatalog
{
    private readonly string _connectionString;

    internal BrowseCatalog(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var fullPath = System.IO.Path.GetFullPath(databasePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(fullPath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
        }.ToString();
        Initialize();
    }

    internal bool HasCatalog
    {
        get
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM indexed_directories LIMIT 1);";
            return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0;
        }
    }

    internal bool TryReadDirectory(string path, int offset, int limit, out BrowseCatalogSnapshot? snapshot)
    {
        snapshot = null;
        var pathKey = GetPathKey(path);
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);

        using (var existsCommand = connection.CreateCommand())
        {
            existsCommand.Transaction = transaction;
            existsCommand.CommandText = "SELECT 1 FROM indexed_directories WHERE path_key = $path_key;";
            existsCommand.Parameters.AddWithValue("$path_key", pathKey);
            if (existsCommand.ExecuteScalar() is null)
                return false;
        }

        var folders = ReadEntries(connection, transaction, pathKey, BrowseCatalogEntryKind.Folder, 0, int.MaxValue);
        int totalFiles;
        using (var countCommand = connection.CreateCommand())
        {
            countCommand.Transaction = transaction;
            countCommand.CommandText = "SELECT COUNT(*) FROM browse_entries WHERE parent_path_key = $path_key AND entry_kind = $entry_kind;";
            countCommand.Parameters.AddWithValue("$path_key", pathKey);
            countCommand.Parameters.AddWithValue("$entry_kind", (int)BrowseCatalogEntryKind.File);
            totalFiles = Convert.ToInt32(countCommand.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }

        var files = ReadEntries(connection, transaction, pathKey, BrowseCatalogEntryKind.File, offset, limit);
        transaction.Commit();
        snapshot = new BrowseCatalogSnapshot(folders, files, totalFiles);
        return true;
    }

    internal Rebuild BeginRebuild()
    {
        var connection = OpenConnection();
        var transaction = connection.BeginTransaction();
        try
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM browse_entries; DELETE FROM indexed_directories;";
            command.ExecuteNonQuery();
            return new Rebuild(connection, transaction);
        }
        catch
        {
            transaction.Dispose();
            connection.Dispose();
            throw;
        }
    }

    private void Initialize()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            CREATE TABLE IF NOT EXISTS indexed_directories (
                path_key TEXT PRIMARY KEY NOT NULL,
                path TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS browse_entries (
                parent_path_key TEXT NOT NULL,
                entry_kind INTEGER NOT NULL,
                entry_order INTEGER NOT NULL,
                name TEXT NOT NULL,
                path TEXT NOT NULL,
                is_link INTEGER NOT NULL,
                link_source_path TEXT,
                virtual_path TEXT NOT NULL,
                size_bytes INTEGER NOT NULL,
                PRIMARY KEY (parent_path_key, entry_kind, entry_order)
            );
            """;
        command.ExecuteNonQuery();
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout = 5000;";
        command.ExecuteNonQuery();
        using var syncCommand = connection.CreateCommand();
        syncCommand.CommandText = "PRAGMA synchronous = NORMAL;";
        syncCommand.ExecuteNonQuery();
        return connection;
    }

    private static BrowseCatalogEntry[] ReadEntries(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string pathKey,
        BrowseCatalogEntryKind kind,
        int offset,
        int limit)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT name, path, is_link, link_source_path, virtual_path, size_bytes
            FROM browse_entries
            WHERE parent_path_key = $path_key AND entry_kind = $entry_kind
            ORDER BY entry_order
            LIMIT $limit OFFSET $offset;
            """;
        command.Parameters.AddWithValue("$path_key", pathKey);
        command.Parameters.AddWithValue("$entry_kind", (int)kind);
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);

        var entries = new List<BrowseCatalogEntry>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            entries.Add(new BrowseCatalogEntry(
                kind,
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt64(2) != 0,
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.GetInt64(5)));
        }

        return entries.ToArray();
    }

    private static string GetPathKey(string path) =>
        System.IO.Path.GetFullPath(path).ToUpperInvariant();

    internal sealed class Rebuild : IDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly SqliteTransaction _transaction;
        private bool _completed;

        internal Rebuild(SqliteConnection connection, SqliteTransaction transaction)
        {
            _connection = connection;
            _transaction = transaction;
        }

        internal void ReplaceDirectory(string path, IReadOnlyList<BrowseCatalogEntry> entries)
        {
            var pathKey = GetPathKey(path);

            using (var directoryCommand = _connection.CreateCommand())
            {
                directoryCommand.Transaction = _transaction;
                directoryCommand.CommandText = "INSERT INTO indexed_directories(path_key, path) VALUES($path_key, $path);";
                directoryCommand.Parameters.AddWithValue("$path_key", pathKey);
                directoryCommand.Parameters.AddWithValue("$path", System.IO.Path.GetFullPath(path));
                directoryCommand.ExecuteNonQuery();
            }

            using (var entriesCommand = _connection.CreateCommand())
            {
                entriesCommand.Transaction = _transaction;
                entriesCommand.CommandText = """
                    INSERT INTO browse_entries(
                        parent_path_key, entry_kind, entry_order, name, path, is_link, link_source_path, virtual_path, size_bytes)
                    VALUES($parent_path_key, $entry_kind, $entry_order, $name, $path, $is_link, $link_source_path, $virtual_path, $size_bytes);
                    """;
                var parentParameter = entriesCommand.Parameters.Add("$parent_path_key", SqliteType.Text);
                var kindParameter = entriesCommand.Parameters.Add("$entry_kind", SqliteType.Integer);
                var orderParameter = entriesCommand.Parameters.Add("$entry_order", SqliteType.Integer);
                var nameParameter = entriesCommand.Parameters.Add("$name", SqliteType.Text);
                var pathParameter = entriesCommand.Parameters.Add("$path", SqliteType.Text);
                var linkParameter = entriesCommand.Parameters.Add("$is_link", SqliteType.Integer);
                var sourceParameter = entriesCommand.Parameters.Add("$link_source_path", SqliteType.Text);
                var virtualPathParameter = entriesCommand.Parameters.Add("$virtual_path", SqliteType.Text);
                var sizeParameter = entriesCommand.Parameters.Add("$size_bytes", SqliteType.Integer);
                entriesCommand.Prepare();

                for (var index = 0; index < entries.Count; index++)
                {
                    var entry = entries[index];
                    parentParameter.Value = pathKey;
                    kindParameter.Value = (int)entry.Kind;
                    orderParameter.Value = index;
                    nameParameter.Value = entry.Name;
                    pathParameter.Value = entry.Path;
                    linkParameter.Value = entry.IsLink ? 1 : 0;
                    sourceParameter.Value = (object?)entry.LinkSourcePath ?? DBNull.Value;
                    virtualPathParameter.Value = entry.VirtualPath;
                    sizeParameter.Value = entry.SizeBytes;
                    entriesCommand.ExecuteNonQuery();
                }
            }
        }

        internal void Commit()
        {
            _transaction.Commit();
            _completed = true;
        }

        public void Dispose()
        {
            if (!_completed)
                _transaction.Rollback();
            _transaction.Dispose();
            _connection.Dispose();
        }
    }
}
