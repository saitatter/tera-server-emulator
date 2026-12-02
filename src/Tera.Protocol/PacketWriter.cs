// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Text;

namespace Tera.Protocol;

/// <summary>
/// Little-endian binary writer for TERA packets.
/// Automatically reserves the 4-byte (length, opcode) header and supports patching
/// absolute offsets for UTF-16LE strings and linked arrays.
/// </summary>
public sealed class PacketWriter
{
    private byte[] _buffer;
    private int _position;

    public ushort Opcode { get; private set; }
    public int Position => _position;

    public PacketWriter(ushort opcode, int initialCapacity = 128)
    {
        _buffer = new byte[Math.Max(initialCapacity, PacketReader.HeaderSize)];
        Reset(opcode);
    }

    /// <summary>Starts a new packet without allocating a new backing buffer.</summary>
    public void Reset(ushort opcode)
    {
        Opcode = opcode;
        _position = PacketReader.HeaderSize;
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(2, 2), opcode);
    }

    public void WriteByte(byte value)
    {
        EnsureCapacity(1);
        _buffer[_position++] = value;
    }

    public void WriteBool(bool value) => WriteByte(value ? (byte)1 : (byte)0);

    public void WriteInt16(short value)
    {
        EnsureCapacity(2);
        BinaryPrimitives.WriteInt16LittleEndian(_buffer.AsSpan(_position, 2), value);
        _position += 2;
    }

    public void WriteUInt16(ushort value)
    {
        EnsureCapacity(2);
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(_position, 2), value);
        _position += 2;
    }

    public void WriteInt32(int value)
    {
        EnsureCapacity(4);
        BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_position, 4), value);
        _position += 4;
    }

    public void WriteUInt32(uint value)
    {
        EnsureCapacity(4);
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_position, 4), value);
        _position += 4;
    }

    public void WriteInt64(long value)
    {
        EnsureCapacity(8);
        BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(_position, 8), value);
        _position += 8;
    }

    public void WriteUInt64(ulong value)
    {
        EnsureCapacity(8);
        BinaryPrimitives.WriteUInt64LittleEndian(_buffer.AsSpan(_position, 8), value);
        _position += 8;
    }

    public void WriteSingle(float value)
    {
        EnsureCapacity(4);
        BinaryPrimitives.WriteSingleLittleEndian(_buffer.AsSpan(_position, 4), value);
        _position += 4;
    }

    public void WriteBytes(ReadOnlySpan<byte> bytes)
    {
        EnsureCapacity(bytes.Length);
        bytes.CopyTo(_buffer.AsSpan(_position, bytes.Length));
        _position += bytes.Length;
    }

    /// <summary>
    /// Reserves a 2-byte offset placeholder and returns its position in the packet.
    /// </summary>
    public int ReserveOffset()
    {
        int pos = _position;
        WriteUInt16(0);
        return pos;
    }

    /// <summary>
    /// Patches a previously reserved 2-byte offset placeholder with the current writer position.
    /// </summary>
    public void PatchOffsetHere(int placeholderPosition)
    {
        if (_position > ushort.MaxValue)
            throw new InvalidOperationException("TERA packet exceeds maximum uint16 size (65535 bytes).");

        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(placeholderPosition, 2), (ushort)_position);
    }

    /// <summary>
    /// Writes a null-terminated UTF-16LE string at the current position.
    /// </summary>
    public void WriteUtf16String(string value)
    {
        int byteCount = checked(value.Length * 2);
        EnsureCapacity(byteCount + 2);
        Encoding.Unicode.GetBytes(value, _buffer.AsSpan(_position, byteCount));
        _position += byteCount;
        _buffer[_position++] = 0;
        _buffer[_position++] = 0;
    }

    /// <summary>
    /// Finalizes the 2-byte total packet length header and returns the serialized packet bytes.
    /// </summary>
    public byte[] ToArray()
    {
        return WrittenSpan().ToArray();
    }

    /// <summary>
    /// Finalizes the header and returns a borrowed view, valid until the next write or reset.
    /// </summary>
    public ReadOnlySpan<byte> WrittenSpan()
    {
        if (_position > ushort.MaxValue)
            throw new InvalidOperationException("TERA packet exceeds maximum uint16 size (65535 bytes).");

        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(0, 2), (ushort)_position);
        return _buffer.AsSpan(0, _position);
    }

    private void EnsureCapacity(int additional)
    {
        int required = _position + additional;
        if (required <= _buffer.Length) return;

        int nextSize = Math.Max(_buffer.Length * 2, required);
        Array.Resize(ref _buffer, nextSize);
    }
}
