using Hypera.VirtualFs;

namespace Hypera.Runtime.Database;

/// <summary>
/// Read-only host environment context passed to <see cref="IDatabaseBackendFactory.Create"/>
/// when a script lazily initializes the database subsystem for an <see cref="EmueraEngine"/> instance.
/// </summary>
public sealed class DatabaseBackendContext
{
    public DatabaseBackendContext(
        IVirtualFileSystem fileSystem,
        IWritableUserStorage? writableStorage,
        WritableSaveDirectory? saveDirectory,
        bool ignoreCase)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        FileSystem = fileSystem;
        WritableStorage = writableStorage;
        SaveDirectory = saveDirectory ?? writableStorage as WritableSaveDirectory;
        IgnoreCase = ignoreCase;
    }

    /// <summary>Read-only virtual file system containing game assets (including optional pre-shipped database files).</summary>
    public IVirtualFileSystem FileSystem { get; }

    /// <summary>Optional pluggable writable storage (for example <see cref="InMemoryWritableStorage"/> for Web/IndexedDB or <see cref="WritableSaveDirectory"/>).</summary>
    public IWritableUserStorage? WritableStorage { get; }

    /// <summary>Optional physical sandboxed save directory when the host persists directly to local disk.</summary>
    public WritableSaveDirectory? SaveDirectory { get; }

    /// <summary>Whether connection aliases and identifiers should be compared case-insensitively.</summary>
    public bool IgnoreCase { get; }
}
