// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;

namespace Tera.DataCenter;

internal sealed class QuestTemplateReader(DataCenterDocument document)
{
    public IEnumerable<QuestTemplateInfo> ReadQuests()
    {
        foreach (var sheet in document.GetSheets("Quest"))
        {
            int? questId = ReadInt(sheet, "id");
            if (questId is null or <= 0)
                continue;

            var startConditions = Child(Child(sheet, "Header"), "발생조건");
            var startNpc = ReadNpc(Child(startConditions, "NPC대화"));
            var tasks = document.GetChildren(Child(sheet, "Tasks"))
                .Where(node => Name(node) == "Task")
                .Select(ReadTask)
                .Where(task => task.Id > 0)
                .OrderBy(task => task.Id)
                .ToArray();
            yield return new QuestTemplateInfo(questId.Value, startNpc, tasks);
        }
    }

    private QuestTaskInfo ReadTask(DcElement task)
    {
        var header = Child(task, "Header");
        var body = Child(task, "Body");
        int taskId = ReadInt(task, "id") ?? 0;
        string next = Value(Child(header, "다음Task"));
        int? nextId = next.Length == 0 || next == "0" ? null : int.TryParse(next, out int parsed) && parsed > 0 ? parsed : -1;
        var location = ReadPosition(header);

        string taskName = Value(Child(header, "이름"));
        var objectives = HasProgressConditions(body) ? [] : taskName switch
        {
            "사냥Task" => ReadKillObjectives(body),
            "그룹사냥Task" => ReadGroupKillObjectives(body),
            "방문Task" => ReadVisitObjective(body),
            _ => []
        };
        QuestTaskKind kind = objectives.Length == 0 ? QuestTaskKind.Unsupported
            : taskName == "방문Task" ? QuestTaskKind.VisitNpc : QuestTaskKind.Kill;
        return new QuestTaskInfo(taskId, nextId, kind, objectives, location);
    }

    private bool HasProgressConditions(DcElement body) =>
        document.GetChildren(Child(body, "진행조건")).Any(node =>
            node.ChildCount > 0 || (Value(node).Length > 0 && !(Name(node) == "제한시간" && Value(node) == "0,0")));

    private QuestObjective[] ReadKillObjectives(DcElement body) =>
        ReadObjectives(Child(body, "몬스터지정"), node =>
            ReadNpc(Child(node, "몬스터Id")) is { } npc && ReadInt(Child(node, "사냥마리수")) is > 0 and var count
                ? new QuestObjective([npc], count) : null);

    private QuestObjective[] ReadGroupKillObjectives(DcElement body) =>
        ReadObjectives(Child(body, "몬스터그룹"), node =>
        {
            var targets = document.GetChildren(Child(node, "몬스터지정"))
                .Select(entry => ReadNpc(Child(entry, "몬스터Id"))).ToArray();
            return targets.Length > 0 && targets.All(target => target.HasValue)
                && ReadInt(Child(node, "사냥마리수")) is > 0 and var count
                ? new QuestObjective(targets.Select(target => target!.Value).Distinct().ToArray(), count) : null;
        });

    private QuestObjective[] ReadVisitObjective(DcElement body)
    {
        var groups = document.GetChildren(Child(body, "방문그룹")).ToArray();
        return groups.Length == 1 && groups[0].ChildCount == 1 && ReadNpc(Child(groups[0], "NPCId")) is { } npc
            ? [new QuestObjective([npc], 1)] : [];
    }

    private QuestObjective[] ReadObjectives(DcElement container, Func<DcElement, QuestObjective?> read)
    {
        var entries = document.GetChildren(container).Select(read).ToArray();
        return entries.Any(entry => entry is null) ? [] : entries.Select(entry => entry!).ToArray();
    }

    private QuestPosition? ReadPosition(DcElement header)
    {
        int? zone = ReadInt(Child(header, "ContinentId"));
        string[] position = Value(Child(header, "Pos")).Split(',');
        return zone is > 0 && position.Length == 3
            && TryReadCoordinate(position[0], out float x) && TryReadCoordinate(position[1], out float y)
            && TryReadCoordinate(position[2], out float z)
            ? new QuestPosition(zone.Value, x, y, z) : null;
    }

    private static bool TryReadCoordinate(string value, out float result) =>
        float.TryParse(value, CultureInfo.InvariantCulture, out result) && float.IsFinite(result);

    private QuestNpc? ReadNpc(DcElement node)
    {
        string[] pair = Value(node).Split(',');
        return pair.Length == 2 && int.TryParse(pair[0], out int zone) && zone > 0
            && int.TryParse(pair[1], out int template) && template > 0
            ? new QuestNpc(zone, template) : null;
    }

    private DcElement Child(DcElement node, string name) => document.GetChildren(node).FirstOrDefault(child => Name(child) == name);

    private string Name(DcElement node) => document.GetName(node.NameIndex);

    private int? ReadInt(DcElement node, string attribute = "__value__") =>
        int.TryParse(Value(node, attribute), NumberStyles.Integer, CultureInfo.InvariantCulture, out int result) ? result : null;

    private string Value(DcElement node, string attribute = "__value__") =>
        document.GetAttributes(node).FirstOrDefault(attr => attr.Name == attribute).Value?.ToString() ?? "";
}
