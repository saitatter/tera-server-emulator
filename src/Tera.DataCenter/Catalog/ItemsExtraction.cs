// SPDX-License-Identifier: AGPL-3.0-only

using System.Text;

namespace Tera.DataCenter;

public sealed partial class GameDataCatalog
{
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
                    || linkSkillId > 0
                    || _shopItemsById.ContainsKey(id)
                    || category.StartsWith("style_", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(category, "underwear", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(category, "skillbook", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(combatType, "GET_SERVANT", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(combatType, "POTION", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(combatType, "DISPEL", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(combatType, "TELEPORT", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(combatType, "SKILLBOOK", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(combatType, "BOX", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(combatType, "CAMPFIRE", StringComparison.OrdinalIgnoreCase);
                if (!keep)
                    continue;

                string name = names.GetValueOrDefault(id) ?? $"Item #{id}";
                _itemUseInfo[id] = new ItemUseInfo(id, name, category, combatType, linkSkillId, vehicleId);
                if (linkSkillId > 0 && vehicleId > 0)
                    _mountVehiclesBySkillId[(uint)linkSkillId] = vehicleId;
            }
        }
    }

    private void ReadEquipmentStats(DataCenterDocument doc)
    {
        var byEquipmentId = new Dictionary<int, (int MinAtk, int MaxAtk, int Def, int Impact, int Balance, int Level)>();
        foreach (var sheet in doc.GetSheets("EquipmentData"))
        {
            foreach (var elem in doc.GetChildren(sheet))
            {
                int eqId = GetIntAttr(doc, elem, "equipmentId");
                if (eqId <= 0)
                    continue;
                byEquipmentId[eqId] = (
                    Math.Max(0, GetIntAttr(doc, elem, "minAtk")),
                    Math.Max(0, GetIntAttr(doc, elem, "maxAtk")),
                    Math.Max(0, GetIntAttr(doc, elem, "def")),
                    Math.Max(0, GetIntAttr(doc, elem, "impact")),
                    Math.Max(0, GetIntAttr(doc, elem, "balance")),
                    Math.Max(0, GetIntAttr(doc, elem, "level")));
            }
        }

        foreach (var sheet in doc.GetSheets("ItemData"))
        {
            foreach (var elem in doc.GetChildren(sheet))
            {
                int id = GetIntAttr(doc, elem, "id");
                if (id <= 0)
                    continue;
                int linkEqId = GetIntAttr(doc, elem, "linkEquipmentId");
                int coolTime = Math.Max(0, GetIntAttr(doc, elem, "coolTime"));
                int itemLevel = Math.Max(0, GetIntAttr(doc, elem, "level"));
                bool hasEq = (linkEqId > 0 && byEquipmentId.TryGetValue(linkEqId, out var eq))
                    || byEquipmentId.TryGetValue(id, out eq);
                if (!hasEq && coolTime == 0)
                    continue;

                _equipmentStats[id] = new EquipmentStatsInfo(
                    id,
                    hasEq ? eq.MinAtk : 0,
                    hasEq ? eq.MaxAtk : 0,
                    hasEq ? eq.Def : 0,
                    hasEq ? eq.Impact : 0,
                    hasEq ? eq.Balance : 0,
                    hasEq && eq.Level > 0 ? eq.Level : itemLevel,
                    coolTime);
            }
        }
    }

    private void ReadAbnormalities(DataCenterDocument doc)
    {
        foreach (var sheet in doc.GetSheets("Abnormality"))
        {
            foreach (var elem in doc.GetChildren(sheet))
            {
                int id = GetIntAttr(doc, elem, "id");
                if (id <= 0)
                    continue;
                bool isBuff = GetBoolAttr(doc, elem, "isBuff");
                bool infinity = GetBoolAttr(doc, elem, "infinity");
                long timeMs = GetIntAttr(doc, elem, "time");
                if (timeMs <= 0)
                    timeMs = infinity ? 600_000L : 60_000L;

                int speedBonus = 0;
                int powerBonus = 0;
                int enduranceBonus = 0;
                int periodicHpDelta = 0;
                int tickIntervalMs = 0;

                foreach (var child in doc.GetChildren(elem))
                {
                    if (doc.GetName(child.NameIndex) != "AbnormalityEffect")
                        continue;
                    int type = GetIntAttr(doc, child, "type");
                    int method = GetIntAttr(doc, child, "method");
                    float value = GetFloatAttr(doc, child, "value");
                    int tickSec = GetIntAttr(doc, child, "tickInterval");
                    if (!float.IsFinite(value))
                        continue;

                    switch (type)
                    {
                        case 5 or 27:
                            speedBonus += method == 3
                                ? (int)MathF.Round((value - 1f) * 150f)
                                : (int)MathF.Round(value);
                            break;
                        case 3:
                            powerBonus += method == 3
                                ? (int)MathF.Round((value - 1f) * 50f)
                                : (int)MathF.Round(value);
                            break;
                        case 4:
                            enduranceBonus += method == 3
                                ? (int)MathF.Round((value - 1f) * 50f)
                                : (int)MathF.Round(value);
                            break;
                        case 51 or 52 when tickSec > 0:
                            tickIntervalMs = Math.Max(1000, tickSec * 1000);
                            periodicHpDelta += (int)MathF.Round(value);
                            break;
                    }
                }

                // Store buffs with stat/HoT effects or common quest/campfire/consumable buffs.
                if (speedBonus == 0 && powerBonus == 0 && enduranceBonus == 0 && periodicHpDelta == 0 && !isBuff)
                    continue;

                _abnormalities[(uint)id] = new AbnormalityInfo(
                    (uint)id,
                    timeMs,
                    isBuff,
                    (short)Math.Clamp(speedBonus, -150, 300),
                    Math.Clamp(powerBonus, -200, 500),
                    Math.Clamp(enduranceBonus, -200, 500),
                    Math.Clamp(periodicHpDelta, -50_000, 50_000),
                    tickIntervalMs);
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
                var rewardItems = new List<QuestRewardItem>();
                void CollectRewardItems(DcElement elem)
                {
                    string elemName = doc.GetName(elem.NameIndex);
                    if (elemName is "Reward" or "RewardItem" or "Attributes" or "Item")
                    {
                        int itemId = GetIntAttr(doc, elem, "templateId");
                        if (itemId <= 0)
                            itemId = GetIntAttr(doc, elem, "itemTemplateId");
                        if (itemId > 0)
                        {
                            int amount = GetIntAttr(doc, elem, "amount");
                            if (amount <= 0) amount = GetIntAttr(doc, elem, "itemAmount");
                            if (amount <= 0) amount = GetIntAttr(doc, elem, "quantity");
                            if (amount <= 0) amount = GetIntAttr(doc, elem, "count");
                            rewardItems.Add(new QuestRewardItem((uint)itemId, (uint)Math.Max(1, amount)));
                        }
                    }
                    foreach (var sub in doc.GetChildren(elem))
                        CollectRewardItems(sub);
                }
                foreach (var sub in doc.GetChildren(child))
                {
                    string subName = doc.GetName(sub.NameIndex);
                    if (subName is "Reward" or "Rewards" or "RewardList")
                        CollectRewardItems(sub);
                }
                yield return new AchievementTemplate(id, GetStringAttr(doc, child, "classes"), questId)
                {
                    RewardItems = rewardItems.ToArray()
                };
            }
        }
    }
}
