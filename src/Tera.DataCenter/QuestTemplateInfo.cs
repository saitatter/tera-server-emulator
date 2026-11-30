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
    DeliverWorkSample
}

public sealed record QuestObjective(QuestNpc[] Targets, int RequiredCount, int WorkObjectId = 0);

public sealed record QuestWorkObject(int TemplateId, int QuestId, int FirstTask, int LastTask, int PrepareMs, QuestPosition[] Locations)
{
    public int SocialMotionId { get; init; }
}

public sealed record QuestTaskInfo(int Id, int? NextId, QuestTaskKind Kind, QuestObjective[] Objectives, QuestPosition? Position)
{
    public string? SampleName { get; init; }

    [JsonIgnore] public int TargetCount => Objectives.Sum(objective => objective.RequiredCount);
}

public sealed record QuestTemplateInfo(int QuestId, QuestNpc? StartNpc, QuestTaskInfo[] Tasks)
{
    public string? Title { get; init; }
    public int RequiredQuestId { get; init; }
    public bool IsMission { get; init; }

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
        FinalTask is { Kind: QuestTaskKind.VisitNpc or QuestTaskKind.DeliverWorkSample } last
            ? last.Objectives[0].Targets[0] : StartNpc;
}
