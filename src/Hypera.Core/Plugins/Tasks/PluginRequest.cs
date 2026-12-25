using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Hypera.Plugins;

internal enum PluginAnswerMode
{
    Whole = 0,
    Pieces = 1,
    Events = 2,
    Base64 = 3,
}

internal enum PluginStorageOperation : byte
{
    Save = 0,
    Load = 1,
    Delete = 2,
    List = 3,
}

internal abstract record PluginRequest
{
    public string Title => PluginProblems.OneLine(Name);

    public virtual bool SurvivesUndo => true;

    public virtual bool RunsToItsEnd => false;

    public virtual PluginRequest WithoutBody => this;

    protected abstract string Name { get; }

    protected abstract IEnumerable<string> Parts { get; }

    public string Digest() => DigestOf(Parts);

    public static string DigestOf(params IEnumerable<string> parts)
    {
        var text = new StringBuilder();
        foreach (string part in parts)
        {
            text.Append(CultureInfo.InvariantCulture, $"{part.Length}:{part}\n");
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}

internal readonly record struct PluginHeader(string Name, string Value, string? SecretKey = null);

internal sealed record HttpRequest(string Method, string Address) : PluginRequest
{
    public ImmutableArray<PluginHeader> Headers { get; init; } = [];

    public string? Body { get; init; }

    public string ContentType { get; init; } = "application/json; charset=utf-8";

    public PluginAnswerMode Mode { get; init; }

    public long Milliseconds { get; init; }

    public bool IsSocket =>
        Address.StartsWith("ws:", StringComparison.OrdinalIgnoreCase) || Address.StartsWith("wss:", StringComparison.OrdinalIgnoreCase);

    protected override string Name =>
        Uri.TryCreate(Address, UriKind.Absolute, out Uri? address) ? $"{Method} {address.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)}" : Method;

    public override bool SurvivesUndo => !IsSocket;

    public override PluginRequest WithoutBody => this with { Body = null };

    protected override IEnumerable<string> Parts =>
    [
        Method, Address, ContentType, Body is null ? "-" : "+" + Body,
        ((int)Mode).ToString(CultureInfo.InvariantCulture),
        Milliseconds.ToString(CultureInfo.InvariantCulture),
        .. Headers.SelectMany(static h => new[] { h.Name, h.Value, h.SecretKey ?? string.Empty }),
    ];
}

internal sealed record StorageRequest(PluginStorageOperation Operation, string Scope, string Key, string Text = "") : PluginRequest
{
    private const int LongestKey = 128;

    protected override string Name => $"{Operation} {Scope}/{Key}";

    public override bool RunsToItsEnd => Operation is PluginStorageOperation.Save or PluginStorageOperation.Delete;

    public override PluginRequest WithoutBody => this with { Text = string.Empty };

    protected override IEnumerable<string> Parts => [Operation.ToString(), Scope, Key, Text];

    public PluginRefusal? Refuse(PluginCallLimits limits) =>
        Key.Length > LongestKey || Key.Any(char.IsControl) || (Key.Length == 0 && Operation != PluginStorageOperation.List)
            ? PluginRefusal.Failed("diag.task.bad_key", LongestKey)
            : Encoding.UTF8.GetByteCount(Text) > limits.RequestBytes ? PluginRefusal.Failed("diag.task.request_too_large", limits.RequestBytes)
            : null;

    public async Task RunAsync(IPluginStorage storage, PluginCall call, CancellationToken cancellationToken)
    {
        switch (Operation)
        {
            case PluginStorageOperation.Save:
                await storage.SaveAsync(Scope, Key, Text, cancellationToken).ConfigureAwait(false);
                break;

            case PluginStorageOperation.Load:
                if (await storage.LoadAsync(Scope, Key, cancellationToken).ConfigureAwait(false) is { } text)
                {
                    call.Deliver(PluginTaskNewsKind.Piece, text: text);
                }

                break;

            case PluginStorageOperation.Delete:
                await storage.DeleteAsync(Scope, Key, cancellationToken).ConfigureAwait(false);
                break;

            default:
                foreach (string key in (await storage.ListAsync(Scope, Key, cancellationToken).ConfigureAwait(false)).Order(StringComparer.Ordinal))
                {
                    call.Deliver(PluginTaskNewsKind.Piece, text: key);
                }

                break;
        }
    }
}
