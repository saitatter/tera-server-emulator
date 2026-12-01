// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Tera.DataCenter;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed partial class QuestHandlers
{
    private sealed record DialogChoice(int QuestId, bool IsTurnIn, VillagerServiceKind Service = VillagerServiceKind.None);
    private sealed record NpcDialog(ulong NpcId, List<DialogChoice> Choices);

    private readonly ConcurrentDictionary<long, NpcDialog> _activeDialogs = new();

    internal void ClearDialog(ClientSession session)
    {
        _activeDialogs.TryRemove(session.SessionId, out _);
        _pendingQuestShares.TryRemove(session.SessionId, out _);
    }

    [PacketHandler(GameOpcode.C_NPC_CONTACT)]
    public async Task OnNpcContact(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        var req = CNpcContactPacket.Decode(packet);
        ClearDialog(session);
        if (_worldHandlers.GetInteractableNpc(session, req.GameId) is not { } instance)
        {
            Console.WriteLine($"[Session {session.SessionId}] NPC contact unavailable for gameId=0x{req.GameId:X}");
            return;
        }

        var npc = instance.Template;
        var contact = new QuestNpc(npc.HuntingZoneId, npc.TemplateId);
        var visualWork = _visibleWorkObjects.GetValueOrDefault(session.SessionId)?
            .Where(work => work.Template.VisualNpc == contact && CanUseWorkObject(session, work))
            .MinBy(work => instance.DistanceSqTo(work.Position.X, work.Position.Y, work.Position.Z));
        if (visualWork is not null)
        {
            await PrepareWorkObjectAsync(session, visualWork, ct);
            return;
        }

        int charId = session.ActiveCharacter.Id;
        var activeQuests = _quests.GetByCharacter(charId);
        var activeTasks = activeQuests
            .Select(state => (Template: _catalog.FindQuest(state.QuestId), State: state))
            .Select(entry => (entry.Template, Task: entry.State.Step == 0 ? entry.Template?.FinalTask : entry.Template?.FindTask(entry.State.Step)))
            .ToArray();

        var story = activeTasks.FirstOrDefault(entry => entry.Task is { DialogTextId: > 0 }
            && entry.Task.Objectives.Any(goal => goal.Targets.Contains(contact)));

        if (activeQuests.Count > 0)
        {
            bool changed = false;
            if (activeTasks.Any(e => e.Task?.Kind == QuestTaskKind.VisitNpc))
                changed |= await CreditNpcObjectivesAsync(session, instance, QuestTaskKind.VisitNpc, ct);
            if (changed || activeTasks.Any(e => e.Task?.Kind == QuestTaskKind.DeliverWorkSample))
                changed |= await CreditNpcObjectivesAsync(session, instance, QuestTaskKind.DeliverWorkSample, ct);
            if (changed || activeTasks.Any(e => e.Task?.Kind == QuestTaskKind.DeliverItem))
                await CreditNpcObjectivesAsync(session, instance, QuestTaskKind.DeliverItem, ct);
        }

        var npcQuests = _catalog.GetQuestsForNpc(npc.HuntingZoneId, npc.TemplateId);
        var existingById = _quests.GetByCharacter(charId, includeCompleted: true)
            .ToDictionary(q => q.QuestId);

        Console.WriteLine($"[Session {session.SessionId}] Contacted NPC '{npc.Name}' (hz={npc.HuntingZoneId}, tid={npc.TemplateId}, quests={npcQuests.Count})");

        var buttons = new List<DialogButtonEntry>();
        var choices = new List<DialogChoice>();

        foreach (var quest in existingById.Values.Where(q => q.ReadyToTurnIn))
        {
            if (_catalog.FindQuest(quest.QuestId)?.TurnInNpc == contact && choices.Count < 5)
                AddChoice(quest.QuestId, turnIn: true);
        }

        foreach (int questId in npcQuests)
        {
            if (choices.Count == 5)
                break;
            if (CanOffer(questId, existingById))
                AddChoice(questId, turnIn: false);
        }

        if (_catalog.FindVillagerService(contact) is { } svc)
        {
            if (svc.Services.HasFlag(VillagerServiceKind.Merchant) && choices.Count < 5)
                AddServiceChoice(VillagerServiceKind.Merchant, "Open Shop");
            if (svc.Services.HasFlag(VillagerServiceKind.Banker) && choices.Count < 5)
                AddServiceChoice(VillagerServiceKind.Banker, "Open Bank");
            if (svc.Services.HasFlag(VillagerServiceKind.SkillTrainer) && choices.Count < 5)
                AddServiceChoice(VillagerServiceKind.SkillTrainer, "Tactics & Skills");
        }

        void AddServiceChoice(VillagerServiceKind service, string label)
        {
            choices.Add(new DialogChoice(0, false, service));
            buttons.Add(new DialogButtonEntry
            {
                Id = (uint)choices.Count,
                Index = (uint)choices.Count,
                Type = 1,
                Text = label
            });
        }

        void AddChoice(int questId, bool turnIn)
        {
            string title = _catalog.FindQuest(questId)?.Title ?? $"Quest {questId}";
            // The client treats '#' as the start of a keyboard shortcut suffix.
            title = title.Replace('#', ' ').Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
            choices.Add(new DialogChoice(questId, turnIn));
            buttons.Add(new DialogButtonEntry
            {
                Id = (uint)choices.Count,
                Index = (uint)choices.Count,
                Type = 2,
                Text = $"{(turnIn ? "Complete" : "Accept")} {title}"
            });
        }

        uint type = 0;
        uint key1 = (uint)contact.TemplateId;
        uint key2 = (uint)contact.HuntingZoneId;
        uint taskId = 0;
        uint textId = (uint)_catalog.FindVillagerDialogue(contact);
        if (story is ({ } storyQuest, { } task))
        {
            type = 3;
            key1 = (uint)storyQuest.QuestId;
            key2 = 0;
            taskId = (uint)task.Id;
            textId = (uint)task.DialogTextId;
        }
        else if (choices.FirstOrDefault() is { IsTurnIn: false } offer
            && _catalog.FindQuest(offer.QuestId) is { OfferTextId: > 0 } offered)
        {
            type = 2;
            key1 = (uint)offered.QuestId;
            key2 = 0;
            textId = (uint)offered.OfferTextId;
        }

        string closeLabel = type == 3 && choices.Count == 0 ? "Continue" : "Goodbye";
        buttons.Add(new DialogButtonEntry { Id = (uint)choices.Count + 1, Index = (uint)choices.Count + 1, Type = 1, Text = closeLabel });
        _activeDialogs[session.SessionId] = new NpcDialog(req.GameId, choices);
        var rewards = new List<DialogRewardEntry>();
        var rewardChoice = choices.FirstOrDefault(c => c.IsTurnIn) ?? (type == 2 ? choices.FirstOrDefault() : null);
        if (rewardChoice is not null && _catalog.FindQuest(rewardChoice.QuestId) is { } rewardQuest)
        {
            var reward = GetFinalReward(session, rewardQuest);
            rewards.Add(new DialogRewardEntry
            {
                Mode = 0,
                Type = 0,
                Exp = (ulong)reward.Exp,
                Money = (ulong)reward.Money,
                Items = reward.ItemsForClass(session.ActiveCharacter!.Class)
                    .Select(item => new DialogRewardItem { Id = item.ItemId, Amount = item.Amount }).ToList()
            });
        }

        await session.SendPacketAsync(new SDialogPacket
        {
            Buttons = buttons,
            QuestRewards = rewards,
            GameId = req.GameId,
            Id = 1,
            Type = type,
            Key1 = key1,
            Key2 = key2,
            QuestTaskId = taskId,
            TextId = textId
        }.Encode(), ct);
    }

    [PacketHandler(GameOpcode.C_DIALOG)]
    public async Task OnDialogSelect(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        if (!_activeDialogs.TryGetValue(session.SessionId, out var dialog)
            || _worldHandlers.GetInteractableNpc(session, dialog.NpcId) is null)
            return;

        if (packet.Length != 28)
            return;

        var req = CDialogPacket.Decode(packet);
        Console.WriteLine($"[Session {session.SessionId}] Dialog choice id={req.Id}, index={req.Index}.");

        if (req.Id != 1 || req.Index == 0 || req.Index > dialog.Choices.Count + 1)
            return;

        ClearDialog(session);
        if (req.Index <= dialog.Choices.Count)
        {
            var choice = dialog.Choices[(int)req.Index - 1];
            int charId = session.ActiveCharacter.Id;

            if (choice.Service == VillagerServiceKind.Merchant)
            {
                await _inventoryHandlers.OpenMerchantContractAsync(session, ct);
            }
            else if (choice.Service == VillagerServiceKind.Banker)
            {
                await _inventoryHandlers.OpenWarehouseContractAsync(session, ct);
            }
            else if (choice.Service == VillagerServiceKind.SkillTrainer)
            {
                await _worldHandlers.SendSkillListAsync(session, ct);
            }
            else if (choice.IsTurnIn)
            {
                await CompleteQuestAndRewardAsync(session, choice.QuestId, ct);
            }
            else if (CanOffer(choice.QuestId, _quests.GetByCharacter(charId, includeCompleted: true).ToDictionary(q => q.QuestId))
                && _catalog.FindQuest(choice.QuestId)?.Tasks.FirstOrDefault() is { } first
                && _quests.Accept(charId, choice.QuestId, first.Id, first.TargetCount))
            {
                var (eventChanged, teleported) = await AdvanceEventTasksAsync(session, ct);
                if (teleported)
                {
                    await session.SendPacketAsync(new SDialogClosePacket { Target = session.GameId, Type = 0 }.Encode(), ct);
                    return;
                }

                if (eventChanged)
                {
                    await SendActiveQuestsAsync(session, ct);
                }
                else if (_quests.Get(charId, choice.QuestId) is { } rec)
                {
                    await SendQuestInfoAsync(session, [rec], ct);
                    await SyncQuestTargetsAsync(session, _quests.GetByCharacter(charId), ct);
                }
            }
        }

        await session.SendPacketAsync(new SDialogClosePacket { Target = session.GameId, Type = 0 }.Encode(), ct);
    }

    [PacketHandler(GameOpcode.C_DIALOG_EVENT)]
    public Task OnDialogEvent(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var request = CDialogEventPacket.Decode(packet);
        Console.WriteLine($"[Session {session.SessionId}] Dialog event ({request.Page}, {request.DialogId}, {request.Unk}).");
        return Task.CompletedTask;
    }
}
