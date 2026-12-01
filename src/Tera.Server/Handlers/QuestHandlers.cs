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

    private const short AvailableQuestMarker = 21;
    private const short ActiveQuestMarker = 19;
    private const short TurnInQuestMarker = 4;
    private const short AvailableMissionMarker = 13;
    private const short ActiveMissionMarker = 11;
    private const short TurnInMissionMarker = 2;

    internal Func<SpawnedNpc, bool> CreateNpcVisibilityFilter(ClientSession session)
    {
        if (session.ActiveCharacter is not { } character)
            return static _ => true;

        var known = _quests.GetByCharacter(character.Id, includeCompleted: true).ToDictionary(quest => quest.QuestId);
        return npc => IsNpcVisible(npc.Template, known);
    }

    internal bool IsNpcVisible(ClientSession session, NpcTemplateInfo template)
    {
        if (template.AppearQuestId == 0 && template.HideQuestId == 0)
            return true;
        if (session.ActiveCharacter is not { } character)
            return true;

        var known = _quests.GetByCharacter(character.Id, includeCompleted: true).ToDictionary(quest => quest.QuestId);
        return IsNpcVisible(template, known);
    }

    internal static bool IsNpcVisible(NpcTemplateInfo template, IReadOnlyDictionary<int, CharacterQuestRecord> known)
    {
        if (template.AppearQuestId > 0)
        {
            if (!known.TryGetValue(template.AppearQuestId, out var appear))
                return false;
            bool appeared = template.AppearQuestTaskId > 0
                ? appear.Completed || appear.ReadyToTurnIn || appear.Step >= template.AppearQuestTaskId
                : appear.Completed;
            if (!appeared)
                return false;
        }

        if (template.HideQuestId > 0 && known.TryGetValue(template.HideQuestId, out var hide))
        {
            bool hidden = template.HideQuestTaskId > 0
                ? hide.Completed || hide.ReadyToTurnIn || hide.Step > template.HideQuestTaskId
                : hide.Completed;
            if (hidden)
                return false;
        }

        return true;
    }

    internal Dictionary<QuestNpc, short> GetNpcQuestMarkers(ClientSession session, IReadOnlyList<SpawnedNpc> nearby)
    {
        if (session.ActiveCharacter is not { } character)
            return [];

        var known = _quests.GetByCharacter(character.Id, includeCompleted: true).ToDictionary(quest => quest.QuestId);
        var markers = new Dictionary<QuestNpc, short>();
        foreach (var state in known.Values.Where(quest => !quest.Completed))
        {
            var template = _catalog.FindQuest(state.QuestId);
            if (template is null)
                continue;
            if (state.ReadyToTurnIn && template.TurnInNpc is { } turnIn)
                AddMarker(turnIn, template.IsMission ? TurnInMissionMarker : TurnInQuestMarker);
            else if (template.FindTask(state.Step) is { Kind: QuestTaskKind.VisitNpc or QuestTaskKind.DeliverWorkSample or QuestTaskKind.DeliverItem } task)
                foreach (var target in task.Objectives.SelectMany(objective => objective.Targets))
                    AddMarker(target, template.IsMission ? ActiveMissionMarker : ActiveQuestMarker);
        }
        foreach (var npc in nearby)
        {
            var key = new QuestNpc(npc.Template.HuntingZoneId, npc.Template.TemplateId);
            foreach (int questId in _catalog.GetQuestsForNpc(key.HuntingZoneId, key.TemplateId))
            {
                if (CanOffer(questId, known))
                    AddMarker(key, _catalog.FindQuest(questId)?.IsMission == true ? AvailableMissionMarker : AvailableQuestMarker);
            }
        }
        return markers;

        void AddMarker(QuestNpc npc, short marker)
        {
            if (!markers.TryGetValue(npc, out short previous) || marker < previous)
                markers[npc] = marker;
        }
    }

    private bool CanOffer(int questId, IReadOnlyDictionary<int, CharacterQuestRecord> known) =>
        !known.ContainsKey(questId)
        && _catalog.FindQuest(questId) is { } quest
        && quest.Tasks.FirstOrDefault() is { Kind: not QuestTaskKind.Unsupported }
        && (quest.RequiredQuestId == 0 || known.GetValueOrDefault(quest.RequiredQuestId) is { Completed: true });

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

        await SyncWorkObjectsAsync(session, active, ct);
        await SyncCollectionsAsync(session, active, ct);
        await _worldHandlers.RefreshQuestMarkersAsync(session, ct);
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
        if (session.ActiveCharacter is not { } character || !_quests.GetByCharacter(character.Id).Any(state =>
            _catalog.FindQuest(state.QuestId)?.FindTask(state.Step) is { Kind: QuestTaskKind.UseItem } task
                && task.Objectives.Any(goal => goal.ItemId == itemId)))
            return false;

        await CreditObjectivesAsync(session, QuestTaskKind.UseItem, goal => goal.ItemId == itemId, ct);
        return true;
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
            if (destination is { } exit && await _worldHandlers.TeleportAsync(session, exit.ZoneId, exit.X, exit.Y, exit.Z, ct))
                return true;

            if (inventoryChanged)
                await _inventoryHandlers.SendInventoryAsync(session, ct, requestedContainer: SqliteInventoryStore.ContainerInventory);
            await SendQuestInfoAsync(session, updated, ct);
            await SyncQuestTargetsAsync(session, _quests.GetByCharacter(charId), ct);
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

        buttons.Add(new DialogButtonEntry { Id = (uint)choices.Count + 1, Index = (uint)choices.Count + 1, Type = 1, Text = "Goodbye" });
        _activeDialogs[session.SessionId] = new NpcDialog(req.GameId, choices);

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
        await session.SendPacketAsync(new SDialogPacket
        {
            Buttons = buttons,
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
                var rec = _quests.Get(charId, choice.QuestId);
                if (rec is not null)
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
            && _quests.Accept(character.Id, req.QuestId, first.Id, first.TargetCount)
            && _quests.Get(character.Id, req.QuestId) is { } rec)
        {
            await SendQuestInfoAsync(session, [rec], ct);
            await SyncQuestTargetsAsync(session, _quests.GetByCharacter(character.Id), ct);
        }
    }

    private async Task CompleteQuestAndRewardAsync(ClientSession session, int questId, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || !session.Alive)
            return;

        long xpReward = 350L + session.Level * 150L;
        long goldReward = 500L + session.Level * 100L;
        var progression = session.CalculateReward(xpReward, goldReward, out int levelsGained);
        if (!_quests.Complete(character.Id, questId, progression))
            return;
        session.ApplyPersistedProgression(progression);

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
        await SendActiveQuestsAsync(session, ct);
        await session.SendSystemChatAsync($"Completed Quest #{questId}! Earned {xpReward} XP and {goldReward} gold.", ct);
    }

    private Task SendQuestInfoAsync(ClientSession session, IReadOnlyList<CharacterQuestRecord> records, CancellationToken ct)
    {
        var entries = new List<QuestInfoEntry>(records.Count);
        foreach (var q in records)
        {
            if (_catalog.FindQuest(q.QuestId) is not { } quest)
                continue;
            var task = q.ReadyToTurnIn ? quest.FinalTask : quest.FindTask(q.Step);
            if (task is null)
                continue;

            var targets = q.ReadyToTurnIn
                ? quest.TurnInNpc is { } npc ? [npc] : Array.Empty<QuestNpc>()
                : task.Objectives.SelectMany(objective => objective.Targets).Distinct().Take(8).ToArray();
            var markers = new List<QuestDialogEntry>(targets.Length);
            foreach (var target in targets)
            {
                var position = !q.ReadyToTurnIn && task.Kind == QuestTaskKind.VisitNpc ? task.Position : null;
                position ??= FindNpcPosition(session, target);
                if (position is { } marker)
                {
                    markers.Add(new QuestDialogEntry
                    {
                        X = marker.X, Y = marker.Y, Z = marker.Z, Zone = marker.ZoneId,
                        HuntingZoneId = target.HuntingZoneId, TemplateId = target.TemplateId
                    });
                }
            }

            if (!q.ReadyToTurnIn && task.Kind is QuestTaskKind.Gather or QuestTaskKind.ReachArea
                && task.Position is { } gatheringArea)
                markers.Add(new QuestDialogEntry
                {
                    X = gatheringArea.X, Y = gatheringArea.Y, Z = gatheringArea.Z, Zone = gatheringArea.ZoneId
                });

            var goals = new List<QuestGoalEntry>(task.Objectives.Length);
            if (task.Objectives.Length == 1)
            {
                int count = task.Kind == QuestTaskKind.DeliverWorkSample ? 1 : q.Progress;
                goals.Add(new QuestGoalEntry { Count = count });
            }
            else if (task.Objectives.Length > 1)
            {
                var counts = _quests.GetObjectiveProgress(q.CharacterId, q.QuestId, task.Id);
                for (int i = 0; i < task.Objectives.Length; i++)
                    goals.Add(new QuestGoalEntry { Count = counts.GetValueOrDefault(i) });
            }
            entries.Add(new QuestInfoEntry { Dialogs = markers, Goals = goals, Id = q.QuestId, DbId = q.QuestId, Step = task.Id });
        }

        return session.SendPacketAsync(new SQuestInfoPacket
        {
            Quests = entries
        }.Encode(), ct);
    }

    private QuestPosition? FindNpcPosition(ClientSession session, QuestNpc npc)
    {
        var spawn = _catalog.GetSpawnsForNpc(npc)
            .OrderByDescending(point => point.ContinentId == session.CurrentZoneId)
            .ThenBy(point => (point.X - session.X) * (point.X - session.X) + (point.Y - session.Y) * (point.Y - session.Y))
            .FirstOrDefault();
        return spawn is null ? null : new QuestPosition(spawn.ContinentId, spawn.X, spawn.Y, spawn.Z);
    }
}
