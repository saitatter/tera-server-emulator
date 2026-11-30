// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Protocol.Packets;

public readonly record struct VersionEntry(uint Index, uint Value);

/// <summary>
/// C_CHECK_VERSION (opcode 19900): First encrypted packet sent by the TERA client after key exchange.
/// Contains a linked array of (index, value) version identifiers (e.g. client version &amp; protocol version).
/// </summary>
public sealed record CCheckVersionPacket(IReadOnlyList<VersionEntry> Versions)
{
    public static CCheckVersionPacket Decode(ReadOnlySpan<byte> fullPacket)
    {
        var reader = new PacketReader(fullPacket);
        ushort count = reader.ReadUInt16();
        ushort nextOffset = reader.ReadUInt16();

        var versions = new List<VersionEntry>(count);
        for (int i = 0; i < count && nextOffset != 0; i++)
        {
            reader.Position = nextOffset;
            _ = reader.ReadUInt16(); // hereOffset
            nextOffset = reader.ReadUInt16();
            uint index = reader.ReadUInt32();
            uint value = reader.ReadUInt32();
            versions.Add(new VersionEntry(index, value));
        }

        return new CCheckVersionPacket(versions);
    }

    public byte[] Encode(ushort opcode = OpcodeMap.DefaultCCheckVersion)
    {
        var writer = new PacketWriter(opcode);
        writer.WriteUInt16((ushort)Versions.Count);
        int firstOffsetPos = writer.ReserveOffset();

        int prevNextPos = -1;
        for (int i = 0; i < Versions.Count; i++)
        {
            if (i == 0)
                writer.PatchOffsetHere(firstOffsetPos);
            else
                writer.PatchOffsetHere(prevNextPos);

            int here = writer.Position;
            writer.WriteUInt16((ushort)here);
            prevNextPos = writer.ReserveOffset();
            writer.WriteUInt32(Versions[i].Index);
            writer.WriteUInt32(Versions[i].Value);
        }

        return writer.ToArray();
    }
}

/// <summary>
/// S_CHECK_VERSION (opcode 19901): Server response indicating whether the client version is accepted.
/// </summary>
public sealed record SCheckVersionPacket(bool IsOk)
{
    public static SCheckVersionPacket Decode(ReadOnlySpan<byte> fullPacket)
    {
        var reader = new PacketReader(fullPacket);
        return new SCheckVersionPacket(reader.ReadBool());
    }

    public byte[] Encode(ushort opcode = OpcodeMap.DefaultSCheckVersion)
    {
        var writer = new PacketWriter(opcode, 8);
        writer.WriteBool(IsOk);
        return writer.ToArray();
    }
}
