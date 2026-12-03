namespace Hypera.Runtime.Database;

/// <summary>
/// Engine-agnostic, opaque command and cursor backend for Emuera <c>SQL_*</c> builtins.
/// Implementations may bridge to SQLite (<c>Hypera.Database.Sqlite</c>), another relational database,
/// or a custom non-SQL query DSL without introducing SQLite dependencies into <c>Hypera.Core</c>.
/// </summary>
public interface IDatabaseBackend : IDisposable
{
    /// <summary>
    /// Opens the legacy single default connection (<c>SQL_CONNECTION_OPEN(dbName)</c>).
    /// Subsequent single-argument commands pass <see cref="DatabaseSessionBridge.DefaultConnectionAlias"/> (<c>""</c>) as <c>dbName</c>.
    /// </summary>
    long OpenDefaultConnection(string dbName);

    /// <summary>
    /// Opens or reuses a named connection (<c>SQL_CONNECT(dbName [, connectionString])</c>).
    /// </summary>
    long Connect(string dbName, string? connectionString);

    /// <summary>
    /// Closes the specified named connection (or the default connection when <paramref name="dbName"/> is null or empty).
    /// Returns <c>1</c> if an open connection was closed, or <c>0</c> if no matching connection was open.
    /// </summary>
    long CloseConnection(string? dbName);

    /// <summary>
    /// Executes an opaque non-query command with optional positional parameters (<c>@0, @1, ...</c>)
    /// and returns the affected row count or backend status code.
    /// </summary>
    long ExecuteNonQuery(string dbName, string commandText, ReadOnlySpan<object?> parameters);

    /// <summary>
    /// Executes an opaque scalar command returning a 64-bit signed integer (<c>0</c> if NULL or empty).
    /// </summary>
    long ExecuteScalarLong(string dbName, string commandText, ReadOnlySpan<object?> parameters);

    /// <summary>
    /// Executes an opaque scalar command returning a string (<c>""</c> if NULL or empty).
    /// </summary>
    string ExecuteScalarString(string dbName, string commandText, ReadOnlySpan<object?> parameters);

    /// <summary>
    /// Executes an opaque command returning a forward-only <see cref="IDatabaseReader"/> cursor.
    /// </summary>
    IDatabaseReader ExecuteReader(string dbName, string commandText, ReadOnlySpan<object?> parameters);

    /// <summary>
    /// Imports key-value pairs parsed from an XML map (<c>SQL_IMPORT_MAP_XML</c>) into <paramref name="targetName"/>
    /// and returns the number of imported pairs.
    /// </summary>
    long ImportKeyValuePairs(string dbName, string targetName, IEnumerable<KeyValuePair<string, string>> pairs);

    /// <summary>
    /// Flushes any dirty persistent database state back to the host's <see cref="VirtualFs.IWritableUserStorage"/>.
    /// Safe to invoke mid-session (e.g., after each game turn) while connections remain open.
    /// </summary>
    void FlushToWritableStorage()
    {
    }
}
