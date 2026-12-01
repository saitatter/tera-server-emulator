// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Tera.DataCenter;

public sealed partial class GameDataCatalog
{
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
        string ambientNpcsPath = Path.Combine(cacheDir, "ambient_npcs.json");

        if (File.Exists(metaPath) && File.Exists(skillsPath) && File.Exists(playerSkillsPath) && File.Exists(npcsPath)
            && File.Exists(spawnsPath) && File.Exists(questsPath) && File.Exists(workObjectsPath)
            && File.Exists(questCollectionsPath) && File.Exists(villagerDialoguesPath)
            && File.Exists(achievementsPath) && File.Exists(shopItemsPath)
            && File.Exists(classSkillsPath) && File.Exists(itemUsePath) && File.Exists(npcSkillsPath) && File.Exists(ambientNpcsPath)
            && File.Exists(Path.Combine(cacheDir, "teleports.json")) && File.ReadLines(metaPath).Contains(CacheSchema))
        {
            return LoadFromDirectory(cacheDir);
        }

        if (!File.Exists(dataCenterPath))
        {
            if (File.Exists(metaPath))
                throw new FileNotFoundException("The generated catalog must be rebuilt from the client DataCenter.", dataCenterPath);
            return Directory.Exists(cacheDir) ? LoadFromDirectory(cacheDir) : Empty;
        }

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
            sw.WriteLine("hunting_zone_id\ttemplate_id\tshape_id\tlevel\tmax_hp\tscale\tvillager\tname\tappear_quest_id\tappear_quest_task_id\thide_quest_id\thide_quest_task_id\texp\thide_at_task_start");
            foreach (var n in _npcs.Values.OrderBy(x => x.HuntingZoneId).ThenBy(x => x.TemplateId))
            {
                string safeName = n.Name.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
                sw.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{n.HuntingZoneId}\t{n.TemplateId}\t{n.ShapeId}\t{n.Level}\t{n.MaxHp}\t{n.Scale:F3}\t{(n.IsVillager ? 1 : 0)}\t{safeName}\t{n.AppearQuestId}\t{n.AppearQuestTaskId}\t{n.HideQuestId}\t{n.HideQuestTaskId}\t{n.Exp}\t{(n.HideAtTaskStart ? 1 : 0)}"));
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
        WriteJson("teleports.json", _teleports.Values.OrderBy(teleport => teleport.Id));
        WriteJson("work_objects.json", _workObjects.Values.OrderBy(obj => obj.TemplateId));
        WriteJson("quest_collections.json", _questCollections.Values.OrderBy(collection => collection.TemplateId));
        WriteJson("villager_dialogues.json", _villagerDialogues.Values.OrderBy(dialog => dialog.HuntingZoneId).ThenBy(dialog => dialog.TemplateId));
        WriteJson("achievements.json", _achievements);
        WriteJson("shop_items.json", _shopItems);
        WriteJson("class_skills.json", _classSkills);
        WriteJson("player_skills.json", _playerSkills.Values.OrderBy(skill => skill.TemplateId).ThenBy(skill => skill.SkillId));
        WriteJson("item_use.json", _itemUseInfo.Values.OrderBy(i => i.TemplateId));
        WriteJson("equipment_stats.json", _equipmentStats.Values.OrderBy(i => i.ItemId));
        WriteJson("abnormalities.json", _abnormalities.Values.OrderBy(a => a.Id));
        WriteJson("villager_services.json", _villagerServices.Values.OrderBy(v => v.HuntingZoneId).ThenBy(v => v.TemplateId));
        WriteJson("crests.json", _crests.Values.OrderBy(c => c.Id));
        WriteJson("crest_max_points.json", _crestMaxPointsByLevel);
        WriteJson("passivities.json", _passivities.Values.OrderBy(p => p.Id));
        WriteJson("pegasus_routes.json", _pegasusRoutes);
        WriteJson("crafting_recipes.json", _craftingRecipes.Values.OrderBy(r => r.Id));
        WriteJson("enchant_profiles.json", _enchantProfiles.Values.OrderBy(e => e.Id));
        WriteJson("inventory_expansion.json", _inventoryExpansionTiers);
        WriteJson("skill_polishing.json", _skillPolishing.Values.OrderBy(s => s.Id));
        WriteJson("npc_skills.json", _npcAttackSkills.OrderBy(kv => kv.Key.HuntingZoneId).ThenBy(kv => kv.Key.TemplateId)
            .Select(kv => new NpcAttackSkillSet(kv.Key.HuntingZoneId, kv.Key.TemplateId, kv.Value)));
        WriteJson("ambient_npcs.json", _ambientNpcsByZone.OrderBy(zone => zone.Key).SelectMany(zone => zone.Value));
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
                    appearQuest, appearTask, hideQuest, hideTask, exp) { HideAtTaskStart = parts.Length > 13 && parts[13] == "1" };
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

        string ambientNpcsPath = Path.Combine(cacheDir, "ambient_npcs.json");
        if (File.Exists(ambientNpcsPath))
        {
            using var file = File.OpenRead(ambientNpcsPath);
            foreach (var placement in JsonSerializer.Deserialize<AmbientNpcPlacement[]>(file) ?? [])
                catalog.AddAmbientNpcPlacement(placement);
        }

        string questsPath = Path.Combine(cacheDir, "quests.json");
        if (File.Exists(questsPath))
        {
            using var file = File.OpenRead(questsPath);
            foreach (var quest in JsonSerializer.Deserialize<QuestTemplateInfo[]>(file) ?? [])
                catalog.AddQuest(quest);
        }

        string teleportsPath = Path.Combine(cacheDir, "teleports.json");
        if (File.Exists(teleportsPath))
        {
            using var file = File.OpenRead(teleportsPath);
            foreach (var teleport in JsonSerializer.Deserialize<WorldTeleport[]>(file) ?? [])
                catalog._teleports[teleport.Id] = teleport;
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
        string equipStatsPath = Path.Combine(cacheDir, "equipment_stats.json");
        if (File.Exists(equipStatsPath))
        {
            using var file = File.OpenRead(equipStatsPath);
            catalog.SetEquipmentStats(JsonSerializer.Deserialize<EquipmentStatsInfo[]>(file) ?? []);
        }
        string abnormalitiesPath = Path.Combine(cacheDir, "abnormalities.json");
        if (File.Exists(abnormalitiesPath))
        {
            using var file = File.OpenRead(abnormalitiesPath);
            catalog.SetAbnormalities(JsonSerializer.Deserialize<AbnormalityInfo[]>(file) ?? []);
        }
        LoadArray<VillagerServiceInfo>("villager_services.json", v => catalog._villagerServices[new QuestNpc(v.HuntingZoneId, v.TemplateId)] = v);
        LoadArray<CrestTemplateInfo>("crests.json", c => catalog._crests[c.Id] = c);
        string crestPtsPath = Path.Combine(cacheDir, "crest_max_points.json");
        if (File.Exists(crestPtsPath))
        {
            using var file = File.OpenRead(crestPtsPath);
            foreach (var (lvl, pts) in JsonSerializer.Deserialize<Dictionary<int, int>>(file) ?? [])
                catalog._crestMaxPointsByLevel[lvl] = pts;
        }
        LoadArray<PassivityInfo>("passivities.json", p => catalog._passivities[p.Id] = p);
        string pegPath = Path.Combine(cacheDir, "pegasus_routes.json");
        if (File.Exists(pegPath))
        {
            using var file = File.OpenRead(pegPath);
            catalog._pegasusRoutes = JsonSerializer.Deserialize<PegasusRouteInfo[]>(file) ?? [];
        }
        LoadArray<CraftingRecipeInfo>("crafting_recipes.json", r => catalog._craftingRecipes[r.Id] = r);
        LoadArray<EnchantProfileInfo>("enchant_profiles.json", e => catalog._enchantProfiles[e.Id] = e);
        string invExpPath = Path.Combine(cacheDir, "inventory_expansion.json");
        if (File.Exists(invExpPath))
        {
            using var file = File.OpenRead(invExpPath);
            catalog._inventoryExpansionTiers = JsonSerializer.Deserialize<InventoryExpansionTier[]>(file) ?? [];
        }
        LoadArray<SkillPolishingInfo>("skill_polishing.json", s => catalog._skillPolishing[s.Id] = s);

        void LoadArray<T>(string fileName, Action<T> add)
        {
            string p = Path.Combine(cacheDir, fileName);
            if (!File.Exists(p)) return;
            using var f = File.OpenRead(p);
            foreach (var item in JsonSerializer.Deserialize<T[]>(f) ?? [])
                add(item);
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
}
