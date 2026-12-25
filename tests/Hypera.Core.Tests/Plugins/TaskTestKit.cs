using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text;
using Hypera.Configuration;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Hypera.Tests.Compiler;
using Xunit;

namespace Hypera.Tests.Plugins;

internal sealed class TestNetwork : IPluginNetwork
{
    private readonly BlockingCollection<TestCall> _calls = [];

    public Action<TestCall>? Answer { get; init; }

    public ConcurrentDictionary<string, string> Secrets { get; } = new();

    public int Sent;

    public Task SendAsync(PluginExchange exchange, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Sent);
        var call = new TestCall(exchange, this, cancellationToken);
        if (Answer is not null)
        {
            Answer(call);
            return Task.CompletedTask;
        }

        _calls.Add(call, CancellationToken.None);
        return call.Done.Task;
    }

    public bool HasSecret(string pluginId, string key) => Secrets.ContainsKey(pluginId + "/" + key);

    public TestCall Next() =>
        _calls.TryTake(out TestCall? call, TimeSpan.FromSeconds(20)) ? call : throw new TimeoutException("No request arrived.");
}

internal sealed class TestCall(PluginExchange exchange, TestNetwork network, CancellationToken canceled)
{
    public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public PluginExchange Exchange => exchange;

    public CancellationToken Canceled => canceled;

    public ImmutableArray<KeyValuePair<string, string>> Headers =>
        exchange.GetHeaders(key => network.Secrets.GetValueOrDefault(exchange.PluginId + "/" + key));

    public TestCall Start(int status = 200, params (string Name, string Value)[] headers)
    {
        exchange.Started(status, headers.Select(static h => new KeyValuePair<string, string>(h.Name, h.Value)));
        return this;
    }

    public TestCall Text(string text)
    {
        exchange.Receive(Encoding.UTF8.GetBytes(text));
        return this;
    }

    public TestCall Message(string text)
    {
        exchange.ReceiveMessage(Encoding.UTF8.GetBytes(text), isText: true, isComplete: true);
        return this;
    }

    public IEnumerable<string> Said =>
        exchange.GetMessagesToSend(canceled).ToBlockingEnumerable().Select(static m => Encoding.UTF8.GetString(m.Data.Span));

    public void End() => Done.TrySetResult();

    public void Fail(Exception exception) => Done.TrySetException(exception);
}

internal sealed class TestStorage : IPluginStorage
{
    public ConcurrentDictionary<string, string> Texts { get; } = new();

    public ConcurrentQueue<string> Calls { get; } = new();

    public Task? Gate { get; set; }

    public async Task<string?> LoadAsync(string scope, string key, CancellationToken cancellationToken)
    {
        await Enter($"load {scope}/{key}");
        return Texts.GetValueOrDefault(scope + "/" + key);
    }

    public async Task SaveAsync(string scope, string key, string text, CancellationToken cancellationToken)
    {
        await Enter($"save {scope}/{key}");
        Texts[scope + "/" + key] = text;
    }

    public async Task DeleteAsync(string scope, string key, CancellationToken cancellationToken)
    {
        await Enter($"delete {scope}/{key}");
        Texts.TryRemove(scope + "/" + key, out _);
    }

    public async Task<IReadOnlyList<string>> ListAsync(string scope, string prefix, CancellationToken cancellationToken)
    {
        await Enter($"list {scope}/{prefix}");
        return [.. Texts.Keys.Where(k => k.StartsWith(scope + "/" + prefix, StringComparison.Ordinal)).Select(k => k[(scope.Length + 1)..])];
    }

    private async Task Enter(string call)
    {
        Calls.Enqueue(call);
        await (Gate ?? Task.CompletedTask);
    }
}

internal sealed class ManualTime : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private TimeSpan _now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (_gate)
        {
            return _now.Ticks;
        }
    }

    public void Advance(TimeSpan by)
    {
        ManualTimer[] due;
        lock (_gate)
        {
            _now += by;
            due = [.. _timers.Where(t => t.Due <= _now)];
            _timers.RemoveAll(due.Contains);
        }

        foreach (ManualTimer timer in due)
        {
            timer.Fire();
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, () => callback(state));
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class ManualTimer(ManualTime owner, Action fire) : ITimer
    {
        public TimeSpan Due { get; private set; }

        public void Fire() => fire();

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                owner._timers.Remove(this);
                if (dueTime >= TimeSpan.Zero)
                {
                    Due = owner._now + dueTime;
                    owner._timers.Add(this);
                }
            }

            return true;
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

internal static class TaskTestKit
{
    public const string Reaches = "\"capabilities\":{\"network\":[\"api.example.com\"],\"storage\":true}";

    public static HyperaGameHost Play(
        string script, string? header, PluginCapabilities? capabilities, PluginPackage[] plugins, PluginConfigValues? config = null)
    {
        var vfs = new CompilerMemoryVfs();
        if (header is not null)
        {
            vfs.AddFile("ERH/HEADER.ERH", header);
        }

        vfs.AddFile("ERB/MAIN.ERB", script);
        HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions
        {
            CompilerOptionsOverride = CompilerOptions.Default with { IgnoreUncalledFunction = false },
            Plugins = [.. plugins],
            Capabilities = capabilities,
            PluginConfig = config,
            RandomSeed = 7,
            Language = "en",
        });
        EmueraEngine engine = host.Engine;
        if (engine.Module.Functions.FirstOrDefault(static f => f.Name == "MAIN") is { } main)
        {
            engine.PushEntryFrame(main);
        }

        return host;
    }

    public static EngineStepStatus StepToStop(EmueraEngine engine)
    {
        for (int i = 0; i < 10_000 && engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
        {
            engine.Step(100_000);
        }

        return engine.Status;
    }

    public static EngineStepStatus StepOverWaits(EmueraEngine engine)
    {
        while (StepToStop(engine) == EngineStepStatus.WaitingAsync)
        {
            WaitUntilReady(engine);
            engine.Step(100_000);
        }

        return engine.Status;
    }

    public static Func<bool> Ready(EmueraEngine engine)
    {
        Task ready = engine.WhenAsyncReady();
        return () => ready.IsCompleted;
    }

    public static void WaitUntilReady(EmueraEngine engine) =>
        Assert.True(SpinWait.SpinUntil(Ready(engine), TimeSpan.FromSeconds(20)), "The wait did not end.");

    public static void WaitForTheEnd(EmueraEngine engine) => Assert.True(SpinWait.SpinUntil(
        () => engine.Tasks.All.Values.Any(static t => t.Arrived.Any(static n => n.Kind == PluginTaskNewsKind.Ended)), TimeSpan.FromSeconds(20)));

    public static void StepUntilShown(EmueraEngine engine, string text) => Assert.True(SpinWait.SpinUntil(
        () =>
        {
            engine.Step(100_000);
            return Lines(engine).Contains(text, StringComparison.Ordinal);
        },
        TimeSpan.FromSeconds(20)), text);

    public static string Finish(HyperaGameHost host)
    {
        EngineStepStatus status = StepOverWaits(host.Engine);
        if (host.Engine.FaultException is { } fault)
        {
            throw fault;
        }

        Assert.Equal(EngineStepStatus.Completed, status);
        return Lines(host.Engine);
    }

    public static string Lines(EmueraEngine engine) => string.Join('\n', engine.ConsoleBuffer.GetAllPlainTextLines());

    public static void Answer(EmueraEngine engine, long? number = null, string? text = null)
    {
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: number, StringValue: text));
    }
}
