// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol.Generated;

namespace Tera.Server.Handlers;

public sealed partial class QuestHandlers
{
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
        return npc => npc.IsCompanion || IsNpcVisible(npc.Template, known);
    }

    internal bool IsNpcVisible(ClientSession session, NpcTemplateInfo template)
    {
        if (template.AppearQuestId == 0 && template.HideQuestId == 0
            && !(template.HuntingZoneId == 599 && template.TemplateId is 116 or 122))
            return true;
        if (session.ActiveCharacter is not { } character)
            return true;

        var known = _quests.GetByCharacter(character.Id, includeCompleted: true).ToDictionary(quest => quest.QuestId);
        return IsNpcVisible(template, known);
    }

    internal static bool IsNpcVisible(NpcTemplateInfo template, IReadOnlyDictionary<int, CharacterQuestRecord> known)
    {
        // The delivery task itself targets the second Anya template.
        if (template.HuntingZoneId == 599 && template.TemplateId is 116 or 122)
        {
            bool deliveryPhase = known.TryGetValue(59902, out var q59902)
                && (q59902.Completed || q59902.ReadyToTurnIn || q59902.Step >= 8);
            return template.TemplateId == 116 ? deliveryPhase : !deliveryPhase;
        }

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
        && quest.Tasks.Any(t => t.Kind != QuestTaskKind.Unsupported)
        && (quest.RequiredQuestId == 0 || known.GetValueOrDefault(quest.RequiredQuestId) is { Completed: true });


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

            var counts = GetObjectiveCounts(q, task);
            var objectives = task.Kind == QuestTaskKind.Kill
                ? task.Objectives.Where((goal, index) => counts[index] < goal.RequiredCount)
                : task.Objectives;
            var targets = q.ReadyToTurnIn
                ? quest.TurnInNpc is { } npc ? [npc] : Array.Empty<QuestNpc>()
                : objectives.SelectMany(objective => objective.Targets).Distinct().Take(8).ToArray();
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

            if (!q.ReadyToTurnIn && task.Kind == QuestTaskKind.WorkObject)
            {
                var workplace = GetTaskWorkObjects(q.QuestId, task).SelectMany(work => work.Locations)
                    .OrderByDescending(pos => pos.ZoneId == session.CurrentZoneId)
                    .ThenBy(pos => (pos.X - session.X) * (pos.X - session.X) + (pos.Y - session.Y) * (pos.Y - session.Y))
                    .Select(pos => (QuestPosition?)pos).FirstOrDefault();
                if (workplace is { } pos)
                    markers.Add(new QuestDialogEntry { X = pos.X, Y = pos.Y, Z = pos.Z, Zone = pos.ZoneId });
            }

            entries.Add(new QuestInfoEntry
            {
                Dialogs = markers, Goals = counts.Select(count => new QuestGoalEntry { Count = count }).ToArray(),
                Id = q.QuestId, DbId = q.QuestId, Step = task.Id,
                ShowTracker = !session.HiddenTrackedQuests.Contains(q.QuestId)
            });
        }

        return session.SendPacketAsync(new SQuestInfoPacket
        {
            Quests = entries
        }.Encode(), ct);
    }

    private int[] GetObjectiveCounts(CharacterQuestRecord record, QuestTaskInfo task)
    {
        if (task.Objectives.Length <= 1)
            return task.Objectives.Length == 0 ? [] : [task.Kind == QuestTaskKind.DeliverWorkSample ? 1 : record.Progress];

        var counts = _quests.GetObjectiveProgress(record.CharacterId, record.QuestId, task.Id);
        return task.Objectives.Select((_, index) => counts.GetValueOrDefault(index)).ToArray();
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
