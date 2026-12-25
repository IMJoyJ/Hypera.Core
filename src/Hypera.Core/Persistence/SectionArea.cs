using System.Text;

namespace Hypera.Persistence;

// The extension area of .hss and .hrp files, laid out like the one of HEB v5. All integers are little-endian.
//   u32 sectionCount
//   per section: 4 bytes tag (ASCII), u16 flags (bit 0 = required), u16 section version, u64 length, payload
// A reader refuses a required section whose tag or version it does not know and skips an optional one.
internal static class SectionArea
{
    private const int MaxSectionCount = 1024;
    private const ushort Required = 1;

    public static void WriteEmpty(BinaryWriter writer) => writer.Write(0u);

    public static void Write(PayloadWriter writer, params ReadOnlySpan<(string Tag, bool IsRequired, byte[]? Payload)> sections)
    {
        uint count = 0;
        foreach ((_, _, byte[]? payload) in sections)
        {
            count += payload is null ? 0u : 1u;
        }

        writer.Write(count);
        foreach ((string tag, bool isRequired, byte[]? payload) in sections)
        {
            if (payload is not null)
            {
                writer.Write(Encoding.ASCII.GetBytes(tag));
                writer.Write(isRequired ? Required : (ushort)0);
                writer.Write((ushort)1);
                writer.Write((ulong)payload.Length);
                writer.Write(payload);
            }
        }
    }

    /// <summary>Reads past the area.</summary>
    /// <param name="reader">At the start of the area.</param>
    /// <param name="known">
    /// Takes the tag, the version and the length of a section, reads it and returns true, or leaves it and returns
    /// false.
    /// </param>
    /// <returns>The tag of a required section nobody took, or null when the file can be read.</returns>
    /// <exception cref="InvalidDataException">The area is damaged.</exception>
    public static string? Skip(BinaryReader reader, Func<string, ushort, int, bool>? known = null)
    {
        try
        {
            uint count = reader.ReadUInt32();
            if (count > MaxSectionCount)
            {
                throw new InvalidDataException($"Too many extension sections ({count}).");
            }

            var buffer = new byte[4096];
            for (uint i = 0; i < count; i++)
            {
                string tag = Encoding.ASCII.GetString(reader.ReadBytes(4));
                ushort flags = reader.ReadUInt16();
                ushort version = reader.ReadUInt16();
                ulong length = reader.ReadUInt64();
                if (known is not null && length <= int.MaxValue && known(tag, version, (int)length))
                {
                    continue;
                }

                if ((flags & Required) != 0)
                {
                    return tag;
                }

                // Read rather than seek: a replay may come from a stream that cannot seek.
                while (length > 0)
                {
                    int read = reader.Read(buffer, 0, (int)Math.Min(length, (ulong)buffer.Length));
                    if (read == 0)
                    {
                        throw new InvalidDataException($"Extension section '{tag}' is longer than the file.");
                    }

                    length -= (ulong)read;
                }
            }

            return null;
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Truncated extension area.", ex);
        }
    }
}
