// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Protocol.Packets;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed partial class QuestHandlers
{
    private sealed record DialogChoice(int QuestId, bool IsTurnIn);
    private sealed record NpcDialog(ulong NpcId, List<DialogChoice> Choices);

    private readonly WorldHandlers _worldHandlers;
    private readonly WorldManager _world;
    private readonly GameDataCatalog _catalog;
    private readonly IQuestStore _quests;
    private readonly InventoryHandlers _inventoryHandlers;
    private readonly ClientServiceHandlers _services;
    private readonly ConcurrentDictionary<long, NpcDialog> _activeDialogs = new();
    private readonly ConcurrentDictionary<long, QuestArea[]> _activeQuestAreas = new();

    internal void ClearDialog(ClientSession session) => _activeDialogs.TryRemove(session.SessionId, out _);

    internal QuestHandlers(
        WorldHandlers worldHandlers,
        WorldManager world,
        GameDataCatalog catalog,
        IQuestStore quests,
        InventoryHandlers inventoryHandlers,
        ClientServiceHandlers services)
    {
        _worldHandlers = worldHandlers;
        _world = world;
        _catalog = catalog;
        _quests = quests;
        _inventoryHandlers = inventoryHandlers;
        _services = services;
    }

    public async Task SendWorldQuestsAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        int charId = session.ActiveCharacter.Id;
        // Auto-start Stepstone Isle opening storyline quest (#59901) & intro cinematic (3001 = A_Island_SC01)
        // for a fresh character entering Tangle Point (zone 5)
        var allQuests = _quests.GetByCharacter(charId, includeCompleted: true);
        if (allQuests.Count == 0 && session.CurrentZoneId == 5
            && _catalog.FindQuest(59901)?.Tasks.FirstOrDefault() is { Kind: QuestTaskKind.VisitNpc } firstTask
            && _quests.Accept(charId, 59901, firstTask.Id, firstTask.TargetCount))
        {
            await session.SendPacketAsync(new SPlayMoviePacket { Movie = 3001 }.Encode(), ct);
            Console.WriteLine($"[Session {session.SessionId}] Started Stepstone Isle intro cinematic (3001) and storyline quest #59901.");
        }

        await AdvanceEventTasksAsync(session, ct);
        await SendActiveQuestsAsync(session, ct);
        await session.SendPacketAsync(new SDailyQuestCompleteCountPacket().Encode(), ct, quiet: true);
    }

    private async Task SendActiveQuestsAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return;

        await session.SendPacketAsync(new SClearQuestInfoPacket().Encode(), ct, quiet: true);
        var active = _quests.GetByCharacter(character.Id, includeCompleted: false);
        if (active.Count > 0)
            await SendQuestInfoAsync(session, active, ct);
        await SyncQuestTargetsAsync(session, active, ct);
    }

    private async Task SyncQuestTargetsAsync(ClientSession session, IReadOnlyList<CharacterQuestRecord> active, CancellationToken ct)
    {
        var areas = active.Select(quest => _catalog.FindQuest(quest.QuestId)?.FindTask(quest.Step)?.Area)
            .OfType<QuestArea>().ToArray();
        if (areas.Length > 0)
            _activeQuestAreas[session.SessionId] = areas;
        else
            _activeQuestAreas.TryRemove(session.SessionId, out _);

        var spawnRequests = new List<WorldHandlers.QuestSpawnRequest>();
        foreach (var quest in active)
        {
            if (_catalog.FindQuest(quest.QuestId) is not { } template)
                continue;

            if (quest.ReadyToTurnIn)
            {
                if (template.TurnInNpc is { } turnIn)
                    spawnRequests.Add(new WorldHandlers.QuestSpawnRequest(turnIn, 1, template.FinalTask?.Position));
                continue;
            }

            if (template.FindTask(quest.Step) is not { } task)
                continue;

            if (task.Kind == QuestTaskKind.Kill)
            {
                foreach (var objective in task.Objectives)
                {
                    int desired = Math.Clamp(objective.RequiredCount, 1, 5);
                    foreach (var target in objective.Targets)
                        spawnRequests.Add(new WorldHandlers.QuestSpawnRequest(target, desired, task.Position));
                }
            }
            else if (task.Kind is QuestTaskKind.VisitNpc or QuestTaskKind.DeliverWorkSample or QuestTaskKind.DeliverItem)
            {
                foreach (var target in task.Objectives.SelectMany(o => o.Targets).Distinct())
                    spawnRequests.Add(new WorldHandlers.QuestSpawnRequest(target, 1, task.Position));
            }
        }

        await _worldHandlers.EnsureQuestTargetsSpawnedAsync(session, spawnRequests, ct);
        await SyncWorkObjectsAsync(session, active, ct);
        await SyncCollectionsAsync(session, active, ct);
        await _worldHandlers.RefreshQuestMarkersAsync(session, ct);
    }

    private async Task<(bool Changed, QuestPosition? TeleportTarget)> AdvanceEventTasksAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return (false, null);

        bool anyChanged = false;
        QuestPosition? teleportTarget = null;

        for (int pass = 0; pass < 4; pass++)
        {
            var active = _quests.GetByCharacter(character.Id, includeCompleted: false);
            var autoCompleteIds = new List<int>();

            foreach (var q in active)
            {
                if (_catalog.FindQuest(q.QuestId) is not { } template)
                    continue;

                var current = q;
                if (current.ReadyToTurnIn)
                {
                    if (template.TurnInNpc is null)
                        autoCompleteIds.Add(q.QuestId);
                    continue;
                }

                while (template.FindTask(current.Step) is { Kind: QuestTaskKind.Unsupported } task)
                {
                    if (task.Position is { } stepPos && stepPos.ZoneId != session.CurrentZoneId)
                        teleportTarget ??= stepPos;

                    var nextTask = task.NextId is { } nextId && nextId > task.Id ? template.FindTask(nextId) : null;
                    var next = _quests.AdvanceStep(character.Id, q.QuestId, current.Step, nextTask?.Id ?? 0, nextTask?.TargetCount ?? 0);
                    if (next is null)
                        break;

                    Console.WriteLine($"[Session {session.SessionId}] Auto-advanced event step {task.Id} -> {next.Step} for quest #{q.QuestId}.");
                    current = next;
                    anyChanged = true;

                    if (current.ReadyToTurnIn)
                    {
                        if (template.TurnInNpc is null)
                            autoCompleteIds.Add(q.QuestId);
                        break;
                    }

                    if (nextTask is { Kind: not QuestTaskKind.Unsupported, Position: { } nextPos }
                        && nextPos.ZoneId != session.CurrentZoneId)
                    {
                        teleportTarget ??= nextPos;
                    }
                }
            }

            if (autoCompleteIds.Count == 0)
                break;

            foreach (int questId in autoCompleteIds)
            {
                await CompleteQuestAndRewardAsync(session, questId, ct, suppressRefresh: true);
                anyChanged = true;
            }
        }

        return (anyChanged, teleportTarget);
    }

    internal Task OnPlayerMovedAsync(ClientSession session, CancellationToken ct)
    {
        if (!session.Alive || !_activeQuestAreas.TryGetValue(session.SessionId, out var areas)
            || !areas.Any(IsInside))
            return Task.CompletedTask;

        return CreditObjectivesAsync(session, QuestTaskKind.ReachArea,
            goal => areas.Any(area => area.TerritoryId == goal.TerritoryId && IsInside(area)), ct);

        bool IsInside(QuestArea area) => area.Contains(session.CurrentZoneId, session.X, session.Y, session.Z);
    }

    public Task OnMonsterKilledAsync(ClientSession killer, SpawnedNpc npc, CancellationToken ct) =>
        CreditNpcObjectivesAsync(killer, npc, QuestTaskKind.Kill, ct);

    internal async Task<bool> OnQuestItemUsedAsync(ClientSession session, uint itemId, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return false;

        var active = _quests.GetByCharacter(character.Id);
        // Match direct UseItem objective OR any consumed ingredient of an active UseItem recipe task (e.g. Sticky Grass / Damaged Zo-Zo / Needle and Thread)
        var matchingTask = active
            .Select(state => _catalog.FindQuest(state.QuestId)?.FindTask(state.Step))
            .FirstOrDefault(task => task is { Kind: QuestTaskKind.UseItem }
                && (task.Objectives.Any(goal => goal.ItemId == itemId)
                    || task.ConsumedItems.Any(consumed => consumed.ItemId == itemId)));

        if (matchingTask is not null)
        {
            uint targetItemId = matchingTask.Objectives.FirstOrDefault()?.ItemId ?? itemId;
            await CreditObjectivesAsync(session, QuestTaskKind.UseItem, goal => goal.ItemId == targetItemId, ct);
            return true;
        }

        // If player clicks a quest delivery item (e.g. Patched Zo-Zo 81253), guide them instead of trying to equip it
        if (active.Any(state => _catalog.FindQuest(state.QuestId)?.FindTask(state.Step) is { Kind: QuestTaskKind.DeliverItem } deliver
            && deliver.Objectives.Any(goal => goal.ItemId == itemId)))
        {
            await session.SendSystemChatAsync("Bring this quest item to the NPC marked on your quest tracker.", ct);
            return true;
        }

        return false;
    }

    private Task CreditNpcObjectivesAsync(ClientSession session, SpawnedNpc npc, QuestTaskKind kind, CancellationToken ct)
    {
        var target = new QuestNpc(npc.Template.HuntingZoneId, npc.Template.TemplateId);
        return CreditObjectivesAsync(session, kind, objective => objective.Targets.Contains(target), ct);
    }

    private async Task<bool> CreditObjectivesAsync(ClientSession session, QuestTaskKind kind, Func<QuestObjective, bool> matches,
        CancellationToken ct, ulong collectedGameId = 0, QuestPosition? destination = null)
    {
        if (session.ActiveCharacter is not { } character)
            return false;

        int charId = character.Id;
        var active = _quests.GetByCharacter(charId, includeCompleted: false);
        var updated = new List<CharacterQuestRecord>();
        bool inventoryChanged = false;
        foreach (var q in active)
        {
            if (_catalog.FindQuest(q.QuestId) is not { } template
                || template.FindTask(q.Step) is not { } task || task.Kind != kind)
                continue;

            var nextTask = task.NextId is { } nextId ? template.FindTask(nextId) : null;
            if (task.NextId is { } link && (link <= task.Id || nextTask is null))
                continue;

            var credits = new List<QuestObjectiveCredit>();
            for (int i = 0; i < task.Objectives.Length; i++)
            {
                var objective = task.Objectives[i];
                if (matches(objective))
                    credits.Add(new QuestObjectiveCredit(i, objective.RequiredCount));
            }

            QuestInventoryChange[] changes =
            [
                ..task.ConsumedItems.Select(item => new QuestInventoryChange(item.ItemId, -(int)item.Amount)),
                ..task.GrantedItems.Select(item => new QuestInventoryChange(item.ItemId, (int)item.Amount)),
                ..task.RestoredItems.Select(item => new QuestInventoryChange(item.ItemId, (int)item.Amount, RestoreMissing: true))
            ];
            var next = _quests.RecordObjectives(charId, q.QuestId, task.Id, task.TargetCount, credits,
                nextTask?.Id ?? 0, nextTask?.TargetCount ?? 0, changes.Length == 0 ? null : changes);
            if (next is null)
                continue;

            updated.Add(next);
            inventoryChanged |= changes.Length > 0 && next.Step != task.Id;
            if (kind == QuestTaskKind.WorkObject && nextTask is { Kind: QuestTaskKind.DeliverWorkSample, SampleName: { } sampleName }
                && next.Step == nextTask.Id)
                await session.SendSystemChatAsync($"Collected {sampleName}.", ct);
        }

        if (collectedGameId != 0)
        {
            await SendCollectionResultAsync(session, collectedGameId, updated.Count > 0 ? 3 : 2, ct);
            if (updated.Count > 0)
            {
                _visibleCollections.GetValueOrDefault(session.SessionId)?.RemoveAll(node => node.GameId == collectedGameId);
                await session.SendPacketAsync(new SDespawnCollectionPacket { GameId = collectedGameId, Collected = true }.Encode(), ct);
            }
        }

        if (updated.Count > 0)
        {
            var (eventChanged, eventTeleport) = await AdvanceEventTasksAsync(session, ct);
            if ((destination ?? eventTeleport) is { } exit
                && await _worldHandlers.TeleportAsync(session, exit.ZoneId, exit.X, exit.Y, exit.Z, ct))
                return true;

            if (inventoryChanged)
                await _inventoryHandlers.SendInventoryAsync(session, ct, requestedContainer: SqliteInventoryStore.ContainerInventory);
            if (eventChanged)
            {
                await SendActiveQuestsAsync(session, ct);
            }
            else
            {
                await SendQuestInfoAsync(session, updated, ct);
                await SyncQuestTargetsAsync(session, _quests.GetByCharacter(charId), ct);
            }
        }
        return updated.Count > 0;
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
        int charId = session.ActiveCharacter.Id;
        var story = _quests.GetByCharacter(charId)
            .Select(state => (_catalog.FindQuest(state.QuestId), state.Step))
            .Select(entry => (Template: entry.Item1, Task: entry.Step == 0 ? entry.Item1?.FinalTask : entry.Item1?.FindTask(entry.Step)))
            .FirstOrDefault(entry => entry.Task is { DialogTextId: > 0 }
                && entry.Task.Objectives.Any(goal => goal.Targets.Contains(contact)));
        await CreditNpcObjectivesAsync(session, instance, QuestTaskKind.VisitNpc, ct);
        await CreditNpcObjectivesAsync(session, instance, QuestTaskKind.DeliverWorkSample, ct);
        await CreditNpcObjectivesAsync(session, instance, QuestTaskKind.DeliverItem, ct);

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
        if (type == 2 || choices.Any(c => c.IsTurnIn))
        {
            rewards.Add(new DialogRewardEntry
            {
                Mode = 0,
                Type = 0,
                Exp = (ulong)(350L + session.Level * 150L),
                Money = (ulong)(500L + session.Level * 100L)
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

            if (choice.IsTurnIn)
            {
                await CompleteQuestAndRewardAsync(session, choice.QuestId, ct);
            }
            else if (CanOffer(choice.QuestId, _quests.GetByCharacter(charId, includeCompleted: true).ToDictionary(q => q.QuestId))
                && _catalog.FindQuest(choice.QuestId)?.Tasks.FirstOrDefault() is { } first
                && _quests.Accept(charId, choice.QuestId, first.Id, first.TargetCount))
            {
                var (eventChanged, eventTeleport) = await AdvanceEventTasksAsync(session, ct);
                if (eventTeleport is { } exit
                    && await _worldHandlers.TeleportAsync(session, exit.ZoneId, exit.X, exit.Y, exit.Z, ct))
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

    [PacketHandler(GameOpcode.C_CANCEL_QUEST)]
    public async Task OnCancelQuest(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        var req = CCancelQuestPacket.Decode(packet);
        if (_quests.Abandon(session.ActiveCharacter.Id, (int)req.QuestId))
        {
            await SendActiveQuestsAsync(session, ct);
            await session.SendSystemChatAsync($"Abandoned Quest #{req.QuestId}.", ct);
        }
    }

    [PacketHandler(GameOpcode.C_COMPLETE_QUEST)]
    public async Task OnCompleteQuest(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        var req = CCompleteQuestPacket.Decode(packet);
        if (_catalog.FindQuest((int)req.QuestId)?.TurnInNpc is { } npc && !_worldHandlers.CanTalkToNpc(session, npc))
            return;

        await CompleteQuestAndRewardAsync(session, (int)req.QuestId, ct);
    }

    [PacketHandler(GameOpcode.C_REQUEST_SEREN_GUIDE, quiet: true)]
    public Task OnRequestSerenGuide(ClientSession session, byte[] packet, CancellationToken ct) =>
        Task.CompletedTask;

    [PacketHandler(GameOpcode.C_REQUEST_PLAYTIME, quiet: true)]
    public Task OnRequestPlaytime(ClientSession session, byte[] packet, CancellationToken ct) =>
        session.SendPacketAsync(new SRemainPlayTimePacket().Encode((ushort)GameOpcode.S_REMAIN_PLAY_TIME), ct, quiet: true);

    [PacketHandler(GameOpcode.C_REQUEST_SHARE_QUEST)]
    public Task OnRequestShareQuest(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return Task.CompletedTask;
        var req = CRequestShareQuestPacket.Decode(packet);
        if (_quests.Get(character.Id, req.QuestId) is null)
            return Task.CompletedTask;
        return session.SendSystemChatAsync($"Shared Quest #{req.QuestId} with party.", ct);
    }

    [PacketHandler(GameOpcode.C_ANS_QUEST_SHARE)]
    public async Task OnAnsQuestShare(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return;
        var req = CAnsQuestSharePacket.Decode(packet);
        if (!req.Accept)
            return;

        var known = _quests.GetByCharacter(character.Id, includeCompleted: true).ToDictionary(q => q.QuestId);
        if (CanOffer(req.QuestId, known)
            && _catalog.FindQuest(req.QuestId)?.Tasks.FirstOrDefault() is { } first
            && _quests.Accept(character.Id, req.QuestId, first.Id, first.TargetCount))
        {
            var (eventChanged, eventTeleport) = await AdvanceEventTasksAsync(session, ct);
            if (eventTeleport is { } exit
                && await _worldHandlers.TeleportAsync(session, exit.ZoneId, exit.X, exit.Y, exit.Z, ct))
                return;

            if (eventChanged)
            {
                await SendActiveQuestsAsync(session, ct);
            }
            else if (_quests.Get(character.Id, req.QuestId) is { } rec)
            {
                await SendQuestInfoAsync(session, [rec], ct);
                await SyncQuestTargetsAsync(session, _quests.GetByCharacter(character.Id), ct);
            }
        }
    }

    private async Task CompleteQuestAndRewardAsync(ClientSession session, int questId, CancellationToken ct, bool suppressRefresh = false)
    {
        if (session.ActiveCharacter is not { } character || !session.Alive)
            return;

        long xpReward = 350L + session.Level * 150L;
        long goldReward = 500L + session.Level * 100L;
        var progression = session.CalculateReward(xpReward, goldReward, out int levelsGained);
        if (!_quests.Complete(character.Id, questId, progression))
            return;
        session.ApplyPersistedProgression(progression);

        // Automatically accept any DataCenter follow-up quests that chain directly from this quest without a StartNpc.
        var known = _quests.GetByCharacter(character.Id, includeCompleted: true).ToDictionary(q => q.QuestId);
        foreach (var followUp in _catalog.GetAutoChainedQuests(questId))
        {
            if (known.ContainsKey(followUp.QuestId) || followUp.Tasks.FirstOrDefault() is not { } first)
                continue;
            if (_quests.Accept(character.Id, followUp.QuestId, first.Id, first.TargetCount))
                Console.WriteLine($"[Session {session.SessionId}] Auto-chained quest #{followUp.QuestId} ('{followUp.Title}') after completing #{questId}.");
        }

        await session.SendPacketAsync(new SPlayerChangeExpPacket
        {
            TotalExp = session.Exp,
            GainedTotalExp = xpReward,
            LevelExp = session.Exp,
            NextLevelExp = ClientSession.ExpRequiredForLevel(session.Level)
        }.Encode(), ct);

        if (levelsGained > 0)
        {
            await _world.BroadcastInZoneAsync(session.CurrentZoneId,
                new SUserLevelupPacket { GameId = session.GameId, Level = session.Level }.Encode(),
                excludeGameId: null, ct);
            await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
            await _worldHandlers.SendSkillListAsync(session, ct);
        }

        await _inventoryHandlers.SendInventoryAsync(session, ct);
        await _services.SendAchievementsAsync(session, ct);
        await session.SendSystemChatAsync($"Completed Quest #{questId}! Earned {xpReward} XP and {goldReward} gold.", ct);

        if (!suppressRefresh)
        {
            var (_, eventTeleport) = await AdvanceEventTasksAsync(session, ct);
            if (eventTeleport is { } exit
                && await _worldHandlers.TeleportAsync(session, exit.ZoneId, exit.X, exit.Y, exit.Z, ct))
                return;

            await SendActiveQuestsAsync(session, ct);
        }
    }

}
