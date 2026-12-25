using System.Collections.Immutable;
using Hypera.Localization;
using Hypera.Plugins;
using Hypera.Rendering;

namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    private readonly PluginServices _services = new();

    public PluginCapabilities Capabilities
    {
        get => _services.Capabilities;
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(value);
            _services.Capabilities = value;
            RefreshConfig();
        }
    }

    public PluginWaitInfo? AsyncWait => Status == EngineStepStatus.WaitingAsync && _services.Wait is { } wait
        ? new(wait.PluginId, wait.CanSkip, wait.Deadline is { } deadline ? _services.RemainingUntil(deadline) : null)
        : null;

    public Task WhenAsyncReady(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Status == EngineStepStatus.WaitingAsync ? _services.WhenReadyAsync(cancellationToken) : Task.CompletedTask;
    }

    public bool SkipAsyncWait()
    {
        if (_services.Wait is not { CanSkip: true } wait)
        {
            return false;
        }

        wait.Skip();
        _services.Wake();
        return true;
    }

    public IReadOnlyList<PluginTaskInfo> GetTasks()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return [.. _services.Tasks.All.Values.Select(static t => new PluginTaskInfo(t.Id, t.PluginId, t.Request.Title, t.State))];
    }

    public void CancelTasks()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var language = EngineText.Use(Language, Module);
        _services.Tasks.StopAll(PluginTaskState.Canceled, EngineText.Of("diag.task.canceled"));
    }

    internal PluginTaskTable Tasks => _services.Tasks;

    internal PluginCallLimits? LimitsOfPlugins => Module.Linked is null ? null : Capabilities.Limits;

    private EngineStepStatus StatusToKeep => Status == EngineStepStatus.WaitingAsync ? EngineStepStatus.Running : Status;

    internal PluginUnit RequirePlugin(string instruction) =>
        RunningPlugin ?? throw new InvalidOperationException(EngineText.Of("diag.ERA1939", instruction));

    internal PluginTask? OwnTask(long id) =>
        Tasks.Find(id) is { } task && task.PluginId == RunningPlugin?.Id ? task : null;

    internal PluginTask? LookAtTask(long id)
    {
        if (OwnTask(id) is not { State: PluginTaskState.Running } task || _evaluations > 0)
        {
            return OwnTask(id);
        }

        Look([id], isWaiting: false);
        return Tasks.Find(task.Id);
    }

    internal PluginTask AddTask(PluginRequest request, string instruction)
    {
        PluginUnit plugin = RequirePlugin(instruction);
        RefuseTaskInEvaluation();
        return Tasks.Add(plugin.Id, request, Boundary.ReadUnixTimeMilliseconds(), Capabilities.Limits);
    }

    internal bool IsWaitOver(
        ImmutableArray<long> ids, Func<PluginTask, bool> isReady, long milliseconds, bool canSkip, out PluginWaitEnd end)
    {
        RefuseTaskInEvaluation();
        end = PluginWaitEnd.None;
        CallFrame frame = _callStack[^1];
        PluginTaskWait? wait = _services.Wait;
        _services.Wait = null;
        ids = [.. ids.Distinct().Where(id => OwnTask(id) is not null)];
        if (AnyTask(ids, isReady) || !AnyTask(ids, static t => t.State == PluginTaskState.Running))
        {
            return true;
        }

        Look(ids.AsSpan(), isWaiting: milliseconds != 0);
        if (AnyTask(ids, isReady))
        {
            return true;
        }

        if (milliseconds == 0)
        {
            end = PluginWaitEnd.TimeOver;
            return true;
        }

        bool isNew = wait?.IsAt(frame, frame.ProgramCounter) != true;
        if (isNew)
        {
            wait = new(
                frame, frame.ProgramCounter, RunningPlugin!.Id, ids, milliseconds < 0 ? null : _services.DeadlineIn(milliseconds), canSkip);
        }

        PluginWaitEnd live = wait!.IsSkipped ? PluginWaitEnd.Skipped
            : wait.Deadline <= _services.Now ? PluginWaitEnd.TimeOver
            : PluginWaitEnd.None;
        end = Boundary.ReadTaskWait(live);
        if (end != PluginWaitEnd.None)
        {
            return true;
        }

        RefuseWaitInSynchronousCall();
        _services.Wait = wait;
        frame.ProgramCounter--;
        if (isNew)
        {
            Status = EngineStepStatus.WaitingAsync;
            NotifyRedrawFlush();
            EmitSnapshotInternal(DisplayFrameReason.WaitingAsync);
        }

        return false;
    }

    internal void Send(PluginTask task)
    {
        RefuseTaskInEvaluation();
        PluginUnit plugin = RunningPlugin!;
        int running = Tasks.CountRunning(plugin.Id);
        bool isLive = Boundary.ReadTaskRequest(task.Id, task.Request.Digest());
        var start = new TaskNode();
        PluginCall? call = isLive ? new(task.Id, plugin.Id, start, Language, _services.Wake) : null;
        PluginTask sent = task.Start(call, start);
        Tasks.Set(sent);
        RecordDiagnostic("TASK", $"{plugin.Id}: {task.Request.Title}", includeCallerLocation: true);
        if (call is null)
        {
            return;
        }

        PluginRefusal? refused = running >= Capabilities.Limits.RunningTasks
            ? PluginRefusal.Failed("diag.task.too_many", Capabilities.Limits.RunningTasks)
            : null;
        PluginExchange? exchange = null;
        refused ??= task.Request switch
        {
            HttpRequest http => StartHttp(plugin, http, call, out exchange),
            StorageRequest storage => StartStorage(plugin, storage, call),
            _ => throw new InvalidOperationException(task.Request.GetType().Name),
        };
        if (refused is not null)
        {
            call.End(refused.State, call.Say(refused.Key, refused.Args));
        }
        else if (exchange is not null)
        {
            Tasks.Set(sent with { Exchange = exchange });
        }
    }

    internal void Post(PluginTask task, PluginSocketMessage message)
    {
        RefuseTaskInEvaluation();
        if (Boundary.ReadTaskRequest(
            task.Id, PluginRequest.DigestOf(message.IsText ? "text" : "binary", Convert.ToBase64String(message.Data.Span))))
        {
            task.Exchange?.Post(message);
        }
    }

    internal void CancelTask(PluginTask task)
    {
        RefuseTaskInEvaluation();
        string reason = EngineText.Of("diag.task.canceled");
        if (task.State == PluginTaskState.NotSent)
        {
            Tasks.Set(task with { State = PluginTaskState.Canceled, Error = reason });
            return;
        }

        task.Call?.Stop(PluginTaskState.Canceled, reason);
    }

    internal void ForgetTasks() => ReplaceTasks(ImmutableSortedDictionary<long, PluginTask>.Empty);

    internal void InterruptTasksWithoutCall()
    {
        string reason = EngineText.Of("diag.task.interrupted");
        foreach (PluginTask task in Tasks.All.Values.Where(static t => t.State == PluginTaskState.Running && t.Call is null))
        {
            Tasks.Set(task.Interrupt(reason));
        }
    }

    private PluginRefusal? StartHttp(PluginUnit plugin, HttpRequest request, PluginCall call, out PluginExchange? exchange)
    {
        exchange = null;
        PluginNeeds needs = plugin.Package.Manifest.Needs;
        if (Capabilities.Network is not { } network)
        {
            return PluginRefusal.Denied("diag.task.no_network");
        }

        if (needs.Network.IsEmpty)
        {
            return PluginRefusal.Denied("diag.task.not_asked_for", "network");
        }

        if (Capabilities.MayUseNetwork?.Invoke(plugin.Package) == false)
        {
            return PluginRefusal.Denied("diag.task.not_allowed");
        }

        var access = PluginNetworkAccess.Of(plugin.Package.Manifest, _services.Config);
        if (access.Refuse(request, Capabilities.Limits, out Uri? address) is { } refused)
        {
            return refused;
        }

        var opened = new PluginExchange(call, request, address!, access, Capabilities.Limits);
        call.Start(
            async token =>
            {
                try
                {
                    await network.SendAsync(opened, token).ConfigureAwait(false);
                    opened.Finish();
                }
                catch (PluginCallException ex)
                {
                    throw new PluginCallException(opened.Clean(ex.Message)) { State = ex.State };
                }
            },
            Capabilities.Limits.TimeFor(request),
            Capabilities.Time);
        exchange = opened;
        return null;
    }

    private PluginRefusal? StartStorage(PluginUnit plugin, StorageRequest request, PluginCall call)
    {
        if (Capabilities.Storage is not { } storage)
        {
            return PluginRefusal.Denied("diag.task.no_storage");
        }

        if (!plugin.Package.Manifest.Needs.Storage)
        {
            return PluginRefusal.Denied("diag.task.not_asked_for", "storage");
        }

        if (request.Refuse(Capabilities.Limits) is { } refused)
        {
            return refused;
        }

        call.Start(
            _services.Storage.Enqueue(token => call.Speak(() => request.RunAsync(storage, call, token))),
            Capabilities.Limits.CallTime,
            Capabilities.Time);
        return null;
    }

    private bool AnyTask(ImmutableArray<long> ids, Func<PluginTask, bool> condition)
    {
        foreach (long id in ids)
        {
            if (Tasks.Find(id) is { } task && condition(task))
            {
                return true;
            }
        }

        return false;
    }

    private void Look(ReadOnlySpan<long> ids, bool isWaiting) =>
        Tasks.Look(ids, isWaiting, Boundary, Capabilities.Limits, task => RecordDiagnostic(
            "TASK",
            $"{task.PluginId}: {task.Request.Title} -> {task.State} {task.Status} {PluginProblems.OneLine(task.Error)}".TrimEnd(),
            includeCallerLocation: false));

    private void ReplaceTasks(ImmutableSortedDictionary<long, PluginTask> tasks)
    {
        _services.Wait = null;
        Tasks.Replace(tasks, PluginTaskState.Interrupted, EngineText.Of("diag.task.interrupted"));
        _services.Wake();
    }

    private ImmutableSortedDictionary<long, PluginTask> PrepareTasks(PluginTaskSaveState[] saved, bool keepRunning)
    {
        string interrupted = EngineText.Of("diag.task.interrupted");
        HashSet<string> plugins = [.. Module.Linked?.Units.Select(static u => u.Id) ?? []];
        return saved.Where(t => plugins.Contains(t.PluginId))
            .Select(t => PluginTask.Restore(t, keepRunning, interrupted))
            .ToImmutableSortedDictionary(static t => t.Id, static t => t);
    }

    private void RefuseTaskInEvaluation()
    {
        if (_evaluations > 0)
        {
            throw new EvaluationRefusedException(EngineText.Of("diag.runtime.task_in_evaluation"));
        }
    }
}
