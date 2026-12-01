// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tera.DataCenter;

public sealed record QuestPhasePoint(int QuestId, int TaskId = 0);

public sealed record NpcPhaseContent(QuestNpc Npc, QuestPhasePoint? Appear = null, QuestPhasePoint? Hide = null,
    bool HideAfterTask = false, int ShapeId = 0);

public sealed record WorkEffectContent(int TemplateId, int QuestId, int FirstTask, int LastTask)
{
    public int TeleportId { get; init; }
    public uint DepartureScriptId { get; init; }
    public QuestItemAmount[] GrantItems { get; init; } = [];
    public WorkOutcome[] Outcomes { get; init; } = [];
}

public sealed record WorkVisualContent(int TemplateId, QuestNpc Npc);

public sealed record WorldTeleport(int Id, int ZoneId, QuestPosition? Destination, short? Heading = null);

public sealed record NpcPerception(float AlertRadius, float AlertAngle, float ViewRadius, float ViewAngle, bool Aggressive,
    float LeashRange);

public sealed record NpcPerceptionContent(QuestNpc Npc, NpcPerception Perception, int ShapeId = 0);

public sealed record QuestStageContent(int TaskId)
{
    public QuestArea? Area { get; init; }
    public QuestPosition? Position { get; init; }
    public uint MovieId { get; init; }
    public QuestPosition? Destination { get; init; }
    public short? ArrivalHeading { get; init; }
    public QuestEncounterSpawn[] EncounterSpawns { get; init; } = [];
}

public sealed record InstanceQuestContent(int QuestId, int RequiredQuestId, QuestPosition Entrance, QuestArea StartArea,
    QuestStageContent[] Stages);

public sealed record WorldContent
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        WriteIndented = true
    };

    public NpcPhaseContent[] NpcPhases { get; init; } = [];
    public NpcSpawnPoint[] NpcPlacements { get; init; } = [];
    public WorkEffectContent[] WorkEffects { get; init; } = [];
    public WorkVisualContent[] WorkVisuals { get; init; } = [];
    public WorldTeleport[] Teleports { get; init; } = [];
    public InstanceQuestContent[] InstanceQuests { get; init; } = [];
    public NpcPerceptionContent[] NpcPerceptions { get; init; } = [];

    public static WorldContent Load(string path)
    {
        using var file = File.OpenRead(path);
        return Read(file);
    }

    public static WorldContent LoadDefault()
    {
        using var file = typeof(WorldContent).Assembly.GetManifestResourceStream("Tera.WorldContent.json")
            ?? throw new InvalidOperationException("The default world content resource is missing.");
        return Read(file);
    }

    public void Write(Stream stream) => JsonSerializer.Serialize(stream, this, JsonOptions);

    private static WorldContent Read(Stream stream) =>
        JsonSerializer.Deserialize<WorldContent>(stream, JsonOptions)
        ?? throw new InvalidDataException("World content must be a JSON object.");
}

public sealed partial class GameDataCatalog
{
    public WorldTeleport? FindWorldTeleport(int id) => _teleports.GetValueOrDefault(id);
    public IEnumerable<int> GetSoloInstanceZones() => _questsById.Values
        .Where(quest => quest.InstanceEntrance.HasValue).Select(quest => quest.InstanceEntrance!.Value.ZoneId).Distinct();

    /// <summary>Fills gaps in a freshly loaded catalog before gameplay initializes.</summary>
    public void ApplyWorldContent(WorldContent content)
    {
        foreach (var entry in content.InstanceQuests)
            ApplyInstanceQuest(entry);

        foreach (var entry in content.NpcPerceptions)
        {
            var key = (entry.Npc.HuntingZoneId, entry.Npc.TemplateId);
            if (_npcs.TryGetValue(key, out var npc) && (entry.ShapeId == 0 || npc.ShapeId == entry.ShapeId))
                _npcs[key] = npc with { Perception = npc.Perception ?? entry.Perception };
        }

        foreach (var phase in content.NpcPhases)
        {
            var key = (phase.Npc.HuntingZoneId, phase.Npc.TemplateId);
            if (!_npcs.TryGetValue(key, out var npc) || (phase.ShapeId > 0 && npc.ShapeId != phase.ShapeId))
                continue;

            _npcs[key] = npc with
            {
                AppearQuestId = npc.AppearQuestId != 0 ? npc.AppearQuestId : phase.Appear?.QuestId ?? 0,
                AppearQuestTaskId = npc.AppearQuestId != 0 ? npc.AppearQuestTaskId : phase.Appear?.TaskId ?? 0,
                HideQuestId = npc.HideQuestId != 0 ? npc.HideQuestId : phase.Hide?.QuestId ?? 0,
                HideQuestTaskId = npc.HideQuestId != 0 ? npc.HideQuestTaskId : phase.Hide?.TaskId ?? 0,
                HideAtTaskStart = npc.HideQuestId != 0 ? npc.HideAtTaskStart : !phase.HideAfterTask
            };
        }

        foreach (var placements in content.NpcPlacements.GroupBy(spawn => (spawn.ContinentId, new QuestNpc(spawn.HuntingZoneId, spawn.TemplateId))))
        {
            var (zone, npc) = placements.Key;
            if (!_npcs.ContainsKey((npc.HuntingZoneId, npc.TemplateId)) || GetSpawnsForNpc(npc).Any(spawn => spawn.ContinentId == zone))
                continue;
            if (_ambientNpcsByZone.TryGetValue(zone, out var ambient))
                ambient.RemoveAll(placement => placement.Spawn.HuntingZoneId == npc.HuntingZoneId
                    && placement.Spawn.TemplateId == npc.TemplateId);
            foreach (var placement in placements.Distinct())
                AddSpawn(placement);
        }

        foreach (var teleport in content.Teleports)
        {
            if (teleport.Destination is { } position && position.ZoneId != teleport.ZoneId)
                throw new InvalidDataException($"Teleport {teleport.Id} has a destination in a different zone.");
            var native = FindWorldTeleport(teleport.Id);
            if (native is null)
                _teleports.Add(teleport.Id, teleport);
            else if (native.ZoneId == teleport.ZoneId)
                _teleports[teleport.Id] = native with
                {
                    Destination = native.Destination ?? teleport.Destination,
                    Heading = native.Heading ?? teleport.Heading
                };
        }

        foreach (var effect in content.WorkEffects)
        {
            if (FindWorkObject(effect.TemplateId) is not { } work || work.QuestId != effect.QuestId
                || work.FirstTask != effect.FirstTask || work.LastTask != effect.LastTask
                || (work.TeleportId != 0 && work.TeleportId != effect.TeleportId))
                continue;

            _workObjects[work.TemplateId] = work with
            {
                TeleportId = effect.TeleportId,
                DepartureScriptId = work.DepartureScriptId != 0 ? work.DepartureScriptId : effect.DepartureScriptId,
                GrantItems = work.GrantItems.Length > 0 ? work.GrantItems : effect.GrantItems,
                Outcomes = work.Outcomes.Length > 0 ? work.Outcomes : effect.Outcomes
            };
        }

        foreach (var visual in content.WorkVisuals)
        {
            if (FindWorkObject(visual.TemplateId) is { VisualNpc: null } work
                && _npcs.ContainsKey((visual.Npc.HuntingZoneId, visual.Npc.TemplateId)))
                _workObjects[work.TemplateId] = work with { VisualNpc = visual.Npc };
        }

        ResolveWorkObjectTeleports();
    }

    private void ApplyInstanceQuest(InstanceQuestContent content)
    {
        if (FindQuest(content.QuestId) is not { StartNpc: null, StartArea: null } quest
            || quest.RequiredQuestId != content.RequiredQuestId || quest.Tasks.Length == 0
            || !content.StartArea.Contains(content.Entrance.ZoneId, content.Entrance.X, content.Entrance.Y, content.Entrance.Z))
            return;

        var stages = content.Stages.ToDictionary(stage => stage.TaskId);
        var tasks = quest.Tasks.Select(task =>
        {
            if (!stages.TryGetValue(task.Id, out var stage))
                return task;
            if (task.EncounterSpawns.Length == 0 && stage.EncounterSpawns.Length > 0)
                task = task with { EncounterSpawns = stage.EncounterSpawns };
            if (task.Kind != QuestTaskKind.Unsupported)
                return task;
            if (stage.Area is { } area)
                return task with
                {
                    Kind = QuestTaskKind.ReachArea, Area = area, Position = stage.Position,
                    Objectives = [new([], 1, TerritoryId: area.TerritoryId)]
                };
            if (stage.MovieId != 0)
                return task with { Kind = QuestTaskKind.Movie, MovieId = stage.MovieId };
            if (stage.Destination is { } destination)
                return task with { Kind = QuestTaskKind.Teleport, Destination = destination, ArrivalHeading = stage.ArrivalHeading };
            return task;
        }).ToArray();
        AddQuest(quest with { StartArea = content.StartArea, InstanceEntrance = content.Entrance, Tasks = tasks });
    }

    private void ResolveWorkObjectTeleports()
    {
        foreach (var work in _workObjects.Values.ToArray())
        {
            if (FindWorldTeleport(work.TeleportId) is not { } teleport)
                continue;
            var destination = teleport.Destination
                ?? ResolveWorkTeleportFromQuest(work, teleport.ZoneId);
            _workObjects[work.TemplateId] = work with
            {
                Destination = destination ?? work.Destination,
                TeleportHeading = teleport.Heading ?? work.TeleportHeading
            };
        }
    }
}
