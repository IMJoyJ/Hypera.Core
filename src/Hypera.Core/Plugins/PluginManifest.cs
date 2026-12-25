using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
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

public sealed record PluginWrap(string Target, string Handler)
{
    public bool IsOptional { get; init; }

    internal bool IsFunction => Target.StartsWith('@');
}

/// <summary>A validated <c>plugin.json</c>.</summary>
public sealed record PluginManifest
{
    public const string FileName = "plugin.json";

    internal const int MaxBytes = 256 * 1024;
    internal const int MaxInstructions = 1024;
    internal const int MaxWraps = 1024;
    internal const int MaxParameters = 64;
    private const int MaxRelations = 256;
    private const int MaxIdLength = 64;
    private const int MaxNameLength = 128;
    private const int MaxTextLength = 256;
    private const int MaxLabelLength = 80;

    public required string Id { get; init; }
    public required PluginVersion Version { get; init; }

    /// <summary>Display name; the id when the manifest gives none.</summary>
    public required string Name { get; init; }

    public string? Author { get; init; }

    /// <summary>Lowest plugin interface version the plugin needs.</summary>
    public required Version Engine { get; init; }

    public int Priority { get; init; }
    public ImmutableArray<PluginInstruction> Instructions { get; init; } = [];

    public ImmutableArray<PluginWrap> Wraps { get; init; } = [];

    public ImmutableArray<PluginRequirement> Requires { get; init; } = [];

    public ImmutableArray<string> After { get; init; } = [];

    public ImmutableArray<PluginReplacement> Replaces { get; init; } = [];

    public string State
    {
        get => field ?? (Replaces.IsEmpty ? Id : Replaces[0].Id);
        init;
    }

    internal bool Provides(string instruction) =>
        Instructions.Any(i => string.Equals(i.Signature.Name, instruction, StringComparison.OrdinalIgnoreCase));

    /// <summary>For problems that the code of the plugin shows later.</summary>
    internal ManifestPositions Positions { get; init; } = ManifestPositions.Unknown;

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

        private static readonly System.Version Since61 = new(6, 1);
        private static readonly string[] FieldsSince61 = ["wraps", "requires", "after", "replaces", "state"];

        private ManifestPositions _positions = ManifestPositions.Unknown;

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

            _positions = new ManifestPositions(utf8Json.ToArray());
            try
            {
                using var document = JsonDocument.Parse(utf8Json, new JsonDocumentOptions { MaxDepth = 8 });
                return ReadRoot(document.RootElement);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // InvalidOperationException: an escaped lone surrogate surfaces only when the string is read.
                SourceSpan stopped = ex is JsonException { LineNumber: { } line, BytePositionInLine: { } column }
                    ? _positions.Find(line, column)
                    : _positions.Find(string.Empty);
                // What .NET says about it is English and about its own classes, so the player is not shown it.
                Diagnostic problem = ex is JsonException
                    ? PluginProblems.Error(
                        "HPX1001", path, "plugin.json is not valid JSON (line {0}, column {1}).",
                        stopped.StartLine.ToString(CultureInfo.InvariantCulture), stopped.StartColumn.ToString(CultureInfo.InvariantCulture))
                        with { MessageKey = "diag.HPX1001.Syntax" }
                    : PluginProblems.Error("HPX1001", path, "plugin.json is not valid: a text in it is not valid Unicode.")
                        with { MessageKey = "diag.HPX1001.Text" };
                Problems.Add(problem with { Span = stopped });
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
                "schema", "id", "version", "name", "author", "engine", "priority", "instructions", "wraps",
                "requires", "after", "replaces", "state");

            if (Require(fields, "schema") is { } schema
                && (schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out int number) || number != 1))
            {
                Error("HPX1004", "Field '{0}': unsupported schema {1}; this engine reads schema 1.", "schema", PluginProblems.Shorten(schema.GetRawText()));
            }

            string? id = PluginId(fields, "id", required: true);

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

            string? name = Label(fields, "name");
            string? author = Label(fields, "author");

            int priority = 0;
            if (fields.TryGetValue("priority", out JsonElement priorityElement)
                && (priorityElement.ValueKind != JsonValueKind.Number || !priorityElement.TryGetInt32(out priority)))
            {
                TypeError("priority", "Integer", "an integer");
            }

            ImmutableArray<PluginInstruction> instructions = ReadInstructions(fields);
            ImmutableArray<PluginWrap> wraps = ReadWraps(fields);
            ImmutableArray<PluginRequirement> requires = ReadRequires(fields, id);
            ImmutableArray<string> after = ReadAfter(fields, id);
            ImmutableArray<PluginReplacement> replaces = ReadReplaces(fields, id);
            string? state = PluginId(fields, "state", required: false);
            foreach (PluginReplacement both in replaces.Where(r => requires.Any(n => n.Id == r.Id)))
            {
                Error("HPX1023", "Field '{0}': '{1}' is also in 'requires'. A plugin cannot need the plugin that it replaces.", "replaces." + both.Id, both.Id);
            }

            if (engineText is not null && PluginVersion.TryParseNumbers(engineText, engine) && new System.Version(engine[0], engine[1]) < Since61)
            {
                foreach (string field in FieldsSince61.Where(fields.ContainsKey))
                {
                    Error("HPX1019", "Field '{0}' needs plugin interface {1}, but 'engine' says {2}. Write \"engine\": \"{1}\".", field, Since61.ToString(), engineText);
                }
            }

            if (Problems.HasErrors()
                && engineText is not null
                && PluginVersion.TryParseNumbers(engineText, engine)
                && new System.Version(engine[0], engine[1]) is var needed
                && needed > System.Version.Parse(PluginInterface.Version))
            {
                Problems.Clear();
                Add("engine", PluginProblems.Error(
                    "HPX1201", path, "Plugin '{0}' needs plugin interface {1}; this engine offers {2}.", id ?? path ?? string.Empty, needed.ToString(), PluginInterface.Version));
            }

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
                Wraps = wraps,
                Requires = requires,
                After = after,
                Replaces = replaces,
                State = state!,
                Positions = _positions,
            };
        }

        private string? PluginId(Dictionary<string, JsonElement> fields, string name, bool required)
        {
            string? id = String(fields, name, name, required, MaxIdLength);
            if (id is not null && !IsValidId(id))
            {
                InvalidId(name, id);
            }

            return id;
        }

        private void InvalidId(string field, string id) =>
            Error("HPX1005", "Field '{0}': '{1}' may only contain lowercase letters, digits, dots and hyphens. No part between dots may be empty or begin or end with a hyphen, the first part may not be a device name of Windows (con, nul, com1, ...), and the last may not be json, hpx, tmp or old.", field, id);

        private ImmutableArray<PluginRequirement> ReadRequires(Dictionary<string, JsonElement> fields, string? self)
        {
            var result = ImmutableArray.CreateBuilder<PluginRequirement>();
            foreach ((string id, string field, JsonElement value) in OtherPlugins(fields, "requires", self))
            {
                if (value.ValueKind != JsonValueKind.Object)
                {
                    if (LowestVersion(value, field) is { } lowest)
                    {
                        result.Add(new(id, lowest));
                    }

                    continue;
                }

                Dictionary<string, JsonElement> own = Fields(value, field + ".", "version", "order");
                string? order = String(own, "order", field + ".order", required: false, MaxNameLength);
                if (order is not (null or "after" or "any"))
                {
                    Error("HPX1022", "Field '{0}' must be \"after\" or \"any\", not '{1}'.", field + ".order", order);
                }

                if (Require(own, "version", field + ".version") is { } text && LowestVersion(text, field + ".version") is { } version)
                {
                    result.Add(new(id, version) { IsAnyOrder = order == "any" });
                }
            }

            return result.ToImmutable();
        }

        private ImmutableArray<string> ReadAfter(Dictionary<string, JsonElement> fields, string? self)
        {
            if (!fields.TryGetValue("after", out JsonElement array) || !IsArray(array, "after", MaxRelations))
            {
                return [];
            }

            var result = ImmutableArray.CreateBuilder<string>();
            int index = 0;
            foreach (JsonElement element in array.EnumerateArray())
            {
                string field = string.Create(CultureInfo.InvariantCulture, $"after[{index++}]");
                if (element.ValueKind != JsonValueKind.String)
                {
                    TypeError(field, "String", "a string");
                }
                else if (IsOtherPlugin(element.GetString()!, field, self))
                {
                    result.Add(element.GetString()!);
                }
            }

            return result.ToImmutable();
        }

        private ImmutableArray<PluginReplacement> ReadReplaces(Dictionary<string, JsonElement> fields, string? self)
        {
            var result = ImmutableArray.CreateBuilder<PluginReplacement>();
            foreach ((string id, string field, JsonElement value) in OtherPlugins(fields, "replaces", self))
            {
                if (LowestVersion(value, field) is { } version)
                {
                    result.Add(new(id, version));
                }
            }

            return result.ToImmutable();
        }

        private List<(string Id, string Field, JsonElement Value)> OtherPlugins(
            Dictionary<string, JsonElement> fields, string name, string? self)
        {
            var result = new List<(string, string, JsonElement)>();
            if (!fields.TryGetValue(name, out JsonElement element))
            {
                return result;
            }

            if (element.ValueKind != JsonValueKind.Object)
            {
                TypeError(name, "Object", "an object");
                return result;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                string field = name + "." + PluginProblems.Shorten(property.Name);
                if (!seen.Add(property.Name))
                {
                    Add(field, PluginProblems.Error("HPX1010", path, "Field '{0}' appears twice.", field), atName: true);
                }
                else if (seen.Count > MaxRelations)
                {
                    Error("HPX1009", "Field '{0}' has more than {1} items.", name, MaxRelations.ToString(CultureInfo.InvariantCulture));
                    break;
                }
                else if (IsOtherPlugin(property.Name, field, self))
                {
                    result.Add((property.Name, field, property.Value));
                }
            }

            return result;
        }

        private bool IsOtherPlugin(string id, string field, string? self)
        {
            if (id.Length > MaxIdLength || !IsValidId(id))
            {
                InvalidId(field, PluginProblems.Shorten(id));
                return false;
            }

            if (id == self)
            {
                Error("HPX1020", "Field '{0}': '{1}' is this plugin itself.", field, id);
                return false;
            }

            return true;
        }

        private PluginVersion? LowestVersion(JsonElement element, string field)
        {
            if (element.ValueKind != JsonValueKind.String)
            {
                TypeError(field, "String", "a string");
                return null;
            }

            string text = element.GetString()!;
            if (PluginVersion.TryParse(text, out PluginVersion version))
            {
                return version;
            }

            Span<int> numbers = stackalloc int[2];
            if (PluginVersion.TryParseNumbers(text, numbers))
            {
                return new(numbers[0], numbers[1], 0);
            }

            Error("HPX1021", "Field '{0}': '{1}' is not a version such as 1.2 or 1.2.3.", field, PluginProblems.Shorten(text));
            return null;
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

        private ImmutableArray<PluginWrap> ReadWraps(Dictionary<string, JsonElement> fields)
        {
            if (!fields.TryGetValue("wraps", out JsonElement array) || !IsArray(array, "wraps", MaxWraps))
            {
                return [];
            }

            var result = ImmutableArray.CreateBuilder<PluginWrap>();
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int index = 0;
            foreach (JsonElement element in array.EnumerateArray())
            {
                string field = string.Create(CultureInfo.InvariantCulture, $"wraps[{index++}]");
                if (element.ValueKind != JsonValueKind.Object)
                {
                    TypeError(field, "Object", "an object");
                    continue;
                }

                Dictionary<string, JsonElement> own = Fields(element, field + ".", "target", "handler", "optional");
                string? target = String(own, "target", field + ".target", required: true, MaxNameLength);
                string? handler = String(own, "handler", field + ".handler", required: true, MaxNameLength);
                bool optional = false;
                if (own.TryGetValue("optional", out JsonElement flag))
                {
                    if (flag.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        optional = flag.GetBoolean();
                    }
                    else
                    {
                        TypeError(field + ".optional", "Boolean", "true or false");
                    }
                }

                if (target is not null && !IsWrapTarget(target))
                {
                    Error("HPX1018", "Field '{0}': '{1}' is not a name. Write an instruction, or '@' and the name of a function of the game.", field + ".target", target);
                    continue;
                }

                if (target is not null && !targets.Add(target))
                {
                    Error("HPX1017", "Field '{0}': '{1}' is listed twice.", field + ".target", target);
                }

                if (target is not null && handler is not null)
                {
                    result.Add(new(target, handler) { IsOptional = optional });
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
            string at = string.Create(CultureInfo.InvariantCulture, $"{field}.params[{error.ParameterIndex}]");
            Add(at, PluginProblems.Error("HPX1014", path, "Field '{0}': invalid parameter '{1}': {2}.", at, text, error.Describe(), error.Suggestion ?? string.Empty)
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
                    string twice = prefix + PluginProblems.Shorten(name);
                    Add(twice, PluginProblems.Error("HPX1010", path, "Field '{0}' appears twice.", twice), atName: true);
                }
                else if (known.Contains(name))
                {
                    result.Add(name, property.Value);
                }
                else if (++unknown <= 16)
                {
                    string ignored = prefix + PluginProblems.Shorten(name);
                    Add(ignored, PluginProblems.Warning("HPX1016", path, "Unknown field '{0}' is ignored.", ignored), atName: true);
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
            if (value.Length == 0 || value.Length > maxLength || HasHiddenCharacter(value))
            {
                Error("HPX1008", "Field '{0}' must have 1 to {1} characters and no control or invisible formatting characters.", field, maxLength.ToString(CultureInfo.InvariantCulture));
                return null;
            }

            return value;
        }

        /// <summary>
        /// Control, bidirectional and other invisible characters, which could make a shown name read as another one.
        /// </summary>
        private static bool HasHiddenCharacter(string value)
        {
            foreach (Rune rune in value.EnumerateRunes())
            {
                if (IsHidden(rune))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsHidden(Rune rune) => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control
            or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

        /// <summary>
        /// A text that hosts show beside other text, trimmed; null when there is none. It may hold nothing that
        /// changes how its surroundings read or that cannot be seen.
        /// </summary>
        private string? Label(Dictionary<string, JsonElement> fields, string field)
        {
            if (!fields.TryGetValue(field, out JsonElement element))
            {
                return null;
            }

            if (element.ValueKind != JsonValueKind.String)
            {
                TypeError(field, "String", "a string");
                return null;
            }

            string value = element.GetString()!;
            string trimmed = value.Trim();
            if (value.Length == 0 || trimmed.EnumerateRunes().Count() > MaxLabelLength || !CanBeShown(value))
            {
                Error("HPX1008", "Field '{0}' must have 1 to {1} characters and no control or invisible formatting characters.", field, MaxLabelLength.ToString(CultureInfo.InvariantCulture));
                return null;
            }

            return trimmed.Length == 0 ? null : trimmed;
        }

        private static bool CanBeShown(string text)
        {
            bool afterCharacter = false;
            foreach (Rune rune in text.EnumerateRunes())
            {
                // A variation selector picks the shape of the character before it, as in some Japanese names.
                if (rune.Value is (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0100 and <= 0xE01EF))
                {
                    if (!afterCharacter)
                    {
                        return false;
                    }

                    afterCharacter = false;
                    continue;
                }

                if (IsHidden(rune)
                    || Rune.GetUnicodeCategory(rune) == UnicodeCategory.OtherNotAssigned
                    // Characters of other categories that show nothing.
                    || rune.Value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or (>= 0x180B and <= 0x180F)
                        or 0x2800 or 0x3164 or 0xFFA0 or (>= 0xE0000 and <= 0xE0FFF))
                {
                    return false;
                }

                afterCharacter = !Rune.IsWhiteSpace(rune);
            }

            return true;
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

        /// <summary>The first argument of a problem about one field is the path of that field.</summary>
        private void Error(string code, string format, params string[] args) =>
            Add(args[0], PluginProblems.Error(code, path, format, args));

        private void Add(string field, Diagnostic problem, bool atName = false) =>
            Problems.Add(problem with { Span = _positions.Find(field, atName) });

        private void TypeError(string field, string key, string expected) =>
            Add(field, PluginProblems.Error("HPX1003", path, "Field '{0}' must be {1}.", field, expected)
                with { MessageKey = $"diag.HPX1003.{key}" });

        private void Invalid(string key, string reason) =>
            Add(string.Empty, PluginProblems.Error("HPX1001", path, "plugin.json is not valid: {0}", reason)
                with { MessageKey = $"diag.HPX1001.{key}" });

        // An id names files and folders, so it must be a name that every system takes and that no host uses itself.
        private static bool IsValidId(string id)
        {
            if (!id.All(static c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '-'))
            {
                return false;
            }

            string[] parts = id.Split('.');
            return parts.All(static p => p.Length > 0 && p[0] != '-' && p[^1] != '-')
                && !IsDeviceName(parts[0])
                && parts[^1] is not ("json" or "hpx" or "tmp" or "old");
        }

        private static bool IsDeviceName(string name) =>
            name is "con" or "prn" or "aux" or "nul"
            || (name.Length == 4 && (name.StartsWith("com", StringComparison.Ordinal) || name.StartsWith("lpt", StringComparison.Ordinal))
                && char.IsAsciiDigit(name[3]));

        private static bool IsIdentifier(string name) =>
            !char.IsDigit(name[0]) && name.All(static c => char.IsLetterOrDigit(c) || c == '_');

        private static bool IsWrapTarget(string target) => target.StartsWith('@')
            ? target.Length > 1 && !target.AsSpan(1).ContainsAny("@!:,()\" \t\u3000")
            : IsIdentifier(target);
    }
}
