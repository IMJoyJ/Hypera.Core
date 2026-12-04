namespace Hypera.Persistence;

/// <summary>
/// Per-game multi-slot persistence abstraction for unified <c>.hss</c> save states.
/// Implementations enforce multi-game isolation by <c>gameKey</c> and support fast header-only slot listing.
/// </summary>
public interface ISaveStateSlotStore
{
    public const int DefaultSlotCount = 10;

    /// <summary>
    /// Lists metadata for slots <c>0 .. slotCount - 1</c> belonging to <paramref name="gameKey"/>.
    /// Implementations should use <see cref="SaveStateCodec.TryPeekMetadata(Stream, out SaveStateMetadata?, out SaveStateRestoreFailureReason, out string?, SaveStateReadOptions?)"/>
    /// to avoid decompressing full payloads.
    /// </summary>
    Task<IReadOnlyList<SaveStateSlotInfo>> ListSlotsAsync(
        string gameKey,
        int slotCount = DefaultSlotCount,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically writes serialized <c>.hss</c> bytes into <paramref name="slot"/> for <paramref name="gameKey"/>.
    /// </summary>
    Task SaveSlotAsync(
        string gameKey,
        int slot,
        ReadOnlyMemory<byte> hssBytes,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads raw <c>.hss</c> bytes from <paramref name="slot"/> for <paramref name="gameKey"/>,
    /// or returns <see langword="null"/> when the slot is empty.
    /// </summary>
    Task<byte[]?> LoadSlotAsync(
        string gameKey,
        int slot,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes <paramref name="slot"/> for <paramref name="gameKey"/> if present.
    /// Returns <see langword="true"/> when an existing slot was removed, or <see langword="false"/> if the slot was already empty.
    /// </summary>
    Task<bool> DeleteSlotAsync(
        string gameKey,
        int slot,
        CancellationToken cancellationToken = default);
}
