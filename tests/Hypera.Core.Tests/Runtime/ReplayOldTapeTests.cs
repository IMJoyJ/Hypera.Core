using System.Buffers.Binary;
using System.Text;
using Hypera.Persistence.Replay;
using Hypera.Runtime;
using Hypera.Runtime.Replay;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Runtime;

public sealed class ReplayOldTapeTests
{
    private const string Script = "@EVENTFIRST\nPRINTL one\nINPUT\n";

    private static ReplayTape Recorded()
    {
        using HyperaGameHost host = Game(Script, seed: 7);
        using var recorder = new ReplayRecorder(host.Engine);
        host.Engine.StartSystemFlow();
        host.Engine.Step(100_000);
        host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: 0));
        host.Engine.Step(100_000);
        return recorder.BuildTape();
    }

    /// <summary>The tape as a file of the given format, recorded from another compilation of the game.</summary>
    private static ReplayTape AsFormat(ReplayTape tape, ushort format)
    {
        byte[] file = ReplayCodec.Serialize(new ReplayTape(
            tape.Header with { ModuleFingerprint = "0123456789abcdef" }, tape.InitialSnapshotBytes, tape.Events, tape.Keyframes));
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(4), format);
        Assert.True(ReplayCodec.TryDeserialize(file, out ReplayTape? read, out _, out string? error), error);
        return read!;
    }

    private static ReplayRunResult Play(ReplayTape tape, string script)
    {
        using HyperaGameHost host = Game(script, seed: 7);
        using var player = new ReplayPlayer(host.Engine, tape);
        return player.RunToEnd();
    }

    [Theory]
    [InlineData(1, "{\"compilerOptions\":{}}", null)]
    [InlineData(2, "{\"compilerOptions\":{}}", null)]
    [InlineData(1, "{\"compilerOptions\":{},\"engineProtocolVersion\":\"4.2.0\"}", "4.2.0")]
    [InlineData(2, "{\"compilerOptions\":{},\"engineProtocolVersion\":\"4.2.0\"}", "4.2.0")]
    public void ATape_KeepsTheVersionItSays_AndIsGivenNone(int format, string header, string? version)
    {
        byte[] json = Encoding.UTF8.GetBytes(header);
        byte[] file = [.. "HREP"u8, (byte)format, 0, 0, 0, (byte)json.Length, 0, 0, 0, .. json];

        Assert.Equal(version, ReplayCodec.PeekHeader(file).EngineProtocolVersion);
    }

    [Fact]
    public void AHeaderBuiltByThisEngine_IsOfProtocolSix() =>
        Assert.Equal("6.0.0", new ReplayHeader().EngineProtocolVersion);

    [Fact]
    public void ATapeOfTheCurrentFormat_FromAnotherCompilation_IsRefusedInWords()
    {
        ReplayTape tape = AsFormat(Recorded(), ReplayHeader.CurrentFormatVersion);

        ReplayDivergence? refused = Play(tape, Script).Divergence;

        Assert.Equal(ReplayDivergenceKind.FingerprintMismatch, refused?.Kind);
        Assert.DoesNotContain("0123456789abcdef", refused!.Message);

        // A seek goes to a keyframe past the start, and is refused all the same.
        using HyperaGameHost host = Game(Script, seed: 7);
        using var player = new ReplayPlayer(host.Engine, tape);
        Assert.Equal(ReplayDivergenceKind.FingerprintMismatch, player.SeekToInputIndex(1).Divergence?.Kind);
    }

    [Fact]
    public void ATapeOfTheFormatBefore_ThatSaves_IsPlayedWithoutARecordedTime()
    {
        const string Saving = "@EVENTFIRST\nBEGIN SHOP\n@SHOW_SHOP\nPRINTFORML shop\n@USERSHOP\nSAVEGAME\n";
        ReplayTape tape;
        using (HyperaGameHost host = Game(Saving, seed: 7))
        {
            using var recorder = new ReplayRecorder(host.Engine, new ReplayRecordingOptions { CaptureStateDigests = false });
            host.Engine.StartSystemFlow();
            host.Engine.Step(100_000);
            foreach (long input in new long[] { 0, 150, 1 })
            {
                host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: input));
                host.Engine.Step(100_000);
            }

            tape = recorder.BuildTape();
        }

        // Format 1 did not record the time of a save.
        ReplayTape old = AsFormat(
            new ReplayTape(tape.Header, tape.InitialSnapshotBytes, [.. tape.Events.Where(static e => e.Kind != ReplayEventKind.LocalTime)], []),
            1);
        ReplayRunResult result = Play(old, Saving);

        Assert.Contains(tape.Events, static e => e.Kind == ReplayEventKind.LocalTime);
        Assert.True(result.Succeeded, result.Divergence?.Message);
    }

    [Fact]
    public void ATapeOfTheFormatBefore_IsPlayed_AndItsDigestsTellWhatChanged()
    {
        ReplayTape tape = AsFormat(Recorded(), 1);

        ReplayRunResult same = Play(tape, Script);
        ReplayDivergence? changed = Play(tape, "@EVENTFIRST\nPRINTL two\nINPUT\n").Divergence;

        Assert.True(same.Succeeded, same.Divergence?.Message);
        Assert.Contains(tape.Header.EngineProtocolVersion, changed?.Message);
        Assert.DoesNotContain(changed!.Actual!, changed.Message);
    }
}
