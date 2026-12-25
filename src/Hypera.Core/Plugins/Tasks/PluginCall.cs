using Hypera.Localization;

namespace Hypera.Plugins;

internal sealed class TaskNode(PluginTaskNews? news = null, long costBefore = 0)
{
    private volatile TaskNode? _next;

    public PluginTaskNews? News { get; } = news;

    public long CostUpToHere { get; } = costBefore + (news?.Cost ?? 0);

    public TaskNode? Next => _next;

    public TaskNode Append(PluginTaskNews next)
    {
        var node = new TaskNode(next, CostUpToHere);
        _next = node;
        return node;
    }
}

internal sealed class PluginCall(long taskId, string pluginId, TaskNode tail, string? language, Action wake)
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private TaskNode _tail = tail;
    private bool _ended;
    private long _arrived;
    private long _seen;

    public string PluginId => pluginId;

    public long Unseen => Interlocked.Read(ref _arrived) - Interlocked.Read(ref _seen);

    public string Say(string key, params ReadOnlySpan<object?> args)
    {
        using var scope = EngineText.Use(language);
        return EngineText.Of(key, args);
    }

    public Task Speak(Func<Task> work)
    {
        using var scope = EngineText.Use(language);
        return work();
    }

    public void Deliver(PluginTaskNewsKind kind, int code = 0, string text = "", string name = "", string eventId = "")
    {
        lock (_gate)
        {
            if (_ended)
            {
                return;
            }

            _ended = kind == PluginTaskNewsKind.Ended;
            _tail = _tail.Append(new(taskId, kind, code, text, name, eventId));
            Interlocked.Exchange(ref _arrived, _tail.CostUpToHere);
        }

        wake();
    }

    public void MarkSeen(TaskNode node) => Interlocked.Exchange(ref _seen, Math.Max(node.CostUpToHere, Interlocked.Read(ref _seen)));

    public void End(PluginTaskState state, string error = "") =>
        Deliver(PluginTaskNewsKind.Ended, (int)state, error);

    public void Stop(PluginTaskState state, string error)
    {
        End(state, error);
        try
        {
            _stop.Cancel(throwOnFirstException: false);
        }
        catch (AggregateException)
        {
            // Cancellation callbacks on external network/storage providers must never disrupt engine teardown or undo.
        }
    }

    public void Start(Func<CancellationToken, Task> work, TimeSpan limit, TimeProvider time) =>
        _ = Task.Run(() => RunAsync(work, limit, time));

    private async Task RunAsync(Func<CancellationToken, Task> work, TimeSpan limit, TimeProvider time)
    {
        using var timer = new CancellationTokenSource(limit, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, timer.Token);
        void EndLate() => End(PluginTaskState.TimedOut, Say("diag.task.timed_out", (long)limit.TotalMilliseconds));
        await using CancellationTokenRegistration late = timer.Token.Register(EndLate);
        try
        {
            await work(either.Token).ConfigureAwait(false);
            End(PluginTaskState.Done);
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested)
        {
            EndLate();
        }
        catch (PluginCallException ex)
        {
            End(ex.State, ex.Message);
        }
        catch (Exception ex)
        {
            End(PluginTaskState.Failed, Say("diag.task.failed", ex.GetType().Name));
        }
    }
}
