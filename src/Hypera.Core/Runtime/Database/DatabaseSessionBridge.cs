using Hypera.VirtualFs;

namespace Hypera.Runtime.Database;

/// <summary>
/// Core protocol bridge between Emuera <c>SQL_*</c> builtins and a pluggable <see cref="IDatabaseBackend"/>.
/// Owns Emuera-specific cursor ID allocation, legacy vs. modern <c>SQL_READER_READ</c> return polarity
/// (legacy: <c>0</c> = has row / <c>1</c> = EOF; modern: <c>1</c> = has row / <c>0</c> = EOF),
/// out-of-range/EOF column safety guards, and sandboxed anti-XXE XML map streaming so custom backends
/// never have to implement Emuera dialect quirks.
/// </summary>
public sealed class DatabaseSessionBridge : IDisposable
{
    /// <summary>Connection alias used by legacy single-connection EE builtins (<c>SQL_CONNECTION_OPEN</c>).</summary>
    public const string DefaultConnectionAlias = "";

    private readonly IDatabaseBackend _backend;
    private readonly IVirtualFileSystem _fileSystem;
    private readonly IWritableUserStorage? _writableStorage;
    private readonly StringComparer _aliasComparer;
    private readonly Dictionary<long, ManagedReader> _readers = new();

    private long _nextReaderId = 1;
    private bool _disposed;

    public DatabaseSessionBridge(
        IDatabaseBackend backend,
        IVirtualFileSystem fileSystem,
        IWritableUserStorage? writableStorage,
        bool ignoreCase)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(fileSystem);

        _backend = backend;
        _fileSystem = fileSystem;
        _writableStorage = writableStorage;
        _aliasComparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    }

    /// <summary>Underlying pluggable backend owned by this session bridge.</summary>
    public IDatabaseBackend Backend => _backend;

    /// <summary>Number of currently active cursor handles managed by this bridge.</summary>
    public int ActiveReaderCount => _readers.Count;

    /// <summary>Legacy dialect <c>SQL_CONNECTION_OPEN(dbName)</c>.</summary>
    public long OpenDefaultConnection(string dbName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _backend.OpenDefaultConnection(dbName);
    }

    /// <summary>Modern dialect <c>SQL_CONNECT(dbName [, connectionString])</c>.</summary>
    public long Connect(string dbName, string? connectionString)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _backend.Connect(dbName, connectionString);
    }

    /// <summary>
    /// Closes the specified connection (or default connection if <paramref name="dbName"/> is null/empty)
    /// after cleanly closing all cursor handles associated with that connection alias.
    /// </summary>
    public long CloseConnection(string? dbName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string alias = dbName ?? DefaultConnectionAlias;
        CloseReadersForConnection(alias);
        return _backend.CloseConnection(dbName);
    }

    /// <summary>Executes a non-query command on the legacy default connection.</summary>
    public long ExecuteNonQueryDefault(string commandText) =>
        ExecuteNonQuery(DefaultConnectionAlias, commandText, ReadOnlySpan<object?>.Empty);

    /// <summary>Executes a non-query command with optional positional parameters.</summary>
    public long ExecuteNonQuery(string dbName, string commandText, ReadOnlySpan<object?> parameters)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _backend.ExecuteNonQuery(dbName ?? DefaultConnectionAlias, commandText, parameters);
    }

    /// <summary>Executes an integer scalar command on the legacy default connection.</summary>
    public long ExecuteScalarLongDefault(string commandText) =>
        ExecuteScalarLong(DefaultConnectionAlias, commandText, ReadOnlySpan<object?>.Empty);

    /// <summary>Executes an integer scalar command with optional positional parameters.</summary>
    public long ExecuteScalarLong(string dbName, string commandText, ReadOnlySpan<object?> parameters)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _backend.ExecuteScalarLong(dbName ?? DefaultConnectionAlias, commandText, parameters);
    }

    /// <summary>Executes a string scalar command on the legacy default connection.</summary>
    public string ExecuteScalarStringDefault(string commandText) =>
        ExecuteScalarString(DefaultConnectionAlias, commandText, ReadOnlySpan<object?>.Empty);

    /// <summary>Executes a string scalar command with optional positional parameters.</summary>
    public string ExecuteScalarString(string dbName, string commandText, ReadOnlySpan<object?> parameters)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _backend.ExecuteScalarString(dbName ?? DefaultConnectionAlias, commandText, parameters) ?? string.Empty;
    }

    /// <summary>
    /// Legacy dialect <c>SQL_EXECUTE_READER(readerId, commandText)</c>: executes on the default connection,
    /// replacing any previous reader stored under <paramref name="readerId"/>, and marks the cursor with
    /// legacy <see cref="ReaderRead"/> polarity (<c>0</c> = has row, <c>1</c> = EOF).
    /// </summary>
    public long ExecuteReaderLegacy(long readerId, string commandText)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_readers.Remove(readerId, out ManagedReader? existing))
        {
            existing.Dispose();
        }

        IDatabaseReader reader = _backend.ExecuteReader(
            DefaultConnectionAlias,
            commandText,
            ReadOnlySpan<object?>.Empty)
            ?? throw new InvalidOperationException("Database backend returned a null reader from ExecuteReader().");

        _readers[readerId] = new ManagedReader(DefaultConnectionAlias, reader, legacyZeroMeansHasRow: true);
        return 0L;
    }

    /// <summary>
    /// Modern dialect <c>SQL_EXECUTE_READER(dbName, commandText)</c> / <c>SQL_P_EXECUTE_READER</c>:
    /// allocates and returns a positive cursor handle whose <see cref="ReaderRead"/> returns <c>1</c>
    /// for has-row and <c>0</c> for EOF.
    /// </summary>
    public long ExecuteReader(string dbName, string commandText, ReadOnlySpan<object?> parameters)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string alias = dbName ?? DefaultConnectionAlias;
        IDatabaseReader reader = _backend.ExecuteReader(alias, commandText, parameters)
            ?? throw new InvalidOperationException("Database backend returned a null reader from ExecuteReader().");

        while (_readers.ContainsKey(_nextReaderId))
        {
            _nextReaderId++;
        }

        long id = _nextReaderId++;
        _readers[id] = new ManagedReader(alias, reader, legacyZeroMeansHasRow: false);
        return id;
    }

    /// <summary>
    /// Advances the specified reader by one row, applying legacy (<c>0</c> = row / <c>1</c> = EOF)
    /// or modern (<c>1</c> = row / <c>0</c> = EOF) Emuera polarity.
    /// </summary>
    public long ReaderRead(long readerId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_readers.TryGetValue(readerId, out ManagedReader? mr))
        {
            return 0L;
        }

        if (mr.IsEof)
        {
            return mr.LegacyZeroMeansHasRow ? 1L : 0L;
        }

        bool hasRow = mr.Reader.Read();
        mr.HasCurrentRow = hasRow;
        if (!hasRow)
        {
            mr.IsEof = true;
        }

        return mr.LegacyZeroMeansHasRow
            ? (hasRow ? 0L : 1L)
            : (hasRow ? 1L : 0L);
    }

    /// <summary>Reads an integer column from the reader's current row (<c>0</c> if null, EOF, or out of range).</summary>
    public long ReaderGetLong(long readerId, long columnIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_readers.TryGetValue(readerId, out ManagedReader? mr) || !mr.HasCurrentRow)
        {
            return 0L;
        }

        if (columnIndex < 0 || columnIndex >= mr.Reader.FieldCount)
        {
            return 0L;
        }

        int ordinal = (int)columnIndex;
        return mr.Reader.IsNull(ordinal) ? 0L : mr.Reader.GetInt64(ordinal);
    }

    /// <summary>Reads a string column from the reader's current row (<c>""</c> if null, EOF, or out of range).</summary>
    public string ReaderGetString(long readerId, long columnIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_readers.TryGetValue(readerId, out ManagedReader? mr) || !mr.HasCurrentRow)
        {
            return string.Empty;
        }

        if (columnIndex < 0 || columnIndex >= mr.Reader.FieldCount)
        {
            return string.Empty;
        }

        int ordinal = (int)columnIndex;
        return mr.Reader.IsNull(ordinal) ? string.Empty : (mr.Reader.GetString(ordinal) ?? string.Empty);
    }

    /// <summary>Returns <c>1</c> if the column is NULL, out of range, or the reader has no active row; otherwise <c>0</c>.</summary>
    public long ReaderIsNull(long readerId, long columnIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_readers.TryGetValue(readerId, out ManagedReader? mr) || !mr.HasCurrentRow)
        {
            return 1L;
        }

        if (columnIndex < 0 || columnIndex >= mr.Reader.FieldCount)
        {
            return 1L;
        }

        return mr.Reader.IsNull((int)columnIndex) ? 1L : 0L;
    }

    /// <summary>Closes and disposes the specified reader handle.</summary>
    public long ReaderClose(long readerId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_readers.Remove(readerId, out ManagedReader? mr))
        {
            mr.Dispose();
            return 1L;
        }

        return 0L;
    }

    /// <summary>
    /// Streams an XML map file strictly via <see cref="DatabaseXmlMapHelper"/> (anti-XXE, sandboxed VFS/WritableStorage)
    /// and forwards the parsed key-value pairs to <see cref="IDatabaseBackend.ImportKeyValuePairs"/>.
    /// </summary>
    public long ImportMapXml(string dbName, string targetName, string xmlPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(targetName) || targetName.IndexOf('\0') >= 0)
        {
            throw new ArgumentException("Database target name cannot be empty or contain null characters.", nameof(targetName));
        }

        using Stream xmlStream = DatabaseXmlMapHelper.OpenXmlStream(_fileSystem, _writableStorage, xmlPath);
        IEnumerable<KeyValuePair<string, string>> pairs = DatabaseXmlMapHelper.ReadKeyValuePairs(xmlStream);
        return _backend.ImportKeyValuePairs(dbName ?? DefaultConnectionAlias, targetName.Trim(), pairs);
    }

    /// <summary>Flushes dirty database state to the host's writable storage mid-session.</summary>
    public void FlushToWritableStorage()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _backend.FlushToWritableStorage();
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
            foreach (ManagedReader mr in _readers.Values)
            {
                mr.Dispose();
            }

            _readers.Clear();
        }
        finally
        {
            _backend.Dispose();
        }
    }

    private void CloseReadersForConnection(string alias)
    {
        List<long>? toClose = null;
        foreach (KeyValuePair<long, ManagedReader> kv in _readers)
        {
            if (_aliasComparer.Equals(kv.Value.ConnectionAlias, alias))
            {
                (toClose ??= []).Add(kv.Key);
            }
        }

        if (toClose is not null)
        {
            foreach (long id in toClose)
            {
                if (_readers.Remove(id, out ManagedReader? mr))
                {
                    mr.Dispose();
                }
            }
        }
    }

    private sealed class ManagedReader : IDisposable
    {
        public ManagedReader(string connectionAlias, IDatabaseReader reader, bool legacyZeroMeansHasRow)
        {
            ConnectionAlias = connectionAlias;
            Reader = reader;
            LegacyZeroMeansHasRow = legacyZeroMeansHasRow;
        }

        public string ConnectionAlias { get; }
        public IDatabaseReader Reader { get; }
        public bool LegacyZeroMeansHasRow { get; }
        public bool HasCurrentRow { get; set; }
        public bool IsEof { get; set; }

        public void Dispose() => Reader.Dispose();
    }
}
