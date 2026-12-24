using System.Text;

namespace Hypera.Persistence;

// The OWNR section of the extension area: i32 count, then per entry u8 kind, the name, i32 canvas id, i32 owner
// (index into the plugin table of the header), i32 canvas number. A state in which no plugin has anything has no
// section.
public static partial class SaveStateCodec
{
    private const string ObjectOwnersTag = "OWNR";

    private static void WriteObjectOwners(BinaryWriter writer, ObjectOwnerSaveState[] owners)
    {
        if (owners.Length == 0)
        {
            SectionArea.WriteEmpty(writer);
            return;
        }

        using var buffer = new MemoryStream();
        using (var section = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            section.Write(owners.Length);
            foreach (ObjectOwnerSaveState entry in owners)
            {
                section.Write((byte)entry.Kind);
                WriteString(section, entry.Name);
                section.Write(entry.CanvasId);
                section.Write(entry.Owner);
                section.Write(entry.CanvasNumber);
            }
        }

        SectionArea.WriteRequired(writer, ObjectOwnersTag, 1, buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }

    private static ObjectOwnerSaveState[] ReadObjectOwners(BinaryReader reader, SaveStateReadOptions opts)
    {
        int count = ReadBoundedCount(reader, opts.MaxCollectionCount, "Object owner count");
        var owners = new ObjectOwnerSaveState[count];
        for (int i = 0; i < count; i++)
        {
            owners[i] = new ObjectOwnerSaveState(
                (SavedObjectKind)reader.ReadByte(),
                ReadString(reader, opts),
                reader.ReadInt32(),
                reader.ReadInt32(),
                reader.ReadInt32());
        }

        return owners;
    }
}
