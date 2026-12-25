using System.Diagnostics.CodeAnalysis;

namespace Hypera.Runtime;

/// <summary>
/// Where <see cref="HyperaGameHost"/> keeps compiled games between starts. A key is a lower-case hexadecimal
/// SHA-256. Either method may throw; the game then loads as it does without a cache.
/// </summary>
public interface ICompileCache
{
    bool TryRead(string key, [NotNullWhen(true)] out byte[]? bytes);

    void Write(string key, byte[] bytes);
}

/// <summary>An <see cref="ICompileCache"/> with one file per key. It never deletes old entries.</summary>
public sealed class DirectoryCompileCache : ICompileCache
{
    private readonly string _directory;

    public DirectoryCompileCache(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
    }

    public bool TryRead(string key, [NotNullWhen(true)] out byte[]? bytes)
    {
        string path = PathOf(key);
        bytes = File.Exists(path) ? File.ReadAllBytes(path) : null;
        return bytes is not null;
    }

    public void Write(string key, byte[] bytes)
    {
        string path = PathOf(key);
        Directory.CreateDirectory(_directory);
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private string PathOf(string key) => Path.Combine(_directory, key + ".hycc");
}
