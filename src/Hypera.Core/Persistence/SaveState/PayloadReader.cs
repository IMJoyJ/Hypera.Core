using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace Hypera.Persistence;

internal sealed class PayloadReader(byte[] buffer)
{
    private int _position;

    public int Position
    {
        get => _position;
        set => _position = value;
    }

    public int Remaining => buffer.Length - _position;

    public bool ReadBoolean() => ReadByte() != 0;

    public byte ReadByte() => Take(1)[0];

    public ushort ReadUInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

    public int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

    public uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

    public long ReadInt64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

    public float ReadSingle() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));

    public void ReadInt64s(long[] values)
    {
        if (BitConverter.IsLittleEndian)
        {
            Span<byte> bytes = MemoryMarshal.AsBytes(values.AsSpan());
            Take(bytes.Length).CopyTo(bytes);
            return;
        }

        for (int i = 0; i < values.Length; i++)
        {
            values[i] = ReadInt64();
        }
    }

    public int Read(Span<byte> destination)
    {
        int count = Math.Min(destination.Length, Remaining);
        Take(count).CopyTo(destination);
        return count;
    }

    public byte[] ReadBytes(int count) => Take(Math.Min(count, Remaining)).ToArray();

    public string ReadUtf8(int count) => Encoding.UTF8.GetString(Take(count));

    private ReadOnlySpan<byte> Take(int count)
    {
        if (count > buffer.Length - _position)
        {
            _position = buffer.Length;
            throw new EndOfStreamException("Unable to read beyond the end of the stream.");
        }

        var span = new ReadOnlySpan<byte>(buffer, _position, count);
        _position += count;
        return span;
    }
}
