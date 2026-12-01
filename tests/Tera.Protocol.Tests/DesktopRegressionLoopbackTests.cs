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

    [Theory]
    [InlineData(GameOpcode.C_START_TARGETED_SKILL, 1, false)]
    [InlineData(GameOpcode.C_START_INSTANCE_SKILL, 2, false)]
    [InlineData(GameOpcode.C_START_COMBO_INSTANT_SKILL, 2, false)]
    [InlineData(GameOpcode.C_START_INSTANCE_SKILL_EX, 0, true)]
    public async Task PaddedSkillRequestsStartCooldowns(GameOpcode opcode, int listHeaders, bool extended)
    {
        const uint skillId = 12345;
        uint template = TeraTemplateId.Compute(3, 0, 4);
        await using var host = new LoopbackGame(playerSkills: [new(template, skillId, CooldownMs: 5000)]);
        var client = await host.ConnectAsync();
        await client.EnterWorldAsync(host.CreateCharacter("CooldownTester"));

        await SendCastAsync();
        var cooldown = SStartCooltimeSkillPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_START_COOLTIME_SKILL))[^1]);
        Assert.Equal(0x10000000UL | skillId, cooldown.SkillId);
        Assert.Equal(5000, cooldown.Milliseconds);
        await SendCastAsync();
        var rejection = SCannotStartSkillPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_CANNOT_START_SKILL))[^1]);
        Assert.Equal(cooldown.SkillId, rejection.SkillId);

        Task SendCastAsync() => client.SendAsync(opcode, writer =>
        {
            writer.WriteUInt64(0x1234567890ABCDEF);
            for (int i = 0; i < listHeaders; i++)
                writer.WriteUInt32(0);
            writer.WriteUInt64(0x10000000UL | skillId);
            if (extended)
                writer.WriteUInt64(0);
            WriteLocation(writer);
            if (extended)
                WriteLocation(writer);
            writer.WriteInt16(0);
            if (opcode == GameOpcode.C_START_TARGETED_SKILL)
                WriteLocation(writer);
            if (opcode == GameOpcode.C_START_INSTANCE_SKILL)
            {
                writer.WriteBool(false);
                WriteLocation(writer);
            }
            if (extended || opcode == GameOpcode.C_START_INSTANCE_SKILL)
                writer.WriteBool(false);
        });

        static void WriteLocation(PacketWriter writer)
        {
            writer.WriteSingle(16260);
            writer.WriteSingle(1253);
            writer.WriteSingle(-4410);
        }
    }

    [Fact]
    public async Task QuestAbandonValidatesTheEntireListAndClearsItsWorkObject()
    {
        await using var host = new LoopbackGame(withMonster: true, withWork: true);
        int character = host.CreateCharacter("AbandonTester");
        Assert.True(host.Quests.Accept(character, 9102, 2, 1));
        Assert.True(host.Quests.Accept(character, 9101, 1, 1));
        Assert.True(host.Quests.Accept(character, 9100, 7, 1));
        var client = await host.ConnectAsync();
        var entry = await client.EnterWorldAsync(character);
        var work = SSpawnWorkobjectPacket.Decode(Assert.Single(entry, p => OpcodeOf(p) == GameOpcode.S_SPAWN_WORKOBJECT));
        var info = SQuestInfoPacket.Decode(Assert.Single(entry, p => OpcodeOf(p) == GameOpcode.S_QUEST_INFO));
        var marker = Assert.Single(info.Quests.Single(q => q.Id == 9102).Dialogs);
        Assert.Equal((work.X, work.Y, work.Z, 5), (marker.X, marker.Y, marker.Z, marker.Zone));

        await SendCancelAsync(23);
        await client.BarrierAsync();
        Assert.NotNull(host.Quests.Get(character, 9102));
        Assert.NotNull(host.Quests.Get(character, 9101));

        await SendCancelAsync(16);
        var updates = await client.ReadThroughAsync(GameOpcode.S_DESPAWN_WORKOBJECT);
        Assert.Equal(work.GameId, SDespawnWorkobjectPacket.Decode(updates[^1]).GameId);
        Assert.Null(host.Quests.Get(character, 9102));
        Assert.Null(host.Quests.Get(character, 9101));
        Assert.NotNull(host.Quests.Get(character, 9100));

        Task SendCancelAsync(ushort secondSelf) => client.SendAsync(GameOpcode.C_CANCEL_QUEST, writer =>
        {
            writer.WriteUInt16(2);
            writer.WriteUInt16(8);
            writer.WriteUInt16(8);
            writer.WriteUInt16(16);
            writer.WriteUInt32(9102);
            writer.WriteUInt16(secondSelf);
            writer.WriteUInt16(0);
            writer.WriteUInt32(9101);
        });
    }

    [Theory]
    [InlineData(GameOpcode.C_START_INSTANCE_SKILL)]
    [InlineData(GameOpcode.C_START_COMBO_INSTANT_SKILL)]
    public async Task ProjectileUsesInstanceEndpointAndReconcilesOnlyItsOwnersReport(GameOpcode opcode)
    {
        const uint skillId = 12345;
        PlayerSkillInfo[] skills = [new(10705, skillId) { Projectile = new(1000, 1200, 35) }];
        await using var host = new LoopbackGame(withMonster: true, monsterHp: 24_000, playerSkills: skills);
        var client = await host.ConnectAsync();
        var observer = await host.ConnectAsync();
        var entry = await client.EnterWorldAsync(host.CreateCharacter("ProjectileOwner"));
        await observer.EnterWorldAsync(host.CreateCharacter("ProjectileObserver"));
        var mob = entry.Where(p => OpcodeOf(p) == GameOpcode.S_SPAWN_NPC).Select(p => SSpawnNpcPacket.Decode(p))
            .Single(p => p.TemplateId == 1);
        await SendCastAsync(malformed: true);
        Assert.DoesNotContain(GameOpcode.S_START_USER_PROJECTILE, await client.BarrierAsync());

        await SendCastAsync(malformed: false);
        var launch = SStartUserProjectilePacket.Decode((await client.ReadThroughAsync(GameOpcode.S_START_USER_PROJECTILE))[^1]);
        Assert.Equal(16300f, launch.DestX);
        Assert.Equal(2300f, launch.DestY);
        await Task.Delay(175);

        var report = new CHitUserProjectilePacket
        {
            Id = launch.Id,
            End = true,
            X = mob.X, Y = mob.Y, Z = mob.Z,
            Targets = [new ProjectileHitTarget { GameId = mob.GameId }, new ProjectileHitTarget { GameId = mob.GameId }]
        };
        await observer.SendAsync(report.Encode());
        Assert.DoesNotContain(GameOpcode.S_END_USER_PROJECTILE, await observer.BarrierAsync());
        await client.SendAsync((report with { Targets = [new ProjectileHitTarget { GameId = ulong.MaxValue }] }).Encode());
        Assert.DoesNotContain(GameOpcode.S_EACH_SKILL_RESULT, await client.BarrierAsync());
        await client.SendAsync(report.Encode());
        var resolved = await client.ReadThroughAsync(GameOpcode.S_END_USER_PROJECTILE);
        Assert.Single(resolved, p => OpcodeOf(p) == GameOpcode.S_EACH_SKILL_RESULT);
        var finished = SEndUserProjectilePacket.Decode(resolved[^1]);
        Assert.Equal((launch.Id, mob.GameId), (finished.Id, finished.Target));
        await client.SendAsync(report.Encode());
        Assert.DoesNotContain(GameOpcode.S_END_USER_PROJECTILE, await client.BarrierAsync());

        Task SendCastAsync(bool malformed) => client.SendAsync(opcode, writer =>
        {
            writer.WriteUInt64(0x1);
            writer.WriteUInt16(1);
            int targetOffset = writer.ReserveOffset();
            writer.WriteUInt16(1);
            int endpointOffset = writer.ReserveOffset();
            writer.WriteUInt64(0x10000000UL | skillId);
            writer.WriteSingle(16300);
            writer.WriteSingle(1100);
            writer.WriteSingle(-4410);
            writer.WriteInt16(0);
            if (opcode == GameOpcode.C_START_INSTANCE_SKILL)
            {
                writer.WriteBool(false);
                writer.WriteSingle(0);
                writer.WriteSingle(0);
                writer.WriteSingle(0);
                writer.WriteBool(false);
            }

            writer.PatchOffsetHere(endpointOffset);
            writer.WriteUInt16(malformed ? (ushort)12 : (ushort)writer.Position);
            writer.WriteUInt16(0);
            writer.WriteSingle(mob.X);
            writer.WriteSingle(mob.Y);
            writer.WriteSingle(mob.Z);
            writer.PatchOffsetHere(targetOffset);
            writer.WriteUInt16((ushort)writer.Position);
            writer.WriteUInt16(0);
            writer.WriteUInt32(0);
            writer.WriteUInt64(mob.GameId);
            writer.WriteUInt32(0);
        });
    }

    [Fact]
    public async Task WorkObjectVisualFollowsTheTaskAndStartsItsInteraction()
    {
        await using var host = new LoopbackGame(withMonster: true, withWork: true);
        int character = host.CreateCharacter("ActiveWork");
        Assert.True(host.Quests.Accept(character, 9102, 2, 1));
        var client = await host.ConnectAsync();
        var entry = await client.EnterWorldAsync(character);
        var work = SSpawnWorkobjectPacket.Decode(Assert.Single(entry, p => OpcodeOf(p) == GameOpcode.S_SPAWN_WORKOBJECT));
        var prop = Assert.Single(entry.Where(p => OpcodeOf(p) == GameOpcode.S_SPAWN_NPC).Select(p => SSpawnNpcPacket.Decode(p)),
            npc => npc.TemplateId == 22);
        Assert.Equal((work.X - 5, work.Y, work.Z), (prop.X, prop.Y, prop.Z));

        var other = await host.ConnectAsync();
        var withoutTask = await other.EnterWorldAsync(host.CreateCharacter("NoWork"));
        Assert.DoesNotContain(withoutTask, p => OpcodeOf(p) == GameOpcode.S_SPAWN_WORKOBJECT
            || OpcodeOf(p) == GameOpcode.S_SPAWN_NPC && SSpawnNpcPacket.Decode(p).TemplateId == 22);

        await client.SendLocationAsync(work.X);
        await client.SendAsync(new CNpcContactPacket { GameId = prop.GameId }.Encode());
        var preparation = SPrepareWorkobjectPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_PREPARE_WORKOBJECT))[^1]);
        Assert.Equal(work.GameId, preparation.WorkObject);
        var start = SStartActionScriptPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_START_ACTION_SCRIPT))[^1]);
        Assert.Equal((work.GameId, 900001u), (start.GameId, start.ScriptId));
        await client.ReadThroughAsync(GameOpcode.S_PREPARE_DONE_WORKOBJECT);
        var end = SStartActionScriptPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_START_ACTION_SCRIPT))[^1]);
        Assert.Equal((work.GameId, 900002u), (end.GameId, end.ScriptId));
        var spawned = SSpawnNpcPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_SPAWN_NPC))[^1]);
        Assert.Equal(99u, spawned.TemplateId);
        Assert.InRange(MathF.Abs(MathF.Sqrt(MathF.Pow(spawned.X - work.X, 2) + MathF.Pow(spawned.Y - work.Y, 2)) - 25f), 0f, 0.1f);
        await client.ReadThroughAsync(GameOpcode.S_ABNORMALITY_BEGIN);
        await client.BarrierAsync();
        Assert.Equal(3, host.Quests.Get(character, 9102)?.Step);
        Assert.Equal(1u, Assert.Single(host.Inventory.GetByCharacter(character), item => item.ItemId == 130031).Amount);
        await client.SendAsync(new CPrepareWorkobjectPacket { GameId = work.GameId }.Encode());
        await client.BarrierAsync();
        Assert.Equal(1u, Assert.Single(host.Inventory.GetByCharacter(character), item => item.ItemId == 130031).Amount);
    }

    [Fact]
    public async Task DashLocationUpdatesOnlyItsActiveStageAndSurvivesActionEnd()
    {
        const ulong skill = 0x10000000 | 70100;
        PlayerSkillInfo[] skills = [new(10705, 70100, StageDurationsMs: [700], IsNonDamaging: true) { MovesCaster = true }];
        await using var host = new LoopbackGame(playerSkills: skills, gameplay: new()
        {
            NavigationBlockers = [new(5, 16300, 1200, 16320, 1300)]
        });
        var client = await host.ConnectAsync();
        var other = await host.ConnectAsync();
        await client.EnterWorldAsync(host.CreateCharacter("DashCaster"));
        await other.EnterWorldAsync(host.CreateCharacter("DashObserver"));

        await client.SendAsync(new CStartSkillPacket { SkillId = skill, X = 16260, Y = 1253, Z = -4410 }.Encode());
        await client.ReadThroughAsync(GameOpcode.S_ACTION_STAGE);
        await SendDashAsync(stage: 1, x: 16100);
        await SendDashAsync(stage: 0, x: 15000);
        await SendDashAsync(stage: 0, x: 16450);
        await SendDashAsync(stage: 0, x: 15960);
        var peerPackets = await other.ReadThroughAsync(GameOpcode.S_USER_LOCATION_IN_ACTION);
        var peerLocation = SUserLocationInActionPacket.Decode(peerPackets[^1]);
        Assert.Equal(15960, peerLocation.X);
        var end = SActionEndPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_ACTION_END))[^1]);
        Assert.Equal((15960f, 1253f, -4410f), (end.X, end.Y, end.Z));

        Task SendDashAsync(uint stage, float x) => client.SendAsync(GameOpcode.C_NOTIFY_LOCATION_IN_DASH, writer =>
        {
            writer.WriteUInt64(skill);
            writer.WriteUInt32(stage);
            writer.WriteSingle(x);
            writer.WriteSingle(1253);
            writer.WriteSingle(-4410);
            writer.WriteInt16(0);
        });
    }

    [Fact]
    public async Task KillObjectiveRemovesMarkersFromSurvivingTemplatesForTheCreditedPlayer()
    {
        await using var host = new LoopbackGame(withMonster: true, withCompoundKill: true);
        int character = host.CreateCharacter("KillMarkers");
        int other = host.CreateCharacter("OtherTracker");
        Assert.True(host.Quests.Accept(character, 9105, 1, 2));
        Assert.True(host.Quests.Accept(other, 9105, 1, 2));
        var client = await host.ConnectAsync();
        var entry = await client.EnterWorldAsync(character);
        var observer = await host.ConnectAsync();
        var observerEntry = await observer.EnterWorldAsync(other);
        Assert.Equal([1, 2], GetTargets(observerEntry));
        Assert.Equal([1, 2], GetTargets(entry));
        var npcs = entry.Where(p => OpcodeOf(p) == GameOpcode.S_SPAWN_NPC).Select(p => SSpawnNpcPacket.Decode(p)).ToArray();
        var sameTemplate = npcs.Where(npc => npc.TemplateId == 1).ToArray();
        Assert.Equal(2, sameTemplate.Length);
        await client.CastAtAsync(sameTemplate[0].GameId, 16260);
        var partial = await client.ReadThroughAsync(GameOpcode.S_QUEST_INFO);
        Assert.Contains(partial, p => OpcodeOf(p) == GameOpcode.S_CLEAR_QUEST_INFO);
        Assert.Equal([2], GetTargets(partial));
        Assert.DoesNotContain(partial, p => OpcodeOf(p) == GameOpcode.S_DESPAWN_NPC
            && SDespawnNpcPacket.Decode(p).GameId == sameTemplate[1].GameId);
        Assert.DoesNotContain(GameOpcode.S_CLEAR_QUEST_INFO, await observer.BarrierAsync());

        await client.CastAtAsync(npcs.Single(npc => npc.TemplateId == 2).GameId, 16260);
        var finished = await client.ReadThroughAsync(GameOpcode.S_QUEST_INFO);
        Assert.Contains(finished, p => OpcodeOf(p) == GameOpcode.S_CLEAR_QUEST_INFO);
        Assert.Equal([3], GetTargets(finished));
        Assert.True(host.Quests.Get(character, 9105)?.ReadyToTurnIn);
        Assert.Equal(0, host.Quests.Get(other, 9105)?.Progress);
        await client.SendAsync(new CCompleteQuestPacket { QuestId = 9105 }.Encode());
        await client.ReadThroughAsync(GameOpcode.S_CLEAR_QUEST_INFO);
        Assert.DoesNotContain(GameOpcode.S_QUEST_INFO, await client.BarrierAsync());
        Assert.True(host.Quests.Get(character, 9105)?.Completed);

        static int[] GetTargets(IReadOnlyList<byte[]> packets) =>
            SQuestInfoPacket.Decode(packets.Last(p => OpcodeOf(p) == GameOpcode.S_QUEST_INFO))
                .Quests.Single(q => q.Id == 9105).Dialogs.Select(marker => marker.TemplateId).ToArray();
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
        var villager = entry.Where(p => OpcodeOf(p) == GameOpcode.S_SPAWN_NPC).Select(p => SSpawnNpcPacket.Decode(p))
            .Single(p => p.TemplateId == 21);
        Assert.True(villager.Villager);
        Assert.False(villager.Aggressive);
        await client.CastAtAsync(villager.GameId, 16260);
        Assert.DoesNotContain(await client.ReadThroughAsync(GameOpcode.S_ACTION_END),
            p => OpcodeOf(p) == GameOpcode.S_EACH_SKILL_RESULT);
        await client.CastAtAsync(critter.GameId, 16260);
        var damage = SEachSkillResultPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_EACH_SKILL_RESULT))[^1]);
        Assert.Equal(critter.GameId, damage.Target);
        Assert.Equal(critter.GameId, SDespawnNpcPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_DESPAWN_NPC))[^1]).GameId);
        Assert.DoesNotContain(GameOpcode.S_SPAWN_DROPITEM, await client.BarrierAsync());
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

    [Fact]
    public async Task TargetInfoAndHitSendShowHpAndDirectAttribution()
    {
        await using var host = new LoopbackGame(withMonster: true);
        int character = host.CreateCharacter("HpBarTester");
        var client = await host.ConnectAsync();
        var entry = await client.EnterWorldAsync(character);
        var monster = entry.Where(p => OpcodeOf(p) == GameOpcode.S_SPAWN_NPC)
            .Select(p => SSpawnNpcPacket.Decode(p)).First(n => !n.Villager);

        await client.SendAsync(new CSetTargetInfoPacket { Target = monster.GameId }.Encode());
        var showHp = SShowHpPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_SHOW_HP))[^1]);
        Assert.Equal(monster.GameId, showHp.GameId);
        Assert.Equal(monster.MaxHp, showHp.CurHp);
        Assert.Equal(monster.MaxHp, showHp.MaxHp);
        Assert.True(showHp.Enemy);

        await client.CastAtAsync(monster.GameId, 16260);
        var hitPackets = await client.ReadThroughAsync(GameOpcode.S_CREATURE_CHANGE_HP);
        var skillResult = SEachSkillResultPacket.Decode(hitPackets.First(p => OpcodeOf(p) == GameOpcode.S_EACH_SKILL_RESULT));
        Assert.Equal(0UL, skillResult.Owner);
        Assert.Equal(monster.GameId, skillResult.Target);
        var hpChange = SCreatureChangeHpPacket.Decode(hitPackets.Last(p => OpcodeOf(p) == GameOpcode.S_CREATURE_CHANGE_HP));
        Assert.Equal(0u, hpChange.AbnormalityId);
        Assert.Contains(hitPackets, p => OpcodeOf(p) == GameOpcode.S_SHOW_HP
            && SShowHpPacket.Decode(p).CurHp == hpChange.CurHp);
    }
}
