// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    collections::{HashMap, HashSet},
    fs, io,
    path::Path,
};

use serde::{Deserialize, de::DeserializeOwned};

use crate::{Document, GF_IV, GF_KEY, ItemCatalog, Storefront, runtime_extraction, unpack};

#[derive(Default)]
pub struct RuntimeCatalog {
    pub items: ItemCatalog,
    quests: HashMap<i32, JournalQuest>,
    class_skills: HashMap<i32, Vec<SkillGrant>>,
    template_skills: HashMap<u32, Vec<u64>>,
    upgrades: HashMap<u32, UpgradeRule>,
    storefronts: Vec<Storefront>,
    companion_items: HashSet<u32>,
}

#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct UpgradeRule {
    #[serde(alias = "itemId")]
    pub item_id: u32,
    #[serde(alias = "materialId")]
    pub material_id: u32,
    #[serde(alias = "materialAmount")]
    pub material_amount: u32,
    #[serde(alias = "cost")]
    pub cost: i64,
    #[serde(alias = "maximumLevel")]
    pub maximum_level: u32,
}

#[derive(Deserialize)]
struct GameplayRules {
    #[serde(rename = "Upgrades", alias = "upgrades", default)]
    upgrades: Vec<UpgradeRule>,
    #[serde(rename = "Storefronts", alias = "storefronts", default)]
    storefronts: Vec<Storefront>,
    #[serde(rename = "Companions", alias = "companions", default)]
    companions: Vec<CompanionRegistration>,
}

#[derive(Deserialize)]
struct CompanionRegistration {
    #[serde(rename = "ItemId", alias = "itemId")]
    item_id: u32,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct JournalQuest {
    quest_id: i32,
    pub is_mission: bool,
    tasks: Vec<JournalTask>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct JournalTask {
    pub id: i32,
    next_id: Option<i32>,
    kind: u8,
    objectives: Vec<serde::de::IgnoredAny>,
}

impl JournalQuest {
    pub fn task(&self, id: i32) -> Option<&JournalTask> {
        if id > 0 {
            return self.tasks.iter().find(|task| task.id == id);
        }
        let mut current = self.tasks.first()?;
        while let Some(next) = current.next_id {
            if next <= current.id {
                return None;
            }
            current = self.tasks.iter().find(|task| task.id == next)?;
        }
        Some(current)
    }
}

impl JournalTask {
    pub fn objectives(&self) -> usize {
        self.objectives.len()
    }

    pub fn delivers_work_sample(&self) -> bool {
        self.kind == 4 // QuestTaskKind.DeliverWorkSample in the normalized cache.
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
pub(crate) struct SkillGrant {
    pub(crate) required_level: i32,
    pub(crate) skill_id: u64,
    pub(crate) is_active: bool,
    pub(crate) race: i32,
    pub(crate) gender: i32,
}

impl RuntimeCatalog {
    pub fn load(directory: &Path, datacenter: &Path) -> io::Result<Self> {
        let mut catalog = Self::from_cache(directory)?;
        let missing_items =
            catalog.items.categories.is_empty() || catalog.items.equipment.is_empty();
        let missing_skills = catalog.class_skills.is_empty();
        if (missing_items || missing_skills) && datacenter.is_file() {
            let document = Document::parse(unpack(fs::read(datacenter)?, &GF_KEY, &GF_IV)?)?;
            if missing_items {
                runtime_extraction::items(&document, &mut catalog.items)?;
            }
            if missing_skills {
                catalog.class_skills = runtime_extraction::skills(&document)?;
            }
        }
        Ok(catalog)
    }

    pub fn from_cache(directory: &Path) -> io::Result<Self> {
        let skill_table = match fs::read_to_string(directory.join("skills.tsv")) {
            Ok(data) => data,
            Err(error) if error.kind() == io::ErrorKind::NotFound => String::new(),
            Err(error) => return Err(error),
        };
        let template_skills = skill_table
            .lines()
            .skip(1)
            .filter_map(|line| {
                let (template, ids) = line.split_once('\t')?;
                let template = template.parse().ok()?;
                let ids = ids
                    .split(',')
                    .filter_map(|id| id.parse().ok())
                    .take(24)
                    .collect();
                Some((template, ids))
            })
            .collect();
        Ok(Self {
            items: ItemCatalog::from_cache(directory)?,
            quests: read_json::<Vec<JournalQuest>>(&directory.join("quests.json"))?
                .into_iter()
                .map(|quest| (quest.quest_id, quest))
                .collect(),
            class_skills: read_json(&directory.join("class_skills.json"))?,
            template_skills,
            upgrades: HashMap::new(),
            storefronts: Vec::new(),
            companion_items: HashSet::new(),
        })
    }

    pub fn load_gameplay_rules(&mut self, path: &Path) -> io::Result<()> {
        let file = fs::File::open(path)?;
        let rules: GameplayRules = serde_json::from_reader(io::BufReader::new(file))
            .map_err(|error| io::Error::new(io::ErrorKind::InvalidData, error))?;
        let mut upgrades = HashMap::new();
        for rule in rules.upgrades {
            if rule.item_id == 0
                || rule.material_id == 0
                || rule.item_id == rule.material_id
                || rule.material_amount == 0
                || rule.cost < 0
                || rule.maximum_level == 0
                || upgrades.insert(rule.item_id, rule).is_some()
            {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    "invalid or duplicate upgrade rule",
                ));
            }
        }
        for storefront in &rules.storefronts {
            storefront.validate()?;
        }
        let mut companion_items = HashSet::new();
        for companion in rules.companions {
            if companion.item_id == 0 || !companion_items.insert(companion.item_id) {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    "invalid or duplicate companion item",
                ));
            }
        }
        self.upgrades = upgrades;
        self.storefronts = rules.storefronts;
        self.companion_items = companion_items;
        Ok(())
    }

    pub fn upgrade(&self, item: u32) -> Option<UpgradeRule> {
        self.upgrades.get(&item).copied()
    }

    pub fn quest(&self, id: i32) -> Option<&JournalQuest> {
        self.quests.get(&id)
    }

    pub fn is_companion_item(&self, item: u32) -> bool {
        self.companion_items.contains(&item)
    }

    pub fn storefront(&self, zone_id: i32, position: [f32; 3]) -> Option<&Storefront> {
        self.storefronts
            .iter()
            .filter_map(|storefront| {
                storefront
                    .distance_in_range(zone_id, position)
                    .map(|distance| (distance, storefront))
            })
            .min_by(|(left, _), (right, _)| left.total_cmp(right))
            .map(|(_, storefront)| storefront)
    }

    pub fn granted_skills(
        &self,
        class: i32,
        level: i32,
        template: u32,
        race: i32,
        gender: i32,
    ) -> Vec<(u64, bool)> {
        let mut seen = std::collections::HashSet::new();
        let skills: Vec<_> = [class, -1]
            .into_iter()
            .filter_map(|class| self.class_skills.get(&class))
            .flatten()
            .filter(|skill| {
                skill.required_level <= level
                    && (skill.race < 0 || skill.race == race)
                    && (skill.gender < 0 || skill.gender == gender)
            })
            .map(|skill| (skill.skill_id, skill.is_active))
            .filter(|&skill| seen.insert(skill))
            .collect();
        if skills.is_empty() {
            self.template_skills
                .get(&template)
                .into_iter()
                .flatten()
                .map(|&id| (id, true))
                .collect()
        } else {
            skills
        }
    }
}

pub(crate) fn read_json<T: Default + DeserializeOwned>(path: &Path) -> io::Result<T> {
    match fs::File::open(path) {
        Ok(file) => serde_json::from_reader(io::BufReader::new(file)).map_err(|error| {
            io::Error::new(
                io::ErrorKind::InvalidData,
                format!("{}: {error}", path.display()),
            )
        }),
        Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(T::default()),
        Err(error) => Err(error),
    }
}
