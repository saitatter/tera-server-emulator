// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Tera.DataCenter;

namespace Tera.DataCenter.Tests;

public sealed class DataCenterTests
{
    [Fact]
    public void DataCenterCrypto_Cfb128AndZlibRoundtrip()
    {
        byte[] payload = Encoding.UTF8.GetBytes("TERA DataCenter v6 synthetic test payload 115.02");

        // Build [uint32 unpackedSize][zlib(payload)]
        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            byte[] sizePrefix = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(sizePrefix, (uint)payload.Length);
            ms.Write(sizePrefix);
            using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(payload);
            }
            compressed = ms.ToArray();
        }

        byte[] encrypted = DataCenterCrypto.EncryptCfb128(compressed, DataCenterCrypto.Gf115Key, DataCenterCrypto.Gf115Iv);
        byte[] unpacked = DataCenterCrypto.UnpackBytes(encrypted, DataCenterCrypto.Gf115Key, DataCenterCrypto.Gf115Iv);

        Assert.Equal(payload, unpacked);
    }
}
