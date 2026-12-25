using System.Collections.Immutable;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Localization;
using Hypera.Plugins;

namespace Hypera.Runtime;

internal static partial class VmBuiltinExecutor
{
    private const int MostHeaders = 1024;

    private static EngineStepStatus? ExecuteTaskInstruction(
        EmueraEngine engine, BuiltinInstructionKind kind, CallWindow w, VariableStore vars)
    {
        engine.RequirePlugin(kind.ToString());
        long id = w.GetInt(0);
        switch (kind)
        {
            case BuiltinInstructionKind.HPR_TASK_WAIT:
            {
                if (!engine.IsWaitOver([id], static t => t.HasEnded, w.GetInt(1, -1), w.GetInt(2) != 0, out PluginWaitEnd end))
                {
                    return EngineStepStatus.WaitingAsync;
                }

                SetResults(vars, (long)(engine.OwnTask(id)?.State ?? PluginTaskState.None), (long)end);
                return null;
            }

            case BuiltinInstructionKind.HPR_TASK_NEXT:
            {
                if (!engine.IsWaitOver([id], HasNext, w.GetInt(1, -1), w.GetInt(2) != 0, out PluginWaitEnd end))
                {
                    return EngineStepStatus.WaitingAsync;
                }

                PluginTask? task = engine.OwnTask(id);
                if (task?.Next is { News: { } news } piece)
                {
                    engine.Tasks.Set(task.Take(piece));
                    SetResults(vars, 1, 0);
                    SetResults(vars, news.Text, news.Name, news.EventId);
                }
                else
                {
                    SetResults(vars, 0, (long)end);
                    SetResults(vars, string.Empty, string.Empty, string.Empty);
                }

                return null;
            }

            case BuiltinInstructionKind.HPR_TASK_WAITANY:
            {
                var ids = ImmutableArray.CreateBuilder<long>();
                for (int i = 1; i < w.Count; i++)
                {
                    ids.Add(w.GetInt(i));
                }

                if (!engine.IsWaitOver(ids.ToImmutable(), HasNext, w.GetInt(0), canSkip: false, out PluginWaitEnd end))
                {
                    return EngineStepStatus.WaitingAsync;
                }

                SetResults(vars, ids.FirstOrDefault(i => engine.OwnTask(i) is { } task && HasNext(task)), (long)end);
                return null;
            }

            case BuiltinInstructionKind.HPR_TASK_CANCEL:
                if (engine.OwnTask(id) is { } canceled)
                {
                    engine.CancelTask(canceled);
                }

                return null;

            case BuiltinInstructionKind.HPR_HTTP_HEADER:
            {
                string name = w.GetStr(1).Trim();
                string value = w.GetStr(2);
                Prepare(engine, id, http => name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)
                    ? http with { ContentType = value }
                    : WithHeader(http, new(name, value)));
                return null;
            }

            case BuiltinInstructionKind.HPR_HTTP_SECRET:
            {
                var header = new PluginHeader(w.GetStr(1).Trim(), w.GetStr(2), w.GetStr(3));
                Prepare(engine, id, http => WithHeader(http, header));
                return null;
            }

            case BuiltinInstructionKind.HPR_HTTP_BODY:
            {
                string body = w.GetStr(1);
                string? type = w.HasArg(2) ? w.GetStr(2) : null;
                Prepare(engine, id, http => http with { Body = body, ContentType = type ?? http.ContentType });
                return null;
            }

            case BuiltinInstructionKind.HPR_HTTP_SEND:
            {
                long mode = w.GetInt(1);
                long milliseconds = w.GetInt(2);
                if (Prepare(engine, id, http => http with { Mode = (PluginAnswerMode)Math.Clamp(mode, -1, 99), Milliseconds = milliseconds }) is { } ready)
                {
                    engine.Send(ready);
                }

                return null;
            }

            case BuiltinInstructionKind.HPR_WS_SEND:
            {
                PluginSocketMessage message = MessageOf(w.GetStr(1), w.GetStr(2, "text"));
                if (engine.OwnTask(id) is { State: PluginTaskState.Running, Request: HttpRequest { IsSocket: true } } socket)
                {
                    engine.Post(socket, message);
                }

                return null;
            }

            case BuiltinInstructionKind.HPR_STORE_SAVE:
                return ExecuteStorage(engine, vars, PluginStorageOperation.Save, w.GetStr(0), w.GetStr(1));

            case BuiltinInstructionKind.HPR_STORE_LOAD:
                return ExecuteStorage(engine, vars, PluginStorageOperation.Load, w.GetStr(0));

            case BuiltinInstructionKind.HPR_STORE_DELETE:
                return ExecuteStorage(engine, vars, PluginStorageOperation.Delete, w.GetStr(0));

            default:
                return ExecuteStorage(engine, vars, PluginStorageOperation.List, w.GetStr(0));
        }
    }

    private static PluginSocketMessage MessageOf(string data, string kind) => kind.ToLowerInvariant() switch
    {
        "text" => new(Encoding.UTF8.GetBytes(data), IsText: true),
        "binary" when TextLibrary.TryFromBase64(data, out byte[] bytes) => new(bytes, IsText: false),
        "binary" => throw new ArgumentException(EngineText.Of("diag.runtime.message_base64")),
        _ => throw new ArgumentException(EngineText.Of("diag.runtime.message_kind", kind)),
    };

    private static EngineStepStatus? ExecuteStorage(
        EmueraEngine engine, VariableStore vars, PluginStorageOperation operation, string key, string text = "")
    {
        string plugin = engine.RunningPlugin!.Id;
        var request = new StorageRequest(operation, engine.RunningPlugin.State, key, text);
        PluginTask? task = engine.Tasks.All.Values.FirstOrDefault(
            t => t.PluginId == plugin && t.Request is StorageRequest sent && sent == request.WithoutBody);
        while (true)
        {
            if (task is null)
            {
                engine.RefuseWaitInSynchronousCall();
                task = engine.AddTask(request, operation.ToString());
                engine.Send(task);
            }

            if (!engine.IsWaitOver([task.Id], static t => t.HasEnded, milliseconds: -1, canSkip: false, out _))
            {
                return EngineStepStatus.WaitingAsync;
            }

            task = engine.Tasks.Find(task.Id)!;
            engine.Tasks.Forget(task.Id);
            if (task.State != PluginTaskState.Interrupted)
            {
                break;
            }

            task = null;
        }

        string[] pieces = [.. task.Pieces.Select(static p => p.News!.Text)];
        if (task.State != PluginTaskState.Done)
        {
            SetResults(vars, (long)task.State);
            SetResults(vars, task.Error);
        }
        else if (operation == PluginStorageOperation.List)
        {
            SetResults(vars, pieces.Length);
            SetResults(vars, pieces);
        }
        else
        {
            SetResults(vars, operation == PluginStorageOperation.Load ? pieces.Length : 1);
            SetResults(vars, pieces.FirstOrDefault() ?? string.Empty);
        }

        return null;
    }

    private static long EvalTaskInt(EmueraEngine engine, BuiltinMethodKind kind, CallWindow w)
    {
        PluginUnit plugin = engine.RequirePlugin(kind.ToString());
        return kind switch
        {
            BuiltinMethodKind.HPR_CFG_GET => engine.ReadConfigNumber(plugin, w.GetStr(0)),
            BuiltinMethodKind.HPR_HTTP => engine.AddTask(new HttpRequest(w.GetStr(0).Trim().ToUpperInvariant(), w.GetStr(1).Trim()), kind.ToString()).Id,
            BuiltinMethodKind.HPR_HTTP_STATUS => engine.LookAtTask(w.GetInt(0))?.Status ?? 0L,
            _ => (long)(engine.LookAtTask(w.GetInt(0))?.State ?? PluginTaskState.None),
        };
    }

    private static string EvalTaskStr(EmueraEngine engine, BuiltinMethodKind kind, CallWindow w)
    {
        PluginUnit plugin = engine.RequirePlugin(kind.ToString());
        if (kind == BuiltinMethodKind.HPR_CFG_GETS)
        {
            return engine.ReadConfigText(plugin, w.GetStr(0));
        }

        PluginTask? task = engine.LookAtTask(w.GetInt(0));
        return kind switch
        {
            _ when task is null => string.Empty,
            BuiltinMethodKind.HPR_HTTP_GETHEADER => PluginExchange.FindHeader(task.Headers, w.GetStr(1)),
            BuiltinMethodKind.HPR_TASK_TEXT => task.Text,
            _ => task.Error,
        };
    }

    private static bool HasNext(PluginTask task) => task.HasEnded || task.Next is not null;

    private static HttpRequest WithHeader(HttpRequest http, PluginHeader header) =>
        http.Headers.Length < MostHeaders ? http with { Headers = http.Headers.Add(header) } : http;

    private static PluginTask? Prepare(EmueraEngine engine, long id, Func<HttpRequest, HttpRequest> change)
    {
        if (engine.OwnTask(id) is not { State: PluginTaskState.NotSent, Request: HttpRequest http } task)
        {
            return null;
        }

        task = task with { Request = change(http) };
        engine.Tasks.Set(task);
        return task;
    }

    private static void SetResults(VariableStore vars, params ReadOnlySpan<long> values)
    {
        Span<long> results = vars.ResultSpan;
        values[..Math.Min(values.Length, results.Length)].CopyTo(results);
    }

    private static void SetResults(VariableStore vars, params ReadOnlySpan<string> values)
    {
        Span<string> results = vars.ResultsSpan;
        values[..Math.Min(values.Length, results.Length)].CopyTo(results);
    }
}
