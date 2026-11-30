// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;

namespace Tera.DataCenter;

internal sealed class QuestTemplateReader(DataCenterDocument document)
{
    private readonly Dictionary<int, string> _strings = ReadStrings(document);

    private static Dictionary<int, string> ReadStrings(DataCenterDocument doc)
    {
        var strings = new Dictionary<int, string>();
        foreach (var row in doc.GetSheets("StrSheet_Quest").SelectMany(doc.GetChildren))
        {
            var attributes = doc.GetAttributes(row).ToArray();
            if (int.TryParse(attributes.FirstOrDefault(attr => attr.Name == "id").Value?.ToString(), out int id)
                && attributes.FirstOrDefault(attr => attr.Name == "string").Value is string text)
                strings.TryAdd(id, text);
        }
        return strings;
    }

    public IEnumerable<QuestTemplateInfo> ReadQuests()
    {
        foreach (var sheet in document.GetSheets("Quest"))
        {
            int? questId = ReadInt(sheet, "id");
            if (questId is null or <= 0)
                continue;

            var header = Child(sheet, "Header");
            var startConditions = Child(header, "발생조건");
            var startNpc = ReadNpc(Child(startConditions, "NPC대화"));
            var tasks = document.GetChildren(Child(sheet, "Tasks"))
                .Where(node => Name(node) == "Task")
                .Select(ReadTask)
                .Where(task => task.Id > 0)
                .OrderBy(task => task.Id)
                .ToArray();
            for (int i = 0; i < tasks.Length; i++)
            {
                var delivery = tasks[i];
                if (delivery.Kind == QuestTaskKind.DeliverWorkSample && !tasks.Any(task =>
                    task.Kind == QuestTaskKind.WorkObject && task.TargetCount == 1 && task.NextId == delivery.Id))
                    tasks[i] = delivery with { Kind = QuestTaskKind.Unsupported, Objectives = [] };
            }
            yield return new QuestTemplateInfo(questId.Value, startNpc, tasks)
            {
                Title = ReadQuestString(Child(header, "Quest제목")),
                RequiredQuestId = ReadPrerequisite(Child(header, "수행조건")),
                IsMission = Value(Child(header, "퀘스트종류")) == "미션"
            };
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
            "오브젝트동작Task" => ReadObjectives(Child(body, "오브젝트지정"), node =>
                ReadInt(Child(node, "오브젝트Id")) is > 0 and var objectId
                && ReadInt(Child(node, "동작횟수")) is > 0 and var count
                    ? new QuestObjective([], count, objectId) : null),
            "찔러준아이템전달Task" => ReadNpc(Child(body, "대상NPC지정")) is { } target
                && ReadInt(Child(body, "전달수량")) == 1 ? [new QuestObjective([target], 1)] : [],
            _ => []
        };
        QuestTaskKind kind = objectives.Length == 0 ? QuestTaskKind.Unsupported : taskName switch
        {
            "방문Task" => QuestTaskKind.VisitNpc,
            "오브젝트동작Task" => QuestTaskKind.WorkObject,
            "찔러준아이템전달Task" => QuestTaskKind.DeliverWorkSample,
            _ => QuestTaskKind.Kill
        };
        return new QuestTaskInfo(taskId, nextId, kind, objectives, location)
        {
            SampleName = kind == QuestTaskKind.DeliverWorkSample ? ReadQuestString(Child(body, "Flag아이템이름")) : null
        };
    }

    private string? ReadQuestString(DcElement node)
    {
        const string prefix = "@quest:";
        string reference = Value(node);
        return reference.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(reference.AsSpan(prefix.Length), out int id) ? _strings.GetValueOrDefault(id) : null;
    }

    private int ReadPrerequisite(DcElement conditions)
    {
        var entries = document.GetChildren(Child(conditions, "선행퀘스트")).ToArray();
        if (entries.Length != 1)
            return 0;

        string[] pair = Value(Child(entries[0], "퀘스트Id")).Split(',');
        return pair.Length == 2 && int.TryParse(pair[0], out int group) && group is > 0 and <= 9_999
            && int.TryParse(pair[1], out int index) && index is > 0 and <= 99 ? group * 100 + index : 0;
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
