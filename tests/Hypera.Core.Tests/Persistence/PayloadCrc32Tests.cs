using Hypera.Persistence;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Persistence;

public class PayloadCrc32Tests
{
    [Fact]
    public void Compute_IsTheSameAsTheBytewiseCrc_AtEveryLengthAndOffset()
    {
        var data = new byte[4096];
        new Random(5).NextBytes(data);
        for (int offset = 0; offset < 17; offset++)
        {
            for (int length = 0; length <= 400; length++)
            {
                ReadOnlySpan<byte> part = data.AsSpan(offset, length);
                Assert.Equal(Crc32Helper.Compute(part), PayloadCrc32.Compute(part));
            }
        }

        Assert.Equal(Crc32Helper.Compute(data), PayloadCrc32.Compute(data));
        Assert.Equal(0xCBF43926u, PayloadCrc32.Compute("123456789"u8));
    }
}
