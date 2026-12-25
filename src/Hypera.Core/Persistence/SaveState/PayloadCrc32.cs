using System.Buffers.Binary;
using Hypera.VirtualFs;

namespace Hypera.Persistence;

internal static class PayloadCrc32
{
    private static readonly uint[] Tables = BuildTables();

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint[] t = Tables;
        uint crc = Crc32Helper.Initial;
        while (data.Length >= 8)
        {
            uint low = BinaryPrimitives.ReadUInt32LittleEndian(data) ^ crc;
            uint high = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            crc = t[0x700 + (int)(low & 0xFF)] ^ t[0x600 + (int)((low >> 8) & 0xFF)]
                ^ t[0x500 + (int)((low >> 16) & 0xFF)] ^ t[0x400 + (int)(low >> 24)]
                ^ t[0x300 + (int)(high & 0xFF)] ^ t[0x200 + (int)((high >> 8) & 0xFF)]
                ^ t[0x100 + (int)((high >> 16) & 0xFF)] ^ t[(int)(high >> 24)];
            data = data[8..];
        }

        return Crc32Helper.Finalize(Crc32Helper.Update(crc, data));
    }

    private static uint[] BuildTables()
    {
        uint[] t = new uint[8 * 256];
        Span<byte> one = stackalloc byte[1];
        for (int i = 0; i < 256; i++)
        {
            one[0] = (byte)i;
            t[i] = Crc32Helper.Update(0u, one);
        }

        for (int i = 256; i < t.Length; i++)
        {
            t[i] = t[(int)(t[i - 256] & 0xFF)] ^ (t[i - 256] >> 8);
        }

        return t;
    }
}
