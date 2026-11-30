// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Text;

namespace Tera.DataCenter;

/// <summary>
/// Binary parser for unpacked 64-bit TERA DataCenter v6 images.
/// </summary>
public sealed class DataCenterReader
{
    private readonly byte[] _data;
    private int _offset;

    public DataCenterReader(byte[] unpackedData)
    {
        _data = unpackedData;
    }

    public static DataCenterDocument LoadEncryptedFile(string path, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv)
    {
        byte[] unpacked = DataCenterCrypto.UnpackFile(path, key, iv);
        return new DataCenterReader(unpacked).Parse();
    }

    public DataCenterDocument Parse()
    {
        // Header (8 * uint32 = 32 bytes; word 3 is version)
        _ = ReadUInt32();
        _ = ReadUInt32();
        _ = ReadUInt32();
        uint version = ReadUInt32();
        _ = ReadUInt32();
        _ = ReadUInt32();
        _ = ReadUInt32();
        _ = ReadUInt32();

        // Unk1 region: count * (uint32, uint32)
        uint unk1Count = ReadUInt32();
        _offset += (int)unk1Count * 8;

        // Attributes region (region of regions of 12-byte x64 attributes)
        uint attrSegCount = ReadUInt32();
        var attrSegments = new DcAttribute[attrSegCount][];
        for (int s = 0; s < attrSegCount; s++)
        {
            uint size = ReadUInt32();
            _ = ReadUInt32(); // actual
            var arr = new DcAttribute[size];
            for (int i = 0; i < size; i++)
            {
                ushort nameIdx = ReadUInt16();
                ushort typeCode = ReadUInt16();
                uint rawVal = ReadUInt32();
                var strAddr = new DcAddress((ushort)(rawVal & 0xFFFF), (ushort)(rawVal >> 16));
                _offset += 4; // x64 padding
                arr[i] = new DcAttribute(nameIdx, typeCode, rawVal, strAddr);
            }
            attrSegments[s] = arr;
        }

        // Elements region (region of regions of 24-byte x64 elements)
        uint elemSegCount = ReadUInt32();
        var elemSegments = new DcElement[elemSegCount][];
        for (int s = 0; s < elemSegCount; s++)
        {
            uint size = ReadUInt32();
            _ = ReadUInt32(); // actual
            var arr = new DcElement[size];
            for (int i = 0; i < size; i++)
            {
                ushort nameIdx = ReadUInt16();
                ushort unk1 = ReadUInt16();
                ushort attrCount = ReadUInt16();
                ushort childCount = ReadUInt16();
                var attrAddr = ReadAddress();
                _offset += 4; // x64 padding
                var childAddr = ReadAddress();
                _offset += 4; // x64 padding
                arr[i] = new DcElement(nameIdx, unk1, attrCount, childCount, attrAddr, childAddr);
            }
            elemSegments[s] = arr;
        }

        // Strings region (1024 metadata buckets)
        var (stringSegments, _) = ReadStringRegion(metaBuckets: 1024);

        // Names region (512 metadata buckets)
        var (nameSegments, nameAddresses) = ReadStringRegion(metaBuckets: 512);

        return new DataCenterDocument(version, attrSegments, elemSegments, stringSegments, nameSegments, nameAddresses);
    }

    private (string[] Segments, DcAddress[] Addresses) ReadStringRegion(int metaBuckets)
    {
        uint strSegCount = ReadUInt32();
        var segments = new string[strSegCount];
        for (int i = 0; i < strSegCount; i++)
        {
            uint charSize = ReadUInt32();
            _ = ReadUInt32(); // used
            int byteLen = (int)charSize * 2;
            segments[i] = Encoding.Unicode.GetString(_data, _offset, byteLen);
            _offset += byteLen;
        }

        // Skip metadata hash buckets (metaBuckets regions of 16-byte Meta entries)
        for (int b = 0; b < metaBuckets; b++)
        {
            uint metaCount = ReadUInt32();
            _offset += (int)metaCount * 16;
        }

        // Addresses table (count - 1 entries)
        uint addrCount = ReadUInt32();
        int actualAddrs = addrCount > 0 ? (int)addrCount - 1 : 0;
        var addresses = new DcAddress[actualAddrs];
        for (int i = 0; i < actualAddrs; i++)
        {
            addresses[i] = ReadAddress();
        }

        return (segments, addresses);
    }

    private DcAddress ReadAddress() => new(ReadUInt16(), ReadUInt16());

    private ushort ReadUInt16()
    {
        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(_offset, 2));
        _offset += 2;
        return v;
    }

    private uint ReadUInt32()
    {
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(_offset, 4));
        _offset += 4;
        return v;
    }
}
