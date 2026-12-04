using System.Collections.Concurrent;

namespace Hypera.Persistence;

/// <summary>
/// Disk-backed <see cref="ISaveStateSlotStore"/> storing unified <c>.hss</c> save states under
/// <c>&lt;root&gt;/savestates/&lt;sanitizedGameKey&gt;/slot_{slot}.hss</c> with atomic temp-file replacement,
/// strict path confinement, multi-game isolation, and header-only fast metadata peeking.
/// </summary>
public sealed class DiskSaveStateSlotStore : ISaveStateSlotStore
{
    public const int DefaultMaxSlotCount = 100;

    private readonly string _rootFullPath;
    private readonly string _saveStatesRootFullPath;
    private readonly string _saveStatesRootWithSep;
    private readonly int _maxSlotCount;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _slotLocks;

    public DiskSaveStateSlotStore(string rootDirectory, int maxSlotCount = DefaultMaxSlotCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSlotCount);

        _rootFullPath = Path.GetFullPath(rootDirectory);
        _saveStatesRootFullPath = Path.GetFullPath(Path.Combine(_rootFullPath, "savestates"));
        _saveStatesRootWithSep = _saveStatesRootFullPath.EndsWith(Path.DirectorySeparatorChar)
            ? _saveStatesRootFullPath
            : _saveStatesRootFullPath + Path.DirectorySeparatorChar;
        _maxSlotCount = maxSlotCount;
        _slotLocks = new ConcurrentDictionary<string, SemaphoreSlim>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }

    public string RootDirectory => _rootFullPath;
    public string SaveStatesRootDirectory => _saveStatesRootFullPath;
    public int MaxSlotCount => _maxSlotCount;

    public async Task<IReadOnlyList<SaveStateSlotInfo>> ListSlotsAsync(
        string gameKey,
        int slotCount = ISaveStateSlotStore.DefaultSlotCount,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(slotCount);
        if (slotCount > _maxSlotCount)
        {
            throw new ArgumentOutOfRangeException(nameof(slotCount), slotCount, $"Slot count cannot exceed {_maxSlotCount}.");
        }

        string gameDir = ResolveConfinedGameDirectory(gameKey);
        var results = new SaveStateSlotInfo[slotCount];

        if (!Directory.Exists(gameDir))
        {
            for (int i = 0; i < slotCount; i++)
            {
                results[i] = new SaveStateSlotInfo(i, Exists: false);
            }

            return results;
        }

        for (int slot = 0; slot < slotCount; slot++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = ResolveConfinedSlotPath(gameDir, slot);
            SemaphoreSlim gate = GetSlotLock(path);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!File.Exists(path))
                {
                    results[slot] = new SaveStateSlotInfo(slot, Exists: false);
                    continue;
                }

                long fileLength = new FileInfo(path).Length;
                try
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096);
                    if (SaveStateCodec.TryPeekMetadata(fs, out SaveStateMetadata? meta, out _, out string? err) && meta is not null)
                    {
                        results[slot] = new SaveStateSlotInfo(slot, Exists: true, Metadata: meta, StoredBytes: fileLength);
                    }
                    else
                    {
                        results[slot] = new SaveStateSlotInfo(
                            slot,
                            Exists: true,
                            Metadata: null,
                            StoredBytes: fileLength,
                            IsCorrupt: true,
                            ErrorMessage: err ?? "Corrupt .hss metadata header.");
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    results[slot] = new SaveStateSlotInfo(
                        slot,
                        Exists: true,
                        Metadata: null,
                        StoredBytes: fileLength,
                        IsCorrupt: true,
                        ErrorMessage: ex.Message);
                }
            }
            finally
            {
                gate.Release();
            }
        }

        return results;
    }

    public async Task SaveSlotAsync(
        string gameKey,
        int slot,
        ReadOnlyMemory<byte> hssBytes,
        CancellationToken cancellationToken = default)
    {
        ValidateSlotIndex(slot);
        if (hssBytes.IsEmpty)
        {
            throw new ArgumentException("Save state payload cannot be empty.", nameof(hssBytes));
        }

        string gameDir = ResolveConfinedGameDirectory(gameKey);
        string targetPath = ResolveConfinedSlotPath(gameDir, slot);
        SemaphoreSlim gate = GetSlotLock(targetPath);

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(gameDir);
            string tempPath = Path.Combine(gameDir, $"slot_{slot}.{Guid.NewGuid():N}.tmp");
            EnsurePathStrictlyConfined(tempPath);

            try
            {
                await using (var fs = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 65536,
                    useAsync: true))
                {
                    await fs.WriteAsync(hssBytes, cancellationToken).ConfigureAwait(false);
                    await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                File.Move(tempPath, targetPath, overwrite: true);
            }
            catch
            {
                TryDeleteQuietly(tempPath);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<byte[]?> LoadSlotAsync(
        string gameKey,
        int slot,
        CancellationToken cancellationToken = default)
    {
        ValidateSlotIndex(slot);
        string gameDir = ResolveConfinedGameDirectory(gameKey);
        string targetPath = ResolveConfinedSlotPath(gameDir, slot);
        SemaphoreSlim gate = GetSlotLock(targetPath);

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(targetPath))
            {
                return null;
            }

            return await File.ReadAllBytesAsync(targetPath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<bool> DeleteSlotAsync(
        string gameKey,
        int slot,
        CancellationToken cancellationToken = default)
    {
        ValidateSlotIndex(slot);
        string gameDir = ResolveConfinedGameDirectory(gameKey);
        string targetPath = ResolveConfinedSlotPath(gameDir, slot);
        SemaphoreSlim gate = GetSlotLock(targetPath);

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(targetPath))
            {
                return false;
            }

            File.Delete(targetPath);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Resolves and returns the strictly confined full file path for <paramref name="gameKey"/> and <paramref name="slot"/>.
    /// </summary>
    public string GetSlotFilePath(string gameKey, int slot)
    {
        ValidateSlotIndex(slot);
        string gameDir = ResolveConfinedGameDirectory(gameKey);
        return ResolveConfinedSlotPath(gameDir, slot);
    }

    private void ValidateSlotIndex(int slot)
    {
        if ((uint)slot >= (uint)_maxSlotCount)
        {
            throw new ArgumentOutOfRangeException(nameof(slot), slot, $"Slot index must be in [0..{_maxSlotCount - 1}].");
        }
    }

    private string ResolveConfinedGameDirectory(string gameKey)
    {
        string sanitized = SaveStateGameIdentity.SanitizeGameKeyForPath(gameKey);
        string combined = Path.GetFullPath(Path.Combine(_saveStatesRootFullPath, sanitized));
        EnsurePathStrictlyConfined(combined);
        return combined;
    }

    private string ResolveConfinedSlotPath(string confinedGameDir, int slot)
    {
        string combined = Path.GetFullPath(Path.Combine(confinedGameDir, $"slot_{slot}.hss"));
        EnsurePathStrictlyConfined(combined);
        return combined;
    }

    private void EnsurePathStrictlyConfined(string fullPath)
    {
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!fullPath.StartsWith(_saveStatesRootWithSep, cmp))
        {
            throw new UnauthorizedAccessException($"Save state path '{fullPath}' escapes root directory '{_saveStatesRootFullPath}'.");
        }
    }

    private SemaphoreSlim GetSlotLock(string path) =>
        _slotLocks.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
