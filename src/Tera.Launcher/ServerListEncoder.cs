// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace Tera.Launcher;

public sealed record LauncherServerEntry(
    uint Id,
    string Name,
    string Category,
    string Title,
    string Queue,
    string Population,
    string Host,
    uint Port,
    bool Available = true,
    string UnavailableMessage = "");

/// <summary>
/// Minimal dependency-free Protobuf (proto2) wire encoder for TERA's WM_COPYDATA ServerList message.
/// </summary>
public static class ServerListEncoder
{
    public static byte[] Encode(IReadOnlyList<LauncherServerEntry> servers, uint lastServerId = 0, uint sortCriterion = 3)
    {
        using var ms = new MemoryStream();

        foreach (var s in servers)
        {
            byte[] entryBytes = EncodeServerInfo(s);
            WriteLengthDelimited(ms, fieldNumber: 1, entryBytes);
        }

        WriteFixed32(ms, fieldNumber: 2, lastServerId);
        WriteFixed32(ms, fieldNumber: 3, sortCriterion);

        return ms.ToArray();
    }

    private static byte[] EncodeServerInfo(LauncherServerEntry s)
    {
        using var ms = new MemoryStream();

        // TERA expects UTF-16LE strings inside the bytes fields of ServerInfo
        WriteFixed32(ms, 1, s.Id);
        WriteUtf16Bytes(ms, 2, s.Name);
        WriteUtf16Bytes(ms, 3, s.Category);
        WriteUtf16Bytes(ms, 4, s.Title);
        WriteUtf16Bytes(ms, 5, s.Queue);
        WriteUtf16Bytes(ms, 6, s.Population);

        uint ipv4 = 0;
        if (IPAddress.TryParse(s.Host, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            byte[] addrBytes = ip.GetAddressBytes();
            ipv4 = BinaryPrimitives.ReadUInt32BigEndian(addrBytes);
        }

        WriteFixed32(ms, 7, ipv4);
        WriteFixed32(ms, 8, s.Port);
        WriteFixed32(ms, 9, s.Available ? 1u : 0u);
        WriteUtf16Bytes(ms, 10, s.UnavailableMessage);

        // Only send optional host field when no IPv4 address was parsed
        if (ipv4 == 0 && !string.IsNullOrEmpty(s.Host))
        {
            WriteUtf16Bytes(ms, 11, s.Host);
        }

        return ms.ToArray();
    }

    private static void WriteUtf16Bytes(Stream s, int fieldNumber, string text)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(text);
        WriteLengthDelimited(s, fieldNumber, bytes);
    }

    private static void WriteFixed32(Stream s, int fieldNumber, uint value)
    {
        // wire type 5 = 32-bit fixed
        WriteVarint(s, (uint)((fieldNumber << 3) | 5));
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteLengthDelimited(Stream s, int fieldNumber, ReadOnlySpan<byte> data)
    {
        // wire type 2 = length-delimited
        WriteVarint(s, (uint)((fieldNumber << 3) | 2));
        WriteVarint(s, (uint)data.Length);
        s.Write(data);
    }

    private static void WriteVarint(Stream s, uint value)
    {
        while (value >= 0x80)
        {
            s.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        s.WriteByte((byte)value);
    }
}
