using Hypera.VirtualFs;

namespace Hypera.Audio;

public sealed class SoundLoadFailedEventArgs(string virtualPath, string reason) : EventArgs
{
    public string VirtualPath { get; } = virtualPath;
    public string Reason { get; } = reason;
}

/// <summary>
/// Software float32 stereo mixer engine managing 10 SE channels (with ring-buffer auto allocation)
/// plus 1 looping BGM channel, independent 0..100 volume controls, and a pluggable <see cref="IAudioOutputSink"/>.
/// </summary>
public sealed class MixingAudioEngine : IDisposable
{
    private sealed class ActiveVoice
    {
        public bool IsPlaying;
        public string? VirtualPath;
        public int Volume = IAudioBackend.MaxVolume;
        public bool IsLooping;
        public DecodedAudioClip? Clip;
        public int FrameCursor;
        public long SequenceId;

        // A running fade goes linearly from FadeFrom to Volume over FadeFrames output frames.
        public float FadeFrom;
        public long FadeFrames;
        public long FadePosition;

        public float Level => FadePosition < FadeFrames
            ? FadeFrom + ((Volume - FadeFrom) * (FadePosition / (float)FadeFrames))
            : Volume;

        public void SetVolume(int volume)
        {
            Volume = NullAudioBackend.ClampVolume(volume);
            FadeFrames = 0;
            FadePosition = 0;
        }
    }

    private readonly IVirtualFileSystem? _vfs;
    private readonly IAudioOutputSink _outputSink;
    private readonly bool _ownsSink;
    private readonly List<IAudioStreamDecoder> _decoders;
    private readonly Lock _sync = new();
    private readonly ActiveVoice[] _seVoices = new ActiveVoice[IAudioBackend.SoundEffectChannelCount];
    private readonly ActiveVoice _bgmVoice = new();

    private const int MaxReportedPaths = 1024;
    private readonly HashSet<string> _reportedPaths = new(StringComparer.OrdinalIgnoreCase);

    private int _masterVolume = IAudioBackend.MaxVolume;
    private int _soundEffectMasterVolume = IAudioBackend.MaxVolume;
    private long _nextSequenceId;
    private int _ringCursor;
    private bool _hasOutputDevice = true;
    private bool _disposed;

    public MixingAudioEngine(
        IVirtualFileSystem? vfs = null,
        int sampleRate = 48_000,
        IAudioOutputSink? outputSink = null,
        IEnumerable<IAudioStreamDecoder>? extraDecoders = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        _vfs = vfs;
        SampleRate = sampleRate;
        _ownsSink = outputSink is null;
        _outputSink = outputSink ?? new HeadlessMemoryAudioOutputSink(sampleRate, channels: 2);
        _decoders = [new WavPcmDecoder()];
        if (extraDecoders is not null)
        {
            _decoders.AddRange(extraDecoders);
        }

        for (int i = 0; i < _seVoices.Length; i++)
        {
            _seVoices[i] = new ActiveVoice();
        }
    }

    /// <summary>
    /// Raised on the thread that asked for the sound, once per path, when it cannot be found or decoded. The script
    /// goes on without it.
    /// </summary>
    public event EventHandler<SoundLoadFailedEventArgs>? SoundLoadFailed;

    public int SampleRate { get; }
    public IAudioOutputSink OutputSink => _outputSink;

    public int MasterVolume
    {
        get { lock (_sync) { return _masterVolume; } }
        set { lock (_sync) { _masterVolume = NullAudioBackend.ClampVolume(value); } }
    }

    public int SoundEffectMasterVolume
    {
        get { lock (_sync) { return _soundEffectMasterVolume; } }
        set { lock (_sync) { _soundEffectMasterVolume = NullAudioBackend.ClampVolume(value); } }
    }

    /// <summary>
    /// The host sets this to false when nothing pulls samples from the mixer, for example on a machine without an
    /// audio device. A sound that does not loop then ends at once, so that no script waits for it.
    /// </summary>
    public bool HasOutputDevice
    {
        get { lock (_sync) { return _hasOutputDevice; } }
        set
        {
            lock (_sync)
            {
                _hasOutputDevice = value;
                if (!value)
                {
                    foreach (ActiveVoice voice in _seVoices.Append(_bgmVoice))
                    {
                        if (!voice.IsLooping)
                        {
                            End(voice);
                        }
                    }
                }
            }
        }
    }

    public bool ExistSound(string? virtualPathOrName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_vfs is null)
        {
            return false;
        }

        return SoundAssetResolver.ExistSound(_vfs, virtualPathOrName);
    }

    public void PlaySoundEffect(int channelIndex, string virtualPath, int volume = IAudioBackend.MaxVolume, bool loop = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateChannel(channelIndex);
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);

        (string resolvedPath, DecodedAudioClip? clip) = LoadClipIfPossible(virtualPath);

        lock (_sync)
        {
            ActiveVoice voice = _seVoices[channelIndex];
            Start(voice, resolvedPath, clip, volume, loop);
        }
    }

    public void PlaySoundEffect(int channelIndex, ReadOnlyMemory<byte> audio, int volume = IAudioBackend.MaxVolume)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateChannel(channelIndex);

        DecodedAudioClip? clip = Decode($"({audio.Length} bytes)", NullAudioBackend.DetectFormatFromData(audio.Span), audio.ToArray);

        lock (_sync)
        {
            Start(_seVoices[channelIndex], null, clip, volume, loop: false);
        }
    }

    /// <summary>
    /// Allocates an SE slot using a 10-slot ring policy (prefers the next idle slot from the ring cursor;
    /// if all 10 slots are busy, steals the oldest active slot) and starts playback.
    /// </summary>
    public int PlaySoundEffectRing(string virtualPath, int volume = IAudioBackend.MaxVolume, bool loop = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);

        (string resolvedPath, DecodedAudioClip? clip) = LoadClipIfPossible(virtualPath);

        lock (_sync)
        {
            int chosenSlot = -1;
            for (int offset = 0; offset < _seVoices.Length; offset++)
            {
                int candidate = (_ringCursor + offset) % _seVoices.Length;
                if (!_seVoices[candidate].IsPlaying)
                {
                    chosenSlot = candidate;
                    break;
                }
            }

            if (chosenSlot < 0)
            {
                chosenSlot = 0;
                long oldestSeq = _seVoices[0].SequenceId;
                for (int i = 1; i < _seVoices.Length; i++)
                {
                    if (_seVoices[i].SequenceId < oldestSeq)
                    {
                        oldestSeq = _seVoices[i].SequenceId;
                        chosenSlot = i;
                    }
                }
            }

            _ringCursor = (chosenSlot + 1) % _seVoices.Length;

            ActiveVoice voice = _seVoices[chosenSlot];
            Start(voice, resolvedPath, clip, volume, loop);
            return chosenSlot;
        }
    }

    public void StopSoundEffect(int channelIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateChannel(channelIndex);

        lock (_sync)
        {
            ActiveVoice voice = _seVoices[channelIndex];
            voice.IsPlaying = false;
            voice.VirtualPath = null;
            voice.IsLooping = false;
            voice.Clip = null;
            voice.FrameCursor = 0;
        }
    }

    public void StopAllSoundEffects()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_sync)
        {
            for (int i = 0; i < _seVoices.Length; i++)
            {
                ActiveVoice voice = _seVoices[i];
                voice.IsPlaying = false;
                voice.VirtualPath = null;
                voice.IsLooping = false;
                voice.Clip = null;
                voice.FrameCursor = 0;
            }
        }
    }

    public void SetSoundEffectVolume(int channelIndex, int volume)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateChannel(channelIndex);

        lock (_sync)
        {
            _seVoices[channelIndex].SetVolume(volume);
        }
    }

    /// <summary>
    /// Ramps a sound-effect channel from the level it has now to <paramref name="volume"/>. The ramp advances
    /// with the mixed samples, and the channel snapshot reports the target at once.
    /// </summary>
    public void FadeSoundEffectVolume(int channelIndex, int volume, int durationMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateChannel(channelIndex);

        lock (_sync)
        {
            StartFade(_seVoices[channelIndex], volume, durationMs);
        }
    }

    public AudioChannelSnapshot GetSoundEffectChannel(int channelIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateChannel(channelIndex);

        lock (_sync)
        {
            ActiveVoice v = _seVoices[channelIndex];
            return new AudioChannelSnapshot(v.IsPlaying, v.VirtualPath, v.Volume, v.IsLooping);
        }
    }

    public void PlayBgm(string virtualPath, int volume = IAudioBackend.MaxVolume, bool loop = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);

        (string resolvedPath, DecodedAudioClip? clip) = LoadClipIfPossible(virtualPath);

        lock (_sync)
        {
            Start(_bgmVoice, resolvedPath, clip, volume, loop);
        }
    }

    public void StopBgm()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_sync)
        {
            _bgmVoice.IsPlaying = false;
            _bgmVoice.VirtualPath = null;
            _bgmVoice.IsLooping = false;
            _bgmVoice.Clip = null;
            _bgmVoice.FrameCursor = 0;
        }
    }

    public void SetBgmVolume(int volume)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_sync)
        {
            _bgmVoice.SetVolume(volume);
        }
    }

    /// <summary>Same as <see cref="FadeSoundEffectVolume"/> for the BGM channel.</summary>
    public void FadeBgmVolume(int volume, int durationMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_sync)
        {
            StartFade(_bgmVoice, volume, durationMs);
        }
    }

    public AudioChannelSnapshot GetBgmChannel()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_sync)
        {
            return new AudioChannelSnapshot(_bgmVoice.IsPlaying, _bgmVoice.VirtualPath, _bgmVoice.Volume, _bgmVoice.IsLooping);
        }
    }

    public void MixFloat32Interleaved(Span<float> outputBuffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        outputBuffer.Clear();
        int frameCount = outputBuffer.Length / 2;
        if (frameCount <= 0)
        {
            return;
        }

        lock (_sync)
        {
            float masterGain = _masterVolume / 100f;
            float seMasterGain = _soundEffectMasterVolume / 100f;

            for (int i = 0; i < _seVoices.Length; i++)
            {
                MixVoice(_seVoices[i], outputBuffer, frameCount, masterGain * seMasterGain);
            }

            MixVoice(_bgmVoice, outputBuffer, frameCount, masterGain);
        }

        for (int i = 0; i < outputBuffer.Length; i++)
        {
            outputBuffer[i] = Math.Clamp(outputBuffer[i], -1f, 1f);
        }
    }

    /// <summary>
    /// Mixes <paramref name="frameCount"/> stereo frames and pushes them into <see cref="OutputSink"/>.
    /// </summary>
    public void PumpToSink(int frameCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameCount);

        float[] temp = new float[frameCount * 2];
        MixFloat32Interleaved(temp);
        _outputSink.WriteFloat32Interleaved(temp);
    }

    private void Start(ActiveVoice voice, string? path, DecodedAudioClip? clip, int volume, bool loop)
    {
        voice.IsPlaying = true;
        voice.VirtualPath = path;
        voice.SetVolume(volume);
        voice.IsLooping = loop;
        voice.Clip = clip;
        voice.FrameCursor = 0;
        voice.SequenceId = ++_nextSequenceId;

        // A looping sound plays until it is stopped, even when nobody can hear it.
        if (!loop && (!_hasOutputDevice || clip is null || clip.FrameCount == 0))
        {
            End(voice);
        }
    }

    private static void End(ActiveVoice voice)
    {
        voice.IsPlaying = false;
        voice.VirtualPath = null;
        voice.Clip = null;
        voice.FrameCursor = 0;
    }

    private void StartFade(ActiveVoice voice, int volume, int durationMs)
    {
        float from = voice.Level;
        voice.SetVolume(volume);
        voice.FadeFrom = from;
        voice.FadeFrames = Math.Max(0L, durationMs) * SampleRate / 1000L;
    }

    private static void MixVoice(ActiveVoice voice, Span<float> destination, int frameCount, float groupGain)
    {
        if (!voice.IsPlaying || voice.Clip is null || voice.Clip.FrameCount == 0)
        {
            // Fades keep time on channels that produce no samples here, such as a format without a decoder.
            voice.FadePosition = Math.Min(voice.FadeFrames, voice.FadePosition + frameCount);
            return;
        }

        float gain = groupGain * (voice.Volume / 100f);
        float[] samples = voice.Clip.InterleavedStereoSamples;
        int totalFrames = voice.Clip.FrameCount;

        for (int frame = 0; frame < frameCount; frame++)
        {
            if (voice.FrameCursor >= totalFrames)
            {
                if (voice.IsLooping)
                {
                    voice.FrameCursor = 0;
                }
                else
                {
                    End(voice);
                    break;
                }
            }

            if (voice.FadePosition < voice.FadeFrames)
            {
                gain = groupGain * (voice.Level / 100f);
                voice.FadePosition++;
            }
            else if (voice.FadeFrames > 0)
            {
                gain = groupGain * (voice.Volume / 100f);
            }

            if (gain > 0f)
            {
                int srcIdx = voice.FrameCursor * 2;
                int dstIdx = frame * 2;
                destination[dstIdx] += samples[srcIdx] * gain;
                destination[dstIdx + 1] += samples[srcIdx + 1] * gain;
            }

            voice.FrameCursor++;
        }

        if (voice.IsPlaying && voice.FrameCursor >= totalFrames)
        {
            if (voice.IsLooping)
            {
                voice.FrameCursor %= totalFrames;
            }
            else
            {
                End(voice);
            }
        }
    }

    private (string ResolvedPath, DecodedAudioClip? Clip) LoadClipIfPossible(string virtualPath)
    {
        string normalized = VfsPathNormalizer.Normalize(virtualPath);
        if (_vfs is null)
        {
            return (normalized, null);
        }

        string resolvedPath;
        if (_vfs.FileExists(normalized))
        {
            resolvedPath = normalized;
        }
        else if (!SoundAssetResolver.TryResolveSoundPath(_vfs, normalized, out resolvedPath))
        {
            ReportLoadFailure(normalized, "Audio asset not found in VFS.");
            return (normalized, null);
        }

        return (
            resolvedPath,
            Decode(resolvedPath, NullAudioBackend.DetectFormatFromPath(resolvedPath), () => SoundAssetResolver.ReadUnlockedBytes(_vfs, resolvedPath)));
    }

    private DecodedAudioClip? Decode(string name, AudioContainerFormat format, Func<byte[]> read)
    {
        // A file that cannot be played (unknown container, no decoder, damaged data) gives no clip. It must not
        // stop the script.
        string reason = "Unknown audio container.";
        if (format != AudioContainerFormat.Unknown)
        {
            reason = $"No decoder accepts this {format} data.";
            try
            {
                byte[] unlockedBytes = read();
                foreach (IAudioStreamDecoder decoder in _decoders)
                {
                    if (decoder.CanDecode(format, unlockedBytes))
                    {
                        return decoder.Decode(unlockedBytes, SampleRate);
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                reason = ex.Message;
            }
        }

        ReportLoadFailure(name, reason);
        return null;
    }

    private void ReportLoadFailure(string path, string reason)
    {
        EventHandler<SoundLoadFailedEventArgs>? handler = SoundLoadFailed;
        if (handler is null)
        {
            return;
        }

        lock (_sync)
        {
            if (_reportedPaths.Count >= MaxReportedPaths || !_reportedPaths.Add(path))
            {
                return;
            }
        }

        handler(this, new SoundLoadFailedEventArgs(path, reason));
    }

    private static void ValidateChannel(int channelIndex)
    {
        if ((uint)channelIndex >= IAudioBackend.SoundEffectChannelCount)
        {
            throw new ArgumentOutOfRangeException(nameof(channelIndex), channelIndex, "SE channel index must be 0..9.");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        StopAllSoundEffects();
        StopBgm();
        if (_ownsSink)
        {
            _outputSink.Dispose();
        }

        _disposed = true;
    }
}
