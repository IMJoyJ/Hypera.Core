using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;

namespace Hypera.Plugins;

[Flags]
public enum NetworkZones
{
    None = 0,
    Public = 1,
    Loopback = 2,
    Private = 4,
    LinkLocal = 8,
    CloudMetadata = 16,
    Reserved = 32,
}

public sealed record NetworkGuard
{
    private static readonly ImmutableArray<IPAddress> MetadataServers =
    [
        .. new[]
        {
            "169.254.169.254", "169.254.170.2", "169.254.170.23", "100.100.100.200", "168.63.129.16", "192.0.0.192",
            "fd00:ec2::254", "fd00:ec2::23", "fd20:ce::254", "fd00:c1::a9fe:a9fe",
        }.Select(IPAddress.Parse),
    ];

    private static readonly ImmutableArray<(IPNetwork Range, NetworkZones Zone)> Ranges =
    [
        .. new[]
        {
            ("127.0.0.0/8", NetworkZones.Loopback),
            ("10.0.0.0/8", NetworkZones.Private),
            ("172.16.0.0/12", NetworkZones.Private),
            ("192.168.0.0/16", NetworkZones.Private),
            ("100.64.0.0/10", NetworkZones.Private),
            ("169.254.0.0/16", NetworkZones.LinkLocal),
            ("0.0.0.0/8", NetworkZones.Reserved),
            ("192.0.0.0/24", NetworkZones.Reserved),
            ("192.0.2.0/24", NetworkZones.Reserved),
            ("192.88.99.0/24", NetworkZones.Reserved),
            ("198.18.0.0/15", NetworkZones.Reserved),
            ("198.51.100.0/24", NetworkZones.Reserved),
            ("203.0.113.0/24", NetworkZones.Reserved),
            ("224.0.0.0/3", NetworkZones.Reserved),
            ("0.0.0.0/0", NetworkZones.Public),
            ("::1/128", NetworkZones.Loopback),
            ("fc00::/7", NetworkZones.Private),
            ("fec0::/10", NetworkZones.Private),
            ("fe80::/10", NetworkZones.LinkLocal),
            ("2001::/23", NetworkZones.Reserved),
            ("2001:db8::/32", NetworkZones.Reserved),
            ("3fff::/20", NetworkZones.Reserved),
            ("2000::/3", NetworkZones.Public),
            ("::/0", NetworkZones.Reserved),
        }.Select(static r => (IPNetwork.Parse(r.Item1), r.Item2)),
    ];

    public static NetworkGuard PublicOnly { get; } = new();

    public static NetworkGuard Desktop { get; } = new()
    {
        Zones = NetworkZones.Public | NetworkZones.Loopback | NetworkZones.Private,
        AllowsLowPorts = true,
    };

    public NetworkZones Zones { get; init; } = NetworkZones.Public;

    public bool AllowsLowPorts { get; init; }

    public static NetworkZones ZoneOf(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (Translated(address) is { } translated)
        {
            return ZoneOf(translated);
        }

        if (MetadataServers.Any(server => server.GetAddressBytes().AsSpan().SequenceEqual(address.GetAddressBytes())))
        {
            return NetworkZones.CloudMetadata;
        }

        NetworkZones zone = Ranges.First(r => r.Range.Contains(address)).Zone;
        return TunnelEnds(address).Aggregate(zone, static (outer, end) => (NetworkZones)Math.Max((int)outer, (int)ZoneOf(end)));
    }

    public bool MayConnect(IPAddress address, int port) =>
        (Zones & ZoneOf(address)) != 0 && (AllowsLowPorts || port is 80 or 443 or >= 1024);

    private static IPAddress? Translated(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetworkV6
            && (BinaryPrimitives.ReadUInt64BigEndian(bytes), BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8)))
                is (0, 0x0000_FFFF or 0xFFFF_0000) or (0x0064_FF9B_0000_0000, 0)
                ? new(bytes.AsSpan(12))
                : null;
    }

    private static IEnumerable<IPAddress> TunnelEnds(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            yield break;
        }

        byte[] bytes = address.GetAddressBytes();
        if (bytes is [0x20, 0x02, ..])
        {
            yield return new(bytes.AsSpan(2, 4));
        }

        if (BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8)) is 0x0000_5EFE or 0x0200_5EFE)
        {
            yield return new(bytes.AsSpan(12));
        }
    }
}
