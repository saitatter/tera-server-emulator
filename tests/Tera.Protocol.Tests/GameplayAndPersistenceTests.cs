// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Data.Sqlite;
using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol.Generated;
using Tera.Server.Handlers;

namespace Tera.Protocol.Tests;

public sealed class GameplayAndPersistenceTests
{
    [Fact]
    public void GeneratedCombatAndXpPackets_Roundtrip()
    {
        byte[] dmgWire = new SEachSkillResultPacket
        {
            Source = 0x80000001UL,
            Owner = 0x80000001UL,
            Target = 0xA0000005UL,
            TemplateId = 10705,
            SkillId = 0x04010001UL,
            Id = 42,
            Value = 1337,
            Type = 1,
            DamageType = 1,
            Crit = true
        }.Encode();

        var dmgDecoded = SEachSkillResultPacket.Decode(dmgWire);
        Assert.Equal(127, dmgWire.Length);
        Assert.Equal(1337L, BitConverter.ToInt64(dmgWire, 68));
        Assert.Equal((short)1, BitConverter.ToInt16(dmgWire, 76));
        Assert.Equal(0x80000001UL, dmgDecoded.Source);
        Assert.Equal(0xA0000005UL, dmgDecoded.Target);
        Assert.Equal(1337L, dmgDecoded.Value);
        Assert.True(dmgDecoded.Crit);

        byte[] expWire = new SPlayerChangeExpPacket
        {
            GainedTotalExp = 150,
            TotalExp = 450,
            LevelExp = 0,
            NextLevelExp = 1000,
            MonsterGameId = 0xA0000005UL
        }.Encode();

        var expDecoded = SPlayerChangeExpPacket.Decode(expWire);
        Assert.Equal(92, expWire.Length);
        Assert.Equal(150L, BitConverter.ToInt64(expWire, 4));
        Assert.Equal(450L, BitConverter.ToInt64(expWire, 12));
        Assert.Equal(450L, expDecoded.TotalExp);
        Assert.Equal(150L, expDecoded.GainedTotalExp);
        Assert.Equal(1000L, expDecoded.NextLevelExp);
        Assert.Equal(0xA0000005UL, expDecoded.MonsterGameId);
    }

    [Fact]
    public void GeneratedMultiplayerAndQuestPackets_Roundtrip()
    {
        byte[] userWire = new SSpawnUserPacket
        {
            Name = "Ceva",
            GuildName = "TeraEmu",
            Details = new byte[32],
            Shape = new byte[64],
            ServerId = 1,
            PlayerId = 7,
            GameId = 0x00008000_00000007UL,
            X = 889f,
            Y = 4132f,
            Z = 1777f,
            Heading = 1234,
            TemplateId = 10705,
            Appearance = [1, 2, 3, 4, 5, 6, 7, 8],
            Level = 65,
            PartyId = 0x1020304050607080,
            Appearance2 = 19,
            Scale = 1.125f
        }.Encode();

        var userDecoded = SSpawnUserPacket.Decode(userWire);
        Assert.Equal("Ceva", userDecoded.Name);
        Assert.Equal("TeraEmu", userDecoded.GuildName);
        Assert.Equal(65, userDecoded.Level);
        Assert.Equal(889f, userDecoded.X);
        var peerReader = new PacketReader(userWire) { Position = 361 };
        Assert.Equal(0x1020304050607080UL, peerReader.ReadUInt64());
        peerReader.Position = 379;
        Assert.Equal(19, peerReader.ReadInt32());
        Assert.Equal(1.125f, peerReader.ReadSingle());

        byte[] questWire = new SQuestInfoPacket
        {
            Quests =
            [
                new QuestInfoEntry
                {
                    Dialogs = [new QuestDialogEntry { X = 17631f, Y = 2250f, Z = -4421f, HuntingZoneId = 599, TemplateId = 121, Zone = 5 }],
                    Id = 59901,
                    DbId = 59901,
                    Step = 1,
                    ShowTracker = true,
                    Eligible = true
                }
            ]
        }.Encode();

        var questReader = new PacketReader(questWire);
        Assert.Equal(questWire.Length, questReader.Length);
        Assert.Equal((ushort)GameOpcode.S_QUEST_INFO, questReader.Opcode);
        Assert.Equal(1, questReader.ReadUInt16()); // Quests count
        Assert.True(questReader.ReadUInt16() >= 8); // Quests offset
    }

    [Fact]
    public void GeneratedSocialAndLootPackets_Roundtrip()
    {
        byte[] whisperWire = new SWhisperPacket
        {
            Name = "Alice",
            Recipient = "Bob",
            Message = "<FONT>Hello Velika!</FONT>",
            GameId = 0x80000001UL
        }.Encode();

        var whisperDecoded = SWhisperPacket.Decode(whisperWire);
        Assert.Equal("Alice", whisperDecoded.Name);
        Assert.Equal("Bob", whisperDecoded.Recipient);
        Assert.Equal("<FONT>Hello Velika!</FONT>", whisperDecoded.Message);

        byte[] partyWire = new SPartyMemberListPacket
        {
            Members =
            [
                new PartyMemberEntry { Name = "Alice", PlayerId = 1, Level = 10, GameId = 0x80000001UL },
                new PartyMemberEntry { Name = "Bob", PlayerId = 2, Level = 12, GameId = 0x80000002UL }
            ],
            PartyId = 15,
            LeaderPlayerId = 1
        }.Encode();

        var partyReader = new PacketReader(partyWire);
        Assert.Equal(partyWire.Length, partyReader.Length);
        Assert.Equal((ushort)GameOpcode.S_PARTY_MEMBER_LIST, partyReader.Opcode);
        Assert.Equal(2, partyReader.ReadUInt16()); // Members count
        Assert.Equal(50, partyReader.ReadUInt16());
        partyReader.Position = 10;
        Assert.Equal(5u, partyReader.ReadUInt32());
        Assert.Equal(15UL, partyReader.ReadUInt64());
        Assert.Equal(2800u, partyReader.ReadUInt32());
        Assert.Equal(1u, partyReader.ReadUInt32());
        partyReader.Position = 81;
        Assert.Equal(0x80000001UL, partyReader.ReadUInt64());

        byte[] dropWire = new SSpawnDropitemPacket
        {
            GameId = 0x0000C000_00000001UL,
            X = 100f,
            Y = 200f,
            Z = 300f,
            Item = 20000000,
            Amount = 250
        }.Encode();

        var dropDecoded = SSpawnDropitemPacket.Decode(dropWire);
        Assert.Equal(20000000u, dropDecoded.Item);
        Assert.Equal(250, dropDecoded.Amount);
    }

    [Fact]
    public void GeneratedMountBonfireAbnormalityAndMoviePackets_Roundtrip()
    {
        byte[] mountWire = new SMountVehiclePacket { GameId = 0x80000001UL, Id = 28, Skill = 0 }.Encode();
        var mountDecoded = SMountVehiclePacket.Decode(mountWire);
        Assert.Equal(28u, mountDecoded.Id);

        byte[] fireWire = new SSpawnBonfirePacket { GameId = 0xB0000001UL, Id = 600, X = 10f, Y = 20f, Z = 30f }.Encode();
        var fireDecoded = SSpawnBonfirePacket.Decode(fireWire);
        Assert.Equal(600u, fireDecoded.Id);
        Assert.Equal(10f, fireDecoded.X);

        byte[] buffWire = new SAbnormalityBeginPacket { Target = 0x80000001UL, Source = 0x80000001UL, Id = 4000, Duration = 60000, Stacks = 1 }.Encode();
        var buffDecoded = SAbnormalityBeginPacket.Decode(buffWire);
        Assert.Equal(4000u, buffDecoded.Id);
        Assert.Equal(60000L, buffDecoded.Duration);

        byte[] movieWire = new SPlayMoviePacket { Movie = 3001 }.Encode();
        var movieDecoded = SPlayMoviePacket.Decode(movieWire);
        Assert.Equal(3001u, movieDecoded.Movie);
    }

    [Fact]
    public void SqliteStores_PersistProgressionInventoryQuestsAndFriends()
    {
        string tempDb = Path.Combine(Path.GetTempPath(), $"tera_test_{Guid.NewGuid():N}.db");
        try
        {
            var chars = new SqliteCharacterStore(tempDb);
            int charId = chars.Create(new CharacterRecord
            {
                AccountName = "dev",
                Name = "TestHero",
                Gender = 0,
                Race = 3,
                Class = 4,
                Appearance = new byte[8],
                Details = new byte[32],
                Shape = new byte[64]
            });

            chars.UpdateProgression(charId, level: 5, exp: 320, hp: 6500, mp: 2300, money: 123456);
            var loaded = chars.GetById(charId);
            Assert.NotNull(loaded);
            Assert.Null(chars.TryCreate(loaded with { Name = "Other" }, maxCharacters: 1));
            Assert.Null(chars.TryCreate(loaded with { Name = "testhero" }, maxCharacters: 2));
            Assert.Equal(5, loaded!.Level);
            Assert.Equal(320L, loaded.Exp);
            Assert.Equal(123456L, loaded.Money);

            var inv = new SqliteInventoryStore(tempDb);
            inv.EnsureStarterItems(charId);
            Assert.Equal(2, inv.GetByCharacter(charId, SqliteInventoryStore.ContainerInventory).Count);

            // Stacking Health Potions (6550) should increment existing slot 0 from 10 -> 15
            inv.AddItem(charId, 6550, 5);
            Assert.Equal(15u, inv.GetBySlot(charId, SqliteInventoryStore.ContainerInventory, 0)!.Amount);

            // Equipping/moving to equipment container and consuming
            Assert.True(inv.MoveOrSwap(charId, SqliteInventoryStore.ContainerInventory, 1, SqliteInventoryStore.ContainerEquipment, 1));
            Assert.NotNull(inv.GetBySlot(charId, SqliteInventoryStore.ContainerEquipment, 1));
            Assert.True(inv.ConsumeOrDelete(charId, SqliteInventoryStore.ContainerInventory, 0, 5));
            Assert.Equal(10u, inv.GetBySlot(charId, SqliteInventoryStore.ContainerInventory, 0)!.Amount);

            var quests = new SqliteQuestStore(tempDb);
            Assert.True(quests.Accept(charId, 5001, step: 7, targetCount: 2));
            var reward = new CharacterProgression(6, 100, 7000, 2500, 124056);
            Assert.False(quests.Complete(charId, 5001, reward));
            QuestObjectiveCredit firstObjective = new(0, 1);
            QuestObjectiveCredit secondObjective = new(1, 1);
            var q1 = quests.RecordObjectives(charId, 5001, 7, 2, [firstObjective], 0, 0);
            Assert.Equal(1, q1!.Progress);
            Assert.Null(quests.RecordObjectives(charId, 5001, 7, 2, [firstObjective], 0, 0));
            var q2 = quests.RecordObjectives(charId, 5001, 7, 2, [secondObjective], 0, 0);
            Assert.Equal(2, q2!.Progress);
            Assert.True(q2.ReadyToTurnIn);
            Assert.True(quests.Complete(charId, 5001, reward));
            Assert.False(quests.Complete(charId, 5001, reward with { Money = 1 }));
            Assert.Equal(124056L, chars.GetById(charId)!.Money);
            Assert.Empty(quests.GetByCharacter(charId, includeCompleted: false));

            var friends = new SqliteFriendStore(tempDb);
            int fid = friends.AddFriend(charId, "Partner");
            Assert.Single(friends.GetFriends(charId));
            Assert.True(friends.RemoveFriend(charId, fid));
            Assert.Empty(friends.GetFriends(charId));

            foreach (var item in inv.GetByCharacter(charId))
                Assert.True(inv.ConsumeOrDelete(charId, item.Container, item.Slot, item.Amount));
            inv.EnsureStarterItems(charId);
            Assert.Empty(inv.GetByCharacter(charId));

            for (uint slot = 0; slot < SqliteInventoryStore.MaxInventorySlots; slot++)
                Assert.NotEqual(0, inv.AddItem(charId, 8000 + slot, 1, preferredSlot: slot));
            Assert.Equal(0, inv.AddItem(charId, 9900, 1));
            Assert.Equal(0, inv.AddItem(charId, 9900, 1, preferredSlot: 0));
            Assert.False(inv.MoveOrSwap(charId, 0, 0, 0, SqliteInventoryStore.MaxInventorySlots));
            Assert.NotEqual(0, inv.AddItem(charId, 8000, 1));
            Assert.Equal(2u, inv.GetBySlot(charId, 0, 0)!.Amount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempDb))
                File.Delete(tempDb);
        }
    }

    [Fact]
    public void QuestPhasedNpcVisibility_MatchesAppearAndHideConditions()
    {
        var anyaBefore = new NpcTemplateInfo(827, 100, 400020, "Anya", 40, 10000, 1f, true,
            AppearQuestId: 0, AppearQuestTaskId: 0, HideQuestId: 59902, HideQuestTaskId: 0);
        var anyaAfter = new NpcTemplateInfo(827, 105, 400020, "Anya", 40, 10000, 1f, true,
            AppearQuestId: 59902, AppearQuestTaskId: 0, HideQuestId: 59903, HideQuestTaskId: 1);
        var singleStepMarker = new NpcTemplateInfo(827, 244, 611412, "Marker", 1, 1000, 1f, true,
            AppearQuestId: 59905, AppearQuestTaskId: 4, HideQuestId: 59905, HideQuestTaskId: 4);

        var during59902 = new Dictionary<int, CharacterQuestRecord>
        {
            [59902] = new() { CharacterId = 1, QuestId = 59902, Step = 10, TargetCount = 1 }
        };
        Assert.True(QuestHandlers.IsNpcVisible(anyaBefore, during59902));
        Assert.False(QuestHandlers.IsNpcVisible(anyaAfter, during59902));

        var after59902 = new Dictionary<int, CharacterQuestRecord>
        {
            [59902] = new() { CharacterId = 1, QuestId = 59902, Step = 0, Progress = 1, TargetCount = 1, Completed = true }
        };
        Assert.False(QuestHandlers.IsNpcVisible(anyaBefore, after59902));
        Assert.True(QuestHandlers.IsNpcVisible(anyaAfter, after59902));

        var during59903Step1 = new Dictionary<int, CharacterQuestRecord>(after59902)
        {
            [59903] = new() { CharacterId = 1, QuestId = 59903, Step = 1, TargetCount = 1 }
        };
        Assert.True(QuestHandlers.IsNpcVisible(anyaAfter, during59903Step1));

        var during59903Step2 = new Dictionary<int, CharacterQuestRecord>(after59902)
        {
            [59903] = new() { CharacterId = 1, QuestId = 59903, Step = 2, TargetCount = 4 }
        };
        Assert.False(QuestHandlers.IsNpcVisible(anyaAfter, during59903Step2));

        var ready59903 = new Dictionary<int, CharacterQuestRecord>(after59902)
        {
            [59903] = new() { CharacterId = 1, QuestId = 59903, Step = 0, Progress = 1, TargetCount = 1, Completed = false }
        };
        Assert.False(QuestHandlers.IsNpcVisible(anyaAfter, ready59903));

        Assert.False(QuestHandlers.IsNpcVisible(singleStepMarker, new Dictionary<int, CharacterQuestRecord>
        {
            [59905] = new() { CharacterId = 1, QuestId = 59905, Step = 3, TargetCount = 1 }
        }));
        Assert.True(QuestHandlers.IsNpcVisible(singleStepMarker, new Dictionary<int, CharacterQuestRecord>
        {
            [59905] = new() { CharacterId = 1, QuestId = 59905, Step = 4, TargetCount = 1 }
        }));
        Assert.False(QuestHandlers.IsNpcVisible(singleStepMarker, new Dictionary<int, CharacterQuestRecord>
        {
            [59905] = new() { CharacterId = 1, QuestId = 59905, Step = 5, TargetCount = 1 }
        }));
    }

    [Fact]
    public void NpcActionSkillId_UsesPatch74BitLayout()
    {
        ulong encoded = CombatHandlers.EncodeNpcActionSkillId(827, 3101);
        Assert.Equal(0x0000_0001_133B_0C1DUL, encoded);
    }

    [Fact]
    public void StarterEquipmentLearnedSkillsAndClientSettings_Persist()
    {
        string tempDb = Path.Combine(Path.GetTempPath(), $"tera-test-settings-{Guid.NewGuid():N}.db");
        try
        {
            var inv = new SqliteInventoryStore(tempDb);
            inv.EnsureStarterEquipment(characterId: 7, characterClass: 12);
            var gear = inv.GetByCharacter(7, SqliteInventoryStore.ContainerEquipment);
            Assert.Equal(4, gear.Count);
            Assert.Equal(59053u, inv.GetBySlot(7, SqliteInventoryStore.ContainerEquipment, 1)!.ItemId);

            Assert.True(inv.LearnSkill(7, 14100062u));
            Assert.False(inv.LearnSkill(7, 14100062u));
            Assert.Equal([14100062u], inv.GetLearnedSkills(7));

            byte[] userBlob = [1, 2, 3, 4, 5];
            byte[] accBlob = [9, 8, 7];
            inv.SaveUserSettings(7, userBlob);
            inv.SaveAccountSettings("dev", accBlob);
            Assert.Equal(userBlob, inv.GetUserSettings(7));
            Assert.Equal(accBlob, inv.GetAccountSettings("dev"));

            Assert.Equal(500L, Tera.Server.ClientSession.ExpRequiredForLevel(1));
            Assert.True(Tera.Server.ClientSession.ExpRequiredForLevel(2) > 2000L);
            Assert.True(Tera.Server.ClientSession.ExpRequiredForLevel(6) > 20000L);

            inv.SetCrestActive(7, 21001, true);
            inv.SetCrestActive(7, 21002, true);
            Assert.Equal([21001, 21002], inv.GetActiveCrests(7));
            inv.SetCrestActive(7, 21001, false);
            Assert.Equal([21002], inv.GetActiveCrests(7));
            inv.ReplaceActiveCrests(7, [22001, 22003, 22001]);
            Assert.Equal([22001, 22003], inv.GetActiveCrests(7));
            inv.ReplaceActiveCrests(7, []);
            Assert.Empty(inv.GetActiveCrests(7));

            var friends = new SqliteFriendStore(tempDb);
            int blockId = friends.BlockUser(7, "Spammer");
            Assert.True(blockId > 0);
            Assert.True(friends.IsBlocked(7, "spammer"));
            Assert.Single(friends.GetBlockedUsers(7));
            Assert.True(friends.UnblockUser(7, blockId));
            Assert.False(friends.IsBlocked(7, "Spammer"));
            Assert.Empty(friends.GetBlockedUsers(7));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempDb))
                File.Delete(tempDb);
        }
    }

    [Fact]
    public void PlayerState_DamageRegenAndLeveling_WorkWithoutTransport()
    {
        var state = new Tera.Server.PlayerState();
        state.AttachCharacter(new CharacterRecord
        {
            Id = 42, AccountName = "dev", Name = "Solo", Gender = 1, Race = 3, Class = 12,
            Appearance = [], Details = [], Shape = [],
            Level = 1, Exp = 0, Hp = 5000, Mp = 2000, Money = 1000, ZoneId = 5, X = 100f, Y = 200f, Z = -10f
        }, 0x00008000_0000002AUL);

        var (hpAfterHit, died) = state.ApplyDamage(1200);
        Assert.Equal(3800, hpAfterHit);
        Assert.False(died);

        state.ConsumeMp(300);
        Assert.Equal(1700, state.CurrentMp);

        Assert.True(state.RegenerateVitals(Environment.TickCount64 + 10_000, out long hpDiff, out int mpDiff));
        Assert.True(hpDiff > 0 && mpDiff > 0);

        var reward = state.CalculateReward(gainedExp: 600, moneyDelta: 250, out int levelsGained);
        Assert.Equal(1, levelsGained);
        Assert.Equal(2, reward.Level);
        Assert.Equal(100, reward.Exp);
        Assert.Equal(1250, reward.Money);

        state.BonusAttack = 65;
        state.BonusDefense = 50;
        var stats = state.BuildStatUpdatePacket();
        Assert.Equal(120 + 35 + 65, stats.TotalAttack);
        Assert.Equal(80 + 15 + 50, stats.TotalDefense);
    }

    [Fact]
    public void ClientPatches_DefaultAndJsonLoad_ResolveQuestStepAndAbnormality()
    {
        var defaultPatch = Tera.Server.ClientPatches.Default.FindQuestStep(59904, 2);
        Assert.NotNull(defaultPatch);
        Assert.Contains(98270001u, defaultPatch!.ApplyAbnormalities!);

        string tempFile = Path.Combine(Path.GetTempPath(), $"tera-patches-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempFile, """
            {
              "questStepPatches": [
                { "questId": 59904, "taskId": 2, "grantItems": [{ "itemId": 70, "amount": 1 }], "applyAbnormalities": [98270001] }
              ],
              "abnormalityPatches": [
                { "id": 98270001, "durationMs": 60000, "isBuff": true, "speedBonus": 130 }
              ]
            }
            """);

            var loaded = Tera.Server.ClientPatches.Load(tempFile);
            var step = loaded.FindQuestStep(59904, 2);
            Assert.NotNull(step);
            Assert.Equal(70u, step!.GrantItems![0].ItemId);
            Assert.Equal((short)130, loaded.FindAbnormality(98270001u)!.SpeedBonus);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }
}
