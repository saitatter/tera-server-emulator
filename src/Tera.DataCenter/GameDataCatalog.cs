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
    bool IsVillager,
    int AppearQuestId = 0,
    int AppearQuestTaskId = 0,
    int HideQuestId = 0,
    int HideQuestTaskId = 0,
    long Exp = 0);

public sealed record NpcAttackSkillInfo(int SkillId, int DurationMs, int HitDelayMs, float AttackRange);

public sealed record NpcAttackSkillSet(int HuntingZoneId, int TemplateId, NpcAttackSkillInfo[] Skills);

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
    private const string CacheSchema = "schema=12";
    private readonly Dictionary<uint, List<uint>> _skillsByTemplate = new();
    private readonly Dictionary<(uint TemplateId, uint SkillId), PlayerSkillInfo> _playerSkills = new();
    private readonly Dictionary<(uint TemplateId, uint SkillId), PlayerSkillInfo> _cooldownRedirects = new();
    private readonly Dictionary<(int HuntingZoneId, int TemplateId), NpcAttackSkillInfo[]> _npcAttackSkills = new();
    private readonly Dictionary<uint, uint> _mountVehiclesBySkillId = new();
    private readonly Dictionary<int, List<ClassSkillGrant>> _classSkills = new();
    private readonly Dictionary<int, ItemUseInfo> _itemUseInfo = new();
    private readonly Dictionary<(int HuntingZoneId, int TemplateId), NpcTemplateInfo> _npcs = new();
    private readonly Dictionary<int, List<NpcSpawnPoint>> _spawnsByContinent = new();
    private readonly Dictionary<QuestNpc, List<NpcSpawnPoint>> _spawnsByNpc = new();
    private readonly Dictionary<int, QuestTemplateInfo> _questsById = new();
    private readonly Dictionary<QuestNpc, List<int>> _questsByNpc = new();
    private readonly Dictionary<int, QuestWorkObject> _workObjects = new();
    private readonly Dictionary<int, QuestCollection> _questCollections = new();
    private readonly Dictionary<QuestNpc, VillagerDialogue> _villagerDialogues = new();
    private AchievementTemplate[] _achievements = [];
    private ShopCatalogItem[] _shopItems = [];
    private Dictionary<int, ShopCatalogItem> _shopItemsById = new();

    public uint DataCenterVersion { get; private set; }
    public int SkillTemplateCount => _skillsByTemplate.Count;
    public int NpcTemplateCount => _npcs.Count;
    public int SpawnPointCount { get; private set; }
    public int QuestCount => _questsById.Count;
    public int ShopItemCount => _shopItems.Length;
    public IReadOnlyList<ShopCatalogItem> ShopItems => _shopItems;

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
        string playerSkillsPath = Path.Combine(cacheDir, "player_skills.json");
        string npcsPath = Path.Combine(cacheDir, "npcs.tsv");
        string spawnsPath = Path.Combine(cacheDir, "spawns.tsv");
        string questsPath = Path.Combine(cacheDir, "quests.json");
        string workObjectsPath = Path.Combine(cacheDir, "work_objects.json");
        string questCollectionsPath = Path.Combine(cacheDir, "quest_collections.json");
        string villagerDialoguesPath = Path.Combine(cacheDir, "villager_dialogues.json");
        string achievementsPath = Path.Combine(cacheDir, "achievements.json");
        string shopItemsPath = Path.Combine(cacheDir, "shop_items.json");
        string classSkillsPath = Path.Combine(cacheDir, "class_skills.json");
        string itemUsePath = Path.Combine(cacheDir, "item_use.json");
        string npcSkillsPath = Path.Combine(cacheDir, "npc_skills.json");

        if (File.Exists(metaPath) && File.Exists(skillsPath) && File.Exists(playerSkillsPath) && File.Exists(npcsPath)
            && File.Exists(spawnsPath) && File.Exists(questsPath) && File.Exists(workObjectsPath)
            && File.Exists(questCollectionsPath) && File.Exists(villagerDialoguesPath)
            && File.Exists(achievementsPath) && File.Exists(shopItemsPath)
            && File.Exists(classSkillsPath) && File.Exists(itemUsePath) && File.Exists(npcSkillsPath)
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
            sw.WriteLine("hunting_zone_id\ttemplate_id\tshape_id\tlevel\tmax_hp\tscale\tvillager\tname\tappear_quest_id\tappear_quest_task_id\thide_quest_id\thide_quest_task_id\texp");
            foreach (var n in _npcs.Values.OrderBy(x => x.HuntingZoneId).ThenBy(x => x.TemplateId))
            {
                string safeName = n.Name.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
                sw.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{n.HuntingZoneId}\t{n.TemplateId}\t{n.ShapeId}\t{n.Level}\t{n.MaxHp}\t{n.Scale:F3}\t{(n.IsVillager ? 1 : 0)}\t{safeName}\t{n.AppearQuestId}\t{n.AppearQuestTaskId}\t{n.HideQuestId}\t{n.HideQuestTaskId}\t{n.Exp}"));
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
        WriteJson("quest_collections.json", _questCollections.Values.OrderBy(collection => collection.TemplateId));
        WriteJson("villager_dialogues.json", _villagerDialogues.Values.OrderBy(dialog => dialog.HuntingZoneId).ThenBy(dialog => dialog.TemplateId));
        WriteJson("achievements.json", _achievements);
        WriteJson("shop_items.json", _shopItems);
        WriteJson("class_skills.json", _classSkills);
        WriteJson("player_skills.json", _playerSkills.Values.OrderBy(skill => skill.TemplateId).ThenBy(skill => skill.SkillId));
        WriteJson("item_use.json", _itemUseInfo.Values.OrderBy(i => i.TemplateId));
        WriteJson("npc_skills.json", _npcAttackSkills.OrderBy(kv => kv.Key.HuntingZoneId).ThenBy(kv => kv.Key.TemplateId)
            .Select(kv => new NpcAttackSkillSet(kv.Key.HuntingZoneId, kv.Key.TemplateId, kv.Value)));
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
                int appearQuest = parts.Length > 8 && int.TryParse(parts[8], out int aq) ? aq : 0;
                int appearTask = parts.Length > 9 && int.TryParse(parts[9], out int aqt) ? aqt : 0;
                int hideQuest = parts.Length > 10 && int.TryParse(parts[10], out int hq) ? hq : 0;
                int hideTask = parts.Length > 11 && int.TryParse(parts[11], out int hqt) ? hqt : 0;
                long exp = parts.Length > 12 && long.TryParse(parts[12], out long parsedExp) ? parsedExp : 0;
                catalog._npcs[(hz, tid)] = new NpcTemplateInfo(hz, tid, shape, parts[7], lv, hp, scale, villager,
                    appearQuest, appearTask, hideQuest, hideTask, exp);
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

        string questCollectionsPath = Path.Combine(cacheDir, "quest_collections.json");
        if (File.Exists(questCollectionsPath))
        {
            using var file = File.OpenRead(questCollectionsPath);
            foreach (var collection in JsonSerializer.Deserialize<QuestCollection[]>(file) ?? [])
                catalog._questCollections[collection.TemplateId] = collection;
        }

        string villagerDialoguesPath = Path.Combine(cacheDir, "villager_dialogues.json");
        if (File.Exists(villagerDialoguesPath))
        {
            using var file = File.OpenRead(villagerDialoguesPath);
            foreach (var dialog in JsonSerializer.Deserialize<VillagerDialogue[]>(file) ?? [])
                catalog._villagerDialogues[new QuestNpc(dialog.HuntingZoneId, dialog.TemplateId)] = dialog;
        }
        string achievementsPath = Path.Combine(cacheDir, "achievements.json");
        if (File.Exists(achievementsPath))
        {
            using var file = File.OpenRead(achievementsPath);
            catalog._achievements = JsonSerializer.Deserialize<AchievementTemplate[]>(file) ?? [];
        }
        string shopItemsPath = Path.Combine(cacheDir, "shop_items.json");
        if (File.Exists(shopItemsPath))
        {
            using var file = File.OpenRead(shopItemsPath);
            catalog.SetShopItems(JsonSerializer.Deserialize<ShopCatalogItem[]>(file) ?? []);
        }
        string playerSkillsPath = Path.Combine(cacheDir, "player_skills.json");
        if (File.Exists(playerSkillsPath))
        {
            using var file = File.OpenRead(playerSkillsPath);
            catalog.SetPlayerSkills(JsonSerializer.Deserialize<PlayerSkillInfo[]>(file) ?? []);
        }

        string classSkillsPath = Path.Combine(cacheDir, "class_skills.json");
        if (File.Exists(classSkillsPath))
        {
            using var file = File.OpenRead(classSkillsPath);
            var loaded = JsonSerializer.Deserialize<Dictionary<int, List<ClassSkillGrant>>>(file);
            if (loaded is not null)
            {
                foreach (var (cls, list) in loaded)
                    catalog._classSkills[cls] = list;
            }
        }
        string itemUsePath = Path.Combine(cacheDir, "item_use.json");
        if (File.Exists(itemUsePath))
        {
            using var file = File.OpenRead(itemUsePath);
            catalog.SetItemUseInfo(JsonSerializer.Deserialize<ItemUseInfo[]>(file) ?? []);
        }
        string npcSkillsPath = Path.Combine(cacheDir, "npc_skills.json");
        if (File.Exists(npcSkillsPath))
        {
            using var file = File.OpenRead(npcSkillsPath);
            foreach (var entry in JsonSerializer.Deserialize<NpcAttackSkillSet[]>(file) ?? [])
            {
                if (entry.Skills is { Length: > 0 })
                    catalog._npcAttackSkills[(entry.HuntingZoneId, entry.TemplateId)] = entry.Skills;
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
                long exp = 0;

                foreach (var child in doc.GetChildren(tmpl))
                {
                    if (doc.GetName(child.NameIndex) == "Stat")
                    {
                        level = Math.Max(1, GetIntAttr(doc, child, "level", 1));
                        maxHp = Math.Max(1, GetIntAttr(doc, child, "maxHp", 1000));
                        exp = Math.Max(0, GetIntAttr(doc, child, "exp", 0));
                        break;
                    }
                }

                int appearQuestId = GetIntAttr(doc, tmpl, "appearQuestId");
                int appearQuestTaskId = GetIntAttr(doc, tmpl, "appearQuestTaskId");
                int hideQuestId = GetIntAttr(doc, tmpl, "hideQuestId");
                int hideQuestTaskId = GetIntAttr(doc, tmpl, "hideQuestTaskId");

                string displayName = npcNames.TryGetValue((hzId, tid), out string? en)
                    ? en
                    : GetStringAttr(doc, tmpl, "name");

                catalog._npcs[(hzId, tid)] = new NpcTemplateInfo(hzId, tid, shapeId, displayName, level, maxHp, scale, villager,
                    appearQuestId, appearQuestTaskId, hideQuestId, hideQuestTaskId, exp);
            }
        }
        catalog.ApplyTutorialNpcPhasing();

        // 3. Index SkillData by player templateId (base rank skills: id % 100 == 0) and NPC attack skills
        var seenPerTemplate = new Dictionary<uint, HashSet<uint>>();
        var playerSkills = new List<PlayerSkillInfo>();
        var npcSkillSets = new Dictionary<(int HuntingZoneId, int TemplateId), List<NpcAttackSkillInfo>>();
        foreach (var sheet in doc.GetSheets("SkillData"))
        {
            int sheetHz = GetIntAttr(doc, sheet, "huntingZoneId");
            foreach (var skill in doc.GetChildren(sheet))
            {
                uint templateId = (uint)GetIntAttr(doc, skill, "templateId");
                uint skillId = (uint)GetIntAttr(doc, skill, "id");
                if (skillId == 0)
                    continue;

                if (sheetHz > 0)
                {
                    if (templateId > 0 && skillId <= ushort.MaxValue && TryReadNpcAttackSkill(doc, skill, (int)skillId, out var npcSkill))
                    {
                        var key = (sheetHz, (int)templateId);
                        if (!npcSkillSets.TryGetValue(key, out var list))
                            npcSkillSets[key] = list = [];
                        if (list.Count < 8 && list.All(s => s.SkillId != npcSkill.SkillId))
                            list.Add(npcSkill);
                    }
                    continue;
                }

                if (templateId < 10000 || templateId > 20000)
                    continue;

                playerSkills.Add(ReadPlayerSkill(doc, skill, templateId, skillId));

                if (skillId % 100 != 0)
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

        foreach (var (key, list) in npcSkillSets)
            catalog._npcAttackSkills[key] = list.ToArray();

        foreach (var list in catalog._skillsByTemplate.Values)
            list.Sort();
        catalog.SetPlayerSkills(playerSkills);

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
        catalog.ReadQuestCollections(doc);
        catalog.ReadVillagerDialogues(doc);
        catalog._achievements = ReadAchievements(doc);
        catalog.SetShopItems(ReadShopItems(doc));
        catalog.ReadClassSkills(doc);
        catalog.ReadItemUseInfo(doc);

        return catalog;
    }

    public IReadOnlyList<uint> GetStarterSkills(uint templateId, int maxCount = 24)
    {
        if (_skillsByTemplate.TryGetValue(templateId, out var list) && list.Count > 0)
            return list.Count <= maxCount ? list : list.GetRange(0, maxCount);

        return [10100u, 20100u, 30100u, 40100u];
    }

    public IReadOnlyList<ClassSkillGrant> GetSkillsForClass(int characterClass, int level, uint fallbackTemplateId)
    {
        if (_classSkills.TryGetValue(characterClass, out var list) && list.Count > 0)
        {
            int effectiveLevel = Math.Max(1, level);
            var unlocked = list.Where(s => s.RequiredLevel <= effectiveLevel).ToList();
            if (unlocked.Count > 0)
                return unlocked;
        }

        return GetStarterSkills(fallbackTemplateId, maxCount: 24)
            .Select(id => new ClassSkillGrant(1, id, true))
            .ToArray();
    }

    public ItemUseInfo? FindItemUseInfo(int templateId) =>
        _itemUseInfo.GetValueOrDefault(templateId);

    public PlayerSkillInfo? FindPlayerSkill(uint templateId, uint skillId) =>
        _playerSkills.GetValueOrDefault((templateId, skillId));

    public PlayerSkillInfo? FindSkillCooldown(uint templateId, uint skillId) =>
        _cooldownRedirects.GetValueOrDefault((templateId, skillId)) ?? FindPlayerSkill(templateId, skillId);

    public IReadOnlyList<NpcAttackSkillInfo> GetNpcAttackSkills(int huntingZoneId, int templateId) =>
        _npcAttackSkills.TryGetValue((huntingZoneId, templateId), out var list) ? list : [];

    public uint FindMountVehicleBySkillId(uint skillId) =>
        _mountVehiclesBySkillId.GetValueOrDefault(skillId);

    public void SetPlayerSkills(IEnumerable<PlayerSkillInfo> skills)
    {
        _playerSkills.Clear();
        foreach (var skill in skills)
            _playerSkills[(skill.TemplateId, skill.SkillId)] = skill;

        _cooldownRedirects.Clear();
        foreach (var group in _playerSkills.Values.Where(skill => skill.CooldownMs > 0 && skill.RedirectSkillId != 0)
            .GroupBy(skill => (skill.TemplateId, skill.RedirectSkillId)))
        {
            if (group.Count() == 1)
                _cooldownRedirects[group.Key] = group.First();
        }
    }

    private static bool TryReadNpcAttackSkill(DataCenterDocument doc, DcElement skill, int skillId, out NpcAttackSkillInfo info)
    {
        info = default!;
        string type = GetStringAttr(doc, skill, "type");
        if (type is not ("normal" or "movingSkill" or "dash" or "combo" or "combo_instance"))
            return false;

        string atkStr = GetStringAttr(doc, skill, "totalAtk");
        if (float.TryParse(atkStr, CultureInfo.InvariantCulture, out float atk) && atk <= 0f)
            return false;

        var action = doc.GetChildren(skill).FirstOrDefault(e => doc.GetName(e.NameIndex) == "Action");
        if (action.NameIndex == 0)
            return false;

        float timeRate = GetFloatAttr(doc, skill, "timeRate", 1.0f);
        if (timeRate <= 0.1f || !float.IsFinite(timeRate))
            timeRate = 1.0f;

        int[]? stageDurations = ReadStageDurations(doc, action, timeRate);
        if (stageDurations is null || stageDurations.Length == 0)
            return false;

        int totalDuration = Math.Clamp(stageDurations.Sum(), 700, 4500);
        ReadTargetingTiming(doc, skill, timeRate, out int hitDelayMs, out float areaRange, out _, out _);
        float skillRange = GetFloatAttr(doc, skill, "attackRange", 0f);
        if (skillRange <= 0f && float.TryParse(GetStringAttr(doc, skill, "attackRange"), CultureInfo.InvariantCulture, out float parsedRange))
            skillRange = parsedRange;
        float range = Math.Clamp(Math.Max(areaRange, skillRange > 0f ? skillRange : 130f), 80f, 350f);
        int effectiveHitDelay = hitDelayMs > 0
            ? Math.Clamp(hitDelayMs, 250, Math.Max(300, totalDuration - 100))
            : Math.Clamp(totalDuration * 55 / 100, 350, Math.Max(400, totalDuration - 150));

        info = new NpcAttackSkillInfo(skillId, totalDuration, effectiveHitDelay, range);
        return true;
    }

    private static int[]? ReadStageDurations(DataCenterDocument doc, DcElement action, float timeRate)
    {
        var stageList = doc.GetChildren(action).FirstOrDefault(e => doc.GetName(e.NameIndex) == "StageList");
        if (stageList.NameIndex == 0)
            return null;

        var durations = new List<int>();
        foreach (var stage in doc.GetChildren(stageList))
        {
            if (doc.GetName(stage.NameIndex) != "Stage")
                continue;
            int maxReadOnly = 0;
            int sumExplicit = 0;
            foreach (var seq in doc.GetChildren(stage))
            {
                if (doc.GetName(seq.NameIndex) != "AnimSeq")
                    continue;
                int explicitDur = GetIntAttr(doc, seq, "duration");
                if (explicitDur > 0)
                    sumExplicit += explicitDur;
                float ro = GetFloatAttr(doc, seq, "readOnlyDuration", 0f);
                if (ro <= 0f && float.TryParse(GetStringAttr(doc, seq, "readOnlyDuration"), CultureInfo.InvariantCulture, out float parsedRo))
                    ro = parsedRo;
                if (ro > maxReadOnly)
                    maxReadOnly = (int)MathF.Round(ro);
            }
            int rawMs = sumExplicit > 0 ? sumExplicit : maxReadOnly;
            int scaledMs = rawMs > 0 ? Math.Clamp((int)MathF.Round(rawMs / timeRate), 250, 4000) : 650;
            durations.Add(scaledMs);
        }
        return durations.Count > 0 ? durations.ToArray() : null;
    }

    private static void ReadTargetingTiming(DataCenterDocument doc, DcElement skill, float timeRate,
        out int hitDelayMs, out float attackRange, out float attackAngle, out float offsetDistance)
    {
        hitDelayMs = 0;
        attackRange = 0f;
        attackAngle = 360f;
        offsetDistance = 0f;

        var targetingList = doc.GetChildren(skill).FirstOrDefault(e => doc.GetName(e.NameIndex) == "TargetingList");
        if (targetingList.NameIndex == 0)
            return;

        foreach (var targeting in doc.GetChildren(targetingList))
        {
            if (doc.GetName(targeting.NameIndex) != "Targeting")
                continue;
            int rawTime = GetIntAttr(doc, targeting, "time");
            if (rawTime > 0 && hitDelayMs == 0)
                hitDelayMs = Math.Clamp((int)MathF.Round(rawTime / timeRate), 80, 2500);

            var areaList = doc.GetChildren(targeting).FirstOrDefault(e => doc.GetName(e.NameIndex) == "AreaList");
            if (areaList.NameIndex == 0)
                continue;
            foreach (var area in doc.GetChildren(areaList))
            {
                if (doc.GetName(area.NameIndex) != "Area")
                    continue;
                float maxRadius = GetFloatAttr(doc, area, "maxRadius", 0f);
                if (maxRadius <= 0f && float.TryParse(GetStringAttr(doc, area, "maxRadius"), CultureInfo.InvariantCulture, out float pr))
                    maxRadius = pr;
                if (maxRadius > attackRange)
                {
                    attackRange = maxRadius;
                    float angle = GetFloatAttr(doc, area, "rangeAngle", 360f);
                    if (angle <= 0f && float.TryParse(GetStringAttr(doc, area, "rangeAngle"), CultureInfo.InvariantCulture, out float pa))
                        angle = pa;
                    attackAngle = angle > 0f && angle <= 360f ? angle : 360f;

                    float offset = GetFloatAttr(doc, area, "offsetDistance", 0f);
                    if (offset == 0f && float.TryParse(GetStringAttr(doc, area, "offsetDistance"), CultureInfo.InvariantCulture, out float po))
                        offset = po;
                    offsetDistance = offset;
                }
            }
        }
    }

    private static PlayerSkillInfo ReadPlayerSkill(DataCenterDocument doc, DcElement skill, uint templateId, uint skillId)
    {
        DcElement Child(DcElement parent, string name) =>
            doc.GetChildren(parent).FirstOrDefault(element => doc.GetName(element.NameIndex) == name);

        var condition = Child(skill, "Precondition");
        var action = Child(skill, "Action");
        var invincibility = Child(action, "MoveInvincible");
        int invincibleMs = GetIntAttr(doc, invincibility, "startTime") == 0
            ? Math.Clamp(GetIntAttr(doc, invincibility, "endTime"), 0, 30_000) : 0;
        string type = GetStringAttr(doc, skill, "type");
        uint redirect = type == "change" ? (uint)Math.Max(0, GetIntAttr(doc, Child(skill, "ConnectSkill"), "redirectSkill")) : 0;
        bool isNonDamaging = type == "counter"
            && float.TryParse(GetStringAttr(doc, skill, "totalAtk"), CultureInfo.InvariantCulture, out float attack)
            && attack == 0f;

        float timeRate = GetFloatAttr(doc, skill, "timeRate", 1.0f);
        if (timeRate <= 0.05f || !float.IsFinite(timeRate))
            timeRate = 1.0f;
        int[]? stageDurations = ReadStageDurations(doc, action, timeRate);
        ReadTargetingTiming(doc, skill, timeRate, out int hitDelayMs, out float areaRange, out float attackAngle, out float offsetDistance);
        if (areaRange <= 0f)
        {
            float fallbackRange = GetFloatAttr(doc, skill, "attackRange", 0f);
            if (fallbackRange <= 0f && float.TryParse(GetStringAttr(doc, skill, "attackRange"), CultureInfo.InvariantCulture, out float pr))
                fallbackRange = pr;
            areaRange = fallbackRange;
        }

        return new PlayerSkillInfo(templateId, skillId,
            Math.Max(0, GetIntAttr(doc, condition, "coolTime")),
            Math.Max(1, GetIntAttr(doc, condition, "maxStack", 1)),
            Math.Max(0, GetIntAttr(doc, Child(condition, "Cost"), "mp")),
            redirect, invincibleMs, isNonDamaging, stageDurations,
            hitDelayMs, areaRange, attackAngle, offsetDistance);
    }

    public void SetItemUseInfo(IEnumerable<ItemUseInfo> items)
    {
        _itemUseInfo.Clear();
        _mountVehiclesBySkillId.Clear();
        foreach (var item in items)
        {
            if (item.TemplateId > 0)
                _itemUseInfo[item.TemplateId] = item;
            if (item.LinkSkillId > 0 && item.VehicleId > 0)
                _mountVehiclesBySkillId[(uint)item.LinkSkillId] = item.VehicleId;
        }
    }

    public void SetClassSkills(int characterClass, IEnumerable<ClassSkillGrant> grants) =>
        _classSkills[characterClass] = grants.ToList();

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
    public QuestCollection? FindQuestCollection(int templateId) => _questCollections.GetValueOrDefault(templateId);
    public int FindVillagerDialogue(QuestNpc npc) => _villagerDialogues.GetValueOrDefault(npc).TextId;

    public IEnumerable<AchievementTemplate> GetAchievements(int characterClass) =>
        _achievements.Where(achievement => achievement.EligibleForClass(characterClass));

    public ShopCatalogItem? FindShopItem(int templateId) =>
        _shopItemsById.GetValueOrDefault(templateId);

    private static bool TryParseClassId(string className, out int classId)
    {
        classId = className.Trim().ToLowerInvariant() switch
        {
            "warrior" => 0,
            "lancer" => 1,
            "slayer" => 2,
            "berserker" => 3,
            "sorcerer" => 4,
            "archer" => 5,
            "priest" => 6,
            "elementalist" => 7,
            "soulless" => 8,
            "engineer" => 9,
            "fighter" => 10,
            "assassin" => 11,
            "glaiver" => 12,
            _ => -1
        };
        return classId >= 0;
    }

    private void ReadClassSkills(DataCenterDocument doc)
    {
        var byClass = new Dictionary<int, Dictionary<uint, ClassSkillGrant>>();

        void Record(int classId, int requiredLevel, uint skillId, bool isActive)
        {
            if (skillId == 0)
                return;
            if (!byClass.TryGetValue(classId, out var map))
                byClass[classId] = map = new Dictionary<uint, ClassSkillGrant>();
            int lvl = Math.Max(1, requiredLevel);
            if (!map.TryGetValue(skillId, out var existing) || lvl < existing.RequiredLevel)
                map[skillId] = new ClassSkillGrant(lvl, skillId, isActive);
        }

        foreach (var sheet in doc.GetSheets("DefaultSkillSet"))
        {
            foreach (var elem in doc.GetChildren(sheet))
            {
                if (!TryParseClassId(GetStringAttr(doc, elem, "class"), out int classId))
                    continue;
                string raw = GetStringAttr(doc, elem, "activeSkillIdList");
                foreach (string token in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (uint.TryParse(token.Trim(), out uint sid))
                        Record(classId, 1, sid, true);
                }
            }
        }

        foreach (var sheet in doc.GetSheets("SkillGetConList"))
        {
            foreach (var elem in doc.GetChildren(sheet))
            {
                if (!TryParseClassId(GetStringAttr(doc, elem, "class"), out int classId))
                    continue;
                int reqLevel = GetIntAttr(doc, elem, "level", 1);
                uint skillId = (uint)GetIntAttr(doc, elem, "skillId");
                bool isActive = GetBoolAttr(doc, elem, "isActive");
                Record(classId, reqLevel, skillId, isActive);
            }
        }

        foreach (var (classId, map) in byClass)
        {
            _classSkills[classId] = map.Values
                .OrderBy(s => s.RequiredLevel)
                .ThenBy(s => s.SkillId)
                .ToList();
        }
    }

    private void ReadItemUseInfo(DataCenterDocument doc)
    {
        var mountVehiclesBySkill = new Dictionary<int, uint>();
        foreach (var sheet in doc.GetSheets("SkillData"))
        {
            foreach (var skill in doc.GetChildren(sheet))
            {
                int sid = GetIntAttr(doc, skill, "id");
                if (sid <= 0)
                    continue;
                foreach (var child in doc.GetChildren(skill))
                {
                    if (doc.GetName(child.NameIndex) != "Mount")
                        continue;
                    uint vehicleId = (uint)GetIntAttr(doc, child, "vehicleId");
                    if (vehicleId > 0)
                    {
                        mountVehiclesBySkill[sid] = vehicleId;
                        break;
                    }
                }
            }
        }

        var names = new Dictionary<int, string>();
        foreach (var sheet in doc.GetSheets("StrSheet_Item"))
        {
            foreach (var elem in doc.GetChildren(sheet))
            {
                int id = GetIntAttr(doc, elem, "id");
                string name = GetStringAttr(doc, elem, "string").Trim();
                if (id > 0 && name.Length > 0)
                    names[id] = name;
            }
        }

        foreach (var sheet in doc.GetSheets("ItemData"))
        {
            foreach (var elem in doc.GetChildren(sheet))
            {
                int id = GetIntAttr(doc, elem, "id");
                if (id <= 0)
                    continue;
                string category = GetStringAttr(doc, elem, "category");
                string combatType = GetStringAttr(doc, elem, "combatItemType");
                int linkSkillId = GetIntAttr(doc, elem, "linkSkillId");
                uint vehicleId = linkSkillId > 0 ? mountVehiclesBySkill.GetValueOrDefault(linkSkillId) : 0u;

                bool keep = vehicleId > 0
                    || _shopItemsById.ContainsKey(id)
                    || category.StartsWith("style_", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(category, "underwear", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(combatType, "GET_SERVANT", StringComparison.OrdinalIgnoreCase)
                    || id is 600 or 6550 or 6552;
                if (!keep)
                    continue;

                string name = names.GetValueOrDefault(id) ?? $"Item #{id}";
                _itemUseInfo[id] = new ItemUseInfo(id, name, category, combatType, linkSkillId, vehicleId);
                if (linkSkillId > 0 && vehicleId > 0)
                    _mountVehiclesBySkillId[(uint)linkSkillId] = vehicleId;
            }
        }
    }

    public void SetShopItems(IEnumerable<ShopCatalogItem> items)
    {
        var deduped = new Dictionary<int, ShopCatalogItem>();
        var list = new List<ShopCatalogItem>();
        foreach (var item in items)
        {
            if (item.TemplateId <= 0 || string.IsNullOrWhiteSpace(item.Name) || !deduped.TryAdd(item.TemplateId, item))
                continue;
            list.Add(item);
        }
        _shopItems = list.ToArray();
        _shopItemsById = deduped;
    }

    private static ShopCatalogItem[] ReadShopItems(DataCenterDocument doc)
    {
        var itemStrings = new Dictionary<int, (string Name, string Tooltip)>();
        foreach (var sheet in doc.GetSheets("StrSheet_Item"))
        {
            foreach (var elem in doc.GetChildren(sheet))
            {
                int id = GetIntAttr(doc, elem, "id");
                if (id <= 0)
                    continue;
                string name = GetStringAttr(doc, elem, "string").Trim();
                if (name.Length == 0)
                    continue;
                itemStrings[id] = (name, CleanTooltip(GetStringAttr(doc, elem, "toolTip")));
            }
        }

        var itemMeta = new Dictionary<int, (string Category, int RareGrade, string Icon)>();
        foreach (var sheet in doc.GetSheets("ItemData"))
        {
            foreach (var elem in doc.GetChildren(sheet))
            {
                int id = GetIntAttr(doc, elem, "id");
                if (id <= 0)
                    continue;
                itemMeta[id] = (
                    GetStringAttr(doc, elem, "category"),
                    GetIntAttr(doc, elem, "rareGrade"),
                    GetStringAttr(doc, elem, "icon"));
            }
        }

        var result = new List<ShopCatalogItem>();
        var seen = new HashSet<int>();

        // 1. Curated VIPShop catalog (includes official prices, quantities, mounts, pets, boxes, and consumables)
        foreach (var sheet in doc.GetSheets("VIPShop"))
        {
            foreach (var slotList in doc.GetChildren(sheet))
            {
                foreach (var list in doc.GetChildren(slotList))
                {
                    foreach (var entry in doc.GetChildren(list))
                    {
                        int tid = GetIntAttr(doc, entry, "templateId");
                        if (tid <= 0 || !seen.Add(tid) || !itemStrings.TryGetValue(tid, out var text))
                            continue;
                        var meta = itemMeta.GetValueOrDefault(tid);
                        int amount = Math.Max(1, GetIntAttr(doc, entry, "amount", 1));
                        int price = Math.Max(0, GetIntAttr(doc, entry, "token"));
                        result.Add(new ShopCatalogItem(
                            tid,
                            text.Name,
                            ClassifyShopCategory(meta.Category, text.Name),
                            meta.Category ?? string.Empty,
                            "VIPShop",
                            amount,
                            price,
                            meta.RareGrade,
                            meta.Icon ?? string.Empty,
                            text.Tooltip));
                    }
                }
            }
        }

        // 2. Curated Dressing Room catalog (StyleShopItemList: costumes, weapon skins, underwear)
        foreach (var sheet in doc.GetSheets("StyleShopItemList"))
        {
            foreach (var entry in doc.GetChildren(sheet))
            {
                int tid = GetIntAttr(doc, entry, "id");
                if (tid <= 0 || !seen.Add(tid) || !itemStrings.TryGetValue(tid, out var text))
                    continue;
                var meta = itemMeta.GetValueOrDefault(tid);
                result.Add(new ShopCatalogItem(
                    tid,
                    text.Name,
                    ClassifyShopCategory(meta.Category, text.Name),
                    meta.Category ?? string.Empty,
                    "StyleShop",
                    1,
                    0,
                    meta.RareGrade,
                    meta.Icon ?? string.Empty,
                    text.Tooltip));
            }
        }

        return result.ToArray();
    }

    private static string ClassifyShopCategory(string? rawCategory, string name)
    {
        string cat = (rawCategory ?? string.Empty).ToLowerInvariant();
        if (cat == "skillbook")
            return "Mounts";
        if (cat == "servant")
            return "Pets";
        if (cat is "style_body" or "underwear")
            return "Costumes";
        if (cat is "style_hair" or "style_face" or "style_back" or "style_foot_print")
            return "Accessories";
        if (cat.StartsWith("style_", StringComparison.Ordinal))
            return "Weapon Skins";
        if (cat is "combat" or "cooking" or "fishing" or "service")
            return "Consumables";
        if (cat == "magical")
        {
            if (name.Contains("Weapon", StringComparison.OrdinalIgnoreCase))
                return "Weapon Skins";
            if (name.Contains("Costume", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Dress", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Uniform", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Suit", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Wrap", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Yukata", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Hanbok", StringComparison.OrdinalIgnoreCase))
                return "Costumes";
            return "Boxes & Emotes";
        }
        return "Other";
    }

    private static string CleanTooltip(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        var sb = new StringBuilder(raw.Length);
        bool inTag = false;
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '<')
            {
                inTag = true;
                continue;
            }
            if (c == '>')
            {
                inTag = false;
                sb.Append(' ');
                continue;
            }
            if (!inTag)
                sb.Append(c == '\r' || c == '\n' ? ' ' : c);
        }
        string cleaned = sb.ToString()
            .Replace("$BR", " ", StringComparison.OrdinalIgnoreCase)
            .Replace("$H_W_GOOD", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("$H_W_BAD", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("$COLOR_END", string.Empty, StringComparison.OrdinalIgnoreCase);
        while (cleaned.Contains("  ", StringComparison.Ordinal))
            cleaned = cleaned.Replace("  ", " ", StringComparison.Ordinal);
        cleaned = cleaned.Trim();
        return cleaned.Length <= 220 ? cleaned : cleaned[..217] + "...";
    }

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
        foreach (var item in doc.GetSheets("WorkObjectData").SelectMany(doc.GetChildren))
        {
            int id = GetIntAttr(doc, item, "templateId");
            int quest = GetIntAttr(doc, item, "isForQuestId");
            if (quest <= 0 || !positions.TryGetValue(id, out var locations) || locations.Count == 0)
                continue;
            // TW teleport 5990200 matches the final task coordinates in the GF quest.
            var destination = id == 81813 && quest == 59902 && FindQuest(quest)?.FindTask(10)?.Position is { ZoneId: 9827 } next
                ? (QuestPosition?)next : null;
            _workObjects[id] = new QuestWorkObject(id, quest, GetIntAttr(doc, item, "firstTaskId"),
                GetIntAttr(doc, item, "lastTaskId"), GetIntAttr(doc, item, "prepareDuration"), locations.Distinct().ToArray())
            {
                SocialMotionId = GetIntAttr(doc, item, "socialMotionId"),
                Destination = destination
            };
        }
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

    private void ApplyTutorialNpcPhasing()
    {
        // Client DataCenter strips server-only appearQuestId/hideQuestId attributes from NpcData.
        // Apply the verified zone 9827 (Stepstone tutorial) phasing windows so phased variants of
        // Anya (827:100 vs 827:105) and Edmund White (827:222, 827:242, 827:223) never overlap.
        SetPhase(827, 100, appearQuestId: 0, appearQuestTaskId: 0, hideQuestId: 59902, hideQuestTaskId: 0);
        SetPhase(827, 105, appearQuestId: 59902, appearQuestTaskId: 0, hideQuestId: 59903, hideQuestTaskId: 1);
        SetPhase(827, 222, appearQuestId: 59903, appearQuestTaskId: 2, hideQuestId: 59904, hideQuestTaskId: 1);
        SetPhase(827, 242, appearQuestId: 59904, appearQuestTaskId: 2, hideQuestId: 59904, hideQuestTaskId: 2);
        SetPhase(827, 223, appearQuestId: 59904, appearQuestTaskId: 3, hideQuestId: 59905, hideQuestTaskId: 1);

        void SetPhase(int hz, int tid, int appearQuestId, int appearQuestTaskId, int hideQuestId, int hideQuestTaskId)
        {
            if (_npcs.TryGetValue((hz, tid), out var npc) && npc.AppearQuestId == 0 && npc.HideQuestId == 0)
            {
                _npcs[(hz, tid)] = npc with
                {
                    AppearQuestId = appearQuestId,
                    AppearQuestTaskId = appearQuestTaskId,
                    HideQuestId = hideQuestId,
                    HideQuestTaskId = hideQuestTaskId
                };
            }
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
