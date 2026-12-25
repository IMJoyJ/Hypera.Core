using System.Buffers.Binary;
using System.Net;
using Hypera.Plugins;
using Xunit;

namespace Hypera.Tests.Plugins;

public sealed class NetworkGuardTests
{
    private const NetworkZones Public = NetworkZones.Public;
    private const NetworkZones Loopback = NetworkZones.Loopback;
    private const NetworkZones Private = NetworkZones.Private;
    private const NetworkZones LinkLocal = NetworkZones.LinkLocal;
    private const NetworkZones Metadata = NetworkZones.CloudMetadata;
    private const NetworkZones Reserved = NetworkZones.Reserved;

    private const string AllOnes = "ffff:ffff:ffff:ffff:ffff:ffff:ffff";

    [Theory]
    [InlineData("8.8.8.8", Public)]
    [InlineData("0.0.0.0", Reserved)]
    [InlineData("0.255.255.255", Reserved)]
    [InlineData("1.0.0.0", Public)]
    [InlineData("9.255.255.255", Public)]
    [InlineData("10.0.0.0", Private)]
    [InlineData("10.255.255.255", Private)]
    [InlineData("11.0.0.0", Public)]
    [InlineData("100.63.255.255", Public)]
    [InlineData("100.64.0.0", Private)]
    [InlineData("100.127.255.255", Private)]
    [InlineData("100.128.0.0", Public)]
    [InlineData("126.255.255.255", Public)]
    [InlineData("127.0.0.0", Loopback)]
    [InlineData("127.0.0.1", Loopback)]
    [InlineData("127.255.255.255", Loopback)]
    [InlineData("128.0.0.0", Public)]
    [InlineData("169.253.255.255", Public)]
    [InlineData("169.254.0.0", LinkLocal)]
    [InlineData("169.254.255.255", LinkLocal)]
    [InlineData("169.255.0.0", Public)]
    [InlineData("172.15.255.255", Public)]
    [InlineData("172.16.0.0", Private)]
    [InlineData("172.31.255.255", Private)]
    [InlineData("172.32.0.0", Public)]
    [InlineData("191.255.255.255", Public)]
    [InlineData("192.0.0.0", Reserved)]
    [InlineData("192.0.0.8", Reserved)]
    [InlineData("192.0.0.170", Reserved)]
    [InlineData("192.0.0.255", Reserved)]
    [InlineData("192.0.1.0", Public)]
    [InlineData("192.0.1.255", Public)]
    [InlineData("192.0.2.0", Reserved)]
    [InlineData("192.0.2.255", Reserved)]
    [InlineData("192.0.3.0", Public)]
    [InlineData("192.88.98.255", Public)]
    [InlineData("192.88.99.0", Reserved)]
    [InlineData("192.88.99.2", Reserved)]
    [InlineData("192.88.99.255", Reserved)]
    [InlineData("192.88.100.0", Public)]
    [InlineData("192.167.255.255", Public)]
    [InlineData("192.168.0.0", Private)]
    [InlineData("192.168.255.255", Private)]
    [InlineData("192.169.0.0", Public)]
    [InlineData("198.17.255.255", Public)]
    [InlineData("198.18.0.0", Reserved)]
    [InlineData("198.19.255.255", Reserved)]
    [InlineData("198.20.0.0", Public)]
    [InlineData("198.51.99.255", Public)]
    [InlineData("198.51.100.0", Reserved)]
    [InlineData("198.51.100.255", Reserved)]
    [InlineData("198.51.101.0", Public)]
    [InlineData("203.0.112.255", Public)]
    [InlineData("203.0.113.0", Reserved)]
    [InlineData("203.0.113.255", Reserved)]
    [InlineData("203.0.114.0", Public)]
    [InlineData("223.255.255.255", Public)]
    [InlineData("224.0.0.0", Reserved)]
    [InlineData("239.255.255.255", Reserved)]
    [InlineData("240.0.0.0", Reserved)]
    [InlineData("255.255.255.255", Reserved)]
    [InlineData("::", Reserved)]
    [InlineData("::1", Loopback)]
    [InlineData("::2", Reserved)]
    [InlineData("::8.8.8.8", Reserved)]
    [InlineData("64:ff9b:1::1", Reserved)]
    [InlineData("100::1", Reserved)]
    [InlineData("100:0:0:1::1", Reserved)]
    [InlineData("1fff:" + AllOnes, Reserved)]
    [InlineData("2000::", Public)]
    [InlineData("2000:" + AllOnes, Public)]
    [InlineData("2001::", Reserved)]
    [InlineData("2001::1", Reserved)]
    [InlineData("2001:2::1", Reserved)]
    [InlineData("2001:10::1", Reserved)]
    [InlineData("2001:1ff:ffff:ffff:ffff:ffff:ffff:ffff", Reserved)]
    [InlineData("2001:200::", Public)]
    [InlineData("2001:db7:ffff:ffff:ffff:ffff:ffff:ffff", Public)]
    [InlineData("2001:db8::", Reserved)]
    [InlineData("2001:db8:ffff:ffff:ffff:ffff:ffff:ffff", Reserved)]
    [InlineData("2001:db9::", Public)]
    [InlineData("2001:4860:4860::8888", Public)]
    [InlineData("3ffe:" + AllOnes, Public)]
    [InlineData("3fff::", Reserved)]
    [InlineData("3fff:fff:ffff:ffff:ffff:ffff:ffff:ffff", Reserved)]
    [InlineData("3fff:1000::", Public)]
    [InlineData("3fff:" + AllOnes, Public)]
    [InlineData("4000::", Reserved)]
    [InlineData("5f00::1", Reserved)]
    [InlineData("fbff:" + AllOnes, Reserved)]
    [InlineData("fc00::", Private)]
    [InlineData("fdff:" + AllOnes, Private)]
    [InlineData("fe00::", Reserved)]
    [InlineData("fe7f:" + AllOnes, Reserved)]
    [InlineData("fe80::", LinkLocal)]
    [InlineData("fe80::1%12", LinkLocal)]
    [InlineData("febf:" + AllOnes, LinkLocal)]
    [InlineData("fec0::", Private)]
    [InlineData("feff:" + AllOnes, Private)]
    [InlineData("ff00::", Reserved)]
    [InlineData("ff02::1", Reserved)]
    [InlineData("ffff:" + AllOnes, Reserved)]
    public void AnAddress_HasTheZoneOfItsRange(string address, NetworkZones zone) =>
        Assert.Equal(zone, NetworkGuard.ZoneOf(IPAddress.Parse(address)));

    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("169.254.170.2")]
    [InlineData("169.254.170.23")]
    [InlineData("100.100.100.200")]
    [InlineData("168.63.129.16")]
    [InlineData("192.0.0.192")]
    [InlineData("fd00:ec2::254")]
    [InlineData("fd00:ec2::23")]
    [InlineData("fd20:ce::254")]
    [InlineData("fd00:c1::a9fe:a9fe")]
    public void AMetadataServer_IsNeverReachable_HoweverItIsWritten(string address)
    {
        IPAddress plain = IPAddress.Parse(address);
        var written = new List<IPAddress> { plain };
        if (plain.GetAddressBytes() is { Length: 4 } four)
        {
            written.AddRange(Carriers(four));
        }

        written.AddRange([.. written.Where(static a => a.GetAddressBytes().Length == 16).Select(static a => new IPAddress(a.GetAddressBytes(), 7))]);

        Assert.All(written, a =>
        {
            Assert.Equal(Metadata, NetworkGuard.ZoneOf(a));
            Assert.False(NetworkGuard.Desktop.MayConnect(a, 80), a.ToString());
            Assert.False(NetworkGuard.PublicOnly.MayConnect(a, 80), a.ToString());
        });
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("0.0.0.0")]
    [InlineData("10.0.0.1")]
    [InlineData("100.64.0.1")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.1.1")]
    [InlineData("172.16.0.1")]
    [InlineData("192.0.2.1")]
    [InlineData("192.168.0.1")]
    [InlineData("198.18.0.1")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    public void AnIPv4AddressInsideAnIPv6Address_CountsAsThatIPv4Address(string address)
    {
        IPAddress plain = IPAddress.Parse(address);

        Assert.All(Carriers(plain.GetAddressBytes()), a => Assert.True(
            NetworkGuard.ZoneOf(plain) == NetworkGuard.ZoneOf(a), $"{a} is {NetworkGuard.ZoneOf(a)}"));
    }

    [Theory]
    [InlineData("fd00::5efe:169.254.169.254", Metadata)]
    [InlineData("fd00::200:5efe:169.254.1.1", LinkLocal)]
    [InlineData("fd00::5efe:192.0.2.1", Reserved)]
    [InlineData("fd00::5efe:8.8.8.8", Private)]
    [InlineData("fe80::5efe:127.0.0.1", LinkLocal)]
    [InlineData("fe80::5efe:169.254.169.254", Metadata)]
    [InlineData("2002:808:808::5efe:127.0.0.1", Loopback)]
    [InlineData("2002:a00:1::5efe:8.8.8.8", Private)]
    public void AnEmbeddedAddress_NeverMakesAnAddressMoreOpen(string address, NetworkZones zone) =>
        Assert.Equal(zone, NetworkGuard.ZoneOf(IPAddress.Parse(address)));

    [Fact]
    public void EveryAddress_HasExactlyOneZone()
    {
        var random = new Random(1701);
        var bytes4 = new byte[4];
        var bytes16 = new byte[16];
        ReadOnlySpan<ulong> heads = [0, 0x0064_FF9B_0000_0000, 0x2002_7F00_0001_0000, 0x2001_0000_0000_0000, 0xFD00_0000_0000_0000, 0xFE80_0000_0000_0000];
        for (int i = 0; i < 20_000; i++)
        {
            random.NextBytes(bytes4);
            random.NextBytes(bytes16);
            if (i % 2 == 0)
            {
                BinaryPrimitives.WriteUInt64BigEndian(bytes16, heads[i % heads.Length]);
                BinaryPrimitives.WriteUInt32BigEndian(bytes16.AsSpan(8), (i % 3) switch { 0 => 0xFFFFu, 1 => 0x5EFEu, _ => 0u });
            }

            foreach (byte[] bytes in new[] { bytes4, bytes16 })
            {
                NetworkZones zone = NetworkGuard.ZoneOf(new IPAddress(bytes));
                Assert.True(Enum.IsDefined(zone) && int.PopCount((int)zone) == 1, $"{new IPAddress(bytes)} is {zone}");
            }
        }
    }

    [Theory]
    [InlineData("8.8.8.8", 80, true, true)]
    [InlineData("8.8.8.8", 443, true, true)]
    [InlineData("8.8.8.8", 1024, true, true)]
    [InlineData("8.8.8.8", 65535, true, true)]
    [InlineData("8.8.8.8", 22, false, true)]
    [InlineData("8.8.8.8", 25, false, true)]
    [InlineData("8.8.8.8", 79, false, true)]
    [InlineData("8.8.8.8", 81, false, true)]
    [InlineData("8.8.8.8", 444, false, true)]
    [InlineData("8.8.8.8", 1023, false, true)]
    [InlineData("127.0.0.1", 443, false, true)]
    [InlineData("::1", 11434, false, true)]
    [InlineData("::ffff:127.0.0.1", 11434, false, true)]
    [InlineData("10.0.0.1", 22, false, true)]
    [InlineData("fd00::1", 8080, false, true)]
    [InlineData("169.254.1.1", 443, false, false)]
    [InlineData("fe80::1", 443, false, false)]
    [InlineData("169.254.169.254", 80, false, false)]
    [InlineData("0.0.0.0", 443, false, false)]
    [InlineData("::", 443, false, false)]
    [InlineData("224.0.0.1", 443, false, false)]
    [InlineData("255.255.255.255", 443, false, false)]
    [InlineData("2001:db8::1", 443, false, false)]
    public void AGuard_AllowsOnlyItsZonesAndPorts(string address, int port, bool publicOnly, bool desktop)
    {
        Assert.Equal(publicOnly, NetworkGuard.PublicOnly.MayConnect(IPAddress.Parse(address), port));
        Assert.Equal(desktop, NetworkGuard.Desktop.MayConnect(IPAddress.Parse(address), port));
    }

    private static IEnumerable<IPAddress> Carriers(byte[] v4)
    {
        string hex = Convert.ToHexString(v4);
        string dotted = new IPAddress(v4).ToString();
        foreach (string prefix in new[] { "::ffff:", "::ffff:0:", "64:ff9b::", "2600::5efe:", "2600::200:5efe:" })
        {
            yield return IPAddress.Parse(prefix + dotted);
        }

        yield return IPAddress.Parse($"2002:{hex[..4]}:{hex[4..]}::1");
    }
}
