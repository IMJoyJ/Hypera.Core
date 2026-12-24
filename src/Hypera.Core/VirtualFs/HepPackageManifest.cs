using System.Text.Json;
using System.Text.Json.Serialization;
using Hypera.Bytecode;
using Hypera.Configuration;

namespace Hypera.VirtualFs;

/// <summary>
/// Metadata entry for a bundled <c>Plugins/*.dll</c> assembly recorded in <see cref="HepPackageManifest.Plugins"/>,
/// enabling hosts (such as CloudPortal) to audit plugins and SHA-512 hashes without decompressing payloads.
/// </summary>
public sealed record HepPluginManifestEntry(
    string Path,
    long Size,
    string Sha512);

/// <summary>
/// Summary of key compiler flags recorded in <see cref="HepPackageManifest.CompilerOptionsSummary"/>.
/// </summary>
public sealed record HepCompilerOptionsSummary
{
    public bool SkiaRealNumericProfile { get; init; }
    public bool UseNewRandom { get; init; }
    public string ReduceArgumentOnLoad { get; init; } = "NO";
    public bool IgnoreCase { get; init; } = true;
    public bool UseErd { get; init; } = true;
    public bool CompatiCallEvent { get; init; }
    public bool IncludeDotDirectories { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalFlags { get; set; }

    public static HepCompilerOptionsSummary FromCompilerOptions(CompilerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new HepCompilerOptionsSummary
        {
            SkiaRealNumericProfile = options.SkiaRealNumericProfile,
            UseNewRandom = options.UseNewRandom,
            ReduceArgumentOnLoad = options.ReduceArgumentOnLoad.ToString(),
            IgnoreCase = options.IgnoreCase,
            UseErd = options.UseERD,
            CompatiCallEvent = options.CompatiCallEvent,
            IncludeDotDirectories = options.IncludeDotDirectories,
        };
    }
}

/// <summary>
/// UTF-8 JSON manifest embedded at <see cref="HepHeaderV2.ManifestOffset"/> inside <c>.hep</c> v2 packages.
/// </summary>
public sealed record HepPackageManifest
{
    public const int CurrentSchemaVersion = 1;

    private static readonly HepPackageManifestJsonContext JsonContext = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        MaxDepth = 32,
    });

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string CoreVersion { get; init; } = ResolveDefaultCoreVersion();
    public int BytecodeFormatVersion { get; init; } = BytecodeModuleHeader.CurrentVersion;
    /// <summary>Recorded only when the builder gave a time, so that the same input gives the same file.</summary>
    public DateTimeOffset? BuiltAtUtc { get; init; }
    public string? Title { get; init; }
    public string? Author { get; init; }
    public string? GameVersion { get; init; }
    public long? GameCode { get; init; }
    public bool CompiledOnly { get; init; }
    public HepCompilerOptionsSummary? CompilerOptionsSummary { get; init; }
    public IReadOnlyList<HepPluginManifestEntry> Plugins { get; init; } = [];

    public static string ResolveDefaultCoreVersion()
    {
        Version? version = typeof(HepPackageManifest).Assembly.GetName().Version;
        return version is null ? "3.0.0" : version.ToString(3);
    }

    public byte[] ToUtf8JsonBytes() => JsonSerializer.SerializeToUtf8Bytes(this, JsonContext.HepPackageManifest);

    public static HepPackageManifest FromUtf8JsonBytes(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            HepPackageManifest? manifest = JsonSerializer.Deserialize(utf8Json, JsonContext.HepPackageManifest);
            if (manifest is null)
            {
                throw new InvalidDataException("Deserialized .hep v2 manifest JSON was null.");
            }

            if (manifest.SchemaVersion <= 0)
            {
                throw new InvalidDataException($"Invalid .hep v2 manifest schemaVersion: {manifest.SchemaVersion}.");
            }

            return manifest.Plugins is null ? manifest with { Plugins = [] } : manifest;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Malformed .hep v2 manifest JSON.", ex);
        }
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(HepPackageManifest))]
internal sealed partial class HepPackageManifestJsonContext : JsonSerializerContext;
