// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Protocol.Packets;

/// <summary>
/// C_LOGIN_ARBITER: Sent by the client right after S_CHECK_VERSION(ok=true) to authenticate
/// the account and session ticket against the game server.
/// </summary>
public sealed record CLoginArbiterPacket(
    string AccountName,
    byte[] Ticket,
    uint Language,
    uint PatchVersion)
{
    public static CLoginArbiterPacket Decode(ReadOnlySpan<byte> fullPacket)
    {
        var reader = new PacketReader(fullPacket);
        ushort nameOffset = reader.ReadUInt16();
        ushort ticketOffset = reader.ReadUInt16();
        ushort ticketCount = reader.ReadUInt16();

        // Standard x64 layout has unknown/flag fields before language & patchVersion;
        // read safely depending on remaining header length.
        uint language = 0;
        uint patchVersion = 0;
        if (reader.Remaining >= 13)
        {
            _ = reader.ReadUInt32(); // unk1
            _ = reader.ReadByte();   // unk2
            language = reader.ReadUInt32();
            patchVersion = reader.ReadUInt32();
        }

        string name = reader.ReadUtf16StringAt(nameOffset);
        byte[] ticket = reader.ReadBytesAt(ticketOffset, ticketCount).ToArray();
        return new CLoginArbiterPacket(name, ticket, language, patchVersion);
    }
}

/// <summary>
/// S_LOGIN_ACCOUNT_INFO: Confirms account login and provides the server-side account name/ID.
/// </summary>
public sealed record SLoginAccountInfoPacket(string ServerName, ulong AccountId)
{
    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode);
        int nameOffsetPos = writer.ReserveOffset();
        writer.WriteUInt64(AccountId);
        writer.PatchOffsetHere(nameOffsetPos);
        writer.WriteUtf16String(ServerName);
        return writer.ToArray();
    }
}

/// <summary>
/// S_LOADING_SCREEN_CONTROL_INFO: Tells the client whether to use custom loading screen rules.
/// </summary>
public sealed record SLoadingScreenControlInfoPacket(bool EnableCustom)
{
    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode, 8);
        writer.WriteBool(EnableCustom);
        return writer.ToArray();
    }
}

/// <summary>
/// S_REMAIN_PLAY_TIME: Reports remaining play time (unlimited for private/local servers).
/// </summary>
public sealed record SRemainPlayTimePacket(uint Type = 6, uint Seconds = 0)
{
    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode, 16);
        writer.WriteUInt32(Type);
        writer.WriteUInt32(Seconds);
        return writer.ToArray();
    }
}

/// <summary>
/// S_LOGIN_ARBITER: Finalizes the arbiter login handshake.
/// </summary>
public sealed record SLoginArbiterPacket(bool Success = true)
{
    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode, 16);
        writer.WriteBool(Success);
        writer.WriteUInt32(0); // result code (0 = OK)
        return writer.ToArray();
    }
}

/// <summary>
/// S_GET_USER_LIST (empty): Minimal empty character list so the client enters the character lobby.
/// </summary>
public sealed record SGetUserListEmptyPacket(int MaxCharacters = 8)
{
    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode, 64);
        writer.WriteUInt16(0); // characters count
        writer.WriteUInt16(0); // characters offset
        writer.WriteByte(0);   // unk
        writer.WriteInt32(MaxCharacters);
        writer.WriteInt32(1);  // unk1
        writer.WriteInt16(0);  // unk2
        writer.WriteInt32(40); // max level / account tier hint
        writer.WriteInt32(0);  // unk3
        writer.WriteInt32(24); // unk4
        return writer.ToArray();
    }
}
