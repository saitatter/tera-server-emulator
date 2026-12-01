// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Database;
using Tera.Protocol.Generated;

namespace Tera.Protocol.Tests;

public sealed partial class WorldSessionTests
{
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
        var crestInfo = SCrestInfoPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_CREST_INFO))[^1]);
        Assert.Equal([22001, 22002], crestInfo.Crests.Select(c => c.Id).ToArray());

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
        var entryCrests = SCrestInfoPacket.Decode(entry.Last(p => OpcodeOf(p) == GameOpcode.S_CREST_INFO));
        Assert.Equal([22001, 22002], entryCrests.Crests.Select(c => c.Id).ToArray());

        // Disapply all clears crests
        await reconnected.SendAsync(new CCrestDisapplyAllPacket().Encode());
        var cleared = SCrestInfoPacket.Decode((await reconnected.ReadThroughAsync(GameOpcode.S_CREST_INFO))[^1]);
        Assert.Empty(cleared.Crests);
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
        var blockList = SUserBlockListPacket.Decode((await beta.ReadThroughAsync(GameOpcode.S_USER_BLOCK_LIST))[^1]);
        var blockedEntry = Assert.Single(blockList.BlockList);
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
        var unblocked = SUserBlockListPacket.Decode((await beta.ReadThroughAsync(GameOpcode.S_USER_BLOCK_LIST))[^1]);
        Assert.Empty(unblocked.BlockList);

        // Alpha sends party invite, then cancels it via C_CANCEL_CONTRACT
        await SendPartyInviteAsync(alpha, "Beta");
        var inviteReq = SRequestContractPacket.Decode((await alpha.ReadThroughAsync(GameOpcode.S_REQUEST_CONTRACT))[^1]);
        Assert.Equal(4, inviteReq.Type);
        await beta.ReadThroughAsync(GameOpcode.S_REQUEST_CONTRACT);

        await alpha.SendAsync(new CCancelContractPacket { Type = 4, Id = inviteReq.Id }.Encode());
        Assert.Equal(inviteReq.Id, SCancelContractPacket.Decode((await alpha.ReadThroughAsync(GameOpcode.S_CANCEL_CONTRACT))[^1]).Id);
        Assert.Equal(inviteReq.Id, SCancelContractPacket.Decode((await beta.ReadThroughAsync(GameOpcode.S_CANCEL_CONTRACT))[^1]).Id);

        // Alpha re-invites Beta, Beta accepts via C_REPLY_THROUGH_ARBITER_CONTRACT (native GF 115.02 flow)
        await SendPartyInviteAsync(alpha, "Beta");
        var arbiterReq = SBeginThroughArbiterContractPacket.Decode((await beta.ReadThroughAsync(GameOpcode.S_BEGIN_THROUGH_ARBITER_CONTRACT))[^1]);
        await alpha.ReadThroughAsync(GameOpcode.S_REQUEST_CONTRACT);

        await beta.SendAsync(GameOpcode.C_REPLY_THROUGH_ARBITER_CONTRACT, writer =>
        {
            int offRecipient = writer.ReserveOffset();
            writer.WriteUInt32(4u); // PartyInviteType
            writer.WriteUInt64(arbiterReq.Id);
            writer.WriteUInt32(1u); // accept = 1
            writer.PatchOffsetHere(offRecipient);
            writer.WriteUtf16String("Alpha");
        });
        var partyListAlpha = SPartyMemberListPacket.Decode((await alpha.ReadThroughAsync(GameOpcode.S_PARTY_MEMBER_LIST))[^1]);
        Assert.Equal((uint)alphaId, partyListAlpha.LeaderPlayerId);
        Assert.Equal(2, partyListAlpha.Members.Count);
        await beta.ReadThroughAsync(GameOpcode.S_PARTY_MEMBER_LIST);

        // Alpha transfers party leadership to Beta via C_CHANGE_PARTY_MANAGER
        await alpha.SendAsync(new CChangePartyManagerPacket { ServerId = 1, PlayerId = (uint)betaId }.Encode());
        var transferredAlpha = SPartyMemberListPacket.Decode((await alpha.ReadThroughAsync(GameOpcode.S_PARTY_MEMBER_LIST))[^1]);
        var transferredBeta = SPartyMemberListPacket.Decode((await beta.ReadThroughAsync(GameOpcode.S_PARTY_MEMBER_LIST))[^1]);
        Assert.Equal((uint)betaId, transferredAlpha.LeaderPlayerId);
        Assert.Equal((uint)betaId, transferredBeta.LeaderPlayerId);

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

    [Fact]
    public async Task EventDrivenQuestChain_AutoChainsAdvancesEventStepsAndSpawnsDynamicTargets()
    {
        await using var host = new LoopbackGame(withMonster: true, withEventChain: true);
        int charId = host.CreateCharacter("EventRunner");
        Assert.True(host.Quests.Accept(charId, 9200, step: 1, targetCount: 1));

        var client = await host.ConnectAsync();
        var entryPackets = await client.EnterWorldAsync(charId);

        // Locate Test guide (9000:3) and ensure dynamic mob (9000:99) is NOT spawned yet.
        var initialSpawns = entryPackets
            .Where(p => OpcodeOf(p) == GameOpcode.S_SPAWN_NPC)
            .Select(p => SSpawnNpcPacket.Decode(p))
            .ToArray();
        var guide = Assert.Single(initialSpawns, s => s.HuntingZoneId == 9000 && s.TemplateId == 3u);
        Assert.DoesNotContain(initialSpawns, s => s.HuntingZoneId == 9000 && s.TemplateId == 99u);

        // Talk to guide -> credits VisitNpc on 9200 -> 9200 ready to turn in.
        await client.SendAsync(new CNpcContactPacket { GameId = guide.GameId }.Encode());
        await client.ReadThroughAsync(GameOpcode.S_DIALOG);

        // Turn in 9200 (choice index 1) -> auto-chains 9201, skips event step 1 -> step 2, dynamically spawns 9000:99!
        await client.SendAsync(new CDialogPacket { Id = 1, Index = 1 }.Encode());
        var chainPackets = await client.ReadThroughAsync(GameOpcode.S_DIALOG_CLOSE);

        var q9200 = host.Quests.Get(charId, 9200);
        Assert.NotNull(q9200);
        Assert.True(q9200.Completed);

        var q9201 = host.Quests.Get(charId, 9201);
        Assert.NotNull(q9201);
        Assert.False(q9201.Completed);
        Assert.Equal(2, q9201.Step); // Step 1 (Unsupported event) was skipped automatically!

        var dynamicSpawn = chainPackets
            .Where(p => OpcodeOf(p) == GameOpcode.S_SPAWN_NPC)
            .Select(p => SSpawnNpcPacket.Decode(p))
            .FirstOrDefault(s => s.HuntingZoneId == 9000 && s.TemplateId == 99u);
        Assert.NotNull(dynamicSpawn);
    }
}
