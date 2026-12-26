using System.Text;

namespace Hypera.Persistence;

/// <summary>
/// The numbers of the game that loads a save file, from which follows what the arrays of the file may
/// hold. Without a game only the floors apply. Tests lower the floors.
/// </summary>
internal sealed record SaveArrayLimits
{
    /// <summary>An array may have this many elements, whatever the game declares.</summary>
    public long ArrayFloor { get; init; } = 4_000_000;

    /// <summary>The arrays of a file may have this many elements together, whatever the game declares.</summary>
    public long FileFloor { get; init; } = 32_000_000;

    public long LargestArray { get; init; }

    /// <summary>The elements of all variables that are not a character's, together.</summary>
    public long GlobalElements { get; init; }

    public long CharacterElements { get; init; }
}

/// <summary>
/// What the arrays of one save file may hold together. Runs of zeros take next to no bytes, so the
/// size of the file says nothing about the arrays it declares.
/// </summary>
internal sealed class SaveArrayBudget(SaveArrayLimits limits)
{
    private readonly long _maxArray = Math.Clamp(limits.LargestArray, limits.ArrayFloor, int.MaxValue);
    private long _characters;
    private long _claimed;

    public long MaxArray => _maxArray;

    public void BeginCharacter() => _characters++;

    public void Claim(long d0, long d1 = 1, long d2 = 1)
    {
        // Twice what the game holds, for a save of an older version with larger arrays.
        long maxFile = Math.Max(limits.FileFloor, 2 * (limits.GlobalElements + _characters * limits.CharacterElements));

        // Each dimension is limited first, so the product cannot overflow.
        bool fits = d0 >= 0 && d0 <= _maxArray
            && d1 >= 0 && d1 <= _maxArray
            && d2 >= 0 && d2 <= _maxArray
            && d0 * d1 <= _maxArray
            && d0 * d1 * d2 <= _maxArray
            && (_claimed += d0 * d1 * d2) <= maxFile;
        if (!fits)
        {
            throw new InvalidDataException($"Save data declares too large an array: {d0}x{d1}x{d2}.");
        }
    }
}

internal sealed class SaveBinaryReader(Stream input, Encoding encoding, bool leaveOpen, SaveArrayLimits limits) : BinaryReader(input, encoding, leaveOpen)
{
    public SaveArrayBudget Arrays { get; } = new(limits);
}

internal sealed class SaveTextReader(string text, SaveArrayLimits limits) : StringReader(text)
{
    public SaveArrayBudget Arrays { get; } = new(limits);
}
