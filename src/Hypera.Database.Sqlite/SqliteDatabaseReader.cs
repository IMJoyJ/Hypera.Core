using System.Globalization;
using System.Text;
using Hypera.Runtime.Database;
using Microsoft.Data.Sqlite;

namespace Hypera.Database.Sqlite;

internal static class SqliteValueConverter
{
    public static long ConvertToInt64(object? value) => value switch
    {
        null or DBNull => 0L,
        long l => l,
        int i => i,
        short s => s,
        sbyte sb => sb,
        byte b => b,
        uint ui => ui,
        ushort us => us,
        ulong ul => unchecked((long)ul),
        bool flag => flag ? 1L : 0L,
        double d => (long)d,
        float f => (long)f,
        decimal dec => (long)dec,
        string str => TryParseLong(str),
        _ => TryParseLong(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty),
    };

    public static string ConvertToString(object? value) => value switch
    {
        null or DBNull => string.Empty,
        string s => s,
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        IFormattable fmt => fmt.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private static long TryParseLong(string text)
    {
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
        {
            return l;
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
        {
            return (long)d;
        }

        return 0L;
    }
}

/// <summary>
/// Clean <see cref="IDatabaseReader"/> adapter over <see cref="SqliteDataReader"/> + <see cref="SqliteCommand"/>.
/// Automatically unregisters from its owning connection and reports any DML changes triggered during stepping.
/// </summary>
internal sealed class SqliteDatabaseReader : IDatabaseReader
{
    private readonly SqliteCommand _command;
    private readonly SqliteDataReader _reader;
    private readonly Action? _onStepMutationCheck;
    private readonly Action<SqliteDatabaseReader>? _onDisposed;
    private bool _disposed;

    public SqliteDatabaseReader(
        SqliteCommand command,
        SqliteDataReader reader,
        Action? onStepMutationCheck,
        Action<SqliteDatabaseReader>? onDisposed)
    {
        _command = command;
        _reader = reader;
        _onStepMutationCheck = onStepMutationCheck;
        _onDisposed = onDisposed;
    }

    public int FieldCount => _disposed ? 0 : _reader.FieldCount;

    public bool Read()
    {
        if (_disposed)
        {
            return false;
        }

        bool hasRow = _reader.Read();
        _onStepMutationCheck?.Invoke();
        return hasRow;
    }

    public bool IsNull(int ordinal)
    {
        if (_disposed || ordinal < 0 || ordinal >= _reader.FieldCount)
        {
            return true;
        }

        return _reader.IsDBNull(ordinal);
    }

    public long GetInt64(int ordinal)
    {
        if (IsNull(ordinal))
        {
            return 0L;
        }

        return SqliteValueConverter.ConvertToInt64(_reader.GetValue(ordinal));
    }

    public string GetString(int ordinal)
    {
        if (IsNull(ordinal))
        {
            return string.Empty;
        }

        return SqliteValueConverter.ConvertToString(_reader.GetValue(ordinal));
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
            _onStepMutationCheck?.Invoke();
            _reader.Dispose();
            _command.Dispose();
        }
        finally
        {
            _onDisposed?.Invoke(this);
        }
    }
}
