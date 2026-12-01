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
    private readonly WorldHandlers _worldHandlers;
    private readonly WorldManager _world;
    private readonly GameDataCatalog _catalog;
    private readonly IQuestStore _quests;
    private readonly InventoryHandlers _inventoryHandlers;
    private readonly ClientServiceHandlers _services;
    private readonly ConcurrentDictionary<long, QuestArea[]> _activeQuestAreas = new();
    private readonly ConcurrentDictionary<long, int> _pendingQuestShares = new();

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

        if ((await AdvanceEventTasksAsync(session, ct)).Teleported)
            return;
        if (TryStartTerritoryQuests(session, onWorldEntry: true) && (await AdvanceEventTasksAsync(session, ct)).Teleported)
            return;
        await SendActiveQuestsAsync(session, ct);
        await session.SendPacketAsync(new SDailyQuestCompleteCountPacket().Encode(), ct, quiet: true);
    }

    private async Task SendActiveQuestsAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return;

        await session.SendPacketAsync(new SClearQuestInfoPacket().Encode(), ct, quiet: true);
        await session.SendPacketAsync(new SClearWorldQuestVillagerInfoPacket().Encode(), ct, quiet: true);
        var known = _quests.GetByCharacter(character.Id, includeCompleted: true);
        var completed = known.Where(q => q.Completed && _catalog.FindQuest(q.QuestId)?.IsMission == true)
            .Select(q => new CompletedMissionEntry { QuestId = q.QuestId }).ToList();
        await session.SendPacketAsync(new SCompletedMissionInfoPacket { Missions = completed }.Encode(), ct, quiet: true);
        var active = known.Where(q => !q.Completed).ToArray();
        if (active.Length > 0)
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
        var encounterPhases = new Dictionary<(int QuestId, int TaskId), QuestEncounterSpawn[]>();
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
            if (task.EncounterSpawns.Length > 0)
                encounterPhases[(quest.QuestId, task.Id)] = task.EncounterSpawns;

            if (task.Kind == QuestTaskKind.Kill)
            {
                var counts = GetObjectiveCounts(quest, task);
                for (int i = 0; i < task.Objectives.Length; i++)
                {
                    var objective = task.Objectives[i];
                    int remaining = objective.RequiredCount - counts[i];
                    if (remaining <= 0)
                        continue;
                    int desired = Math.Clamp(remaining, 1, 5);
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

        await _worldHandlers.SyncEncounterPhasesAsync(session, encounterPhases, ct);
        await _worldHandlers.EnsureQuestTargetsSpawnedAsync(session, spawnRequests, ct);
        await SyncWorkObjectsAsync(session, active, ct);
        await SyncCollectionsAsync(session, active, ct);
        await _worldHandlers.RefreshQuestMarkersAsync(session, ct);
    }

    private async Task<(bool Changed, bool Teleported)> AdvanceEventTasksAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || !session.Alive)
            return (false, false);

        bool anyChanged = false;
        for (int pass = 0; pass < 16; pass++)
        {
            bool progressed = false;
            foreach (var state in _quests.GetByCharacter(character.Id))
            {
                if (_catalog.FindQuest(state.QuestId) is not { } template)
                    continue;
                if (state.ReadyToTurnIn && template.TurnInNpc is null)
                {
                    await CompleteQuestAndRewardAsync(session, state.QuestId, ct, suppressRefresh: true);
                    anyChanged = true;
                    progressed = true;
                    continue;
                }
                if (template.FindTask(state.Step) is not { } task)
                    continue;
                if (task is { Kind: QuestTaskKind.Movie, MovieId: > 0 } && session.Player.QuestMovie is null)
                {
                    session.Player.QuestMovie = (state.QuestId, task.Id, task.MovieId);
                    await session.SendPacketAsync(new SPlayMoviePacket { Movie = task.MovieId }.Encode(), ct);
                    return (anyChanged, false);
                }
                if (task is { Kind: QuestTaskKind.Teleport, Destination: { ZoneId: > 0 } position }
                    && ClientSession.IsWorldPosition(position.X, position.Y, position.Z))
                {
                    var travel = new QuestTravel(position.ZoneId, position.X, position.Y, position.Z, task.ArrivalHeading ?? session.Heading);
                    if (await AdvanceQuestEventAsync(session, template, task, ct, travel))
                    {
                        await _worldHandlers.LoadPersistedLocationAsync(session, position.ZoneId, position.X, position.Y, position.Z, ct, travel.Heading);
                        return (true, true);
                    }
                }
            }
            if (!progressed)
                break;
        }
        return (anyChanged, false);
    }

    internal async Task<bool> OnMovieEndedAsync(ClientSession session, uint movieId, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || !session.Alive
            || session.Player.QuestMovie is not { } pending || pending.MovieId != movieId)
            return false;

        session.Player.QuestMovie = null;
        if (_catalog.FindQuest(pending.QuestId) is { } template
            && template.FindTask(pending.Step) is { Kind: QuestTaskKind.Movie } task
            && await AdvanceQuestEventAsync(session, template, task, ct))
        {
            if ((await AdvanceEventTasksAsync(session, ct)).Teleported)
                return true;
            await SendActiveQuestsAsync(session, ct);
        }
        return false;
    }

    private async Task<bool> AdvanceQuestEventAsync(
        ClientSession session, QuestTemplateInfo template, QuestTaskInfo task,
        CancellationToken ct, QuestTravel? travel = null)
    {
        if (session.ActiveCharacter is not { } character)
            return false;

        var next = task.NextId is { } nextId ? template.FindTask(nextId) : null;
        if (task.NextId is { } link && (link <= task.Id || next is null))
            return false;

        var stepReward = next is null ? null : template.RewardFor(task);
        var stepPatch = session.Config.Patches.FindQuestStep(template.QuestId, task.Id);
        long totalExp = (stepReward?.Exp ?? 0) + (stepPatch?.BonusExp ?? 0);
        long totalGold = (stepReward?.Money ?? 0) + (stepPatch?.BonusGold ?? 0);
        int levelsGained = 0;
        CharacterProgression? progression = totalExp > 0 || totalGold > 0
            ? session.CalculateReward(totalExp, totalGold, out levelsGained)
            : null;
        QuestInventoryChange[] changes =
        [
            ..task.ConsumedItems.Select(item => new QuestInventoryChange(item.ItemId, -(int)item.Amount)),
            ..task.GrantedItems.Select(item => new QuestInventoryChange(item.ItemId, (int)item.Amount)),
            ..task.RestoredItems.Select(item => new QuestInventoryChange(item.ItemId, (int)item.Amount, RestoreMissing: true)),
            ..RewardItems(stepReward, character.Class),
            ..(stepPatch?.GrantItems ?? []).Select(item => new QuestInventoryChange(item.ItemId, (int)item.Amount))
        ];

        if (_quests.AdvanceStep(character.Id, template.QuestId, task.Id, next?.Id ?? 0, next?.TargetCount ?? 0,
            travel, changes.Length == 0 ? null : changes, progression) is null)
            return false;

        if (progression is { } earned)
        {
            session.ApplyPersistedProgression(earned);
            if (travel is null)
                await SendQuestRewardAsync(session, totalExp, levelsGained, ct);
        }
        if (changes.Length > 0 && travel is null)
            await _inventoryHandlers.SendInventoryAsync(session, ct, requestedContainer: SqliteInventoryStore.ContainerInventory);
        if (travel is null)
            await ApplyTaskCompletionAbnormalitiesAsync(session, task, stepPatch, ct);
        return true;
    }

    private bool TryStartTerritoryQuests(ClientSession session, bool onWorldEntry = false)
    {
        var candidates = _catalog.GetTerritoryQuests(session.CurrentZoneId)
            .Where(quest => quest.StartArea!.Contains(session.CurrentZoneId, session.X, session.Y, session.Z)
                || (onWorldEntry && session.Space.IsPrivate && quest.InstanceEntrance?.ZoneId == session.CurrentZoneId)).ToArray();
        if (candidates.Length == 0 || !session.Alive || session.ActiveCharacter is not { } character)
            return false;
        var known = _quests.GetByCharacter(character.Id, includeCompleted: true).ToDictionary(q => q.QuestId);
        bool accepted = false;
        foreach (var quest in candidates)
        {
            if (CanOffer(quest.QuestId, known) && quest.Tasks.FirstOrDefault() is { } first)
                accepted |= _quests.Accept(character.Id, quest.QuestId, first.Id, first.TargetCount);
        }
        return accepted;
    }

    internal async Task OnPlayerMovedAsync(ClientSession session, CancellationToken ct)
    {
        if (!session.Alive)
            return;
        if (TryStartTerritoryQuests(session))
        {
            if ((await AdvanceEventTasksAsync(session, ct)).Teleported)
                return;
            await SendActiveQuestsAsync(session, ct);
        }
        if (_activeQuestAreas.TryGetValue(session.SessionId, out var areas) && areas.Any(IsInside))
            await CreditObjectivesAsync(session, QuestTaskKind.ReachArea,
                goal => areas.Any(area => area.TerritoryId == goal.TerritoryId && IsInside(area)), ct);

        bool IsInside(QuestArea area) => area.Contains(session.CurrentZoneId, session.X, session.Y, session.Z);
    }

    public Task OnMonsterKilledAsync(ClientSession killer, SpawnedNpc npc, CancellationToken ct) =>
        CreditNpcObjectivesAsync(killer, npc, QuestTaskKind.Kill, ct);

    internal Task OnPartyMonsterKilledAsync(ClientSession session, SpawnedNpc npc, CancellationToken ct)
    {
        var target = new QuestNpc(npc.Template.HuntingZoneId, npc.Template.TemplateId);
        return CreditObjectivesAsync(session, QuestTaskKind.Kill, goal => goal.Targets.Contains(target), ct, sharedKill: true);
    }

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

    private Task<bool> CreditNpcObjectivesAsync(ClientSession session, SpawnedNpc npc, QuestTaskKind kind, CancellationToken ct) =>
        CreditObjectivesAsync(session, kind, objective => objective.Targets.Contains(new QuestNpc(npc.Template.HuntingZoneId, npc.Template.TemplateId)), ct);

    private async Task<bool> CreditObjectivesAsync(ClientSession session, QuestTaskKind kind, Func<QuestObjective, bool> matches,
        CancellationToken ct, ulong collectedGameId = 0, VisibleWorkObject? work = null, bool sharedKill = false)
    {
        if (session.ActiveCharacter is not { } character)
            return false;

        int charId = character.Id;
        var active = _quests.GetByCharacter(charId, includeCompleted: false);
        var updated = new List<CharacterQuestRecord>();
        bool inventoryChanged = false;
        bool rebuildQuestMarkers = false;
        QuestTravel? travel = work?.Template.Destination is { ZoneId: > 0 } pos && ClientSession.IsWorldPosition(pos.X, pos.Y, pos.Z)
            ? new QuestTravel(pos.ZoneId, pos.X, pos.Y, pos.Z, work.Template.TeleportHeading ?? session.Heading) : null;
        foreach (var q in active)
        {
            if ((work is not null && work.Template.QuestId != q.QuestId) || _catalog.FindQuest(q.QuestId) is not { } template
                || template.FindTask(q.Step) is not { } task || task.Kind != kind || (sharedKill && !task.ShareKills))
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
            if (credits.Count == 0)
                continue;

            var previousKillCounts = kind == QuestTaskKind.Kill && task.Objectives.Length > 1
                ? GetObjectiveCounts(q, task) : [];

            var stepReward = nextTask is null ? null : template.RewardFor(task);
            var stepPatch = session.Config.Patches.FindQuestStep(template.QuestId, task.Id);
            long totalExp = (stepReward?.Exp ?? 0) + (stepPatch?.BonusExp ?? 0);
            long totalGold = (stepReward?.Money ?? 0) + (stepPatch?.BonusGold ?? 0);
            int levelsGained = 0;
            CharacterProgression? progression = totalExp > 0 || totalGold > 0
                ? session.CalculateReward(totalExp, totalGold, out levelsGained)
                : null;
            QuestInventoryChange[] changes =
            [
                ..task.ConsumedItems.Select(item => new QuestInventoryChange(item.ItemId, -(int)item.Amount)),
                ..task.GrantedItems.Select(item => new QuestInventoryChange(item.ItemId, (int)item.Amount)),
                ..task.RestoredItems.Select(item => new QuestInventoryChange(item.ItemId, (int)item.Amount, RestoreMissing: true)),
                ..(work?.Template.GrantItems ?? []).Select(item => new QuestInventoryChange(item.ItemId, checked((int)item.Amount))),
                ..RewardItems(stepReward, character.Class),
                ..(stepPatch?.GrantItems ?? []).Select(item => new QuestInventoryChange(item.ItemId, (int)item.Amount))
            ];
            var next = _quests.RecordObjectives(charId, q.QuestId, task.Id, task.TargetCount, credits,
                nextTask?.Id ?? 0, nextTask?.TargetCount ?? 0, changes.Length == 0 ? null : changes, progression, travel);
            if (next is null)
                continue;

            if (work is not null)
                await ApplyWorkOutcomeAsync(session, work, ct);

            if (kind == QuestTaskKind.Kill)
                rebuildQuestMarkers |= next.Step != task.Id
                    || credits.Any(credit => previousKillCounts.Length > 0
                        && previousKillCounts[credit.Index] == credit.RequiredCount - 1);

            if (next.Step != task.Id && travel is { } exit)
            {
                if (progression is { } earnedState)
                    session.ApplyPersistedProgression(earnedState);
                if (work?.Template is { DepartureScriptId: > 0 } departure)
                    await session.SendPacketAsync(new SStartActionScriptPacket
                    {
                        GameId = session.GameId, ScriptId = departure.DepartureScriptId
                    }.Encode(), ct);
                await _worldHandlers.LoadPersistedLocationAsync(session, exit.ZoneId, exit.X, exit.Y, exit.Z, ct, exit.Heading);
                return true;
            }

            updated.Add(next);
            inventoryChanged |= changes.Length > 0 && next.Step != task.Id;
            if (next.Step != task.Id)
            {
                if (progression is { } earned)
                {
                    session.ApplyPersistedProgression(earned);
                    await SendQuestRewardAsync(session, totalExp, levelsGained, ct);
                }
                await ApplyTaskCompletionAbnormalitiesAsync(session, task, stepPatch, ct);
            }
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
            var (eventChanged, teleported) = await AdvanceEventTasksAsync(session, ct);
            if (teleported)
                return true;

            if (inventoryChanged)
                await _inventoryHandlers.SendInventoryAsync(session, ct, requestedContainer: SqliteInventoryStore.ContainerInventory);
            if (eventChanged || rebuildQuestMarkers)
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

    [PacketHandler(GameOpcode.C_CANCEL_QUEST)]
    public async Task OnCancelQuest(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || !HasQuestCancelEntries(packet))
            return;

        var req = CCancelQuestPacket.Decode(packet);
        var abandoned = new List<uint>();
        foreach (var entry in req.Quests)
        {
            if (!_quests.Abandon(character.Id, (int)entry.QuestId))
                continue;

            abandoned.Add(entry.QuestId);
            if (session.Player.QuestMovie?.QuestId == (int)entry.QuestId)
                session.Player.QuestMovie = null;
        }

        if (abandoned.Count > 0)
        {
            ClearDialog(session);
            await SendActiveQuestsAsync(session, ct);
            foreach (uint questId in abandoned)
                await session.SendSystemChatAsync($"Abandoned Quest #{questId}.", ct);
        }
    }

    private static bool HasQuestCancelEntries(ReadOnlySpan<byte> packet)
    {
        const int entrySize = 8;
        var reader = new PacketReader(packet);
        if (reader.Remaining < 4)
            return false;

        int count = reader.ReadUInt16();
        int offset = reader.ReadUInt16();
        if (count == 0 || count > reader.Remaining / entrySize)
            return false;

        for (int i = 0; i < count; i++)
        {
            if (offset < 8 || offset > packet.Length - entrySize)
                return false;

            reader.Position = offset;
            if (reader.ReadUInt16() != offset)
                return false;
            int next = reader.ReadUInt16();
            if (i == count - 1)
                return next == 0;
            if (next < offset + entrySize)
                return false;
            offset = next;
        }
        return false;
    }

    [PacketHandler(GameOpcode.C_COMPLETE_QUEST)]
    public async Task OnCompleteQuest(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || packet.Length < 16)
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
        if (session.ActiveCharacter is not { } character || packet.Length < 8)
            return Task.CompletedTask;
        var req = CRequestShareQuestPacket.Decode(packet);
        if (_quests.Get(character.Id, req.QuestId) is null)
            return Task.CompletedTask;
        foreach (var peer in _world.GetZone(session.Space, excludeGameId: session.GameId))
            _pendingQuestShares[peer.Session.SessionId] = req.QuestId;
        return session.SendSystemChatAsync($"Shared Quest #{req.QuestId} with party.", ct);
    }

    [PacketHandler(GameOpcode.C_ANS_QUEST_SHARE)]
    public async Task OnAnsQuestShare(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || packet.Length < 5)
            return;
        var req = CAnsQuestSharePacket.Decode(packet);
        if (!_pendingQuestShares.TryRemove(session.SessionId, out int sharedQuestId) || !req.Accept)
            return;

        var known = _quests.GetByCharacter(character.Id, includeCompleted: true).ToDictionary(q => q.QuestId);
        if (CanOffer(sharedQuestId, known)
            && _catalog.FindQuest(sharedQuestId) is { StartArea: null, RequiresExplicitStart: false } template
            && template.Tasks.FirstOrDefault() is { } first
            && _quests.Accept(character.Id, sharedQuestId, first.Id, first.TargetCount))
        {
            var (eventChanged, teleported) = await AdvanceEventTasksAsync(session, ct);
            if (teleported)
                return;

            if (eventChanged)
            {
                await SendActiveQuestsAsync(session, ct);
            }
            else if (_quests.Get(character.Id, sharedQuestId) is { } rec)
            {
                await SendQuestInfoAsync(session, [rec], ct);
                await SyncQuestTargetsAsync(session, _quests.GetByCharacter(character.Id), ct);
            }
        }
    }

    private async Task CompleteQuestAndRewardAsync(ClientSession session, int questId, CancellationToken ct, bool suppressRefresh = false)
    {
        if (session.ActiveCharacter is not { } character || !session.Alive
            || _catalog.FindQuest(questId) is not { } template)
            return;

        var reward = GetFinalReward(session, template);
        var unlockedAchievements = _catalog.GetAchievements(character.Class)
            .Where(a => a.QuestId == questId).ToArray();
        QuestInventoryChange[] rewardItems =
        [
            ..RewardItems(reward, character.Class),
            ..unlockedAchievements.SelectMany(a => a.RewardItems)
                .Select(item => new QuestInventoryChange(item.ItemId, checked((int)item.Amount)))
        ];
        var progression = session.CalculateReward(reward.Exp, reward.Money, out int levelsGained);
        var followUps = _catalog.GetAutoChainedQuests(questId)
            .Where(quest => quest.Tasks.Length > 0)
            .Select(quest => new QuestStart(quest.QuestId, quest.Tasks[0].Id, quest.Tasks[0].TargetCount)).ToArray();
        if (!_quests.Complete(character.Id, questId, progression, rewardItems, followUps))
            return;
        session.ApplyPersistedProgression(progression);

        await SendQuestRewardAsync(session, reward.Exp, levelsGained, ct);
        await _inventoryHandlers.SendInventoryAsync(session, ct, requestedContainer: SqliteInventoryStore.ContainerInventory);
        if (unlockedAchievements.Length > 0)
            await _services.SendAchievementsAsync(session, ct);
        string itemSummary = rewardItems.Length > 0 ? $" and {rewardItems.Length} item(s)" : "";
        await session.SendSystemChatAsync($"Completed Quest #{questId}! Earned {reward.Exp} XP, {reward.Money} copper{itemSummary}.", ct);

        if (!suppressRefresh)
        {
            if ((await AdvanceEventTasksAsync(session, ct)).Teleported)
                return;

            await SendActiveQuestsAsync(session, ct);
        }
    }

    private static QuestInventoryChange[] RewardItems(QuestReward? reward, int characterClass) =>
        reward?.ItemsForClass(characterClass).Select(item => new QuestInventoryChange(item.ItemId, checked((int)item.Amount))).ToArray() ?? [];

    private static QuestReward GetFinalReward(ClientSession session, QuestTemplateInfo template)
    {
        if (template.Rewards.Length == 0)
            return new QuestReward(350L + session.Level * 150L, 500L + session.Level * 100L, []);
        var finalReward = template.FinalTask is { } task ? template.RewardFor(task) : null;
        if (finalReward is null && template.Rewards.Length == 1 && template.Tasks.All(task => task.RewardGroup == 0))
            finalReward = template.Rewards[0];
        return finalReward ?? new QuestReward(0, 0, []);
    }

    private async Task SendQuestRewardAsync(ClientSession session, long xpReward, int levelsGained, CancellationToken ct)
    {
        await session.SendPacketAsync(new SPlayerChangeExpPacket
        {
            GainedTotalExp = xpReward,
            TotalExp = session.Exp,
            LevelExp = 0,
            NextLevelExp = session.Player.ExperienceThreshold(session.Level)
        }.Encode(), ct);

        if (levelsGained > 0)
        {
            await _world.BroadcastInZoneAsync(session.Space,
                new SUserLevelupPacket { GameId = session.GameId, Level = session.Level }.Encode(),
                excludeGameId: null, ct);
            await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
            await _worldHandlers.SendSkillListAsync(session, ct);
        }

    }

    [PacketHandler(GameOpcode.C_TOGGLE_TASK_INFO_WINDOW)]
    public async Task OnToggleTaskInfoWindow(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || packet.Length < 18)
            return;

        var req = CToggleTaskInfoWindowPacket.Decode(packet);
        var active = _quests.GetByCharacter(character.Id, includeCompleted: false);
        if (active.Count == 0)
            return;

        var targets = req.IsGroup
            ? active
            : active.Where(q => (uint)q.QuestId == req.Id).ToList();

        foreach (var q in targets)
        {
            if (req.Show)
                session.HiddenTrackedQuests.Remove(q.QuestId);
            else
                session.HiddenTrackedQuests.Add(q.QuestId);

            await session.SendPacketAsync(new SToggleTaskInfoWindowPacket
            {
                QuestId = (uint)q.QuestId,
                DbId = (uint)q.QuestId,
                Show = req.Show
            }.Encode(), ct);
        }
    }

    private async Task ApplyTaskCompletionAbnormalitiesAsync(
        ClientSession session, QuestTaskInfo task, QuestStepPatch? patch, CancellationToken ct)
    {
        if (task.CompleteAbnormalityId > 0)
            await _worldHandlers.ApplyAbnormalityByIdAsync(session, task.CompleteAbnormalityId, ct);

        if (patch?.ApplyAbnormalities is { Length: > 0 } patchedBuffs)
        {
            foreach (uint buffId in patchedBuffs)
            {
                if (buffId > 0 && buffId != task.CompleteAbnormalityId)
                    await _worldHandlers.ApplyAbnormalityByIdAsync(session, buffId, ct);
            }
        }
    }

}
