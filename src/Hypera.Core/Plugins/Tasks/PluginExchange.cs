using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;

namespace Hypera.Plugins;

public sealed class PluginExchange
{
    private const int LargestHeaderText = 64 * 1024;

    private readonly Lock _gate = new();
    private readonly PluginCall _call;
    private readonly HttpRequest _request;
    private readonly PluginNetworkAccess _access;
    private readonly PluginCallLimits _limits;
    private readonly NetworkPattern _origin;
    private readonly SecretFilter _filter = new();
    private readonly MemoryStream _whole = new();
    private readonly ServerSentEvents _events;
    private readonly Channel<PluginSocketMessage> _outgoing = Channel.CreateUnbounded<PluginSocketMessage>();
    private Decoder _decoder = Encoding.UTF8.GetDecoder();
    private long _waiting;
    private int _redirects;
    private bool _hasLeft;
    private bool _hasText;
    private bool _isWhole;

    internal PluginExchange(PluginCall call, HttpRequest request, Uri address, PluginNetworkAccess access, PluginCallLimits limits)
    {
        _call = call;
        _request = request;
        _access = access;
        _limits = limits;
        _origin = NetworkPattern.OriginOf(address);
        _events = new((data, name, id) => Piece(data, name, id));
        Address = address;
        Method = request.Method;
        Body = request.Body;
        _isWhole = request.Mode is PluginAnswerMode.Whole or PluginAnswerMode.Base64;
    }

    public string PluginId => _call.PluginId;

    public string Method { get; private set; }

    public Uri Address { get; private set; }

    public string? Body { get; private set; }

    public string ContentType => _request.ContentType;

    public bool IsSocket => IsSocketAddress(Address);

    public ImmutableArray<KeyValuePair<string, string>> GetHeaders(Func<string, string?> secretOf)
    {
        ArgumentNullException.ThrowIfNull(secretOf);
        var secrets = _access.SecretHosts.Keys.ToDictionary(static key => key, secretOf);
        lock (_gate)
        {
            foreach (string secret in secrets.Values.OfType<string>())
            {
                _filter.Add(secret);
            }
        }

        var headers = ImmutableArray.CreateBuilder<KeyValuePair<string, string>>();
        foreach (PluginHeader header in _request.Headers)
        {
            if (_hasLeft && (header.SecretKey is not null || header.Name.ToLowerInvariant() is "authorization" or "cookie"))
            {
                continue;
            }

            string value = header.Value;
            if (header.SecretKey is { } key)
            {
                string secret = (_access.MayReceive(key, Address) ? secrets[key] : null)
                    ?? throw Problem("diag.task.no_secret", key);
                value += PluginNetworkAccess.IsHeaderText(secret) ? secret : throw Problem("diag.task.bad_header", header.Name);
            }

            headers.Add(new(header.Name, value));
        }

        return headers.ToImmutable();
    }

    public bool TryRedirect(int status, string? location)
    {
        if (status is not (301 or 302 or 303 or 307 or 308) || location is null)
        {
            return false;
        }

        if (!Uri.TryCreate(Address, location, out Uri? next)
            || !NetworkPattern.TryGetAddress(next.AbsoluteUri, out next)
            || IsSocketAddress(next) != IsSocket)
        {
            throw Problem("diag.task.bad_address", PluginProblems.Shorten(Clean(location)));
        }

        if (!_access.MayReach(next))
        {
            throw Problem("diag.task.not_listed", NetworkPattern.OriginOf(next), PluginTaskState.Denied);
        }

        if (++_redirects > _limits.Redirects)
        {
            throw Problem("diag.task.many_redirects", _limits.Redirects);
        }

        if ((status == 303 && Method != "HEAD") || (status is 301 or 302 && Method == "POST"))
        {
            Method = "GET";
            Body = null;
        }

        Address = next;
        _hasLeft |= !NetworkPattern.OriginOf(next).Equals(_origin);
        return true;
    }

    public void Started(int status, IEnumerable<KeyValuePair<string, string>> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var text = new StringBuilder();
        foreach ((string name, string value) in headers)
        {
            text.Append(name.ToLowerInvariant()).Append(": ").Append(value.ReplaceLineEndings(" ")).Append('\n');
            if (text.Length > LargestHeaderText)
            {
                throw TooLarge(LargestHeaderText);
            }
        }

        lock (_gate)
        {
            string clean = _filter.Clean(text.ToString());
            string type = FindHeader(clean, "content-type");
            _decoder = EncodingOf(type).GetDecoder();
            _isWhole |= _request.Mode == PluginAnswerMode.Events && !HoldsEvents(status, type);
            _call.Deliver(PluginTaskNewsKind.Started, status, clean);
        }
    }

    public void Receive(ReadOnlySpan<byte> bytes)
    {
        lock (_gate)
        {
            if (_whole.Length + _events.Length + _call.Unseen + bytes.Length > _limits.AnswerBytes)
            {
                throw TooLarge(_limits.AnswerBytes);
            }

            if (_isWhole)
            {
                _whole.Write(bytes);
            }
            else
            {
                Pass(_filter.Push(Decode(bytes, isLast: false)));
            }
        }
    }

    public void ReceiveMessage(ReadOnlySpan<byte> bytes, bool isText, bool isComplete)
    {
        lock (_gate)
        {
            if (_whole.Length + _call.Unseen + bytes.Length > _limits.AnswerBytes)
            {
                throw TooLarge(_limits.AnswerBytes);
            }

            _whole.Write(bytes);
            if (isComplete)
            {
                byte[] message = _whole.ToArray();
                _whole.SetLength(0);
                Deliver(
                    PluginTaskNewsKind.Message,
                    isText ? _filter.Clean(Encoding.UTF8.GetString(message)) : Convert.ToBase64String(_filter.Clean(message)),
                    isText ? "text" : "binary");
            }
        }
    }

    public async IAsyncEnumerable<PluginSocketMessage> GetMessagesToSend([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (PluginSocketMessage message in _outgoing.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            Interlocked.Add(ref _waiting, -message.Data.Length);
            yield return message;
        }
    }

    public PluginCallException Failure(PluginNetworkProblem problem)
    {
        NetworkPattern origin = NetworkPattern.OriginOf(Address);
        return problem switch
        {
            PluginNetworkProblem.UnknownHost => Problem("diag.task.unknown_host", origin),
            PluginNetworkProblem.Unreachable => Problem("diag.task.unreachable", origin),
            PluginNetworkProblem.Untrusted => Problem("diag.task.untrusted", origin),
            PluginNetworkProblem.Blocked => Problem("diag.task.blocked", origin, PluginTaskState.Denied),
            _ => Problem("diag.task.broken", origin),
        };
    }

    internal static string FindHeader(string headers, string name)
    {
        var values = new List<string>();
        foreach (ReadOnlySpan<char> line in headers.AsSpan().EnumerateLines())
        {
            int colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                values.Add(line[(colon + 1)..].Trim().ToString());
            }
        }

        return string.Join(", ", values);
    }

    internal string Clean(string text)
    {
        lock (_gate)
        {
            return _filter.Clean(text);
        }
    }

    internal void Post(PluginSocketMessage message)
    {
        if (Interlocked.Add(ref _waiting, message.Data.Length) > _limits.RequestBytes)
        {
            _call.Stop(PluginTaskState.TooLarge, _call.Say("diag.task.request_too_large", _limits.RequestBytes));
            return;
        }

        _outgoing.Writer.TryWrite(message);
    }

    internal void Finish()
    {
        if (IsSocket)
        {
            return;
        }

        lock (_gate)
        {
            if (!_isWhole)
            {
                Pass(_filter.Push(Decode([], isLast: true)) + _filter.Flush());
            }
            else if (_whole.Length > 0)
            {
                byte[] whole = _whole.ToArray();
                Piece(_request.Mode == PluginAnswerMode.Base64
                    ? Convert.ToBase64String(_filter.Clean(whole))
                    : _filter.Clean(Decode(whole, isLast: true)));
            }
        }
    }

    private static bool IsSocketAddress(Uri address) => address.Scheme is "ws" or "wss";

    private static bool HoldsEvents(int status, string contentType) =>
        contentType.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase)
        || (status is >= 200 and < 300 && !contentType.Contains("json", StringComparison.OrdinalIgnoreCase));

    private string Decode(ReadOnlySpan<byte> bytes, bool isLast)
    {
        var characters = new char[_decoder.GetCharCount(bytes, isLast)];
        _decoder.GetChars(bytes, characters, isLast);
        bool startsWithMark = !_hasText && characters is ['\uFEFF', ..];
        _hasText |= characters.Length > 0;
        return new string(characters, startsWithMark ? 1 : 0, characters.Length - (startsWithMark ? 1 : 0));
    }

    private void Pass(string text)
    {
        if (_request.Mode == PluginAnswerMode.Events)
        {
            _events.Push(text);
        }
        else if (text.Length > 0)
        {
            Piece(text);
        }
    }

    private void Piece(string text, string name = "", string id = "") => Deliver(PluginTaskNewsKind.Piece, text, name, id);

    private void Deliver(PluginTaskNewsKind kind, string text, string name, string id = "")
    {
        if (_call.Unseen > _limits.AnswerBytes)
        {
            throw TooLarge(_limits.AnswerBytes);
        }

        _call.Deliver(kind, 0, text, name, id);
    }

    private PluginCallException TooLarge(int limit) => Problem("diag.task.answer_too_large", limit, PluginTaskState.TooLarge);

    private PluginCallException Problem(string key, object about, PluginTaskState state = PluginTaskState.Failed) =>
        new(Clean(_call.Say(key, about))) { State = state };

    private static Encoding EncodingOf(string contentType)
    {
        int at = contentType.IndexOf("charset=", StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return Encoding.UTF8;
        }

        string name = contentType[(at + 8)..].Split(';', ',')[0].Trim().Trim('"', '\'');
        try
        {
            return Encoding.GetEncoding(name);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return Encoding.UTF8;
        }
    }
}
