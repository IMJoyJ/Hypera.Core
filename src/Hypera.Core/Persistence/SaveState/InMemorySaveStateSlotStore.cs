using System.Collections.Concurrent;

namespace Hypera.Persistence;

/// <summary>
/// Thread-safe, per-game in-memory <see cref="ISaveStateSlotStore"/> for unit tests, headless CLI sessions, and MCP hosts.
/// </summary>
public sealed class InMemorySaveStateSlotStore : ISaveStateSlotStore
{
    public const int DefaultMaxSlotCount = 100;

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<int, byte[]>> _games =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly int _maxSlotCount;

    public InMemorySaveStateSlotStore(int maxSlotCount = DefaultMaxSlotCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSlotCount);
        _maxSlotCount = maxSlotCount;
    }

    public int MaxSlotCount => _maxSlotCount;

    public Task<IReadOnlyList<SaveStateSlotInfo>> ListSlotsAsync(
        string gameKey,
        int slotCount = ISaveStateSlotStore.DefaultSlotCount,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(slotCount);
        if (slotCount > _maxSlotCount)
        {
            throw new ArgumentOutOfRangeException(nameof(slotCount), slotCount, $"Slot count cannot exceed {_maxSlotCount}.");
        }

        string key = SaveStateGameIdentity.SanitizeGameKeyForPath(gameKey);
        _games.TryGetValue(key, out ConcurrentDictionary<int, byte[]>? slots);

        var results = new SaveStateSlotInfo[slotCount];
        for (int slot = 0; slot < slotCount; slot++)
        {
            if (slots is null || !slots.TryGetValue(slot, out byte[]? bytes))
            {
                results[slot] = new SaveStateSlotInfo(slot, Exists: false);
                continue;
            }

            if (SaveStateCodec.TryPeekMetadata(bytes, out SaveStateMetadata? meta, out _, out string? err) && meta is not null)
            {
                results[slot] = new SaveStateSlotInfo(slot, Exists: true, Metadata: meta, StoredBytes: bytes.Length);
            }
            else
            {
                results[slot] = new SaveStateSlotInfo(
                    slot,
                    Exists: true,
                    Metadata: null,
                    StoredBytes: bytes.Length,
                    IsCorrupt: true,
                    ErrorMessage: err ?? "Corrupt .hss metadata header.");
            }
        }

        return Task.FromResult<IReadOnlyList<SaveStateSlotInfo>>(results);
    }

    public Task SaveSlotAsync(
        string gameKey,
        int slot,
        ReadOnlyMemory<byte> hssBytes,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateSlotIndex(slot);
        if (hssBytes.IsEmpty)
        {
            throw new ArgumentException("Save state payload cannot be empty.", nameof(hssBytes));
        }

        string key = SaveStateGameIdentity.SanitizeGameKeyForPath(gameKey);
        ConcurrentDictionary<int, byte[]> slots = _games.GetOrAdd(key, static _ => new ConcurrentDictionary<int, byte[]>());
        slots[slot] = hssBytes.ToArray();
        return Task.CompletedTask;
    }

    public Task<byte[]?> LoadSlotAsync(
        string gameKey,
        int slot,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateSlotIndex(slot);
        string key = SaveStateGameIdentity.SanitizeGameKeyForPath(gameKey);
        if (_games.TryGetValue(key, out ConcurrentDictionary<int, byte[]>? slots) &&
            slots.TryGetValue(slot, out byte[]? bytes))
        {
            return Task.FromResult<byte[]?>([.. bytes]);
        }

        return Task.FromResult<byte[]?>(null);
    }

    public Task<bool> DeleteSlotAsync(
        string gameKey,
        int slot,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateSlotIndex(slot);
        string key = SaveStateGameIdentity.SanitizeGameKeyForPath(gameKey);
        if (_games.TryGetValue(key, out ConcurrentDictionary<int, byte[]>? slots))
        {
            return Task.FromResult(slots.TryRemove(slot, out _));
        }

        return Task.FromResult(false);
    }

    public void Clear() => _games.Clear();

    private void ValidateSlotIndex(int slot)
    {
        if ((uint)slot >= (uint)_maxSlotCount)
        {
            throw new ArgumentOutOfRangeException(nameof(slot), slot, $"Slot index must be in [0..{_maxSlotCount - 1}].");
        }
    }
}
