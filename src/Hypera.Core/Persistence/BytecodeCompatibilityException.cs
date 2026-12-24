using Hypera.Bytecode;
using Hypera.Localization;

namespace Hypera.Persistence;

/// <summary>
/// Why this engine refuses an otherwise well-formed <c>.heb</c> file.
/// </summary>
public enum BytecodeIncompatibility
{
    VersionTooOld,
    VersionTooNew,
    MissingFeature,
    UnknownRequiredSection,
    UnknownHeaderFlags,
}

/// <summary>
/// Details of a refusal. <see cref="InvalidDataException"/> is sealed, so <see cref="BytecodeSerializer"/> throws an
/// <see cref="InvalidDataException"/> whose <see cref="Exception.InnerException"/> is this type.
/// </summary>
public sealed class BytecodeCompatibilityException : Exception
{
    internal BytecodeCompatibilityException(BytecodeIncompatibility reason, ushort foundVersion, string? name, string message)
        : base(message)
    {
        Reason = reason;
        FoundVersion = foundVersion;
        Name = name;
    }

    public BytecodeIncompatibility Reason { get; }

    /// <summary>Format version in the file header.</summary>
    public ushort FoundVersion { get; }

    /// <summary>The missing feature name or section tag; <see langword="null"/> for a version refusal.</summary>
    public string? Name { get; }

    public string FormatMessage(HyperaLocalizer localizer, string? cultureCode = null)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        string key = Reason switch
        {
            BytecodeIncompatibility.VersionTooOld => "diag.heb.version_too_old",
            BytecodeIncompatibility.VersionTooNew => "diag.heb.version_too_new",
            BytecodeIncompatibility.MissingFeature => "diag.heb.missing_feature",
            BytecodeIncompatibility.UnknownHeaderFlags => "diag.heb.unknown_flags",
            _ => "diag.heb.unknown_section",
        };

        if (!localizer.TryGetTemplate(key, cultureCode, out string template))
        {
            return Message;
        }

        string argument = Name ?? FoundVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return HyperaLocalizer.FormatTemplateSafe(template, [argument]);
    }

    /// <summary>
    /// The one message every host shows for bytecode that cannot be read: too old with no source left to compile,
    /// written by a newer engine, or in need of a named feature or section.
    /// </summary>
    /// <param name="error">What loading threw; inner exceptions are searched, also those of an aggregate.</param>
    /// <param name="localizer">Where the templates come from.</param>
    /// <param name="cultureCode">Language of the message; <see langword="null"/> takes the localizer's own.</param>
    /// <param name="message">The localized text, without the path of the file.</param>
    /// <returns><see langword="false"/> when the failure has another cause.</returns>
    public static bool TryDescribe(Exception? error, HyperaLocalizer localizer, string? cultureCode, out string message)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        if (Find(error) is { } found)
        {
            message = found.FormatMessage(localizer, cultureCode);
            return true;
        }

        message = string.Empty;
        return false;
    }

    /// <summary>The compatibility failure behind <paramref name="error"/>, if that is what it is.</summary>
    public static BytecodeCompatibilityException? Find(Exception? error) => error switch
    {
        null => null,
        BytecodeCompatibilityException found => found,
        AggregateException aggregate => aggregate.InnerExceptions.Select(Find).FirstOrDefault(static e => e is not null),
        _ => Find(error.InnerException),
    };

    // The outer hosts recognise an old file by the "Unsupported .heb bytecode format version N" prefix and then ask
    // for repackaging, so a newer file must not start that way.
    internal static InvalidDataException ForVersion(ushort found)
    {
        bool tooOld = found < BytecodeModuleHeader.LowestReadableVersion;
        string message = tooOld
            ? $"Unsupported .heb bytecode format version {found}. This Hypera reads HEB v{BytecodeModuleHeader.LowestReadableVersion} and later. The author must repackage the game with a newer Hypera."
            : $"This .heb file uses bytecode format version {found}, and this Hypera reads up to HEB v{BytecodeModuleHeader.CurrentVersion}. It needs a newer Hypera.";
        return Wrap(
            tooOld ? BytecodeIncompatibility.VersionTooOld : BytecodeIncompatibility.VersionTooNew,
            found,
            null,
            message);
    }

    internal static InvalidDataException ForFeature(ushort version, string feature) =>
        Wrap(
            BytecodeIncompatibility.MissingFeature,
            version,
            feature,
            $"This .heb file needs the engine feature '{feature}', which this Hypera does not have. A newer Hypera is required.");

    internal static InvalidDataException ForSection(ushort version, string tag) =>
        Wrap(
            BytecodeIncompatibility.UnknownRequiredSection,
            version,
            tag,
            $"This .heb file needs the section '{tag}', which this Hypera cannot read. A newer Hypera is required.");

    internal static InvalidDataException ForHeaderFlags(ushort version, ushort flags)
    {
        string hex = flags.ToString("X4", System.Globalization.CultureInfo.InvariantCulture);
        return Wrap(
            BytecodeIncompatibility.UnknownHeaderFlags,
            version,
            hex,
            $"This .heb file sets header flags 0x{hex} that this Hypera does not know. A newer Hypera is required.");
    }

    private static InvalidDataException Wrap(BytecodeIncompatibility reason, ushort version, string? name, string message) =>
        new(message, new BytecodeCompatibilityException(reason, version, name, message));
}
