using Hypera.Database.Sqlite;
using Xunit;

namespace Hypera.Database.Sqlite.Tests;

public sealed class SqliteDatabasePlaceholderTests
{
    [Fact]
    public void Placeholder_ExposesSqliteProviderName()
    {
        Assert.Equal("sqlite", SqliteDatabaseModulePlaceholder.ProviderName);
    }
}
