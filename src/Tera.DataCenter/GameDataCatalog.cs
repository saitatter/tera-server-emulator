// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Tera.DataCenter;

public sealed record NpcTemplateInfo(
    int HuntingZoneId,
    int TemplateId,
    int ShapeId,
    string Name,
    int Level,
    long MaxHp,
    float Scale,
    bool IsVillager);

public sealed record NpcSpawnPoint(
    int ContinentId,
    int HuntingZoneId,
    int TemplateId,
    float X,
    float Y,
    float Z);

/// <summary>
/// High-level game data catalog extracted from DataCenter_Final_EUR.dat (GF 115.02).
/// Indexes real class skill IDs, NPC templates, official world NPC/monster spawn points,
/// and quest definitions, with fast local TSV caching in data/game_data/.
/// </summary>
public sealed class GameDataCatalog
{
    private const string CacheSchema = "schema=2";
    private readonly Dictionary<uint, List<uint>> _skillsByTemplate = new();
    private readonly Dictionary<(int HuntingZoneId, int TemplateId), NpcTemplateInfo> _npcs = new();
    private readonly Dictionary<int, List<NpcSpawnPoint>> _spawnsByContinent = new();
    private readonly Dictionary<QuestNpc, List<NpcSpawnPoint>> _spawnsByNpc = new();
    private readonly Dictionary<int, QuestTemplateInfo> _questsById = new();
    private readonly Dictionary<QuestNpc, List<int>> _questsByNpc = new();
    private readonly Dictionary<int, QuestWorkObject> _workObjects = new();
    private AchievementTemplate[] _achievements = [];

    public uint DataCenterVersion { get; private set; }
    public int SkillTemplateCount => _skillsByTemplate.Count;
    public int NpcTemplateCount => _npcs.Count;
    public int SpawnPointCount { get; private set; }
    public int QuestCount => _questsById.Count;

    public static GameDataCatalog Empty { get; } = new();

    public static GameDataCatalog LoadFromEncryptedFile(string path)
    {
        var doc = DataCenterReader.LoadEncryptedFile(path, DataCenterCrypto.Gf115Key, DataCenterCrypto.Gf115Iv);
        return BuildFromDocument(doc);
    }

    /// <summary>
    /// Fast startup loader: loads normalized TSV cache from <paramref name="cacheDir"/> (~50-100 ms)
    /// or extracts from <paramref name="dataCenterPath"/> once and writes the cache.
    /// </summary>
    public static GameDataCatalog LoadOrBuildCache(string dataCenterPath, string cacheDir)
    {
        string metaPath = Path.Combine(cacheDir, "meta.txt");
        string skillsPath = Path.Combine(cacheDir, "skills.tsv");
        string npcsPath = Path.Combine(cacheDir, "npcs.tsv");
        string spawnsPath = Path.Combine(cacheDir, "spawns.tsv");
        string questsPath = Path.Combine(cacheDir, "quests.json");
        string workObjectsPath = Path.Combine(cacheDir, "work_objects.json");
        string achievementsPath = Path.Combine(cacheDir, "achievements.json");

        if (File.Exists(metaPath) && File.Exists(skillsPath) && File.Exists(npcsPath)
            && File.Exists(spawnsPath) && File.Exists(questsPath) && File.Exists(workObjectsPath) && File.Exists(achievementsPath)
            && File.ReadLines(metaPath).Contains(CacheSchema))
        {
            return LoadFromDirectory(cacheDir);
        }

        if (!File.Exists(dataCenterPath))
            return Directory.Exists(cacheDir) ? LoadFromDirectory(cacheDir) : Empty;

        var catalog = LoadFromEncryptedFile(dataCenterPath);
        catalog.ExportToDirectory(cacheDir);
        return catalog;
    }

    public void ExportToDirectory(string cacheDir)
    {
        Directory.CreateDirectory(cacheDir);

        using (var sw = new StreamWriter(Path.Combine(cacheDir, "skills.tsv"), false, Encoding.UTF8))
        {
            sw.WriteLine("template_id\tskill_ids");
            foreach (var (tid, skills) in _skillsByTemplate.OrderBy(kv => kv.Key))
            {
                sw.WriteLine($"{tid}\t{string.Join(',', skills)}");
            }
        }

        using (var sw = new StreamWriter(Path.Combine(cacheDir, "npcs.tsv"), false, Encoding.UTF8))
        {
            sw.WriteLine("hunting_zone_id\ttemplate_id\tshape_id\tlevel\tmax_hp\tscale\tvillager\tname");
            foreach (var n in _npcs.Values.OrderBy(x => x.HuntingZoneId).ThenBy(x => x.TemplateId))
            {
                string safeName = n.Name.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
                sw.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{n.HuntingZoneId}\t{n.TemplateId}\t{n.ShapeId}\t{n.Level}\t{n.MaxHp}\t{n.Scale:F3}\t{(n.IsVillager ? 1 : 0)}\t{safeName}"));
            }
        }

        using (var sw = new StreamWriter(Path.Combine(cacheDir, "spawns.tsv"), false, Encoding.UTF8))
        {
            sw.WriteLine("continent_id\thunting_zone_id\ttemplate_id\tx\ty\tz");
            foreach (var (contId, list) in _spawnsByContinent.OrderBy(kv => kv.Key))
            {
                foreach (var sp in list)
                {
                    sw.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"{contId}\t{sp.HuntingZoneId}\t{sp.TemplateId}\t{sp.X:F1}\t{sp.Y:F1}\t{sp.Z:F1}"));
                }
            }
        }

        WriteJson("quests.json", _questsById.Values.OrderBy(quest => quest.QuestId));
        WriteJson("work_objects.json", _workObjects.Values.OrderBy(obj => obj.TemplateId));
        WriteJson("achievements.json", _achievements);
        File.WriteAllText(Path.Combine(cacheDir, "meta.txt"), $"version={DataCenterVersion}\n{CacheSchema}\n");

        void WriteJson<T>(string name, T value)
        {
            string path = Path.Combine(cacheDir, name);
            string temp = $"{path}.{Guid.NewGuid():N}.tmp";
            using (var file = File.Create(temp))
                JsonSerializer.Serialize(file, value);
            File.Move(temp, path, overwrite: true);
        }
    }

    public static GameDataCatalog LoadFromDirectory(string cacheDir)
    {
        var catalog = new GameDataCatalog();

        string metaPath = Path.Combine(cacheDir, "meta.txt");
        if (File.Exists(metaPath))
        {
            foreach (string line in File.ReadLines(metaPath))
            {
                if (line.StartsWith("version=", StringComparison.Ordinal) && uint.TryParse(line[8..], out uint ver))
                    catalog.DataCenterVersion = ver;
            }
        }

        string skillsPath = Path.Combine(cacheDir, "skills.tsv");
        if (File.Exists(skillsPath))
        {
            foreach (string line in File.ReadLines(skillsPath).Skip(1))
            {
                string[] parts = line.Split('\t');
                if (parts.Length < 2 || !uint.TryParse(parts[0], out uint tid)) continue;
                var list = new List<uint>();
                foreach (string tok in parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (uint.TryParse(tok, out uint sid)) list.Add(sid);
                }
                if (list.Count > 0) catalog._skillsByTemplate[tid] = list;
            }
        }

        string npcsPath = Path.Combine(cacheDir, "npcs.tsv");
        if (File.Exists(npcsPath))
        {
            foreach (string line in File.ReadLines(npcsPath).Skip(1))
            {
                string[] parts = line.Split('\t');
                if (parts.Length < 8) continue;
                if (!int.TryParse(parts[0], out int hz)
                    || !int.TryParse(parts[1], out int tid)
                    || !int.TryParse(parts[2], out int shape)
                    || !int.TryParse(parts[3], out int lv)
                    || !long.TryParse(parts[4], out long hp)
                    || !float.TryParse(parts[5], CultureInfo.InvariantCulture, out float scale))
                    continue;
                bool villager = parts[6] == "1";
                catalog._npcs[(hz, tid)] = new NpcTemplateInfo(hz, tid, shape, parts[7], lv, hp, scale, villager);
            }
        }

        string spawnsPath = Path.Combine(cacheDir, "spawns.tsv");
        if (File.Exists(spawnsPath))
        {
            foreach (string line in File.ReadLines(spawnsPath).Skip(1))
            {
                string[] parts = line.Split('\t');
                if (parts.Length < 6) continue;
                if (!int.TryParse(parts[0], out int cont)
                    || !int.TryParse(parts[1], out int hz)
                    || !int.TryParse(parts[2], out int tid)
                    || !float.TryParse(parts[3], CultureInfo.InvariantCulture, out float x)
                    || !float.TryParse(parts[4], CultureInfo.InvariantCulture, out float y)
                    || !float.TryParse(parts[5], CultureInfo.InvariantCulture, out float z))
                    continue;
                catalog.AddSpawn(new NpcSpawnPoint(cont, hz, tid, x, y, z));
            }
        }

        string questsPath = Path.Combine(cacheDir, "quests.json");
        if (File.Exists(questsPath))
        {
            using var file = File.OpenRead(questsPath);
            foreach (var quest in JsonSerializer.Deserialize<QuestTemplateInfo[]>(file) ?? [])
                catalog.AddQuest(quest);
        }

        string workObjectsPath = Path.Combine(cacheDir, "work_objects.json");
        if (File.Exists(workObjectsPath))
        {
            using var file = File.OpenRead(workObjectsPath);
            foreach (var item in JsonSerializer.Deserialize<QuestWorkObject[]>(file) ?? [])
                catalog._workObjects[item.TemplateId] = item;
        }
        string achievementsPath = Path.Combine(cacheDir, "achievements.json");
        if (File.Exists(achievementsPath))
        {
            using var file = File.OpenRead(achievementsPath);
            catalog._achievements = JsonSerializer.Deserialize<AchievementTemplate[]>(file) ?? [];
        }
        return catalog;
    }

    public static GameDataCatalog BuildFromDocument(DataCenterDocument doc)
    {
        var catalog = new GameDataCatalog { DataCenterVersion = doc.Version };

        // 1. Index English NPC names from StrSheet_Npc
        var npcNames = new Dictionary<(int, int), string>();
        foreach (var sheet in doc.GetSheets("StrSheet_Npc"))
        {
            foreach (var hzElem in doc.GetChildren(sheet))
            {
                int hzId = GetIntAttr(doc, hzElem, "id");
                if (hzId == 0) continue;
                foreach (var strElem in doc.GetChildren(hzElem))
                {
                    int tid = GetIntAttr(doc, strElem, "templateId");
                    string name = GetStringAttr(doc, strElem, "name");
                    if (tid != 0 && !string.IsNullOrEmpty(name))
                        npcNames[(hzId, tid)] = name;
                }
            }
        }

        // 2. Index NpcData templates
        foreach (var sheet in doc.GetSheets("NpcData"))
        {
            int hzId = GetIntAttr(doc, sheet, "huntingZoneId");
            if (hzId == 0) continue;

            foreach (var tmpl in doc.GetChildren(sheet))
            {
                int tid = GetIntAttr(doc, tmpl, "id");
                if (tid == 0) continue;

                int shapeId = GetIntAttr(doc, tmpl, "shapeId");
                float scale = GetFloatAttr(doc, tmpl, "scale", 1.0f);
                bool villager = GetBoolAttr(doc, tmpl, "villager");
                int level = 1;
                long maxHp = 1000;

                foreach (var child in doc.GetChildren(tmpl))
                {
                    if (doc.GetName(child.NameIndex) == "Stat")
                    {
                        level = Math.Max(1, GetIntAttr(doc, child, "level", 1));
                        maxHp = Math.Max(1, GetIntAttr(doc, child, "maxHp", 1000));
                        break;
                    }
                }

                string displayName = npcNames.TryGetValue((hzId, tid), out string? en)
                    ? en
                    : GetStringAttr(doc, tmpl, "name");

                catalog._npcs[(hzId, tid)] = new NpcTemplateInfo(hzId, tid, shapeId, displayName, level, maxHp, scale, villager);
            }
        }

        // 3. Index SkillData by player templateId (base rank skills: id % 100 == 0)
        var seenPerTemplate = new Dictionary<uint, HashSet<uint>>();
        foreach (var sheet in doc.GetSheets("SkillData"))
        {
            foreach (var skill in doc.GetChildren(sheet))
            {
                uint templateId = (uint)GetIntAttr(doc, skill, "templateId");
                uint skillId = (uint)GetIntAttr(doc, skill, "id");
                if (templateId < 10000 || templateId > 20000 || skillId == 0 || skillId % 100 != 0)
                    continue;

                if (!seenPerTemplate.TryGetValue(templateId, out var set))
                {
                    set = new HashSet<uint>();
                    seenPerTemplate[templateId] = set;
                    catalog._skillsByTemplate[templateId] = new List<uint>();
                }

                if (set.Add(skillId))
                    catalog._skillsByTemplate[templateId].Add(skillId);
            }
        }

        foreach (var list in catalog._skillsByTemplate.Values)
            list.Sort();

        // 4. Index official world NPC & monster spawn points from StrSheet_NpcLoc + StrSheet_NpcLocManual
        foreach (string locSheetName in new[] { "StrSheet_NpcLoc", "StrSheet_NpcLocManual" })
        {
            foreach (var sheet in doc.GetSheets(locSheetName))
            {
                foreach (var entry in doc.GetChildren(sheet))
                {
                    int hzId = GetIntAttr(doc, entry, "huntingZoneId");
                    int tid = GetIntAttr(doc, entry, "templateId");
                    string raw = GetStringAttr(doc, entry, "string");
                    if (hzId == 0 || tid == 0 || string.IsNullOrEmpty(raw))
                        continue;

                    foreach (string locToken in raw.Split('|', StringSplitOptions.RemoveEmptyEntries))
                    {
                        int hash = locToken.IndexOf('#');
                        if (hash <= 0) continue;
                        if (!int.TryParse(locToken[..hash], out int contId)) continue;
                        string[] coords = locToken[(hash + 1)..].Split(',');
                        if (coords.Length < 3) continue;
                        if (!float.TryParse(coords[0], CultureInfo.InvariantCulture, out float x)
                            || !float.TryParse(coords[1], CultureInfo.InvariantCulture, out float y)
                            || !float.TryParse(coords[2], CultureInfo.InvariantCulture, out float z))
                            continue;

                        catalog.AddSpawn(new NpcSpawnPoint(contId, hzId, tid, x, y, z));
                    }
                }
            }
        }

        foreach (var quest in new QuestTemplateReader(doc).ReadQuests())
            catalog.AddQuest(quest);
        catalog.ReadWorkObjects(doc);
        catalog._achievements = ReadAchievements(doc);

        return catalog;
    }

    public IReadOnlyList<uint> GetStarterSkills(uint templateId, int maxCount = 24)
    {
        if (_skillsByTemplate.TryGetValue(templateId, out var list) && list.Count > 0)
            return list.Count <= maxCount ? list : list.GetRange(0, maxCount);

        return [10100u, 20100u, 30100u, 40100u];
    }

    public bool TryGetNpc(int huntingZoneId, int templateId, out NpcTemplateInfo? npc) =>
        _npcs.TryGetValue((huntingZoneId, templateId), out npc);

    public IEnumerable<NpcTemplateInfo> FindNpcsByZone(int huntingZoneId, int limit = 10) =>
        _npcs.Values
            .Where(n => n.HuntingZoneId == huntingZoneId && n.ShapeId > 0 && !string.IsNullOrEmpty(n.Name))
            .Take(limit);

    public IReadOnlyList<int> GetQuestsForNpc(int huntingZoneId, int templateId) =>
        _questsByNpc.TryGetValue(new QuestNpc(huntingZoneId, templateId), out var list) ? list : [];

    public QuestTemplateInfo? FindQuest(int questId) => _questsById.GetValueOrDefault(questId);

    public QuestWorkObject? FindWorkObject(int templateId) => _workObjects.GetValueOrDefault(templateId);

    public IEnumerable<AchievementTemplate> GetAchievements(int characterClass) =>
        _achievements.Where(achievement => achievement.EligibleForClass(characterClass));

    private static AchievementTemplate[] ReadAchievements(DataCenterDocument doc)
    {
        return doc.GetSheets("AchievementList").SelectMany(FindAchievements).DistinctBy(achievement => achievement.Id).ToArray();

        IEnumerable<AchievementTemplate> FindAchievements(DcElement node)
        {
            foreach (var child in doc.GetChildren(node))
            {
                if (doc.GetName(child.NameIndex) != "Achievement")
                {
                    foreach (var nested in FindAchievements(child))
                        yield return nested;
                    continue;
                }

                int id = GetIntAttr(doc, child, "id");
                if (id <= 0)
                    continue;
                var conditions = doc.GetChildren(child).Where(e => doc.GetName(e.NameIndex) == "Condition").ToArray();
                int questId = 0;
                if (GetBoolAttr(doc, child, "active") && conditions.Length == 1
                    && GetStringAttr(doc, conditions[0], "type") == "check"
                    && GetIntAttr(doc, conditions[0], "templateId") == 4012)
                    questId = GetIntAttr(doc, conditions[0], "value1");
                yield return new AchievementTemplate(id, GetStringAttr(doc, child, "classes"), questId);
            }
        }
    }

    private void ReadWorkObjects(DataCenterDocument doc)
    {
        var positions = new Dictionary<int, List<QuestPosition>>();
        foreach (var entry in doc.GetSheets("StrSheet_WorkObjectLoc").SelectMany(doc.GetChildren))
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
        foreach (var item in doc.GetSheets("WorkObjectData").SelectMany(doc.GetChildren))
        {
            int id = GetIntAttr(doc, item, "templateId");
            int quest = GetIntAttr(doc, item, "isForQuestId");
            if (quest <= 0 || !positions.TryGetValue(id, out var locations) || locations.Count == 0)
                continue;
            _workObjects[id] = new QuestWorkObject(id, quest, GetIntAttr(doc, item, "firstTaskId"),
                GetIntAttr(doc, item, "lastTaskId"), GetIntAttr(doc, item, "prepareDuration"), locations.Distinct().ToArray())
            {
                SocialMotionId = GetIntAttr(doc, item, "socialMotionId")
            };
        }
    }

    public IReadOnlyList<NpcSpawnPoint> GetSpawnsForNpc(QuestNpc npc) =>
        _spawnsByNpc.TryGetValue(npc, out var points) ? points : [];

    public IReadOnlyList<NpcSpawnPoint> GetZoneSpawns(int zoneId) =>
        _spawnsByContinent.TryGetValue(zoneId, out var points) ? points : [];

    private void AddSpawn(NpcSpawnPoint sp)
    {
        if (!float.IsFinite(sp.X) || !float.IsFinite(sp.Y) || !float.IsFinite(sp.Z))
            return;

        if (!_spawnsByContinent.TryGetValue(sp.ContinentId, out var list))
        {
            list = new List<NpcSpawnPoint>();
            _spawnsByContinent[sp.ContinentId] = list;
        }
        list.Add(sp);
        var key = new QuestNpc(sp.HuntingZoneId, sp.TemplateId);
        if (!_spawnsByNpc.TryGetValue(key, out var points))
            _spawnsByNpc.Add(key, points = []);
        points.Add(sp);
        SpawnPointCount++;
    }

    private void AddQuest(QuestTemplateInfo q)
    {
        _questsById[q.QuestId] = q;
        if (q.StartNpc is { } key)
        {
            if (!_questsByNpc.TryGetValue(key, out var list))
            {
                list = new List<int>();
                _questsByNpc[key] = list;
            }
            list.Add(q.QuestId);
        }
    }

    private static int GetIntAttr(DataCenterDocument doc, DcElement elem, string attrName, int fallback = 0)
    {
        foreach (var (name, val) in doc.GetAttributes(elem))
        {
            if (string.Equals(name, attrName, StringComparison.Ordinal))
            {
                if (val is uint u) return unchecked((int)u);
                if (val is string s && int.TryParse(s, out int parsed)) return parsed;
            }
        }
        return fallback;
    }

    private static float GetFloatAttr(DataCenterDocument doc, DcElement elem, string attrName, float fallback = 0f)
    {
        foreach (var (name, val) in doc.GetAttributes(elem))
        {
            if (string.Equals(name, attrName, StringComparison.Ordinal))
            {
                if (val is float f) return f;
                if (val is uint u) return u;
            }
        }
        return fallback;
    }

    private static bool GetBoolAttr(DataCenterDocument doc, DcElement elem, string attrName)
    {
        foreach (var (name, val) in doc.GetAttributes(elem))
        {
            if (string.Equals(name, attrName, StringComparison.Ordinal) && val is bool b)
                return b;
        }
        return false;
    }

    private static string GetStringAttr(DataCenterDocument doc, DcElement elem, string attrName)
    {
        foreach (var (name, val) in doc.GetAttributes(elem))
        {
            if (string.Equals(name, attrName, StringComparison.Ordinal) && val is string s)
                return s;
        }
        return string.Empty;
    }
}
