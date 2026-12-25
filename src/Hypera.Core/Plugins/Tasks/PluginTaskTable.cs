using System.Collections.Immutable;
using Hypera.Runtime.Determinism;

namespace Hypera.Plugins;

internal sealed record PluginTask(long Id, string PluginId, PluginRequest Request)
{
    public PluginTaskState State { get; init; } = PluginTaskState.NotSent;

    public int Status { get; init; }

    public string Headers { get; init; } = string.Empty;

    public string Error { get; init; } = string.Empty;

    public TaskNode Taken { get; init; } = new();

    public required TaskNode Seen { get; init; }

    public long Untaken => Seen.CostUpToHere - Taken.CostUpToHere;

    public PluginCall? Call { get; init; }

    public PluginExchange? Exchange { get; init; }

    public bool HasEnded => State is PluginTaskState.Done or < PluginTaskState.None;

    public static PluginTask Create(long id, string pluginId, PluginRequest request)
    {
        var start = new TaskNode();
        return new(id, pluginId, request) { Taken = start, Seen = start };
    }

    public IEnumerable<TaskNode> Pieces
    {
        get
        {
            for (TaskNode node = Taken; node != Seen;)
            {
                node = node.Next!;
                if (node.News!.Kind is PluginTaskNewsKind.Piece or PluginTaskNewsKind.Message)
                {
                    yield return node;
                }
            }
        }
    }

    public TaskNode? Next => Pieces.FirstOrDefault(p => p.News!.Name.Length > 0 || !IsOfEvents);

    public IEnumerable<PluginTaskNews> Arrived
    {
        get
        {
            for (TaskNode? node = Seen.Next; node is not null; node = node.Next)
            {
                yield return node.News!;
            }
        }
    }

    public string Text
    {
        get
        {
            string[] texts = [.. Pieces.Select(static p => p.News!.Text)];
            return texts is [var only] ? only : string.Concat(texts);
        }
    }

    private bool IsOfEvents => Request is HttpRequest { Mode: PluginAnswerMode.Events, IsSocket: false };

    public PluginTask Take(TaskNode piece) => this with { Taken = piece };

    public PluginTask Start(PluginCall? call, TaskNode start) =>
        this with { State = PluginTaskState.Running, Request = Request.WithoutBody, Call = call, Taken = start, Seen = start };

    public PluginTask See(PluginTaskNews news)
    {
        TaskNode node = Seen.Next is { } next && ReferenceEquals(next.News, news) ? next : Seen.Append(news);
        PluginTask seen = this with { Seen = node };
        return news.Kind switch
        {
            PluginTaskNewsKind.Started => seen with { Status = news.Code, Headers = news.Text },
            PluginTaskNewsKind.Piece or PluginTaskNewsKind.Message => seen,
            _ => seen with
            {
                State = (PluginTaskState)news.Code is PluginTaskState.Done or (>= PluginTaskState.TooLarge and < PluginTaskState.None)
                    ? (PluginTaskState)news.Code
                    : PluginTaskState.Failed,
                Error = news.Text,
                Call = null,
                Exchange = null,
            },
        };
    }

    public PluginTaskSaveState Capture() => new(
        Id, PluginId, Request, State, Status, Headers, Error, [.. Pieces.Select(static p => p.News!)], [.. Arrived]);

    public static PluginTask Restore(PluginTaskSaveState saved, bool keepRunning, string interrupted)
    {
        PluginTask task = saved.Seen.Aggregate(Create(saved.Id, saved.PluginId, saved.Request), static (current, news) => current.See(news)) with
        {
            State = saved.State,
            Status = saved.Status,
            Headers = saved.Headers,
            Error = saved.Error,
        };
        if (keepRunning)
        {
            return task;
        }

        foreach (PluginTaskNews news in saved.Arrived)
        {
            task = task.State == PluginTaskState.Running ? task.See(news) : task;
        }

        return task.State == PluginTaskState.Running ? task.Interrupt(interrupted) : task;
    }

    public PluginTask Interrupt(string reason) =>
        this with { State = PluginTaskState.Interrupted, Error = reason, Call = null, Exchange = null };
}

internal sealed record PluginTaskSaveState(
    long Id,
    string PluginId,
    PluginRequest Request,
    PluginTaskState State,
    int Status,
    string Headers,
    string Error,
    PluginTaskNews[] Seen,
    PluginTaskNews[] Arrived);

internal sealed class PluginTaskTable
{
    private static readonly ImmutableSortedDictionary<long, PluginTask> Empty = ImmutableSortedDictionary<long, PluginTask>.Empty;

    public ImmutableSortedDictionary<long, PluginTask> All { get; private set; } = Empty;

    public PluginTask? Find(long id) => All.GetValueOrDefault(id);

    public void Set(PluginTask task) => All = All.SetItem(task.Id, task);

    public void Forget(long id) => All = All.Remove(id);

    public void ForgetStorage(Func<long, bool> added) =>
        All = All.RemoveRange(All.Values.Where(t => t.Request is StorageRequest && added(t.Id)).Select(static t => t.Id));

    public PluginTask Add(string pluginId, PluginRequest request, long now, PluginCallLimits limits)
    {
        List<PluginTask> own = [.. All.Values.Where(t => t.PluginId == pluginId)];
        foreach (PluginTask old in own.Where(static t => t.State != PluginTaskState.Running).ToArray())
        {
            if (own.Count < limits.KeptTasks && own.Sum(static t => t.Untaken) <= 4L * limits.AnswerBytes)
            {
                break;
            }

            Forget(old.Id);
            own.Remove(old);
        }

        PluginTask task = PluginTask.Create(Math.Max(All.IsEmpty ? 1 : All.Keys.Last() + 1, now), pluginId, request);
        Set(task);
        return task;
    }

    public int CountRunning(string pluginId) => All.Values.Count(t => t.PluginId == pluginId && t.State == PluginTaskState.Running);

    public void Look(
        ReadOnlySpan<long> ids, bool isWaiting, INondeterministicBoundary boundary, PluginCallLimits limits, Action<PluginTask> ended)
    {
        bool any = false;
        ImmutableArray<PluginTaskNews> arrived = [];
        foreach (long id in ids)
        {
            if (Find(id) is { State: PluginTaskState.Running } task)
            {
                any = true;
                arrived = task.Seen.Next is null ? arrived : arrived.AddRange(task.Arrived);
            }
        }

        if (!any)
        {
            return;
        }

        foreach (PluginTaskNews news in boundary.ReadTaskNews(arrived, isWaiting))
        {
            if (Find(news.TaskId) is not { State: PluginTaskState.Running } task)
            {
                continue;
            }

            PluginTask seen = task.See(news);
            task.Call?.MarkSeen(seen.Seen);
            Set(seen);
            if (seen.HasEnded)
            {
                ended(seen);
            }
            else if (seen.Untaken > limits.AnswerBytes && seen.Pieces.Skip(1).Any())
            {
                seen.Call?.Stop(PluginTaskState.TooLarge, seen.Call.Say("diag.task.answer_too_large", limits.AnswerBytes));
            }
        }
    }

    public void Replace(ImmutableSortedDictionary<long, PluginTask> tasks, PluginTaskState state, string reason)
    {
        foreach (PluginTask old in All.Values)
        {
            if (old.Call is { } call
                && !old.Request.RunsToItsEnd
                && !(old.Request.SurvivesUndo && tasks.GetValueOrDefault(old.Id)?.Call == call))
            {
                call.Stop(state, reason);
            }
        }

        All = tasks;
    }

    public void StopAll(PluginTaskState state, string reason)
    {
        foreach (PluginTask task in All.Values)
        {
            if (!task.Request.RunsToItsEnd)
            {
                task.Call?.Stop(state, reason);
            }
        }
    }
}
