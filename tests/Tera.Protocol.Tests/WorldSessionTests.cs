// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tera.Crypto;
using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol.Generated;
using Tera.Protocol.Packets;
using Tera.Server;
using Tera.Server.Handlers;

namespace Tera.Protocol.Tests;

public sealed class WorldSessionTests
{
    [Fact]
    public async Task CharacterReservationSurvivesLoadingAndReleasesAfterDisconnect()
    {
        await using var host = new LoopbackGame();
        int character = host.CreateCharacter("First");
        var first = await host.ConnectAsync();
        var second = await host.ConnectAsync();

        await first.SendAsync(GameOpcode.C_GET_USER_LIST);
        Assert.DoesNotContain(GameOpcode.S_GET_USER_LIST, await first.BarrierAsync());
        await first.LoginAsync();
        await second.LoginAsync();

        await first.SelectAsync(character);
        await first.ReadThroughAsync(GameOpcode.S_LOAD_TOPO);
        Assert.Empty(host.Game.World.GetOnlineSessions());

        await second.SelectAsync(character);
        Assert.DoesNotContain(GameOpcode.S_SELECT_USER, await second.BarrierAsync());
        await second.SendAsync(GameOpcode.C_DELETE_USER, writer => writer.WriteInt32(character));
        var deletion = new PacketReader((await second.ReadThroughAsync(GameOpcode.S_DELETE_USER))[^1]);
        Assert.False(deletion.ReadBool());

        await first.FinishLoadingAsync();
        Assert.Single(host.Game.World.GetOnlineSessions());
        await first.SendAsync(GameOpcode.C_LOAD_TOPO_FIN);
        Assert.DoesNotContain(GameOpcode.S_SPAWN_ME, await first.BarrierAsync());

        await first.SendLocationAsync(17000f);
        await first.BarrierAsync();
        await first.DisconnectAsync();
        Assert.Empty(host.Game.World.GetOnlineSessions());
        Assert.Equal(17000f, host.Characters.GetById(character)!.X);

        await second.SelectAsync(character);
        await second.ReadThroughAsync(GameOpcode.S_LOAD_TOPO);
        await second.FinishLoadingAsync();
        Assert.Equal(17000f, Assert.Single(host.Game.World.GetOnlineSessions()).X);
    }

    [Fact]
    public async Task ZoneReloadSuppressesPeerUpdatesAndLobbyReturnCleansUpParty()
    {
        await using var host = new LoopbackGame();
        var first = await host.ConnectAsync();
        var second = await host.ConnectAsync();
        await first.EnterWorldAsync(host.CreateCharacter("First"));
        await second.EnterWorldAsync(host.CreateCharacter("Second"));
        await first.ReadThroughAsync(GameOpcode.S_SPAWN_USER);

        await first.ChatAsync("!party Second");
        await first.ReadThroughAsync(GameOpcode.S_CHAT);
        await second.ReadThroughAsync(GameOpcode.S_PARTY_MEMBER_LIST);

        await first.ChatAsync("!tp 5 17300 1253 -4410");
        await first.ReadThroughAsync(GameOpcode.S_LOAD_TOPO);
        await first.ReadThroughAsync(GameOpcode.S_CHAT);
        await second.ReadThroughAsync(GameOpcode.S_DESPAWN_USER);
        Assert.Equal("Second", Assert.Single(host.Game.World.GetOnlineSessions()).ActiveCharacter!.Name);

        await second.SendLocationAsync(17400f);
        await second.BarrierAsync();
        Assert.DoesNotContain(GameOpcode.S_USER_LOCATION, await first.BarrierAsync());
        await first.SendLocationAsync(19000f);
        await first.BarrierAsync();

        var finish = await first.FinishLoadingAsync();
        Assert.Contains(finish, packet => OpcodeOf(packet) == GameOpcode.S_SPAWN_USER);
        var firstSpawn = SSpawnUserPacket.Decode((await second.ReadThroughAsync(GameOpcode.S_SPAWN_USER))[^1]);
        Assert.Equal(17300f, firstSpawn.X);

        await first.SendLocationAsync(float.NaN);
        await first.BarrierAsync();
        Assert.DoesNotContain(GameOpcode.S_USER_LOCATION, await second.BarrierAsync());

        await first.SendAsync(GameOpcode.C_RETURN_TO_LOBBY);
        await first.ReadThroughAsync(GameOpcode.S_RETURN_TO_LOBBY);
        var peerPackets = await second.ReadThroughAsync(GameOpcode.S_LEAVE_PARTY);
        Assert.Contains(peerPackets, packet => OpcodeOf(packet) == GameOpcode.S_DESPAWN_USER);
        Assert.Equal("Second", Assert.Single(host.Game.World.GetOnlineSessions()).ActiveCharacter!.Name);
    }

    [Fact]
    public async Task CombatAndQuestRewardsPersistAndNearbyPlayersCanClaimLootOnce()
    {
        await using var host = new LoopbackGame(withMonster: true);
        var first = await host.ConnectAsync();
        var second = await host.ConnectAsync();
        int firstId = host.CreateCharacter("First");
        int secondId = host.CreateCharacter("Second");
        var entry = await first.EnterWorldAsync(firstId);
        await second.EnterWorldAsync(secondId);
        const uint questId = 9100;
        host.Quests.Accept(firstId, (int)questId, step: 7, targetCount: 1);
        host.Quests.Accept(firstId, 9101, step: 1, targetCount: 1);
        ulong npcGameId = entry.Where(packet => OpcodeOf(packet) == GameOpcode.S_SPAWN_NPC)
            .Select(packet => SSpawnNpcPacket.Decode(packet)).Single(npc => npc.TemplateId == 3).GameId;

        await first.SendAsync(GameOpcode.C_COMPLETE_QUEST, writer => writer.WriteUInt32(questId));
        Assert.DoesNotContain(GameOpcode.S_PLAYER_CHANGE_EXP, await first.BarrierAsync());

        const ulong skillId = 12345;
        await first.SendAsync(GameOpcode.C_NOTIMELINE_SKILL, writer => writer.WriteUInt64(skillId));
        var killPackets = await first.ReadThroughAsync(GameOpcode.S_SPAWN_DROPITEM);
        Assert.Contains(killPackets, packet => OpcodeOf(packet) == GameOpcode.S_EACH_SKILL_RESULT);
        Assert.Contains(killPackets, packet => OpcodeOf(packet) == GameOpcode.S_DESPAWN_NPC);
        var drop = SSpawnDropitemPacket.Decode(killPackets[^1]);
        Assert.Equal(InventoryHandlers.GoldItemId, drop.Item);
        var end = SActionEndPacket.Decode((await first.ReadThroughAsync(GameOpcode.S_ACTION_END))[^1]);
        Assert.Equal(skillId, end.SkillId);
        Assert.Equal(35L, host.Characters.GetById(firstId)!.Exp);
        Assert.Equal(9, host.Quests.Get(firstId, (int)questId)!.Step);
        Assert.Equal(0, host.Quests.Get(firstId, 9101)!.Progress);

        await second.SendLocationAsync(17500f);
        await second.SendAsync(GameOpcode.C_TRY_LOOT_DROPITEM, writer => writer.WriteUInt64(drop.GameId));
        Assert.DoesNotContain(GameOpcode.S_DESPAWN_DROPITEM, await second.BarrierAsync());
        Assert.Equal(100000L, host.Characters.GetById(secondId)!.Money);

        await second.SendLocationAsync(16280f);
        await Task.WhenAll(
            first.SendAsync(GameOpcode.C_TRY_LOOT_DROPITEM, writer => writer.WriteUInt64(drop.GameId)),
            second.SendAsync(GameOpcode.C_TRY_LOOT_DROPITEM, writer => writer.WriteUInt64(drop.GameId)));
        await Task.WhenAll(first.BarrierAsync(), second.BarrierAsync());
        Assert.Equal(200000L + drop.Amount, host.Characters.GetById(firstId)!.Money + host.Characters.GetById(secondId)!.Money);

        await first.SendAsync(GameOpcode.C_NPC_CONTACT, writer => writer.WriteUInt64(npcGameId));
        var packets = await first.ReadThroughAsync(GameOpcode.S_DIALOG);
        var info = packets.First(packet => OpcodeOf(packet) == GameOpcode.S_QUEST_INFO);
        AssertQuestMarker(info, 9000, 3, 16350f);
        Assert.True(host.Quests.Get(firstId, (int)questId)!.ReadyToTurnIn);
        await first.SendAsync(GameOpcode.C_COMPLETE_QUEST, writer => writer.WriteUInt32(questId));
        await first.BarrierAsync();
        Assert.True(host.Quests.Get(firstId, (int)questId)!.Completed);
        Assert.Equal(2, host.Characters.GetById(firstId)!.Level);
        Assert.Equal(200600L + drop.Amount, host.Characters.GetById(firstId)!.Money + host.Characters.GetById(secondId)!.Money);
    }

    [Fact]
    public async Task OpcodeOverridesReachHandlersAndEncryptedResponses()
    {
        await using var host = new LoopbackGame(withOpcodeOverrides: true);
        var client = await host.ConnectAsync();
        await client.LoginAsync();
        await client.SelectAsync(host.CreateCharacter("First"));
        await client.ReadThroughAsync(GameOpcode.S_LOAD_TOPO);
        var packets = await client.FinishLoadingAsync();
        Assert.Contains(packets, packet => new PacketReader(packet).Opcode == 25004);
        Assert.Single(host.Game.World.GetOnlineSessions());
    }

    [Fact]
    public async Task NpcChaseDeathReviveAndRespawnFollowZoneVisibility()
    {
        await using var host = new LoopbackGame(withMonster: true, monsterHp: 1200, respawnDelayMs: 450);
        var nearby = await host.ConnectAsync();
        var distant = await host.ConnectAsync();
        int nearId = host.CreateCharacter("Near");
        int farId = host.CreateCharacter("Far");
        host.Characters.UpdateProgression(nearId, 1, 0, 30, 2000, 100000);
        host.Characters.UpdateLocation(farId, 5, 25000f, 1253f, -4410f, 0);
        var nearbyEntry = await nearby.EnterWorldAsync(nearId);
        var distantEntry = await distant.EnterWorldAsync(farId);
        Assert.DoesNotContain(distantEntry, packet => OpcodeOf(packet) == GameOpcode.S_SPAWN_NPC);
        var monster = nearbyEntry.Where(packet => OpcodeOf(packet) == GameOpcode.S_SPAWN_NPC)
            .Select(packet => SSpawnNpcPacket.Decode(packet)).Single(npc => npc.TemplateId == 1);

        await nearby.SendLocationAsync(15900f);
        await nearby.CastAtAsync(monster.GameId, 15900f);
        var chase = SNpcLocationPacket.Decode((await nearby.ReadThroughAsync(GameOpcode.S_NPC_LOCATION))[^1]);
        Assert.Equal(monster.GameId, chase.GameId);
        Assert.Equal(16300f, chase.X);
        Assert.True(chase.DestX < chase.X);
        Assert.DoesNotContain(GameOpcode.S_NPC_LOCATION, await distant.BarrierAsync());

        var death = await nearby.ReadThroughAsync(GameOpcode.S_SHOW_REVIVE_UI);
        Assert.Contains(death, packet => OpcodeOf(packet) == GameOpcode.S_CREATURE_LIFE && !SCreatureLifePacket.Decode(packet).Alive);
        Assert.Equal(0, host.Characters.GetById(nearId)!.Hp);

        await nearby.SendAsync(new CReviveNowPacket { Type = 1 }.Encode());
        Assert.DoesNotContain(GameOpcode.S_CREATURE_LIFE, await nearby.BarrierAsync());
        await nearby.SendAsync(new CReviveNowPacket { Type = 0 }.Encode());
        var revived = SCreatureLifePacket.Decode((await nearby.ReadThroughAsync(GameOpcode.S_CREATURE_LIFE))[^1]);
        Assert.True(revived.Alive && revived.Res);
        Assert.Equal(5000, host.Characters.GetById(nearId)!.Hp);

        await nearby.ChatAsync("!level 50");
        await nearby.ReadThroughAsync(GameOpcode.S_CHAT);
        await nearby.CastAtAsync(monster.GameId, 15900f);
        var despawn = SDespawnNpcPacket.Decode((await nearby.ReadThroughAsync(GameOpcode.S_DESPAWN_NPC))[^1]);
        Assert.Equal(5u, despawn.Type);
        Assert.Equal(monster.GameId, despawn.GameId);
        var respawn = SSpawnNpcPacket.Decode((await nearby.ReadThroughAsync(GameOpcode.S_SPAWN_NPC))[^1]);
        Assert.Equal(monster.GameId, respawn.GameId);
        Assert.Equal(16300f, respawn.X);
        Assert.Equal(monster.MaxHp, respawn.MaxHp);

        var distantPackets = await distant.BarrierAsync();
        Assert.DoesNotContain(GameOpcode.S_DESPAWN_NPC, distantPackets);
        Assert.DoesNotContain(GameOpcode.S_SPAWN_NPC, distantPackets);
        Assert.DoesNotContain(GameOpcode.S_EACH_SKILL_RESULT, distantPackets);
    }

    [Fact]
    public async Task EquipmentAcknowledgesPersistedItemAndCannotSwapWithAConsumable()
    {
        await using var host = new LoopbackGame();
        var first = await host.ConnectAsync();
        int character = host.CreateCharacter("First");
        await first.EnterWorldAsync(character);
        const uint itemId = 90000;
        ulong itemDbId = (ulong)host.Inventory.AddItem(character, itemId, 1);

        await first.SendAsync(new CUseItemPacket { DbId = itemDbId, ItemId = itemId, Amount = 1 }.Encode());
        var equipped = SEquipItemPacket.Decode((await first.ReadThroughAsync(GameOpcode.S_EQUIP_ITEM))[^1]);
        Assert.Equal(itemDbId, equipped.ItemDbId);
        Assert.Equal((long)itemDbId, host.Inventory.GetBySlot(character, SqliteInventoryStore.ContainerEquipment, 1)!.DbId);

        await first.DisconnectAsync();
        var returning = await host.ConnectAsync();
        await returning.EnterWorldAsync(character);
        await returning.SendAsync(new CUnequipItemPacket { ProfileSlot = 1, InvenSlot = 0 }.Encode());
        Assert.DoesNotContain(GameOpcode.S_UNEQUIP_ITEM, await returning.BarrierAsync());
        Assert.Equal((long)itemDbId, host.Inventory.GetBySlot(character, SqliteInventoryStore.ContainerEquipment, 1)!.DbId);

        await returning.SendAsync(new CUnequipItemPacket { ProfileSlot = 1, InvenSlot = 3 }.Encode());
        var unequipped = SUnequipItemPacket.Decode((await returning.ReadThroughAsync(GameOpcode.S_UNEQUIP_ITEM))[^1]);
        Assert.Equal(itemDbId, unequipped.ItemDbId);
        var inventory = await returning.ReadThroughAsync(GameOpcode.S_ITEMLIST);
        Assert.Contains(inventory, packet => OpcodeOf(packet) == GameOpcode.S_INVEN_USERDATA);
        var emptyEquipment = new PacketReader((await returning.ReadThroughAsync(GameOpcode.S_ITEMLIST))[^1]);
        Assert.Equal(0, emptyEquipment.ReadUInt16());
        Assert.Empty(host.Inventory.GetByCharacter(character, SqliteInventoryStore.ContainerEquipment));
        Assert.Equal((long)itemDbId, host.Inventory.GetBySlot(character, SqliteInventoryStore.ContainerInventory, 3)!.DbId);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SkillCooldownUsesCatalogDurationAndRechargesStacks(int maxStacks)
    {
        const uint skillId = 12345;
        const int cooldownMs = 3000;
        const int mpCost = 42;
        uint template = TeraTemplateId.Compute(3, 0, 4);
        uint cooldownId = maxStacks == 1 ? 12399u : skillId;
        PlayerSkillInfo[] skills = maxStacks == 1
            ? [new(template, skillId, MpCost: mpCost, InvincibleMs: 1000, IsNonDamaging: true),
                new(template, cooldownId, cooldownMs, maxStacks, RedirectSkillId: skillId)]
            : [new(template, skillId, cooldownMs, maxStacks, mpCost, IsNonDamaging: true)];
        await using var host = new LoopbackGame(withMonster: true, playerSkills: skills);
        var client = await host.ConnectAsync();
        var entry = await client.EnterWorldAsync(host.CreateCharacter("Caster"));
        int initialMp = SPlayerChangeMpPacket.Decode(entry.Single(packet => OpcodeOf(packet) == GameOpcode.S_PLAYER_CHANGE_MP)).Current;

        for (uint used = 1; used <= maxStacks; used++)
        {
            await CastAsync();
            var cast = await client.ReadThroughAsync(GameOpcode.S_ACTION_STAGE);
            var timer = SStartCooltimeSkillPacket.Decode(cast.Single(packet => OpcodeOf(packet) == GameOpcode.S_START_COOLTIME_SKILL));
            Assert.Equal(cooldownId, timer.SkillId);
            Assert.Equal(cooldownMs, timer.Milliseconds);
            Assert.Equal(maxStacks > 1 ? used : 0u, timer.UsedStacks);
            Assert.InRange(timer.NextStackMilliseconds, maxStacks > 1 ? 1 : 0,
                maxStacks > 1 ? cooldownMs : 0);
            var mp = SPlayerChangeMpPacket.Decode(cast.Single(packet => OpcodeOf(packet) == GameOpcode.S_PLAYER_CHANGE_MP));
            Assert.Equal(-mpCost, mp.Diff);
            Assert.Equal(initialMp - (int)used * mpCost, mp.Current);
            Assert.DoesNotContain(cast, packet => OpcodeOf(packet) == GameOpcode.S_EACH_SKILL_RESULT);
        }

        if (maxStacks == 1)
        {
            var session = Assert.Single(host.Game.World.GetOnlineSessions());
            long hp = session.CurrentHp;
            var blocked = await session.RunInWorldAsync(session.ZoneVisit,
                () => Task.FromResult(session.ApplyDamage(1)), default, CancellationToken.None);
            Assert.Equal(hp, blocked.NewHp);
        }

        await CastAsync();
        var rejection = await client.ReadThroughAsync(GameOpcode.S_CANNOT_START_SKILL);
        Assert.Equal(skillId, SCannotStartSkillPacket.Decode(rejection[^1]).SkillId);
        var afterRejection = await client.BarrierAsync();
        Assert.DoesNotContain(GameOpcode.S_ACTION_STAGE, afterRejection);
        Assert.DoesNotContain(GameOpcode.S_START_COOLTIME_SKILL, afterRejection);
        Assert.DoesNotContain(GameOpcode.S_PLAYER_CHANGE_MP, afterRejection);
        Assert.DoesNotContain(GameOpcode.S_EACH_SKILL_RESULT, afterRejection);

        await Task.Delay(cooldownMs);
        await CastAsync();
        await client.ReadThroughAsync(GameOpcode.S_ACTION_STAGE);

        Task CastAsync() => client.SendAsync(GameOpcode.C_NOTIMELINE_SKILL, writer => writer.WriteUInt64(skillId));
    }

    [Fact]
    public async Task WorkObjectQuestRequiresNearbyUseThenDelivery()
    {
        await using var host = new LoopbackGame(withMonster: true, withWork: true);
        var client = await host.ConnectAsync();
        int character = host.CreateCharacter("First");
        host.Quests.Accept(character, 9102, step: 1, targetCount: 1);
        var entry = await client.EnterWorldAsync(character);
        var guide = entry.Where(packet => OpcodeOf(packet) == GameOpcode.S_SPAWN_NPC)
            .Select(packet => SSpawnNpcPacket.Decode(packet)).Single(npc => npc.TemplateId == 3);
        Assert.Equal(11, guide.QuestInfo);
        AssertQuestVillager(entry, 11);
        Assert.DoesNotContain(entry, packet => OpcodeOf(packet) == GameOpcode.S_SPAWN_WORKOBJECT);

        await client.SendAsync(GameOpcode.C_NPC_CONTACT, writer => writer.WriteUInt64(guide.GameId));
        var contact = await client.ReadThroughAsync(GameOpcode.S_DIALOG);
        AssertQuestVillager(contact, 0);
        var spawned = SSpawnWorkobjectPacket.Decode(contact.Single(packet => OpcodeOf(packet) == GameOpcode.S_SPAWN_WORKOBJECT));
        Assert.Equal(81234, spawned.TemplateId);
        Assert.Equal(17000f, spawned.X);
        var dialog = new PacketReader(contact[^1]) { Position = 12 };
        Assert.Equal(guide.GameId, dialog.ReadUInt64());
        await client.SendAsync(new CDialogEventPacket().Encode());
        Assert.DoesNotContain(GameOpcode.S_DIALOG_CLOSE, await client.BarrierAsync());

        await client.SendAsync(new CPrepareWorkobjectPacket { GameId = spawned.GameId }.Encode());
        Assert.DoesNotContain(GameOpcode.S_SET_WORKOBJECT, await client.BarrierAsync());
        Assert.Equal(2, host.Quests.Get(character, 9102)!.Step);

        await client.SendLocationAsync(16950f);
        await client.SendAsync(new CPrepareWorkobjectPacket { GameId = spawned.GameId }.Encode());
        var gathering = await client.ReadThroughAsync(GameOpcode.S_DESPAWN_WORKOBJECT);
        var questInfo = new PacketReader(gathering.Single(packet => OpcodeOf(packet) == GameOpcode.S_QUEST_INFO))
        {
            Position = 6
        };
        questInfo.Position = questInfo.ReadUInt16() + 8;
        Assert.Equal(1, questInfo.ReadUInt16());
        questInfo.Position = questInfo.ReadUInt16() + 4;
        Assert.Equal(1, questInfo.ReadInt32());
        Assert.Equal(3, host.Quests.Get(character, 9102)!.Step);

        await client.SendLocationAsync(16350f);
        await client.SendAsync(GameOpcode.C_NPC_CONTACT, writer => writer.WriteUInt64(guide.GameId));
        var delivery = await client.ReadThroughAsync(GameOpcode.S_DIALOG);
        AssertQuestVillager(delivery, 2);
        Assert.True(host.Quests.Get(character, 9102)!.ReadyToTurnIn);
        var selection = new CDialogPacket { Context = guide.GameId, Id = 1, Index = 1 }.Encode();
        Assert.Equal(28, selection.Length);
        await client.SendAsync(selection);
        var turnIn = await client.ReadThroughAsync(GameOpcode.S_DIALOG_CLOSE);
        AssertQuestVillager(turnIn, 0);
        Assert.True(host.Quests.Get(character, 9102)!.Completed);
        var achievement = new PacketReader(turnIn.Single(packet => OpcodeOf(packet) == GameOpcode.S_LOAD_ACHIEVEMENT_LIST));
        Assert.Equal(1, achievement.ReadUInt16());
        achievement.Position = achievement.ReadUInt16() + 4;
        Assert.Equal(101u, achievement.ReadUInt32());
        Assert.True(achievement.ReadUInt64() > 0);

        void AssertQuestVillager(IReadOnlyList<byte[]> packets, int marker)
        {
            var matches = packets.Where(packet => OpcodeOf(packet) == GameOpcode.S_QUEST_VILLAGER_INFO)
                .Select(packet => SQuestVillagerInfoPacket.Decode(packet));
            Assert.Contains(matches, update => update.GameId == guide.GameId && update.Marker == marker);
        }
    }

    [Fact]
    public async Task InventoryDragAndSortPersistAcrossReconnect()
    {
        await using var host = new LoopbackGame();
        var client = await host.ConnectAsync();
        int character = host.CreateCharacter("Mover");
        var entry = await client.EnterWorldAsync(character);
        ulong gameId = new PacketReader(entry.Single(packet => OpcodeOf(packet) == GameOpcode.S_SPAWN_ME)).ReadUInt64();
        long first = host.Inventory.GetBySlot(character, 0, 0)!.DbId;
        long second = host.Inventory.GetBySlot(character, 0, 1)!.DbId;

        await MoveAsync(gameId, 0, 18, pocket: 1);
        Assert.DoesNotContain(GameOpcode.S_ITEMLIST, await client.BarrierAsync());
        await MoveAsync(gameId + 1, 0, 18);
        Assert.DoesNotContain(GameOpcode.S_ITEMLIST, await client.BarrierAsync());

        await MoveAsync(gameId, 0, 18);
        await client.ReadThroughAsync(GameOpcode.S_ITEMLIST);
        Assert.Equal(first, host.Inventory.GetBySlot(character, 0, 18)!.DbId);
        Assert.Null(host.Inventory.GetBySlot(character, 0, 0));
        await MoveAsync(gameId, 18, 1);
        await client.ReadThroughAsync(GameOpcode.S_ITEMLIST);
        Assert.Equal(second, host.Inventory.GetBySlot(character, 0, 18)!.DbId);
        Assert.Equal(first, host.Inventory.GetBySlot(character, 0, 1)!.DbId);

        await SortAsync((0u, first), (1u, long.MaxValue));
        Assert.DoesNotContain(GameOpcode.S_ITEMLIST, await client.BarrierAsync());
        Assert.Equal(first, host.Inventory.GetBySlot(character, 0, 1)!.DbId);
        await SortAsync((18u, first), (1u, second));
        await client.ReadThroughAsync(GameOpcode.S_ITEMLIST);
        await client.DisconnectAsync();
        var returning = await host.ConnectAsync();
        await returning.EnterWorldAsync(character);
        Assert.Equal(first, host.Inventory.GetBySlot(character, 0, 18)!.DbId);
        Assert.Equal(second, host.Inventory.GetBySlot(character, 0, 1)!.DbId);

        Task MoveAsync(ulong user, uint from, uint to, uint pocket = 0) => client.SendAsync(GameOpcode.C_MOVE_ITEM, w =>
        {
            w.WriteUInt64(0);
            w.WriteUInt64(user);
            w.WriteUInt32(0);
            w.WriteUInt32(0);
            w.WriteUInt32(from);
            w.WriteUInt32(0);
            w.WriteUInt32(pocket);
            w.WriteUInt32(to);
        });

        Task SortAsync((uint Slot, long Item) firstRow, (uint Slot, long Item) secondRow) =>
            client.SendAsync(GameOpcode.C_APPLY_INVEN_POCKET_SORT, w =>
            {
                w.WriteUInt16(2);
                w.WriteUInt16(17);
                w.WriteUInt16(0);
                w.WriteUInt16(0);
                w.WriteInt32(0);
                w.WriteByte(0);
                WriteRow(firstRow, 17, 33);
                WriteRow(secondRow, 33, 0);

                void WriteRow((uint Slot, long Item) row, ushort offset, ushort next)
                {
                    w.WriteUInt16(offset);
                    w.WriteUInt16(next);
                    w.WriteUInt32(row.Slot);
                    w.WriteInt64(row.Item);
                }
            });
    }

    [Fact]
    public async Task QuestCollectionResumesSavedStepAndSupportsCraftDeliveryAndTravel()
    {
        await using var host = new LoopbackGame(withMonster: true, withCollection: true);
        var client = await host.ConnectAsync();
        int character = host.CreateCharacter("Gatherer");
        Assert.True(host.Quests.Accept(character, 9103, step: 6, targetCount: 0));
        var entry = await client.EnterWorldAsync(character);
        var node = SSpawnCollectionPacket.Decode(entry.Single(packet => OpcodeOf(packet) == GameOpcode.S_SPAWN_COLLECTION));
        var guide = entry.Where(packet => OpcodeOf(packet) == GameOpcode.S_SPAWN_NPC)
            .Select(packet => SSpawnNpcPacket.Decode(packet)).Single(npc => npc.TemplateId == 3);
        Assert.Equal(402, node.TemplateId);
        await ContactAsync();
        var villager = ReadDialogKeys((await client.ReadThroughAsync(GameOpcode.S_DIALOG))[^1]);
        Assert.Equal((0u, 3u, 9000u, 1u), (villager.Type, villager.Key1, villager.Key2, villager.TextId));

        await client.SendAsync(new CCollectionPickstartPacket { GameId = node.GameId }.Encode());
        Assert.DoesNotContain(GameOpcode.S_COLLECTION_PICKSTART, await client.BarrierAsync());
        await client.SendLocationAsync(node.X);
        await client.SendAsync(new CCollectionPickstartPacket { GameId = node.GameId }.Encode());
        var animation = SCollectionPickstartPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_COLLECTION_PICKSTART))[^1]);
        Assert.Equal(node.GameId, animation.Collection);
        await client.SendAsync(new CCollectionPickendPacket { Type = 1 }.Encode());
        Assert.Equal(1, SCollectionPickendPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_COLLECTION_PICKEND))[^1]).Type);
        Assert.Equal(6, host.Quests.Get(character, 9103)!.Step);
        await client.SendAsync(new CCollectionPickstartPacket { GameId = node.GameId }.Encode());
        await client.ReadThroughAsync(GameOpcode.S_COLLECTION_PICKSTART);
        Assert.Equal(3, SCollectionPickendPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_COLLECTION_PICKEND))[^1]).Type);
        Assert.True(SDespawnCollectionPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_DESPAWN_COLLECTION))[^1]).Collected);
        await client.ReadThroughAsync(GameOpcode.S_QUEST_INFO);
        Assert.Equal(7, host.Quests.Get(character, 9103)!.Step);
        Assert.NotNull(FindItem(81251));
        Assert.NotNull(FindItem(81255));

        await client.SendAsync(GameOpcode.C_USE_ITEM, w =>
        {
            w.WriteUInt64(0);
            w.WriteUInt64(0);
            w.WriteUInt32(81252);
            w.WriteUInt64((ulong)FindItem(81252)!.DbId);
            for (int i = 32; i < 83; i++)
                w.WriteByte(0);
        });
        await client.ReadThroughAsync(GameOpcode.S_QUEST_INFO);
        Assert.Equal(8, host.Quests.Get(character, 9103)!.Step);
        Assert.Null(FindItem(81251));
        Assert.Null(FindItem(81255));
        Assert.NotNull(FindItem(81253));

        await client.SendLocationAsync(16350f);
        await ContactAsync();
        var contacted = await client.ReadThroughAsync(GameOpcode.S_DIALOG);
        var narrative = ReadDialogKeys(contacted[^1]);
        Assert.Equal((3u, 9103u, 8u, 7u), (narrative.Type, narrative.Key1, narrative.QuestTaskId, narrative.TextId));
        Assert.Equal(9, host.Quests.Get(character, 9103)!.Step);
        Assert.Null(FindItem(81252));
        Assert.Null(FindItem(81253));
        var work = SSpawnWorkobjectPacket.Decode(contacted.Single(packet => OpcodeOf(packet) == GameOpcode.S_SPAWN_WORKOBJECT));
        Assert.True(host.Quests.Accept(character, 9104, step: 1, targetCount: 1));
        await client.SendAsync(new CPrepareWorkobjectPacket { GameId = work.GameId }.Encode());
        var target = new PacketReader((await client.ReadThroughAsync(GameOpcode.S_LOAD_TOPO))[^1]);
        Assert.Equal(9827, target.ReadInt32());
        await client.FinishLoadingAsync();
        Assert.Equal(10, host.Quests.Get(character, 9103)!.Step);
        await client.SendLocationAsync(-13900f, -22100f, -4500f);
        Assert.DoesNotContain(GameOpcode.S_QUEST_INFO, await client.BarrierAsync());
        Assert.Equal(1, host.Quests.Get(character, 9104)!.Step);
        await client.SendLocationAsync(-13900f, -22100f, -3470f);
        await client.ReadThroughAsync(GameOpcode.S_QUEST_INFO);
        Assert.Equal(2, host.Quests.Get(character, 9104)!.Step);

        Task ContactAsync() => client.SendAsync(GameOpcode.C_NPC_CONTACT, w => w.WriteUInt64(guide.GameId));
        InventoryItemRecord? FindItem(uint id) => host.Inventory.GetByCharacter(character, 0).SingleOrDefault(item => item.ItemId == id);

        static (uint Type, uint Key1, uint Key2, uint QuestTaskId, uint TextId) ReadDialogKeys(byte[] packet)
        {
            var reader = new PacketReader(packet) { Position = 20 };
            return (reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32());
        }
    }

    [Fact]
    public async Task InventoryRequestAndOptionalPanelsReturnLocalState()
    {
        await using var host = new LoopbackGame();
        var client = await host.ConnectAsync();
        var entry = await client.EnterWorldAsync(host.CreateCharacter("First"));
        Assert.Contains(entry, packet => OpcodeOf(packet) == GameOpcode.S_LOAD_ACHIEVEMENT_LIST);
        await client.SendAsync(new CShowItemlistPacket { Container = 0, Pocket = 0, Requested = true }.Encode());
        var inventory = await client.ReadThroughAsync(GameOpcode.S_ITEMLIST);
        Assert.Contains(inventory, packet => OpcodeOf(packet) == GameOpcode.S_INVEN_USERDATA);
        var reader = new PacketReader(inventory[^1]) { Position = 16 };
        Assert.Equal(0, reader.ReadInt32());
        reader.Skip(8);
        Assert.Equal((int)SqliteInventoryStore.MaxInventorySlots, reader.ReadInt32());
        reader.Skip(12);
        Assert.True(reader.ReadBool());
        Assert.True(reader.ReadBool());
        Assert.True(reader.ReadBool());
        Assert.False(reader.ReadBool());
        Assert.True(reader.ReadBool());
        Assert.DoesNotContain(GameOpcode.S_ITEMLIST, await client.BarrierAsync());

        await client.SendAsync(GameOpcode.C_EVENT_GUIDE);
        var calendar = new PacketReader((await client.ReadThroughAsync(GameOpcode.S_EVENT_GUIDE))[^1]);
        Assert.InRange(calendar.ReadUInt16(), 4, 6);
        await client.SendAsync(new CRequestCouponListPacket().Encode());
        await client.ReadThroughAsync(GameOpcode.S_COUPON_LIST);
        await client.SendAsync(GameOpcode.C_REQUEST_RIGHT_ITEM_LIST);
        await client.ReadThroughAsync(GameOpcode.S_RIGHT_ITEM_LIST);
        await client.SendAsync(GameOpcode.C_SHOW_AWESOMIUMWEB_SHOP);
        var shop = SShowAwesomiumwebShopPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_SHOW_AWESOMIUMWEB_SHOP))[^1]);
        Assert.Equal("http://127.0.0.1:7802/shop?player=First", shop.Link);
        await client.SendAsync(GameOpcode.C_REQUEST_INGAMESTORE_PRODUCT_LIST);
        var products = await client.ReadThroughAsync(GameOpcode.S_INGAMESHOP_PRODUCT_END);
        Assert.Equal(
            [GameOpcode.S_INGAMESHOP_CATEGORY_BEGIN, GameOpcode.S_INGAMESHOP_CATEGORY_END,
             GameOpcode.S_INGAMESHOP_PRODUCT_BEGIN, GameOpcode.S_INGAMESHOP_PRODUCT_END],
            products.Select(OpcodeOf));
        Assert.All(products, packet => Assert.Equal(1, packet[4]));

        await RequestContract(91);
        Assert.DoesNotContain(GameOpcode.S_REQUEST_CONTRACT, await client.BarrierAsync());
        await RequestContract(77);
        var style = await client.ReadThroughAsync(GameOpcode.S_REQUEST_STYLE_SHOP_MARK_PRODUCTLIST);
        var contract = SRequestContractPacket.Decode(style.Single(packet => OpcodeOf(packet) == GameOpcode.S_REQUEST_CONTRACT));
        Assert.Equal(77, contract.Type);
        Assert.Equal("First", contract.SenderName);
        Assert.Equal(new byte[4], contract.Data);
        Assert.Equal(0, new PacketReader(style[^1]).ReadUInt16());

        await client.SendAsync(new CCancelContractPacket { Type = 77, Id = contract.Id + 1 }.Encode());
        Assert.DoesNotContain(GameOpcode.S_CANCEL_CONTRACT, await client.BarrierAsync());
        await client.SendAsync(new CCancelContractPacket { Type = 77, Id = contract.Id }.Encode());
        Assert.Equal(contract.Id, SCancelContractPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_CANCEL_CONTRACT))[^1]).Id);

        byte[] options = [1, 0, 0, 0];
        await RequestContract(63, options);
        var nativeStore = await client.ReadThroughAsync(GameOpcode.S_INGAMESHOP_PRODUCT_END);
        var storeContract = SRequestContractPacket.Decode(nativeStore[0]);
        Assert.Equal(63, storeContract.Type);
        Assert.Equal(options, storeContract.Data);
        Assert.Equal(products.Select(OpcodeOf), nativeStore.Skip(1).Select(OpcodeOf));

        await client.ChatAsync("!tikat");
        var probe = await client.ReadThroughAsync(GameOpcode.S_INGAMESHOP_PRODUCT_END);
        Assert.Equal(storeContract.Id, SCancelContractPacket.Decode(probe[0]).Id);
        var probeContract = SRequestContractPacket.Decode(probe[1]);
        Assert.Equal(63, probeContract.Type);
        Assert.NotEqual(storeContract.Id, probeContract.Id);
        Assert.Empty(probeContract.Data);
        Assert.Equal(products.Select(OpcodeOf), probe.Skip(2).Select(OpcodeOf));

        Task RequestContract(int type, byte[]? options = null) => client.SendAsync(GameOpcode.C_REQUEST_CONTRACT, writer =>
        {
            writer.WriteUInt64(0);
            writer.WriteUInt16(34);
            writer.WriteUInt16(36);
            writer.WriteUInt16((ushort)(options?.Length ?? 0));
            writer.WriteInt32(type);
            writer.WriteInt32(0);
            writer.WriteInt32(0);
            writer.WriteInt32(0);
            writer.WriteUtf16String("");
            if (options is not null)
                writer.WriteBytes(options);
        });
    }

    [Fact]
    public async Task LocalWebShop_ListsCatalogAndDeliversItemToOnlinePlayer()
    {
        await using var game = new LoopbackGame(withMonster: true, withWork: true);
        int firstId = game.CreateCharacter("Shopper");
        var client = await game.ConnectAsync();
        await client.EnterWorldAsync(firstId);

        int httpPort;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            httpPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        string prefix = $"http://127.0.0.1:{httpPort}/";
        using var bridgeCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var bridge = new GmBridgeServer(prefix, new ServerConfig(), game.Game.World, game.Game.Gm);
        var bridgeTask = bridge.RunAsync(bridgeCts.Token);
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(prefix) };

            var pageResponse = await http.GetAsync("/shop", bridgeCts.Token);
            Assert.Equal(HttpStatusCode.OK, pageResponse.StatusCode);
            string html = await pageResponse.Content.ReadAsStringAsync(bridgeCts.Token);
            Assert.Contains("TERA SHOP", html);

            var catalogJson = await http.GetStringAsync("/api/shop/catalog?category=Mounts&q=Night", bridgeCts.Token);
            using var doc = JsonDocument.Parse(catalogJson);
            Assert.Equal(1, doc.RootElement.GetProperty("total").GetInt32());
            Assert.Equal(60261, doc.RootElement.GetProperty("items")[0].GetProperty("templateId").GetInt32());

            var missingResponse = await http.PostAsync("/api/shop/buy",
                new StringContent("{\"player\":\"Shopper\",\"templateId\":999999,\"amount\":1}", Encoding.UTF8, "application/json"),
                bridgeCts.Token);
            Assert.Equal(HttpStatusCode.NotFound, missingResponse.StatusCode);

            var buyResponse = await http.PostAsync("/api/shop/buy",
                new StringContent("{\"player\":\"Shopper\",\"templateId\":60261,\"amount\":1}", Encoding.UTF8, "application/json"),
                bridgeCts.Token);
            Assert.Equal(HttpStatusCode.OK, buyResponse.StatusCode);

            var deliveredPackets = await client.ReadThroughAsync(GameOpcode.S_CHAT);
            Assert.Contains(deliveredPackets, packet => OpcodeOf(packet) == GameOpcode.S_ITEMLIST);
            var deliveredItem = Assert.Single(game.Inventory.GetByCharacter(firstId, SqliteInventoryStore.ContainerInventory),
                item => item.ItemId == 60261 && item.Amount == 1);

            // Exercise GF 115.02 83-byte C_USE_ITEM (ItemId at +20, DbId at +24) on the mount item
            byte[] useMount83 = new byte[83];
            BinaryPrimitives.WriteUInt16LittleEndian(useMount83.AsSpan(0, 2), 83);
            BinaryPrimitives.WriteUInt16LittleEndian(useMount83.AsSpan(2, 2), (ushort)GameOpcode.C_USE_ITEM);
            BinaryPrimitives.WriteUInt32LittleEndian(useMount83.AsSpan(20, 4), 60261u);
            BinaryPrimitives.WriteUInt64LittleEndian(useMount83.AsSpan(24, 8), (ulong)deliveredItem.DbId);
            await client.SendAsync(useMount83);
            var mountPackets = await client.ReadThroughAsync(GameOpcode.S_CHAT);
            Assert.Contains(mountPackets, packet => OpcodeOf(packet) == GameOpcode.S_MOUNT_VEHICLE);
        }
        finally
        {
            await bridgeCts.CancelAsync();
            await bridgeTask;
        }
    }

    [Fact]
    public async Task CrestsSkillLearningAndEquipmentStats_PersistAndRefresh()
    {
        await using var host = new LoopbackGame();
        int charId = host.CreateCharacter("GlyphTester");
        long weaponDbId = host.Inventory.AddItem(charId, 59053, 1);

        var client = await host.ConnectAsync();
        await client.EnterWorldAsync(charId);

        // Apply single crest
        await client.SendAsync(new CCrestApplyPacket { Id = 21001, Enable = true }.Encode());
        var applyAck = SCrestApplyPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_CREST_APPLY))[^1]);
        Assert.Equal(21001, applyAck.Id);
        Assert.True(applyAck.Enable);

        // Apply preset crest list (linked array of int32 crest IDs)
        await client.SendAsync(GameOpcode.C_CREST_APPLY_LIST, writer =>
        {
            int[] ids = [22001, 22002];
            writer.WriteUInt16((ushort)ids.Length);
            int firstOff = writer.ReserveOffset();
            writer.WriteBool(false); // UseResetItem
            writer.PatchOffsetHere(firstOff);
            for (int i = 0; i < ids.Length; i++)
            {
                ushort here = (ushort)writer.Position;
                writer.WriteUInt16(here);
                int nextOff = writer.ReserveOffset();
                writer.WriteInt32(ids[i]);
                if (i + 1 < ids.Length)
                    writer.PatchOffsetHere(nextOff);
            }
        });
        var crestInfo = ReadCrestIds((await client.ReadThroughAsync(GameOpcode.S_CREST_INFO))[^1]);
        Assert.Equal([22001, 22002], crestInfo);

        // Tooltip request for inventory weapon
        await client.SendAsync(new CShowItemTooltipExPacket { Type = 1, DbId = (ulong)weaponDbId }.Encode());
        var tooltip = SShowItemTooltipPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_SHOW_ITEM_TOOLTIP))[^1]);
        Assert.Equal(59053u, tooltip.Id);
        Assert.Equal((ulong)weaponDbId, tooltip.DbId);

        // Equip weapon -> refreshes S_PLAYER_STAT_UPDATE and S_USER_ITEMLEVEL_INFO
        await client.SendAsync(new CUseItemPacket { ItemId = 59053u, DbId = (ulong)weaponDbId }.Encode());
        var equipPackets = await client.ReadThroughAsync(GameOpcode.S_USER_ITEMLEVEL_INFO);
        Assert.Contains(equipPackets, p => OpcodeOf(p) == GameOpcode.S_EQUIP_ITEM);
        Assert.Contains(equipPackets, p => OpcodeOf(p) == GameOpcode.S_PLAYER_STAT_UPDATE);
        var ilvlEquipped = SUserItemlevelInfoPacket.Decode(equipPackets[^1]);
        Assert.True(ilvlEquipped.ItemLevel > 100f);

        // Unequip weapon -> item level drops back to 0
        await client.SendAsync(new CUnequipItemPacket { ProfileSlot = 1, InvenSlot = 10 }.Encode());
        var unequipPackets = await client.ReadThroughAsync(GameOpcode.S_USER_ITEMLEVEL_INFO);
        Assert.Contains(unequipPackets, p => OpcodeOf(p) == GameOpcode.S_UNEQUIP_ITEM);
        Assert.Equal(0f, SUserItemlevelInfoPacket.Decode(unequipPackets[^1]).ItemLevel);

        // Skill learn request -> succeeds and sends S_SKILL_LEARN_RESULT
        await client.SendAsync(new CSkillLearnRequestPacket { Contract = 0, Id = 14100062u, Active = true }.Encode());
        var learnResult = SSkillLearnResultPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_SKILL_LEARN_RESULT))[^1]);
        Assert.True(learnResult.Success);
        Assert.Equal(14100062u, learnResult.NewSkill);

        // Reconnect -> persisted crests are sent on world entry
        await client.DisconnectAsync();
        var reconnected = await host.ConnectAsync();
        var entry = await reconnected.EnterWorldAsync(charId);
        var entryCrests = ReadCrestIds(entry.Last(p => OpcodeOf(p) == GameOpcode.S_CREST_INFO));
        Assert.Equal([22001, 22002], entryCrests);

        // Disapply all clears crests
        await reconnected.SendAsync(new CCrestDisapplyAllPacket().Encode());
        var cleared = ReadCrestIds((await reconnected.ReadThroughAsync(GameOpcode.S_CREST_INFO))[^1]);
        Assert.Empty(cleared);
    }

    [Fact]
    public async Task PartyInviteContractsLeadershipTransferAndBlocklist_EnforceRules()
    {
        await using var host = new LoopbackGame();
        int alphaId = host.CreateCharacter("Alpha");
        int betaId = host.CreateCharacter("Beta");
        var alpha = await host.ConnectAsync();
        var beta = await host.ConnectAsync();
        await alpha.EnterWorldAsync(alphaId);
        await beta.EnterWorldAsync(betaId);
        await alpha.ReadThroughAsync(GameOpcode.S_SPAWN_USER);

        // Beta blocks Alpha
        await beta.SendAsync(new CBlockUserPacket { Name = "Alpha", ServerId = 1 }.Encode());
        var blockList = ReadBlockedUsers((await beta.ReadThroughAsync(GameOpcode.S_USER_BLOCK_LIST))[^1]);
        var blockedEntry = Assert.Single(blockList);
        Assert.Equal("Alpha", blockedEntry.Name);

        // Alpha's whisper is blocked
        await alpha.SendAsync(new CWhisperPacket { Target = "Beta", Message = "hi" }.Encode());
        await alpha.ReadThroughAsync(GameOpcode.S_CHAT);
        Assert.DoesNotContain(GameOpcode.S_WHISPER, await beta.BarrierAsync());

        // Alpha's party invite is blocked
        await SendPartyInviteAsync(alpha, "Beta");
        await alpha.ReadThroughAsync(GameOpcode.S_CHAT);
        Assert.DoesNotContain(GameOpcode.S_REQUEST_CONTRACT, await beta.BarrierAsync());

        // Beta unblocks Alpha
        await beta.SendAsync(new CRemoveBlockedUserPacket { PlayerId = blockedEntry.Id, ServerId = 1 }.Encode());
        var unblocked = ReadBlockedUsers((await beta.ReadThroughAsync(GameOpcode.S_USER_BLOCK_LIST))[^1]);
        Assert.Empty(unblocked);

        // Alpha sends party invite, then cancels it via C_CANCEL_CONTRACT
        await SendPartyInviteAsync(alpha, "Beta");
        var inviteReq = SRequestContractPacket.Decode((await alpha.ReadThroughAsync(GameOpcode.S_REQUEST_CONTRACT))[^1]);
        Assert.Equal(4, inviteReq.Type);
        await beta.ReadThroughAsync(GameOpcode.S_REQUEST_CONTRACT);

        await alpha.SendAsync(new CCancelContractPacket { Type = 4, Id = inviteReq.Id }.Encode());
        Assert.Equal(inviteReq.Id, SCancelContractPacket.Decode((await alpha.ReadThroughAsync(GameOpcode.S_CANCEL_CONTRACT))[^1]).Id);
        Assert.Equal(inviteReq.Id, SCancelContractPacket.Decode((await beta.ReadThroughAsync(GameOpcode.S_CANCEL_CONTRACT))[^1]).Id);

        // Alpha re-invites Beta, Beta accepts via C_ACCEPT_CONTRACT
        await SendPartyInviteAsync(alpha, "Beta");
        var inviteReq2 = SRequestContractPacket.Decode((await beta.ReadThroughAsync(GameOpcode.S_REQUEST_CONTRACT))[^1]);
        await alpha.ReadThroughAsync(GameOpcode.S_REQUEST_CONTRACT);

        await beta.SendAsync(new CAcceptContractPacket { Type = 4, Id = inviteReq2.Id }.Encode());
        var (memberCount, leaderId) = ReadPartyHeader((await alpha.ReadThroughAsync(GameOpcode.S_PARTY_MEMBER_LIST))[^1]);
        Assert.Equal((uint)alphaId, leaderId);
        Assert.Equal(2, memberCount);
        await beta.ReadThroughAsync(GameOpcode.S_PARTY_MEMBER_LIST);

        // Alpha transfers party leadership to Beta via C_CHANGE_PARTY_MANAGER
        await alpha.SendAsync(new CChangePartyManagerPacket { ServerId = 1, PlayerId = (uint)betaId }.Encode());
        var (_, transferredAlphaLeader) = ReadPartyHeader((await alpha.ReadThroughAsync(GameOpcode.S_PARTY_MEMBER_LIST))[^1]);
        var (_, transferredBetaLeader) = ReadPartyHeader((await beta.ReadThroughAsync(GameOpcode.S_PARTY_MEMBER_LIST))[^1]);
        Assert.Equal((uint)betaId, transferredAlphaLeader);
        Assert.Equal((uint)betaId, transferredBetaLeader);

        static Task SendPartyInviteAsync(LoopbackClient sender, string targetName) =>
            sender.SendAsync(GameOpcode.C_REQUEST_CONTRACT, writer =>
            {
                writer.WriteUInt64(0);
                writer.WriteUInt16(34);
                writer.WriteUInt16(0);
                writer.WriteUInt16(0);
                writer.WriteInt32(4);
                writer.WriteInt32(0);
                writer.WriteInt32(0);
                writer.WriteInt32(0);
                writer.WriteUtf16String(targetName);
            });
    }

    private static int[] ReadCrestIds(byte[] packet)
    {
        var reader = new PacketReader(packet);
        ushort count = reader.ReadUInt16();
        ushort offset = reader.ReadUInt16();
        var ids = new int[count];
        for (int i = 0; i < count; i++)
        {
            reader.Position = offset;
            _ = reader.ReadUInt16();
            offset = reader.ReadUInt16();
            ids[i] = reader.ReadInt32();
        }
        return ids;
    }

    private static (uint Id, string Name)[] ReadBlockedUsers(byte[] packet)
    {
        var reader = new PacketReader(packet);
        ushort count = reader.ReadUInt16();
        ushort offset = reader.ReadUInt16();
        var result = new (uint, string)[count];
        for (int i = 0; i < count; i++)
        {
            reader.Position = offset;
            _ = reader.ReadUInt16();
            offset = reader.ReadUInt16();
            ushort nameOff = reader.ReadUInt16();
            _ = reader.ReadUInt16(); // MyNote offset
            uint id = reader.ReadUInt32();
            string name = nameOff > 0 ? reader.ReadUtf16StringAt(nameOff) : string.Empty;
            result[i] = (id, name);
        }
        return result;
    }

    private static (int MemberCount, uint LeaderPlayerId) ReadPartyHeader(byte[] packet)
    {
        var reader = new PacketReader(packet);
        int count = reader.ReadUInt16();
        _ = reader.ReadUInt16(); // firstOffset
        _ = reader.ReadBool(); // Im
        _ = reader.ReadBool(); // Raid
        _ = reader.ReadUInt32(); // LeaderServerId
        uint leaderPlayerId = reader.ReadUInt32();
        return (count, leaderPlayerId);
    }

    private static GameOpcode OpcodeOf(byte[] packet) => (GameOpcode)new PacketReader(packet).Opcode;

    private static void AssertQuestMarker(byte[] packet, int huntingZoneId, int templateId, float x)
    {
        var reader = new PacketReader(packet);
        Assert.Equal(1, reader.ReadUInt16());
        int questOffset = reader.ReadUInt16();
        reader.Position = questOffset + 4;
        Assert.Equal(1, reader.ReadUInt16());
        int markerOffset = reader.ReadUInt16();
        reader.Position = markerOffset + 4;
        Assert.Equal(x, reader.ReadSingle());
        reader.ReadSingle();
        reader.ReadSingle();
        Assert.Equal(huntingZoneId, reader.ReadInt32());
        Assert.Equal(templateId, reader.ReadInt32());
        Assert.Equal(5, reader.ReadInt32());
    }

    private sealed class LoopbackGame : IAsyncDisposable
    {
        private readonly DirectoryInfo _data = Directory.CreateTempSubdirectory("tera-session-");
        private readonly string _databasePath;
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(20));
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<LoopbackClient> _clients = [];
        private readonly OpcodeMap _opcodes;
        private readonly Task _simulation;

        public GameServer Game { get; }
        public SqliteCharacterStore Characters { get; }
        public SqliteQuestStore Quests { get; }
        public SqliteInventoryStore Inventory { get; }

        public LoopbackGame(bool withMonster = false, bool withOpcodeOverrides = false, int monsterHp = 100,
            int respawnDelayMs = 15_000, bool withWork = false, PlayerSkillInfo[]? playerSkills = null, bool withCollection = false)
        {
            _databasePath = Path.Combine(_data.FullName, "test.db");
            GameDataCatalog catalog = GameDataCatalog.Empty;
            if (withMonster)
            {
                File.WriteAllText(Path.Combine(_data.FullName, "npcs.tsv"),
                    $"hunting_zone_id\ttemplate_id\tshape_id\tlevel\tmax_hp\tscale\tvillager\tname\n9000\t1\t1\t1\t{monsterHp}\t1\t0\tTest monster\n9000\t3\t1\t1\t100\t1\t1\tTest guide\n");
                File.WriteAllText(Path.Combine(_data.FullName, "spawns.tsv"),
                    "continent_id\thunting_zone_id\ttemplate_id\tx\ty\tz\n5\t9000\t1\t16300\t1253\t-4410\n5\t9000\t3\t16350\t1253\t-4410\n");
                QuestNpc guide = new(9000, 3);
                List<QuestTemplateInfo> quests =
                [
                    new(9100, null,
                    [
                        new(7, 9, QuestTaskKind.Kill, [new([new QuestNpc(9000, 1)], 1)], null),
                        new(9, null, QuestTaskKind.VisitNpc, [new([guide], 1)], new QuestPosition(5, 16350f, 1253f, -4410f))
                    ]),
                    new(9101, null, [new(1, null, QuestTaskKind.Kill, [new([new QuestNpc(9000, 2)], 1)], null)])
                ];
                if (withWork)
                {
                    quests.Add(new(9102, guide,
                    [
                        new(1, 2, QuestTaskKind.VisitNpc, [new([guide], 1)], null),
                        new(2, 3, QuestTaskKind.WorkObject, [new([], 1, 81234)], null),
                        new(3, null, QuestTaskKind.DeliverWorkSample, [new([guide], 1)], null)
                    ]) { IsMission = true });
                    QuestWorkObject[] work = [new(81234, 9102, 2, 2, 10, [new QuestPosition(5, 17000f, 1253f, -4410f)])];
                    File.WriteAllText(Path.Combine(_data.FullName, "work_objects.json"), JsonSerializer.Serialize(work));
                    AchievementTemplate[] achievements = [new(101, "common", 9102), new(102, "Lancer", 9102)];
                    File.WriteAllText(Path.Combine(_data.FullName, "achievements.json"), JsonSerializer.Serialize(achievements));
                    ShopCatalogItem[] shopItems = [new(60261, "Riding Skill: Night Mare", "Mounts", "skillbook", "StyleShop", 1, 0, 3, "Icon.Mount", "Summons Night Mare.")];
                    File.WriteAllText(Path.Combine(_data.FullName, "shop_items.json"), JsonSerializer.Serialize(shopItems));
                    ItemUseInfo[] itemUse = [new(60261, "Riding Skill: Night Mare", "skillbook", "SKILLBOOK", 14100062, 161)];
                    File.WriteAllText(Path.Combine(_data.FullName, "item_use.json"), JsonSerializer.Serialize(itemUse));
                }
                if (withCollection)
                {
                    quests.Add(new(9103, null,
                    [
                        new(6, 7, QuestTaskKind.Gather, [new([], 1, CollectionId: 402, ItemId: 81251)], new(5, 17000, 1253, -4410))
                            { GrantedItems = [new(81251, 1)], RestoredItems = [new(81252, 1), new(81255, 1)] },
                        new(7, 8, QuestTaskKind.UseItem, [new([], 1, ItemId: 81252)], null)
                            { ConsumedItems = [new(81251, 1), new(81255, 1)], GrantedItems = [new(81253, 1)] },
                        new(8, 9, QuestTaskKind.DeliverItem, [new([guide], 1, ItemId: 81253)], null)
                            { DialogTextId = 7, ConsumedItems = [new(81252, 1), new(81253, 1)] },
                        new(9, 10, QuestTaskKind.WorkObject, [new([], 1, 81813)], null),
                        new(10, null, QuestTaskKind.VisitNpc, [new([new QuestNpc(827, 100)], 1)], new(9827, -12142, -27790, -4393))
                    ]));
                    quests.Add(new(9104, null,
                    [
                        new(1, 2, QuestTaskKind.ReachArea, [new([], 1, TerritoryId: 82700501)], new(9827, -13900, -22100, -3470))
                        {
                            Area = new QuestArea(9827, 82700501,
                            [
                                new(9827, -14000, -22200, -3470), new(9827, -13800, -22200, -3470),
                                new(9827, -13800, -22000, -3470), new(9827, -14000, -22000, -3470)
                            ], -3700, -3200)
                        },
                        new(2, null, QuestTaskKind.VisitNpc, [new([guide], 1)], null)
                    ]));
                    QuestWorkObject[] work = [new(81813, 9103, 9, 9, 10, [new(5, 16350, 1253, -4410)])
                        { Destination = new(9827, -12142, -27790, -4393) }];
                    QuestCollection[] collections = [new(402, [new(5, 17000, 1253, -4410)])];
                    VillagerDialogue[] dialogue = [new(9000, 3, 1)];
                    File.WriteAllText(Path.Combine(_data.FullName, "work_objects.json"), JsonSerializer.Serialize(work));
                    File.WriteAllText(Path.Combine(_data.FullName, "quest_collections.json"), JsonSerializer.Serialize(collections));
                    File.WriteAllText(Path.Combine(_data.FullName, "villager_dialogues.json"), JsonSerializer.Serialize(dialogue));
                }
                File.WriteAllText(Path.Combine(_data.FullName, "quests.json"), JsonSerializer.Serialize(quests));
                catalog = GameDataCatalog.LoadFromDirectory(_data.FullName);
            }
            if (playerSkills is not null)
            {
                if (!withMonster)
                    catalog = new GameDataCatalog();
                catalog.SetPlayerSkills(playerSkills);
            }

            string mapPath = Path.Combine(_data.FullName, "opcodes.map");
            if (withOpcodeOverrides)
            {
                File.WriteAllText(mapPath, """
                    C_LOGIN_ARBITER = 25001
                    S_LOGIN_ACCOUNT_INFO = 25002
                    C_LOAD_TOPO_FIN = 25003
                    S_SPAWN_ME = 25004
                    """);
            }
            _opcodes = withOpcodeOverrides ? OpcodeMap.LoadFromFile(mapPath) : OpcodeMap.CreateDefault();
            Game = new GameServer(new ServerConfig { DatabasePath = _databasePath, NpcRespawnDelayMs = respawnDelayMs }, _opcodes, catalog);
            Characters = new SqliteCharacterStore(_databasePath);
            Quests = new SqliteQuestStore(_databasePath);
            Inventory = new SqliteInventoryStore(_databasePath);
            _listener.Start();
            _simulation = Game.RunSimulationAsync(_timeout.Token);
        }

        public int CreateCharacter(string name) => Characters.Create(new CharacterRecord
        {
            AccountName = "test",
            Name = name,
            Gender = 0,
            Race = 3,
            Class = 4,
            Appearance = new byte[8],
            Details = new byte[32],
            Shape = new byte[64]
        });

        public async Task<LoopbackClient> ConnectAsync()
        {
            var client = new TcpClient { NoDelay = true };
            var endpoint = (IPEndPoint)_listener.LocalEndpoint;
            await client.ConnectAsync(endpoint.Address, endpoint.Port, _timeout.Token);
            TcpClient accepted = await _listener.AcceptTcpClientAsync(_timeout.Token);
            accepted.NoDelay = true;
            var serverTask = Game.CreateSession(_clients.Count + 1, accepted).RunAsync(_timeout.Token);
            var connection = new LoopbackClient(client, serverTask, _opcodes, _timeout.Token);
            _clients.Add(connection);
            await connection.HandshakeAsync();
            return connection;
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            await _timeout.CancelAsync();
            await Task.WhenAll(_clients.Select(c => c.DisconnectAsync()));
            await _simulation;
            _timeout.Dispose();
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = _databasePath,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString());
            SqliteConnection.ClearPool(connection);
            _data.Delete(recursive: true);
        }
    }

    private sealed class LoopbackClient(TcpClient tcp, Task serverTask, OpcodeMap opcodes, CancellationToken ct)
    {
        private readonly NetworkStream _stream = tcp.GetStream();
        private TeraSessionCrypto _crypto = null!;

        public async Task HandshakeAsync()
        {
            byte[] greeting = new byte[4];
            await _stream.ReadExactlyAsync(greeting, ct);
            Assert.Equal(new byte[] { 1, 0, 0, 0 }, greeting);
            byte[] clientKey1 = RandomNumberGenerator.GetBytes(KeyUtils.KeySize);
            byte[] clientKey2 = RandomNumberGenerator.GetBytes(KeyUtils.KeySize);
            byte[] serverKey1 = new byte[KeyUtils.KeySize];
            byte[] serverKey2 = new byte[KeyUtils.KeySize];
            await _stream.WriteAsync(clientKey1, ct);
            await _stream.ReadExactlyAsync(serverKey1, ct);
            await _stream.WriteAsync(clientKey2, ct);
            await _stream.ReadExactlyAsync(serverKey2, ct);
            _crypto = TeraSessionCrypto.CreateClient(clientKey1, clientKey2, serverKey1, serverKey2);
        }

        public async Task LoginAsync()
        {
            await SendAsync(GameOpcode.C_LOGIN_ARBITER, writer =>
            {
                int name = writer.ReserveOffset();
                int ticket = writer.ReserveOffset();
                writer.WriteUInt16(1);
                writer.WriteUInt32(0);
                writer.WriteByte(0);
                writer.WriteUInt32(0);
                writer.WriteUInt32(115);
                writer.PatchOffsetHere(name);
                writer.WriteUtf16String("test");
                writer.PatchOffsetHere(ticket);
                writer.WriteByte(1);
            });
            await ReadThroughAsync(GameOpcode.S_LOGIN_ACCOUNT_INFO);
        }

        public Task SelectAsync(int characterId) => SendAsync(GameOpcode.C_SELECT_USER, writer => writer.WriteInt32(characterId));

        public async Task<IReadOnlyList<byte[]>> EnterWorldAsync(int characterId)
        {
            await LoginAsync();
            await SelectAsync(characterId);
            await ReadThroughAsync(GameOpcode.S_LOAD_TOPO);
            return await FinishLoadingAsync();
        }

        public async Task<IReadOnlyList<byte[]>> FinishLoadingAsync()
        {
            await SendAsync(GameOpcode.C_LOAD_TOPO_FIN);
            var packets = await ReadThroughAsync(GameOpcode.S_CHAT);
            Assert.Contains(packets, packet => new PacketReader(packet).Opcode == WireOpcode(GameOpcode.S_SPAWN_ME));
            return packets;
        }

        public Task SendLocationAsync(float x, float y = 1253f, float z = -4410f) => SendAsync(GameOpcode.C_PLAYER_LOCATION, writer =>
        {
            writer.WriteSingle(x);
            writer.WriteSingle(y);
            writer.WriteSingle(z);
            writer.WriteInt16(0);
            writer.WriteInt16(0);
            writer.WriteSingle(x);
            writer.WriteSingle(y);
            writer.WriteSingle(z);
            writer.WriteInt32(0);
            writer.WriteUInt16(0);
            writer.WriteByte(0);
        });

        public Task ChatAsync(string message) => SendAsync(GameOpcode.C_CHAT, writer =>
        {
            int offset = writer.ReserveOffset();
            writer.WriteUInt32(0);
            writer.PatchOffsetHere(offset);
            writer.WriteUtf16String(message);
        });

        public Task CastAtAsync(ulong target, float x) => SendAsync(new CStartSkillPacket
        {
            SkillId = 12345, Target = target, X = x, Y = 1253f, Z = -4410f,
            DestX = x, DestY = 1253f, DestZ = -4410f
        }.Encode());

        public async Task<GameOpcode[]> BarrierAsync()
        {
            await SendAsync(GameOpcode.C_REQUEST_GAMESTAT_PING);
            return (await ReadThroughAsync(GameOpcode.S_RESPONSE_GAMESTAT_PONG)).Select(OpcodeOf).ToArray();
        }

        public async Task SendAsync(GameOpcode opcode, Action<PacketWriter>? fill = null)
        {
            var writer = new PacketWriter(WireOpcode(opcode));
            fill?.Invoke(writer);
            await SendAsync(writer.ToArray());
        }

        public async Task SendAsync(byte[] packet)
        {
            _crypto.Encrypt(packet);
            await _stream.WriteAsync(packet, ct);
        }

        public async Task<IReadOnlyList<byte[]>> ReadThroughAsync(GameOpcode opcode)
        {
            var packets = new List<byte[]>();
            do
            {
                byte[] header = new byte[PacketReader.HeaderSize];
                await _stream.ReadExactlyAsync(header, ct);
                _crypto.Decrypt(header);
                byte[] packet = new byte[BinaryPrimitives.ReadUInt16LittleEndian(header)];
                header.CopyTo(packet, 0);
                await _stream.ReadExactlyAsync(packet.AsMemory(header.Length), ct);
                _crypto.Decrypt(packet.AsSpan(header.Length));
                packets.Add(packet);
            }
            while (new PacketReader(packets[^1]).Opcode != WireOpcode(opcode));

            return packets;
        }

        public Task DisconnectAsync()
        {
            tcp.Dispose();
            return serverTask;
        }

        private ushort WireOpcode(GameOpcode opcode) =>
            opcodes.TryGetOpcode(opcode.ToString(), out ushort code) ? code : throw new InvalidOperationException($"Missing opcode {opcode}.");
    }
}
