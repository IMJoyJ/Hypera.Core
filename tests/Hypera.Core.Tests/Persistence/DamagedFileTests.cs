using System.Buffers.Binary;
using Hypera.Persistence;
using Hypera.Persistence.Replay;
using Hypera.Rendering;
using Hypera.Tests.Plugins;
using Hypera.VirtualFs;
using Xunit;
using Hypera.Tests.Compiler;
using Hypera.Runtime;
using Hypera.Runtime.Replay;

namespace Hypera.Tests.Persistence;

/// <summary>A file of a few bytes must not make the engine reserve what the file only claims to hold.</summary>
public sealed class DamagedFileTests
{
    private const long Allowed = 16 * 1024 * 1024;

    // A .sav array is limited to 4,000,000 elements of 8 bytes, and zeros take almost no room in the file.
    private const long AllowedForSaveFile = 40 * 1024 * 1024;

    /// <summary>Writes a large number at every place of the file, where some are lengths and counts.</summary>
    private static void AtEveryOffset(byte[] original, int from, Action<byte[]> repair, Action<byte[]> read, long allowed = Allowed)
    {
        foreach (int claim in new[] { 3_999_999, 500_000_000, int.MaxValue })
        {
            for (int at = from; at + 4 <= original.Length; at++)
            {
                byte[] file = [.. original];
                BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(at), claim);
                repair(file);
                long before = GC.GetAllocatedBytesForCurrentThread();
                read(file);
                long used = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.True(used < allowed, $"{claim} at {at} of {file.Length}: {used} bytes");
            }
        }
    }

    private static HyperaGameHost Started()
    {
        HyperaGameHost host = LinkerTestKit.Game("@EVENTFIRST\nLOCAL = 3\nPRINTL a\nINPUT\nINPUT\n");
        host.Engine.StartSystemFlow();
        while (host.Engine.Status == EngineStepStatus.Running)
        {
            host.Engine.Step(100_000);
        }

        return host;
    }

    private const string SavingScript = """
        @MAIN
        FLAG:1 = 5
        SAVEDATA 0, "x"
        SAVEGLOBAL
        FLAG:1 = 77
        GLOBAL:0 = 88
        ADDVOIDCHARA
        INPUT
        """;

    [Theory]
    [InlineData(false, "xml")]
    [InlineData(false, "table")]
    [InlineData(true, "xml")]
    [InlineData(true, "table")]
    public void ASaveWhoseDocumentOrTableCannotBeBuilt_IsRefused_AndChangesNothing(bool global, string damage)
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", SavingScript);
        vfs.AddFile("CSV/VarExtS.csv", "SAVE_XMLS,sx\nSAVE_DTS,sd\nGLOBAL_XMLS,gx\nGLOBAL_DTS,gd\n");
        var storage = new InMemoryWritableStorage();
        using HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions { WritableStorage = storage });
        LinkerTestKit.Start(host);
        bool folder = host.Engine.Options.UseSaveFolder;
        string path = global ? storage.GetGlobalSaveVirtualPath(folder) : storage.GetSaveSlotVirtualPath(0, folder);
        EraSaveSnapshot snap = EraSaveSerializer.Load(storage.ReadAllBytes(path));
        if (damage == "xml")
        {
            snap.VarExtVariables[global ? "gx" : "sx"] = EraSaveValue.FromXml("<a");
        }
        else
        {
            var table = new EraDataTableSnapshot
            {
                Columns = [new EraDataColumnDefinition("id", "long"), new EraDataColumnDefinition("v", "string")],
            };
            table.Rows.Add([1L, "x"]);
            table.Rows.Add([1L, "y"]);
            snap.VarExtVariables[global ? "gd" : "sd"] = EraSaveValue.FromDataTable(table);
        }

        storage.WriteAllBytes(path, EraSaveSerializer.Save(snap, EraSaveFormat.Binary));
        string before = host.Engine.ComputeDeterministicStateDigestHex();

        Assert.False(global ? host.Engine.LoadGlobal() : host.Engine.LoadFromSlot(0));

        Assert.Equal(before, host.Engine.ComputeDeterministicStateDigestHex());
    }

    [Theory]
    [InlineData("status")]
    [InlineData("counter")]
    [InlineData("registers")]
    [InlineData("local")]
    [InlineData("locals")]
    public void ASaveState_WhoseFrameOrStatusNoEngineMakes_IsRefused_AndChangesNothing(string damage)
    {
        using HyperaGameHost host = LinkerTestKit.Game("@MAIN\n#DIM DYNAMIC DL, 8\nDL:2 = 3\nINPUT\nPRINTFORML {DL:5}\n@OTHER\nPRINTL b\nPRINTL c\n");
        LinkerTestKit.Start(host);
        using EngineSaveState taken = host.Engine.CaptureSaveState();
        EngineSaveStatePayload payload = taken.RequirePayload();
        using var state = new EngineSaveState(
            taken.Metadata,
            new EngineSaveStatePayload
            {
                Variables = payload.Variables,
                Characters = payload.Characters,
                CallStack =
                [
                    .. payload.CallStack.Select(f => damage switch
                    {
                        "counter" => f with { ProgramCounter = host.Engine.Module.Instructions.Length },
                        "registers" => f with { IntRegisters = [], StrRegisters = [] },
                        "local" => f with { LocalSlots = [.. f.LocalSlots.Select(l => l with { IntArray = [1] })] },
                        "locals" => f with { LocalSlots = [] },
                        _ => f,
                    }),
                ],
                EventStack = payload.EventStack,
                SystemFlow = payload.SystemFlow,
                Console = payload.Console,
                Graphics = payload.Graphics,
                Sprites = payload.Sprites,
                ObjectOwners = payload.ObjectOwners,
                Engine = damage == "status" ? payload.Engine with { Status = (EngineStepStatus)255 } : payload.Engine,
            });
        string before = host.Engine.ComputeDeterministicStateDigestHex();

        SaveStateRestoreResult result = host.Engine.ImportSaveState(SaveStateCodec.Serialize(state, 1));

        Assert.False(result.Succeeded);
        Assert.Equal(SaveStateRestoreFailureReason.CorruptPayload, result.FailureReason);
        Assert.Equal(before, host.Engine.ComputeDeterministicStateDigestHex());
    }

    [Fact]
    public void ASaveState_WhoseInputTargetIsNoRegister_TakesTheAnswerWithoutAnException()
    {
        using HyperaGameHost host = Started();
        host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: 0)); // a new game
        host.Engine.Step(100_000);
        using EngineSaveState taken = host.Engine.CaptureSaveState();
        EngineSaveStatePayload payload = taken.RequirePayload();
        using var state = new EngineSaveState(
            taken.Metadata,
            new EngineSaveStatePayload
            {
                Variables = payload.Variables,
                Characters = payload.Characters,
                CallStack = payload.CallStack,
                EventStack = payload.EventStack,
                SystemFlow = payload.SystemFlow,
                Console = payload.Console,
                Graphics = payload.Graphics,
                Sprites = payload.Sprites,
                ObjectOwners = payload.ObjectOwners,
                Engine = payload.Engine with
                {
                    PendingScriptInputMeta = payload.Engine.PendingScriptInputMeta! with { TargetRegister = -2 },
                },
            });

        Assert.True(host.Engine.ImportSaveState(SaveStateCodec.Serialize(state, 1)).Succeeded);
        host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: 1));
        host.Engine.Step(100_000);

        Assert.Null(host.Engine.FaultException);
    }

    [Theory]
    [InlineData(2, 1, 1, 0)] // starts behind its end
    [InlineData(-1, 1, 1, 0)]
    [InlineData(0, -1, 1, 0)]
    [InlineData(0, 3, 1, 0)] // ends behind the text
    [InlineData(0, 2, -1, 0)]
    [InlineData(0, 2, int.MaxValue, 0)]
    [InlineData(0, 2, 1, -1)] // the outline of the text printed next
    [InlineData(0, 2, 1, 17)]
    public void ASaveState_WithAnImpossibleTextEffect_IsRefused(int start, int end, int width, int nextWidth)
    {
        using HyperaGameHost host = Started();
        using EngineSaveState taken = host.Engine.CaptureSaveState();
        EngineSaveStatePayload payload = taken.RequirePayload();
        using var state = new EngineSaveState(
            taken.Metadata,
            new EngineSaveStatePayload
            {
                Variables = payload.Variables,
                Characters = payload.Characters,
                CallStack = payload.CallStack,
                EventStack = payload.EventStack,
                SystemFlow = payload.SystemFlow,
                Console = payload.Console with
                {
                    PendingHtml = "ab",
                    PendingEffects = [new HtmlEffectSpan(start, end, 0xFF0000FFu, width, 0u)],
                    TextOutlineWidth = nextWidth,
                },
                Graphics = payload.Graphics,
                Sprites = payload.Sprites,
                ObjectOwners = payload.ObjectOwners,
                Engine = payload.Engine,
            });

        SaveStateRestoreResult result = host.Engine.ImportSaveState(SaveStateCodec.Serialize(state, 1));

        Assert.False(result.Succeeded);
    }

    [Fact]
    public void ASaveState_ThatClaimsMoreThanItHolds_IsRefusedWithoutReservingIt()
    {
        using HyperaGameHost host = Started();
        byte[] state = host.Engine.ExportSaveState();

        // The same state without compression, so that damage can reach the counts inside it.
        int envelope = 12 + BinaryPrimitives.ReadInt32LittleEndian(state.AsSpan(8));
        int length = (int)BinaryPrimitives.ReadInt64LittleEndian(state.AsSpan(envelope));
        byte[] payload;
        using (var zstd = new ZstdSharp.DecompressionStream(new MemoryStream(state, envelope + 20, state.Length - envelope - 20)))
        {
            payload = new byte[length];
            zstd.ReadExactly(payload);
        }

        byte[] plain = [.. state.AsSpan(0, envelope + 20), .. payload];
        BinaryPrimitives.WriteUInt16LittleEndian(plain.AsSpan(6), 0);
        BinaryPrimitives.WriteInt64LittleEndian(plain.AsSpan(envelope + 12), length);
        void Sign(byte[] file) => BinaryPrimitives.WriteUInt32LittleEndian(
            file.AsSpan(envelope + 8), Crc32Helper.Compute(file.AsSpan(envelope + 20)));
        Sign(plain);
        Assert.True(SaveStateCodec.Deserialize(plain) is not null);

        static void Read(byte[] file)
        {
            try
            {
                SaveStateCodec.Deserialize(file);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or FormatException)
            {
            }
        }

        AtEveryOffset(plain, envelope + 20, Sign, Read);
        AtEveryOffset(state, 0, static _ => { }, file => Assert.NotNull(host.Engine.ImportSaveState(file)));
    }

    [Fact]
    public void AReplay_ThatClaimsMoreThanItHolds_IsAnAnswerWithoutReservingIt()
    {
        using HyperaGameHost host = Started();
        using var recorder = new ReplayRecorder(host.Engine);
        byte[] tape = ReplayCodec.Serialize(recorder.BuildTape());
        Assert.True(ReplayCodec.TryDeserialize(tape, out _, out _, out string? error), error);

        AtEveryOffset(tape, 0, static _ => { }, static file => ReplayCodec.TryDeserialize(file, out _, out _, out _));
    }

    [Theory]
    [InlineData(EraSaveFormat.Binary)]
    [InlineData(EraSaveFormat.GZipBinary)]
    [InlineData(EraSaveFormat.Text)]
    public void ASaveFile_WithTheLargestArray_IsRead(EraSaveFormat format)
    {
        var values = new long[4_000_000];
        values[^1] = 7;
        var snapshot = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(1, 1, "s", EraSaveFileType.Normal, EraSaveSerializer.CurrentBinaryVersion, format),
        };
        snapshot.Variables["A"] = EraSaveValue.FromIntArray(values);

        EraSaveSnapshot read = EraSaveSerializer.Load(EraSaveSerializer.Save(snapshot, format));

        Assert.Equal(7, read.Variables["A"].AsIntArray()[^1]);
    }

    [Theory]
    [InlineData(EraSaveFormat.Binary)]
    [InlineData(EraSaveFormat.GZipBinary)]
    [InlineData(EraSaveFormat.Text)]
    public void ASaveFile_ThatClaimsMoreThanItHolds_IsAnInvalidFileWithoutReservingIt(EraSaveFormat format)
    {
        var snapshot = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(1, 1, "s", EraSaveFileType.Normal, EraSaveSerializer.CurrentBinaryVersion, format),
        };
        snapshot.Variables["A"] = EraSaveValue.FromIntArray([1, 0, 3]);
        snapshot.Variables["B"] = EraSaveValue.FromStrArray(["x", "", "z"]);
        snapshot.Variables["C"] = EraSaveValue.FromIntArray2D(new long[2, 2] { { 1, 0 }, { 0, 1 } });
        byte[] file = EraSaveSerializer.Save(snapshot, format);

        static void Read(byte[] damaged)
        {
            try
            {
                EraSaveSerializer.Load(damaged);
            }
            catch (InvalidDataException)
            {
            }
        }

        if (format == EraSaveFormat.Text)
        {
            foreach (string claim in new[] { "IA:A:2000000000", "IA2:A:60000,60000", "IA2:A:-1,5", "IA2:A:5" })
            {
                byte[] text = System.Text.Encoding.UTF8.GetBytes($"1\n1\ns\n__EMUERA_1808_STRAT__\n{claim}\n");
                long before = GC.GetAllocatedBytesForCurrentThread();
                Read(text);
                Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < Allowed, claim);
            }
        }
        else
        {
            AtEveryOffset(file, 0, static _ => { }, Read, AllowedForSaveFile);
        }
    }
}
