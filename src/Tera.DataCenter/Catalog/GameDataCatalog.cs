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

public sealed record NpcAttackSkillInfo(int SkillId, int DurationMs, int HitDelayMs, float AttackRange)
{
    public SkillImpact[] Impacts { get; init; } = [];
    public SkillAnimSeq[] AnimSeqs { get; init; } = [];
    public float RootMotionDistance { get; init; }
    public float DamageMultiplier { get; init; } = 1f;
}

public sealed record NpcAttackSkillSet(int HuntingZoneId, int TemplateId, NpcAttackSkillInfo[] Skills);

public sealed record NpcSpawnPoint(
    int ContinentId,
    int HuntingZoneId,
    int TemplateId,
    float X,
    float Y,
    float Z);

public sealed record AmbientNpcPlacement(NpcSpawnPoint Spawn, short Heading, QuestPosition[] PatrolPoints);

/// <summary>
/// High-level game data catalog extracted from DataCenter_Final_EUR.dat (GF 115.02).
/// Indexes real class skill IDs, NPC templates, official world NPC/monster spawn points,
/// and quest definitions, with fast local TSV caching in data/game_data/.
/// </summary>
public sealed partial class GameDataCatalog
{
    private const string CacheSchema = "schema=30";
    private readonly Dictionary<uint, List<uint>> _skillsByTemplate = new();
    private readonly Dictionary<(uint TemplateId, uint SkillId), PlayerSkillInfo> _playerSkills = new();
    private readonly Dictionary<(uint TemplateId, uint SkillId), PlayerSkillInfo> _cooldownRedirects = new();
    private readonly Dictionary<(int HuntingZoneId, int TemplateId), NpcAttackSkillInfo[]> _npcAttackSkills = new();
    private readonly Dictionary<uint, uint> _mountVehiclesBySkillId = new();
    private readonly Dictionary<int, List<ClassSkillGrant>> _classSkills = new();
    private readonly Dictionary<int, ItemUseInfo> _itemUseInfo = new();
    private readonly Dictionary<int, EquipmentStatsInfo> _equipmentStats = new();
    private readonly Dictionary<uint, AbnormalityInfo> _abnormalities = new();
    private readonly Dictionary<QuestNpc, VillagerServiceInfo> _villagerServices = new();
    private readonly Dictionary<int, CrestTemplateInfo> _crests = new();
    private readonly Dictionary<int, int> _crestMaxPointsByLevel = new();
    private readonly Dictionary<int, PassivityInfo> _passivities = new();
    private PegasusRouteInfo[] _pegasusRoutes = [];
    private readonly Dictionary<int, CraftingRecipeInfo> _craftingRecipes = new();
    private readonly Dictionary<int, EnchantProfileInfo> _enchantProfiles = new();
    private InventoryExpansionTier[] _inventoryExpansionTiers = [];
    private readonly Dictionary<int, SkillPolishingInfo> _skillPolishing = new();
    private readonly Dictionary<(int HuntingZoneId, int TemplateId), NpcTemplateInfo> _npcs = new();
    private readonly Dictionary<int, List<NpcSpawnPoint>> _spawnsByContinent = new();
    private readonly Dictionary<QuestNpc, List<NpcSpawnPoint>> _spawnsByNpc = new();
    private readonly Dictionary<int, List<AmbientNpcPlacement>> _ambientNpcsByZone = new();
    private readonly Dictionary<int, QuestTemplateInfo> _questsById = new();
    private readonly Dictionary<QuestNpc, List<int>> _questsByNpc = new();
    private readonly Dictionary<int, List<QuestTemplateInfo>> _questsByStartZone = new();
    private readonly HashSet<(int ZoneId, QuestNpc Npc)> _encounterTemplates = [];
    private readonly HashSet<uint> _questObjectiveItems = [];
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
    public int AbnormalityCount => _abnormalities.Count;
    public int VillagerServiceCount => _villagerServices.Count;
    public int CrestCount => _crests.Count;
    public int CraftingRecipeCount => _craftingRecipes.Count;
    public int PegasusRouteCount => _pegasusRoutes.Length;
    public int EnchantProfileCount => _enchantProfiles.Count;
    public int SkillPolishingCount => _skillPolishing.Count;
    public IReadOnlyList<ShopCatalogItem> ShopItems => _shopItems;
    public IReadOnlyList<PegasusRouteInfo> PegasusRoutes => _pegasusRoutes;
    public IReadOnlyList<InventoryExpansionTier> InventoryExpansionTiers => _inventoryExpansionTiers;

    public AbnormalityInfo? FindAbnormality(uint id) => _abnormalities.GetValueOrDefault(id);
    public VillagerServiceInfo? FindVillagerService(QuestNpc npc) => _villagerServices.GetValueOrDefault(npc);
    public CrestTemplateInfo? FindCrest(int id) => _crests.GetValueOrDefault(id);
    public PassivityInfo? FindPassivity(int id) => _passivities.GetValueOrDefault(id);
    public CraftingRecipeInfo? FindCraftingRecipe(int id) => _craftingRecipes.GetValueOrDefault(id);
    public EnchantProfileInfo? FindEnchantProfile(int id) => _enchantProfiles.GetValueOrDefault(id);
    public SkillPolishingInfo? FindSkillPolishing(int id) => _skillPolishing.GetValueOrDefault(id);

    public int GetCrestMaxPoints(int level)
    {
        if (_crestMaxPointsByLevel.Count == 0)
            return 55;
        int best = 0;
        foreach (var (lvl, pts) in _crestMaxPointsByLevel)
        {
            if (lvl <= level && pts > best)
                best = pts;
        }
        return best > 0 ? best : 55;
    }

    public int GetCrestCost(int crestId) =>
        _crests.TryGetValue(crestId, out var c) ? c.CostPoints : 3;

    public void SetAbnormalities(IEnumerable<AbnormalityInfo> items)
    {
        _abnormalities.Clear();
        foreach (var item in items)
        {
            if (item.Id > 0)
                _abnormalities[item.Id] = item;
        }
    }

    public static GameDataCatalog Empty { get; } = new();

    public static GameDataCatalog LoadFromEncryptedFile(string path)
    {
        var doc = DataCenterReader.LoadEncryptedFile(path, DataCenterCrypto.Gf115Key, DataCenterCrypto.Gf115Iv);
        return BuildFromDocument(doc);
    }


    public IReadOnlyList<uint> GetStarterSkills(uint templateId, int maxCount = 24)
    {
        if (_skillsByTemplate.TryGetValue(templateId, out var list) && list.Count > 0)
            return list.Count <= maxCount ? list : list.GetRange(0, maxCount);

        return [10100u, 20100u, 30100u, 40100u];
    }

    public IReadOnlyList<ClassSkillGrant> GetSkillsForClass(int characterClass, int level, uint fallbackTemplateId, int race = -1, int gender = -1)
    {
        int effectiveLevel = Math.Max(1, level);
        bool Matches(ClassSkillGrant s) =>
            s.RequiredLevel <= effectiveLevel
            && (s.Race < 0 || race < 0 || s.Race == race)
            && (s.Gender < 0 || gender < 0 || s.Gender == gender);

        var unlocked = new List<ClassSkillGrant>();
        var seen = new HashSet<(uint SkillId, bool IsActive)>();

        void Collect(int classKey)
        {
            if (!_classSkills.TryGetValue(classKey, out var list))
                return;
            foreach (var skill in list)
            {
                if (Matches(skill) && seen.Add((skill.SkillId, skill.IsActive)))
                    unlocked.Add(skill);
            }
        }

        Collect(characterClass);
        Collect(CommonClassId);

        if (unlocked.Count > 0)
            return unlocked;

        return GetStarterSkills(fallbackTemplateId, maxCount: 24)
            .Select(id => new ClassSkillGrant(1, id, true))
            .ToArray();
    }

    public ItemUseInfo? FindItemUseInfo(int templateId) =>
        _itemUseInfo.GetValueOrDefault(templateId);

    public EquipmentStatsInfo? FindEquipmentStats(int itemId) =>
        _equipmentStats.GetValueOrDefault(itemId);

    public int GetItemCooldownSec(int itemId, int fallbackSec = 10) =>
        _equipmentStats.TryGetValue(itemId, out var info) && info.CoolTimeSec > 0 ? info.CoolTimeSec : fallbackSec;

    public void SetEquipmentStats(IEnumerable<EquipmentStatsInfo> stats)
    {
        _equipmentStats.Clear();
        foreach (var entry in stats)
            _equipmentStats[entry.ItemId] = entry;
    }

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

    public IReadOnlyList<QuestTemplateInfo> GetTerritoryQuests(int zoneId) =>
        _questsByStartZone.TryGetValue(zoneId, out var quests) ? quests : [];

    public bool IsEncounterTemplate(int zoneId, QuestNpc npc) => _encounterTemplates.Contains((zoneId, npc));

    /// <summary>
    /// Returns all quests that automatically chain from <paramref name="completedQuestId"/>
    /// (i.e., <see cref="QuestTemplateInfo.RequiredQuestId"/> matches and no StartNpc is required).
    /// </summary>
    public IReadOnlyList<QuestTemplateInfo> GetAutoChainedQuests(int completedQuestId)
    {
        if (completedQuestId <= 0)
            return [];

        List<QuestTemplateInfo>? result = null;
        foreach (var quest in _questsById.Values)
        {
            if (quest.RequiredQuestId == completedQuestId && quest.StartNpc is null
                && quest.StartArea is null && !quest.RequiresExplicitStart)
                (result ??= []).Add(quest);
        }

        if (result is null)
            return [];

        result.Sort(static (a, b) => a.QuestId.CompareTo(b.QuestId));
        return result;
    }

    public QuestWorkObject? FindWorkObject(int templateId) => _workObjects.GetValueOrDefault(templateId);

    private void AddWorkObject(QuestWorkObject work)
    {
        _workObjects[work.TemplateId] = work;
        if (work.VisualNpc is not { } visual || !_npcs.TryGetValue((visual.HuntingZoneId, visual.TemplateId), out var npc))
            return;

        if (npc.AppearQuestId == 0 && npc.HideQuestId == 0)
        {
            _npcs[(visual.HuntingZoneId, visual.TemplateId)] = npc with
            {
                AppearQuestId = work.QuestId,
                AppearQuestTaskId = work.FirstTask,
                HideQuestId = work.QuestId,
                HideQuestTaskId = work.LastTask
            };
        }

        if (GetSpawnsForNpc(visual).Count == 0)
            foreach (var position in work.Locations.Distinct())
                AddSpawn(new NpcSpawnPoint(position.ZoneId, visual.HuntingZoneId, visual.TemplateId, position.X, position.Y, position.Z));
    }
    public QuestCollection? FindQuestCollection(int templateId) => _questCollections.GetValueOrDefault(templateId);
    public bool IsQuestObjectiveItem(uint itemId) => _questObjectiveItems.Contains(itemId);
    public int FindVillagerDialogue(QuestNpc npc) => _villagerDialogues.GetValueOrDefault(npc).TextId;

    public IEnumerable<AchievementTemplate> GetAchievements(int characterClass) =>
        _achievements.Where(achievement => achievement.EligibleForClass(characterClass));

    public ShopCatalogItem? FindShopItem(int templateId) =>
        _shopItemsById.GetValueOrDefault(templateId);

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

    private void ApplyTutorialNpcPhasing()
    {
        // Client DataCenter strips server-only appearQuestId/hideQuestId attributes from NpcData.
        // Apply the verified zone 9827 (Stepstone tutorial) phasing windows so phased variants of
        // Anya (827:100 vs 827:105) and Edmund White (827:222, 827:242, 827:223) never overlap.
        SetPhase(827, 100, appearQuestId: 0, appearQuestTaskId: 0, hideQuestId: 59902, hideQuestTaskId: 0);
        SetPhase(827, 105, appearQuestId: 59902, appearQuestTaskId: 0, hideQuestId: 59903, hideQuestTaskId: 1);
        SetPhase(827, 106, appearQuestId: 59904, appearQuestTaskId: 1, hideQuestId: 59904, hideQuestTaskId: 2);
        SetPhase(827, 109, appearQuestId: 59905, appearQuestTaskId: 4, hideQuestId: 59905, hideQuestTaskId: 4);
        SetPhase(827, 222, appearQuestId: 59903, appearQuestTaskId: 2, hideQuestId: 59904, hideQuestTaskId: 1);
        SetPhase(827, 242, appearQuestId: 59904, appearQuestTaskId: 2, hideQuestId: 59904, hideQuestTaskId: 2);
        SetPhase(827, 223, appearQuestId: 59904, appearQuestTaskId: 3, hideQuestId: 59905, hideQuestTaskId: 1);
        SetPhase(599, 201, appearQuestId: 59902, appearQuestTaskId: 4, hideQuestId: 59902, hideQuestTaskId: 4);
        SetPhase(599, 123, appearQuestId: 0, appearQuestTaskId: 0, hideQuestId: 59902, hideQuestTaskId: 10);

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

    public static bool IsAmbientCritterTemplate(NpcTemplateInfo npc) =>
        npc.ShapeId > 0
        && (npc.Name is "염소" or "토끼" or "사슴"
            || !npc.IsVillager && npc.Level == 1 && npc.Name.Contains("환경몬스터", StringComparison.Ordinal));

    public static bool IsAmbientVillagerTemplate(NpcTemplateInfo npc) =>
        npc.ShapeId > 0
        && npc.IsVillager
        && npc.AppearQuestId == 0
        && npc.HideQuestId == 0
        && !IsAmbientCritterTemplate(npc)
        && !npc.Name.Contains("마커", StringComparison.Ordinal)
        && !npc.Name.Contains("투명", StringComparison.Ordinal)
        && !npc.Name.Contains("더미", StringComparison.Ordinal)
        && !npc.Name.Contains("트리거", StringComparison.Ordinal)
        && !npc.Name.Contains("marker", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<AmbientNpcPlacement> GetAmbientNpcPlacements(int zoneId) =>
        _ambientNpcsByZone.TryGetValue(zoneId, out var placements) ? placements : [];

    public IReadOnlyList<NpcSpawnPoint> GetZoneSpawns(int zoneId) =>
        _spawnsByContinent.TryGetValue(zoneId, out var points) ? points : [];

    private void AddAmbientNpcPlacement(AmbientNpcPlacement placement)
    {
        int zone = placement.Spawn.ContinentId;
        if (!_ambientNpcsByZone.TryGetValue(zone, out var placements))
            _ambientNpcsByZone.Add(zone, placements = []);
        placements.Add(placement);
    }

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
        foreach (var task in q.Tasks)
        {
            foreach (var objective in task.Objectives)
                if (objective.ItemId != 0)
                    _questObjectiveItems.Add(objective.ItemId);
            foreach (var item in task.ConsumedItems.Concat(task.GrantedItems).Concat(task.RestoredItems))
                _questObjectiveItems.Add(item.ItemId);
        }
        foreach (var spawn in q.Tasks.SelectMany(task => task.EncounterSpawns))
            _encounterTemplates.Add((spawn.Position.ZoneId, spawn.Npc));
        if (q.StartArea is { } area)
        {
            if (!_questsByStartZone.TryGetValue(area.ZoneId, out var starters))
                _questsByStartZone[area.ZoneId] = starters = [];
            starters.Add(q);
        }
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
}
