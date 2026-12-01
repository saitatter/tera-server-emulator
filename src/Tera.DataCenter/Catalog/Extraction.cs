// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;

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
        catalog.ReadEquipmentStats(doc);
        catalog.ReadAbnormalities(doc);
        catalog.ReadVillagerServices(doc);
        catalog.ReadCrestsAndPassivities(doc);
        catalog.ReadPegasusRoutes(doc);
        catalog.ReadCraftingRecipes(doc);
        catalog.ReadEnchantProfiles(doc);
        catalog.ReadInventoryExpansionCosts(doc);
        catalog.ReadSkillPolishing(doc);

        return catalog;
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
