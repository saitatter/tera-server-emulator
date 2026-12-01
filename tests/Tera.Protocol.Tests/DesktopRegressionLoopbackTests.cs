// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol.Generated;
using Tera.Protocol.Packets;

namespace Tera.Protocol.Tests;

public sealed partial class WorldSessionTests
{
    [Fact]
    public async Task SceneReadyRebuildsTheReceivingClientsPeersInOrder()
    {
        await using var host = new LoopbackGame();
        int firstId = host.CreateCharacter("FirstView");
        int secondId = host.CreateCharacter("SecondView");
        var first = await host.ConnectAsync();
        await first.EnterWorldAsync(firstId);
        var second = await host.ConnectAsync();
        var entry = await second.EnterWorldAsync(secondId);
        var firstSpawn = SSpawnUserPacket.Decode(Assert.Single(entry, p => OpcodeOf(p) == GameOpcode.S_SPAWN_USER));
        var secondSpawn = SSpawnUserPacket.Decode((await first.ReadThroughAsync(GameOpcode.S_SPAWN_USER))[^1]);
        Assert.Equal((uint)firstId, firstSpawn.PlayerId);
        Assert.Equal((uint)secondId, secondSpawn.PlayerId);

        await second.SendAsync(GameOpcode.C_SET_VISIBLE_RANGE, writer => writer.WriteUInt32(4500));
        await AssertReplacementAsync(second, firstSpawn.GameId);
        Assert.DoesNotContain(await first.BarrierAsync(), opcode => opcode is GameOpcode.S_SPAWN_USER or GameOpcode.S_DESPAWN_USER);

        await first.SendLocationAsync(16310);
        await AssertReplacementAsync(first, secondSpawn.GameId);
        var movement = await second.ReadThroughAsync(GameOpcode.S_USER_LOCATION);
        Assert.DoesNotContain(movement, packet => OpcodeOf(packet) is GameOpcode.S_SPAWN_USER or GameOpcode.S_DESPAWN_USER);

        await second.SendAsync(new CEndMoviePacket { Movie = 301 }.Encode());
        await AssertReplacementAsync(second, firstSpawn.GameId);

        static async Task AssertReplacementAsync(LoopbackClient viewer, ulong gameId)
        {
            var packets = await viewer.ReadThroughAsync(GameOpcode.S_SPAWN_USER);
            Assert.Equal(gameId, SDespawnUserPacket.Decode(Assert.Single(packets, p => OpcodeOf(p) == GameOpcode.S_DESPAWN_USER)).GameId);
            Assert.Equal(gameId, SSpawnUserPacket.Decode(packets[^1]).GameId);
        }
    }

    [Fact]
    public async Task RejectedPressedSkillCannotApplyDamageOnRelease()
    {
        const uint skillId = 12345;
        uint template = TeraTemplateId.Compute(3, 0, 4);
        PlayerSkillInfo[] skills = [new(template, skillId, CooldownMs: 5000) { HitOnRelease = true }];
        await using var host = new LoopbackGame(withMonster: true, monsterHp: 10_000, playerSkills: skills);
        var client = await host.ConnectAsync();
        await client.EnterWorldAsync(host.CreateCharacter("PressTester"));

        await PressAsync(false);
        Assert.DoesNotContain(GameOpcode.S_EACH_SKILL_RESULT, await client.BarrierAsync());
        await PressAsync(true);
        var accepted = await client.ReadThroughAsync(GameOpcode.S_ACTION_STAGE);
        Assert.DoesNotContain(accepted, p => OpcodeOf(p) == GameOpcode.S_EACH_SKILL_RESULT);
        var cooldown = SStartCooltimeSkillPacket.Decode(Assert.Single(accepted, p => OpcodeOf(p) == GameOpcode.S_START_COOLTIME_SKILL));
        Assert.Equal(0x10000000UL | skillId, cooldown.SkillId);
        await PressAsync(false);
        var completed = await client.ReadThroughAsync(GameOpcode.S_ACTION_END);
        Assert.Single(completed, p => OpcodeOf(p) == GameOpcode.S_EACH_SKILL_RESULT);

        await PressAsync(true);
        await client.ReadThroughAsync(GameOpcode.S_CANNOT_START_SKILL);
        await PressAsync(false);
        Assert.DoesNotContain(GameOpcode.S_EACH_SKILL_RESULT, await client.BarrierAsync());

        Task PressAsync(bool pressed) => client.SendAsync(GameOpcode.C_PRESS_SKILL, writer =>
        {
            writer.WriteUInt64(0);
            writer.WriteUInt64(0x10000000UL | skillId);
            writer.WriteBool(pressed);
            writer.WriteSingle(16260);
            writer.WriteSingle(1253);
            writer.WriteSingle(-4410);
            writer.WriteInt16(0);
        });
    }

    [Fact]
    public async Task GroundedAmbientNpcCanBeAttackedWithoutAggro()
    {
        await using var host = new LoopbackGame(withMonster: true, withAmbientCritter: true);
        var client = await host.ConnectAsync();
        var entry = await client.EnterWorldAsync(host.CreateCharacter("CritterTester"));
        var critter = entry.Where(p => OpcodeOf(p) == GameOpcode.S_SPAWN_NPC).Select(p => SSpawnNpcPacket.Decode(p))
            .Single(p => p.TemplateId == 20);
        Assert.Equal((16290f, 1300f, -4393f), (critter.X, critter.Y, critter.Z));
        Assert.False(critter.Villager);
        Assert.False(critter.Aggressive);
        await client.CastAtAsync(critter.GameId, 16260);
        var damage = SEachSkillResultPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_EACH_SKILL_RESULT))[^1]);
        Assert.Equal(critter.GameId, damage.Target);
        Assert.Equal(critter.GameId, SDespawnNpcPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_DESPAWN_NPC))[^1]).GameId);
    }

    [Fact]
    public async Task MissionHistoryAndPendingDeliverySurviveReentry()
    {
        await using var host = new LoopbackGame(withMonster: true, withWork: true, withDeliveryPhase: true);
        int character = host.CreateCharacter("DeliveryTester");
        Complete(9102);
        Complete(9100);
        Assert.True(host.Quests.Accept(character, 59902, 8, 1));
        Assert.True(host.Inventory.AddItem(character, 81253, 1) > 0);

        var client = await host.ConnectAsync();
        var entry = await client.EnterWorldAsync(character);
        byte[] history = Assert.Single(entry, p => OpcodeOf(p) == GameOpcode.S_COMPLETED_MISSION_INFO);
        Assert.Equal(9102, Assert.Single(SCompletedMissionInfoPacket.Decode(history).Missions).QuestId);
        var packet = new PacketReader(history);
        Assert.Equal(1, packet.ReadUInt16());
        Assert.Equal(8, packet.ReadUInt16());
        Assert.Equal(8, packet.ReadUInt16());
        Assert.Equal(0, packet.ReadUInt16());
        Assert.Equal(9102, packet.ReadInt32());

        var spawns = entry.Where(p => OpcodeOf(p) == GameOpcode.S_SPAWN_NPC).Select(p => SSpawnNpcPacket.Decode(p)).ToArray();
        Assert.DoesNotContain(spawns, npc => npc.HuntingZoneId == 599 && npc.TemplateId == 122);
        var receiver = Assert.Single(spawns, npc => npc.HuntingZoneId == 599 && npc.TemplateId == 116);
        await client.SendAsync(new CNpcContactPacket { GameId = receiver.GameId }.Encode());
        await client.ReadThroughAsync(GameOpcode.S_DIALOG);
        Assert.Equal(9, host.Quests.Get(character, 59902)?.Step);
        Assert.DoesNotContain(host.Inventory.GetByCharacter(character, SqliteInventoryStore.ContainerInventory), item => item.ItemId == 81253);

        void Complete(int questId)
        {
            Assert.True(host.Quests.Accept(character, questId, 1, 0));
            Assert.NotNull(host.Quests.AdvanceStep(character, questId, 1, 0, 0));
            Assert.True(host.Quests.Complete(character, questId));
        }
    }
}
