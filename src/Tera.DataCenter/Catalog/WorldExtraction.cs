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
        foreach (var row in doc.GetSheets("TeleportData").SelectMany(doc.GetChildren).SelectMany(doc.GetChildren))
        {
            int id = GetIntAttr(doc, row, "uniqueId");
            int zone = GetIntAttr(doc, row, "continentId");
            if (id > 0 && zone > 0)
                _teleports.TryAdd(id, new WorldTeleport(id, zone, ParseTeleportPosition(zone, GetStringAttr(doc, row, "pos")),
                    ParseTeleportHeading(GetStringAttr(doc, row, "dir"))));
        }

        foreach (var item in doc.GetSheets("WorkObjectData").SelectMany(doc.GetChildren))
        {
            int id = GetIntAttr(doc, item, "templateId");
            int quest = GetIntAttr(doc, item, "isForQuestId");
            if (quest <= 0 || !positions.TryGetValue(id, out var locations) || locations.Count == 0)
                continue;

            var children = doc.GetChildren(item).ToArray();
            var groups = children.Where(child => doc.GetName(child.NameIndex) == "WorkGroup").ToArray();
            var effects = groups is [var group] && GetFloatAttr(doc, group, "prob", 1f) == 1f
                ? doc.GetChildren(group).Where(row => GetFloatAttr(doc, row, "prob", 1f) == 1f).ToArray() : [];
            var teleport = effects.FirstOrDefault(effect => GetStringAttr(doc, effect, "type") == "teleport");
            var script = children.FirstOrDefault(child => doc.GetName(child.NameIndex) == "ActionScript");
            _workObjects[id] = new QuestWorkObject(id, quest, GetIntAttr(doc, item, "firstTaskId"),
                GetIntAttr(doc, item, "lastTaskId"), GetIntAttr(doc, item, "prepareDuration"), locations.Distinct().ToArray())
            {
                SocialMotionId = GetIntAttr(doc, item, "socialMotionId"),
                StartScriptId = (uint)Math.Max(0, GetIntAttr(doc, script, "start")),
                EndScriptId = (uint)Math.Max(0, GetIntAttr(doc, script, "end")),
                TeleportId = GetIntAttr(doc, teleport, "teleportId"),
                DepartureScriptId = (uint)Math.Max(0, GetIntAttr(doc, teleport, "pcDespawnScriptId")),
                GrantItems = effects.Where(effect => GetStringAttr(doc, effect, "type") == "item")
                    .Select(effect => (Id: GetIntAttr(doc, effect, "itemId"), Min: GetIntAttr(doc, effect, "amountMin"),
                        Max: GetIntAttr(doc, effect, "amountMax")))
                    .Where(item => item.Id > 0 && item.Min > 0 && item.Min == item.Max)
                    .Select(item => new QuestItemAmount((uint)item.Id, (uint)item.Min)).ToArray()
            };
        }
        ResolveWorkObjectTeleports();
    }

    private static QuestPosition? ParseTeleportPosition(int zone, string text)
    {
        string[] fields = text.Split(',');
        if (fields.Length != 3 || !float.TryParse(fields[0], CultureInfo.InvariantCulture, out float x)
            || !float.TryParse(fields[1], CultureInfo.InvariantCulture, out float y)
            || !float.TryParse(fields[2], CultureInfo.InvariantCulture, out float z)
            || !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
            return null;
        return new QuestPosition(zone, x, y, z);
    }

    private static short? ParseTeleportHeading(string text) =>
        float.TryParse(text, CultureInfo.InvariantCulture, out float degrees) && float.IsFinite(degrees)
            ? unchecked((short)(int)(degrees % 360 * (65536f / 360))) : null;

    private QuestPosition? ResolveWorkTeleportFromQuest(QuestWorkObject work, int destinationZone)
    {
        if (FindQuest(work.QuestId) is not { } quest)
            return null;
        var task = quest.Tasks.FirstOrDefault(t => t.Kind == QuestTaskKind.WorkObject
            && t.Id >= work.FirstTask && t.Id <= work.LastTask
            && t.Objectives.Any(objective => objective.WorkObjectId == work.TemplateId));
        while (task?.NextId is { } next && next > task.Id)
        {
            task = quest.FindTask(next);
            if (task?.Position is { } pos)
                return pos.ZoneId == destinationZone ? pos : null;
            if (task?.Kind != QuestTaskKind.Unsupported)
                break;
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
