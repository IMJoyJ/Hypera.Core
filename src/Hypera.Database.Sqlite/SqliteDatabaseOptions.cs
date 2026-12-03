namespace Hypera.Database.Sqlite;

/// <summary>
/// Configuration and safety-limit options for <see cref="SqliteDatabaseBackendFactory"/> and <see cref="SqliteDatabaseBackend"/>.
/// </summary>
public sealed class SqliteDatabaseOptions
{
    /// <summary>Default hardened SQLite backend options.</summary>
    public static SqliteDatabaseOptions Default { get; } = new();

    /// <summary>SQLite <c>PRAGMA busy_timeout</c> in milliseconds applied to each opened connection (default: 5000 ms).</summary>
    public int BusyTimeoutMs { get; init; } = 5000;

    /// <summary>Maximum SQL statement byte length enforced via <c>SQLITE_LIMIT_SQL_LENGTH</c> (default: 1 MiB; &lt;= 0 keeps SQLite default).</summary>
    public int MaxSqlLength { get; init; } = 1_048_576;

    /// <summary>Maximum string/blob byte length enforced via <c>SQLITE_LIMIT_LENGTH</c> (default: 64 MiB; &lt;= 0 keeps SQLite default).</summary>
    public int MaxLengthBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>Maximum expression parse-tree depth enforced via <c>SQLITE_LIMIT_EXPR_DEPTH</c> (default: 1000; &lt;= 0 keeps SQLite default).</summary>
    public int MaxExprDepth { get; init; } = 1000;

    /// <summary>Maximum terms in a compound SELECT enforced via <c>SQLITE_LIMIT_COMPOUND_SELECT</c> (default: 500; &lt;= 0 keeps SQLite default).</summary>
    public int MaxCompoundSelect { get; init; } = 500;

    /// <summary>
    /// Optional extra PRAGMA names permitted by the SQLite authorizer beyond the built-in safe allowlist.
    /// Hard-blocked security-sensitive PRAGMAs (such as <c>writable_schema</c>, <c>database_list</c>,
    /// <c>temp_store_directory</c>, <c>data_store_directory</c>, and <c>trusted_schema</c>) can never be enabled.
    /// </summary>
    public IReadOnlyCollection<string>? AdditionalAllowedPragmas { get; init; }

    /// <summary>
    /// Optional parent directory for isolated per-instance ephemeral database materialization when
    /// <c>SaveDirectory</c> is null (defaults to <c>&lt;temp&gt;/hypera-sqlite</c>).
    /// </summary>
    public string? EphemeralTempRootDirectory { get; init; }
}
