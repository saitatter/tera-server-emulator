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

    [Fact]
    public void GameDataCatalog_ShopItemsRoundtripThroughCacheDirectory()
    {
        var tempDir = Directory.CreateTempSubdirectory("tera-shop-cache-");
        try
        {
            var catalog = new GameDataCatalog();
            catalog.SetShopItems(
            [
                new ShopCatalogItem(60261, "Riding Skill: Night Mare", "Mounts", "skillbook", "StyleShop", 1, 0, 3, "Icon.Test", "Summons Night Mare."),
                new ShopCatalogItem(166604, "Strongbox Key", "Consumables", "service", "VIPShop", 5, 450, 2, "Icon.Key", "Opens strongboxes.")
            ]);
            catalog.ExportToDirectory(tempDir.FullName);

            var reloaded = GameDataCatalog.LoadFromDirectory(tempDir.FullName);
            Assert.Equal(2, reloaded.ShopItemCount);
            var key = reloaded.FindShopItem(166604);
            Assert.NotNull(key);
            Assert.Equal("Strongbox Key", key!.Name);
            Assert.Equal(5, key.Amount);
            Assert.Equal(450, key.Price);
            Assert.Equal("Consumables", key.ShopCategory);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }
}
