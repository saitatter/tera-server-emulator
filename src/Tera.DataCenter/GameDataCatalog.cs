// SPDX-License-Identifier: AGPL-3.0-only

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

/// <summary>
/// High-level game data catalog extracted from DataCenter_Final_EUR.dat (GF 115.02).
/// Indexes real class skill IDs (by character templateId) and NPC/monster templates.
/// </summary>
public sealed class GameDataCatalog
{
    private readonly Dictionary<uint, List<uint>> _skillsByTemplate = new();
    private readonly Dictionary<(int HuntingZoneId, int TemplateId), NpcTemplateInfo> _npcs = new();

    public uint DataCenterVersion { get; private set; }
    public int SkillTemplateCount => _skillsByTemplate.Count;
    public int NpcTemplateCount => _npcs.Count;

    public static GameDataCatalog Empty { get; } = new();

    public static GameDataCatalog LoadFromEncryptedFile(string path)
    {
        var doc = DataCenterReader.LoadEncryptedFile(path, DataCenterCrypto.Gf115Key, DataCenterCrypto.Gf115Iv);
        return BuildFromDocument(doc);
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

        // 3. Index SkillData by player templateId (picking Lv01 / base rank skills: id % 100 == 0)
        var seenPerTemplate = new Dictionary<uint, HashSet<uint>>();
        foreach (var sheet in doc.GetSheets("SkillData"))
        {
            foreach (var skill in doc.GetChildren(sheet))
            {
                uint templateId = (uint)GetIntAttr(doc, skill, "templateId");
                uint skillId = (uint)GetIntAttr(doc, skill, "id");
                if (templateId < 10000 || templateId > 20000 || skillId == 0)
                    continue;

                // Base skill rank (xx0100) to avoid flooding S_SKILL_LIST with combo sub-stages
                if (skillId % 100 != 0)
                    continue;

                if (!seenPerTemplate.TryGetValue(templateId, out var set))
                {
                    set = new HashSet<uint>();
                    seenPerTemplate[templateId] = set;
                    catalog._skillsByTemplate[templateId] = new List<uint>();
                }

                if (set.Add(skillId))
                {
                    catalog._skillsByTemplate[templateId].Add(skillId);
                }
            }
        }

        foreach (var list in catalog._skillsByTemplate.Values)
            list.Sort();

        return catalog;
    }

    public IReadOnlyList<uint> GetStarterSkills(uint templateId, int maxCount = 24)
    {
        if (_skillsByTemplate.TryGetValue(templateId, out var list) && list.Count > 0)
        {
            return list.Count <= maxCount ? list : list.GetRange(0, maxCount);
        }

        // Fallback when running without DataCenter_Final_EUR.dat
        return [10100u, 20100u, 30100u, 40100u];
    }

    public bool TryGetNpc(int huntingZoneId, int templateId, out NpcTemplateInfo? npc) =>
        _npcs.TryGetValue((huntingZoneId, templateId), out npc);

    public IEnumerable<NpcTemplateInfo> FindNpcsByZone(int huntingZoneId, int limit = 10) =>
        _npcs.Values
            .Where(n => n.HuntingZoneId == huntingZoneId && n.ShapeId > 0 && !string.IsNullOrEmpty(n.Name))
            .Take(limit);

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
