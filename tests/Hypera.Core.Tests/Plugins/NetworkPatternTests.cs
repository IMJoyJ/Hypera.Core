using Hypera.Plugins;
using Xunit;

namespace Hypera.Tests.Plugins;

public sealed class NetworkPatternTests
{
    private static NetworkPattern Parsed(string text)
    {
        Assert.True(NetworkPattern.TryParse(text, out NetworkPattern? pattern), text);
        return pattern;
    }

    [Theory]
    [InlineData("example.com", "https://example.com")]
    [InlineData("EXAMPLE.Com", "https://example.com")]
    [InlineData("example.com.", "https://example.com")]
    [InlineData("example.com:443", "https://example.com")]
    [InlineData("example.com:", "https://example.com")]
    [InlineData("wss://example.com", "https://example.com")]
    [InlineData("WSS://example.com", "https://example.com")]
    [InlineData("ws://example.com", "http://example.com")]
    [InlineData("http://localhost:11434", "http://localhost:11434")]
    [InlineData("*.example.com", "https://*.example.com")]
    [InlineData("http://*.a.b:8080", "http://*.a.b:8080")]
    [InlineData("[::1]:8080", "https://[::1]:8080")]
    [InlineData("127.0.0.1", "https://127.0.0.1")]
    [InlineData("b\u00FCcher.example", "https://xn--bcher-kva.example")]
    public void APattern_SaysWhatItMatches(string text, string meaning)
    {
        NetworkPattern pattern = Parsed(text);

        Assert.Equal(meaning, pattern.ToString());
        Assert.Equal(pattern, Parsed(pattern.ToString()));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("https://")]
    [InlineData("ftp://example.com")]
    [InlineData("javascript://example.com")]
    [InlineData("file:///etc/passwd")]
    [InlineData("example.com/")]
    [InlineData("example.com/path")]
    [InlineData("example.com\\@evil.com")]
    [InlineData("example.com?x")]
    [InlineData("example.com#x")]
    [InlineData("user@example.com")]
    [InlineData("https://example.com@evil.com")]
    [InlineData("exa%6Dple.com")]
    [InlineData("[fe80::1%25eth0]")]
    [InlineData("exa mple.com")]
    [InlineData("example.com:0")]
    [InlineData("example.com:65536")]
    [InlineData("example.com:-1")]
    [InlineData("*")]
    [InlineData("*.")]
    [InlineData("*.com")]
    [InlineData("*.com.")]
    [InlineData("*.com..")]
    [InlineData("*.com\u3002")]
    [InlineData("*.com\uFF0E")]
    [InlineData("*.com\uFF61")]
    [InlineData("*..com")]
    [InlineData("*.localhost.")]
    [InlineData("*.*.example.com")]
    [InlineData("a.*.example.com")]
    [InlineData("*example.com")]
    [InlineData("*.127.0.0.1")]
    [InlineData("*.0.1")]
    [InlineData("*.[::1]")]
    [InlineData("1.")]
    [InlineData("127.0.0.1.")]
    [InlineData("*.0.1.")]
    [InlineData("*.168.0.1.")]
    [InlineData("*.0.1\u3002")]
    [InlineData("ex\u200Dample.com")]
    [InlineData("*.ex\u200Dample.com")]
    public void AWrongOrTooWidePattern_IsRefused(string text) =>
        Assert.False(NetworkPattern.TryParse(text, out NetworkPattern? pattern), $"{text} became {pattern}");

    [Theory]
    [InlineData("example.com", "https://example.com/a?b#c", true)]
    [InlineData("example.com", "wss://example.com/socket", true)]
    [InlineData("example.com", "HTTPS://EXAMPLE.COM:443/", true)]
    [InlineData("example.com", "https://example.com./", true)]
    [InlineData("example.com", "https://example.com/@evil.com", true)]
    [InlineData("example.com", "https://evil.com/?https://example.com", false)]
    [InlineData("example.com", "https://evil.com#@example.com", false)]
    [InlineData("example.com", "http://example.com/", false)]
    [InlineData("example.com", "ws://example.com/", false)]
    [InlineData("example.com", "ws://example.com:443/", false)]
    [InlineData("example.com", "https://example.com:444/", false)]
    [InlineData("example.com", "https://evil-example.com/", false)]
    [InlineData("example.com", "https://example.com.evil/", false)]
    [InlineData("example.com", "https://a.example.com/", false)]
    [InlineData("ws://example.com", "http://example.com/", true)]
    [InlineData("ws://example.com", "wss://example.com:80/", false)]
    [InlineData("*.example.com", "https://a.example.com/", true)]
    [InlineData("*.example.com", "https://a.b.EXAMPLE.com./", true)]
    [InlineData("*.example.com", "https://example.com/", false)]
    [InlineData("*.example.com", "https://evilexample.com/", false)]
    [InlineData("*.example.com", "https://a.example.com.evil/", false)]
    [InlineData("*.example.com", "https://a.example.com:8443/", false)]
    [InlineData("127.0.0.1", "https://2130706433/", true)]
    [InlineData("127.0.0.1", "https://0x7f.1/", true)]
    [InlineData("127.0.0.1", "https://017700000001/", true)]
    [InlineData("127.0.0.1", "https://[::ffff:127.0.0.1]/", false)]
    [InlineData("example.com", "https://2130706433/", false)]
    [InlineData("[::1]", "https://[0:0::1]/", true)]
    [InlineData("[fe80::1]", "https://[fe80::1%25eth0]/", false)]
    public void APattern_MatchesOnlyItsSchemePortAndHost(string pattern, string address, bool matches)
    {
        Assert.True(NetworkPattern.TryGetAddress(address, out Uri? uri), address);
        Assert.Equal(matches, Parsed(pattern).Matches(uri));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("example.com")]
    [InlineData("/relative")]
    [InlineData("//example.com/")]
    [InlineData("ftp://example.com/")]
    [InlineData("file://example.com/x")]
    [InlineData("https://")]
    [InlineData("https://./")]
    [InlineData("https://../")]
    [InlineData("https://user@example.com/")]
    [InlineData("https://example.com@evil.com/")]
    [InlineData("https://user:password@example.com/")]
    [InlineData("https://example.com%40evil.com/")]
    [InlineData("https://example.com:0/")]
    [InlineData("https://example.com:65536/")]
    [InlineData("https://exa mple.com/")]
    [InlineData("https:\\\\example.com\\a")]
    [InlineData("https://example.com\\@evil.com/")]
    [InlineData("https://evil.com\\@example.com/")]
    [InlineData("https://ex\u200Dample.com/")]
    [InlineData("https://evil.com\uFF0F.example.com/")]
    public void AnAddressThatCouldMislead_IsRefused(string? address) =>
        Assert.False(NetworkPattern.TryGetAddress(address, out Uri? uri), $"{address} became {uri?.AbsoluteUri}");

    [Theory]
    [InlineData("https://example.com\t.evil.com/")]
    [InlineData("https://exam\r\nple.com/")]
    [InlineData("https://example.com\n@evil.com/")]
    [InlineData("\t https://example.com/ \r\n")]
    [InlineData("https://example.com\u3002evil.com/")]
    [InlineData("https://example.com\uFF0Eevil.com/")]
    [InlineData("https://example.com\uFF61evil.com/")]
    [InlineData("https://example\u3002com/")]
    [InlineData("https://\uFF45\uFF58\uFF41\uFF4D\uFF50\uFF4C\uFF45.com/")]
    [InlineData("https://ex\u00ADample.com/")]
    [InlineData("https://ex\u200Dample.com/")]
    [InlineData("https://ex\u0430mple.com/")]
    [InlineData("https://example.com\u2044@evil.com/")]
    [InlineData("https://evil.com\uFF0F.example.com/")]
    [InlineData("https://evil.com\uFF03@example.com/")]
    [InlineData("https://%65xample.com/")]
    [InlineData("https://evil.com%2F.example.com/")]
    [InlineData("https://example.com%00.evil.com/")]
    [InlineData("https://example.com../")]
    public void AnAcceptedAddress_IsJudgedByTheHostItConnectsTo(string address)
    {
        NetworkPattern allowed = Parsed("example.com");
        NetworkPattern below = Parsed("*.example.com");
        if (!NetworkPattern.TryGetAddress(address, out Uri? uri))
        {
            return;
        }

        string host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        var again = new Uri(uri.AbsoluteUri);
        Assert.Equal((uri.IdnHost, uri.Port), (again.IdnHost, again.Port));
        Assert.Equal(host == "example.com", allowed.Matches(uri));
        Assert.Equal(host.EndsWith(".example.com", StringComparison.Ordinal), below.Matches(uri));
    }

    [Theory]
    [InlineData('a', 70)]
    [InlineData('a', 5000)]
    [InlineData('\u00FC', 70)]
    [InlineData('\u00FC', 5000)]
    public void AVeryLongHost_IsAnsweredWithoutAFailure(char letter, int length)
    {
        foreach (string host in new[] { new string(letter, length), string.Join('.', Enumerable.Repeat(new string(letter, 10), length / 10)) })
        {
            bool parsed = NetworkPattern.TryParse(host + ".example.com", out _);
            bool reachable = NetworkPattern.TryGetAddress($"https://{host}.example.com/", out Uri? uri);

            Assert.Equal(parsed, reachable);
            Assert.True(!reachable || Parsed("*.example.com").Matches(uri!));
        }
    }

    [Fact]
    public void RandomText_NeverFails_AndAParsedPatternIsStable()
    {
        string[] parts =
        [
            "http", "https", "ws", "://", ":", "/", "\\", ".", "..", "@", "%", "%2e", "[", "]", "*", "*.", "-", "_", "xn--", "a", "com", "1", "0x", "65536",
            " ", "\t", "\n", "\0", "\u3002", "\uFF0E", "\u00FC", "\u200D", "\uD800", "\uFFFD", "=", ";", "!", "'", "\"", "<", "{", "|", "^", "`",
        ];
        var random = new Random(2027);
        for (int i = 0; i < 20_000; i++)
        {
            string text = string.Concat(Enumerable.Range(0, random.Next(1, 9)).Select(_ => parts[random.Next(parts.Length)]));
            if (NetworkPattern.TryParse(text, out NetworkPattern? pattern))
            {
                Assert.True(NetworkPattern.TryParse(pattern.ToString(), out NetworkPattern? again) && again == pattern, $"{i}: {pattern}");
                Assert.False(pattern.CoversSubdomains && pattern.Host.Split('.') is not [_, _, ..], $"{i}: {pattern}");
            }

            if (NetworkPattern.TryGetAddress("https://" + text, out Uri? uri))
            {
                var reparsed = new Uri(uri.AbsoluteUri);
                Assert.True((uri.IdnHost, uri.Port) == (reparsed.IdnHost, reparsed.Port), $"{i}: {uri.IdnHost} {reparsed.IdnHost}");
                Assert.True(NetworkPattern.OriginOf(uri).Matches(uri), $"{i}");
            }
        }
    }
}
