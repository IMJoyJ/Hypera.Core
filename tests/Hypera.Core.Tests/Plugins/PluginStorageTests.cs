using Hypera.Plugins;
using Hypera.Runtime;
using Xunit;
using static Hypera.Tests.Plugins.TaskTestKit;

namespace Hypera.Tests.Plugins;

public sealed class PluginStorageTests : IDisposable
{
    private const string Header = "#HPR_INSTR GO()\n";
    private const string Script = "@MAIN\nGO\n";
    private const string Stores = "\"capabilities\":{\"storage\":true}";

    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private HyperaGameHost Going(string body, IPluginStorage? storage, string script = Script, string fields = Stores) => Play(
        script, Header, new() { Storage = storage }, [_kit.Plugin("store.one", "@GO\n" + body, ["GO()=GO"], fields: fields)]);

    [Fact]
    public void WhatIsStored_IsFoundListedAndDeleted()
    {
        const string body = """
            HPR_STORE_LOAD "a"
            PRINTFORML {RESULT} <%RESULTS%>
            HPR_STORE_SAVE "a", "one"
            PRINTFORML {RESULT} <%RESULTS%>
            HPR_STORE_SAVE "a", "two"
            HPR_STORE_SAVE "ab", ""
            HPR_STORE_SAVE "b", "x"
            HPR_STORE_LOAD "a"
            PRINTFORML {RESULT} <%RESULTS%>
            HPR_STORE_LOAD "ab"
            PRINTFORML {RESULT} <%RESULTS%>
            HPR_STORE_LIST "a"
            PRINTFORML {RESULT} %RESULTS:0% %RESULTS:1%
            HPR_STORE_LIST
            PRINTFORML {RESULT} %RESULTS:0% %RESULTS:1% %RESULTS:2%
            HPR_STORE_DELETE "a"
            HPR_STORE_DELETE "a"
            PRINTFORML {RESULT}
            HPR_STORE_LIST "a"
            PRINTFORML {RESULT} %RESULTS:0%

            """;
        var storage = new TestStorage();
        using HyperaGameHost host = Going(body, storage);
        Assert.Equal("0 <>\n1 <>\n1 <two>\n1 <>\n2 a ab\n3 a ab b\n1\n1 ab", Finish(host));
        Assert.All(storage.Texts.Keys, static key => Assert.StartsWith("store.one/", key, StringComparison.Ordinal));
        Assert.Empty(host.Engine.GetTasks());
    }

    [Fact]
    public void TwoPluginsWithTheSameState_ShareTheirStorage_AndNobodyElseDoes()
    {
        const string header = "#HPR_INSTR GO()\n#HPR_INSTR SEE()\n#HPR_INSTR PEEK()\n";
        PluginPackage[] plugins =
        [
            _kit.Plugin("store.one", "@GO\nHPR_STORE_SAVE \"a\", \"one\"\n", ["GO()=GO"], fields: Stores),
            _kit.Plugin("store.patch", "@SEE\nHPR_STORE_LOAD \"a\"\nPRINTFORML {RESULT} %RESULTS%\n", ["SEE()=SEE"], fields: Stores + ",\"state\":\"store.one\""),
            _kit.Plugin("store.two", "@PEEK\nHPR_STORE_LOAD \"a\"\nPRINTFORML {RESULT} %RESULTS%\n", ["PEEK()=PEEK"], fields: Stores),
        ];
        using HyperaGameHost host = Play("@MAIN\nGO\nSEE\nPEEK\n", header, new() { Storage = new TestStorage() }, plugins);
        Assert.Equal("1 one\n0 ", Finish(host));
    }

    [Theory]
    [InlineData("none", "\"a\"", -2)]
    [InlineData("", "\"\"", -1)]
    [InlineData("", "\"a\" * 200", -1)]
    [InlineData("", "UNICODE(10)", -1)]
    public void StorageThatIsNotGiven_AndBadKeys_GiveAStateAndAText(string why, string key, int state)
    {
        using HyperaGameHost host = Going(
            $"HPR_STORE_LOAD {key}\nPRINTFORML {{RESULT}} {{STRLENS(RESULTS) > 5}}\n", why == "none" ? null : new TestStorage());
        Assert.Equal(EngineStepStatus.Completed, StepToStop(host.Engine));
        Assert.Equal($"{state} 1", Lines(host.Engine));
    }

    [Fact]
    public void AStorageThatFails_GivesItsKind_AndTheScriptGoesOn()
    {
        var gate = new TaskCompletionSource();
        gate.SetException(new IOException("C:\\Users\\somebody\\secret.db is locked"));
        using HyperaGameHost host = Going(
            "HPR_STORE_SAVE \"a\", \"b\"\nPRINTFORML {RESULT} %RESULTS%\n", new TestStorage { Gate = gate.Task });
        string output = Finish(host);
        Assert.StartsWith("-1 ", output, StringComparison.Ordinal);
        Assert.DoesNotContain("somebody", output, StringComparison.Ordinal);
    }

    [Fact]
    public void WritesRunInTheirOrder_AlsoWhenThePlayerUndoesOrLoadsMeanwhile()
    {
        var storage = new TestStorage();
        var gate = new TaskCompletionSource();
        using HyperaGameHost host = Going(
            "INPUT\nHPR_STORE_SAVE \"a\", TOSTR(RESULT)\nINPUT\n", storage, "@MAIN\nGO\n");
        StepToStop(host.Engine);
        storage.Gate = gate.Task;
        Answer(host.Engine, 1);
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
        Assert.True(host.Engine.TryUndo());
        Answer(host.Engine, 2);
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
        gate.SetResult();
        Assert.Equal(EngineStepStatus.WaitingInput, StepOverWaits(host.Engine));
        Assert.Equal("2", storage.Texts["store.one/a"]);
        Assert.Equal(["save store.one/a", "save store.one/a"], storage.Calls);
    }

    [Fact]
    public void ASaveStateInsideAStorageCall_AsksAgainWhenItIsLoaded()
    {
        var storage = new TestStorage();
        storage.Texts["store.one/a"] = "kept";
        const string body = "HPR_STORE_LOAD \"a\"\nPRINTFORML {RESULT} %RESULTS%\n";
        byte[] saved;
        var gate = new TaskCompletionSource();
        storage.Gate = gate.Task;
        using (HyperaGameHost host = Going(body, storage))
        {
            Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
            saved = host.Engine.ExportSaveState();
        }

        gate.SetResult();
        using HyperaGameHost other = Going(body, storage);
        Assert.True(other.Engine.ImportSaveState(saved).Succeeded);
        Assert.Equal("1 kept", Finish(other));
    }

    [Fact]
    public void TheSameCallInALoop_AsksEachTime()
    {
        var storage = new TestStorage();
        using HyperaGameHost host = Going("REPEAT 3\nHPR_STORE_LOAD \"a\"\nREND\nPRINTFORML {RESULT}\n", storage);
        Assert.Equal("0", Finish(host));
        Assert.Equal(3, storage.Calls.Count);
    }
}
