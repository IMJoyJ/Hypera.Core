using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Hypera.VirtualFs;

namespace Hypera.Persistence;

internal static class PayloadCrc32
{
    private static readonly uint[] Tables = BuildTables();

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint crc = Crc32Helper.Initial;
        if (data.Length >= 64 && Pclmulqdq.IsSupported && BitConverter.IsLittleEndian)
        {
            int whole = data.Length & ~15;
            crc = Fold(data[..whole]);
            data = data[whole..];
        }

        uint[] t = Tables;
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

    private static uint Fold(ReadOnlySpan<byte> data)
    {
        Vector128<ulong> x0 = Block(data, 0) ^ Vector128.Create((ulong)Crc32Helper.Initial, 0UL);
        Vector128<ulong> x1 = Block(data, 16);
        Vector128<ulong> x2 = Block(data, 32);
        Vector128<ulong> x3 = Block(data, 48);
        data = data[64..];

        Vector128<ulong> by64 = Vector128.Create(0x154442bd4UL, 0x1c6e41596UL);
        while (data.Length >= 64)
        {
            x0 = Step(x0, by64, Block(data, 0));
            x1 = Step(x1, by64, Block(data, 16));
            x2 = Step(x2, by64, Block(data, 32));
            x3 = Step(x3, by64, Block(data, 48));
            data = data[64..];
        }

        Vector128<ulong> by16 = Vector128.Create(0x1751997d0UL, 0x0ccaa009eUL);
        Vector128<ulong> x = Step(x0, by16, x1);
        x = Step(x, by16, x2);
        x = Step(x, by16, x3);
        while (data.Length >= 16)
        {
            x = Step(x, by16, Block(data, 0));
            data = data[16..];
        }

        Span<byte> last = stackalloc byte[16];
        x.AsByte().CopyTo(last);
        return Crc32Helper.Update(0u, last);
    }

    private static Vector128<ulong> Block(ReadOnlySpan<byte> data, int offset) =>
        MemoryMarshal.Read<Vector128<ulong>>(data[offset..]);

    private static Vector128<ulong> Step(Vector128<ulong> x, Vector128<ulong> keys, Vector128<ulong> next) =>
        Pclmulqdq.CarrylessMultiply(x, keys, 0x00) ^ Pclmulqdq.CarrylessMultiply(x, keys, 0x11) ^ next;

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
