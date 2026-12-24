using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Unicode;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Plugins;

/// <summary>One instruction or expression function that a plugin provides.</summary>
/// <param name="Signature">Call shape offered to games.</param>
/// <param name="IsForm">The last parameter is written as <c>FORM</c>.</param>
/// <param name="Handler">Name of the plugin's own ERB function that runs it.</param>
/// <param name="Group">Instructions of one group share state and are bound together.</param>
public sealed record PluginInstruction(ExtensionSignature Signature, bool IsForm, string Handler, string? Group);

/// <summary>A validated <c>plugin.json</c>.</summary>
public sealed record PluginManifest
{
    public const string FileName = "plugin.json";

    internal const int MaxBytes = 256 * 1024;
    private const int MaxInstructions = 1024;
    private const int MaxParameters = 64;
    private const int MaxIdLength = 64;
    private const int MaxNameLength = 128;
    private const int MaxTextLength = 256;

    public required string Id { get; init; }
    public required PluginVersion Version { get; init; }

    /// <summary>Display name; the id when the manifest gives none.</summary>
    public required string Name { get; init; }

    public string? Author { get; init; }

    /// <summary>Lowest plugin interface version the plugin needs.</summary>
    public required Version Engine { get; init; }

    public int Priority { get; init; }
    public ImmutableArray<PluginInstruction> Instructions { get; init; } = [];

    /// <summary>
    /// Parses and validates the bytes of <c>plugin.json</c>. <paramref name="problems"/> holds every error found,
    /// and a warning for each unknown field.
    /// </summary>
    public static bool TryParse(
        ReadOnlyMemory<byte> utf8Json,
        string? path,
        [NotNullWhen(true)] out PluginManifest? manifest,
        out ImmutableArray<Diagnostic> problems)
    {
        var reader = new Reader(path);
        manifest = reader.Read(utf8Json);
        problems = reader.Problems.ToImmutable();
        if (problems.HasErrors())
        {
            manifest = null;
        }

        return manifest is not null;
    }

    private sealed class Reader(string? path)
    {
        public ImmutableArray<Diagnostic>.Builder Problems { get; } = ImmutableArray.CreateBuilder<Diagnostic>();

        public PluginManifest? Read(ReadOnlyMemory<byte> utf8Json)
        {
            if (utf8Json.Span.StartsWith("\uFEFF"u8))
            {
                utf8Json = utf8Json[3..];
            }

            if (utf8Json.Length > MaxBytes)
            {
                Invalid("TooLarge", "too large");
                return null;
            }

            if (!Utf8.IsValid(utf8Json.Span))
            {
                Invalid("Encoding", "not UTF-8");
                return null;
            }

            try
            {
                using var document = JsonDocument.Parse(utf8Json, new JsonDocumentOptions { MaxDepth = 8 });
                return ReadRoot(document.RootElement);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // InvalidOperationException: an escaped lone surrogate surfaces only when the string is read.
                Error("HPX1001", "plugin.json is not valid: {0}", ex.Message);
                return null;
            }
        }

        private PluginManifest? ReadRoot(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object)
            {
                Invalid("NotObject", "not a JSON object");
                return null;
            }

            Dictionary<string, JsonElement> fields = Fields(
                root,
                string.Empty,
                "schema", "id", "version", "name", "author", "engine", "priority", "instructions");

            if (Require(fields, "schema") is { } schema
                && (schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out int number) || number != 1))
            {
                Error("HPX1004", "Field '{0}': unsupported schema {1}; this engine reads schema 1.", "schema", Shorten(schema.GetRawText()));
            }

            string? id = String(fields, "id", "id", required: true, MaxIdLength);
            if (id is not null && !IsValidId(id))
            {
                Error("HPX1005", "Field '{0}': '{1}' may only contain lowercase letters, digits, dots and hyphens, and must start and end with a letter or digit.", "id", id);
            }

            string? versionText = String(fields, "version", "version", required: true, MaxTextLength);
            PluginVersion version = default;
            if (versionText is not null && !PluginVersion.TryParse(versionText, out version))
            {
                Error("HPX1006", "Field '{0}': '{1}' is not a major.minor.patch version.", "version", versionText);
            }

            string? engineText = String(fields, "engine", "engine", required: true, MaxTextLength);
            Span<int> engine = stackalloc int[2];
            if (engineText is not null && !PluginVersion.TryParseNumbers(engineText, engine))
            {
                Error("HPX1007", "Field '{0}': '{1}' is not a major.minor interface version.", "engine", engineText);
            }

            string? name = String(fields, "name", "name", required: false, MaxTextLength);
            string? author = String(fields, "author", "author", required: false, MaxTextLength);

            int priority = 0;
            if (fields.TryGetValue("priority", out JsonElement priorityElement)
                && (priorityElement.ValueKind != JsonValueKind.Number || !priorityElement.TryGetInt32(out priority)))
            {
                TypeError("priority", "Integer", "an integer");
            }

            ImmutableArray<PluginInstruction> instructions = ReadInstructions(fields);
            if (Problems.HasErrors())
            {
                return null;
            }

            return new PluginManifest
            {
                Id = id!,
                Version = version,
                Name = string.IsNullOrWhiteSpace(name) ? id! : name,
                Author = author,
                Engine = new Version(engine[0], engine[1]),
                Priority = priority,
                Instructions = instructions,
            };
        }

        private ImmutableArray<PluginInstruction> ReadInstructions(Dictionary<string, JsonElement> fields)
        {
            if (!fields.TryGetValue("instructions", out JsonElement array) || !IsArray(array, "instructions", MaxInstructions))
            {
                return [];
            }

            var result = ImmutableArray.CreateBuilder<PluginInstruction>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int index = 0;
            foreach (JsonElement element in array.EnumerateArray())
            {
                string field = string.Create(CultureInfo.InvariantCulture, $"instructions[{index++}]");
                if (element.ValueKind != JsonValueKind.Object)
                {
                    TypeError(field, "Object", "an object");
                    continue;
                }

                if (ReadInstruction(element, field) is { } instruction)
                {
                    if (!names.Add(instruction.Signature.Name))
                    {
                        Error("HPX1012", "Field '{0}': instruction '{1}' is listed twice.", field + ".name", instruction.Signature.Name);
                    }

                    result.Add(instruction);
                }
            }

            return result.ToImmutable();
        }

        private PluginInstruction? ReadInstruction(JsonElement element, string field)
        {
            Dictionary<string, JsonElement> fields = Fields(element, field + ".", "name", "params", "returns", "handler", "group");
            int errors = Problems.Count(static p => p.Severity == DiagnosticSeverity.Error);

            string? name = String(fields, "name", field + ".name", required: true, MaxNameLength);
            if (name is not null && !IsIdentifier(name))
            {
                Error("HPX1011", "Field '{0}': '{1}' is not a valid instruction name.", field + ".name", name);
            }
            else if (name is not null && name.StartsWith("HPR_", StringComparison.OrdinalIgnoreCase))
            {
                Error("HPX1013", "Field '{0}': '{1}' uses the prefix HPR_, which is reserved for the engine.", field + ".name", name);
            }

            string? handler = String(fields, "handler", field + ".handler", required: true, MaxNameLength);
            string? group = String(fields, "group", field + ".group", required: false, MaxNameLength);

            ExtensionValueKind returnKind = ExtensionValueKind.None;
            if (String(fields, "returns", field + ".returns", required: false, MaxTextLength) is { } returns)
            {
                returnKind = returns.Equals("INT", StringComparison.OrdinalIgnoreCase) ? ExtensionValueKind.Int
                    : returns.Equals("STR", StringComparison.OrdinalIgnoreCase) ? ExtensionValueKind.Str
                    : ExtensionValueKind.None;
                if (returnKind == ExtensionValueKind.None)
                {
                    Error("HPX1015", "Field '{0}' must be INT or STR, not '{1}'.", field + ".returns", returns);
                }
            }

            var texts = new List<string>();
            if (fields.TryGetValue("params", out JsonElement array) && IsArray(array, field + ".params", MaxParameters))
            {
                foreach (JsonElement item in array.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || item.GetString()!.Length > MaxTextLength)
                    {
                        TypeError(field + ".params", "Strings", "an array of short strings");
                        break;
                    }

                    texts.Add(item.GetString()!);
                }
            }

            if (!ExtensionParameterParser.TryParseList(
                    texts,
                    returnKind == ExtensionValueKind.None,
                    out ParsedExtensionParameters parameters,
                    out ExtensionParameterParseError error))
            {
                ParameterError(field, texts[error.ParameterIndex], error);
            }

            if (Problems.Count(static p => p.Severity == DiagnosticSeverity.Error) != errors)
            {
                return null;
            }

            return new PluginInstruction(
                new ExtensionSignature(name!, returnKind, parameters.Parameters, parameters.IsVariadic),
                parameters.IsForm,
                handler!,
                group);
        }

        private void ParameterError(string field, string text, ExtensionParameterParseError error)
        {
            string reason = error.Reason switch
            {
                ExtensionParameterError.MissingType => "a type is expected",
                ExtensionParameterError.UnknownType => "unknown type; use INT, STR, FORM, REF or REFS",
                ExtensionParameterError.MissingName => "the parameter needs a name",
                ExtensionParameterError.InvalidName => "invalid parameter name",
                ExtensionParameterError.UnexpectedText => "unexpected text",
                ExtensionParameterError.VariadicKind => "only INT and STR can repeat",
                ExtensionParameterError.VariadicOptional => "a repeating parameter cannot take '?'",
                ExtensionParameterError.VariadicNotLast => "a repeating parameter must be last",
                ExtensionParameterError.FormNotLast => "FORM must be last",
                ExtensionParameterError.FormInFunction => "an expression function cannot take FORM",
                _ => "a required parameter cannot follow an optional one",
            };
            string at = string.Create(CultureInfo.InvariantCulture, $"{field}.params[{error.ParameterIndex}]");
            Problems.Add(PluginProblems.Error("HPX1014", path, "Field '{0}': invalid parameter '{1}': {2}.", at, text, reason)
                with { MessageKey = $"diag.HPX1014.{error.Reason}" });
        }

        /// <summary>The known fields of an object. Unknown ones are reported and dropped, so old engines read new files.</summary>
        private Dictionary<string, JsonElement> Fields(JsonElement element, string prefix, params ReadOnlySpan<string> known)
        {
            var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int unknown = 0;
            foreach (JsonProperty property in element.EnumerateObject())
            {
                string name = property.Name;
                if (!seen.Add(name))
                {
                    Error("HPX1010", "Field '{0}' appears twice.", prefix + Shorten(name));
                }
                else if (known.Contains(name))
                {
                    result.Add(name, property.Value);
                }
                else if (++unknown <= 16)
                {
                    Problems.Add(PluginProblems.Warning("HPX1016", path, "Unknown field '{0}' is ignored.", prefix + Shorten(name)));
                }
            }

            return result;
        }

        private JsonElement? Require(Dictionary<string, JsonElement> fields, string name, string? field = null)
        {
            if (fields.TryGetValue(name, out JsonElement element))
            {
                return element;
            }

            Error("HPX1002", "Required field '{0}' is missing.", field ?? name);
            return null;
        }

        private string? String(Dictionary<string, JsonElement> fields, string name, string field, bool required, int maxLength)
        {
            JsonElement element;
            if (required)
            {
                if (Require(fields, name, field) is not { } found)
                {
                    return null;
                }

                element = found;
            }
            else if (!fields.TryGetValue(name, out element))
            {
                return null;
            }

            if (element.ValueKind != JsonValueKind.String)
            {
                TypeError(field, "String", "a string");
                return null;
            }

            string value = element.GetString()!;
            if (value.Length == 0 || value.Length > maxLength || value.Any(char.IsControl))
            {
                Error("HPX1008", "Field '{0}' must have 1 to {1} characters and no control characters.", field, maxLength.ToString(CultureInfo.InvariantCulture));
                return null;
            }

            return value;
        }

        private bool IsArray(JsonElement element, string field, int maxItems)
        {
            if (element.ValueKind != JsonValueKind.Array)
            {
                TypeError(field, "Array", "an array");
                return false;
            }

            if (element.GetArrayLength() > maxItems)
            {
                Error("HPX1009", "Field '{0}' has more than {1} items.", field, maxItems.ToString(CultureInfo.InvariantCulture));
                return false;
            }

            return true;
        }

        private void Error(string code, string format, params string[] args) =>
            Problems.Add(PluginProblems.Error(code, path, format, args));

        private void TypeError(string field, string key, string expected) =>
            Problems.Add(PluginProblems.Error("HPX1003", path, "Field '{0}' must be {1}.", field, expected)
                with { MessageKey = $"diag.HPX1003.{key}" });

        private void Invalid(string key, string reason) =>
            Problems.Add(PluginProblems.Error("HPX1001", path, "plugin.json is not valid: {0}", reason)
                with { MessageKey = $"diag.HPX1001.{key}" });

        private static string Shorten(string text) => text.Length <= 64 ? text : text[..64];

        private static bool IsValidId(string id) =>
            char.IsAsciiLetterOrDigit(id[0])
            && char.IsAsciiLetterOrDigit(id[^1])
            && id.All(static c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '-');

        private static bool IsIdentifier(string name) =>
            !char.IsDigit(name[0]) && name.All(static c => char.IsLetterOrDigit(c) || c == '_');
    }
}
