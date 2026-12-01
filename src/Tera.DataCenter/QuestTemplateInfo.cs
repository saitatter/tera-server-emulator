// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;

namespace Tera.DataCenter;

public readonly record struct QuestNpc(int HuntingZoneId, int TemplateId);

public readonly record struct QuestPosition(int ZoneId, float X, float Y, float Z);

public enum QuestTaskKind
{
    Unsupported,
    VisitNpc,
    Kill,
    WorkObject,
    DeliverWorkSample,
    Gather,
    UseItem,
    DeliverItem,
    ReachArea
}

public sealed record QuestObjective(QuestNpc[] Targets, int RequiredCount, int WorkObjectId = 0,
    int CollectionId = 0, uint ItemId = 0, int TerritoryId = 0);

public sealed record QuestCollection(int TemplateId, QuestPosition[] Locations);

public readonly record struct QuestItemAmount(uint ItemId, uint Amount);

public readonly record struct VillagerDialogue(int HuntingZoneId, int TemplateId, int TextId);

public sealed record QuestArea(int ZoneId, int TerritoryId, QuestPosition[] Fence, float MinZ, float MaxZ)
{
    public bool Contains(int zoneId, float x, float y, float z)
    {
        if (zoneId != ZoneId || z < MinZ || z > MaxZ || Fence.Length < 3)
            return false;

        bool inside = false;
        var previous = Fence[^1];
        foreach (var vertex in Fence)
        {
            if ((vertex.Y > y) != (previous.Y > y)
                && x < (previous.X - vertex.X) * (y - vertex.Y) / (previous.Y - vertex.Y) + vertex.X)
                inside = !inside;
            previous = vertex;
        }
        return inside;
    }
}

public sealed record QuestWorkObject(int TemplateId, int QuestId, int FirstTask, int LastTask, int PrepareMs, QuestPosition[] Locations)
{
    public int SocialMotionId { get; init; }
    public QuestPosition? Destination { get; init; }
}

public sealed record QuestTaskInfo(int Id, int? NextId, QuestTaskKind Kind, QuestObjective[] Objectives, QuestPosition? Position)
{
    public string? SampleName { get; init; }
    public int DialogTextId { get; init; }
    public QuestArea? Area { get; init; }
    public QuestItemAmount[] ConsumedItems { get; init; } = [];
    public QuestItemAmount[] GrantedItems { get; init; } = [];
    public QuestItemAmount[] RestoredItems { get; init; } = [];

    [JsonIgnore] public int TargetCount => Objectives.Sum(objective => objective.RequiredCount);
}

public sealed record QuestTemplateInfo(int QuestId, QuestNpc? StartNpc, QuestTaskInfo[] Tasks)
{
    public string? Title { get; init; }
    public int RequiredQuestId { get; init; }
    public bool IsMission { get; init; }
    public int OfferTextId { get; init; }

    public QuestTaskInfo? FindTask(int taskId) => Array.Find(Tasks, task => task.Id == taskId);

    [JsonIgnore]
    public QuestTaskInfo? FinalTask
    {
        get
        {
            var step = Tasks.FirstOrDefault();
            while (step?.NextId is { } next && next > step.Id)
                step = FindTask(next);
            return step is { NextId: null } ? step : null;
        }
    }

    [JsonIgnore]
    public QuestNpc? TurnInNpc =>
        FinalTask is { Kind: QuestTaskKind.VisitNpc or QuestTaskKind.DeliverWorkSample or QuestTaskKind.DeliverItem } last
            ? last.Objectives[0].Targets[0] : StartNpc;
}
