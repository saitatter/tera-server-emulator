// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;

namespace Tera.DataCenter;

public sealed partial class GameDataCatalog
{
    private void ReadVillagerServices(DataCenterDocument doc)
    {
        var titles = new Dictionary<(int Hz, int Tid), string>();
        foreach (var sheet in doc.GetSheets("StrSheet_Npc"))
        {
            foreach (var hzElem in doc.GetChildren(sheet))
            {
                int hz = GetIntAttr(doc, hzElem, "id");
                if (hz <= 0)
                    continue;
                foreach (var entry in doc.GetChildren(hzElem))
                {
                    int tid = GetIntAttr(doc, entry, "templateId");
                    string title = GetStringAttr(doc, entry, "title").Trim();
                    if (tid > 0 && title.Length > 0)
                        titles[(hz, tid)] = title;
                }
            }
        }

        var menuNpcs = new HashSet<(int Hz, int Tid)>();
        foreach (var sheet in doc.GetSheets("VillagerMenu"))
        {
            foreach (var elem in doc.GetChildren(sheet))
            {
                string[] parts = GetStringAttr(doc, elem, "id").Split(',');
                if (parts.Length == 2
                    && int.TryParse(parts[0].Trim(), out int hz)
                    && int.TryParse(parts[1].Trim(), out int tid)
                    && hz > 0 && tid > 0)
                    menuNpcs.Add((hz, tid));
            }
        }

        foreach (var key in menuNpcs.Concat(titles.Keys).Distinct())
        {
            string title = titles.GetValueOrDefault(key) ?? string.Empty;
            string name = _npcs.TryGetValue(key, out var npc) ? npc.Name : string.Empty;
            var services = ClassifyVillagerServices(title, name);
            if (services == VillagerServiceKind.None)
                continue;
            _villagerServices[new QuestNpc(key.Hz, key.Tid)] = new VillagerServiceInfo(key.Hz, key.Tid, services, title);
        }
    }

    private static VillagerServiceKind ClassifyVillagerServices(string title, string name)
    {
        var kind = VillagerServiceKind.None;
        if (title.Contains("Crystal", StringComparison.OrdinalIgnoreCase))
            kind |= VillagerServiceKind.CrystalMerchant | VillagerServiceKind.Merchant;
        if (title.Contains("Specialty", StringComparison.OrdinalIgnoreCase))
            kind |= VillagerServiceKind.SpecialtyStore | VillagerServiceKind.Merchant;
        if (title.Contains("Merchant", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Vendor", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Quartermaster", StringComparison.OrdinalIgnoreCase)
            || name.Contains("상인", StringComparison.Ordinal))
            kind |= VillagerServiceKind.Merchant;
        if (title.Contains("Banker", StringComparison.OrdinalIgnoreCase)
            || name.Contains("창고", StringComparison.Ordinal))
            kind |= VillagerServiceKind.Banker;
        if (title.Contains("Parcel", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Post", StringComparison.OrdinalIgnoreCase)
            || name.Contains("우편", StringComparison.Ordinal))
            kind |= VillagerServiceKind.Parcel;
        if (title.Contains("Broker", StringComparison.OrdinalIgnoreCase)
            || name.Contains("거래중개", StringComparison.Ordinal))
            kind |= VillagerServiceKind.Broker;
        if (title.Contains("Flight", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Pegasus", StringComparison.OrdinalIgnoreCase)
            || name.Contains("페가수스", StringComparison.Ordinal))
            kind |= VillagerServiceKind.FlightMaster;
        if (title.Contains("Teleportal", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Teleport", StringComparison.OrdinalIgnoreCase)
            || name.Contains("차원의 마법석", StringComparison.Ordinal))
            kind |= VillagerServiceKind.Teleportal;
        if (title.Contains("Tactics Instructor", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Skill", StringComparison.OrdinalIgnoreCase)
            || name.Contains("교관", StringComparison.Ordinal))
            kind |= VillagerServiceKind.SkillTrainer;
        if (title.Contains("Guild", StringComparison.OrdinalIgnoreCase)
            || name.Contains("길드", StringComparison.Ordinal))
            kind |= VillagerServiceKind.GuildManager;
        return kind;
    }

    private void ReadCrestsAndPassivities(DataCenterDocument doc)
    {
        foreach (var sheet in doc.GetSheets("CrestCostData"))
        {
            foreach (var elem in doc.GetChildren(sheet))
            {
                int level = GetIntAttr(doc, elem, "level");
                int maxPoints = GetIntAttr(doc, elem, "maxLimitPoint");
                if (level > 0 && maxPoints > 0)
                    _crestMaxPointsByLevel[level] = maxPoints;
            }
        }

        var referencedPassivities = new HashSet<int>();
        foreach (var sheet in doc.GetSheets("CrestData"))
        {
            foreach (var elem in doc.GetChildren(sheet))
            {
                int id = GetIntAttr(doc, elem, "id");
                if (id <= 0 || !TryParseClassId(GetStringAttr(doc, elem, "class"), out int cls))
                    continue;
                int reqLevel = Math.Max(1, GetIntAttr(doc, elem, "level", 20));
                int takePoint = Math.Max(1, GetIntAttr(doc, elem, "takePoint", 3));
                int passivityLink = GetIntAttr(doc, elem, "passivityLink");
                _crests[id] = new CrestTemplateInfo(id, cls, reqLevel, takePoint, passivityLink);
                if (passivityLink > 0)
                    referencedPassivities.Add(passivityLink);
            }
        }

        foreach (var sheet in doc.GetSheets("Passivity"))
        {
            foreach (var elem in doc.GetChildren(sheet))
            {
                int id = GetIntAttr(doc, elem, "id");
                if (id <= 0 || !referencedPassivities.Contains(id))
                    continue;
                int type = GetIntAttr(doc, elem, "type");
                int method = GetIntAttr(doc, elem, "method");
                float val = GetFloatAttr(doc, elem, "value");
                int cond = GetIntAttr(doc, elem, "condition");
                if (float.IsFinite(val))
                    _passivities[id] = new PassivityInfo(id, type, method, val, cond);
            }
        }
    }

    private void ReadPegasusRoutes(DataCenterDocument doc)
    {
        var pathContinent = new Dictionary<int, int>();
        foreach (var sheet in doc.GetSheets("PegasusPaths"))
        {
            foreach (var path in doc.GetChildren(sheet))
            {
                int index = GetIntAttr(doc, path, "index");
                if (index <= 0)
                    continue;
                foreach (var stage in doc.GetChildren(path))
                {
                    int cont = GetIntAttr(doc, stage, "continentId");
                    if (cont > 0)
                        pathContinent[index] = cont;
                }
            }
        }

        var seen = new HashSet<(int Dest, int Path)>();
        var routes = new List<PegasusRouteInfo>();
        foreach (var sheet in doc.GetSheets("PegasusRiderData"))
        {
            foreach (var rider in doc.GetChildren(sheet))
            {
                foreach (var dest in doc.GetChildren(rider))
                {
                    int destRegion = GetIntAttr(doc, dest, "destinationRegionId");
                    int pegId = GetIntAttr(doc, dest, "pegasusId");
                    int pathId = GetIntAttr(doc, dest, "pegasusPathId");
                    if (destRegion <= 0 || pathId <= 0 || !seen.Add((destRegion, pathId)))
                        continue;
                    routes.Add(new PegasusRouteInfo(destRegion, pegId, pathId, pathContinent.GetValueOrDefault(pathId)));
                }
            }
        }
        _pegasusRoutes = routes.ToArray();
    }

    private void ReadCraftingRecipes(DataCenterDocument doc)
    {
        foreach (string sheetName in new[] { "ItemProduceRecipe", "ItemExtractRecipe" })
        {
            foreach (var sheet in doc.GetSheets(sheetName))
            {
                foreach (var elem in doc.GetChildren(sheet))
                {
                    int id = GetIntAttr(doc, elem, "id");
                    if (id <= 0)
                        continue;
                    int categoryId = GetIntAttr(doc, elem, "categoryId");
                    int needSkillId = GetIntAttr(doc, elem, "needSkillId");
                    int needProf = GetIntAttr(doc, elem, "needSkillProf");

                    uint resultId = 0;
                    uint resultCount = 1;
                    uint critId = 0;
                    uint critCount = 0;
                    var materials = new List<QuestItemAmount>();

                    foreach (var child in doc.GetChildren(elem))
                    {
                        string name = doc.GetName(child.NameIndex);
                        if (name == "Result")
                        {
                            resultId = (uint)Math.Max(0, GetIntAttr(doc, child, "id"));
                            resultCount = (uint)Math.Max(1, GetIntAttr(doc, child, "count", 1));
                            critId = (uint)Math.Max(0, GetIntAttr(doc, child, "criticalItemId"));
                            critCount = (uint)Math.Max(0, GetIntAttr(doc, child, "criticalItemCount"));
                        }
                        else if (name == "Materials")
                        {
                            foreach (var mat in doc.GetChildren(child))
                            {
                                uint mid = (uint)Math.Max(0, GetIntAttr(doc, mat, "id"));
                                uint mcnt = (uint)Math.Max(1, GetIntAttr(doc, mat, "count", 1));
                                if (mid > 0)
                                    materials.Add(new QuestItemAmount(mid, mcnt));
                            }
                        }
                    }

                    if (resultId > 0 && materials.Count > 0)
                    {
                        _craftingRecipes[id] = new CraftingRecipeInfo(
                            id, categoryId, resultId, resultCount, critId, critCount,
                            needSkillId, needProf, materials.ToArray());
                    }
                }
            }
        }
    }

    private void ReadEnchantProfiles(DataCenterDocument doc)
    {
        foreach (var sheet in doc.GetSheets("EquipmentEnchantData"))
        {
            foreach (var container in doc.GetChildren(sheet))
            {
                foreach (var enchant in doc.GetChildren(container))
                {
                    int id = GetIntAttr(doc, enchant, "id");
                    if (id <= 0)
                        continue;
                    float atkRate = 1.03f;
                    float defRate = 1.03f;
                    float impRate = 1.03f;
                    float balRate = 1.03f;

                    foreach (var stat in doc.GetChildren(enchant))
                    {
                        if (doc.GetName(stat.NameIndex) != "BasicStat")
                            continue;
                        string kind = GetStringAttr(doc, stat, "kind");
                        float rate = GetFloatAttr(doc, stat, "rate", 1.03f);
                        if (!float.IsFinite(rate) || rate <= 0f)
                            continue;
                        switch (kind.ToLowerInvariant())
                        {
                            case "attack": atkRate = rate; break;
                            case "defense": defRate = rate; break;
                            case "impact": impRate = rate; break;
                            case "balance": balRate = rate; break;
                        }
                    }

                    _enchantProfiles[id] = new EnchantProfileInfo(id, atkRate, defRate, impRate, balRate);
                }
            }
        }
    }

    private void ReadInventoryExpansionCosts(DataCenterDocument doc)
    {
        var tiers = new List<InventoryExpansionTier>();
        foreach (var sheet in doc.GetSheets("InventoryExpansionCost"))
        {
            foreach (var list in doc.GetChildren(sheet))
            {
                if (!string.Equals(GetStringAttr(doc, list, "expansionItemType"), "INC_INVEN_SLOT", StringComparison.OrdinalIgnoreCase))
                    continue;
                int step = 0;
                foreach (var child in doc.GetChildren(list))
                {
                    if (doc.GetName(child.NameIndex) != "GoldCostList")
                        continue;
                    foreach (var cost in doc.GetChildren(child))
                    {
                        long gold = GetIntAttr(doc, cost, "cost");
                        if (gold <= 0)
                            long.TryParse(GetStringAttr(doc, cost, "cost"), CultureInfo.InvariantCulture, out gold);
                        if (gold > 0)
                            tiers.Add(new InventoryExpansionTier(++step, gold));
                    }
                }
            }
        }
        _inventoryExpansionTiers = tiers.ToArray();
    }

    private void ReadSkillPolishing(DataCenterDocument doc)
    {
        var costs = new Dictionary<int, (long Gold, int Sp)>();
        foreach (var sheet in doc.GetSheets("SkillPolishingEffectList"))
        {
            foreach (var eff in doc.GetChildren(sheet))
            {
                int id = GetIntAttr(doc, eff, "id");
                if (id <= 0 || costs.ContainsKey(id))
                    continue;
                foreach (var child in doc.GetChildren(eff))
                {
                    if (doc.GetName(child.NameIndex) != "Cost")
                        continue;
                    long money = GetIntAttr(doc, child, "money");
                    int sp = GetIntAttr(doc, child, "sp", 1);
                    costs[id] = (Math.Max(0, money), Math.Max(0, sp));
                    break;
                }
            }
        }

        foreach (var sheet in doc.GetSheets("SkillPolishingList"))
        {
            foreach (var elem in doc.GetChildren(sheet))
            {
                int id = GetIntAttr(doc, elem, "id");
                if (id <= 0 || !TryParseClassId(GetStringAttr(doc, elem, "usableClass"), out int cls))
                    continue;
                int reqLevel = Math.Max(1, GetIntAttr(doc, elem, "requiredLevel", 66));
                int reqSkill = GetIntAttr(doc, elem, "requiredSkillId");
                int effectDataId = 0;
                foreach (var child in doc.GetChildren(elem))
                {
                    if (doc.GetName(child.NameIndex) == "SkillPolishingEffect")
                    {
                        effectDataId = GetIntAttr(doc, child, "dataId");
                        if (effectDataId > 0) break;
                    }
                }
                var (gold, sp) = costs.GetValueOrDefault(effectDataId);
                _skillPolishing[id] = new SkillPolishingInfo(id, cls, reqLevel, reqSkill, effectDataId, gold, sp);
            }
        }
    }
}
