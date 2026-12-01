// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Protocol.Packets;

public static class TeraTemplateId
{
    /// <summary>
    /// Computes the TERA character template ID from (race, gender, class).
    /// Example: Castanic (3), Male (0), Sorcerer (4) -> 10705.
    /// </summary>
    public static uint Compute(int race, int gender, int charClass) =>
        (uint)(10000 + (race * 2 + gender + 1) * 100 + (charClass + 1));
}

/// <summary>
/// S_LOGIN: Initializes the local player entity in the client before S_LOAD_TOPO.
/// </summary>
public sealed record SLoginPacket
{
    public required ulong GameId { get; init; }
    public required int ServerId { get; init; }
    public required int DbId { get; init; }
    public required string Name { get; init; }
    public required uint TemplateId { get; init; }
    public required byte[] Appearance { get; init; } // 8 bytes
    public required byte[] Details { get; init; }    // 32 bytes
    public required byte[] Shape { get; init; }      // 64 bytes
    public int Appearance2 { get; init; } = 100;
    public short Level { get; init; } = 1;
    public bool Alive { get; init; } = true;
    public long Exp { get; init; }
    public long NextLevelExp { get; init; } = 500;
    public uint WeaponEnchant { get; init; }
    public IReadOnlyDictionary<uint, uint> EquippedItems { get; init; } = new Dictionary<uint, uint>();

    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode, 512);

        // Variable-field header pointers
        writer.WriteUInt16(0); // servants count
        writer.WriteUInt16(0); // servants offset
        int nameOffsetPos = writer.ReserveOffset();
        int detailsOffsetPos = writer.ReserveOffset();
        writer.WriteUInt16((ushort)Details.Length);
        int shapeOffsetPos = writer.ReserveOffset();
        writer.WriteUInt16((ushort)Shape.Length);

        // Identity & movement
        writer.WriteUInt32(TemplateId);
        writer.WriteUInt64(GameId);
        writer.WriteInt32(ServerId);
        writer.WriteInt32(DbId);
        writer.WriteInt32(0);   // action_mode
        writer.WriteBool(Alive);
        writer.WriteInt32(0);   // status
        writer.WriteInt32(50);  // walk_speed
        writer.WriteInt32(150); // run_speed

        // 8-byte appearance customization
        byte[] app = new byte[8];
        Array.Copy(Appearance, app, Math.Min(Appearance.Length, 8));
        writer.WriteBytes(app);

        writer.WriteBool(true);  // visible
        writer.WriteBool(false); // is_second_character
        writer.WriteInt16(Level);
        writer.WriteInt32(0);    // awakening_level

        // Gathering professions (4 ints + 1 short)
        writer.WriteInt32(0); // mineral
        writer.WriteInt32(0); // bug
        writer.WriteInt32(0); // herb
        writer.WriteInt32(0); // energy
        writer.WriteInt16(0); // pet

        // PvP & EXP
        writer.WriteInt32(0); // pvp_declared_count
        writer.WriteInt32(0); // pvp_kill_count
        writer.WriteInt64(Exp); // total_exp
        writer.WriteInt64(Exp); // level_exp
        writer.WriteInt64(Math.Max(1L, NextLevelExp)); // total_level_exp
        writer.WriteInt32(0); // ep_level
        writer.WriteInt64(0); // ep_exp
        writer.WriteInt32(0); // ep_daily_exp
        writer.WriteInt64(0); // rest_bonus_exp
        writer.WriteInt64(0); // max_rest_bonus_exp
        writer.WriteSingle(1.0f); // exp_bonus_percent
        writer.WriteSingle(1.0f); // drop_bonus_percent

        // Equipped items (7 ints: weapon, body, hand, feet, underwear, head, face)
        ReadOnlySpan<uint> appearanceSlots = [1, 3, 4, 5, 11, 12, 13];
        foreach (uint slot in appearanceSlots)
            writer.WriteUInt32(EquippedItems.GetValueOrDefault(slot));

        writer.WriteUInt64((ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds()); // server_time
        writer.WriteBool(false); // is_pvp_server
        writer.WriteUInt64(0);   // chat_ban_end_time
        writer.WriteInt32(0);    // title

        // Models (4) + Dyes (8) + weapon_enchant (1) = 13 ints
        for (int i = 0; i < 12; i++) writer.WriteInt32(0);
        writer.WriteUInt32(WeaponEnchant);

        writer.WriteBool(false); // is_world_event_target
        writer.WriteInt32(0);    // infamy
        writer.WriteBool(true);  // show_face

        // Style items (7 ints: head, face, back, weapon, body, footprint, body_dye)
        writer.WriteUInt32(EquippedItems.GetValueOrDefault(14u));
        writer.WriteUInt32(EquippedItems.GetValueOrDefault(15u));
        writer.WriteUInt32(EquippedItems.GetValueOrDefault(18u));
        writer.WriteUInt32(EquippedItems.GetValueOrDefault(16u));
        writer.WriteUInt32(EquippedItems.GetValueOrDefault(17u));
        writer.WriteUInt32(EquippedItems.GetValueOrDefault(21u));
        writer.WriteUInt32(0); // style_body_dye

        writer.WriteBool(true);  // show_style
        writer.WriteInt64(0);    // title_count
        writer.WriteInt32(Appearance2);
        writer.WriteSingle(1.0f); // scale
        writer.WriteInt32(0);     // guild_logo_id

        // Variable payloads
        writer.PatchOffsetHere(nameOffsetPos);
        writer.WriteUtf16String(Name);

        writer.PatchOffsetHere(detailsOffsetPos);
        writer.WriteBytes(Details);

        writer.PatchOffsetHere(shapeOffsetPos);
        writer.WriteBytes(Shape);

        return writer.ToArray();
    }
}

/// <summary>
/// S_LOAD_TOPO: Instructs the client to load a continent/zone at the given coordinates.
/// </summary>
public sealed record SLoadTopoPacket(int Zone, float X, float Y, float Z, bool DisableLoadingScreen = false)
{
    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode, 24);
        writer.WriteInt32(Zone);
        writer.WriteSingle(X);
        writer.WriteSingle(Y);
        writer.WriteSingle(Z);
        writer.WriteBool(DisableLoadingScreen);
        return writer.ToArray();
    }
}

/// <summary>
/// S_SPAWN_ME: Spawns the local player actor in the loaded world after C_LOAD_TOPO_FIN.
/// </summary>
public sealed record SSpawnMePacket(
    ulong GameId,
    float X,
    float Y,
    float Z,
    short Heading = 0,
    bool Alive = true,
    bool IsLord = false)
{
    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode, 32);
        writer.WriteUInt64(GameId);
        writer.WriteSingle(X);
        writer.WriteSingle(Y);
        writer.WriteSingle(Z);
        writer.WriteInt16(Heading);
        writer.WriteBool(Alive);
        writer.WriteBool(IsLord);
        return writer.ToArray();
    }
}

/// <summary>
/// S_CURRENT_CHANNEL: Reports the active zone and channel index to the client.
/// </summary>
public sealed record SCurrentChannelPacket(int Zone, int Channel = 1, int Density = 1, int Type = 1)
{
    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode, 24);
        writer.WriteInt32(Zone);
        writer.WriteInt32(Channel);
        writer.WriteInt32(Density);
        writer.WriteInt32(Type);
        return writer.ToArray();
    }
}

/// <summary>
/// C_PLAYER_LOCATION: Client movement update packet.
/// </summary>
public sealed record CPlayerLocationPacket(
    float X,
    float Y,
    float Z,
    short Heading,
    short LookDirection,
    float DestX,
    float DestY,
    float DestZ,
    int MoveType,
    ushort JumpDistance,
    byte InShuttle,
    uint Time)
{
    public static CPlayerLocationPacket Decode(ReadOnlySpan<byte> fullPacket)
    {
        var reader = new PacketReader(fullPacket);
        float x = reader.ReadSingle();
        float y = reader.ReadSingle();
        float z = reader.ReadSingle();
        short w = reader.ReadInt16();
        short look = reader.ReadInt16();
        float dx = reader.ReadSingle();
        float dy = reader.ReadSingle();
        float dz = reader.ReadSingle();
        int type = reader.ReadInt32();
        ushort jump = reader.ReadUInt16();
        byte shuttle = reader.ReadByte();
        uint time = reader.Remaining >= 4 ? reader.ReadUInt32() : 0u;
        return new CPlayerLocationPacket(x, y, z, w, look, dx, dy, dz, type, jump, shuttle, time);
    }
}

/// <summary>
/// S_USER_LOCATION: Broadcasts another player's movement to nearby clients.
/// </summary>
public sealed record SUserLocationPacket(
    ulong GameId,
    float X,
    float Y,
    float Z,
    short Heading,
    short LookDirection,
    short Speed,
    float DestX,
    float DestY,
    float DestZ,
    int MoveType,
    bool InShuttle = false)
{
    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode, 48);
        writer.WriteUInt64(GameId);
        writer.WriteSingle(X);
        writer.WriteSingle(Y);
        writer.WriteSingle(Z);
        writer.WriteInt16(Heading);
        writer.WriteInt16(LookDirection);
        writer.WriteInt16(Speed);
        writer.WriteSingle(DestX);
        writer.WriteSingle(DestY);
        writer.WriteSingle(DestZ);
        writer.WriteInt32(MoveType);
        writer.WriteBool(InShuttle);
        return writer.ToArray();
    }
}

/// <summary>
/// C_CHAT: Client chat message (note: client sends HTML-wrapped text like &lt;FONT&gt;hello&lt;/FONT&gt;).
/// </summary>
public sealed record CChatPacket(uint Channel, string Message)
{
    public static CChatPacket Decode(ReadOnlySpan<byte> fullPacket)
    {
        var reader = new PacketReader(fullPacket);
        ushort msgOffset = reader.ReadUInt16();
        uint channel = reader.ReadUInt32();
        string message = reader.ReadUtf16StringAt(msgOffset);
        return new CChatPacket(channel, message);
    }
}

/// <summary>
/// S_CHAT: Server chat broadcast message.
/// </summary>
public sealed record SChatPacket(
    uint Channel,
    ulong GameId,
    string AuthorName,
    string Message,
    bool IsGm = false,
    bool IsFounder = false)
{
    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode, 128);
        int nameOffsetPos = writer.ReserveOffset();
        int msgOffsetPos = writer.ReserveOffset();
        writer.WriteUInt32(Channel);
        writer.WriteUInt64(GameId);
        writer.WriteBool(false);     // isWorldEventTarget
        writer.WriteBool(IsGm);
        writer.WriteBool(IsFounder);

        writer.PatchOffsetHere(nameOffsetPos);
        writer.WriteUtf16String(AuthorName);

        writer.PatchOffsetHere(msgOffsetPos);
        writer.WriteUtf16String(Message);

        return writer.ToArray();
    }
}

public sealed record SResponseGamestatPongPacket
{
    public byte[] Encode(ushort opcode) => new PacketWriter(opcode, 4).ToArray();
}

public sealed record CSimpleTipRepeatCheckPacket(uint TipId)
{
    public static CSimpleTipRepeatCheckPacket Decode(ReadOnlySpan<byte> fullPacket)
    {
        var reader = new PacketReader(fullPacket);
        return new CSimpleTipRepeatCheckPacket(reader.Remaining >= 4 ? reader.ReadUInt32() : 0u);
    }
}

public sealed record SSimpleTipRepeatCheckPacket(uint TipId, bool Show = false)
{
    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode, 12);
        writer.WriteUInt32(TipId);
        writer.WriteBool(Show);
        return writer.ToArray();
    }
}

public sealed record SReturnToLobbyPacket
{
    public byte[] Encode(ushort opcode) => new PacketWriter(opcode, 4).ToArray();
}
