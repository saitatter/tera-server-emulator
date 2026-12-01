// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Text;

namespace Tera.Protocol;

/// <summary>
/// Little-endian binary reader for TERA packets (aware of the 4-byte packet header so
/// absolute packet offsets for UTF-16LE strings and linked arrays work directly).
/// </summary>
public ref struct PacketReader
{
    private readonly ReadOnlySpan<byte> _packet;
    private int _position;

    public const int HeaderSize = 4;

    public ushort Length { get; }
    public ushort Opcode { get; }
    public int Position
    {
        readonly get => _position;
        set
        {
            if (value < HeaderSize || value > _packet.Length)
                throw new ArgumentOutOfRangeException(nameof(value));
            _position = value;
        }
    }

    public readonly int Remaining => _packet.Length - _position;

    public PacketReader(ReadOnlySpan<byte> fullPacket)
    {
        if (fullPacket.Length < HeaderSize)
            throw new ArgumentException("Packet is shorter than the 4-byte TERA header.", nameof(fullPacket));

        _packet = fullPacket;
        Length = BinaryPrimitives.ReadUInt16LittleEndian(fullPacket.Slice(0, 2));
        Opcode = BinaryPrimitives.ReadUInt16LittleEndian(fullPacket.Slice(2, 2));
        _position = HeaderSize;
    }

    public byte ReadByte() => _packet[_position++];

    public bool ReadBool() => ReadByte() != 0;

    public short ReadInt16()
    {
        short v = BinaryPrimitives.ReadInt16LittleEndian(_packet.Slice(_position, 2));
        _position += 2;
        return v;
    }

    public ushort ReadUInt16()
    {
        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(_packet.Slice(_position, 2));
        _position += 2;
        return v;
    }

    public int ReadInt32()
    {
        int v = BinaryPrimitives.ReadInt32LittleEndian(_packet.Slice(_position, 4));
        _position += 4;
        return v;
    }

    public uint ReadUInt32()
    {
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(_packet.Slice(_position, 4));
        _position += 4;
        return v;
    }

    public long ReadInt64()
    {
        long v = BinaryPrimitives.ReadInt64LittleEndian(_packet.Slice(_position, 8));
        _position += 8;
        return v;
    }

    public ulong ReadUInt64()
    {
        ulong v = BinaryPrimitives.ReadUInt64LittleEndian(_packet.Slice(_position, 8));
        _position += 8;
        return v;
    }

    public float ReadSingle()
    {
        float v = BinaryPrimitives.ReadSingleLittleEndian(_packet.Slice(_position, 4));
        _position += 4;
        return v;
    }

    public ReadOnlySpan<byte> ReadBytes(int count)
    {
        var slice = _packet.Slice(_position, count);
        _position += count;
        return slice;
    }

    public void Skip(int count) => _position += count;

    public readonly bool HasValidLinkedArray(int headerOffset, int payloadStart, int elementSize)
    {
        if (headerOffset < HeaderSize || headerOffset > _packet.Length - 4 || payloadStart < headerOffset + 4
            || payloadStart > _packet.Length || elementSize < 4)
            return false;

        int count = BinaryPrimitives.ReadUInt16LittleEndian(_packet.Slice(headerOffset, 2));
        int offset = BinaryPrimitives.ReadUInt16LittleEndian(_packet.Slice(headerOffset + 2, 2));
        if (count > (_packet.Length - payloadStart) / elementSize)
            return false;

        for (int i = 0; i < count; i++)
        {
            if (offset < payloadStart || offset > _packet.Length - elementSize)
                return false;
            int self = BinaryPrimitives.ReadUInt16LittleEndian(_packet.Slice(offset, 2));
            int next = BinaryPrimitives.ReadUInt16LittleEndian(_packet.Slice(offset + 2, 2));
            if (self != offset || (i == count - 1 ? next != 0 : next < offset + elementSize))
                return false;
            offset = next;
        }
        return true;
    }

    /// <summary>
    /// Reads a null-terminated UTF-16LE string starting at an absolute packet offset.
    /// </summary>
    public readonly string ReadUtf16StringAt(ushort offset)
    {
        if (offset == 0 || offset >= _packet.Length)
            return string.Empty;

        int end = offset;
        while (end + 1 < _packet.Length)
        {
            if (_packet[end] == 0 && _packet[end + 1] == 0)
                break;
            end += 2;
        }

        return Encoding.Unicode.GetString(_packet.Slice(offset, end - offset));
    }

    /// <summary>
    /// Reads a raw byte slice at an absolute packet offset.
    /// </summary>
    public readonly ReadOnlySpan<byte> ReadBytesAt(ushort offset, ushort count)
    {
        if (count == 0 || offset == 0 || offset + count > _packet.Length)
            return ReadOnlySpan<byte>.Empty;

        return _packet.Slice(offset, count);
    }
}
