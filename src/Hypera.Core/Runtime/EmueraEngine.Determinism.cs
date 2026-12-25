using System.Globalization;
using Hypera.Runtime.Determinism;

namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    private INondeterministicBoundary _boundary = SystemNondeterministicBoundary.Default;

    /// <summary>
    /// Unified nondeterministic boundary governing all script-visible external time, unseeded RNG,
    /// and host-environment reads. Swap via <see cref="Replay.ReplayRecorder"/> or <see cref="Replay.ReplayPlayer"/>
    /// for deterministic recording and playback.
    /// </summary>
    public INondeterministicBoundary Boundary
    {
        get => _boundary;
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(value);
            _boundary = value;
            FastVariables?.BindBoundary(value);
        }
    }

    /// <summary>The initial RNG seed applied to this engine's <see cref="VariableStore"/>.</summary>
    public long InitialRandomSeed => FastVariables?.InitialRandomSeed ?? 0L;

    /// <summary>Most recently accepted user/system <see cref="InputRequest"/>, retained for crash repro export.</summary>
    public InputRequest? LastAcceptedInputRequest => _services.LastInput?.Request;

    /// <summary>Most recently accepted user/system <see cref="InputResponse"/>, retained for crash repro export.</summary>
    public InputResponse? LastAcceptedInput => _services.LastInput?.Response;

    /// <summary>True when the engine has not yet executed any call frame, input generation, or system flow phase.</summary>
    public bool IsAtCleanInitialState =>
        Status == EngineStepStatus.Running &&
        _callStack.Count == 0 &&
        _eventStack.Count == 0 &&
        _inputGeneration == 0 &&
        !SystemFlow.IsActive &&
        PendingInputRequest is null;

    /// <summary>Raised immediately after an <see cref="InputRequest"/> enters <see cref="EngineStepStatus.WaitingInput"/>.</summary>
    internal event Action<InputRequest>? InputRequested;

    /// <summary>Raised immediately after a valid <see cref="InputResponse"/> is accepted by <see cref="SubmitInput"/>.</summary>
    internal event Action<InputRequest, InputResponse>? InputAccepted;

    /// <summary>
    /// Computes a fast, allocation-light, deterministic 64-bit FNV-1a digest of observable execution state
    /// (status, input generation, call-stack PCs, console line count &amp; tail text, core built-in scalars,
    /// character roster size, and SFMT RNG state when <c>UseNewRandom == false</c>) for replay divergence verification.
    /// </summary>
    public ulong ComputeDeterministicStateDigest()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        const ulong offsetBasis = 14695981039346656037UL;
        ulong hash = offsetBasis;

        MixUInt64(ref hash, (ulong)Status);
        MixUInt64(ref hash, unchecked((ulong)_inputGeneration));
        MixUInt64(ref hash, unchecked((ulong)_buttonGeneration));
        MixUInt64(ref hash, (ulong)(PendingInputRequest is null ? 0 : (int)PendingInputRequest.Kind + 1));
        MixUInt64(ref hash, (ulong)(SystemFlow.IsActive ? (int)SystemFlow.CurrentPhase + 1 : 0));

        MixUInt64(ref hash, (ulong)_callStack.Count);
        for (int i = 0; i < _callStack.Count; i++)
        {
            CallFrame f = _callStack[i];
            MixUInt64(ref hash, unchecked((ulong)f.FunctionId));
            MixUInt64(ref hash, unchecked((ulong)f.ProgramCounter));
        }

        IReadOnlyList<string> consoleLines = ConsoleBuffer.GetAllPlainTextLines();
        MixUInt64(ref hash, (ulong)consoleLines.Count);
        int startLine = Math.Max(0, consoleLines.Count - 12);
        for (int i = startLine; i < consoleLines.Count; i++)
        {
            MixString(ref hash, consoleLines[i]);
        }

        if (FastVariables is { } vars)
        {
            MixUInt64(ref hash, unchecked((ulong)vars.Result));
            MixString(ref hash, vars.Results);
            MixUInt64(ref hash, unchecked((ulong)vars.Count));
            MixUInt64(ref hash, unchecked((ulong)vars.Target));
            MixUInt64(ref hash, unchecked((ulong)vars.Master));
            MixUInt64(ref hash, unchecked((ulong)ReadOptionalIntSlot(vars, vars.DaySlotId)));
            MixUInt64(ref hash, unchecked((ulong)ReadOptionalIntSlot(vars, vars.TimeSlotId)));
            MixUInt64(ref hash, unchecked((ulong)ReadOptionalIntSlot(vars, vars.MoneySlotId)));
            MixUInt64(ref hash, (ulong)(FastCharacters?.Count ?? 0));

            if (!vars.Random.UseNewRandom)
            {
                Span<long> randBuf = stackalloc long[SfmtRandom.RandDataLength];
                vars.Random.DumpRand(randBuf);
                for (int i = 0; i < randBuf.Length; i++)
                {
                    MixUInt64(ref hash, unchecked((ulong)randBuf[i]));
                }
            }
        }

        return hash;
    }

    public string ComputeDeterministicStateDigestHex() =>
        ComputeDeterministicStateDigest().ToString("x16", CultureInfo.InvariantCulture);

    private static long ReadOptionalIntSlot(VariableStore vars, int slotId) =>
        slotId >= 0 ? vars.GetInt0D(slotId) : 0L;

    private static void MixUInt64(ref ulong hash, ulong value)
    {
        const ulong prime = 1099511628211UL;
        for (int i = 0; i < 8; i++)
        {
            hash ^= (byte)(value & 0xFF);
            hash *= prime;
            value >>= 8;
        }
    }

    private static void MixString(ref ulong hash, string? text)
    {
        const ulong prime = 1099511628211UL;
        if (string.IsNullOrEmpty(text))
        {
            hash ^= 0xFF;
            hash *= prime;
            return;
        }

        MixUInt64(ref hash, (ulong)text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            hash ^= (byte)(c & 0xFF);
            hash *= prime;
            hash ^= (byte)((c >> 8) & 0xFF);
            hash *= prime;
        }
    }
}
