using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Hypera.Database.Sqlite;

/// <summary>
/// Enforces mandatory SQLite connection hardening on every opened <see cref="SqliteConnection"/>:
/// disables attached databases (<c>SQLITE_LIMIT_ATTACHED = 0</c>), enables defensive mode
/// (<c>SQLITE_DBCONFIG_DEFENSIVE = 1</c>), disables trusted-schema and extension loading,
/// and installs a strict <c>sqlite3_set_authorizer</c> callback rejecting <c>ATTACH</c>, <c>DETACH</c>,
/// <c>VACUUM INTO</c>, <c>load_extension</c>, and all PRAGMAs outside the safe allowlist.
/// </summary>
internal static class SqliteDatabaseSecurity
{
    private static readonly HashSet<string> s_defaultAllowedPragmas = new(StringComparer.OrdinalIgnoreCase)
    {
        "busy_timeout",
        "table_info",
        "table_xinfo",
        "index_list",
        "index_info",
        "foreign_key_list",
        "foreign_keys",
        "journal_mode",
        "synchronous",
        "user_version",
        "application_id",
        "cache_size",
        "temp_store",
        "encoding",
        "page_size",
        "page_count",
        "freelist_count",
        "data_version",
        "schema_version",
        "auto_vacuum",
        "case_sensitive_like",
        "recursive_triggers",
        "defer_foreign_keys",
        "integrity_check",
        "quick_check",
    };

    private static readonly HashSet<string> s_forbiddenPragmas = new(StringComparer.OrdinalIgnoreCase)
    {
        "writable_schema",
        "database_list",
        "temp_store_directory",
        "data_store_directory",
        "trusted_schema",
        "defensive",
        "reset_database",
        "legacy_file_format",
        "ignore_check_constraints",
        "mmap_size",
        "hard_heap_limit",
        "soft_heap_limit",
        "vdbe_trace",
        "vdbe_debug",
        "parser_trace",
        "module_list",
        "pragma_list",
        "function_list",
        "collation_list",
    };

    private static readonly strdelegate_authorizer s_authorizerDelegate = AuthorizeCallback;

    internal sealed class ConnectionAuthorizerState
    {
        public ConnectionAuthorizerState(HashSet<string> allowedPragmas, strdelegate_authorizer delegatePin)
        {
            AllowedPragmas = allowedPragmas;
            DelegatePin = delegatePin;
        }

        public HashSet<string> AllowedPragmas { get; }
        public strdelegate_authorizer DelegatePin { get; }
        public bool AllowInternalAnonymousVacuumAttach { get; set; }
    }

    public static ConnectionAuthorizerState HardenConnection(SqliteConnection connection, SqliteDatabaseOptions options)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);

        sqlite3 handle = connection.Handle
            ?? throw new InvalidOperationException("SQLite native connection handle is null after Open().");

        // 1. Disable dynamic extension loading via both Microsoft.Data.Sqlite and SQLite C API.
        connection.EnableExtensions(false);
        EnsureOk(
            raw.sqlite3_db_config(handle, raw.SQLITE_DBCONFIG_ENABLE_LOAD_EXTENSION, 0, out _),
            "sqlite3_db_config(SQLITE_DBCONFIG_ENABLE_LOAD_EXTENSION)");

        // 2. Enable defensive mode and disable trusted_schema to protect sqlite_schema & trigger execution.
        EnsureOk(
            raw.sqlite3_db_config(handle, raw.SQLITE_DBCONFIG_DEFENSIVE, 1, out _),
            "sqlite3_db_config(SQLITE_DBCONFIG_DEFENSIVE)");
        EnsureOk(
            raw.sqlite3_db_config(handle, raw.SQLITE_DBCONFIG_TRUSTED_SCHEMA, 0, out _),
            "sqlite3_db_config(SQLITE_DBCONFIG_TRUSTED_SCHEMA)");

        // 3. Block ATTACH DATABASE completely at the C engine limit layer.
        raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_ATTACHED, 0);

        if (options.MaxSqlLength > 0)
        {
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_SQL_LENGTH, options.MaxSqlLength);
        }

        if (options.MaxLengthBytes > 0)
        {
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_LENGTH, options.MaxLengthBytes);
        }

        if (options.MaxExprDepth > 0)
        {
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_EXPR_DEPTH, options.MaxExprDepth);
        }

        if (options.MaxCompoundSelect > 0)
        {
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_COMPOUND_SELECT, options.MaxCompoundSelect);
        }

        // 4. Install strict SQLite authorizer callback.
        var state = new ConnectionAuthorizerState(
            BuildAllowedPragmas(options.AdditionalAllowedPragmas),
            s_authorizerDelegate);
        EnsureOk(
            raw.sqlite3_set_authorizer(handle, s_authorizerDelegate, state),
            "sqlite3_set_authorizer");

        return state;
    }

    /// <summary>
    /// Returns <see langword="true"/> only if <paramref name="commandText"/> is a bare single-statement
    /// <c>VACUUM</c> (or <c>VACUUM main</c>) with zero parameters, no <c>INTO</c> target path, and no trailing statements.
    /// </summary>
    public static bool IsBareSafeVacuumStatement(string? commandText, int parameterCount)
    {
        if (parameterCount != 0 || string.IsNullOrWhiteSpace(commandText))
        {
            return false;
        }

        ReadOnlySpan<char> span = commandText.AsSpan().Trim();
        if (span.EndsWith(';'))
        {
            span = span[..^1].TrimEnd();
        }

        if (span.Contains(';'))
        {
            return false;
        }

        if (span.Equals("VACUUM", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (span.StartsWith("VACUUM", StringComparison.OrdinalIgnoreCase) &&
            span.Length > 6 &&
            char.IsWhiteSpace(span[6]))
        {
            ReadOnlySpan<char> rest = span[6..].Trim();
            return rest.Equals("main", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    /// <summary>
    /// Executes the hardcoded <c>VACUUM</c> statement by temporarily permitting SQLite's internal anonymous
    /// temp database attach (<c>param0 == ""</c>) while keeping <c>DEFENSIVE</c>, <c>TRUSTED_SCHEMA=0</c>,
    /// disabled extensions, forbidden PRAGMAs, and arbitrary-file attach denials active, then immediately
    /// restoring <c>SQLITE_LIMIT_ATTACHED = 0</c> in <c>finally</c>.
    /// </summary>
    public static void ExecuteSafeBareVacuum(SqliteConnection connection, ConnectionAuthorizerState state)
    {
        sqlite3 handle = connection.Handle
            ?? throw new InvalidOperationException("SQLite native connection handle is null.");

        state.AllowInternalAnonymousVacuumAttach = true;
        raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_ATTACHED, 1);
        try
        {
            using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = "VACUUM";
            cmd.ExecuteNonQuery();
        }
        finally
        {
            state.AllowInternalAnonymousVacuumAttach = false;
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_ATTACHED, 0);
        }
    }

    private static HashSet<string> BuildAllowedPragmas(IReadOnlyCollection<string>? additional)
    {
        if (additional is null || additional.Count == 0)
        {
            return s_defaultAllowedPragmas;
        }

        var merged = new HashSet<string>(s_defaultAllowedPragmas, StringComparer.OrdinalIgnoreCase);
        foreach (string pragma in additional)
        {
            if (string.IsNullOrWhiteSpace(pragma))
            {
                continue;
            }

            string trimmed = pragma.Trim();
            if (!s_forbiddenPragmas.Contains(trimmed))
            {
                merged.Add(trimmed);
            }
        }

        return merged;
    }

    private static int AuthorizeCallback(
        object userData,
        int actionCode,
        string? param0,
        string? param1,
        string? dbName,
        string? triggerOrView)
    {
        var state = userData as ConnectionAuthorizerState;

        if (actionCode == raw.SQLITE_ATTACH)
        {
            // Only allow SQLite's internal anonymous temp DB attach during an explicit hardcoded bare VACUUM.
            if (state is { AllowInternalAnonymousVacuumAttach: true } && string.IsNullOrEmpty(param0))
            {
                return raw.SQLITE_OK;
            }

            return raw.SQLITE_DENY;
        }

        if (actionCode == raw.SQLITE_DETACH)
        {
            return raw.SQLITE_DENY;
        }

        if (actionCode == raw.SQLITE_FUNCTION)
        {
            if (string.Equals(param1, "load_extension", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(param0, "load_extension", StringComparison.OrdinalIgnoreCase))
            {
                return raw.SQLITE_DENY;
            }

            return raw.SQLITE_OK;
        }

        if (actionCode == raw.SQLITE_PRAGMA)
        {
            if (string.IsNullOrWhiteSpace(param0))
            {
                return raw.SQLITE_DENY;
            }

            HashSet<string> allowed = state?.AllowedPragmas ?? s_defaultAllowedPragmas;
            if (s_forbiddenPragmas.Contains(param0) || !allowed.Contains(param0))
            {
                return raw.SQLITE_DENY;
            }

            return raw.SQLITE_OK;
        }

        return raw.SQLITE_OK;
    }

    private static void EnsureOk(int rc, string operation)
    {
        if (rc != raw.SQLITE_OK)
        {
            throw new InvalidOperationException($"SQLite security hardening call '{operation}' failed with code {rc}.");
        }
    }
}
