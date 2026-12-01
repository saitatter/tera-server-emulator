// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text;

namespace Tera.DataCenter;

public sealed partial class GameDataCatalog
{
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

        catalog.ReadAmbientNpcPlacements(doc);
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
        var impacts = ReadSkillImpacts(doc, skill, timeRate);
        int hitDelayMs = impacts.FirstOrDefault()?.DelayMs ?? 0;
        float authoredRange = GetFloatAttr(doc, skill, "attackRange", 0f);
        if (authoredRange <= 0f)
            float.TryParse(GetStringAttr(doc, skill, "attackRange"), CultureInfo.InvariantCulture, out authoredRange);
        float areaRange = impacts.SelectMany(impact => impact.Areas)
            .Select(area => area.Radius + area.Offset).DefaultIfEmpty().Max();
        float range = authoredRange > 0f && float.IsFinite(authoredRange) ? authoredRange : 130f;
        if (areaRange > 0f)
            range = Math.Min(range, areaRange);
        range = Math.Clamp(range, 1f, 10_000f);
        int effectiveHitDelay = hitDelayMs > 0
            ? Math.Clamp(hitDelayMs, 250, Math.Max(300, totalDuration - 100))
            : Math.Clamp(totalDuration * 55 / 100, 350, Math.Max(400, totalDuration - 150));

        if (impacts.Length > 0)
            totalDuration = Math.Max(totalDuration, impacts[^1].DelayMs + 80);
        info = new NpcAttackSkillInfo(skillId, totalDuration, effectiveHitDelay, range) { Impacts = impacts };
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

    private static SkillImpact[] ReadSkillImpacts(DataCenterDocument doc, DcElement skill, float timeRate)
    {
        DcElement Child(DcElement parent, string name) =>
            doc.GetChildren(parent).FirstOrDefault(element => doc.GetName(element.NameIndex) == name);

        var timings = new SortedDictionary<int, List<SkillArea>>();
        foreach (var targeting in doc.GetChildren(Child(skill, "TargetingList")))
        {
            if (doc.GetName(targeting.NameIndex) != "Targeting")
                continue;
            int delay = Math.Clamp((int)MathF.Round(GetIntAttr(doc, targeting, "time") / timeRate), 0, 30_000);
            foreach (var area in doc.GetChildren(Child(targeting, "AreaList")))
            {
                if (doc.GetName(area.NameIndex) != "Area")
                    continue;
                float radius = GetFloatAttr(doc, area, "maxRadius", 0f);
                if (!float.IsFinite(radius) || radius <= 0f || radius > 10_000f)
                    continue;
                float angle = GetFloatAttr(doc, area, "rangeAngle", 360f);
                float offset = GetFloatAttr(doc, area, "offsetDistance", 0f);
                int maxTargets = Math.Clamp(GetIntAttr(doc, area, "maxCount"), 0, 64);
                if (!timings.TryGetValue(delay, out var areas))
                    timings.Add(delay, areas = []);
                areas.Add(new SkillArea(radius, angle is > 0f and <= 360f ? angle : 360f,
                    float.IsFinite(offset) ? Math.Clamp(offset, -10_000f, 10_000f) : 0f, maxTargets));
            }
        }

        return timings.Select(pair => new SkillImpact(pair.Key, pair.Value.Distinct().ToArray())).ToArray();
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
        bool isNonDamaging = (type is "counter" or "evade")
            && float.TryParse(GetStringAttr(doc, skill, "totalAtk"), CultureInfo.InvariantCulture, out float attack)
            && attack == 0f;

        float timeRate = GetFloatAttr(doc, skill, "timeRate", 1.0f);
        if (timeRate <= 0.05f || !float.IsFinite(timeRate))
            timeRate = 1.0f;
        int[]? stageDurations = ReadStageDurations(doc, action, timeRate);
        var impacts = ReadSkillImpacts(doc, skill, timeRate);
        var largestArea = impacts.SelectMany(impact => impact.Areas).OrderByDescending(area => area.Radius).FirstOrDefault();
        int hitDelayMs = impacts.FirstOrDefault()?.DelayMs ?? 0;
        float areaRange = largestArea.Radius;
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
            hitDelayMs, areaRange, largestArea.Angle > 0 ? largestArea.Angle : 360f, largestArea.Offset)
        {
            Impacts = impacts,
            HitOnRelease = type is "charge" or "movingCharge",
            MovesCaster = type == "evade",
            Projectile = ReadProjectile(doc, skill, skillId, timeRate)
        };
    }

    // Bullet rows provide timing and the visual skill ID. Their range and collision radius require separate evidence.
    private static readonly Dictionary<int, (float Range, float Radius)> ProjectileGeometryByCategory = new()
    {
        [5001] = (1800f, 45f)
    };

    private static ProjectileSpec? ReadProjectile(DataCenterDocument doc, DcElement skill, uint skillId, float timeRate)
    {
        var bullet = doc.GetChildren(skill).FirstOrDefault(element => doc.GetName(element.NameIndex) == "Bullet");
        float flightMs = GetFloatAttr(doc, bullet, "flyingDuration");
        int visualSkill = GetIntAttr(doc, bullet, "shotSkill");
        if (!(flightMs > 0) || visualSkill <= 0 || (uint)GetIntAttr(doc, bullet, "startSkill") != skillId)
            return null;

        foreach (string token in GetStringAttr(doc, skill, "category").Split(','))
        {
            if (!int.TryParse(token, CultureInfo.InvariantCulture, out int category)
                || !ProjectileGeometryByCategory.TryGetValue(category, out var geometry))
                continue;

            float detachMs = GetFloatAttr(doc, bullet, "detachTime");
            return new ProjectileSpec(geometry.Range * 1000f * timeRate / flightMs, geometry.Range, geometry.Radius,
                Math.Max(0, (int)MathF.Round(detachMs / timeRate)), (uint)visualSkill);
        }
        return null;
    }

    internal static bool TryParseClassId(string className, out int classId)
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
                string rawPassive = GetStringAttr(doc, elem, "passiveSkillIdList");
                foreach (string token in rawPassive.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (uint.TryParse(token.Trim(), out uint sid))
                        Record(classId, 1, sid, false);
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
        var teleports = doc.GetSheets("TeleportData").SelectMany(doc.GetChildren).SelectMany(doc.GetChildren)
            .ToLookup(element => GetIntAttr(doc, element, "uniqueId"));
        foreach (var item in doc.GetSheets("WorkObjectData").SelectMany(doc.GetChildren))
        {
            int id = GetIntAttr(doc, item, "templateId");
            int quest = GetIntAttr(doc, item, "isForQuestId");
            if (quest <= 0 || !positions.TryGetValue(id, out var locations) || locations.Count == 0)
                continue;
            int first = GetIntAttr(doc, item, "firstTaskId");
            int last = GetIntAttr(doc, item, "lastTaskId");
            var binding = WorkObjectBindings.GetValueOrDefault(id);
            int teleportId = doc.GetChildren(item).Where(child => doc.GetName(child.NameIndex) == "WorkGroup")
                .SelectMany(doc.GetChildren).Where(effect => GetStringAttr(doc, effect, "type") == "teleport")
                .Select(effect => GetIntAttr(doc, effect, "teleportId")).FirstOrDefault();
            if (teleportId == 0)
                teleportId = binding.TeleportId;
            var nextTaskPosition = ResolveWorkObjectDestination(quest, first, last, locations);
            QuestPosition? destination = teleportId > 0
                ? ResolveWorkTeleport(doc, teleports[teleportId].FirstOrDefault(), nextTaskPosition)
                : nextTaskPosition;
            var script = doc.GetChildren(item).FirstOrDefault(child => doc.GetName(child.NameIndex) == "ActionScript");
            AddWorkObject(new QuestWorkObject(id, quest, first, last,
                GetIntAttr(doc, item, "prepareDuration"), locations.Distinct().ToArray())
            {
                SocialMotionId = GetIntAttr(doc, item, "socialMotionId"),
                VisualNpc = binding.VisualNpc,
                StartScriptId = (uint)Math.Max(0, GetIntAttr(doc, script, "start")),
                EndScriptId = (uint)Math.Max(0, GetIntAttr(doc, script, "end")),
                Destination = destination
            });
        }
    }

    // GF exports the visual NPC and teleport records separately from the work effect.
    private static readonly Dictionary<int, (QuestNpc? VisualNpc, int TeleportId)> WorkObjectBindings = new()
    {
        [81813] = (new(599, 202), 5990200)
    };

    private static QuestPosition? ResolveWorkTeleport(DataCenterDocument doc, DcElement teleport, QuestPosition? nextTaskPosition)
    {
        int zone = GetIntAttr(doc, teleport, "continentId");
        if (zone <= 0)
            return null;

        string[] fields = GetStringAttr(doc, teleport, "pos").Split(',');
        if (fields.Length == 3 && float.TryParse(fields[0], CultureInfo.InvariantCulture, out float x)
            && float.TryParse(fields[1], CultureInfo.InvariantCulture, out float y)
            && float.TryParse(fields[2], CultureInfo.InvariantCulture, out float z)
            && float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z))
            return new QuestPosition(zone, x, y, z);

        return nextTaskPosition?.ZoneId == zone ? nextTaskPosition : null;
    }

    private QuestPosition? ResolveWorkObjectDestination(int questId, int firstTaskId, int lastTaskId, List<QuestPosition> locations)
    {
        if (FindQuest(questId) is not { } quest || locations.Count == 0)
            return null;

        int sourceZone = locations[0].ZoneId;
        var workTask = quest.Tasks.FirstOrDefault(t => t.Id >= firstTaskId && t.Id <= lastTaskId && t.Kind == QuestTaskKind.WorkObject);
        if (workTask is null)
            return null;

        // 1. Check the next positioned task in the same quest (walking past intermediate event steps)
        int? cursor = workTask.NextId;
        for (int hops = 0; hops < 6 && cursor is { } nextId; hops++)
        {
            var nextTask = quest.FindTask(nextId);
            if (nextTask is null) break;
            if (nextTask.Position is { } pos && pos.ZoneId != sourceZone)
                return pos;
            if (nextTask.Kind != QuestTaskKind.Unsupported)
                break;
            cursor = nextTask.NextId;
        }

        // 2. If this WorkObject ends the quest, check auto-chained follow-up quests for a cross-zone start
        if (workTask.NextId is null)
        {
            foreach (var followUp in GetAutoChainedQuests(questId))
            {
                var firstPos = followUp.Tasks.Select(t => t.Position).FirstOrDefault(p => p is not null);
                if (firstPos is { } pos && pos.ZoneId != sourceZone)
                    return pos;
            }
        }

        return null;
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
