namespace Hypera.Plugins;

public enum PluginTaskState
{
    TooLarge = -6,
    Interrupted = -5,
    Canceled = -4,
    TimedOut = -3,
    Denied = -2,
    Failed = -1,
    None = 0,
    NotSent = 1,
    Running = 2,
    Done = 3,
}

public enum PluginTaskNewsKind : byte
{
    Started = 0,
    Piece = 1,
    Message = 2,
    Ended = 3,
}

public sealed record PluginTaskNews(
    long TaskId,
    PluginTaskNewsKind Kind,
    int Code = 0,
    string Text = "",
    string Name = "",
    string EventId = "")
{
    private const int CostOfAny = 64;

    internal long Cost => Kind is PluginTaskNewsKind.Piece or PluginTaskNewsKind.Message
        ? CostOfAny + (long)Text.Length + Name.Length + EventId.Length
        : 0;
}

public readonly record struct PluginSocketMessage(ReadOnlyMemory<byte> Data, bool IsText);

public enum PluginWaitEnd : byte
{
    None = 0,
    TimeOver = 1,
    Skipped = 2,
}

public sealed record PluginTaskInfo(long Id, string PluginId, string Title, PluginTaskState State);

public sealed record PluginWaitInfo(string PluginId, bool CanSkip, TimeSpan? Remaining);

public sealed class PluginCallException(string message) : Exception(message)
{
    public PluginTaskState State { get; init; } = PluginTaskState.Failed;
}

public enum PluginNetworkProblem
{
    UnknownHost,
    Unreachable,
    Untrusted,
    Blocked,
    Broken,
}

internal sealed record PluginRefusal(PluginTaskState State, string Key, params object?[] Args)
{
    public static PluginRefusal Denied(string key, params object?[] args) => new(PluginTaskState.Denied, key, args);

    public static PluginRefusal Failed(string key, params object?[] args) => new(PluginTaskState.Failed, key, args);
}
