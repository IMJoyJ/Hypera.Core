using System.Globalization;
using Hypera.Audio;
using Hypera.Compiler;
using Hypera.Localization;
using Hypera.Rendering;

namespace Hypera.Runtime;

internal static partial class VmBuiltinExecutor
{
    private static void ExecuteEffectInstruction(EmueraEngine engine, BuiltinInstructionKind kind, CallWindow w)
    {
        VirtualConsoleBuffer console = engine.ConsoleBuffer;
        string name = kind.ToString();
        switch (kind)
        {
            case BuiltinInstructionKind.HPR_OVERLAY:
                console.SetOverlay(
                    (uint)Ranged(name, w, 0, 0, 0xFFFFFF),
                    (byte)Ranged(name, w, 1, 0, 255),
                    (int)Ranged(name, w, 2, 0, int.MaxValue),
                    engine.ElapsedAnimationMs);
                if (!engine.HostDrivesAnimationClock)
                {
                    console.EndOverlayMove(engine.ElapsedAnimationMs);
                }

                break;

            case BuiltinInstructionKind.HPR_TEXT_OUTLINE:
                console.SetTextOutline(
                    (uint)Ranged(name, w, 0, 0, 0xFFFFFF),
                    (int)Ranged(name, w, 1, 0, VirtualConsoleBuffer.MaxTextOutlineWidth));
                break;

            case BuiltinInstructionKind.HPR_TEXT_BGCOLOR:
                console.SetTextBackground((uint)Ranged(name, w, 0, 0, 0xFFFFFF), (byte)Ranged(name, w, 1, 0, 255));
                break;

            case BuiltinInstructionKind.HPR_LAYER_TRANSFORM:
                console.SetBackgroundImageTransform(
                    (int)Ranged(name, w, 0, int.MinValue, int.MaxValue),
                    (int)Ranged(name, w, 1, int.MinValue, int.MaxValue),
                    (int)Ranged(name, w, 2, int.MinValue, int.MaxValue),
                    (int)Ranged(name, w, 3, 0, 10000),
                    (int)Ranged(name, w, 4, int.MinValue, int.MaxValue),
                    (byte)Ranged(name, w, 5, 0, 255));
                break;

            case BuiltinInstructionKind.HPR_AUDIO_FADE:
            {
                int channel = (int)Ranged(name, w, 0, 0, IAudioBackend.SoundEffectChannelCount);
                int volume = (int)Ranged(name, w, 1, IAudioBackend.MinVolume, IAudioBackend.MaxVolume);
                int durationMs = (int)Ranged(name, w, 2, 0, int.MaxValue);
                if (channel == 0)
                {
                    engine.Audio.FadeBgmVolume(volume, durationMs);
                }
                else
                {
                    engine.Audio.FadeSoundEffectVolume(channel - 1, volume, durationMs);
                }

                break;
            }

            case BuiltinInstructionKind.HPR_AUDIO_PLAY:
                engine.Audio.PlaySoundEffect(
                    (int)Ranged(name, w, 0, 1, IAudioBackend.SoundEffectChannelCount) - 1, TextLibrary.TryFromBase64(w.GetStr(1), out byte[] sound) ? sound : []);
                break;
        }
    }

    /// <summary>Script channel 0 is the BGM and 1..10 are the sound-effect channels 0..9.</summary>
    private static long EvalAudioState(EmueraEngine engine, CallWindow w)
    {
        int channel = (int)Ranged(nameof(BuiltinMethodKind.HPR_AUDIO_STATE), w, 0, 0, IAudioBackend.SoundEffectChannelCount);
        AudioChannelSnapshot snapshot = channel == 0
            ? engine.Audio.GetBgmChannel()
            : engine.Audio.GetSoundEffectChannel(channel - 1);
        return engine.Boundary.ReadAudioPlaying(channel, snapshot.IsPlaying) ? 1L : 0L;
    }

    private static long Ranged(string name, CallWindow w, int index, long min, long max)
    {
        long value = w.GetInt(index);
        if (value >= min && value <= max)
        {
            return value;
        }

        throw new ArgumentOutOfRangeException(
            paramName: null,
            EngineText.Of("diag.runtime_argument_out_of_range", name, index + 1, min, max, value));
    }
}
