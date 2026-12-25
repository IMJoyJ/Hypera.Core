using System.Collections.Immutable;
using Hypera.Runtime;

namespace Hypera.Plugins;

internal sealed class PluginTaskWait(
    CallFrame frame, int programCounter, string pluginId, ImmutableArray<long> tasks, long? deadline, bool canSkip)
{
    private volatile bool _isSkipped;

    public string PluginId => pluginId;

    public ImmutableArray<long> Tasks => tasks;

    public long? Deadline => deadline;

    public bool CanSkip => canSkip;

    public bool IsSkipped => _isSkipped;

    public bool IsAt(CallFrame other, int otherCounter) => other == frame && otherCounter == programCounter;

    public void Skip() => _isSkipped = true;
}

internal sealed class PluginServices
{
    private TaskCompletionSource? _signal;

    public PluginCapabilities Capabilities { get; set; } = PluginCapabilities.None;

    public PluginTaskTable Tasks { get; } = new();

    public StorageQueue Storage { get; } = new();

    public PluginTaskWait? Wait { get; set; }

    public PluginConfigValues Config { get; set; } = PluginConfigValues.Empty;

    public PluginConfigValues AskedConfig { get; set; } = PluginConfigValues.Empty;

    public bool HasRun { get; set; }

    public bool ConfigIsOld { get; set; }

    public bool TakesConfigFromTape { get; set; }

    public TextLibrary Texts { get; } = new();

    public (InputRequest Request, InputResponse Response)? LastInput { get; set; }

    public long Now => Capabilities.Time.GetTimestamp();

    public void Wake() => Interlocked.Exchange(ref _signal, null)?.TrySetResult();

    public long DeadlineIn(long milliseconds) =>
        Now + (long)(Math.Min(milliseconds, int.MaxValue) * (Capabilities.Time.TimestampFrequency / 1000.0));

    public TimeSpan RemainingUntil(long deadline) =>
        TimeSpan.FromSeconds(Math.Max(0, deadline - Now) / (double)Capabilities.Time.TimestampFrequency);

    public async Task WhenReadyAsync(CancellationToken cancellationToken)
    {
        while (Wait is { } wait)
        {
            var fresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task signal = (Interlocked.CompareExchange(ref _signal, fresh, null) ?? fresh).Task;
            if (wait != Wait || wait.IsSkipped || HasNews(wait))
            {
                return;
            }

            if (wait.Deadline is not { } deadline)
            {
                await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            TimeSpan remaining = RemainingUntil(deadline);
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            try
            {
                await signal.WaitAsync(remaining, Capabilities.Time, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return;
            }
        }
    }

    private bool HasNews(PluginTaskWait wait) => wait.Tasks.Any(id => Tasks.Find(id) is not { HasEnded: false, Seen.Next: null });
}
