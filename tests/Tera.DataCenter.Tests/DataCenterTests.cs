// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Text;
using Tera.DataCenter;

namespace Tera.DataCenter.Tests;

public sealed class DataCenterTests
{
    [Fact]
    public void DataCenterCrypto_Cfb128AndZlibRoundtrip()
    {
        byte[] payload = Encoding.UTF8.GetBytes("TERA DataCenter v6 synthetic test payload 115.02");

        byte[] encrypted = DataCenterCrypto.PackBytes(payload, DataCenterCrypto.Gf115Key, DataCenterCrypto.Gf115Iv);
        byte[] unpacked = DataCenterCrypto.UnpackBytes(encrypted, DataCenterCrypto.Gf115Key, DataCenterCrypto.Gf115Iv);

        Assert.Equal(payload, unpacked);
    }

    [Fact]
    public void DataCenterStringPatcher_ReplacesSubstringInPlaceWithoutTruncatingTail()
    {
        // Minimal synthetic v6 DataCenter binary layout up through the Strings region:
        // Header (32B) + unk1Count=0 (4B) + attrSegCount=0 (4B) + elemSegCount=0 (4B) + strSegCount=1 (4B)
        // + seg0 charSize + used + UTF-16LE buffer.
        const string entry1 = "I'll give you a mount as a reward. Go to Shadetree.";
        const string entry2 = "Second entry stays untouched.";
        string pool = entry1 + "\0" + entry2 + "\0";
        byte[] poolBytes = Encoding.Unicode.GetBytes(pool);

        using var ms = new MemoryStream();
        ms.Write(new byte[32]); // header
        WriteU32(ms, 0); // unk1
        WriteU32(ms, 0); // attrSegs
        WriteU32(ms, 0); // elemSegs
        WriteU32(ms, 1); // strSegs
        WriteU32(ms, (uint)pool.Length);
        WriteU32(ms, (uint)pool.Length);
        ms.Write(poolBytes);

        byte[] unpacked = ms.ToArray();
        int applied = DataCenterStringPatcher.PatchUnpacked(unpacked,
        [
            new DataCenterStringPatch("a mount as a reward.", "a speed boost.")
        ]);

        Assert.Equal(1, applied);
        var found1 = DataCenterStringPatcher.FindStrings(unpacked, "speed boost");
        Assert.Single(found1);
        Assert.Equal("I'll give you a speed boost. Go to Shadetree.", found1[0]);

        var found2 = DataCenterStringPatcher.FindStrings(unpacked, "Second entry");
        Assert.Single(found2);
        Assert.Equal(entry2, found2[0]);

        static void WriteU32(Stream s, uint v)
        {
            byte[] b = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b, v);
            s.Write(b);
        }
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
            catalog.SetClassSkills(12,
            [
                new ClassSkillGrant(1, 10199, true),
                new ClassSkillGrant(1, 94001, false),
                new ClassSkillGrant(2, 150199, true)
            ]);
            catalog.SetItemUseInfo(
            [
                new ItemUseInfo(183867, "Riding Skill: Arctos", "skillbook", "SKILLBOOK", 14100062, 161)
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

            var lvl1Skills = reloaded.GetSkillsForClass(12, 1, 11013);
            Assert.Equal(2, lvl1Skills.Count);
            Assert.Contains(lvl1Skills, s => s.SkillId == 10199 && s.IsActive);
            Assert.Contains(lvl1Skills, s => s.SkillId == 94001 && !s.IsActive);
            Assert.Equal(3, reloaded.GetSkillsForClass(12, 2, 11013).Count);

            var mountInfo = reloaded.FindItemUseInfo(183867);
            Assert.NotNull(mountInfo);
            Assert.Equal(161u, mountInfo!.VehicleId);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }
}
