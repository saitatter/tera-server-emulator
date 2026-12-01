// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Xml.Linq;
using Tera.DataCenter;

namespace Tera.Codegen;

internal static class WorldContentImporter
{
    public static void Import(string directory, GameDataCatalog catalog, string outputPath)
    {
        var defaults = WorldContent.LoadDefault();
        var phases = defaults.NpcPhases.ToDictionary(phase => phase.Npc);
        var npcShapes = new Dictionary<QuestNpc, int>();
        int incompatiblePhases = 0;
        foreach (string file in Directory.EnumerateFiles(directory, "NpcData_*.xml").Order(StringComparer.Ordinal))
        {
            if (!int.TryParse(Path.GetFileNameWithoutExtension(file).AsSpan("NpcData_".Length), out int zone))
                continue;
            foreach (var row in XDocument.Load(file).Root!.Elements("Template"))
            {
                var npc = new QuestNpc(zone, Int(row, "id"));
                int shape = Int(row, "shapeId");
                npcShapes.TryAdd(npc, shape);
                var appear = ReadPhasePoint(row, "appear");
                var hide = ReadPhasePoint(row, "hide");
                if (appear is null && hide is null)
                    continue;

                if (phases.ContainsKey(npc))
                    continue;
                bool hideAfterTask = appear is not null && appear == hide;
                if (shape <= 0 || !catalog.TryGetNpc(zone, npc.TemplateId, out var template) || template!.ShapeId != shape
                    || !MatchesQuest(appear, catalog) || !MatchesQuest(hide, catalog)
                    || !MatchesNpcUse(appear, hide, hideAfterTask, npc, catalog))
                {
                    incompatiblePhases++;
                    continue;
                }
                phases.Add(npc, new(npc, appear, hide, hideAfterTask, shape));
            }
        }

        var teleports = defaults.Teleports.ToDictionary(teleport => teleport.Id);
        var localTeleports = XDocument.Load(Path.Combine(directory, "TeleportData.xml")).Descendants("Teleport")
            .ToLookup(row => Int(row, "uniqueId"));
        var effects = defaults.WorkEffects.ToDictionary(effect => effect.TemplateId);
        var territories = new Dictionary<int, ILookup<int, XElement>>();
        var unmatchedWork = new List<int>();
        var remappedWork = new List<int>();
        var unsupportedWork = new List<int>();
        foreach (var row in XDocument.Load(Path.Combine(directory, "WorkObjectData.xml")).Descendants("WorkObject"))
        {
            int id = Int(row, "templateId");
            if (effects.ContainsKey(id) || catalog.FindWorkObject(id) is not { } work)
                continue;
            var groups = row.Elements("WorkGroup").ToArray();
            if (groups.Length == 0 || !groups.Any(group => group.Elements("Work").Any()))
                continue;
            if (work.QuestId != Int(row, "isForQuestId"))
            {
                unmatchedWork.Add(id);
                continue;
            }
            int first = Int(row, "firstTaskId"), last = Int(row, "lastTaskId");
            if (work.FirstTask != first || work.LastTask != last)
            {
                if (!MatchesRenumberedWorkWindow(directory, work, first, last, catalog))
                {
                    unmatchedWork.Add(id);
                    continue;
                }
                remappedWork.Add(id);
            }
            if (!TryReadEffect(work, groups, ReadSpawns, catalog, out var effect))
            {
                unsupportedWork.Add(id);
                continue;
            }
            if (effect.TeleportId > 0 && !teleports.ContainsKey(effect.TeleportId))
            {
                var destinations = localTeleports[effect.TeleportId].ToArray();
                if (destinations is not [var entry] || ReadTeleport(entry, catalog) is not { } destination)
                {
                    unmatchedWork.Add(id);
                    continue;
                }
                teleports.Add(destination.Id, destination);
            }
            effects.Add(id, effect);
        }

        var perceptions = ReadNpcPerceptions(directory, catalog, npcShapes, defaults);
        var result = defaults with
        {
            NpcPhases = phases.Values.OrderBy(phase => phase.Npc.HuntingZoneId).ThenBy(phase => phase.Npc.TemplateId).ToArray(),
            NpcPerceptions = perceptions,
            WorkEffects = effects.Values.OrderBy(effect => effect.TemplateId).ToArray(),
            Teleports = teleports.Values.OrderBy(teleport => teleport.Id).ToArray()
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        string temporaryPath = $"{outputPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = File.Create(temporaryPath))
                result.Write(stream);
            File.Move(temporaryPath, outputPath, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }

        Console.WriteLine($"Imported {phases.Count - defaults.NpcPhases.Length} NPC phases and {effects.Count - defaults.WorkEffects.Length} work effects.");
        Console.WriteLine($"Imported {perceptions.Length - defaults.NpcPerceptions.Length} coherent NPC perception profiles.");
        Console.WriteLine($"Skipped {incompatiblePhases} NPC phases with missing or incompatible GF references.");
        Console.WriteLine($"Incompatible work templates: {string.Join(", ", unmatchedWork.Distinct().Order())}");
        Console.WriteLine($"Remapped work windows: {string.Join(", ", remappedWork.Distinct().Order())}");
        Console.WriteLine($"Unsupported work effects: {string.Join(", ", unsupportedWork.Distinct().Order())}");

        WorkNpcSpawn[]? ReadSpawns(XElement row)
        {
            int zone = Int(row, "huntingZoneId");
            int id = Int(row, "territoryId");
            if (zone <= 0 || id <= 0 || !Float((string?)row.Attribute("distMin"), out float min)
                || !Float((string?)row.Attribute("distMax"), out float max) || min < 0f || max < min)
                return null;
            if (!territories.TryGetValue(zone, out var table))
            {
                string path = Path.Combine(directory, $"TerritoryData_{zone}.xml");
                if (!File.Exists(path))
                    return null;
                table = XDocument.Load(path).Descendants("Territory").ToLookup(entry => Int(entry, "id"));
                territories.Add(zone, table);
            }
            if (table[id].ToArray() is not [var territory])
                return null;
            var spawns = new List<WorkNpcSpawn>();
            foreach (var group in territory.Descendants("Npc").GroupBy(entry => Int(entry, "npcTemplateId")))
            {
                int count = group.Sum(entry => Int(entry, "spawnCount"));
                var npc = new QuestNpc(zone, group.Key);
                if (count is <= 0 or > 64 || !catalog.TryGetNpc(zone, group.Key, out var template)
                    || !npcShapes.TryGetValue(npc, out int shape) || template!.ShapeId != shape)
                    return null;
                spawns.Add(new(npc, count, min, max));
            }
            return spawns.Count > 0 ? spawns.ToArray() : null;
        }

    }

    private static NpcPerceptionContent[] ReadNpcPerceptions(string directory, GameDataCatalog catalog,
        IReadOnlyDictionary<QuestNpc, int> localShapes, WorldContent defaults)
    {
        var known = defaults.NpcPerceptions.Select(entry => entry.Npc).ToHashSet();
        var profiles = new Dictionary<QuestNpc, HashSet<NpcPerception>>();
        foreach (string file in Directory.EnumerateFiles(directory, "TerritoryData_*.xml"))
        {
            if (!int.TryParse(Path.GetFileNameWithoutExtension(file).AsSpan("TerritoryData_".Length), out int zone))
                continue;
            foreach (var row in XDocument.Load(file).Descendants("Npc"))
            {
                var npc = new QuestNpc(zone, Int(row, "npcTemplateId"));
                if (known.Contains(npc) || !catalog.TryGetNpc(zone, npc.TemplateId, out var template)
                    || template is not { IsVillager: false, ShapeId: > 0 }
                    || !localShapes.TryGetValue(npc, out int shape) || shape != template.ShapeId)
                    continue;
                if (!profiles.TryGetValue(npc, out var authored))
                    profiles.Add(npc, authored = []);
                authored.Add(new NpcPerception(Int(row, "alertRadius"), Int(row, "alertAngle"),
                    Int(row, "viewRadius"), Int(row, "viewAngle"),
                    string.Equals((string?)row.Attribute("isAggressiveMonster"), "true", StringComparison.OrdinalIgnoreCase),
                    Int(row, "returnDistance")));
            }
        }

        return defaults.NpcPerceptions.Concat(profiles.Where(pair => pair.Value.Count == 1)
            .Select(pair => new NpcPerceptionContent(pair.Key, pair.Value.Single(), localShapes[pair.Key]))
            .Where(entry => entry.Perception is { LeashRange: > 0f, AlertRadius: > 0f }
                || entry.Perception is { LeashRange: > 0f, Aggressive: true, ViewRadius: > 0f }))
            .OrderBy(entry => entry.Npc.HuntingZoneId).ThenBy(entry => entry.Npc.TemplateId).ToArray();
    }

    private static bool MatchesRenumberedWorkWindow(string directory, QuestWorkObject work, int localFirst, int localLast,
        GameDataCatalog catalog)
    {
        if (localFirst <= 0 || localLast - localFirst != work.LastTask - work.FirstTask
            || catalog.FindQuest(work.QuestId) is not { } quest)
            return false;
        var gfTasks = quest.Tasks.Where(task => task.Objectives.Any(goal => goal.WorkObjectId == work.TemplateId)).ToArray();
        if (gfTasks is not [var gfTask] || gfTask.Id < work.FirstTask || gfTask.Id > work.LastTask)
            return false;

        string path = Path.Combine(directory, "QuestData", $"{work.QuestId:D6}.quest");
        if (!File.Exists(path))
            return false;
        string objectId = work.TemplateId.ToString(CultureInfo.InvariantCulture);
        var localTasks = XDocument.Load(path).Descendants("Task")
            .Where(task => task.Descendants("오브젝트Id").Any(id => id.Value == objectId)).ToArray();
        return localTasks is [var localTask]
            && int.TryParse(localTask.Element("Header")?.Element("Id")?.Value, CultureInfo.InvariantCulture, out int localTaskId)
            && localTaskId >= localFirst && localTaskId <= localLast
            && localTaskId - localFirst == gfTask.Id - work.FirstTask;
    }

    private static bool TryReadEffect(QuestWorkObject work, XElement[] groups, Func<XElement, WorkNpcSpawn[]?> readSpawns,
        GameDataCatalog catalog, out WorkEffectContent effect)
    {
        effect = new(work.TemplateId, work.QuestId, work.FirstTask, work.LastTask);
        var items = new List<QuestItemAmount>();
        var outcomes = new List<WorkOutcome>();
        bool deterministic = groups.Length == 1 && Certain(groups[0]);
        foreach (var group in groups)
        {
            float probability = 1f;
            if (group.Attribute("prob") is { } weight && (!Float(weight.Value, out probability) || probability is <= 0f or > 1f))
                return false;
            var npcSpawns = new List<WorkNpcSpawn>();
            var abnormalities = new List<WorkAreaAbnormality>();
            foreach (var row in group.Elements("Work"))
            {
                if (!Certain(row))
                    return false;
                switch ((string?)row.Attribute("type"))
                {
                    case "teleport" when deterministic && effect.TeleportId == 0 && Int(row, "teleportId") is > 0 and var teleportId:
                        effect = effect with { TeleportId = teleportId, DepartureScriptId = (uint)Math.Max(0, Int(row, "pcDespawnScriptId")) };
                        break;
                    case "item" when deterministic && Int(row, "itemId") is > 0 and var itemId
                        && Int(row, "amountMin") is > 0 and var amount && amount == Int(row, "amountMax"):
                        items.Add(new((uint)itemId, (uint)amount));
                        break;
                    case "npc" when readSpawns(row) is { } spawns:
                        npcSpawns.AddRange(spawns);
                        break;
                    case "abnormality" when Int(row, "abnormalityId") is > 0 and var abnormalityId
                        && catalog.FindAbnormality((uint)abnormalityId) is not null
                        && Float((string?)row.Attribute("maxRadius"), out float radius) && radius > 0f:
                        abnormalities.Add(new((uint)abnormalityId, radius));
                        break;
                    default:
                        return false;
                }
            }
            if (npcSpawns.Count > 0 || abnormalities.Count > 0)
                outcomes.Add(new(probability) { Spawns = npcSpawns.ToArray(), Abnormalities = abnormalities.ToArray() });
        }
        if (outcomes.Sum(outcome => outcome.Probability) > 1.00001f)
            return false;
        effect = effect with { GrantItems = items.ToArray(), Outcomes = outcomes.ToArray() };
        return effect.TeleportId > 0 || items.Count > 0 || outcomes.Count > 0;
    }

    private static WorldTeleport? ReadTeleport(XElement row, GameDataCatalog catalog)
    {
        int id = Int(row, "uniqueId");
        int zone = Int(row, "continentId");
        if (zone <= 0 || (catalog.FindWorldTeleport(id) is { } native && native.ZoneId != zone))
            return null;
        var fields = ((string?)row.Attribute("pos") ?? "").Split(',');
        if (fields.Length != 3 || !Float(fields[0], out float x) || !Float(fields[1], out float y) || !Float(fields[2], out float z))
            return null;
        short? heading = Float((string?)row.Attribute("dir"), out float degrees)
            ? unchecked((short)(int)(degrees % 360 * (65536f / 360))) : null;
        return new(id, zone, new QuestPosition(zone, x, y, z), heading);
    }

    private static bool MatchesNpcUse(QuestPhasePoint? appear, QuestPhasePoint? hide, bool hideAfterTask,
        QuestNpc npc, GameDataCatalog catalog)
    {
        if (appear is { } start && catalog.FindQuest(start.QuestId) is { } appearQuest
            && (appearQuest.StartNpc == npc || appearQuest.Tasks.Any(task => task.Objectives.Any(goal => goal.Targets.Contains(npc))
                && (start.TaskId == 0 || task.Id < start.TaskId))))
            return false;
        if (hide is { TaskId: > 0 } end && catalog.FindQuest(end.QuestId) is { } hideQuest
            && hideQuest.Tasks.Any(task => task.Objectives.Any(goal => goal.Targets.Contains(npc))
                && (task.Id > end.TaskId || (task.Id == end.TaskId && !hideAfterTask))))
            return false;
        return true;
    }

    private static QuestPhasePoint? ReadPhasePoint(XElement row, string prefix) =>
        Int(row, $"{prefix}QuestId") is > 0 and var quest ? new(quest, Int(row, $"{prefix}QuestTaskId")) : null;

    private static bool MatchesQuest(QuestPhasePoint? point, GameDataCatalog catalog) =>
        point is null || catalog.FindQuest(point.QuestId) is { } quest
            && (point.TaskId == 0 || quest.FindTask(point.TaskId) is not null);

    private static bool Certain(XElement row) => row.Attribute("prob") is null
        || Float((string?)row.Attribute("prob"), out float probability) && probability == 1f;

    private static int Int(XElement row, string attr) =>
        int.TryParse((string?)row.Attribute(attr), CultureInfo.InvariantCulture, out int value) ? value : 0;

    private static bool Float(string? text, out float value) =>
        float.TryParse(text, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);
}
