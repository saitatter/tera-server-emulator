// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol.Generated;
using Tera.Server;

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
        Assert.NotEqual(0UL, partyListAlpha.PartyId);
        var partyListBeta = SPartyMemberListPacket.Decode((await beta.ReadThroughAsync(GameOpcode.S_PARTY_MEMBER_LIST))[^1]);
        Assert.Equal(partyListAlpha.PartyId, partyListBeta.PartyId);
        var partyPresence = SPartyInfoPacket.Decode((await beta.ReadThroughAsync(GameOpcode.S_PARTY_INFO))[^1]);
        Assert.Equal(partyListBeta.PartyId, partyPresence.PartyId);

        // Alpha transfers party leadership to Beta via C_CHANGE_PARTY_MANAGER
        await alpha.SendAsync(new CChangePartyManagerPacket { ServerId = 1, PlayerId = (uint)betaId }.Encode());
        var transferredAlpha = SPartyMemberListPacket.Decode((await alpha.ReadThroughAsync(GameOpcode.S_PARTY_MEMBER_LIST))[^1]);
        var transferredBeta = SPartyMemberListPacket.Decode((await beta.ReadThroughAsync(GameOpcode.S_PARTY_MEMBER_LIST))[^1]);
        Assert.Equal((uint)betaId, transferredAlpha.LeaderPlayerId);
        Assert.Equal((uint)betaId, transferredBeta.LeaderPlayerId);
        Assert.Equal(partyListAlpha.PartyId, transferredAlpha.PartyId);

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
    public async Task EventDrivenQuestChain_WaitsForMovieAndPersistsTravelBeforeSpawningTargets()
    {
        await using var host = new LoopbackGame(withMonster: true, withEventChain: true);
        int charId = host.CreateCharacter("EventRunner");
        int observerId = host.CreateCharacter("Observer");
        Assert.True(host.Quests.Accept(charId, 9200, step: 1, targetCount: 1));

        var observer = await host.ConnectAsync();
        var observerEntry = await observer.EnterWorldAsync(observerId);
        var client = await host.ConnectAsync();
        var entryPackets = await client.EnterWorldAsync(charId);
        Assert.DoesNotContain(entryPackets, p => OpcodeOf(p) == GameOpcode.S_SPAWN_USER);
        Assert.DoesNotContain(await observer.BarrierAsync(), opcode => opcode == GameOpcode.S_SPAWN_USER);

        // Locate Test guide (9000:3) and ensure dynamic mob (9000:99) is NOT spawned yet.
        var initialSpawns = entryPackets
            .Where(p => OpcodeOf(p) == GameOpcode.S_SPAWN_NPC)
            .Select(p => SSpawnNpcPacket.Decode(p))
            .ToArray();
        var guide = Assert.Single(initialSpawns, s => s.HuntingZoneId == 9000 && s.TemplateId == 3u);
        Assert.DoesNotContain(observerEntry.Where(p => OpcodeOf(p) == GameOpcode.S_SPAWN_NPC),
            p => SSpawnNpcPacket.Decode(p).GameId == guide.GameId);
        Assert.DoesNotContain(initialSpawns, s => s.HuntingZoneId == 9000 && s.TemplateId == 99u);

        // Talk to guide -> credits VisitNpc on 9200 -> 9200 ready to turn in.
        await client.SendAsync(new CNpcContactPacket { GameId = guide.GameId }.Encode());
        await client.ReadThroughAsync(GameOpcode.S_DIALOG);

        // Turning in the first quest starts the movie for the follow-up.
        await client.SendAsync(new CDialogPacket { Id = 1, Index = 1 }.Encode());
        var chainPackets = await client.ReadThroughAsync(GameOpcode.S_DIALOG_CLOSE);

        var q9200 = host.Quests.Get(charId, 9200);
        Assert.NotNull(q9200);
        Assert.True(q9200.Completed);
        Assert.Equal(31, host.Characters.GetById(charId)?.Exp);
        Assert.Equal(2u, Assert.Single(host.Inventory.GetByCharacter(charId), i => i.ItemId == 130001).Amount);
        Assert.DoesNotContain(host.Inventory.GetByCharacter(charId), i => i.ItemId == 130002);

        var q9201 = host.Quests.Get(charId, 9201);
        Assert.NotNull(q9201);
        Assert.False(q9201.Completed);
        Assert.Equal(1, q9201.Step);
        Assert.Contains(chainPackets, p => OpcodeOf(p) == GameOpcode.S_PLAY_MOVIE && SPlayMoviePacket.Decode(p).Movie == 80001);
        await client.SendAsync(new CEndMoviePacket { Movie = 80002 }.Encode());
        await client.SendAsync(GameOpcode.C_REQUEST_GAMESTAT_PING);
        await client.ReadThroughAsync(GameOpcode.S_RESPONSE_GAMESTAT_PONG);
        Assert.Equal(1, host.Quests.Get(charId, 9201)?.Step);

        await client.SendAsync(new CEndMoviePacket { Movie = 80001 }.Encode());
        await client.ReadThroughAsync(GameOpcode.S_LOAD_TOPO);
        Assert.Equal(3, host.Quests.Get(charId, 9201)?.Step);
        Assert.Equal(16400f, host.Characters.GetById(charId)?.X);

        await client.FinishLoadingAsync();
        var boss = SSpawnNpcPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_SPAWN_NPC))[^1]);
        var add = SSpawnNpcPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_SPAWN_NPC))[^1]);
        Assert.Equal(99u, boss.TemplateId);
        Assert.Equal(99u, add.TemplateId);
        Assert.DoesNotContain(await observer.BarrierAsync(), opcode => opcode == GameOpcode.S_SPAWN_NPC);

        await client.CastAtAsync(boss.GameId, 16400f);
        var phaseEnd = await client.ReadThroughAsync(GameOpcode.S_QUEST_INFO);
        var after = await client.ReadThroughAsync(GameOpcode.S_DESPAWN_NPC);
        Assert.Contains(phaseEnd, p => OpcodeOf(p) == GameOpcode.S_BOSS_GAGE_INFO);
        Assert.Equal(add.GameId, SDespawnNpcPacket.Decode(after[^1]).GameId);
        Assert.Equal(4, host.Quests.Get(charId, 9201)?.Step);
        Assert.DoesNotContain(await observer.BarrierAsync(), opcode => opcode == GameOpcode.S_DESPAWN_NPC);
    }

    [Fact]
    public async Task QuestLogin_ResumesPendingTravelAndChecksTerritoryStart()
    {
        await using var host = new LoopbackGame(withMonster: true, withEventChain: true);
        int character = host.CreateCharacter("TravelResume");
        Assert.True(host.Quests.Accept(character, 9200, 1, 1));
        Assert.NotNull(host.Quests.AdvanceStep(character, 9200, 1, 0, 0));
        Assert.True(host.Quests.Complete(character, 9200));
        Assert.True(host.Quests.Accept(character, 9201, 2, 0));
        var client = await host.ConnectAsync();
        await client.LoginAsync();
        await client.SelectAsync(character);
        await client.ReadThroughAsync(GameOpcode.S_LOAD_TOPO);
        await client.SendAsync(GameOpcode.C_LOAD_TOPO_FIN);
        await client.ReadThroughAsync(GameOpcode.S_LOAD_TOPO);
        Assert.Equal(16400f, host.Characters.GetById(character)?.X);
        Assert.Equal(3, host.Quests.Get(character, 9201)?.Step);
        await client.FinishLoadingAsync();
        Assert.Null(host.Quests.Get(character, 9202));
        await client.SendLocationAsync(16700, z: -4500);
        await client.BarrierAsync();
        Assert.Null(host.Quests.Get(character, 9202));
        await client.SendLocationAsync(16700);
        await client.BarrierAsync();
        Assert.Equal(1, host.Quests.Get(character, 9202)?.Step);
    }

    [Fact]
    public async Task EquippedGearAppearsInPeerSpawnAndExternalChange()
    {
        await using var host = new LoopbackGame();
        int actorId = host.CreateCharacter("GearActor");
        int viewerId = host.CreateCharacter("GearViewer");
        long weaponDbId = host.Inventory.AddItem(actorId, 59053u, 1);

        var actor = await host.ConnectAsync();
        await actor.EnterWorldAsync(actorId);
        var viewer = await host.ConnectAsync();
        await viewer.EnterWorldAsync(viewerId);

        await actor.SendAsync(new CUseItemPacket { ItemId = 59053u, DbId = (ulong)weaponDbId }.Encode());
        var actorExt = SUserExternalChangePacket.Decode((await actor.ReadThroughAsync(GameOpcode.S_USER_EXTERNAL_CHANGE))[^1]);
        var viewerExt = SUserExternalChangePacket.Decode((await viewer.ReadThroughAsync(GameOpcode.S_USER_EXTERNAL_CHANGE))[^1]);
        Assert.Equal(59053u, actorExt.Weapon);
        Assert.Equal(59053u, viewerExt.Weapon);

        // A third client entering after equip should receive the weapon in S_SPAWN_USER.
        int lateId = host.CreateCharacter("LateViewer");
        var late = await host.ConnectAsync();
        var lateEntry = await late.EnterWorldAsync(lateId);
        var actorSpawn = lateEntry.Where(p => OpcodeOf(p) == GameOpcode.S_SPAWN_USER)
            .Select(p => SSpawnUserPacket.Decode(p)).Single(u => u.Name == "GearActor");
        Assert.Equal(59053u, actorSpawn.Weapon);

        // Auto-slot unequip (uint.MaxValue) clears the weapon and broadcasts S_USER_EXTERNAL_CHANGE.
        await actor.SendAsync(new CUnequipItemPacket { ProfileSlot = 1, InvenSlot = uint.MaxValue, ItemId = 59053u }.Encode());
        var cleared = SUserExternalChangePacket.Decode((await viewer.ReadThroughAsync(GameOpcode.S_USER_EXTERNAL_CHANGE))[^1]);
        Assert.Equal(0u, cleared.Weapon);
    }

    [Fact]
    public async Task ChatChannelsPartyVitalsAndVisitedSectionsWorkEndToEnd()
    {
        await using var host = new LoopbackGame();
        int aliceId = host.CreateCharacter("Alice");
        int bobId = host.CreateCharacter("Bob");
        host.Characters.UpdateProgression(aliceId, 1, 0, 2000, 1000, 100000);
        long potionDb = host.Inventory.AddItem(aliceId, 6550u, 1);
        var alice = await host.ConnectAsync();
        await alice.EnterWorldAsync(aliceId);
        var bob = await host.ConnectAsync();
        await bob.EnterWorldAsync(bobId);

        // Visited sections: first visit = true, second visit = false, persisted across re-entry.
        await alice.SendAsync(new CVisitNewSectionPacket { MapId = 1, GuardId = 2, SectionId = 99 }.Encode());
        var firstVisit = SVisitNewSectionPacket.Decode((await alice.ReadThroughAsync(GameOpcode.S_VISIT_NEW_SECTION))[^1]);
        Assert.True(firstVisit.IsFirstVisit);
        await alice.SendAsync(new CVisitNewSectionPacket { MapId = 1, GuardId = 2, SectionId = 99 }.Encode());
        var secondVisit = SVisitNewSectionPacket.Decode((await alice.ReadThroughAsync(GameOpcode.S_VISIT_NEW_SECTION))[^1]);
        Assert.False(secondVisit.IsFirstVisit);

        // Party chat & vitals sync.
        await alice.SendAsync(GameOpcode.C_CHAT, w =>
        {
            int off = w.ReserveOffset();
            w.WriteUInt32(0);
            w.PatchOffsetHere(off);
            w.WriteUtf16String("!party Bob");
        });
        await alice.ReadThroughAsync(GameOpcode.S_PARTY_MEMBER_LIST);
        await bob.ReadThroughAsync(GameOpcode.S_PARTY_MEMBER_LIST);

        await alice.SendAsync(GameOpcode.C_CHAT, w =>
        {
            int off = w.ReserveOffset();
            w.WriteUInt32(1); // Party channel
            w.PatchOffsetHere(off);
            w.WriteUtf16String("<FONT>party hello</FONT>");
        });
        var partyMsg = await bob.ReadThroughAsync(GameOpcode.S_CHAT);
        Assert.Contains(partyMsg, p => OpcodeOf(p) == GameOpcode.S_CHAT);

        // Potion use triggers S_PARTY_MEMBER_CHANGE_HP to party member.
        await alice.SendAsync(new CUseItemPacket { ItemId = 6550u, DbId = (ulong)potionDb, Amount = 1 }.Encode());
        var hpUpdate = SPartyMemberChangeHpPacket.Decode((await bob.ReadThroughAsync(GameOpcode.S_PARTY_MEMBER_CHANGE_HP))[^1]);
        Assert.Equal((uint)aliceId, hpUpdate.PlayerId);
        Assert.True(hpUpdate.CurrentHp > 2000);
    }

    [Fact]
    public async Task AbnormalitiesRefreshOnReapplyAndExpireOnSimulationTick()
    {
        await using var host = new LoopbackGame();
        int charId = host.CreateCharacter("BuffTester");
        var client = await host.ConnectAsync();
        await client.EnterWorldAsync(charId);

        await client.SendAsync(GameOpcode.C_CHAT, w =>
        {
            int off = w.ReserveOffset();
            w.WriteUInt32(0);
            w.PatchOffsetHere(off);
            w.WriteUtf16String("!buff 4000 1");
        });
        var begin = SAbnormalityBeginPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_ABNORMALITY_BEGIN))[^1]);
        Assert.Equal(4000u, begin.Id);

        await client.SendAsync(GameOpcode.C_CHAT, w =>
        {
            int off = w.ReserveOffset();
            w.WriteUInt32(0);
            w.PatchOffsetHere(off);
            w.WriteUtf16String("!buff 4000 1");
        });
        var refresh = SAbnormalityRefreshPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_ABNORMALITY_REFRESH))[^1]);
        Assert.Equal(4000u, refresh.Id);

        int viewerId = host.CreateCharacter("BuffViewer");
        var viewer = await host.ConnectAsync();
        var viewerEntry = await viewer.EnterWorldAsync(viewerId);
        Assert.Contains(viewerEntry, p => OpcodeOf(p) == GameOpcode.S_ABNORMALITY_BEGIN
            && SAbnormalityBeginPacket.Decode(p).Id == 4000u);

        var end = SAbnormalityEndPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_ABNORMALITY_END))[^1]);
        Assert.Equal(4000u, end.Id);
    }

    [Fact]
    public async Task NativeMerchantContractBuySellAndCommit()
    {
        var rules = new GameplayRules
        {
            Vendors =
            [
                new VendorRule(new QuestNpc(9000, 3),
                [
                    new VendorOffer(6550u, BuyPrice: 250, SellPrice: 100)
                ])
            ]
        };
        await using var host = new LoopbackGame(withMonster: true, gameplay: rules);
        int charId = host.CreateCharacter("Shopper");
        var client = await host.ConnectAsync();
        await client.EnterWorldAsync(charId);
        ulong gameId = 0x00008000_00000000UL | (uint)charId;

        await client.SendAsync(new CRequestContractPacket { Type = 9 }.Encode());
        var contract = SRequestContractPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_REQUEST_CONTRACT))[^1]);
        Assert.Equal(9, contract.Type);
        await client.ReadThroughAsync(GameOpcode.S_STORE_BASKET);

        await client.SendAsync(new CStoreBuyAddBasketPacket { GameId = gameId, ContractId = contract.Id, ItemId = 6550u, Amount = 2 }.Encode());
        var buyBasket = SStoreBasketPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_STORE_BASKET))[^1]);
        Assert.Equal(500L, buyBasket.Cost);
        Assert.Single(buyBasket.BuyItems);

        long moneyBefore = host.Characters.GetById(charId)!.Money;
        await client.SendAsync(new CStoreCommitPacket { GameId = gameId, ContractId = contract.Id }.Encode());
        var afterBuy = SStoreBasketPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_STORE_BASKET))[^1]);
        Assert.Empty(afterBuy.BuyItems);
        Assert.Equal(moneyBefore - 500L, host.Characters.GetById(charId)!.Money);

        var boughtItem = host.Inventory.GetByCharacter(charId, SqliteInventoryStore.ContainerInventory)
            .First(i => i.ItemId == 6550u);
        await client.SendAsync(new CStoreSellAddBasketPacket
        {
            GameId = gameId,
            ContractId = contract.Id,
            ItemId = 6550u,
            Amount = 1,
            Pocket = 0,
            Slot = boughtItem.Slot
        }.Encode());
        var sellBasket = SStoreBasketPacket.Decode((await client.ReadThroughAsync(GameOpcode.S_STORE_BASKET))[^1]);
        Assert.Equal(100L, sellBasket.Profit);

        await client.SendAsync(new CStoreCommitPacket { GameId = gameId, ContractId = contract.Id }.Encode());
        await client.ReadThroughAsync(GameOpcode.S_STORE_BASKET);
        Assert.Equal(moneyBefore - 400L, host.Characters.GetById(charId)!.Money);
    }
}
