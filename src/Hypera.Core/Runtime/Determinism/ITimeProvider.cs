namespace Hypera.Runtime.Determinism;

/// <summary>
/// Instance-isolated wall-clock abstraction for all script-visible time queries
/// (<c>GETTIME</c>, <c>GETTIMES</c>, <c>GETMILLISECOND</c>, <c>GETSECOND</c>,
/// <c>OUTPUTLOG</c>, and <c>DataTable</c> row IDs).
/// </summary>
public interface ITimeProvider
{
    /// <summary>Gets the current local wall-clock timestamp.</summary>
    DateTime GetLocalNow();

    /// <summary>Gets the current UTC timestamp.</summary>
    DateTimeOffset GetUtcNow();
}

/// <summary>
/// Default stateless wall-clock <see cref="ITimeProvider"/> backed directly by system time.
/// </summary>
public sealed class SystemTimeProvider : ITimeProvider
{
    public static SystemTimeProvider Instance { get; } = new();

    private SystemTimeProvider()
    {
    }

    public DateTime GetLocalNow() => DateTime.Now;

    public DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow;
}

/// <summary>
/// Deterministic controllable <see cref="ITimeProvider"/> for reproducible execution, replay tests,
/// and automated QA harnesses.
/// </summary>
public sealed class FixedTimeProvider : ITimeProvider
{
    private DateTime _localNow;
    private DateTimeOffset _utcNow;

    public FixedTimeProvider(DateTime localNow, DateTimeOffset utcNow)
    {
        _localNow = DateTime.SpecifyKind(localNow, DateTimeKind.Unspecified);
        _utcNow = utcNow.ToUniversalTime();
    }

    public FixedTimeProvider(DateTimeOffset utcNow, TimeSpan? localOffset = null)
    {
        _utcNow = utcNow.ToUniversalTime();
        TimeSpan offset = localOffset ?? TimeSpan.Zero;
        _localNow = DateTime.SpecifyKind(_utcNow.UtcDateTime + offset, DateTimeKind.Unspecified);
    }

    public DateTime GetLocalNow() => _localNow;

    public DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan delta)
    {
        _localNow = _localNow.Add(delta);
        _utcNow = _utcNow.Add(delta);
    }

    public void SetTime(DateTime localNow, DateTimeOffset utcNow)
    {
        _localNow = DateTime.SpecifyKind(localNow, DateTimeKind.Unspecified);
        _utcNow = utcNow.ToUniversalTime();
    }
}
