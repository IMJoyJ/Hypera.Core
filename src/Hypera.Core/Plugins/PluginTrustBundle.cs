using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hypera.Diagnostics;
using Hypera.VirtualFs;

namespace Hypera.Plugins;

public sealed record PluginTrustMark(string Issuer, long Version, string Digest, DateTimeOffset IssuedAt)
{
    internal Diagnostic? Conflict(PluginTrustMark newest)
    {
        string version = Version.ToString(CultureInfo.InvariantCulture);
        return Issuer != newest.Issuer
                ? PluginProblems.Error("HPX1314", null, "The trust data comes from '{0}', not from '{1}'.", Issuer, newest.Issuer)
            : Version < newest.Version
                ? PluginProblems.Error(
                    "HPX1312", null, "The trust data has version {0}, but version {1} was already seen.",
                    version, newest.Version.ToString(CultureInfo.InvariantCulture))
            : Version == newest.Version && Digest != newest.Digest
                ? PluginProblems.Error("HPX1312", null, "The trust data has version {0} like the data already seen, but other content.", version)
                    with { MessageKey = "diag.HPX1312.Changed" }
            : null;
    }
}

public sealed record PluginTrustLoadResult(PluginTrustBundle? Bundle, Diagnostic? Problem);

public sealed class PluginTrustBundle : IPluginTrustProvider
{
    public const string PayloadType = "application/vnd.hypera.plugin-trust+json";
    public const int CurrentFormat = 1;
    public const int MaxBytes = 8 * 1024 * 1024;
    public const int MaxSignatures = 16;

    private const int ZeroWidthNonJoiner = 0x200C;
    private const int ZeroWidthJoiner = 0x200D;

    private readonly Dictionary<string, PluginAuthor> _namespaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginAuthor> _keys = new(StringComparer.Ordinal);
    private readonly Dictionary<(PluginRevocationKind, string), (PluginRevocation Revocation, HashSet<string> Except)> _revocations = [];
    private readonly HashSet<(string Author, string Package)> _transferred = [];
    private ImmutableDictionary<string, byte[]> _publicKeys = ImmutableDictionary<string, byte[]>.Empty.WithComparers(StringComparer.Ordinal);

    private PluginTrustBundle(JsonElement payload, string digest)
    {
        string issuer = Text(payload, "issuer", "issuer");
        long version = Property(payload, "version", "version").GetInt64();
        Mark = new(issuer, version, digest, Time(payload, "issuedAt"));
        RefreshAfter = Time(payload, "refreshAfter");
        ExpiresAt = Time(payload, "expiresAt");
        Require(version > 0, "version");
        Require(Mark.IssuedAt <= RefreshAfter && RefreshAfter <= ExpiresAt, "refreshAfter");

        var authors = ImmutableArray.CreateBuilder<PluginAuthor>();
        foreach ((JsonElement author, string field) in Items(payload, "authors", ""))
        {
            authors.Add(ReadAuthor(author, field, authors));
        }

        Authors = authors.ToImmutable();
        foreach ((JsonElement revocation, string field) in Items(payload, "revocations", ""))
        {
            ReadRevocation(revocation, field);
        }
    }

    private PluginTrustBundle(PluginTrustBundle other, string keyId, byte[] publicKey)
    {
        Mark = other.Mark;
        RefreshAfter = other.RefreshAfter;
        ExpiresAt = other.ExpiresAt;
        Authors = other.Authors;
        _namespaces = other._namespaces;
        _keys = other._keys;
        _revocations = other._revocations;
        _transferred = other._transferred;
        _publicKeys = other._publicKeys.SetItem(keyId, publicKey);
    }

    public static ReadOnlySpan<byte> SignatureContext => "hypera-plugin-trust-v1"u8;

    public PluginTrustMark Mark { get; }

    public DateTimeOffset RefreshAfter { get; }

    public DateTimeOffset ExpiresAt { get; }

    public ImmutableArray<PluginAuthor> Authors { get; }

    public IEnumerable<PluginRevocation> Revocations => _revocations.Values.Select(static r => r.Revocation);

    public static PluginTrustLoadResult Open(
        ReadOnlyMemory<byte> document, IEnumerable<ReadOnlyMemory<byte>> rootKeys, PluginTrustMark? newest = null)
    {
        ArgumentNullException.ThrowIfNull(rootKeys);
        Dictionary<string, byte[]> roots = rootKeys
            .Select(static k => HepPqcSigner.NormalizePublicKeyToRaw(k.Span))
            .DistinctBy(static k => HepPqcSigner.ComputeKeyId(k))
            .ToDictionary(static k => HepPqcSigner.ComputeKeyId(k), StringComparer.Ordinal);
        try
        {
            Require(document.Length <= MaxBytes, "size");
            using JsonDocument envelope = Parse(document);
            byte[] payload = Base64(envelope.RootElement, "payload", "payload");
            Require(Text(envelope.RootElement, "payloadType", "payloadType") == PayloadType, "payloadType");
            if (!IsSigned(envelope.RootElement, Encoded(payload), roots))
            {
                return Failed("HPX1311", "The trust data is not signed with a key that this program trusts.");
            }

            using JsonDocument content = Parse(payload);
            int format = Property(content.RootElement, "format", "format").GetInt32();
            if (format != CurrentFormat)
            {
                return Failed(
                    "HPX1313", "The trust data has format {0}, which this program does not know.", format.ToString(CultureInfo.InvariantCulture));
            }

            var bundle = new PluginTrustBundle(content.RootElement, Convert.ToHexStringLower(SHA512.HashData(payload)));
            return newest is not null && bundle.Mark.Conflict(newest) is { } conflict ? new(null, conflict) : new(bundle, null);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidDataException
            or InvalidOperationException or ArgumentException or CryptographicException)
        {
            return Failed("HPX1310", "The trust data cannot be read: {0}", ex.Message);
        }
    }

    public bool NeedsRefresh(DateTimeOffset now) => now >= RefreshAfter;

    public bool IsStale(DateTimeOffset now) => now >= ExpiresAt;

    public PluginAuthor? AuthorOf(string pluginId)
    {
        ArgumentNullException.ThrowIfNull(pluginId);
        for (string name = pluginId; ; name = name[..name.LastIndexOf('.')])
        {
            if (_namespaces.TryGetValue(name, out PluginAuthor? author))
            {
                return author;
            }

            if (!name.Contains('.', StringComparison.Ordinal))
            {
                return null;
            }
        }
    }

    public PluginTrustBundle WithPublicKey(ReadOnlySpan<byte> publicKeyOrSpki)
    {
        byte[] publicKey;
        try
        {
            publicKey = HepPqcSigner.NormalizePublicKeyToRaw(publicKeyOrSpki);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return this;
        }

        string keyId = HepPqcSigner.ComputeKeyId(publicKey);
        return _keys.ContainsKey(keyId) ? new(this, keyId, publicKey) : this;
    }

    public PluginTrust Evaluate(PluginPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        PluginTrust trust = Judge(package);
        return trust with
        {
            ForeignIds = [.. PluginTrust.OtherIdsOf(package).Where(id => trust.State != PluginTrustState.Verified || AuthorOf(id) != trust.Author)],
        };
    }

    private PluginTrust Judge(PluginPackage package)
    {
        string digest = package.PackageDigest;
        if (_revocations.TryGetValue((PluginRevocationKind.Code, package.Fingerprint), out var revoked)
            || _revocations.TryGetValue((PluginRevocationKind.Package, digest), out revoked))
        {
            return PluginTrust.Revoked(package, revoked.Revocation);
        }

        if (package.Signature is not { } signature)
        {
            return PluginTrust.Unsigned(package);
        }

        if (_revocations.TryGetValue((PluginRevocationKind.Key, signature.KeyId), out revoked) && !revoked.Except.Contains(digest))
        {
            return PluginTrust.Revoked(package, revoked.Revocation);
        }

        if (!package.HasWellFormedSignature)
        {
            return PluginTrust.Tampered(package);
        }

        if (!_keys.TryGetValue(signature.KeyId, out PluginAuthor? author))
        {
            return PluginTrust.UnknownKey(package);
        }

        if (!_publicKeys.TryGetValue(signature.KeyId, out byte[]? publicKey))
        {
            return PluginTrust.Unverifiable(package);
        }

        return !package.VerifySignature(publicKey) ? PluginTrust.Tampered(package)
            : AuthorOf(package.Id) != author && !_transferred.Contains((author.Id, digest)) ? PluginTrust.ForeignId(package, author)
            : new(PluginTrustState.Verified) { Author = author };
    }

    private PluginAuthor ReadAuthor(JsonElement element, string field, IEnumerable<PluginAuthor> others)
    {
        var namespaces = ImmutableArray.CreateBuilder<string>();
        foreach ((JsonElement item, string at) in Items(element, "namespaces", field + "."))
        {
            string name = item.GetString()!;
            Require(PluginManifest.IsValidId(name), at);
            namespaces.Add(name);
        }

        var author = new PluginAuthor(
            Text(element, "id", field + ".id"), Text(element, "name", field + ".name"), namespaces.ToImmutable());
        Require(others.All(o => o.Id != author.Id), field + ".id");
        if (element.TryGetProperty("transferred", out _))
        {
            foreach ((JsonElement item, string at) in Items(element, "transferred", field + "."))
            {
                _transferred.Add((author.Id, Hex(item, at, SHA512.HashSizeInBytes)));
            }
        }

        foreach (string name in author.Namespaces)
        {
            Require(_namespaces.TryAdd(name, author), field + ".namespaces");
        }

        foreach ((JsonElement key, string at) in Items(element, "keys", field + "."))
        {
            string keyId = Hex(key, "keyId", at + ".keyId", SHA512.HashSizeInBytes);
            Require(_keys.TryAdd(keyId, author), at + ".keyId");
            if (key.TryGetProperty("publicKey", out _))
            {
                byte[] publicKey = Base64(key, "publicKey", at + ".publicKey");
                Require(
                    publicKey.Length == HepPqcSigner.MlDsa87PublicKeyBytes && HepPqcSigner.ComputeKeyId(publicKey) == keyId,
                    at + ".publicKey");
                _publicKeys = _publicKeys.Add(keyId, publicKey);
            }
        }

        return author;
    }

    private void ReadRevocation(JsonElement element, string field)
    {
        (PluginRevocationKind Kind, string Name, int Bytes)[] kinds =
        [
            .. new[]
            {
                (PluginRevocationKind.Key, "key", SHA512.HashSizeInBytes),
                (PluginRevocationKind.Package, "package", SHA512.HashSizeInBytes),
                (PluginRevocationKind.Code, "code", SHA256.HashSizeInBytes),
            }.Where(k => element.TryGetProperty(k.Item2, out _)),
        ];
        Require(kinds.Length == 1, field);
        (PluginRevocationKind kind, string name, int bytes) = kinds[0];
        string value = Hex(element, name, $"{field}.{name}", bytes);
        var except = new HashSet<string>(StringComparer.Ordinal);
        if (element.TryGetProperty("except", out _))
        {
            Require(kind == PluginRevocationKind.Key, field + ".except");
            foreach ((JsonElement item, string at) in Items(element, "except", field + "."))
            {
                except.Add(Hex(item, at, SHA512.HashSizeInBytes));
            }
        }

        var revocation = new PluginRevocation(kind, value, Text(element, "reason", field + ".reason"))
        {
            RevokedAt = element.TryGetProperty("revokedAt", out _) ? Time(element, "revokedAt") : null,
            Note = element.TryGetProperty("note", out _) ? Text(element, "note", field + ".note") : null,
            ReplacedBy = element.TryGetProperty("replacedBy", out _) ? Text(element, "replacedBy", field + ".replacedBy") : null,
        };
        Require(revocation.ReplacedBy is null || PluginManifest.IsValidId(revocation.ReplacedBy), field + ".replacedBy");
        _revocations.TryAdd((kind, value), (revocation, except));
    }

    private static bool IsSigned(JsonElement envelope, byte[] message, Dictionary<string, byte[]> roots)
    {
        Require(Property(envelope, "signatures", "signatures").GetArrayLength() <= MaxSignatures, "signatures");
        var signatures = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach ((JsonElement signature, string field) in Items(envelope, "signatures", ""))
        {
            string keyId = Hex(signature, "keyid", field + ".keyid", SHA512.HashSizeInBytes);
            Require(signatures.TryAdd(keyId, Base64(signature, "sig", field + ".sig")), field + ".keyid");
        }

        return signatures.Any(s => roots.TryGetValue(s.Key, out byte[]? root) && HepPqcSigner.Verify(message, s.Value, root, SignatureContext));
    }

    private static byte[] Encoded(byte[] payload) =>
    [
        .. Encoding.ASCII.GetBytes(string.Create(
            CultureInfo.InvariantCulture, $"DSSEv1 {PayloadType.Length} {PayloadType} {payload.Length} ")),
        .. payload,
    ];

    private static JsonDocument Parse(ReadOnlyMemory<byte> json) =>
        JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });

    private static IEnumerable<(JsonElement Item, string Field)> Items(JsonElement parent, string name, string prefix)
    {
        int index = 0;
        foreach (JsonElement item in Property(parent, name, prefix + name).EnumerateArray())
        {
            yield return (item, string.Create(CultureInfo.InvariantCulture, $"{prefix}{name}[{index++}]"));
        }
    }

    private static JsonElement Property(JsonElement parent, string name, string field) =>
        parent.TryGetProperty(name, out JsonElement value) ? value : throw Invalid(field);

    private static string Text(JsonElement parent, string name, string field)
    {
        string text = Property(parent, name, field).GetString() ?? string.Empty;
        Require(text.Length is > 0 and <= 500 && text.EnumerateRunes().All(IsPlain), field);
        return text;
    }

    private static bool IsPlain(Rune rune) =>
        rune.Value is ZeroWidthNonJoiner or ZeroWidthJoiner
        || Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);

    private static DateTimeOffset Time(JsonElement parent, string name)
    {
        string text = Text(parent, name, name);
        Require(DateTimeOffset.TryParseExact(
            text, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset time), name);
        return time;
    }

    private static string Hex(JsonElement parent, string name, string field, int bytes) => Hex(Property(parent, name, field), field, bytes);

    private static string Hex(JsonElement element, string field, int bytes)
    {
        string text = element.GetString() ?? string.Empty;
        Require(text.Length == bytes * 2 && text.All(char.IsAsciiHexDigitLower), field);
        return text;
    }

    private static byte[] Base64(JsonElement parent, string name, string field) =>
        Property(parent, name, field).TryGetBytesFromBase64(out byte[]? bytes) ? bytes : throw Invalid(field);

    private static void Require(bool condition, string field)
    {
        if (!condition)
        {
            throw Invalid(field);
        }
    }

    private static InvalidDataException Invalid(string field) => new($"'{field}' is missing or not valid.");

    private static PluginTrustLoadResult Failed(string code, string format, params string[] args) =>
        new(null, PluginProblems.Error(code, null, format, args));
}
