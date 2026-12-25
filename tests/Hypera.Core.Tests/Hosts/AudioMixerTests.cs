using System.Buffers.Binary;
using Hypera.Audio;
using Hypera.Tests.Compiler;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Hosts;

public sealed class AudioMixerTests
{
    [Fact]
    public void ExistSound_ResolvesCaseInsensitiveSupportedFormatsInSoundDirectory()
    {
        string dir = CreateTempDir();
        try
        {
            string soundDir = Path.Combine(dir, "sound");
            Directory.CreateDirectory(soundDir);
            File.WriteAllBytes(Path.Combine(soundDir, "Click.WAV"), WavPcmDecoder.EncodeStereoPcm16Wav([0.5f, -0.5f]));
            File.WriteAllBytes(Path.Combine(soundDir, "Theme.ogg"), [0x4F, 0x67, 0x67, 0x53]);
            File.WriteAllBytes(Path.Combine(soundDir, "Voice.MP3"), [0x49, 0x44, 0x33]);
            File.WriteAllBytes(Path.Combine(soundDir, "Lossless.flac"), [0x66, 0x4C, 0x61, 0x43]);
            File.WriteAllBytes(Path.Combine(soundDir, "Aac.m4a"), [0x00, 0x00, 0x00, 0x20]);
            File.WriteAllText(Path.Combine(soundDir, "readme.txt"), "not audio");

            using var vfs = new PhysicalDirectoryVfs(dir);
            using var mixer = new CrossPlatformAudioMixer(vfs);

            Assert.True(mixer.ExistSound("click.wav"));
            Assert.True(mixer.ExistSound("sound/CLICK.WAV"));
            Assert.True(mixer.ExistSound("theme"));
            Assert.True(mixer.ExistSound("voice.mp3"));
            Assert.True(mixer.ExistSound("lossless.FLAC"));
            Assert.True(mixer.ExistSound("aac.m4a"));
            Assert.False(mixer.ExistSound("readme.txt"));
            Assert.False(mixer.ExistSound("missing.wav"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2 }, AudioContainerFormat.Wav)]
    [InlineData(new byte[] { 0x4F, 0x67, 0x67, 0x53, 0 }, AudioContainerFormat.Ogg)]
    [InlineData(new byte[] { 0x66, 0x4C, 0x61, 0x43 }, AudioContainerFormat.Flac)]
    [InlineData(new byte[] { 0x49, 0x44, 0x33, 4 }, AudioContainerFormat.Mp3)]
    [InlineData(new byte[] { 0xFF, 0xFB, 0x90 }, AudioContainerFormat.Mp3)]
    [InlineData(new byte[] { 0xFF, 0xF3, 0x40 }, AudioContainerFormat.Mp3)]
    [InlineData(new byte[] { 0xFF, 0xF1, 0x50 }, AudioContainerFormat.M4a)]
    [InlineData(new byte[] { 0xFF, 0xF9, 0x50 }, AudioContainerFormat.M4a)]
    [InlineData(new byte[] { 0, 0, 0, 0x20, 0x66, 0x74, 0x79, 0x70, 0x4D }, AudioContainerFormat.M4a)]
    [InlineData(new byte[] { 0x7B, 0x22 }, AudioContainerFormat.Unknown)]
    [InlineData(new byte[] { 0xFF }, AudioContainerFormat.Unknown)]
    [InlineData(new byte[0], AudioContainerFormat.Unknown)]
    public void TheBeginningOfAFile_TellsItsFormat(byte[] data, AudioContainerFormat expected) =>
        Assert.Equal(expected, NullAudioBackend.DetectFormatFromData(data));

    [Fact]
    public void SoundData_PlaysOnceOnItsChannel_AndDataThatIsNoSoundStaysSilent()
    {
        using var mixer = new CrossPlatformAudioMixer();
        var failures = new List<string>();
        mixer.SoundLoadFailed += (_, failure) => failures.Add(failure.VirtualPath + " " + failure.Reason);
        float[] buffer = new float[4];

        mixer.PlaySoundEffect(3, WavPcmDecoder.EncodeStereoPcm16Wav([0.5f, 0.5f, 0.5f, 0.5f], 48_000), volume: 50);
        Assert.Equal(new AudioChannelSnapshot(true, null, 50, false), mixer.GetSoundEffectChannel(3));
        mixer.RenderInterleavedStereoF32(buffer);
        Assert.InRange(buffer[0], 0.2f, 0.3f);
        mixer.RenderInterleavedStereoF32(buffer);
        Assert.False(mixer.GetSoundEffectChannel(3).IsPlaying);
        Assert.Empty(failures);

        mixer.PlaySoundEffect(3, "{\"error\":1}"u8.ToArray());
        Assert.False(mixer.GetSoundEffectChannel(3).IsPlaying);
        Assert.StartsWith("(11 bytes) ", Assert.Single(failures), StringComparison.Ordinal);
        Assert.Throws<ArgumentOutOfRangeException>(() => mixer.PlaySoundEffect(10, new byte[4]));
    }

    [Fact]
    public void UnlockedVfsLoading_AllowsImmediateFileDeletionWhilePlaying()
    {
        string dir = CreateTempDir();
        try
        {
            string soundDir = Path.Combine(dir, "sound");
            Directory.CreateDirectory(soundDir);
            string wavPath = Path.Combine(soundDir, "hit.wav");
            File.WriteAllBytes(wavPath, WavPcmDecoder.EncodeStereoPcm16Wav([0.5f, 0.5f, 0.5f, 0.5f], 48_000));

            using var vfs = new PhysicalDirectoryVfs(dir);
            using var mixer = new CrossPlatformAudioMixer(vfs);

            mixer.PlaySoundEffect(0, "hit.wav");
            mixer.PlayBgm("sound/hit.wav", loop: true);

            // Physical file must NOT be locked by the audio mixer
            File.Delete(wavPath);
            Assert.False(File.Exists(wavPath));

            float[] buffer = new float[4];
            mixer.RenderInterleavedStereoF32(buffer);
            Assert.True(buffer[0] > 0.5f);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SeRingAndBgmLoopAndWavMixing_RespectIndependentVolumesAndSink()
    {
        string dir = CreateTempDir();
        try
        {
            string soundDir = Path.Combine(dir, "sound");
            Directory.CreateDirectory(soundDir);

            // 2-frame SE clip (+0.5) and 2-frame BGM clip (+0.25)
            File.WriteAllBytes(Path.Combine(soundDir, "se.wav"), WavPcmDecoder.EncodeStereoPcm16Wav([0.5f, 0.5f, 0.5f, 0.5f], 48_000));
            File.WriteAllBytes(Path.Combine(soundDir, "bgm.wav"), WavPcmDecoder.EncodeStereoPcm16Wav([0.25f, 0.25f, 0.25f, 0.25f], 48_000));

            using var sink = new HeadlessMemoryAudioOutputSink(48_000, 2, capacityFrames: 256);
            using var vfs = new PhysicalDirectoryVfs(dir);
            using var mixer = new CrossPlatformAudioMixer(vfs, 48_000, sink);

            // Fill all 10 SE ring slots (0..9), then verify 11th overwrites slot 0 (oldest)
            for (int i = 0; i < IAudioBackend.SoundEffectChannelCount; i++)
            {
                int slot = mixer.PlaySoundEffectRing("se.wav", volume: 100, loop: false);
                Assert.Equal(i, slot);
            }

            int wrappedSlot = mixer.PlaySoundEffectRing("se.wav", volume: 100, loop: false);
            Assert.Equal(0, wrappedSlot);

            mixer.StopAllSoundEffects();
            mixer.PlaySoundEffect(0, "se.wav", volume: 50, loop: false);
            mixer.PlayBgm("bgm.wav", volume: 80, loop: true);
            mixer.SoundEffectMasterVolume = 100;
            mixer.MasterVolume = 100;

            // Pump 4 frames: frames 0..1 include SE (0.5 * 0.5 = 0.25) + BGM (0.25 * 0.8 = 0.20) = 0.45
            // frames 2..3 SE has finished, BGM loops cleanly = 0.20
            mixer.PumpToSink(4);

            Assert.Equal(4, sink.TotalFramesWritten);
            float[] samples = sink.SnapshotRecentSamples(8);
            Assert.Equal(8, samples.Length);
            Assert.InRange(samples[0], 0.43f, 0.47f);
            Assert.InRange(samples[4], 0.18f, 0.22f);
            Assert.False(mixer.GetSoundEffectChannel(0).IsPlaying);
            Assert.True(mixer.GetBgmChannel().IsPlaying);

            // Adjusting SoundEffectMasterVolume does not affect BGM volume
            mixer.SoundEffectMasterVolume = 0;
            mixer.RenderInterleavedStereoF32(samples.AsSpan(0, 4));
            Assert.InRange(samples[0], 0.18f, 0.22f);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("gone.wav")]
    [InlineData("broken.wav")]
    [InlineData("voice.mp3")]
    [InlineData("empty.wav")]
    public void OneShotThatCannotBePlayed_IsOverAtOnce_AndALoopStaysUntilStopped(string file)
    {
        string dir = CreateTempDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "broken.wav"), "not a wave file");
            File.WriteAllBytes(Path.Combine(dir, "voice.mp3"), [0xFF, 0xFB, 0x90, 0x00]);
            File.WriteAllBytes(Path.Combine(dir, "empty.wav"), WavPcmDecoder.EncodeStereoPcm16Wav([], 1000));

            using var vfs = new PhysicalDirectoryVfs(dir);
            using var mixer = new CrossPlatformAudioMixer(vfs, sampleRate: 1000);

            mixer.PlaySoundEffect(0, file);
            mixer.PlaySoundEffect(1, file, loop: true);
            mixer.PlayBgm(file, loop: true);

            Assert.False(mixer.GetSoundEffectChannel(0).IsPlaying);
            Assert.True(mixer.GetSoundEffectChannel(1).IsPlaying);
            Assert.True(mixer.GetBgmChannel().IsPlaying);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void WithoutAnOutputDevice_OneShotsAreOverAndLoopsStay()
    {
        string dir = CreateTempDir();
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "tone.wav"), WavPcmDecoder.EncodeStereoPcm16Wav(new float[200], 1000));
            using var vfs = new PhysicalDirectoryVfs(dir);
            using var mixer = new CrossPlatformAudioMixer(vfs, sampleRate: 1000);
            mixer.PlaySoundEffect(0, "tone.wav");
            mixer.PlaySoundEffect(1, "tone.wav", loop: true);

            mixer.HasOutputDevice = false;
            mixer.PlaySoundEffect(2, "tone.wav");

            Assert.False(mixer.GetSoundEffectChannel(0).IsPlaying);
            Assert.True(mixer.GetSoundEffectChannel(1).IsPlaying);
            Assert.False(mixer.GetSoundEffectChannel(2).IsPlaying);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Fade_RampsTheMixedSamplesFromTheCurrentLevelToTheTarget(bool bgm)
    {
        string dir = CreateTempDir();
        try
        {
            float[] tone = new float[200];
            Array.Fill(tone, 0.5f);
            File.WriteAllBytes(Path.Combine(dir, "tone.wav"), WavPcmDecoder.EncodeStereoPcm16Wav(tone, 1000));

            using var vfs = new PhysicalDirectoryVfs(dir);
            using var mixer = new CrossPlatformAudioMixer(vfs, sampleRate: 1000);
            if (bgm)
            {
                mixer.PlayBgm("tone.wav", volume: 100, loop: true);
            }
            else
            {
                mixer.PlaySoundEffect(3, "tone.wav", volume: 100, loop: true);
            }

            void Fade(int volume, int durationMs)
            {
                if (bgm)
                {
                    mixer.FadeBgmVolume(volume, durationMs);
                }
                else
                {
                    mixer.FadeSoundEffectVolume(3, volume, durationMs);
                }
            }

            float Next(int frames)
            {
                float[] buffer = new float[frames * 2];
                mixer.RenderInterleavedStereoF32(buffer);
                return buffer[^2];
            }

            Fade(0, 100);
            Assert.Equal(0, bgm ? mixer.GetBgmChannel().Volume : mixer.GetSoundEffectChannel(3).Volume);
            Assert.Equal(0.25f, Next(51), 0.01f);

            // A second fade starts where the first one is, not at its target.
            Fade(100, 100);
            Assert.Equal(0.37f, Next(51), 0.01f);
            Assert.Equal(0.5f, Next(60), 0.01f);

            Fade(20, 0);
            Assert.Equal(0.1f, Next(1), 0.01f);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void WavPcmDecoder_DecodesMonoFloatAndResamplesToTargetRate()
    {
        // Build a 2-frame mono IEEE-float 24kHz WAV (+0.5f, +0.5f)
        byte[] wav = new byte[44 + 8];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), (uint)(36 + 8));
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16, 4), 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20, 2), 3); // IEEE float
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22, 2), 1); // mono
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24, 4), 24_000u);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(28, 4), 24_000u * 4);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34, 2), 32);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40, 4), 8u);
        BinaryPrimitives.WriteSingleLittleEndian(wav.AsSpan(44, 4), 0.5f);
        BinaryPrimitives.WriteSingleLittleEndian(wav.AsSpan(48, 4), 0.5f);

        var decoder = new WavPcmDecoder();
        DecodedAudioClip clip = decoder.Decode(wav, targetSampleRate: 48_000);

        Assert.Equal(48_000, clip.SampleRate);
        Assert.Equal(4, clip.FrameCount); // 2 frames @ 24kHz resampled to 4 frames @ 48kHz
        Assert.InRange(clip.InterleavedStereoSamples[0], 0.49f, 0.51f);
        Assert.InRange(clip.InterleavedStereoSamples[1], 0.49f, 0.51f);
    }

    [Theory]
    [InlineData("attak.wav", "not found")]
    [InlineData("sound/broken.wav", "RIFF")]
    [InlineData("sound/theme.ogg", "No decoder")]
    [InlineData("sound/readme.txt", "Unknown audio container")]
    public void ASoundThatCannotBePlayedIsReportedOncePerPath(string path, string reason)
    {
        var vfs = new CompilerMemoryVfs()
            .AddFile("sound/broken.wav", "not a wave file, and long enough for a header to be read from it")
            .AddFile("sound/theme.ogg", "OggS")
            .AddFile("sound/readme.txt", "not audio");
        using var mixer = new CrossPlatformAudioMixer(vfs);
        var reports = new List<SoundLoadFailedEventArgs>();
        mixer.SoundLoadFailed += (_, e) => reports.Add(e);

        mixer.PlaySoundEffect(0, path);
        mixer.PlaySoundEffectRing(path);
        mixer.PlayBgm(path);

        SoundLoadFailedEventArgs report = Assert.Single(reports);
        Assert.Equal(path, report.VirtualPath, ignoreCase: true);
        Assert.Contains(reason, report.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MixerChannelOperations_AreThreadSafeAcrossConcurrentTasks()
    {
        string dir = CreateTempDir();
        try
        {
            string soundDir = Path.Combine(dir, "sound");
            Directory.CreateDirectory(soundDir);
            File.WriteAllBytes(Path.Combine(soundDir, "beep.wav"), WavPcmDecoder.EncodeStereoPcm16Wav([0.2f, 0.2f, 0.2f, 0.2f], 48_000));

            using var vfs = new PhysicalDirectoryVfs(dir);
            using var mixer = new CrossPlatformAudioMixer(vfs);

            Task[] tasks = Enumerable.Range(0, 8).Select(t => Task.Run(() =>
            {
                float[] buf = new float[64];
                for (int i = 0; i < 25; i++)
                {
                    int slot = (t + i) % IAudioBackend.SoundEffectChannelCount;
                    mixer.PlaySoundEffect(slot, "beep.wav", volume: (i * 10) % 101);
                    mixer.SetSoundEffectVolume(slot, 75);
                    if (i % 5 == 0)
                    {
                        mixer.PlayBgm("beep.wav", volume: 60, loop: true);
                    }

                    mixer.RenderInterleavedStereoF32(buf);
                }
            })).ToArray();

            await Task.WhenAll(tasks);
            Assert.True(mixer.GetBgmChannel().IsPlaying);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string CreateTempDir()
    {
        string path = Path.Combine(Path.GetTempPath(), $"hypera_audio_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
