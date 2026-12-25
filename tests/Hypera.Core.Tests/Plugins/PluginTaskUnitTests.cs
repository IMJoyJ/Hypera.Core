using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text;
using Hypera.Plugins;
using Xunit;

namespace Hypera.Tests.Plugins;

public sealed class PluginTaskUnitTests
{
    private const string Secret = "sk-test-0123456789";

    private static NetworkPattern Pattern(string text)
    {
        Assert.True(NetworkPattern.TryParse(text, out NetworkPattern? pattern), text);
        return pattern;
    }

    private static readonly PluginNetworkAccess Access = new([Pattern("api.example.com"), Pattern("other.example.com")])
    {
        SecretHosts = new Dictionary<string, ImmutableArray<NetworkPattern>>
        {
            ["key"] = [Pattern("api.example.com")],
            ["unbound"] = [],
        }.ToFrozenDictionary(),
    };

    private static HttpRequest Request(string address = "https://api.example.com/v1", string method = "POST") => new(method, address);

    private static string? Refusal(HttpRequest request, PluginCallLimits? limits = null) =>
        Access.Refuse(request, limits ?? PluginCallLimits.Default, out _)?.Key;

    [Theory]
    [InlineData("Authorization", "Bearer x", null)]
    [InlineData("X-Api_Key.1", "a\tb ~", null)]
    [InlineData("Cookie", "", null)]
    [InlineData("Host", "evil.com", "diag.task.bad_header")]
    [InlineData("hOsT", "evil.com", "diag.task.bad_header")]
    [InlineData("Connection", "close", "diag.task.bad_header")]
    [InlineData("Content-Length", "0", "diag.task.bad_header")]
    [InlineData("Content-Type", "text/plain", "diag.task.bad_header")]
    [InlineData("Transfer-Encoding", "chunked", "diag.task.bad_header")]
    [InlineData("TE", "trailers", "diag.task.bad_header")]
    [InlineData("Trailer", "x", "diag.task.bad_header")]
    [InlineData("Upgrade", "websocket", "diag.task.bad_header")]
    [InlineData("Expect", "100-continue", "diag.task.bad_header")]
    [InlineData("Keep-Alive", "1", "diag.task.bad_header")]
    [InlineData("Accept-Encoding", "br", "diag.task.bad_header")]
    [InlineData("Proxy-Authorization", "x", "diag.task.bad_header")]
    [InlineData("PROXY-x", "x", "diag.task.bad_header")]
    [InlineData("Sec-WebSocket-Key", "x", "diag.task.bad_header")]
    [InlineData("", "x", "diag.task.bad_header")]
    [InlineData("X Y", "x", "diag.task.bad_header")]
    [InlineData("Host ", "x", "diag.task.bad_header")]
    [InlineData("X:", "x", "diag.task.bad_header")]
    [InlineData(":authority", "x", "diag.task.bad_header")]
    [InlineData("X\r\nHost", "x", "diag.task.bad_header")]
    [InlineData("X\u00E9", "x", "diag.task.bad_header")]
    [InlineData("X", "a\r\nHost: evil.com", "diag.task.bad_header")]
    [InlineData("X", "a\rb", "diag.task.bad_header")]
    [InlineData("X", "a\nb", "diag.task.bad_header")]
    [InlineData("X", "a\0b", "diag.task.bad_header")]
    [InlineData("X", "a\u007Fb", "diag.task.bad_header")]
    [InlineData("X", "a\u0085b", "diag.task.bad_header")]
    [InlineData("X", "a\u2028b", "diag.task.bad_header")]
    [InlineData("X", "\u00E9", "diag.task.bad_header")]
    public void AHeader_IsRefused_WhenTheEngineOwnsIt_OrItCouldBreakTheMessage(string name, string value, string? refusal) =>
        Assert.Equal(refusal, Refusal(Request() with { Headers = [new(name, value)] }));

    [Theory]
    [InlineData("GET", null)]
    [InlineData("PATCH", null)]
    [InlineData("PROPFIND", null)]
    [InlineData("CONNECT", "diag.task.bad_method")]
    [InlineData("TRACE", "diag.task.bad_method")]
    [InlineData("", "diag.task.bad_method")]
    [InlineData("GET /", "diag.task.bad_method")]
    [InlineData("GET\r\nHost: evil.com", "diag.task.bad_method")]
    [InlineData("G\u00C9T", "diag.task.bad_method")]
    public void AMethod_MustBeOneToken(string method, string? refusal) =>
        Assert.Equal(refusal, Refusal(Request(method: method)));

    [Theory]
    [InlineData("https://api.example.com/", "key", null)]
    [InlineData("wss://api.example.com/", "key", null)]
    [InlineData("https://other.example.com/", "key", "diag.task.secret_elsewhere")]
    [InlineData("https://other.example.com/", "unbound", "diag.task.secret_elsewhere")]
    [InlineData("https://api.example.com/", "KEY", "diag.HPX1149")]
    [InlineData("https://api.example.com/", "", "diag.HPX1149")]
    [InlineData("https://api.example.com/", "another", "diag.HPX1149")]
    [InlineData("https://evil.example.com/", "key", "diag.task.not_listed")]
    [InlineData("http://api.example.com/", "key", "diag.task.not_listed")]
    [InlineData("https://api.example.com@evil.com/", "key", "diag.task.bad_address")]
    [InlineData("https://api\u200D.example.com/", "key", "diag.task.bad_address")]
    public void ASecret_GoesOnlyWhereThePluginDeclaredIt(string address, string key, string? refusal) =>
        Assert.Equal(refusal, Refusal(Request(address) with { Headers = [new("Authorization", "Bearer ", key)] }));

    [Theory]
    [InlineData("text/plain\r\nHost: evil.com", null, 0, "diag.task.bad_header")]
    [InlineData("text/plain", "12345", 0, "diag.task.request_too_large")]
    [InlineData("text/plain", "\u00E9\u00E9\u00E9", 0, "diag.task.request_too_large")]
    [InlineData("text/plain", "1234", 4, "diag.task.bad_mode")]
    [InlineData("text/plain", "1234", -1, "diag.task.bad_mode")]
    [InlineData("text/plain", "1234", 3, null)]
    public void TheRestOfARequest_IsChecked(string contentType, string? body, int mode, string? refusal) =>
        Assert.Equal(refusal, Refusal(
            Request() with { ContentType = contentType, Body = body, Mode = (PluginAnswerMode)mode },
            new PluginCallLimits { RequestBytes = 4 }));

    private static SecretFilter Filter(params string[] secrets)
    {
        var filter = new SecretFilter();
        foreach (string secret in secrets)
        {
            filter.Add(secret);
        }

        return filter;
    }

    private static string Streamed(SecretFilter filter, params IEnumerable<string> pieces)
    {
        var text = new StringBuilder();
        foreach (string piece in pieces)
        {
            text.Append(filter.Push(piece));
        }

        return text.Append(filter.Flush()).ToString();
    }

    [Theory]
    [InlineData("abcd", "", "xxabcdyy", "xx***yy")]
    [InlineData("abcd", "", "abcdabcd", "******")]
    [InlineData("abab", "", "xababab.", "x***.")]
    [InlineData("aaaa", "", "aaaaaaaaaaa", "***")]
    [InlineData("abcd", "cdef", "abcdef", "***")]
    [InlineData("abcd", "cdef", "abcdcdef", "******")]
    [InlineData("aBcD", "", "xAbCdy", "x***y")]
    [InlineData("ab/c+d", "", "key=ab%2fc%2Bd ab\\/c+d ab/c\\u002Bd.", "key=*** *** ***.")]
    [InlineData("abcdef", "cdef", "abcdef", "***")]
    [InlineData("abcdefgh", "cdef", "abcdefgh", "***")]
    [InlineData("abcdefgh", "cdef", "abcdefgX", "ab***gX")]
    [InlineData("abcdefgh", "abcd", "abcdefg", "***efg")]
    [InlineData("abc", "", "abcabc", "abcabc")]
    [InlineData("abcd", "", "abc abd bcd ABC", "abc abd bcd ABC")]
    [InlineData("a***", "", "a***!", "***!")]
    public void ASecret_IsMasked_HoweverTheTextIsCut(string first, string second, string text, string clean)
    {
        Assert.Equal(clean, Filter(first, second).Clean(text));
        Assert.Equal(clean, Filter(second, first).Clean(text));
        for (int one = 0; one <= text.Length; one++)
        {
            for (int two = one; two <= text.Length; two++)
            {
                Assert.Equal(clean, Streamed(Filter(first, second), text[..one], text[one..two], text[two..]));
            }
        }

        Assert.Equal(clean, Streamed(Filter(first, second), text.Select(static c => c.ToString())));
    }

    [Fact]
    public void RandomPieces_AreMaskedAsASimpleModelMasksThem()
    {
        var random = new Random(61);
        string Word(int shortest, int longest) =>
            new([.. Enumerable.Range(0, random.Next(shortest, longest + 1)).Select(_ => "aab*"[random.Next(4)])]);

        for (int round = 0; round < 3000; round++)
        {
            string[] secrets = [.. Enumerable.Range(0, random.Next(1, 4)).Select(_ => Word(2, 7))];
            string text = string.Concat(Enumerable.Range(0, random.Next(8)).Select(_ => random.Next(2) == 0 ? Word(0, 5) : secrets[random.Next(secrets.Length)]));
            var pieces = new List<string>();
            for (int at = 0; at < text.Length;)
            {
                int length = Math.Min(text.Length - at, random.Next(0, 6));
                pieces.Add(text.Substring(at, length));
                at += length;
            }

            bool[] covered = new bool[text.Length];
            bool[] joined = new bool[text.Length];
            foreach (string secret in secrets.Where(static s => s.Length >= 4))
            {
                for (int at = 0; at + secret.Length <= text.Length; at++)
                {
                    if (string.CompareOrdinal(text, at, secret, 0, secret.Length) == 0)
                    {
                        covered.AsSpan(at, secret.Length).Fill(true);
                        joined.AsSpan(at + 1, secret.Length - 1).Fill(true);
                    }
                }
            }

            string expected = string.Concat(text.Select((c, i) => !covered[i] ? c.ToString() : joined[i] ? string.Empty : "***"));
            string bytes = string.Concat(text.Select((c, i) => covered[i] ? '*' : c));
            string context = $"{round}: [{string.Join(' ', secrets)}] {string.Join('|', pieces)}";

            Assert.True(expected == Filter(secrets).Clean(text), context);
            Assert.True(expected == Streamed(Filter(secrets), pieces), context);
            Assert.True(bytes == Encoding.UTF8.GetString(Filter(secrets).Clean(Encoding.UTF8.GetBytes(text))), context);
        }
    }

    [Fact]
    public void ALongRunOfASecret_IsNotHeldBack()
    {
        SecretFilter filter = Filter("aaaa");

        Assert.Equal("***", filter.Push(new string('a', 1000)));
        Assert.Equal(string.Empty, filter.Push(new string('a', 1000)));
        Assert.Equal("!", filter.Push("!"));
        Assert.Equal(string.Empty, filter.Flush());
    }

    private static List<(string Data, string Name, string Id)> Events(params IEnumerable<string> pieces)
    {
        var events = new List<(string, string, string)>();
        var stream = new ServerSentEvents((data, name, id) => events.Add((data, name, id)));
        foreach (string piece in pieces)
        {
            stream.Push(piece);
        }

        return events;
    }

    [Theory]
    [InlineData("data: a\n\n", "a,message,")]
    [InlineData("data:a\n\n", "a,message,")]
    [InlineData("data:  a\n\n", " a,message,")]
    [InlineData("data:\ta\n\n", "\ta,message,")]
    [InlineData("data: a: b\n\n", "a: b,message,")]
    [InlineData("data\n\n", ",message,")]
    [InlineData("data:\ndata:\n\n", "\n,message,")]
    [InlineData("data: a\ndata: b\n\n", "a\nb,message,")]
    [InlineData("data: a\rdata: b\r\r", "a\nb,message,")]
    [InlineData("data: a\r\ndata: b\r\n\r\n", "a\nb,message,")]
    [InlineData("data: a\n\rdata: b\n\n", "a,message,;b,message,")]
    [InlineData(": hello\n:data: x\ndata: a\n\n", "a,message,")]
    [InlineData("Data: x\n data: y\ndata : z\nretry: 5\nother\ndata: a\n\n", "a,message,")]
    [InlineData("event: tick\ndata: a\n\ndata: b\n\n", "a,tick,;b,message,")]
    [InlineData("event: tick\n\ndata: a\n\n", "a,message,")]
    [InlineData("event: tick\nevent:\ndata: a\n\n", "a,message,")]
    [InlineData("id: 1\ndata: a\n\ndata: b\n\n", "a,message,1;b,message,1")]
    [InlineData("id: 1\n\ndata: a\n\n", "a,message,1")]
    [InlineData("id: 1\ndata: a\n\nid\ndata: b\n\n", "a,message,1;b,message,")]
    [InlineData("id: 1\nid: 2\u00003\ndata: a\n\n", "a,message,1")]
    [InlineData("data: a\n", "")]
    [InlineData("data: a", "")]
    [InlineData("data: a\n\ndata: b\nevent: x", "a,message,")]
    public void AnEventStream_IsReadTheSame_HoweverItIsCut(string stream, string expected)
    {
        static string Shown(List<(string Data, string Name, string Id)> events) =>
            string.Join(';', events.Select(static e => $"{e.Data},{e.Name},{e.Id}"));

        Assert.Equal(expected, Shown(Events(stream)));
        for (int one = 0; one <= stream.Length; one++)
        {
            for (int two = one; two <= stream.Length; two++)
            {
                Assert.Equal(expected, Shown(Events(stream[..one], stream[one..two], stream[two..])));
            }
        }

        Assert.Equal(expected, Shown(Events(stream.Select(static c => c.ToString()))));
    }

    private static (PluginExchange Exchange, TaskNode Head) Exchange(
        PluginAnswerMode mode = PluginAnswerMode.Whole, string address = "https://api.example.com/v1")
    {
        var head = new TaskNode();
        var call = new PluginCall(1, "a.plugin", head, "en", static () => { });
        HttpRequest request = Request(address) with { Mode = mode, Headers = [new("Authorization", "Bearer ", "key")] };
        var exchange = new PluginExchange(call, request, new Uri(request.Address), Access, PluginCallLimits.Default);
        exchange.GetHeaders(static _ => Secret);
        return (exchange, head);
    }

    private static IEnumerable<PluginTaskNews> News(TaskNode head)
    {
        for (TaskNode? node = head.Next; node is not null; node = node.Next)
        {
            yield return node.News!;
        }
    }

    [Theory]
    [InlineData((int)PluginAnswerMode.Whole)]
    [InlineData((int)PluginAnswerMode.Pieces)]
    [InlineData((int)PluginAnswerMode.Events)]
    public void ASecretInAnAnswer_DoesNotReachTheScript(int mode)
    {
        byte[] answer = Encoding.UTF8.GetBytes($"data: {Secret}{Secret}\n\n");
        for (int cut = 0; cut <= answer.Length; cut++)
        {
            (PluginExchange exchange, TaskNode head) = Exchange((PluginAnswerMode)mode);
            exchange.Started(200, [new("X-Echo", Secret)]);
            exchange.Receive(answer.AsSpan(0, cut));
            exchange.Receive(answer.AsSpan(cut));
            exchange.Finish();

            string seen = string.Concat(News(head).Select(static n => n.Text + n.Name + n.EventId));
            Assert.DoesNotContain("0123", seen, StringComparison.Ordinal);
            Assert.Contains("***", seen, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ASecretSentBackAsAHeaderName_DoesNotReachTheScript()
    {
        var head = new TaskNode();
        var call = new PluginCall(1, "a.plugin", head, "en", static () => { });
        HttpRequest request = Request() with { Headers = [new("Authorization", "Bearer ", "key")] };
        var exchange = new PluginExchange(call, request, new Uri(request.Address), Access, PluginCallLimits.Default);
        exchange.GetHeaders(static _ => "SK-UPPER-KEY");

        exchange.Started(200, [new("SK-UPPER-KEY", "1")]);

        Assert.DoesNotContain("sk-upper-key", News(head).Single().Text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("https://api.example.com/v1", "wss://api.example.com/v1")]
    [InlineData("wss://api.example.com/v1", "https://api.example.com/v1")]
    public void ARedirect_CannotTurnACallIntoASocket_NorBack(string from, string to)
    {
        (PluginExchange exchange, _) = Exchange(address: from);

        Assert.Throws<PluginCallException>(() => exchange.TryRedirect(307, to));
        Assert.Equal(from, exchange.Address.AbsoluteUri);
        Assert.True(exchange.TryRedirect(307, from + "/2"));
    }

    [Theory]
    [InlineData("utf-7")]
    [InlineData("no-such-thing")]
    public void ACharsetThatCannotBeUsed_IsReadAsUtf8(string charset)
    {
        (PluginExchange exchange, TaskNode head) = Exchange();
        exchange.Started(200, [new("Content-Type", "text/plain; charset=" + charset)]);
        exchange.Receive(Encoding.UTF8.GetBytes("\u65E5+AGE-"));
        exchange.Finish();

        Assert.Equal("\u65E5+AGE-", News(head).Last().Text);
    }

    [Theory]
    [InlineData("ftp://x/" + Secret)]
    [InlineData("https://evil.com:0/" + Secret)]
    [InlineData("https://" + Secret + ".evil.com/")]
    public void ASecretSentBackInARedirect_DoesNotReachTheScript(string location)
    {
        (PluginExchange exchange, _) = Exchange();

        PluginCallException failure = Assert.Throws<PluginCallException>(() => exchange.TryRedirect(302, location));

        Assert.DoesNotContain(Secret, failure.Message, StringComparison.OrdinalIgnoreCase);
    }
}
