// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Protocol.Packets;

public sealed record SCanCreateUserPacket(bool Ok)
{
    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode, 8);
        writer.WriteBool(Ok);
        return writer.ToArray();
    }
}

public sealed record CCheckUserNamePacket(string Name)
{
    public static CCheckUserNamePacket Decode(ReadOnlySpan<byte> fullPacket)
    {
        var reader = new PacketReader(fullPacket);
        ushort nameOffset = reader.ReadUInt16();
        return new CCheckUserNamePacket(reader.ReadUtf16StringAt(nameOffset));
    }
}

public sealed record SCheckUserNamePacket(bool Ok)
{
    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode, 8);
        writer.WriteBool(Ok);
        return writer.ToArray();
    }
}

public sealed record CStrEvaluateListPacket(string Name, uint Type)
{
    public static CStrEvaluateListPacket Decode(ReadOnlySpan<byte> fullPacket)
    {
        var reader = new PacketReader(fullPacket);
        ushort nameOffset = reader.ReadUInt16();
        uint type = reader.Remaining >= 4 ? reader.ReadUInt32() : 1u;
        return new CStrEvaluateListPacket(reader.ReadUtf16StringAt(nameOffset), type);
    }
}

public sealed record SStrEvaluateListPacket(string Name, uint Type, uint Result = 0)
{
    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode, 64);
        int nameOffsetPos = writer.ReserveOffset();
        writer.WriteUInt32(Type);
        writer.WriteUInt32(Result); // 0 = OK
        writer.PatchOffsetHere(nameOffsetPos);
        writer.WriteUtf16String(Name);
        return writer.ToArray();
    }
}

public sealed record CCreateUserPacket(
    string Name,
    byte[] Details,
    byte[] Shape,
    int Gender,
    int Race,
    int Class,
    byte[] Appearance,
    bool IsSecondCharacter,
    int Appearance2)
{
    public static CCreateUserPacket Decode(ReadOnlySpan<byte> fullPacket)
    {
        var reader = new PacketReader(fullPacket);
        ushort nameOffset = reader.ReadUInt16();
        ushort detailsOffset = reader.ReadUInt16();
        ushort detailsCount = reader.ReadUInt16();
        ushort shapeOffset = reader.ReadUInt16();
        ushort shapeCount = reader.ReadUInt16();

        int gender = reader.ReadInt32();
        int race = reader.ReadInt32();
        int charClass = reader.ReadInt32();
        byte[] appearance = reader.ReadBytes(8).ToArray();
        bool isSecond = reader.ReadBool();
        int appearance2 = reader.Remaining >= 4 ? reader.ReadInt32() : 100;

        string name = reader.ReadUtf16StringAt(nameOffset);
        byte[] details = reader.ReadBytesAt(detailsOffset, detailsCount).ToArray();
        byte[] shape = reader.ReadBytesAt(shapeOffset, shapeCount).ToArray();

        return new CCreateUserPacket(name, details, shape, gender, race, charClass, appearance, isSecond, appearance2);
    }
}

public sealed record SCreateUserPacket(bool Ok)
{
    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode, 8);
        writer.WriteBool(Ok);
        return writer.ToArray();
    }
}

public sealed record CDeleteUserPacket(int CharacterId)
{
    public static CDeleteUserPacket Decode(ReadOnlySpan<byte> fullPacket)
    {
        var reader = new PacketReader(fullPacket);
        return new CDeleteUserPacket(reader.ReadInt32());
    }
}

public sealed record SDeleteUserPacket(bool Ok)
{
    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode, 8);
        writer.WriteBool(Ok);
        return writer.ToArray();
    }
}

public sealed record CChangeUserLobbySlotIdPacket(IReadOnlyList<(int CharacterId, int LobbySlot)> Positions)
{
    public static CChangeUserLobbySlotIdPacket Decode(ReadOnlySpan<byte> fullPacket)
    {
        var reader = new PacketReader(fullPacket);
        ushort count = reader.ReadUInt16();
        ushort nextOffset = reader.ReadUInt16();

        var list = new List<(int, int)>(count);
        for (int i = 0; i < count && nextOffset != 0; i++)
        {
            reader.Position = nextOffset;
            _ = reader.ReadUInt16(); // here
            nextOffset = reader.ReadUInt16();
            int dbId = reader.ReadInt32();
            int slot = reader.ReadInt32();
            list.Add((dbId, slot));
        }

        return new CChangeUserLobbySlotIdPacket(list);
    }
}

public sealed record CSelectUserPacket(int CharacterId, byte Unknown1)
{
    public static CSelectUserPacket Decode(ReadOnlySpan<byte> fullPacket)
    {
        var reader = new PacketReader(fullPacket);
        int id = reader.ReadInt32();
        byte unk = reader.Remaining >= 1 ? reader.ReadByte() : (byte)0;
        return new CSelectUserPacket(id, unk);
    }
}

public sealed record SSelectUserPacket(byte Unknown1 = 1, ushort Unknown2 = 0, ulong Unknown3 = 0)
{
    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode, 24);
        writer.WriteByte(Unknown1);
        writer.WriteUInt16(Unknown2);
        writer.WriteUInt64(Unknown3);
        return writer.ToArray();
    }
}

public sealed record LobbyCharacterEntry
{
    public required int Id { get; init; }
    public required string Name { get; init; }
    public required int Gender { get; init; }
    public required int Race { get; init; }
    public required int Class { get; init; }
    public required byte[] Appearance { get; init; } // 8 bytes
    public required byte[] Details { get; init; }    // 32 bytes
    public required byte[] Shape { get; init; }      // 64 bytes
    public int Appearance2 { get; init; } = 100;
    public int Level { get; init; } = 1;
    public long Hp { get; init; } = 500;
    public int Mp { get; init; } = 500;
    public int WorldId { get; init; } = 1;
    public int GuardId { get; init; } = 2;
    public int SectionId { get; init; } = 8;
    public long LastLogoutTime { get; init; }
    public int LobbySlot { get; init; } = 1;
    public string GuildName { get; init; } = string.Empty;
    public int AchievementPoints { get; init; }
    public int Laurel { get; init; } = -1;
    public float ItemLevel { get; init; }
    public uint AdventureCoins { get; init; } = 1000;
    public uint AdventureCoinsMax { get; init; } = 1000;
    public uint WeaponEnchant { get; init; }
    public IReadOnlyDictionary<uint, uint>? EquippedItems { get; init; }
}

/// <summary>
/// Full S_GET_USER_LIST.21 (GF 115.02 / patch 104+) encoder supporting 0..N characters
/// with appearance, details, shape, equipment, item level, achievements, and adventure coins.
/// </summary>
public sealed record SGetUserListPacket(IReadOnlyList<LobbyCharacterEntry> Characters, int MaxCharacters = 8)
{
    public byte[] Encode(ushort opcode)
    {
        var writer = new PacketWriter(opcode, 64 + Characters.Count * 512);

        // Header
        writer.WriteUInt16((ushort)Characters.Count);
        int firstCharOffsetPos = writer.ReserveOffset();

        writer.WriteBool(false); // veteran
        writer.WriteInt32(0);    // bonus_buf_sec
        writer.WriteInt32(MaxCharacters);
        writer.WriteBool(true);  // first
        writer.WriteBool(false); // more
        writer.WriteInt32(0);    // left_del_time_account_over
        writer.WriteInt32(40);   // deletion_section_classify_level
        writer.WriteInt32(0);    // delete_character_expire_hour1
        writer.WriteInt32(24);   // delete_character_expire_hour2

        int prevNextPos = -1;
        for (int i = 0; i < Characters.Count; i++)
        {
            var c = Characters[i];

            if (i == 0)
                writer.PatchOffsetHere(firstCharOffsetPos);
            else
                writer.PatchOffsetHere(prevNextPos);

            int here = writer.Position;
            writer.WriteUInt16((ushort)here);
            prevNextPos = writer.ReserveOffset();

            // Variable-field pointers inside this character entry (S_GET_USER_LIST.21)
            writer.WriteUInt16(0); // custom_strings count
            writer.WriteUInt16(0); // custom_strings offset

            int nameOffsetPos = writer.ReserveOffset();
            int detailsOffsetPos = writer.ReserveOffset();
            writer.WriteUInt16((ushort)c.Details.Length);
            int shapeOffsetPos = writer.ReserveOffset();
            writer.WriteUInt16((ushort)c.Shape.Length);
            int guildNameOffsetPos = writer.ReserveOffset();

            // Fixed character fields (S_GET_USER_LIST.21)
            writer.WriteUInt32((uint)c.Id);
            writer.WriteInt32(c.Gender);
            writer.WriteInt32(c.Race);
            writer.WriteInt32(c.Class);
            writer.WriteInt32(c.Level);
            writer.WriteInt64(c.Hp);
            writer.WriteInt32(c.Mp);
            writer.WriteInt32(c.WorldId);
            writer.WriteInt32(c.GuardId);
            writer.WriteInt32(c.SectionId);
            writer.WriteInt32(0); // dungeonGauntletDifficultyId (patch 104+)
            writer.WriteInt64(c.LastLogoutTime);
            writer.WriteBool(false); // isDeleting
            writer.WriteInt64(0);    // deleteTime
            writer.WriteInt32(0);    // deleteRemainSec

            // Equipped item IDs (12 ints: weapon, earring1, earring2, body, hand, feet, unk7, ring1, ring2, underwear, head, face)
            static int Equip(IReadOnlyDictionary<uint, uint>? eq, uint slot) =>
                eq is not null && eq.TryGetValue(slot, out uint itemId) ? (int)itemId : 0;

            writer.WriteInt32(Equip(c.EquippedItems, 1));  // weapon
            writer.WriteInt32(Equip(c.EquippedItems, 6));  // earring1
            writer.WriteInt32(Equip(c.EquippedItems, 7));  // earring2
            writer.WriteInt32(Equip(c.EquippedItems, 3));  // body
            writer.WriteInt32(Equip(c.EquippedItems, 4));  // hand
            writer.WriteInt32(Equip(c.EquippedItems, 5));  // feet
            writer.WriteInt32(0);                          // unkItem7
            writer.WriteInt32(Equip(c.EquippedItems, 8));  // ring1
            writer.WriteInt32(Equip(c.EquippedItems, 9));  // ring2
            writer.WriteInt32(Equip(c.EquippedItems, 11)); // underwear
            writer.WriteInt32(Equip(c.EquippedItems, 12)); // head
            writer.WriteInt32(Equip(c.EquippedItems, 13)); // face

            // 8-byte appearance customization
            byte[] app = new byte[8];
            Array.Copy(c.Appearance, app, Math.Min(c.Appearance.Length, 8));
            writer.WriteBytes(app);

            writer.WriteBool(false); // isSecondCharacter
            writer.WriteInt32(0);    // adminLevel
            writer.WriteBool(false); // isBanned
            writer.WriteInt64(0);    // banEndTime
            writer.WriteInt32(0);    // banRemainSec
            writer.WriteInt32(0);    // canUseStatus

            // 10 models + 13 dyes + 6 styles (head, face, back, weapon, body, footprint) + styleBodyDye + weaponEnchant = 31 ints
            for (int k = 0; k < 23; k++) writer.WriteInt32(0);
            writer.WriteInt32(Equip(c.EquippedItems, 14)); // styleHead
            writer.WriteInt32(Equip(c.EquippedItems, 15)); // styleFace
            writer.WriteInt32(Equip(c.EquippedItems, 18)); // styleBack
            writer.WriteInt32(Equip(c.EquippedItems, 16)); // styleWeapon
            writer.WriteInt32(Equip(c.EquippedItems, 17)); // styleBody
            writer.WriteInt32(Equip(c.EquippedItems, 21)); // styleFootprint
            writer.WriteInt32(0);                          // styleBodyDye
            writer.WriteUInt32(c.WeaponEnchant);           // weaponEnchant

            writer.WriteInt64(0);       // restBonusXp
            writer.WriteInt64(100_000); // maxRestBonusXp (non-zero so client doesn't display 0/0 = -nan)
            writer.WriteBool(true);     // showFace

            // 3x style transforms (head, face, back): scale(f32=1.0), rot(3xi16), trans(3xf32), debugTrans(3xf32)
            for (int t = 0; t < 3; t++)
            {
                writer.WriteSingle(1.0f);
                writer.WriteInt16(0); writer.WriteInt16(0); writer.WriteInt16(0);
                writer.WriteSingle(0f); writer.WriteSingle(0f); writer.WriteSingle(0f);
                writer.WriteSingle(0f); writer.WriteSingle(0f); writer.WriteSingle(0f);
            }

            writer.WriteBool(false); // usedStyleHeadTransform
            writer.WriteBool(c.Level == 1); // isNewCharacter
            writer.WriteInt32(0);    // tutorialState
            writer.WriteBool(true);  // showStyle
            writer.WriteInt32(c.Appearance2);
            writer.WriteInt32(c.AchievementPoints);
            writer.WriteInt32(c.Laurel);
            // GF 115.02 has 18 additional fixed bytes between laurel and position (verified live via C_CHANGE_USER_LOBBY_SLOT_ID)
            writer.WriteBytes(new byte[18]);
            writer.WriteInt32(c.LobbySlot); // position (1..characterCount)
            writer.WriteInt32(0);           // guildLogoId
            writer.WriteInt32(0);           // awakeningLevel
            writer.WriteBool(false);        // hasBrokerSales
            writer.WriteUInt32(0);          // petAdventureStatus
            writer.WriteSingle(c.ItemLevel);
            writer.WriteUInt32(c.AdventureCoins);
            writer.WriteUInt32(c.AdventureCoinsMax);

            // Variable payloads for this character entry
            writer.PatchOffsetHere(nameOffsetPos);
            writer.WriteUtf16String(c.Name);

            writer.PatchOffsetHere(detailsOffsetPos);
            writer.WriteBytes(c.Details);

            writer.PatchOffsetHere(shapeOffsetPos);
            writer.WriteBytes(c.Shape);

            writer.PatchOffsetHere(guildNameOffsetPos);
            writer.WriteUtf16String(c.GuildName);
        }

        return writer.ToArray();
    }
}
