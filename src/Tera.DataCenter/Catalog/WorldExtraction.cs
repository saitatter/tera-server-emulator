// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;

namespace Tera.DataCenter;

public sealed partial class GameDataCatalog
{
    private static Dictionary<int, List<QuestPosition>> ReadObjectPositions(DataCenterDocument doc, string sheet)
    {
        var positions = new Dictionary<int, List<QuestPosition>>();
        foreach (var entry in doc.GetSheets(sheet).SelectMany(doc.GetChildren))
        {
            int id = GetIntAttr(doc, entry, "templateId");
            if (!positions.TryGetValue(id, out var locations))
                positions.Add(id, locations = []);
            foreach (string location in GetStringAttr(doc, entry, "string").Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] fields = location.Split('#', ',');
                if (fields.Length != 4 || !int.TryParse(fields[0], out int zone)
                    || !float.TryParse(fields[1], CultureInfo.InvariantCulture, out float x)
                    || !float.TryParse(fields[2], CultureInfo.InvariantCulture, out float y)
                    || !float.TryParse(fields[3], CultureInfo.InvariantCulture, out float z)
                    || !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                    continue;
                locations.Add(new QuestPosition(zone, x, y, z));
            }
        }
        return positions;
    }

    private void ReadWorkObjects(DataCenterDocument doc)
    {
        var positions = ReadObjectPositions(doc, "StrSheet_WorkObjectLoc");
        var teleports = doc.GetSheets("TeleportData").SelectMany(doc.GetChildren).SelectMany(doc.GetChildren)
            .ToLookup(element => GetIntAttr(doc, element, "uniqueId"));
        foreach (var item in doc.GetSheets("WorkObjectData").SelectMany(doc.GetChildren))
        {
            int id = GetIntAttr(doc, item, "templateId");
            int quest = GetIntAttr(doc, item, "isForQuestId");
            if (quest <= 0 || !positions.TryGetValue(id, out var locations) || locations.Count == 0)
                continue;
            int first = GetIntAttr(doc, item, "firstTaskId");
            int last = GetIntAttr(doc, item, "lastTaskId");
            var binding = WorkObjectBindings.GetValueOrDefault(id);
            int teleportId = doc.GetChildren(item).Where(child => doc.GetName(child.NameIndex) == "WorkGroup")
                .SelectMany(doc.GetChildren).Where(effect => GetStringAttr(doc, effect, "type") == "teleport")
                .Select(effect => GetIntAttr(doc, effect, "teleportId")).FirstOrDefault();
            if (teleportId == 0)
                teleportId = binding.TeleportId;
            var nextTaskPosition = ResolveWorkObjectDestination(quest, first, last, locations);
            QuestPosition? destination = teleportId > 0
                ? ResolveWorkTeleport(doc, teleports[teleportId].FirstOrDefault(), nextTaskPosition)
                : nextTaskPosition;
            destination ??= binding.FallbackDestination;
            var script = doc.GetChildren(item).FirstOrDefault(child => doc.GetName(child.NameIndex) == "ActionScript");
            AddWorkObject(new QuestWorkObject(id, quest, first, last,
                GetIntAttr(doc, item, "prepareDuration"), locations.Distinct().ToArray())
            {
                SocialMotionId = GetIntAttr(doc, item, "socialMotionId"),
                VisualNpc = binding.VisualNpc,
                StartScriptId = (uint)Math.Max(0, GetIntAttr(doc, script, "start")),
                EndScriptId = (uint)Math.Max(0, GetIntAttr(doc, script, "end")),
                Destination = destination
            });
        }
    }

    // GF exports the visual NPC and teleport records separately from the work effect,
    // and strips server-only teleport coordinates from TeleportData.
    private static readonly Dictionary<int, (QuestNpc? VisualNpc, int TeleportId, QuestPosition? FallbackDestination)> WorkObjectBindings = new()
    {
        [81813] = (new(599, 202), 5990200, null),
        [81818] = (new(827, 241), 8270100, new QuestPosition(9828, 19551f, 8799f, -3265f))
    };

    private static QuestPosition? ResolveWorkTeleport(DataCenterDocument doc, DcElement teleport, QuestPosition? nextTaskPosition)
    {
        int zone = GetIntAttr(doc, teleport, "continentId");
        if (zone <= 0)
            return null;

        string[] fields = GetStringAttr(doc, teleport, "pos").Split(',');
        if (fields.Length == 3 && float.TryParse(fields[0], CultureInfo.InvariantCulture, out float x)
            && float.TryParse(fields[1], CultureInfo.InvariantCulture, out float y)
            && float.TryParse(fields[2], CultureInfo.InvariantCulture, out float z)
            && float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z))
            return new QuestPosition(zone, x, y, z);

        return nextTaskPosition?.ZoneId == zone ? nextTaskPosition : null;
    }

    private QuestPosition? ResolveWorkObjectDestination(int questId, int firstTaskId, int lastTaskId, List<QuestPosition> locations)
    {
        if (FindQuest(questId) is not { } quest || locations.Count == 0)
            return null;

        int sourceZone = locations[0].ZoneId;
        var workTask = quest.Tasks.FirstOrDefault(t => t.Id >= firstTaskId && t.Id <= lastTaskId && t.Kind == QuestTaskKind.WorkObject);
        if (workTask is null)
            return null;

        // 1. Check the next positioned task in the same quest (walking past intermediate event steps)
        int? cursor = workTask.NextId;
        for (int hops = 0; hops < 6 && cursor is { } nextId; hops++)
        {
            var nextTask = quest.FindTask(nextId);
            if (nextTask is null) break;
            if (nextTask.Position is { } pos && pos.ZoneId != sourceZone)
                return pos;
            if (nextTask.Kind != QuestTaskKind.Unsupported)
                break;
            cursor = nextTask.NextId;
        }

        // 2. If this WorkObject ends the quest, check auto-chained follow-up quests for a cross-zone start
        if (workTask.NextId is null)
        {
            foreach (var followUp in GetAutoChainedQuests(questId))
            {
                var firstPos = followUp.Tasks.Select(t => t.Position).FirstOrDefault(p => p is not null);
                if (firstPos is { } pos && pos.ZoneId != sourceZone)
                    return pos;
            }
        }

        return null;
    }

    private void ReadQuestCollections(DataCenterDocument doc)
    {
        var positions = ReadObjectPositions(doc, "StrSheet_CollectionLoc");
        foreach (var row in doc.GetSheets("Collections").SelectMany(doc.GetChildren))
        {
            int id = GetIntAttr(doc, row, "collectionId");
            if (doc.GetAttributes(row).Any(attribute => attribute.Name == "questCollection" && attribute.Value is true)
                && positions.TryGetValue(id, out var locations) && locations.Count > 0)
                _questCollections[id] = new QuestCollection(id, locations.Distinct().ToArray());
        }
    }

    private void ReadVillagerDialogues(DataCenterDocument doc)
    {
        foreach (var sheet in doc.GetSheets("VillagerDialog"))
        {
            int zone = GetIntAttr(doc, sheet, "huntingZoneId");
            int template = GetIntAttr(doc, sheet, "id");
            if (template <= 0)
                continue;

            var first = doc.GetChildren(sheet).FirstOrDefault(row => doc.GetName(row.NameIndex) == "Text"
                && GetIntAttr(doc, row, "id") == 1 && row.ChildCount > 0);
            if (first.NameIndex != 0)
                _villagerDialogues.TryAdd(new QuestNpc(zone, template), new VillagerDialogue(zone, template, 1));
        }
    }
}
