using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Hypera.Plugins;

public sealed record NetworkPattern
{
    private const string AnySubdomain = "*.";

    private NetworkPattern(bool isSecure, string host, int port, bool coversSubdomains)
    {
        IsSecure = isSecure;
        Host = host;
        Port = port;
        CoversSubdomains = coversSubdomains;
    }

    public bool IsSecure { get; }

    public string Host { get; }

    public int Port { get; }

    public bool CoversSubdomains { get; }

    public static bool TryParse(string text, [NotNullWhen(true)] out NetworkPattern? pattern)
    {
        ArgumentNullException.ThrowIfNull(text);
        pattern = null;
        int end = text.IndexOf("://", StringComparison.Ordinal);
        string scheme = end < 0 ? "https" : text[..end];
        string place = end < 0 ? text : text[(end + 3)..];
        bool covers = place.StartsWith(AnySubdomain, StringComparison.Ordinal);
        if (covers)
        {
            place = place[AnySubdomain.Length..];
        }

        if (place.AsSpan().ContainsAny("/\\?#@*% ")
            || !TryGetAddress($"{scheme}://{place}/", out Uri? address)
            || (covers && (address.HostNameType != UriHostNameType.Dns || !HostOf(address).Contains('.', StringComparison.Ordinal)))
            || (address.HostNameType == UriHostNameType.Dns
                && !(TryGetAddress($"{scheme}://{HostOf(address)}/", out Uri? bare) && bare.HostNameType == UriHostNameType.Dns)))
        {
            return false;
        }

        pattern = new(IsSecureScheme(address), HostOf(address), address.Port, covers);
        return true;
    }

    public static bool TryGetAddress(string? text, [NotNullWhen(true)] out Uri? address) =>
        Uri.TryCreate(text, UriKind.Absolute, out address)
        && address.Scheme is "https" or "http" or "wss" or "ws"
        && address.UserInfo.Length == 0
        && HasHost(address)
        && address.Port > 0;

    public static NetworkPattern OriginOf(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return new(IsSecureScheme(address), HostOf(address), address.Port, coversSubdomains: false);
    }

    public bool Matches(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        string host = HostOf(address);
        return IsSecureScheme(address) == IsSecure
            && address.Port == Port
            && (CoversSubdomains
                ? host.EndsWith("." + Host, StringComparison.Ordinal)
                : host.Equals(Host, StringComparison.Ordinal));
    }

    public override string ToString()
    {
        string host = Host.Contains(':', StringComparison.Ordinal) ? $"[{Host}]" : Host;
        string port = Port == (IsSecure ? 443 : 80) ? string.Empty : ":" + Port.ToString(CultureInfo.InvariantCulture);
        return $"{(IsSecure ? "https" : "http")}://{(CoversSubdomains ? AnySubdomain : string.Empty)}{host}{port}";
    }

    private static bool IsSecureScheme(Uri address) => address.Scheme is "https" or "wss";

    private static bool HasHost(Uri address)
    {
        try
        {
            return HostOf(address).Length > 0;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    private static string HostOf(Uri address) => address.IdnHost.TrimEnd('.').ToLowerInvariant();
}
