// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text;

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

public sealed record QuestTemplateInfo(
    int QuestId,
    int HuntingZoneId,
    int StartNpcTemplateId);

/// <summary>
/// High-level game data catalog extracted from DataCenter_Final_EUR.dat (GF 115.02).
/// Indexes real class skill IDs, NPC templates, official world NPC/monster spawn points,
/// and quest definitions, with fast local TSV caching in data/game_data/.
/// </summary>
public sealed class GameDataCatalog
{
    private readonly Dictionary<uint, List<uint>> _skillsByTemplate = new();
    private readonly Dictionary<(int HuntingZoneId, int TemplateId), NpcTemplateInfo> _npcs = new();
    private readonly Dictionary<int, List<NpcSpawnPoint>> _spawnsByContinent = new();
    private readonly Dictionary<int, QuestTemplateInfo> _questsById = new();
    private readonly Dictionary<(int HuntingZoneId, int TemplateId), List<int>> _questsByNpc = new();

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
        string questsPath = Path.Combine(cacheDir, "quests.tsv");

        if (File.Exists(metaPath) && File.Exists(skillsPath) && File.Exists(npcsPath)
            && File.Exists(spawnsPath) && File.Exists(questsPath))
        {
            return LoadFromDirectory(cacheDir);
        }

        if (!File.Exists(dataCenterPath))
            return Empty;

        var catalog = LoadFromEncryptedFile(dataCenterPath);
        catalog.ExportToDirectory(cacheDir);
        return catalog;
    }

    public void ExportToDirectory(string cacheDir)
    {
        Directory.CreateDirectory(cacheDir);

        File.WriteAllText(Path.Combine(cacheDir, "meta.txt"), $"version={DataCenterVersion}\n");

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

        using (var sw = new StreamWriter(Path.Combine(cacheDir, "quests.tsv"), false, Encoding.UTF8))
        {
            sw.WriteLine("quest_id\thunting_zone_id\tstart_npc_template_id");
            foreach (var q in _questsById.Values.OrderBy(x => x.QuestId))
            {
                sw.WriteLine($"{q.QuestId}\t{q.HuntingZoneId}\t{q.StartNpcTemplateId}");
            }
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

        string questsPath = Path.Combine(cacheDir, "quests.tsv");
        if (File.Exists(questsPath))
        {
            foreach (string line in File.ReadLines(questsPath).Skip(1))
            {
                string[] parts = line.Split('\t');
                if (parts.Length < 3) continue;
                if (!int.TryParse(parts[0], out int qid)
                    || !int.TryParse(parts[1], out int hz)
                    || !int.TryParse(parts[2], out int npcTid))
                    continue;
                catalog.AddQuest(new QuestTemplateInfo(qid, hz, npcTid));
            }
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

        // 5. Index Quest definitions (questId -> starting villager huntingZoneId/templateId)
        foreach (var sheet in doc.GetSheets("Quest"))
        {
            int qid = GetIntAttr(doc, sheet, "id");
            if (qid == 0) continue;

            int startHz = 0;
            int startTid = 0;
            foreach (var child in doc.GetChildren(sheet))
            {
                if (doc.GetName(child.NameIndex) != "Header") continue;
                foreach (var hChild in doc.GetChildren(child))
                {
                    string hName = doc.GetName(hChild.NameIndex);
                    if (hName == "발생조건")
                    {
                        foreach (var cond in doc.GetChildren(hChild))
                        {
                            if (doc.GetName(cond.NameIndex) == "NPC대화")
                            {
                                string npcStr = GetStringAttr(doc, cond, "__value__");
                                if (TryParseNpcPair(npcStr, out startHz, out startTid))
                                    break;
                            }
                        }
                    }
                    else if (startHz == 0 && hName is "StartNpc" or "JournalScript" or "Pos")
                    {
                        string npcStr = GetStringAttr(doc, hChild, "npc");
                        if (TryParseNpcPair(npcStr, out startHz, out startTid))
                            break;
                    }
                }

                if (startHz != 0)
                    break;
            }

            catalog.AddQuest(new QuestTemplateInfo(qid, startHz, startTid));
        }

        return catalog;
    }

    private static bool TryParseNpcPair(string value, out int hz, out int tid)
    {
        hz = 0;
        tid = 0;
        if (string.IsNullOrEmpty(value))
            return false;
        string[] np = value.Split(',');
        return np.Length >= 2 && int.TryParse(np[0].Trim(), out hz) && int.TryParse(np[1].Trim(), out tid);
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

    /// <summary>
    /// Returns official NPC/monster spawn points near (x, y) in the given continent/zone,
    /// sorted by distance and capped to <paramref name="maxCount"/> to keep packets fast.
    /// </summary>
    public IReadOnlyList<(NpcSpawnPoint Spawn, NpcTemplateInfo Template)> GetNearbySpawns(
        int continentId, float x, float y, float radius = 6000f, int maxCount = 80)
    {
        if (!_spawnsByContinent.TryGetValue(continentId, out var list) || list.Count == 0)
            return [];

        float rSq = radius * radius;
        var results = new List<(NpcSpawnPoint Spawn, NpcTemplateInfo Template, float DistSq)>();

        foreach (var sp in list)
        {
            float dx = sp.X - x;
            float dy = sp.Y - y;
            float distSq = dx * dx + dy * dy;
            if (distSq > rSq) continue;

            if (_npcs.TryGetValue((sp.HuntingZoneId, sp.TemplateId), out var tmpl) && tmpl.ShapeId > 0)
            {
                results.Add((sp, tmpl, distSq));
            }
        }

        results.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));
        if (results.Count > maxCount)
            results.RemoveRange(maxCount, results.Count - maxCount);

        return results.Select(r => (r.Spawn, r.Template)).ToList();
    }

    public IReadOnlyList<int> GetQuestsForNpc(int huntingZoneId, int templateId) =>
        _questsByNpc.TryGetValue((huntingZoneId, templateId), out var list) ? list : [];

    private void AddSpawn(NpcSpawnPoint sp)
    {
        if (!_spawnsByContinent.TryGetValue(sp.ContinentId, out var list))
        {
            list = new List<NpcSpawnPoint>();
            _spawnsByContinent[sp.ContinentId] = list;
        }
        list.Add(sp);
        SpawnPointCount++;
    }

    private void AddQuest(QuestTemplateInfo q)
    {
        _questsById[q.QuestId] = q;
        if (q.HuntingZoneId != 0 && q.StartNpcTemplateId != 0)
        {
            var key = (q.HuntingZoneId, q.StartNpcTemplateId);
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
