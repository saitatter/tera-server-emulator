// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol;
using Tera.Protocol.Generated;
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

    internal void ClearDialog(ClientSession session) => _activeDialogs.TryRemove(session.SessionId, out _);

    private const short AvailableQuestMarker = 21;
    private const short ActiveQuestMarker = 19;
    private const short TurnInQuestMarker = 4;
    private const short AvailableMissionMarker = 13;
    private const short ActiveMissionMarker = 11;
    private const short TurnInMissionMarker = 2;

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
            else if (template.FindTask(state.Step) is { Kind: QuestTaskKind.VisitNpc or QuestTaskKind.DeliverWorkSample } task)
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
        await SyncWorkObjectsAsync(session, active, ct);
        await _worldHandlers.RefreshQuestMarkersAsync(session, ct);
    }

    public Task OnMonsterKilledAsync(ClientSession killer, SpawnedNpc npc, CancellationToken ct) =>
        CreditNpcObjectivesAsync(killer, npc, QuestTaskKind.Kill, ct);

    private Task CreditNpcObjectivesAsync(ClientSession session, SpawnedNpc npc, QuestTaskKind kind, CancellationToken ct)
    {
        var target = new QuestNpc(npc.Template.HuntingZoneId, npc.Template.TemplateId);
        return CreditObjectivesAsync(session, kind, objective => objective.Targets.Contains(target), ct);
    }

    private async Task CreditObjectivesAsync(ClientSession session, QuestTaskKind kind, Func<QuestObjective, bool> matches, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return;

        int charId = character.Id;
        var active = _quests.GetByCharacter(charId, includeCompleted: false);
        if (active.Count == 0)
            return;

        var updated = new List<CharacterQuestRecord>();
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

            var next = _quests.RecordObjectives(charId, q.QuestId, task.Id, task.TargetCount, credits,
                nextTask?.Id ?? 0, nextTask?.TargetCount ?? 0);
            if (next is null)
                continue;

            updated.Add(next);
            if (kind == QuestTaskKind.WorkObject && nextTask is { Kind: QuestTaskKind.DeliverWorkSample, SampleName: { } sampleName }
                && next.Step == nextTask.Id)
                await session.SendSystemChatAsync($"Collected {sampleName}.", ct);
        }

        if (updated.Count > 0)
        {
            await SendQuestInfoAsync(session, updated, ct);
            await SyncQuestTargetsAsync(session, _quests.GetByCharacter(charId), ct);
        }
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
        await CreditNpcObjectivesAsync(session, instance, QuestTaskKind.VisitNpc, ct);
        await CreditNpcObjectivesAsync(session, instance, QuestTaskKind.DeliverWorkSample, ct);

        int charId = session.ActiveCharacter.Id;
        var npcQuests = _catalog.GetQuestsForNpc(npc.HuntingZoneId, npc.TemplateId);
        var existingById = _quests.GetByCharacter(charId, includeCompleted: true)
            .ToDictionary(q => q.QuestId);

        Console.WriteLine($"[Session {session.SessionId}] Contacted NPC '{npc.Name}' (hz={npc.HuntingZoneId}, tid={npc.TemplateId}, quests={npcQuests.Count})");

        var buttons = new List<DialogButtonEntry>();
        var choices = new List<DialogChoice>();
        var contact = new QuestNpc(npc.HuntingZoneId, npc.TemplateId);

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

        await session.SendPacketAsync(new SDialogPacket
        {
            Buttons = buttons,
            GameId = req.GameId,
            Id = 1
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
