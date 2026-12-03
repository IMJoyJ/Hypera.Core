using System.Data;
using System.Security.Cryptography;
using Hypera.Runtime.Database;
using Hypera.VirtualFs;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Hypera.Database.Sqlite;

/// <summary>
/// Instance-isolated, security-hardened SQLite implementation of <see cref="IDatabaseBackend"/>.
/// Supports EE <c>SQL_*</c> legacy and modern dialects, VFS database seeding, confined
/// <see cref="WritableSaveDirectory"/> persistence, and consistent online-backup writeback to
/// pluggable <see cref="IWritableUserStorage"/> (e.g., Web/CloudPortal IndexedDB sync).
/// </summary>
public sealed class SqliteDatabaseBackend : IDatabaseBackend
{
    private const string DefaultConnectionAlias = DatabaseSessionBridge.DefaultConnectionAlias;
    private const string InMemoryKey = ":memory:";

    private static readonly Lock s_nativeInitLock = new();
    private static volatile bool s_nativeInitialized;

    private readonly DatabaseBackendContext _context;
    private readonly SqliteDatabaseOptions _options;
    private readonly Dictionary<string, ManagedConnection> _connections;
    private readonly Dictionary<string, byte[]> _lastFlushedHashes = new(VfsPathNormalizer.Comparer);
    private readonly string _instanceId = Guid.NewGuid().ToString("N");

    private string? _ephemeralTempDir;
    private bool _disposed;

    public SqliteDatabaseBackend(DatabaseBackendContext context, SqliteDatabaseOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        EnsureNativeInitialized();

        _context = context;
        _options = options ?? SqliteDatabaseOptions.Default;

        StringComparer comparer = context.IgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        _connections = new Dictionary<string, ManagedConnection>(comparer);
    }

    /// <summary>Number of currently open SQLite connections owned by this backend instance.</summary>
    public int ConnectionCount => _connections.Count;

    /// <summary>Number of currently active SQLite readers across all open connections.</summary>
    public int ActiveReaderCount
    {
        get
        {
            int count = 0;
            foreach (ManagedConnection mc in _connections.Values)
            {
                count += mc.ActiveReaders.Count;
            }

            return count;
        }
    }

    /// <summary>Isolated per-instance ephemeral working directory, if materialized.</summary>
    internal string? EphemeralTempDirectory => _ephemeralTempDir;

    private static void EnsureNativeInitialized()
    {
        if (s_nativeInitialized)
        {
            return;
        }

        lock (s_nativeInitLock)
        {
            if (!s_nativeInitialized)
            {
                Batteries_V2.Init();
                s_nativeInitialized = true;
            }
        }
    }

    public long OpenDefaultConnection(string dbName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string trimmed = (dbName ?? string.Empty).Trim();
        if (trimmed.Length == 0 || string.Equals(trimmed, InMemoryKey, StringComparison.OrdinalIgnoreCase))
        {
            OpenOrReuseConnection(
                DefaultConnectionAlias,
                InMemoryKey,
                SqliteOpenMode.Memory,
                isInMemory: true,
                normalizedRelativePath: null,
                trackWriteback: false);
            return 1L;
        }

        string relativePath = EnsureDbExtension(trimmed);
        string normalizedRel = DatabasePathValidator.ValidateConfinedRelativePath(relativePath);

        if (_context.SaveDirectory is not null)
        {
            string fullPath = ResolvePhysicalPathInSaveDirectory(normalizedRel);
            OpenOrReuseConnection(
                DefaultConnectionAlias,
                fullPath,
                SqliteOpenMode.ReadWriteCreate,
                isInMemory: false,
                normalizedRelativePath: normalizedRel,
                trackWriteback: false);
            return 1L;
        }

        if (_context.WritableStorage is not null)
        {
            // WritableStorage (e.g. InMemoryWritableStorage -> IndexedDB) is configured without a physical
            // SaveDirectory: ALWAYS materialize into an isolated ephemeral directory and track writeback.
            string ephemeralPath = ResolveEphemeralPath(normalizedRel);
            OpenOrReuseConnection(
                DefaultConnectionAlias,
                ephemeralPath,
                SqliteOpenMode.ReadWriteCreate,
                isInMemory: false,
                normalizedRelativePath: normalizedRel,
                trackWriteback: true);
            return 1L;
        }

        if (_context.FileSystem.FileExists(normalizedRel))
        {
            string ephemeralPath = ResolveEphemeralPath(normalizedRel);
            OpenOrReuseConnection(
                DefaultConnectionAlias,
                ephemeralPath,
                SqliteOpenMode.ReadWriteCreate,
                isInMemory: false,
                normalizedRelativePath: normalizedRel,
                trackWriteback: false);
            return 1L;
        }

        OpenOrReuseConnection(
            DefaultConnectionAlias,
            InMemoryKey,
            SqliteOpenMode.Memory,
            isInMemory: true,
            normalizedRelativePath: null,
            trackWriteback: false);
        return 1L;
    }

    public long Connect(string dbName, string? connectionString)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string alias = dbName ?? string.Empty;
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            OpenOrReuseConnection(
                alias,
                InMemoryKey,
                SqliteOpenMode.Memory,
                isInMemory: true,
                normalizedRelativePath: null,
                trackWriteback: false);
            return 1L;
        }

        ParseConnectionString(connectionString, out string dataSource, out SqliteOpenMode openMode);
        if (dataSource.Length == 0 ||
            string.Equals(dataSource, InMemoryKey, StringComparison.OrdinalIgnoreCase) ||
            openMode == SqliteOpenMode.Memory)
        {
            OpenOrReuseConnection(
                alias,
                InMemoryKey,
                SqliteOpenMode.Memory,
                isInMemory: true,
                normalizedRelativePath: null,
                trackWriteback: false);
            return 1L;
        }

        string normalizedRel = DatabasePathValidator.ValidateConfinedRelativePath(dataSource);
        if (_context.SaveDirectory is not null)
        {
            string fullPath = ResolvePhysicalPathInSaveDirectory(normalizedRel);
            OpenOrReuseConnection(
                alias,
                fullPath,
                openMode,
                isInMemory: false,
                normalizedRelativePath: normalizedRel,
                trackWriteback: false);
            return 1L;
        }

        string ephemeralPath = ResolveEphemeralPath(normalizedRel);
        bool trackWriteback = _context.WritableStorage is not null && openMode != SqliteOpenMode.ReadOnly;
        OpenOrReuseConnection(
            alias,
            ephemeralPath,
            openMode,
            isInMemory: false,
            normalizedRelativePath: normalizedRel,
            trackWriteback: trackWriteback);
        return 1L;
    }

    public long CloseConnection(string? dbName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string alias = dbName ?? DefaultConnectionAlias;
        if (!_connections.Remove(alias, out ManagedConnection? managed))
        {
            return 0L;
        }

        try
        {
            managed.DisposeActiveReaders();
            FlushConnectionIfDirty(managed);
        }
        finally
        {
            managed.Connection.Dispose();
        }

        return 1L;
    }

    public long ExecuteNonQuery(string dbName, string commandText, ReadOnlySpan<object?> parameters)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedConnection managed = RequireManagedConnection(dbName);

        if (SqliteDatabaseSecurity.IsBareSafeVacuumStatement(commandText, parameters.Length))
        {
            SqliteDatabaseSecurity.ExecuteSafeBareVacuum(managed.Connection, managed.AuthorizerState);
            managed.MarkPotentiallyMutated();
            return 0L;
        }

        using SqliteCommand cmd = CreateCommand(managed.Connection, commandText, parameters);
        int affected = cmd.ExecuteNonQuery();
        managed.MarkPotentiallyMutated();
        return affected < 0 ? 0L : affected;
    }

    public long ExecuteScalarLong(string dbName, string commandText, ReadOnlySpan<object?> parameters)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedConnection managed = RequireManagedConnection(dbName);

        long beforeChanges = GetTotalChanges(managed.Connection);
        using SqliteCommand cmd = CreateCommand(managed.Connection, commandText, parameters);
        object? value = cmd.ExecuteScalar();
        RecordMutationIfApplicable(managed, commandText, beforeChanges);
        return SqliteValueConverter.ConvertToInt64(value);
    }

    public string ExecuteScalarString(string dbName, string commandText, ReadOnlySpan<object?> parameters)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedConnection managed = RequireManagedConnection(dbName);

        long beforeChanges = GetTotalChanges(managed.Connection);
        using SqliteCommand cmd = CreateCommand(managed.Connection, commandText, parameters);
        object? value = cmd.ExecuteScalar();
        RecordMutationIfApplicable(managed, commandText, beforeChanges);
        return SqliteValueConverter.ConvertToString(value);
    }

    public IDatabaseReader ExecuteReader(string dbName, string commandText, ReadOnlySpan<object?> parameters)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ManagedConnection managed = RequireManagedConnection(dbName);

        long beforeChanges = GetTotalChanges(managed.Connection);
        SqliteCommand cmd = CreateCommand(managed.Connection, commandText, parameters);
        try
        {
            SqliteDataReader reader = cmd.ExecuteReader();
            RecordMutationIfApplicable(managed, commandText, beforeChanges);

            var adapter = new SqliteDatabaseReader(
                cmd,
                reader,
                onStepMutationCheck: () =>
                {
                    if (GetTotalChanges(managed.Connection) != beforeChanges)
                    {
                        managed.MarkPotentiallyMutated();
                    }
                },
                onDisposed: r => managed.ActiveReaders.Remove(r));

            managed.ActiveReaders.Add(adapter);
            return adapter;
        }
        catch
        {
            cmd.Dispose();
            throw;
        }
    }

    public long ImportKeyValuePairs(string dbName, string targetName, IEnumerable<KeyValuePair<string, string>> pairs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(targetName) || targetName.IndexOf('\0') >= 0)
        {
            throw new ArgumentException("SQL table name cannot be empty or contain null characters.", nameof(targetName));
        }

        ArgumentNullException.ThrowIfNull(pairs);
        ManagedConnection managed = RequireManagedConnection(dbName);

        string quotedTable = "\"" + targetName.Trim().Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        long imported = 0;

        using SqliteTransaction tx = managed.Connection.BeginTransaction();
        using (SqliteCommand createCmd = managed.Connection.CreateCommand())
        {
            createCmd.Transaction = tx;
            createCmd.CommandText = $"CREATE TABLE IF NOT EXISTS {quotedTable} (k TEXT PRIMARY KEY, v TEXT)";
            createCmd.ExecuteNonQuery();
        }

        using (SqliteCommand insertCmd = managed.Connection.CreateCommand())
        {
            insertCmd.Transaction = tx;
            insertCmd.CommandText = $"INSERT OR REPLACE INTO {quotedTable} (k, v) VALUES (@k, @v)";
            SqliteParameter pKey = insertCmd.Parameters.Add("@k", SqliteType.Text);
            SqliteParameter pVal = insertCmd.Parameters.Add("@v", SqliteType.Text);
            insertCmd.Prepare();

            foreach (KeyValuePair<string, string> pair in pairs)
            {
                pKey.Value = pair.Key ?? string.Empty;
                pVal.Value = pair.Value ?? string.Empty;
                insertCmd.ExecuteNonQuery();
                imported++;
            }
        }

        tx.Commit();
        managed.MarkPotentiallyMutated();
        return imported;
    }

    /// <summary>
    /// Mid-session safe flush: takes a consistent SQLite online backup snapshot for every dirty
    /// ephemeral file-backed connection and writes changed bytes back to <see cref="IWritableUserStorage"/>.
    /// Open connections remain open and usable.
    /// </summary>
    public void FlushToWritableStorage()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        FlushAllConnectionsCore();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            foreach (ManagedConnection mc in _connections.Values)
            {
                mc.DisposeActiveReaders();
            }

            FlushAllConnectionsCore();
        }
        finally
        {
            foreach (ManagedConnection mc in _connections.Values)
            {
                mc.Connection.Dispose();
            }

            _connections.Clear();
            CleanupEphemeralDirectory();
        }
    }

    private void FlushAllConnectionsCore()
    {
        if (_context.WritableStorage is null || _context.SaveDirectory is not null)
        {
            return;
        }

        foreach (ManagedConnection mc in _connections.Values)
        {
            FlushConnectionIfDirty(mc);
        }
    }

    private void FlushConnectionIfDirty(ManagedConnection managed)
    {
        if (!managed.TrackWriteback ||
            !managed.HasPendingMutation ||
            managed.NormalizedRelativePath is null ||
            _context.WritableStorage is null ||
            _context.SaveDirectory is not null ||
            managed.Connection.State != ConnectionState.Open)
        {
            return;
        }

        byte[] snapshotBytes = CreateConsistentSnapshotBytes(managed.Connection);
        if (snapshotBytes.Length == 0)
        {
            managed.ClearPendingMutation();
            return;
        }

        byte[] contentHash = SHA256.HashData(snapshotBytes);
        string relPath = managed.NormalizedRelativePath;
        if (_lastFlushedHashes.TryGetValue(relPath, out byte[]? previousHash) &&
            CryptographicOperations.FixedTimeEquals(previousHash, contentHash))
        {
            managed.ClearPendingMutation();
            return;
        }

        _context.WritableStorage.WriteAllBytes(relPath, snapshotBytes);
        _lastFlushedHashes[relPath] = contentHash;
        managed.ClearPendingMutation();
    }

    private byte[] CreateConsistentSnapshotBytes(SqliteConnection sourceConnection)
    {
        sqlite3? handle = sourceConnection.Handle;
        if (handle is not null)
        {
            // Opportunistically checkpoint WAL into main DB file; even if another reader is open,
            // BackupDatabase still reads the full consistent committed view from SQLite's pager.
            raw.sqlite3_wal_checkpoint_v2(
                handle,
                "main",
                raw.SQLITE_CHECKPOINT_TRUNCATE,
                out _,
                out _);
        }

        string snapshotDir = Path.Combine(EnsureEphemeralTempDirectory(), ".snapshots");
        Directory.CreateDirectory(snapshotDir);
        string snapshotPath = Path.Combine(snapshotDir, Guid.NewGuid().ToString("N") + ".snap");

        try
        {
            var destCsb = new SqliteConnectionStringBuilder
            {
                DataSource = snapshotPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
                Cache = SqliteCacheMode.Private,
            };

            using (var destConn = new SqliteConnection(destCsb.ToString()))
            {
                destConn.Open();
                sourceConnection.BackupDatabase(destConn, "main", "main");
            }

            return File.Exists(snapshotPath) ? File.ReadAllBytes(snapshotPath) : [];
        }
        finally
        {
            TryDeleteFile(snapshotPath);
            TryDeleteFile(snapshotPath + "-wal");
            TryDeleteFile(snapshotPath + "-shm");
            TryDeleteFile(snapshotPath + "-journal");
        }
    }

    private void OpenOrReuseConnection(
        string alias,
        string resolvedDataSource,
        SqliteOpenMode mode,
        bool isInMemory,
        string? normalizedRelativePath,
        bool trackWriteback)
    {
        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (_connections.TryGetValue(alias, out ManagedConnection? existing))
        {
            bool sameTarget = existing.Mode == mode &&
                ((existing.IsInMemory && isInMemory) ||
                 (!existing.IsInMemory && !isInMemory &&
                  string.Equals(existing.TargetKey, resolvedDataSource, pathComparison)));
            if (sameTarget && existing.Connection.State == ConnectionState.Open)
            {
                return;
            }

            try
            {
                existing.DisposeActiveReaders();
                FlushConnectionIfDirty(existing);
            }
            finally
            {
                existing.Connection.Dispose();
                _connections.Remove(alias);
            }
        }

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = resolvedDataSource,
            Mode = mode,
            Pooling = false,
            Cache = SqliteCacheMode.Private,
        };

        var conn = new SqliteConnection(csb.ToString());
        try
        {
            conn.Open();
            SqliteDatabaseSecurity.ConnectionAuthorizerState authorizerState = SqliteDatabaseSecurity.HardenConnection(conn, _options);

            if (_options.BusyTimeoutMs > 0)
            {
                using SqliteCommand pragma = conn.CreateCommand();
                pragma.CommandText = $"PRAGMA busy_timeout = {_options.BusyTimeoutMs};";
                pragma.ExecuteNonQuery();
            }

            _connections[alias] = new ManagedConnection(
                alias,
                conn,
                resolvedDataSource,
                mode,
                isInMemory,
                normalizedRelativePath,
                trackWriteback,
                authorizerState);
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private ManagedConnection RequireManagedConnection(string dbName)
    {
        string alias = dbName ?? DefaultConnectionAlias;
        if (_connections.TryGetValue(alias, out ManagedConnection? managed))
        {
            return managed;
        }

        string label = alias.Length == 0 ? "<default>" : alias;
        throw new InvalidOperationException($"SQLite connection '{label}' is not open.");
    }

    private string ResolvePhysicalPathInSaveDirectory(string normalizedRelPath)
    {
        WritableSaveDirectory saveDir = _context.SaveDirectory!;
        string confined = saveDir.ResolveConfinedPath(normalizedRelPath);
        string? dir = Path.GetDirectoryName(confined);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (!File.Exists(confined))
        {
            SeedFromVfsIfPresent(normalizedRelPath, confined, recordSeedHash: false);
        }

        return confined;
    }

    private string ResolveEphemeralPath(string normalizedRelPath)
    {
        string fullRoot = EnsureEphemeralTempDirectory();
        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        string combined = Path.GetFullPath(
            Path.Combine(fullRoot, normalizedRelPath.Replace('/', Path.DirectorySeparatorChar)));

        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!combined.StartsWith(rootWithSep, pathComparison))
        {
            throw new UnauthorizedAccessException($"SQLite path '{normalizedRelPath}' escapes the instance storage root.");
        }

        string? parent = Path.GetDirectoryName(combined);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        if (!File.Exists(combined))
        {
            if (_context.WritableStorage is { } ws && ws.FileExists(normalizedRelPath))
            {
                byte[] seedBytes = ws.ReadAllBytes(normalizedRelPath);
                File.WriteAllBytes(combined, seedBytes);
                _lastFlushedHashes[normalizedRelPath] = SHA256.HashData(seedBytes);
            }
            else
            {
                SeedFromVfsIfPresent(normalizedRelPath, combined, recordSeedHash: _context.WritableStorage is not null);
            }
        }

        return combined;
    }

    private string EnsureEphemeralTempDirectory()
    {
        if (_ephemeralTempDir is null)
        {
            string baseRoot = string.IsNullOrWhiteSpace(_options.EphemeralTempRootDirectory)
                ? Path.Combine(Path.GetTempPath(), "hypera-sqlite")
                : Path.GetFullPath(_options.EphemeralTempRootDirectory);
            _ephemeralTempDir = Path.GetFullPath(Path.Combine(baseRoot, _instanceId));
            Directory.CreateDirectory(_ephemeralTempDir);
        }

        return _ephemeralTempDir;
    }

    private void SeedFromVfsIfPresent(string normalizedRelPath, string targetFilePath, bool recordSeedHash)
    {
        if (!_context.FileSystem.FileExists(normalizedRelPath))
        {
            return;
        }

        if (recordSeedHash)
        {
            byte[] seedBytes = _context.FileSystem.ReadAllBytes(normalizedRelPath);
            File.WriteAllBytes(targetFilePath, seedBytes);
            _lastFlushedHashes[normalizedRelPath] = SHA256.HashData(seedBytes);
            return;
        }

        using Stream src = _context.FileSystem.OpenRead(normalizedRelPath);
        using var dst = new FileStream(targetFilePath, FileMode.Create, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
    }

    private void CleanupEphemeralDirectory()
    {
        if (_ephemeralTempDir is null)
        {
            return;
        }

        try
        {
            if (Directory.Exists(_ephemeralTempDir))
            {
                Directory.Delete(_ephemeralTempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of instance-private temp files.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static long GetTotalChanges(SqliteConnection conn) =>
        conn.Handle is { } handle ? raw.sqlite3_total_changes(handle) : 0L;

    private static void RecordMutationIfApplicable(ManagedConnection managed, string? commandText, long beforeChanges)
    {
        if (!managed.TrackWriteback)
        {
            return;
        }

        if (GetTotalChanges(managed.Connection) != beforeChanges || !IsDefinitelyReadOnlySingleSelect(commandText))
        {
            managed.MarkPotentiallyMutated();
        }
    }

    private static bool IsDefinitelyReadOnlySingleSelect(string? commandText)
    {
        if (string.IsNullOrWhiteSpace(commandText))
        {
            return true;
        }

        ReadOnlySpan<char> span = commandText.AsSpan().Trim();
        // Conservative check: any multi-statement command (semicolon before end) is treated as a write candidate.
        int semi = span.IndexOf(';');
        if (semi >= 0 && !span[(semi + 1)..].Trim().IsEmpty)
        {
            return false;
        }

        return span.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) ||
               span.StartsWith("EXPLAIN", StringComparison.OrdinalIgnoreCase);
    }

    private static string EnsureDbExtension(string rawName)
    {
        if (rawName.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
            rawName.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase) ||
            rawName.EndsWith(".sqlite3", StringComparison.OrdinalIgnoreCase))
        {
            return rawName;
        }

        return rawName + ".db";
    }

    private static void ParseConnectionString(string connectionString, out string dataSource, out SqliteOpenMode mode)
    {
        dataSource = string.Empty;
        mode = SqliteOpenMode.ReadWriteCreate;

        string trimmed = connectionString.Trim();
        if (!trimmed.Contains('=', StringComparison.Ordinal))
        {
            dataSource = Unquote(trimmed);
            return;
        }

        string[] parts = trimmed.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            int eq = part.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            string key = part[..eq].Trim();
            string val = Unquote(part[(eq + 1)..].Trim());

            if (key.Equals("Data Source", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("DataSource", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Filename", StringComparison.OrdinalIgnoreCase))
            {
                dataSource = val;
            }
            else if (key.Equals("Mode", StringComparison.OrdinalIgnoreCase))
            {
                if (Enum.TryParse<SqliteOpenMode>(val, ignoreCase: true, out SqliteOpenMode parsedMode))
                {
                    mode = parsedMode;
                }
            }
            else if (key.Equals("Read Only", StringComparison.OrdinalIgnoreCase) &&
                     (val.Equals("True", StringComparison.OrdinalIgnoreCase) || val == "1"))
            {
                mode = SqliteOpenMode.ReadOnly;
            }
        }
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1];
        }

        return value;
    }

    private static SqliteCommand CreateCommand(SqliteConnection conn, string sql, ReadOnlySpan<object?> parameters)
    {
        SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = sql ?? string.Empty;
        for (int i = 0; i < parameters.Length; i++)
        {
            cmd.Parameters.AddWithValue($"@{i}", parameters[i] ?? DBNull.Value);
        }

        return cmd;
    }

    private sealed class ManagedConnection
    {
        public ManagedConnection(
            string alias,
            SqliteConnection connection,
            string targetKey,
            SqliteOpenMode mode,
            bool isInMemory,
            string? normalizedRelativePath,
            bool trackWriteback,
            SqliteDatabaseSecurity.ConnectionAuthorizerState authorizerState)
        {
            Alias = alias;
            Connection = connection;
            TargetKey = targetKey;
            Mode = mode;
            IsInMemory = isInMemory;
            NormalizedRelativePath = normalizedRelativePath;
            TrackWriteback = trackWriteback;
            AuthorizerState = authorizerState;
        }

        public string Alias { get; }
        public SqliteConnection Connection { get; }
        public string TargetKey { get; }
        public SqliteOpenMode Mode { get; }
        public bool IsInMemory { get; }
        public string? NormalizedRelativePath { get; }
        public bool TrackWriteback { get; }
        public SqliteDatabaseSecurity.ConnectionAuthorizerState AuthorizerState { get; }
        public bool HasPendingMutation { get; private set; }
        public List<SqliteDatabaseReader> ActiveReaders { get; } = [];

        public void MarkPotentiallyMutated()
        {
            if (TrackWriteback)
            {
                HasPendingMutation = true;
            }
        }

        public void ClearPendingMutation() => HasPendingMutation = false;

        public void DisposeActiveReaders()
        {
            if (ActiveReaders.Count == 0)
            {
                return;
            }

            SqliteDatabaseReader[] snapshot = [.. ActiveReaders];
            foreach (SqliteDatabaseReader reader in snapshot)
            {
                reader.Dispose();
            }

            ActiveReaders.Clear();
            GC.KeepAlive(AuthorizerState);
        }
    }
}
