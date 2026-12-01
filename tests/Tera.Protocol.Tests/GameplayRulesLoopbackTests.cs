// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol.Generated;
using Tera.Server;

namespace Tera.Protocol.Tests;

public sealed partial class WorldSessionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NpcPerception_TurnsInAlertAndOnlyAggressiveNpcsInitiateCombat(bool aggressive)
    {
        await using var host = new LoopbackGame(withMonster: true,
            monsterPerception: new(80f, 360f, 40f, 360f, aggressive, 150f));
        int character = host.CreateCharacter("Perception");
        host.Characters.UpdateLocation(character, 5, 16100f, 1253f, -4410f, 0);
        var client = await host.ConnectAsync();
        var entry = await client.EnterWorldAsync(character);
        var npc = SSpawnNpcPacket.Decode(entry.Single(packet => OpcodeOf(packet) == GameOpcode.S_SPAWN_NPC
            && SSpawnNpcPacket.Decode(packet).TemplateId == 1));
        Assert.Equal(aggressive, npc.Aggressive);
        Assert.Equal(0, npc.Status);

        await client.SendLocationAsync(16240f);
        var alertPackets = await client.ReadThroughAsync(GameOpcode.S_NPC_STATUS);
        var alert = SNpcStatusPacket.Decode(alertPackets[^1]);
        var turn = SNpcLocationPacket.Decode(Assert.Single(alertPackets, packet => OpcodeOf(packet) == GameOpcode.S_NPC_LOCATION));
        Assert.Equal((npc.GameId, 1), (alert.GameId, alert.Status));
        Assert.NotEqual(0UL, alert.Target);
        Assert.Equal((npc.X, npc.X, short.MinValue), (turn.X, turn.DestX, turn.Heading));

        await client.SendLocationAsync(16265f);
        if (aggressive)
        {
            var combat = SNpcStatusPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_NPC_STATUS))[^1]);
            Assert.Equal((npc.GameId, alert.Target, 2), (combat.GameId, combat.Target, combat.Status));
            var target = SNpcTargetUserPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_NPC_TARGET_USER))[^1]);
            Assert.Equal((npc.GameId, (byte)1), (target.Target, target.Status));
            await client.ReadThroughAsync(GameOpcode.S_ACTION_STAGE);
            await client.SendLocationAsync(16100f);
            var cleared = SNpcTargetUserPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_NPC_TARGET_USER))[^1]);
            Assert.Equal((npc.GameId, (byte)0), (cleared.Target, cleared.Status));
        }
        else
        {
            await Task.Delay(450);
            Assert.DoesNotContain(GameOpcode.S_ACTION_STAGE, await client.BarrierAsync());
            await client.SendLocationAsync(16100f);
            var idle = SNpcStatusPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_NPC_STATUS))[^1]);
            Assert.Equal((npc.GameId, 0UL, 0), (idle.GameId, idle.Target, idle.Status));
        }
    }

    [Fact]
    public async Task ConfiguredCombat_ResolvesMultipleImpactsAndTracksProjectiles()
    {
        PlayerSkillInfo[] skills =
        [
            new(10705, 12345) { Impacts = [new(0, [new(100)]), new(120, [new(100)])], CooldownGroup = 1, SharedCooldownMs = 900 },
            new(10705, 23456) { Projectile = new(1000, 500, 35, VisualSkillId: 23457), CooldownGroup = 1 }
        ];
        await using var host = new LoopbackGame(withMonster: true, monsterHp: 24_000, playerSkills: skills);
        int character = host.CreateCharacter("CombatRules");
        var client = await host.ConnectAsync();
        var initial = await client.EnterWorldAsync(character);
        var mob = initial.Where(p => OpcodeOf(p) == GameOpcode.S_SPAWN_NPC).Select(p => SSpawnNpcPacket.Decode(p))
            .Single(p => p.TemplateId == 1);
        await client.CastAtAsync(mob.GameId, 16260);
        await client.SendAsync(ProjectileCast());
        var rejected = await client.ReadThroughAsync(GameOpcode.S_CANNOT_START_SKILL);
        var areaResults = await client.ReadThroughAsync(GameOpcode.S_ACTION_END);
        Assert.Equal(2, rejected.Concat(areaResults).Count(p => OpcodeOf(p) == GameOpcode.S_EACH_SKILL_RESULT
            && SEachSkillResultPacket.Decode(p).Target == mob.GameId));

        await Task.Delay(350);
        await client.SendAsync(ProjectileCast());
        var launched = SStartUserProjectilePacket.Decode((await client.ReadThroughAsync(GameOpcode.S_START_USER_PROJECTILE))[^1]);
        Assert.Equal(23457UL, launched.SkillId);
        await client.SendAsync(GameOpcode.C_HIT_USER_PROJECTILE);
        var hits = await client.ReadThroughAsync(GameOpcode.S_END_USER_PROJECTILE);
        var end = SEndUserProjectilePacket.Decode(hits[^1]);
        Assert.Equal(launched.Id, end.Id);
        Assert.Equal(mob.GameId, end.Target);
        Assert.Single(hits, p => OpcodeOf(p) == GameOpcode.S_EACH_SKILL_RESULT && SEachSkillResultPacket.Decode(p).Target == mob.GameId);
        SActionEndPacket actionEnd;
        do
        {
            actionEnd = SActionEndPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_ACTION_END))[^1]);
        }
        while (actionEnd.GameId != launched.GameId);
        Assert.Equal(16260f, actionEnd.X);

        static byte[] ProjectileCast() => new CStartSkillPacket
        {
            SkillId = 0x10000000 | 23456, X = 16260, Y = 1253, Z = -4410, DestX = 16500, DestY = 1253, DestZ = -4410
        }.Encode();
    }

    [Fact]
    public async Task ServiceCommands_ApplyInventoryAndCurrencyChangesAtomically()
    {
        const uint ingredient = 130001;
        const uint result = 130002;
        const uint companion = 130003;
        var rules = new GameplayRules
        {
            Vendors = [new(new(9000, 3), [new(ingredient, 200, 80), new(companion, 10)])],
            Recipes = [new(1001, [new(ingredient, 2)], new(result, 1))],
            Upgrades = [new(result, ingredient, 1, 100, 1)],
            Companions = [new(companion, new(9000, 3))]
        };
        await using var host = new LoopbackGame(withMonster: true, gameplay: rules);
        int seller = host.CreateCharacter("Crafter");
        int buyer = host.CreateCharacter("Buyer");
        var client = await host.ConnectAsync();
        await client.EnterWorldAsync(seller);
        long balance = host.Characters.GetById(seller)!.Money;

        await Command(client, "!craft 1001");
        Assert.DoesNotContain(host.Inventory.GetByCharacter(seller), x => x.ItemId == result);
        await Command(client, $"!buy {ingredient} 6");
        await Command(client, "!craft 1001");
        uint slot = Assert.Single(host.Inventory.GetByCharacter(seller), x => x.ItemId == result).Slot;
        await Command(client, $"!deposit {slot} 0");
        Assert.Equal(result, host.Inventory.GetBySlot(seller, SqliteInventoryStore.ContainerVault, 0)?.ItemId);
        await Command(client, $"!withdraw 0 {slot}");
        await Command(client, $"!upgrade {slot}");
        Assert.Equal(1u, host.Inventory.GetBySlot(seller, SqliteInventoryStore.ContainerInventory, slot)?.Enchant);
        await Command(client, $"!listitem {slot} 1 800");
        Assert.Empty(host.Inventory.GetBrokerListings(result));
        await Command(client, "!craft 1001");
        var saleItem = Assert.Single(host.Inventory.GetByCharacter(seller), x => x.ItemId == result && x.Enchant == 0);
        await Command(client, $"!listitem {saleItem.Slot} 1 800");
        var listing = Assert.Single(host.Inventory.GetBrokerListings(result));

        var shopper = await host.ConnectAsync();
        await shopper.EnterWorldAsync(buyer);
        await Command(shopper, $"!purchase {listing.Id}");
        Assert.Empty(host.Inventory.GetBrokerListings(result));
        Assert.Single(host.Inventory.GetByCharacter(buyer), x => x.ItemId == result);
        await Command(shopper, $"!purchase {listing.Id}");
        Assert.Equal(1u, Assert.Single(host.Inventory.GetByCharacter(buyer), x => x.ItemId == result).Amount);
        await Command(client, "!collectsales");
        Assert.Equal(balance - 1200 - 100 + 800, host.Characters.GetById(seller)?.Money);

        await Command(client, $"!buy {companion} 1");
        var token = Assert.Single(host.Inventory.GetByCharacter(seller), x => x.ItemId == companion);
        await client.SendAsync(new CUseItemPacket { ItemId = companion, DbId = (ulong)token.DbId }.Encode());
        await client.ReadThroughAsync(GameOpcode.S_CHAT);
        Assert.Equal(companion, Assert.Single(host.Inventory.GetCompanions(seller)));
        var summoned = await Command(client, $"!companion {companion}");
        Assert.Contains(summoned, p => OpcodeOf(p) == GameOpcode.S_SPAWN_NPC);
        Assert.Contains(await Command(client, "!companion 0"), p => OpcodeOf(p) == GameOpcode.S_DESPAWN_NPC);

        static async Task<IReadOnlyList<byte[]>> Command(LoopbackClient client, string text)
        {
            await client.ChatAsync(text);
            return await client.ReadThroughAsync(GameOpcode.S_CHAT);
        }
    }

    [Fact]
    public async Task GatheringNode_GrantsConfiguredItemAndRespawns()
    {
        var rules = new GameplayRules
        {
            GatheringNodes = [new(100, 402, new(5, 16280, 1253, -4410), new(130001, 2), 1000)]
        };
        await using var host = new LoopbackGame(gameplay: rules);
        int character = host.CreateCharacter("Gatherer");
        var client = await host.ConnectAsync();
        var initial = await client.EnterWorldAsync(character);
        var node = SSpawnCollectionPacket.Decode(Assert.Single(initial, packet => OpcodeOf(packet) == GameOpcode.S_SPAWN_COLLECTION));
        await client.SendAsync(new CCollectionPickstartPacket { GameId = node.GameId }.Encode());
        var completed = SCollectionPickendPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_COLLECTION_PICKEND))[^1]);
        Assert.Equal(3, completed.Type);
        Assert.Equal(2u, Assert.Single(host.Inventory.GetByCharacter(character), x => x.ItemId == 130001).Amount);
        var respawn = SSpawnCollectionPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_SPAWN_COLLECTION))[^1]);
        Assert.NotEqual(node.GameId, respawn.GameId);
    }

    [Fact]
    public async Task PartyKill_SharesProgressAndKeepsLootPrivate()
    {
        var rules = new GameplayRules
        {
            RequiredExperience = new() { [1] = 10 },
            PartyCreditRange = 400,
            Npcs = [new(new(9000, 1), Loot: [new(130010, 2, 2)])]
        };
        await using var host = new LoopbackGame(withMonster: true, gameplay: rules);
        int attackerId = host.CreateCharacter("LootOwner");
        int peerId = host.CreateCharacter("LootPeer");
        Assert.True(host.Quests.Accept(peerId, 9100, 7, 1));
        var attacker = await host.ConnectAsync();
        var entry = await attacker.EnterWorldAsync(attackerId);
        var mob = entry.Where(p => OpcodeOf(p) == GameOpcode.S_SPAWN_NPC).Select(p => SSpawnNpcPacket.Decode(p))
            .Single(p => p.TemplateId == 1);
        var peer = await host.ConnectAsync();
        await peer.EnterWorldAsync(peerId);
        await attacker.ChatAsync("!party LootPeer");
        await attacker.ReadThroughAsync(GameOpcode.S_CHAT);
        await attacker.CastAtAsync(mob.GameId, 16260);
        var drop = SSpawnDropitemPacket.Decode((await attacker.ReadThroughAsync(GameOpcode.S_SPAWN_DROPITEM))[^1]);
        Assert.Equal(130010u, drop.Item);
        var updates = await peer.ReadThroughAsync(GameOpcode.S_QUEST_INFO);
        Assert.DoesNotContain(updates, p => OpcodeOf(p) == GameOpcode.S_SPAWN_DROPITEM);
        Assert.Equal(9, host.Quests.Get(peerId, 9100)?.Step);
        Assert.Equal(2, host.Characters.GetById(peerId)?.Level);
        Assert.Equal(7, host.Characters.GetById(peerId)?.Exp);
        await peer.SendAsync(new CTryLootDropitemPacket { GameId = drop.GameId }.Encode());
        Assert.DoesNotContain(GameOpcode.S_SPAWN_DROPITEM, await peer.BarrierAsync());
        Assert.DoesNotContain(host.Inventory.GetByCharacter(peerId), item => item.ItemId == 130010);
        await attacker.SendAsync(new CTryLootDropitemPacket { GameId = drop.GameId }.Encode());
        await attacker.ReadThroughAsync(GameOpcode.S_DESPAWN_DROPITEM);
        Assert.DoesNotContain(GameOpcode.S_DESPAWN_DROPITEM, await peer.BarrierAsync());
        Assert.Equal(2u, Assert.Single(host.Inventory.GetByCharacter(attackerId), item => item.ItemId == 130010).Amount);
    }

    [Fact]
    public async Task Revive_ReachesConfiguredSafeLocation()
    {
        var rules = new GameplayRules { ReviveLocations = [new(5, new(7, 900, 200, 125))] };
        await using var host = new LoopbackGame(gameplay: rules);
        int character = host.CreateCharacter("ReviveRules");
        var client = await host.ConnectAsync();
        await client.EnterWorldAsync(character);
        var session = Assert.Single(host.Game.World.GetOnlineSessions());
        Assert.True(session.ApplyDamage(session.MaxHp).Died);
        await client.SendAsync(new CReviveNowPacket { Type = 0 }.Encode());
        await client.ReadThroughAsync(GameOpcode.S_LOAD_TOPO);
        Assert.Equal(7, host.Characters.GetById(character)?.ZoneId);
        Assert.Equal(session.MaxHp, host.Characters.GetById(character)?.Hp);
        await client.FinishLoadingAsync();
    }
}
