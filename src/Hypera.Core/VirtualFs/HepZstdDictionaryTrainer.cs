using System.Text;
using Hypera.Bytecode;
using ZstdSharp.Unsafe;

namespace Hypera.VirtualFs;

/// <summary>
/// Safe managed wrapper around <c>ZstdSharp.Unsafe.Methods.ZDICT_trainFromBuffer</c> for training
/// per-game Zstd dictionaries (32–64 KiB) from small text/structured assets and optional bytecode symbols.
/// </summary>
public static class HepZstdDictionaryTrainer
{
    public const int MinDictionaryBytes = 32 * 1024;
    public const int MaxDictionaryBytes = 64 * 1024;
    private const int BytecodeChunkTargetBytes = 4096;
    private const int MaxBytecodeCorpusBytes = 256 * 1024;

    /// <summary>
    /// Attempts to train a Zstd dictionary from <paramref name="samples"/> using
    /// <c>ZDICT_trainFromBuffer</c> with pinned buffers and safe error handling.
    /// Returns <see langword="false"/> if the corpus is insufficient or training fails.
    /// </summary>
    public static bool TryTrainDictionary(
        IReadOnlyList<byte[]> samples,
        int targetCapacityBytes,
        out byte[] dictionary,
        out string? error)
    {
        dictionary = [];
        error = null;

        if (samples is null || samples.Count == 0)
        {
            error = "No training samples provided.";
            return false;
        }

        int nonEmptyCount = 0;
        long totalBytesLong = 0;
        for (int i = 0; i < samples.Count; i++)
        {
            byte[] s = samples[i];
            if (s is { Length: > 0 })
            {
                nonEmptyCount++;
                totalBytesLong += s.Length;
                if (totalBytesLong > int.MaxValue)
                {
                    error = "Combined training sample size exceeds maximum contiguous buffer size.";
                    return false;
                }
            }
        }

        if (nonEmptyCount == 0 || totalBytesLong == 0)
        {
            error = "All training samples were empty.";
            return false;
        }

        byte[] contiguous = new byte[(int)totalBytesLong];
        nuint[] sampleSizes = new nuint[nonEmptyCount];
        int writePos = 0;
        int sampleIdx = 0;
        for (int i = 0; i < samples.Count; i++)
        {
            byte[] s = samples[i];
            if (s is { Length: > 0 })
            {
                Buffer.BlockCopy(s, 0, contiguous, writePos, s.Length);
                writePos += s.Length;
                sampleSizes[sampleIdx++] = (nuint)s.Length;
            }
        }

        int requestedCapacity = Math.Clamp(targetCapacityBytes, MinDictionaryBytes, MaxDictionaryBytes);
        if (TryTrainPinned(contiguous, sampleSizes, requestedCapacity, out dictionary, out error))
        {
            return true;
        }

        if (requestedCapacity > MinDictionaryBytes)
        {
            return TryTrainPinned(contiguous, sampleSizes, MinDictionaryBytes, out dictionary, out error);
        }

        return false;
    }

    /// <summary>
    /// Extracts small UTF-8 symbol/string chunks from a compiled <see cref="BytecodeModule"/> to enrich
    /// Zstd dictionary training with game-specific Era identifiers and text fragments.
    /// </summary>
    internal static List<byte[]> ExtractBytecodeSymbolSamples(BytecodeModule module)
    {
        var chunks = new List<byte[]>();
        var sb = new StringBuilder(BytecodeChunkTargetBytes + 256);
        int totalEmittedBytes = 0;

        void FlushChunk()
        {
            if (sb.Length == 0)
            {
                return;
            }

            byte[] utf8 = Encoding.UTF8.GetBytes(sb.ToString());
            sb.Clear();
            if (utf8.Length > 0)
            {
                chunks.Add(utf8);
                totalEmittedBytes += utf8.Length;
            }
        }

        bool AppendToken(string? token)
        {
            if (totalEmittedBytes >= MaxBytecodeCorpusBytes)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                return true;
            }

            sb.Append(token).Append('\n');
            if (sb.Length >= BytecodeChunkTargetBytes)
            {
                FlushChunk();
            }

            return totalEmittedBytes < MaxBytecodeCorpusBytes;
        }

        for (int i = 0; i < module.StaticVariables.Length; i++)
        {
            if (!AppendToken(module.StaticVariables[i].Name))
            {
                break;
            }
        }

        for (int i = 0; i < module.Functions.Length; i++)
        {
            if (!AppendToken(module.Functions[i].Name))
            {
                break;
            }
        }

        for (int i = 0; i < module.StringConstants.Length; i++)
        {
            string s = module.StringConstants[i];
            if (s.Length <= 512 && !AppendToken(s))
            {
                break;
            }
        }

        FlushChunk();
        return chunks;
    }

    private static unsafe bool TryTrainPinned(
        byte[] samplesBuffer,
        nuint[] sampleSizes,
        int dictCapacity,
        out byte[] dictionary,
        out string? error)
    {
        dictionary = [];
        error = null;

        byte[] dictBuffer = new byte[dictCapacity];
        nuint trainedSize;

        fixed (byte* dictPtr = dictBuffer)
        fixed (byte* samplesPtr = samplesBuffer)
        fixed (nuint* sizesPtr = sampleSizes)
        {
            trainedSize = Methods.ZDICT_trainFromBuffer(
                dictPtr,
                (nuint)dictBuffer.Length,
                samplesPtr,
                sizesPtr,
                (uint)sampleSizes.Length);
        }

        if (Methods.ZDICT_isError(trainedSize))
        {
            error = Methods.ZDICT_getErrorName(trainedSize) ?? $"ZDICT_trainFromBuffer failed with code {trainedSize}.";
            return false;
        }

        if (trainedSize == 0 || trainedSize > (nuint)dictBuffer.Length)
        {
            error = $"ZDICT_trainFromBuffer returned invalid dictionary size {trainedSize}.";
            return false;
        }

        dictionary = dictBuffer.AsSpan(0, (int)trainedSize).ToArray();
        return true;
    }
}
