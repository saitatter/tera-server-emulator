// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Protocol;
using Tera.Protocol.Packets;

namespace Tera.Protocol.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public void CheckVersionPackets_Roundtrip()
    {
        var original = new CCheckVersionPacket(
        [
            new VersionEntry(0, 387481),
            new VersionEntry(1, 11502)
        ]);

        byte[] wire = original.Encode();
        var decoded = CCheckVersionPacket.Decode(wire);

        Assert.Equal(2, decoded.Versions.Count);
        Assert.Equal(new VersionEntry(0, 387481), decoded.Versions[0]);
        Assert.Equal(new VersionEntry(1, 11502), decoded.Versions[1]);

        byte[] sWire = new SCheckVersionPacket(true).Encode();
        var sDecoded = SCheckVersionPacket.Decode(sWire);
        Assert.True(sDecoded.IsOk);
    }

    [Fact]
    public void PacketWriterAndReader_Utf16OffsetStringRoundtrip()
    {
        var writer = new PacketWriter(1234);
        int strOffset = writer.ReserveOffset();
        writer.WriteUInt32(0xDEADBEEF);
        writer.PatchOffsetHere(strOffset);
        writer.WriteUtf16String("Velika-115.02");

        byte[] wire = writer.ToArray();
        var reader = new PacketReader(wire);

        Assert.Equal(wire.Length, reader.Length);
        Assert.Equal(1234, reader.Opcode);

        ushort offset = reader.ReadUInt16();
        uint magic = reader.ReadUInt32();
        string text = reader.ReadUtf16StringAt(offset);

        Assert.Equal(0xDEADBEEFu, magic);
        Assert.Equal("Velika-115.02", text);
    }

    [Fact]
    public void OpcodeMap_LoadsFromTempMapFile()
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, """
                # TERA protocol map sample
                C_LOGIN_ARBITER = 25001
                S_LOGIN_ACCOUNT_INFO 25002
                """);

            var map = OpcodeMap.LoadFromFile(tempFile);
            Assert.True(map.TryGetOpcode("C_CHECK_VERSION", out ushort checkVer));
            Assert.Equal(19900, checkVer);
            Assert.True(map.TryGetOpcode("C_LOGIN_ARBITER", out ushort login));
            Assert.Equal(25001, login);
            Assert.Equal("S_LOGIN_ACCOUNT_INFO", map.GetNameOrHex(25002));
            Assert.False(map.TryGetName((ushort)GameOpcode.C_LOGIN_ARBITER, out _));

            File.AppendAllText(tempFile, "\nS_LOGIN_ARBITER = 25002\n");
            Assert.Throws<InvalidDataException>(() => OpcodeMap.LoadFromFile(tempFile));
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void OpcodeMap_CreateGf11502_ContainsCoreLoginOpcodes()
    {
        var map = OpcodeMap.CreateGf11502();
        Assert.True(map.TryGetOpcode("C_CHECK_VERSION", out ushort cCheck) && cCheck == 19900);
        Assert.True(map.TryGetOpcode("S_CHECK_VERSION", out ushort sCheck) && sCheck == 19901);
        Assert.True(map.TryGetOpcode("C_LOGIN_ARBITER", out ushort cLogin) && cLogin == 40075);
        Assert.True(map.TryGetOpcode("S_LOGIN_ARBITER", out ushort sLogin) && sLogin == 43140);
        Assert.True(map.TryGetOpcode("C_GET_USER_LIST", out ushort cUsers) && cUsers == 49866);
        Assert.True(map.TryGetOpcode("S_GET_USER_LIST", out ushort sUsers) && sUsers == 39197);
        Assert.True(map.TryGetOpcode("C_CREATE_USER", out ushort cCreate) && cCreate == 61692);
        Assert.True(map.TryGetOpcode("S_CREATE_USER", out ushort sCreate) && sCreate == 21098);
        Assert.True(map.TryGetOpcode("C_CHECK_USERNAME", out ushort cCheckName) && cCheckName == 30568);
        Assert.True(map.TryGetOpcode("S_CHECK_USERNAME", out ushort sCheckName) && sCheckName == 60519);
        Assert.True(map.TryGetOpcode("S_LOGIN", out ushort sEnter) && sEnter == 37454);
    }

    [Fact]
    public void CCreateUserPacket_DecodesKnownWireVector()
    {
        // Known x64 C_CREATE_USER body for character "Asuna" (prefixed with 4-byte header)
        byte[] body =
        [
            0x27, 0x00, 0x33, 0x00, 0x20, 0x00, 0x53, 0x00, 0x40, 0x00,
            0x01, 0x00, 0x00, 0x00, // gender = 1 (Female)
            0x04, 0x00, 0x00, 0x00, // race = 4 (Elin)
            0x0C, 0x00, 0x00, 0x00, // class = 12 (Valkyrie)
            0x65, 0x1E, 0x0B, 0x01, 0x09, 0x19, 0x04, 0x00, // appearance (8 bytes)
            0x00,                   // is_second_character = false
            0x64, 0x00, 0x00, 0x00, // appearance2 = 100
            0x41, 0x00, 0x73, 0x00, 0x75, 0x00, 0x6E, 0x00, 0x61, 0x00, 0x00, 0x00, // "Asuna\0"
            0x0D, 0x13, 0x1A, 0x08, 0x00, 0x00, 0x00, 0x00, 0x1F, 0x0A, 0x04, 0x00, 0x17, 0x0A, 0x00, 0x00,
            0x09, 0x00, 0x0C, 0x0D, 0x00, 0x00, 0x00, 0x00, 0x15, 0x1F, 0x0E, 0x16, 0x1D, 0x10, 0x10, 0x00,
            0x01, 0x13, 0x10, 0x13, 0x13, 0x10, 0x13, 0x13, 0x13, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
            0x10, 0x13, 0x0A, 0x00, 0x05, 0x0B, 0x10, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
        ];

        byte[] full = new byte[body.Length + 4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(full.AsSpan(0, 2), (ushort)full.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(full.AsSpan(2, 2), 61692);
        Buffer.BlockCopy(body, 0, full, 4, body.Length);

        var decoded = CCreateUserPacket.Decode(full);
        Assert.Equal("Asuna", decoded.Name);
        Assert.Equal(1, decoded.Gender);
        Assert.Equal(4, decoded.Race);
        Assert.Equal(12, decoded.Class);
        Assert.Equal(100, decoded.Appearance2);
        Assert.Equal(8, decoded.Appearance.Length);
        Assert.Equal(32, decoded.Details.Length);
        Assert.Equal(64, decoded.Shape.Length);
    }

    [Fact]
    public void SGetUserListPacket_EncodesCharacterListWithValidHeader()
    {
        var pkt = new SGetUserListPacket(
        [
            new LobbyCharacterEntry
            {
                Id = 1,
                Name = "TestHero",
                Gender = 0,
                Race = 0,
                Class = 0,
                Appearance = new byte[8],
                Details = new byte[32],
                Shape = new byte[64],
                LobbySlot = 1
            }
        ]);

        byte[] wire = pkt.Encode(39197);
        var reader = new PacketReader(wire);
        Assert.Equal(wire.Length, reader.Length);
        Assert.Equal(39197, reader.Opcode);
        Assert.Equal(1, reader.ReadUInt16()); // character count
        ushort firstOffset = reader.ReadUInt16();
        Assert.True(firstOffset >= 31);
    }

    [Fact]
    public void WorldPackets_TemplateIdAndSLoadTopoAndSSpawnMe_EncodeCleanly()
    {
        // Castanic (3), Male (0), Sorcerer (4) -> 10705
        Assert.Equal(10705u, TeraTemplateId.Compute(race: 3, gender: 0, charClass: 4));

        byte[] topo = new SLoadTopoPacket(5, 16260f, 1253f, -4410f).Encode(47256);
        var topoReader = new PacketReader(topo);
        Assert.Equal(21, topoReader.Length);
        Assert.Equal(47256, topoReader.Opcode);
        Assert.Equal(5, topoReader.ReadInt32());
        Assert.Equal(16260f, topoReader.ReadSingle());
        Assert.Equal(1253f, topoReader.ReadSingle());
        Assert.Equal(-4410f, topoReader.ReadSingle());
        Assert.False(topoReader.ReadBool());

        byte[] spawn = new SSpawnMePacket(0x00008000_00000001UL, 16260f, 1253f, -4410f, 0).Encode(64411);
        var spawnReader = new PacketReader(spawn);
        Assert.Equal(28, spawnReader.Length);
        Assert.Equal(64411, spawnReader.Opcode);

        byte[] login = new SLoginPacket
        {
            GameId = 0x00008000_00000001UL,
            ServerId = 2800,
            DbId = 1,
            Name = "Ceva",
            TemplateId = 10705,
            Appearance = new byte[8],
            Details = new byte[32],
            Shape = new byte[64]
        }.Encode(37454);
        var loginReader = new PacketReader(login);
        Assert.Equal(login.Length, loginReader.Length);
        Assert.Equal(37454, loginReader.Opcode);
    }
}
