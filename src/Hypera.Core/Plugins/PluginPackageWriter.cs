using Hypera.VirtualFs;

namespace Hypera.Plugins;

/// <summary>Writes a plugin as a single <c>.hpx</c> file: a <c>.hep</c> v2 container with deterministic bytes.</summary>
public static class PluginPackageWriter
{
    public static byte[] ToBytes(PluginPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        var options = new HepWriteOptions
        {
            BuiltAtUtc = DateTimeOffset.UnixEpoch,
            UseAutoDictionary = false,
        };
        using var output = new MemoryStream();
        HepPackageWriter.PackEntriesV2(
            [(PluginManifest.FileName, package.ManifestBytes), (PluginPackage.BytecodeFileName, package.Bytecode)],
            output,
            options,
            includesPrebuiltBytecode: true,
            prebuiltBytecodeVirtualPath: PluginPackage.BytecodeFileName);
        return output.ToArray();
    }

    /// <summary>
    /// Opens the plugin at <paramref name="sourcePath"/> and writes it to <paramref name="outputPath"/>.
    /// Nothing is written when the result has errors.
    /// </summary>
    public static PluginLoadResult Pack(string sourcePath, string outputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        PluginLoadResult result = PluginPackage.Open(sourcePath);
        if (result.Package is { } package)
        {
            string temporary = $"{outputPath}.tmp.{Guid.NewGuid():N}";
            try
            {
                File.WriteAllBytes(temporary, ToBytes(package));
                File.Move(temporary, outputPath, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        return result;
    }
}
