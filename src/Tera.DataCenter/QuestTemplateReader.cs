// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;

namespace Tera.DataCenter;

internal sealed class QuestTemplateReader(DataCenterDocument document)
{
    private readonly Dictionary<int, string> _strings = ReadStrings(document);
    private readonly ILookup<(int Zone, int Id), DcElement> _dialogs = document.GetSheets("QuestDialog")
        .ToLookup(sheet => (AttributeInt(document, sheet, "huntingZoneId"), AttributeInt(document, sheet, "id")));
    private readonly ILookup<int, DcElement> _compensation = document.GetSheets("QuestCompensationData")
        .SelectMany(document.GetChildren).ToLookup(row => AttributeInt(document, row, "questId"));

    private static int AttributeInt(DataCenterDocument doc, DcElement element, string name) =>
        int.TryParse(doc.GetAttributes(element).FirstOrDefault(attr => attr.Name == name).Value?.ToString(), out int value)
            ? value : 0;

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
            var dialogue = _dialogs[(questId.Value / 100, questId.Value % 100)]
                .SelectMany(document.GetChildren).Where(row => Name(row) == "Text" && Child(row, "Page").NameIndex != 0)
                .ToArray();
            var tasks = document.GetChildren(Child(sheet, "Tasks"))
                .Where(node => Name(node) == "Task")
                .Select(task => ReadTask(task, questId.Value))
                .Where(task => task.Id > 0)
                .OrderBy(task => task.Id)
                .ToArray();
            if (questId == 59902)
                AddStickyGrassItemActions(tasks);

            var usedDialogue = new HashSet<int>();
            for (int i = 0; i < tasks.Length; i++)
            {
                var delivery = tasks[i];
                if (delivery.Kind == QuestTaskKind.DeliverWorkSample && !tasks.Any(task =>
                    task.Kind == QuestTaskKind.WorkObject && task.TargetCount == 1 && task.NextId == delivery.Id))
                    tasks[i] = delivery with { Kind = QuestTaskKind.Unsupported, Objectives = [] };

                if (tasks[i].Objectives.SelectMany(goal => goal.Targets).FirstOrDefault() is { TemplateId: > 0 } speaker)
                {
                    var text = dialogue.Where(row => ReadInt(row, "huntingZoneId") == speaker.HuntingZoneId
                        && ReadInt(row, "villagerId") == speaker.TemplateId && ReadInt(row, "id") > 1)
                        .OrderBy(row => usedDialogue.Contains(ReadInt(row, "id") ?? 0))
                        .ThenByDescending(row => ReadInt(row, "prevId") > 0).ThenBy(row => ReadInt(row, "id"))
                        .FirstOrDefault();
                    int textId = ReadInt(text, "id") ?? 0;
                    tasks[i] = tasks[i] with { DialogTextId = textId };
                    usedDialogue.Add(textId);
                }
            }
            yield return new QuestTemplateInfo(questId.Value, startNpc, tasks)
            {
                Title = ReadQuestString(Child(header, "Quest제목")),
                RequiredQuestId = ReadPrerequisite(Child(header, "수행조건")),
                IsMission = Value(Child(header, "퀘스트종류")) == "미션",
                OfferTextId = dialogue.Any(row => ReadInt(row, "id") == 1) ? 1 : 0,
                Rewards = _compensation[questId.Value].SelectMany(document.GetChildren)
                    .Where(node => Name(node) == "Compensation").Select(ReadReward).ToArray(),
                RequiresExplicitStart = document.GetChildren(startConditions)
                    .Any(node => Name(node) != "NPC대화" && (node.ChildCount > 0 || Value(node).Length > 0))
            };
        }
    }

    private QuestTaskInfo ReadTask(DcElement task, int questId)
    {
        var header = Child(task, "Header");
        var body = Child(task, "Body");
        int taskId = ReadInt(task, "id") ?? 0;
        string next = Value(Child(header, "다음Task"));
        int? nextId = next.Length == 0 || next == "0" ? null : int.TryParse(next, out int parsed) && parsed > 0 ? parsed : -1;
        var location = ReadPosition(header);

        string taskName = Value(Child(header, "이름"));
        bool killTask = taskName is "사냥Task" or "그룹사냥Task";
        var area = questId == 59904 && taskId == 3 && taskName == "PC이동Task"
            && location is { ZoneId: 9827 } ? ReadTutorialArea(body, location.Value.ZoneId) : null;
        var objectives = HasProgressConditions(body, killTask) ? [] : taskName switch
        {
            "사냥Task" => ReadKillObjectives(body),
            "그룹사냥Task" => ReadGroupKillObjectives(body),
            "방문Task" => ReadVisitObjective(body),
            "오브젝트동작Task" => ReadObjectives(Child(body, "오브젝트지정"), node =>
                ReadInt(Child(node, "오브젝트Id")) is > 0 and var objectId
                && ReadInt(Child(node, "동작횟수")) is > 0 and var count
                    ? new QuestObjective([], count, objectId) : null),
            "채집완료Task" => ReadGatherObjective(body),
            "아이템사용Task" => ReadItemObjective(body, target: null),
            "아이템전달Task" => ReadNpc(Child(body, "대상NPC지정")) is { } recipient
                ? ReadItemObjective(body, recipient) : [],
            "PC이동Task" when area is not null => [new QuestObjective([], 1, TerritoryId: area.TerritoryId)],
            "찔러준아이템전달Task" => ReadNpc(Child(body, "대상NPC지정")) is { } target
                && ReadInt(Child(body, "전달수량")) == 1 ? [new QuestObjective([target], 1)] : [],
            _ => []
        };
        QuestTaskKind kind = objectives.Length == 0 ? QuestTaskKind.Unsupported : taskName switch
        {
            "방문Task" => QuestTaskKind.VisitNpc,
            "오브젝트동작Task" => QuestTaskKind.WorkObject,
            "채집완료Task" => QuestTaskKind.Gather,
            "PC이동Task" => QuestTaskKind.ReachArea,
            "찔러준아이템전달Task" => QuestTaskKind.DeliverWorkSample,
            _ => QuestTaskKind.Kill
        };
        if (taskName is "아이템사용Task" or "아이템전달Task")
            kind = QuestTaskKind.Unsupported;

        return new QuestTaskInfo(taskId, nextId, kind, objectives, location)
        {
            SampleName = kind == QuestTaskKind.DeliverWorkSample ? ReadQuestString(Child(body, "Flag아이템이름")) : null,
            RewardGroup = ReadInt(Child(body, "보상")) ?? 0,
            Area = area,
            GrantedItems = kind == QuestTaskKind.Gather ? [new QuestItemAmount(objectives[0].ItemId, 1)] : [],
            CompleteAbnormalityId = (uint)Math.Max(0, ReadInt(Child(body, "완료시이상상태적용")) ?? 0)
        };
    }

    private QuestReward? ReadReward(DcElement compensation)
    {
        var reward = document.GetChildren(compensation)
            .FirstOrDefault(node => Name(node) == "CompensationType" && Value(node, "type") == "normal");
        if (reward.NameIndex == 0)
            return null;
        var items = new List<QuestRewardItem>();
        string itemBag = Value(reward, "itemBag");
        bool selectable = itemBag.Equals("selectable", StringComparison.OrdinalIgnoreCase);
        foreach (var node in document.GetChildren(reward).Where(node => Name(node) == "Item"))
        {
            var item = ReadItemAmount(node, "templateId", "quantity");
            if (item.ItemId == 0)
                continue;
            string className = Value(node, "class").Trim();
            if (className.Length == 0
                || className.Equals("all", StringComparison.OrdinalIgnoreCase)
                || className.Equals("common", StringComparison.OrdinalIgnoreCase))
            {
                items.Add(new(item.ItemId, item.Amount));
                if (selectable)
                    break;
            }
            else if (GameDataCatalog.TryParseClassId(className, out int classId))
            {
                items.Add(new(item.ItemId, item.Amount, classId));
            }
        }
        long exp = long.TryParse(Value(reward, "exp"), out long xp) ? Math.Max(0, xp) : 0;
        long money = long.TryParse(Value(reward, "gold"), out long gold) ? Math.Max(0, gold) : 0;
        return new QuestReward(exp, money, items.ToArray());
    }

    private QuestArea? ReadTutorialArea(DcElement body, int zone)
    {
        const int territoryId = 82700501;
        if (Value(Child(body, "목표지역")) != "827,82700501" || Value(Child(body, "제한시간")) != "0,0")
            return null;

        var territory = document.GetSheets("TerritoryData").Where(sheet => ReadInt(sheet, "huntingZoneId") == 827)
            .SelectMany(document.GetChildren).SelectMany(document.GetChildren).SelectMany(document.GetChildren)
            .FirstOrDefault(row => Name(row) == "Territory" && ReadInt(row, "id") == territoryId);
        var fence = document.GetChildren(territory).Where(row => Name(row) == "Fence")
            .Select(row => ParsePosition(zone, Value(row, "pos"))).ToArray();
        if (fence.Length < 3 || fence.Any(vertex => vertex is null))
            return null;

        var points = fence.Select(vertex => vertex!.Value).ToArray();
        // The matching server territory extends the GF fence vertically by these margins.
        return new QuestArea(zone, territoryId, points, points.Min(point => point.Z) - 230f,
            points.Max(point => point.Z) + 200f);
    }

    private QuestObjective[] ReadGatherObjective(DcElement body)
    {
        var nodes = document.GetChildren(Child(body, "채집물지정")).ToArray();
        var rewards = document.GetChildren(Child(body, "수집아이템지정")).ToArray();
        string timer = Value(Child(Child(body, "제한시간설정"), "제한시간"));
        return (timer is "" or "0,0") && nodes.Length == 1 && rewards.Length == 1
            && ReadInt(Child(nodes[0], "콜렉션Id")) is > 0 and var collection
            && ReadInt(Child(rewards[0], "획득아이템Id")) is > 0 and var item
            && ReadInt(Child(rewards[0], "목표수량")) == 1
            ? [new QuestObjective([], 1, CollectionId: collection, ItemId: (uint)item)] : [];
    }

    private QuestObjective[] ReadItemObjective(DcElement body, QuestNpc? target)
    {
        var rows = document.GetChildren(Child(body, "아이템지정")).ToArray();
        return rows.Length == 1 && ReadInt(Child(rows[0], "아이템Id")) is > 0 and var item
            && (target is null || ReadInt(Child(rows[0], "전달수량")) == 1)
            ? [new QuestObjective(target is { } npc ? [npc] : [], 1, ItemId: (uint)item)] : [];
    }

    private void AddStickyGrassItemActions(QuestTaskInfo[] tasks)
    {
        // Quest 59902 grants the recipe ingredients on tasks 4-5 and restores/cleans
        // them up around gathering and delivery.
        int gather = Array.FindIndex(tasks, task => task.Id == 6 && task.Kind == QuestTaskKind.Gather
            && task.Objectives[0].ItemId == 81251 && task.NextId == 7);
        int use = Array.FindIndex(tasks, task => task.Id == 7 && task.Objectives is [{ ItemId: 81252 }]
            && task.NextId == 8);
        int deliver = Array.FindIndex(tasks, task => task.Id == 8 && task.Objectives is [{ ItemId: 81253 }]
            && task.NextId == 9);
        var recipe = document.GetSheets("ItemMixData").SelectMany(document.GetChildren)
            .FirstOrDefault(row => ReadInt(row, "itemMixId") == 801);
        var result = Child(recipe, "Result");
        var ingredients = document.GetChildren(Child(recipe, "Materials"))
            .Select(row => ReadItemAmount(row, "itemId", "count")).ToArray();
        if (gather < 0 || use < 0 || deliver < 0 || Value(recipe, "successRate") != "1"
            || ReadItemAmount(result, "successItemId", "successCount") is not { ItemId: 81253, Amount: 1 } reward
            || ingredients.Length != 2 || !ingredients.Contains(new QuestItemAmount(81251, 1))
            || !ingredients.Contains(new QuestItemAmount(81255, 1)))
            return;

        for (int i = 0; i < tasks.Length; i++)
        {
            if (tasks[i] is { Kind: QuestTaskKind.VisitNpc, Id: 4 or 5 } visit)
                tasks[i] = visit with { GrantedItems = [new(visit.Id == 4 ? 81255u : 81252u, 1)] };
        }
        tasks[gather] = tasks[gather] with { RestoredItems = [new(81252, 1), new(81255, 1)] };
        tasks[use] = tasks[use] with { Kind = QuestTaskKind.UseItem, ConsumedItems = ingredients, GrantedItems = [reward] };
        tasks[deliver] = tasks[deliver] with { Kind = QuestTaskKind.DeliverItem, ConsumedItems = [new(81253, 1), new(81252, 1)] };
    }

    private QuestItemAmount ReadItemAmount(DcElement node, string idName, string countName) =>
        ReadInt(node, idName) is > 0 and var id && ReadInt(node, countName) is > 0 and var count
            ? new QuestItemAmount((uint)id, (uint)count) : default;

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

    private bool HasProgressConditions(DcElement body, bool killTask) =>
        document.GetChildren(Child(body, "진행조건")).Any(node =>
            node.ChildCount > 0 || ((Name(node), Value(node)) switch
            {
                (_, "") or ("제한시간", "0,0") => false,
                ("사냥인원", "혼자") when killTask => false,
                _ => true
            }));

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
        return zone is > 0 ? ParsePosition(zone.Value, Value(Child(header, "Pos"))) : null;
    }

    private static QuestPosition? ParsePosition(int zone, string value)
    {
        string[] position = value.Split(',');
        return position.Length == 3
            && TryReadCoordinate(position[0], out float x) && TryReadCoordinate(position[1], out float y)
            && TryReadCoordinate(position[2], out float z)
            ? new QuestPosition(zone, x, y, z) : null;
    }

    private static bool TryReadCoordinate(string value, out float result) =>
        float.TryParse(value, CultureInfo.InvariantCulture, out result) && MathF.Abs(result) <= 1_000_000f;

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
