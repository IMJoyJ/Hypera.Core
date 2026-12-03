namespace Hypera.Runtime.Database;

/// <summary>
/// Factory that creates an instance-isolated <see cref="IDatabaseBackend"/> for an <see cref="EmueraEngine"/>
/// on first <c>SQL_*</c> script invocation.
/// </summary>
public interface IDatabaseBackendFactory
{
    /// <summary>Creates a new isolated <see cref="IDatabaseBackend"/> bound to <paramref name="context"/>.</summary>
    IDatabaseBackend Create(DatabaseBackendContext context);
}
