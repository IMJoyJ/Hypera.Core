using Hypera.Runtime.Database;

namespace Hypera.Database.Sqlite;

/// <summary>
/// <see cref="IDatabaseBackendFactory"/> creating security-hardened, instance-isolated
/// <see cref="SqliteDatabaseBackend"/> instances for <see cref="Runtime.EmueraEngine"/> hosts.
/// </summary>
public sealed class SqliteDatabaseBackendFactory : IDatabaseBackendFactory
{
    /// <summary>Shared default factory using <see cref="SqliteDatabaseOptions.Default"/>.</summary>
    public static SqliteDatabaseBackendFactory Default { get; } = new();

    public SqliteDatabaseBackendFactory(SqliteDatabaseOptions? options = null)
    {
        Options = options ?? SqliteDatabaseOptions.Default;
    }

    /// <summary>Hardening and runtime options applied to every created <see cref="SqliteDatabaseBackend"/>.</summary>
    public SqliteDatabaseOptions Options { get; }

    /// <inheritdoc />
    public IDatabaseBackend Create(DatabaseBackendContext context) =>
        new SqliteDatabaseBackend(context, Options);
}
