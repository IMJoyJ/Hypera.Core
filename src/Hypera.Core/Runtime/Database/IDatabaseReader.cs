namespace Hypera.Runtime.Database;

/// <summary>
/// Forward-only cursor returned by <see cref="IDatabaseBackend.ExecuteReader"/>.
/// Backend implementations expose standard .NET cursor semantics without handling
/// Emuera legacy vs. modern <c>SQL_READER_READ</c> return-polarity quirks.
/// </summary>
public interface IDatabaseReader : IDisposable
{
    /// <summary>Advances the cursor to the next row; returns <see langword="true"/> if a row is available, or <see langword="false"/> at EOF.</summary>
    bool Read();

    /// <summary>Number of columns in the current result row.</summary>
    int FieldCount { get; }

    /// <summary>Returns <see langword="true"/> if the column at <paramref name="ordinal"/> is NULL.</summary>
    bool IsNull(int ordinal);

    /// <summary>Reads the column at <paramref name="ordinal"/> as a 64-bit signed integer.</summary>
    long GetInt64(int ordinal);

    /// <summary>Reads the column at <paramref name="ordinal"/> as a string.</summary>
    string GetString(int ordinal);
}
