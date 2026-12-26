using System.Collections.Immutable;
using Hypera.Plugins;

namespace Hypera.Runtime.Determinism;

/// <summary>
/// Identifies which host-driven skip signal was queried across the nondeterministic boundary.
/// </summary>
public enum BoundarySkipKind : byte
{
    MouseSkip = 0,
    MessageSkip = 1,
    MessageOrMouseSkip = 2,
}

/// <summary>
/// Unified architectural boundary through which every script-visible nondeterministic input
/// enters an <see cref="EmueraEngine"/> instance (wall-clock time, unseeded RNG seeds,
/// live <c>System.Random</c> draws, host skip/mouse/key/window/memory queries, and future
/// Phase C async/network responses).
/// </summary>
public interface INondeterministicBoundary
{
    /// <summary>Underlying time provider for live reads.</summary>
    ITimeProvider TimeProvider { get; }

    /// <summary>
    /// When <see langword="true"/>, <c>UseNewRandom</c> (<see cref="System.Random"/>) draws are
    /// intercepted for deterministic recording/replay across runtime versions and keyframe seeks.
    /// Zero-overhead <see langword="false"/> in default unrecorded runs and in <c>SFMT-19937</c> mode.
    /// </summary>
    bool InterceptsNewRandomDraws { get; }

    /// <summary>Reads local wall-clock time for <c>GETTIME</c>, <c>GETTIMES</c>, <c>GETMILLISECOND</c>, <c>GETSECOND</c>, and <c>OUTPUTLOG</c>.</summary>
    DateTime ReadLocalNow();

    /// <summary>The local time that the save screen and the automatic save put into <c>SAVEDATA_TEXT</c>.</summary>
    DateTime ReadSaveTime() => ReadLocalNow();

    /// <summary>Reads UTC Unix epoch milliseconds for host or internal UTC timestamps.</summary>
    long ReadUnixTimeMilliseconds();

    /// <summary>Reads UTC Unix epoch seconds for host or internal UTC timestamps.</summary>
    long ReadUnixTimeSeconds();

    /// <summary>Generates the next monotonic <c>DataTable</c> row ID for <c>DT_ROW_ADD</c>.</summary>
    long ReadDataTableRowId(long lastRowId);

    /// <summary>Provides the initial RNG seed when creating an engine without an explicit seed.</summary>
    long ReadInitialRandomSeed();

    /// <summary>Provides a seed when a script invokes <c>RANDOMIZE</c> with zero arguments.</summary>
    long ReadUnseededRandomizeSeed();

    /// <summary>
    /// Attempts to supply a recorded <c>System.Random</c> draw during replay.
    /// Returns <see langword="false"/> when live sampling should proceed.
    /// </summary>
    bool TryReplayNewRandomDraw(out long value);

    /// <summary>Records a live <c>System.Random</c> draw when <see cref="InterceptsNewRandomDraws"/> is enabled.</summary>
    void RecordNewRandomDraw(long value);

    /// <summary>Reads managed memory usage in bytes for <c>GETMEMORYUSAGE</c>.</summary>
    long ReadMemoryUsageBytes();

    /// <summary>Reads host window focus state for <c>ISACTIVE</c>.</summary>
    bool ReadWindowActive(bool liveValue);

    /// <summary>Reads host-controlled skip state (<c>MOUSESKIP</c>, <c>MESSKIP</c>, or <c>skipWithDefault</c>).</summary>
    bool ReadSkipFlag(BoundarySkipKind kind, bool liveValue);

    /// <summary>Reads host virtual-key state for <c>GETKEY</c> and <c>GETKEYTRIGGERED</c>.</summary>
    bool ReadKeyState(int virtualKeyCode, bool isTriggeredQuery, bool liveValue);

    /// <summary>Reads whether an audio channel is playing for <c>HPR_AUDIO_STATE</c> (0 = BGM, 1..10 = SE).</summary>
    bool ReadAudioPlaying(int channel, bool liveValue) => liveValue;

    /// <summary>Reads host pointer coordinate for <c>MOUSEX</c> / <c>MOUSEY</c>.</summary>
    int ReadMouseCoordinate(bool isY, int liveValue);

    /// <summary>Reads host elapsed animation milliseconds for <c>SPRITEGETCOLOR</c> and <c>GDRAWSPRITE</c>.</summary>
    long ReadElapsedAnimationMs(long liveValue);

    ImmutableArray<PluginTaskNews> ReadTaskNews(ImmutableArray<PluginTaskNews> arrived, bool isWaiting) => arrived;

    PluginWaitEnd ReadTaskWait(PluginWaitEnd liveValue) => liveValue;

    bool ReadTaskRequest(long taskId, string digest) => true;
}

/// <summary>
/// Default zero-allocation live implementation of <see cref="INondeterministicBoundary"/>.
/// </summary>
public sealed class SystemNondeterministicBoundary : INondeterministicBoundary
{
    public static SystemNondeterministicBoundary Default { get; } = new(SystemTimeProvider.Instance);

    private readonly long? _fixedInitialSeed;
    private readonly Func<long>? _unseededRandomizeProvider;

    public SystemNondeterministicBoundary(
        ITimeProvider? timeProvider = null,
        long? fixedInitialSeed = null,
        Func<long>? unseededRandomizeProvider = null)
    {
        TimeProvider = timeProvider ?? SystemTimeProvider.Instance;
        _fixedInitialSeed = fixedInitialSeed;
        _unseededRandomizeProvider = unseededRandomizeProvider;
    }

    public ITimeProvider TimeProvider { get; }

    public bool InterceptsNewRandomDraws => false;

    public DateTime ReadLocalNow() => TimeProvider.GetLocalNow();

    public long ReadUnixTimeMilliseconds() => TimeProvider.GetUtcNow().ToUnixTimeMilliseconds();

    public long ReadUnixTimeSeconds() => TimeProvider.GetUtcNow().ToUnixTimeSeconds();

    public long ReadDataTableRowId(long lastRowId)
    {
        long candidate = TimeProvider.GetUtcNow().Ticks;
        return candidate > lastRowId ? candidate : lastRowId + 1;
    }

    public long ReadInitialRandomSeed() => _fixedInitialSeed ?? Environment.TickCount64;

    public long ReadUnseededRandomizeSeed() =>
        _unseededRandomizeProvider is not null ? _unseededRandomizeProvider() : Environment.TickCount64;

    public bool TryReplayNewRandomDraw(out long value)
    {
        value = 0L;
        return false;
    }

    public void RecordNewRandomDraw(long value)
    {
    }

    public long ReadMemoryUsageBytes() => GC.GetTotalMemory(forceFullCollection: false);

    public bool ReadWindowActive(bool liveValue) => liveValue;

    public bool ReadAudioPlaying(int channel, bool liveValue) => liveValue;

    public bool ReadSkipFlag(BoundarySkipKind kind, bool liveValue) => liveValue;

    public bool ReadKeyState(int virtualKeyCode, bool isTriggeredQuery, bool liveValue) => liveValue;

    public int ReadMouseCoordinate(bool isY, int liveValue) => liveValue;

    public long ReadElapsedAnimationMs(long liveValue) => liveValue;
}
