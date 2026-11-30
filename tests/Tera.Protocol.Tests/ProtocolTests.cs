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
        Assert.True(map.TryGetOpcode("S_LOGIN", out ushort sEnter) && sEnter == 37454);
    }
}
