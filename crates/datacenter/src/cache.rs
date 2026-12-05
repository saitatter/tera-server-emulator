// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    collections::{BTreeMap, HashMap, HashSet},
    fs, io,
    path::Path,
};

use serde::{Deserialize, Deserializer, Serialize, de::DeserializeOwned};

pub(crate) fn null_to_default<'de, D, T>(deserializer: D) -> Result<T, D::Error>
where
    D: Deserializer<'de>,
    T: Default + Deserialize<'de>,
{
    Ok(Option::<T>::deserialize(deserializer)?.unwrap_or_default())
}

use crate::{
    ActorTemplate, CombatCatalog, ConfiguredNpcRule, GatheringNode, ItemCatalog, QuestActor,
    QuestArea, Storefront,
};

#[derive(Default)]
pub struct RuntimeCatalog {
    pub items: ItemCatalog,
    pub combat: CombatCatalog,
    quests: HashMap<i32, JournalQuest>,
    encounters: HashMap<i32, BTreeMap<(i32, i32), Vec<EncounterSpawn>>>,
    opening_quests: HashMap<i32, OpeningQuest>,
    work_objects: HashMap<i32, QuestWorkObject>,
    work_headings: HashMap<i32, Vec<(QuestPosition, i16)>>,
    quest_collections: HashMap<i32, Vec<QuestPosition>>,
    quests_by_territory: HashMap<i32, Vec<i32>>,
    class_skills: HashMap<i32, Vec<SkillGrant>>,
    template_skills: HashMap<u32, Vec<u64>>,
    upgrades: HashMap<u32, UpgradeRule>,
    storefronts: Vec<Storefront>,
    companion_items: HashMap<u32, Option<ActorTemplate>>,
    gathering_nodes: HashMap<i32, Vec<GatheringNode>>,
    quest_actors: Vec<QuestActor>,
    quests_by_npc: HashMap<QuestNpc, Vec<i32>>,
    shop_items: Vec<ShopCatalogItem>,
    abnormalities: HashMap<u32, AbnormalityEntry>,
    crests: HashMap<i32, Crest>,
    passivities: HashMap<i32, Passivity>,
    crest_points: std::collections::BTreeMap<i32, i32>,
    achievements: Vec<Achievement>,
}

/// An achievement whose single condition is completing a quest.
#[derive(Clone, Default, Deserialize, Serialize)]
#[serde(rename_all = "PascalCase")]
pub struct Achievement {
    pub id: i32,
    #[serde(default)]
    pub classes: String,
    #[serde(default)]
    pub quest_id: i32,
    #[serde(default)]
    pub reward_items: Vec<QuestRewardItem>,
}

impl Achievement {
    /// Empty and `common` class lists apply to every class.
    pub fn eligible(&self, class: i32) -> bool {
        let classes = self.classes.trim();
        classes.is_empty()
            || classes.eq_ignore_ascii_case("common")
            || classes
                .split([',', '|'])
                .filter_map(|name| crate::runtime_extraction::class_index(name.trim()))
                .any(|index| index == class)
    }
}

/// A class skill the character has not reached yet.
pub struct LearnableSkill {
    pub skill_id: u64,
    pub is_active: bool,
    pub required_level: i32,
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct ShopCatalogItem {
    #[serde(alias = "templateId")]
    pub template_id: u32,
    #[serde(alias = "name", default, deserialize_with = "null_to_default")]
    pub name: String,
    #[serde(alias = "shopCategory", default, deserialize_with = "null_to_default")]
    pub shop_category: String,
    #[serde(alias = "rawCategory", default, deserialize_with = "null_to_default")]
    pub raw_category: String,
    #[serde(alias = "source", default, deserialize_with = "null_to_default")]
    pub source: String,
    #[serde(alias = "price", default, deserialize_with = "null_to_default")]
    pub price: u32,
    #[serde(alias = "amount", default = "default_shop_amount")]
    pub amount: u32,
}

fn default_shop_amount() -> u32 {
    1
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
    #[serde(rename = "GatheringNodes", alias = "gatheringNodes", default)]
    gathering_nodes: Vec<GatheringNode>,
    #[serde(rename = "QuestActors", alias = "questActors", default)]
    quest_actors: Vec<QuestActor>,
    #[serde(rename = "Npcs", alias = "npcs", default)]
    npcs: Vec<ConfiguredNpcRule>,
}

#[derive(Deserialize)]
struct CompanionRegistration {
    #[serde(rename = "ItemId", alias = "itemId")]
    item_id: u32,
    #[serde(rename = "Template", alias = "template", default)]
    template: Option<ActorTemplate>,
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Deserialize, Serialize)]
#[serde(rename_all = "PascalCase")]
pub struct QuestNpc {
    #[serde(alias = "huntingZoneId")]
    pub hunting_zone_id: u16,
    #[serde(alias = "templateId")]
    pub template_id: u32,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct JournalQuest {
    pub quest_id: i32,
    pub is_mission: bool,
    #[serde(default, deserialize_with = "null_to_default")]
    pub(crate) tasks: Vec<JournalTask>,
    #[serde(default, deserialize_with = "null_to_default")]
    pub title: String,
    #[serde(default)]
    pub start_npc: Option<QuestNpc>,
    #[serde(default, deserialize_with = "null_to_default")]
    pub offer_text_id: u32,
    #[serde(default, deserialize_with = "null_to_default")]
    pub rewards: Vec<Option<QuestReward>>,
    #[serde(default)]
    pub start_area: Option<QuestArea>,
    #[serde(default, deserialize_with = "null_to_default")]
    pub required_quest_id: i32,
    #[serde(default)]
    required_quest_ids: Vec<i32>,
    #[serde(default, deserialize_with = "null_to_default")]
    pub requires_explicit_start: bool,
    #[serde(default)]
    #[serde(alias = "BlockedBranch")]
    unavailable: bool,
    #[serde(default, deserialize_with = "null_to_default")]
    pub auto_complete: bool,
}

#[derive(Clone, Copy, PartialEq, Deserialize, Serialize)]
#[serde(rename_all = "PascalCase")]
pub struct QuestPosition {
    pub zone_id: i32,
    pub x: f32,
    pub y: f32,
    pub z: f32,
}

#[derive(Clone, Copy, PartialEq)]
pub struct EncounterSpawn {
    pub npc: QuestNpc,
    pub position: QuestPosition,
    pub heading: i16,
    pub delay_ms: u32,
    pub boss: bool,
}

#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OpeningQuest {
    zone_id: i32,
    pub quest_id: i32,
    #[serde(default)]
    pub movie_id: u32,
}

#[derive(Clone, Deserialize, Serialize)]
#[serde(rename_all = "PascalCase")]
pub struct QuestWorkObject {
    pub template_id: i32,
    pub quest_id: i32,
    pub first_task: i32,
    pub last_task: i32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub despawn_after_work: Option<bool>,
    #[serde(default, deserialize_with = "null_to_default")]
    pub prepare_ms: u64,
    #[serde(default, deserialize_with = "null_to_default")]
    pub locations: Vec<QuestPosition>,
    #[serde(default, deserialize_with = "null_to_default")]
    pub social_motion_id: i32,
    #[serde(default)]
    pub visual_npc: Option<QuestNpc>,
    #[serde(default, deserialize_with = "null_to_default")]
    pub start_script_id: u32,
    #[serde(default, deserialize_with = "null_to_default")]
    pub end_script_id: u32,
    #[serde(default, deserialize_with = "null_to_default")]
    pub departure_script_id: u32,
    #[serde(default)]
    pub destination: Option<QuestPosition>,
    #[serde(default)]
    pub teleport_heading: Option<i16>,
    #[serde(default, deserialize_with = "null_to_default")]
    pub grant_items: Vec<QuestItemAmount>,
    #[serde(default, deserialize_with = "null_to_default")]
    pub teleport_id: i32,
    #[serde(
        default,
        deserialize_with = "null_to_default",
        skip_serializing_if = "Vec::is_empty"
    )]
    pub outcomes: Vec<WorkOutcome>,
}

impl QuestWorkObject {
    /// GF `WorkObjectData@despawnAfterWork`; an absent flag despawns the object.
    pub fn stays_after_work(&self) -> bool {
        self.despawn_after_work == Some(false)
    }
}

#[derive(Clone, Deserialize, Serialize)]
#[serde(rename_all = "PascalCase")]
pub struct WorkOutcome {
    #[serde(alias = "probability")]
    pub probability: f32,
    #[serde(default, alias = "spawns")]
    pub spawns: Vec<WorkNpcSpawn>,
    #[serde(default, alias = "abnormalities")]
    pub abnormalities: Vec<WorkAreaAbnormality>,
}

#[derive(Clone, Deserialize, Serialize)]
#[serde(rename_all = "PascalCase")]
pub struct WorkNpcSpawn {
    #[serde(alias = "npc")]
    pub npc: QuestNpc,
    #[serde(alias = "count")]
    pub count: u32,
    #[serde(alias = "minDistance")]
    pub min_distance: f32,
    #[serde(alias = "maxDistance")]
    pub max_distance: f32,
}

#[derive(Clone, Copy, Deserialize, Serialize)]
#[serde(rename_all = "PascalCase")]
pub struct WorkAreaAbnormality {
    #[serde(alias = "id")]
    pub id: u32,
    #[serde(alias = "radius")]
    pub radius: f32,
}

#[derive(Clone, Copy, Default, Deserialize)]
#[serde(rename_all = "PascalCase")]
#[serde(default)]
pub struct AbnormalityStats {
    id: u32,
    duration_ms: i64,
    pub power_bonus: i32,
    pub endurance_bonus: i32,
    pub speed_bonus: i32,
    pub combat_speed_bonus: i32,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct AbnormalityEntry {
    #[serde(flatten)]
    stats: AbnormalityStats,
    #[serde(default)]
    tooltip_values: Vec<AbnormalityTooltipValue>,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "PascalCase")]
pub struct AbnormalityTooltipValue {
    pub effect_type: u32,
    pub value: f32,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Crest {
    id: i32,
    character_class: i32,
    required_level: i32,
    cost_points: i32,
    passivity_id: i32,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Passivity {
    id: i32,
    r#type: i32,
    method: i32,
    value: f32,
    condition: i32,
    #[serde(default)]
    skill_category: Option<i32>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct JournalTask {
    pub id: i32,
    pub next_id: Option<i32>,
    kind: u8,
    #[serde(default, deserialize_with = "null_to_default")]
    objectives: Vec<JournalObjective>,
    area: Option<QuestArea>,
    #[serde(default, deserialize_with = "null_to_default")]
    pub consumed_items: Vec<QuestItemAmount>,
    #[serde(default, deserialize_with = "null_to_default")]
    pub granted_items: Vec<QuestItemAmount>,
    #[serde(default, deserialize_with = "null_to_default")]
    pub restored_items: Vec<QuestItemAmount>,
    #[serde(default, deserialize_with = "null_to_default")]
    pub reward_group: i32,
    #[serde(default, deserialize_with = "null_to_default")]
    pub dialog_text_id: u32,
    #[serde(default, deserialize_with = "null_to_default")]
    pub movie_id: u32,
    #[serde(default)]
    pub item_use_duration_ms: u32,
    #[serde(default)]
    pub item_use_social: u32,
    #[serde(default)]
    pub position: Option<QuestPosition>,
    #[serde(default)]
    pub destination: Option<QuestPosition>,
    #[serde(default)]
    pub arrival_heading: Option<i16>,
    /// Turn-ins a repeatable task allows; zero repeats without limit.
    #[serde(default)]
    pub repeat_limit: u32,
    #[serde(default)]
    turn_in_npc: Option<QuestNpc>,
    /// Paths of a branch task.
    #[serde(default, deserialize_with = "null_to_default")]
    pub branches: Vec<BranchOption>,
    /// The server picks the branch by chance instead of offering a choice.
    #[serde(default)]
    pub branch_auto: bool,
}

/// One path of a branch task.
#[derive(Clone, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct BranchOption {
    pub next_id: i32,
    /// Weight of an automatic branch.
    #[serde(default)]
    pub percent: u32,
    /// Choice text of a manual branch.
    #[serde(default)]
    pub label: Option<String>,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "PascalCase")]
pub(crate) struct QuestCollectionEntry {
    pub(crate) template_id: i32,
    #[serde(default, deserialize_with = "null_to_default")]
    pub(crate) locations: Vec<QuestPosition>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct JournalObjective {
    #[serde(default, deserialize_with = "null_to_default")]
    targets: Vec<QuestNpc>,
    #[serde(default, deserialize_with = "null_to_default")]
    required_count: i32,
    #[serde(default, deserialize_with = "null_to_default")]
    work_object_id: i32,
    #[serde(default, deserialize_with = "null_to_default")]
    collection_id: i32,
    #[serde(default, deserialize_with = "null_to_default")]
    item_id: u32,
    #[serde(default, deserialize_with = "null_to_default")]
    territory_id: i32,
    /// Hunt-and-deliver credit chance per target in percent (`수여확률`); empty means always.
    #[serde(default, deserialize_with = "null_to_default")]
    credit_percents: Vec<u8>,
    /// Skill a condition task waits for the player to learn.
    #[serde(default, deserialize_with = "null_to_default")]
    skill_id: u32,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "PascalCase")]
pub struct QuestReward {
    pub exp: i64,
    pub money: i64,
    #[serde(default)]
    pub items: Vec<QuestRewardItem>,
}

#[derive(Clone, Deserialize, Serialize)]
#[serde(rename_all = "PascalCase")]
pub struct QuestRewardItem {
    pub item_id: u32,
    pub amount: u32,
    pub character_class: Option<i32>,
}

#[derive(Clone, Copy, Deserialize, Serialize)]
#[serde(rename_all = "PascalCase")]
pub struct QuestItemAmount {
    #[serde(alias = "itemId")]
    pub item_id: u32,
    #[serde(alias = "amount")]
    pub amount: i32,
}

impl JournalQuest {
    pub fn prerequisites(&self) -> impl Iterator<Item = i32> + '_ {
        std::iter::once(self.required_quest_id)
            .chain(self.required_quest_ids.iter().copied())
            .filter(|&id| id > 0)
    }

    /// Turn-ins allowed when the quest repeats: `Some(0)` without limit, `None` when it does not.
    pub fn repeat_limit(&self) -> Option<u32> {
        let task = self.final_task()?;
        (task.kind == REPEAT_HUNT).then_some(task.repeat_limit)
    }

    pub fn final_task(&self) -> Option<&JournalTask> {
        let mut current = self.tasks.first()?;
        // Supported branches converge, so the first branch reaches the final task.
        while let Some(next) = current
            .next_id
            .or_else(|| current.branches.first().map(|branch| branch.next_id))
        {
            if next <= current.id {
                return None;
            }
            current = self.tasks.iter().find(|task| task.id == next)?;
        }
        Some(current)
    }

    pub fn turn_in_npc(&self) -> Option<QuestNpc> {
        self.turn_in_npc_at(0)
    }

    pub fn turn_in_npc_at(&self, ending: i32) -> Option<QuestNpc> {
        let task = self.task(ending)?;
        match task.kind {
            1 | 4 | 7 => task.objectives.first()?.targets.first().copied(),
            HUNT_DELIVER | GATHER_DELIVER => task.delivery_npc(),
            REPEAT_HUNT => task.turn_in_npc.or(self.start_npc),
            3 | 9 | 10 => None,
            _ => self.start_npc,
        }
    }

    pub fn terminal_delivery(&self, ending: i32) -> Option<&JournalTask> {
        self.task(ending).filter(|task| {
            task.kind == 7 && task.next_id.is_none() && !task.consumed_items.is_empty()
        })
    }

    pub fn reward(&self, group: i32) -> Option<&QuestReward> {
        self.rewards.get(group.checked_sub(1)? as usize)?.as_ref()
    }

    pub fn final_reward(&self) -> Option<&QuestReward> {
        self.final_reward_at(0)
    }

    pub fn final_reward_at(&self, ending: i32) -> Option<&QuestReward> {
        let task = self.task(ending)?;
        self.reward(task.reward_group).or_else(|| {
            (self.rewards.len() == 1 && self.tasks.iter().all(|task| task.reward_group == 0))
                .then(|| self.rewards[0].as_ref())
                .flatten()
        })
    }

    pub fn story_dialog(&self, step: i32, npc: QuestNpc) -> Option<&JournalTask> {
        let task = if step == 0 {
            self.final_task()?
        } else {
            self.task(step)?
        };
        (task.dialog_text_id > 0 && task.supports_dialog(npc)).then_some(task)
    }

    pub fn crosses_area(&self, before: Option<(i32, [f32; 3])>, now: (i32, [f32; 3])) -> bool {
        self.start_area
            .iter()
            .chain(self.tasks.iter().filter_map(JournalTask::reach_area))
            .any(|area| area.entered(before, now))
    }

    pub fn has_supported_task(&self) -> bool {
        !self.unavailable && self.tasks.iter().any(|task| task.kind != 0)
    }

    pub fn first_task(&self) -> Option<&JournalTask> {
        self.tasks.first()
    }

    pub fn task(&self, id: i32) -> Option<&JournalTask> {
        if id > 0 {
            return self.tasks.iter().find(|task| task.id == id);
        }
        let mut current = self.tasks.first()?;
        // Supported branches converge, so the first branch reaches the final task.
        while let Some(next) = current
            .next_id
            .or_else(|| current.branches.first().map(|branch| branch.next_id))
        {
            if next <= current.id {
                return None;
            }
            current = self.tasks.iter().find(|task| task.id == next)?;
        }
        Some(current)
    }
}

/// Hunt-and-deliver task (`사냥전달Task`): kills of the listed monsters grant quest items, and
/// the last objective is their delivery to an NPC once every collection objective is full.
pub const HUNT_DELIVER: u8 = 11;

/// Repeatable hunting task (`반복Task`): kills of the listed monsters grant quest items, and a
/// turn-in pays the reward and starts the next round.
pub const REPEAT_HUNT: u8 = 12;

/// Gather-and-deliver task (`채집Task`): gathering the collection fills the first objective, and
/// the last objective delivers the gathered items to an NPC.
pub const GATHER_DELIVER: u8 = 13;

/// Condition task completed by using an item (`조건Task` with `아이템사용`).
pub const CONDITION_USE_ITEM: u8 = 14;

/// Condition task completed by learning a skill (`조건Task` with `스킬습득`).
pub const CONDITION_LEARN_SKILL: u8 = 15;

/// Branch task (`분기Task`): at its NPC the quest continues on one of several paths, chosen by
/// the player or by chance.
pub const BRANCH: u8 = 16;

fn delivers(kind: u8) -> bool {
    matches!(kind, HUNT_DELIVER | GATHER_DELIVER)
}

impl JournalTask {
    pub fn kind(&self) -> u8 {
        self.kind
    }

    /// The branch NPC of a branch task.
    pub fn branch_npc(&self) -> Option<QuestNpc> {
        (self.kind == BRANCH)
            .then(|| self.objectives.first()?.targets.first().copied())
            .flatten()
    }

    /// Picks an automatic branch from `roll` in `0..100` by the branches' weights; with no
    /// weights the first branch is taken.
    pub fn automatic_branch(&self, roll: u32) -> Option<i32> {
        let total: u64 = self
            .branches
            .iter()
            .map(|branch| u64::from(branch.percent))
            .sum();
        if total == 0 {
            return self.branches.first().map(|branch| branch.next_id);
        }
        let mut point = u64::from(roll % 100) * total / 100;
        for branch in &self.branches {
            let weight = u64::from(branch.percent);
            if point < weight {
                return Some(branch.next_id);
            }
            point -= weight;
        }
        self.branches.last().map(|branch| branch.next_id)
    }

    /// The delivery NPC of a hunt-and-deliver task.
    pub fn delivery_npc(&self) -> Option<QuestNpc> {
        delivers(self.kind)
            .then(|| self.objectives.last()?.targets.first().copied())
            .flatten()
    }

    /// Items a hunt-and-deliver task collects before its delivery.
    pub fn collect_target(&self) -> i32 {
        self.objectives
            .iter()
            .take(self.objectives.len().saturating_sub(1))
            .map(|objective| objective.required_count.max(0))
            .sum()
    }

    /// Objectives the client tracks: a hunt-and-deliver task shows only its collections.
    pub fn tracked_objectives(&self) -> usize {
        if delivers(self.kind) {
            self.objectives.len().saturating_sub(1)
        } else {
            self.objectives.len()
        }
    }

    /// Chance in percent that killing `npc` credits objective `index`.
    pub fn kill_credit_percent(&self, index: i32, npc: QuestNpc) -> u32 {
        let Some(objective) = usize::try_from(index)
            .ok()
            .and_then(|index| self.objectives.get(index))
        else {
            return 0;
        };
        objective
            .targets
            .iter()
            .position(|&target| target == npc)
            .and_then(|position| objective.credit_percents.get(position))
            .map_or(100, |&percent| u32::from(percent).min(100))
    }

    pub fn dialog_text_id(&self) -> u32 {
        self.dialog_text_id
    }

    pub fn supports_dialog(&self, npc: QuestNpc) -> bool {
        self.objectives
            .iter()
            .any(|objective| objective.targets.contains(&npc))
    }

    pub fn target_npcs(&self) -> impl Iterator<Item = QuestNpc> + '_ {
        self.objectives
            .iter()
            .flat_map(|objective| objective.targets.iter().copied())
    }

    pub fn incomplete_target_npcs(&self, counts: &[i32]) -> Vec<QuestNpc> {
        let mut seen = HashSet::new();
        let mut out = Vec::new();
        if delivers(self.kind) {
            let collections = self.objectives.len().saturating_sub(1);
            let collected =
                self.objectives[..collections]
                    .iter()
                    .enumerate()
                    .all(|(index, goal)| {
                        counts.get(index).copied().unwrap_or(0) >= goal.required_count
                    });
            if collected {
                return self.delivery_npc().into_iter().collect();
            }
        }
        for (index, objective) in self.objectives.iter().enumerate() {
            if matches!(self.kind, 2 | HUNT_DELIVER | REPEAT_HUNT)
                && counts.get(index).copied().unwrap_or(0) >= objective.required_count
            {
                continue;
            }
            if delivers(self.kind) && index + 1 == self.objectives.len() {
                continue;
            }
            for &npc in &objective.targets {
                if seen.insert(npc) {
                    out.push(npc);
                }
            }
        }
        out
    }

    pub fn objectives(&self) -> usize {
        self.objectives.len()
    }

    pub fn delivers_work_sample(&self) -> bool {
        self.kind == 4 // QuestTaskKind.DeliverWorkSample in the normalized cache.
    }

    pub fn reach_area(&self) -> Option<&QuestArea> {
        self.area.as_ref().filter(|_| self.kind == 8)
    }

    pub fn target_count(&self) -> Option<i32> {
        self.objectives.iter().try_fold(0i32, |total, objective| {
            total.checked_add(objective.required_count.max(0))
        })
    }

    pub fn territory_credits(&self, territory: i32) -> Vec<(i32, i32)> {
        self.objectives
            .iter()
            .enumerate()
            .filter(|(_, goal)| goal.territory_id == territory && goal.required_count > 0)
            .map(|(index, goal)| (index as i32, goal.required_count))
            .collect()
    }

    pub fn contact_credits(&self, npc: QuestNpc) -> Vec<(i32, i32)> {
        self.objectives
            .iter()
            .enumerate()
            .filter(|(_, objective)| {
                objective.targets.contains(&npc) && objective.required_count > 0
            })
            .map(|(index, objective)| (index as i32, objective.required_count))
            .collect()
    }

    pub fn work_object_ids(&self) -> impl Iterator<Item = i32> + '_ {
        self.objectives.iter().filter_map(|objective| {
            (objective.work_object_id > 0).then_some(objective.work_object_id)
        })
    }

    pub fn work_object_credits(&self, work_object_id: i32) -> Vec<(i32, i32)> {
        if self.kind != 3 {
            return Vec::new();
        }
        self.objectives
            .iter()
            .enumerate()
            .filter(|(_, objective)| {
                objective.work_object_id == work_object_id && objective.required_count > 0
            })
            .map(|(index, objective)| (index as i32, objective.required_count))
            .collect()
    }

    /// Objectives a kill of `npc` advances, with each objective's required count as the cap.
    pub fn kill_credits(&self, npc: QuestNpc) -> Vec<(i32, i32)> {
        let collections = match self.kind {
            2 | REPEAT_HUNT => self.objectives.len(),
            HUNT_DELIVER => self.objectives.len().saturating_sub(1),
            _ => return Vec::new(),
        };
        self.objectives
            .iter()
            .take(collections)
            .enumerate()
            .filter(|(_, objective)| {
                objective.targets.contains(&npc) && objective.required_count > 0
            })
            .map(|(index, objective)| (index as i32, objective.required_count))
            .collect()
    }

    /// The delivery credit of a hunt-and-deliver task, once `progress` holds every item.
    pub fn delivery_credits(&self, npc: QuestNpc, progress: i32) -> Vec<(i32, i32)> {
        if self.delivery_npc() != Some(npc) || progress < self.collect_target() {
            return Vec::new();
        }
        vec![(self.objectives.len() as i32 - 1, 1)]
    }

    pub fn collection_ids(&self) -> impl Iterator<Item = i32> + '_ {
        matches!(self.kind, 5 | GATHER_DELIVER)
            .then(|| {
                self.objectives
                    .iter()
                    .map(|goal| goal.collection_id)
                    .filter(|&id| id > 0)
            })
            .into_iter()
            .flatten()
    }

    /// Objectives a gather of `collection_id` advances, capped at their required counts.
    pub fn gather_credits(&self, collection_id: i32) -> Vec<(i32, i32)> {
        if !matches!(self.kind, 5 | GATHER_DELIVER) || collection_id <= 0 {
            return Vec::new();
        }
        self.objectives
            .iter()
            .enumerate()
            .filter(|(_, goal)| goal.collection_id == collection_id && goal.required_count > 0)
            .map(|(index, goal)| (index as i32, goal.required_count))
            .collect()
    }

    /// Objectives a use of `item_id` advances in a condition task.
    pub fn condition_item_credits(&self, item_id: u32) -> Vec<(i32, i32)> {
        if self.kind != CONDITION_USE_ITEM || item_id == 0 {
            return Vec::new();
        }
        self.objectives
            .iter()
            .enumerate()
            .filter(|(_, goal)| goal.item_id == item_id && goal.required_count > 0)
            .map(|(index, goal)| (index as i32, goal.required_count))
            .collect()
    }

    /// Objectives learning `skill_id` completes in a condition task.
    pub fn learned_skill_credits(&self, skill_id: u32) -> Vec<(i32, i32)> {
        if self.kind != CONDITION_LEARN_SKILL || skill_id == 0 {
            return Vec::new();
        }
        self.objectives
            .iter()
            .enumerate()
            .filter(|(_, goal)| goal.skill_id == skill_id && goal.required_count > 0)
            .map(|(index, goal)| (index as i32, goal.required_count))
            .collect()
    }

    pub fn use_item_credits(&self, item_id: u32) -> Vec<(i32, i32)> {
        if self.kind != 6 || item_id == 0 {
            return Vec::new();
        }
        let matches_ingredient = self.consumed_items.iter().any(|c| c.item_id == item_id);
        let matches_objective = self.objectives.iter().any(|goal| goal.item_id == item_id);
        if !matches_objective && !matches_ingredient {
            return Vec::new();
        }
        self.objectives
            .iter()
            .enumerate()
            .filter(|(_, goal)| {
                goal.required_count > 0 && (matches_ingredient || goal.item_id == item_id)
            })
            .map(|(index, _)| (index as i32, 1))
            .collect()
    }

    pub fn matches_deliver_item(&self, item_id: u32) -> bool {
        self.kind == 7 && item_id != 0 && self.objectives.iter().any(|goal| goal.item_id == item_id)
    }
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "PascalCase")]
pub(crate) struct SkillGrant {
    pub(crate) required_level: i32,
    pub(crate) skill_id: u64,
    pub(crate) is_active: bool,
    pub(crate) race: i32,
    pub(crate) gender: i32,
}

impl RuntimeCatalog {
    pub fn encounter_zones(&self) -> impl Iterator<Item = i32> + '_ {
        self.encounters.keys().copied()
    }

    pub fn encounter_stages(
        &self,
        zone: i32,
    ) -> impl Iterator<Item = ((i32, i32), &[EncounterSpawn])> {
        self.encounters
            .get(&zone)
            .into_iter()
            .flat_map(|stages| stages.iter().map(|(&key, rows)| (key, rows.as_slice())))
    }

    /// Loads a generated runtime catalog for the server. The directory must carry a manifest of
    /// the current catalog format, so an outdated cache fails at startup instead of silently
    /// dropping fields such as skill stamina costs.
    pub fn load(directory: &Path) -> io::Result<Self> {
        crate::catalog::require_current(directory)?;
        Self::from_cache(directory)
    }

    pub fn from_cache(directory: &Path) -> io::Result<Self> {
        crate::catalog::check_runtime_encoding(directory)?;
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
                let ids = ids.split(',').filter_map(|id| id.parse().ok()).collect();
                Some((template, ids))
            })
            .collect();
        let quests: HashMap<_, _> = read_json::<Vec<JournalQuest>>(&directory.join("quests.json"))?
            .into_iter()
            .map(|quest| (quest.quest_id, quest))
            .collect();
        let work_objects: HashMap<_, _> =
            read_json::<Vec<QuestWorkObject>>(&directory.join("work_objects.json"))?
                .into_iter()
                .map(|work| (work.template_id, work))
                .collect();
        let quest_collections: HashMap<i32, Vec<QuestPosition>> =
            read_json::<Vec<QuestCollectionEntry>>(&directory.join("quest_collections.json"))?
                .into_iter()
                .map(|entry| (entry.template_id, entry.locations))
                .collect();
        let shop_items: Vec<ShopCatalogItem> = read_json(&directory.join("shop_items.json"))?;
        let abnormalities =
            read_json::<Vec<AbnormalityEntry>>(&directory.join("abnormalities.json"))?
                .into_iter()
                .filter(|entry| entry.stats.id > 0)
                .map(|entry| (entry.stats.id, entry))
                .collect();
        let mut quests_by_territory: HashMap<_, Vec<_>> = HashMap::new();
        for quest in quests.values() {
            let zones: std::collections::BTreeSet<_> = quest
                .start_area
                .iter()
                .chain(quest.tasks.iter().filter_map(JournalTask::reach_area))
                .map(|area| area.zone_id)
                .collect();
            for zone in zones {
                quests_by_territory
                    .entry(zone)
                    .or_default()
                    .push(quest.quest_id);
            }
        }
        let mut quests_by_npc = HashMap::<_, Vec<_>>::new();
        for quest in quests.values() {
            if let Some(npc) = quest.start_npc {
                quests_by_npc.entry(npc).or_default().push(quest.quest_id);
            }
        }
        for ids in quests_by_npc.values_mut() {
            ids.sort_unstable();
        }
        for ids in quests_by_territory.values_mut() {
            ids.sort_unstable();
        }
        Ok(Self {
            items: ItemCatalog::from_cache(directory)?,
            combat: CombatCatalog::from_cache(directory)?,
            quests,
            encounters: HashMap::new(),
            opening_quests: HashMap::new(),
            work_objects,
            work_headings: HashMap::new(),
            quest_collections,
            quests_by_territory,
            quests_by_npc,
            class_skills: read_json(&directory.join("class_skills.json"))?,
            template_skills,
            upgrades: HashMap::new(),
            storefronts: Vec::new(),
            companion_items: HashMap::new(),
            gathering_nodes: HashMap::new(),
            quest_actors: Vec::new(),
            shop_items,
            abnormalities,
            crests: read_json::<Vec<Crest>>(&directory.join("crests.json"))?
                .into_iter()
                .map(|crest| (crest.id, crest))
                .collect(),
            passivities: read_json::<Vec<Passivity>>(&directory.join("passivities.json"))?
                .into_iter()
                .map(|effect| (effect.id, effect))
                .collect(),
            crest_points: read_json(&directory.join("crest_max_points.json"))?,
            achievements: read_json(&directory.join("achievements.json"))?,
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
        let mut companion_items = HashMap::new();
        for companion in rules.companions {
            if companion.item_id == 0
                || companion.template.is_some_and(|template| !template.valid())
                || companion_items
                    .insert(companion.item_id, companion.template)
                    .is_some()
            {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    "invalid or duplicate companion item",
                ));
            }
        }
        let mut node_ids = HashSet::new();
        let mut gathering_nodes = HashMap::<_, Vec<_>>::new();
        for node in rules.gathering_nodes {
            if !node.valid() || !node_ids.insert(node.id) {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    "invalid or duplicate gathering node",
                ));
            }
            gathering_nodes
                .entry(node.zone_id())
                .or_default()
                .push(node);
        }
        let mut actor_keys = HashSet::new();
        for actor in &rules.quest_actors {
            let key = (
                actor.zone_id(),
                actor.template.hunting_zone_id,
                actor.template.template_id,
            );
            if !actor.valid() || !actor_keys.insert(key) {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    "invalid or duplicate quest actor",
                ));
            }
        }
        self.upgrades = upgrades;
        self.storefronts = rules.storefronts;
        self.companion_items = companion_items;
        self.gathering_nodes = gathering_nodes;
        self.quest_actors = rules.quest_actors;
        self.combat.apply_npc_rules(rules.npcs);
        Ok(())
    }

    pub fn upgrade(&self, item: u32) -> Option<UpgradeRule> {
        self.upgrades.get(&item).copied()
    }

    pub fn quest(&self, id: i32) -> Option<&JournalQuest> {
        self.quests.get(&id)
    }

    pub fn work_object(&self, template_id: i32) -> Option<&QuestWorkObject> {
        self.work_objects.get(&template_id)
    }

    pub fn work_objects(&self) -> impl Iterator<Item = &QuestWorkObject> {
        self.work_objects.values()
    }

    pub fn work_object_heading(&self, template_id: i32, pos: QuestPosition) -> Option<i16> {
        self.work_headings
            .get(&template_id)?
            .iter()
            .find_map(|&(position, heading)| (position == pos).then_some(heading))
    }

    pub fn opening_quest(&self, zone: i32) -> Option<OpeningQuest> {
        self.opening_quests.get(&zone).copied()
    }

    pub fn abnormality_duration(&self, id: u32) -> Option<u64> {
        self.abnormalities
            .get(&id)
            .and_then(|effect| u64::try_from(effect.stats.duration_ms).ok())
            .filter(|&duration| duration > 0)
    }

    pub fn abnormality_stats(&self, id: u32) -> AbnormalityStats {
        let mut stats = self
            .abnormalities
            .get(&id)
            .map_or_else(AbnormalityStats::default, |entry| entry.stats);
        // GF 115.02 catalogs generated before combat speed projection omitted Skirmish Running's stat.
        if id == 90300 && stats.duration_ms > 0 && stats.combat_speed_bonus == 0 {
            stats.combat_speed_bonus = 30;
        }
        stats
    }

    pub fn abnormality_tooltip_values(&self, id: u32) -> &[AbnormalityTooltipValue] {
        self.abnormalities
            .get(&id)
            .map_or(&[], |entry| &entry.tooltip_values)
    }

    pub fn passive_run_speed(&self, skill_id: u64) -> i32 {
        i32::try_from(skill_id)
            .ok()
            .and_then(|id| self.passivities.get(&id))
            .filter(|effect| {
                effect.condition == 0
                    && effect.skill_category.is_none()
                    && effect.r#type == 18
                    && effect.method == 2
            })
            .map_or(0, |effect| effect.value.round_ties_even() as i32)
    }

    pub fn crest_skill_modifiers(
        &self,
        ids: &[i32],
        character_class: i32,
        level: i32,
        categories: &[i32],
    ) -> (f64, i32) {
        let mut available = self.crest_points.range(..=level).next_back().map_or_else(
            || if self.crest_points.is_empty() { 55 } else { 0 },
            |(_, &points)| points,
        );
        let mut cooldown = 1.0;
        let mut mp_delta = 0_i32;
        for crest in ids.iter().filter_map(|id| self.crests.get(id)) {
            if crest.character_class != character_class
                || crest.required_level > level
                || crest.cost_points <= 0
                || crest.cost_points > available
            {
                continue;
            }
            available -= crest.cost_points;
            let Some(effect) = self.passivities.get(&crest.passivity_id).filter(|effect| {
                effect.condition == 0
                    && effect
                        .skill_category
                        .is_some_and(|id| categories.contains(&id))
            }) else {
                continue;
            };
            match (effect.r#type, effect.method) {
                (71, 3) if effect.value > 0.0 && effect.value <= 1.0 => {
                    cooldown *= f64::from(effect.value)
                }
                (72, 2) => {
                    mp_delta = mp_delta.saturating_add(effect.value.round_ties_even() as i32)
                }
                _ => {}
            }
        }
        (cooldown, mp_delta)
    }

    /// Every quest collection template with its placements.
    pub fn quest_collections(&self) -> impl Iterator<Item = (i32, &[QuestPosition])> {
        self.quest_collections
            .iter()
            .map(|(&template, positions)| (template, positions.as_slice()))
    }

    pub fn quest_collection(&self, template_id: i32) -> &[QuestPosition] {
        self.quest_collections
            .get(&template_id)
            .map_or(&[], Vec::as_slice)
    }

    /// Applies a world-content JSON file; a missing file is not an error.
    pub fn load_world_content(&mut self, path: &Path) -> io::Result<()> {
        match fs::read_to_string(path) {
            Ok(text) => self.apply_world_content(&text),
            Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(()),
            Err(error) => Err(error),
        }
    }

    /// Applies the world-content tables tracked in `assets/world`.
    pub fn load_embedded_world_content(&mut self) -> io::Result<()> {
        let text = serde_json::to_string(&crate::world_tables::embedded()?)?;
        self.apply_world_content(&text)
    }

    /// Applies world content given as JSON text.
    pub fn apply_world_content(&mut self, text: &str) -> io::Result<()> {
        self.combat.apply_world_content(text)?;
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct WorldContentWorkFile {
            #[serde(default)]
            work_visuals: Vec<WorldWorkVisual>,
            #[serde(default)]
            work_effects: Vec<WorldWorkEffect>,
            #[serde(default)]
            work_headings: Vec<WorldWorkHeading>,
            #[serde(default)]
            teleports: Vec<WorldTeleport>,
            #[serde(default)]
            instance_quests: Vec<WorldInstanceQuest>,
            #[serde(default)]
            opening_quests: Vec<OpeningQuest>,
        }
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct WorldInstanceQuest {
            quest_id: i32,
            #[serde(default)]
            required_quest_id: i32,
            #[serde(default)]
            start_area: Option<WorldArea>,
            #[serde(default)]
            stages: Vec<WorldInstanceStage>,
        }
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct WorldInstanceStage {
            task_id: i32,
            #[serde(default)]
            area: Option<WorldArea>,
            #[serde(default)]
            movie_id: u32,
            #[serde(default)]
            destination: Option<WorldPos>,
            #[serde(default)]
            arrival_heading: Option<i16>,
            /// Item the task asks the player to use (a use-item task stripped from GF).
            #[serde(default)]
            use_item_id: u32,
            #[serde(default)]
            encounter_spawns: Vec<WorldEncounterSpawn>,
        }
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct WorldEncounterSpawn {
            npc: WorldNpcRef,
            position: WorldPos,
            #[serde(default)]
            heading: i16,
            #[serde(default)]
            delay_ms: u32,
            #[serde(default)]
            boss: bool,
        }
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct WorldArea {
            zone_id: i32,
            territory_id: i32,
            #[serde(default)]
            fence: Vec<WorldFenceVertex>,
            min_z: f32,
            max_z: f32,
        }
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct WorldFenceVertex {
            x: f32,
            y: f32,
        }
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct WorldWorkVisual {
            template_id: i32,
            npc: WorldNpcRef,
        }
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct WorldNpcRef {
            hunting_zone_id: u16,
            template_id: u32,
        }
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct WorldWorkEffect {
            template_id: i32,
            #[serde(default)]
            quest_id: i32,
            #[serde(default)]
            first_task: i32,
            #[serde(default)]
            last_task: i32,
            #[serde(default)]
            teleport_id: i32,
            #[serde(default)]
            departure_script_id: u32,
            #[serde(default, deserialize_with = "null_to_default")]
            grant_items: Vec<QuestItemAmount>,
            #[serde(default, deserialize_with = "null_to_default")]
            outcomes: Vec<WorkOutcome>,
        }
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct WorldWorkHeading {
            template_id: i32,
            position: QuestPosition,
            heading: i16,
        }
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct WorldTeleport {
            id: i32,
            #[serde(default)]
            destination: Option<WorldPos>,
            #[serde(default)]
            heading: Option<i16>,
        }
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct WorldPos {
            zone_id: i32,
            x: f32,
            y: f32,
            z: f32,
        }
        let content: WorldContentWorkFile = serde_json::from_str(text)
            .map_err(|error| io::Error::new(io::ErrorKind::InvalidData, error))?;
        for opening in content.opening_quests {
            if opening.zone_id > 0 && self.quests.contains_key(&opening.quest_id) {
                self.opening_quests.insert(opening.zone_id, opening);
            }
        }
        for placement in content.work_headings {
            if self
                .work_objects
                .get(&placement.template_id)
                .is_some_and(|work| work.locations.contains(&placement.position))
            {
                let headings = self.work_headings.entry(placement.template_id).or_default();
                headings.retain(|(pos, _)| *pos != placement.position);
                headings.push((placement.position, placement.heading));
            }
        }
        let teleports: HashMap<i32, (QuestPosition, Option<i16>)> = content
            .teleports
            .into_iter()
            .filter_map(|tp| {
                let dest = tp.destination?;
                Some((
                    tp.id,
                    (
                        QuestPosition {
                            zone_id: dest.zone_id,
                            x: dest.x,
                            y: dest.y,
                            z: dest.z,
                        },
                        tp.heading,
                    ),
                ))
            })
            .collect();
        for visual in content.work_visuals {
            if let Some(work) = self.work_objects.get_mut(&visual.template_id) {
                work.visual_npc = Some(QuestNpc {
                    hunting_zone_id: visual.npc.hunting_zone_id,
                    template_id: visual.npc.template_id,
                });
            }
        }
        for effect in content.work_effects {
            if let Some(work) = self.work_objects.get_mut(&effect.template_id) {
                if effect.quest_id > 0 {
                    work.quest_id = effect.quest_id;
                }
                if effect.first_task > 0 {
                    work.first_task = effect.first_task;
                }
                if effect.last_task > 0 {
                    work.last_task = effect.last_task;
                }
                if effect.departure_script_id > 0 {
                    work.departure_script_id = effect.departure_script_id;
                }
                if work.grant_items.is_empty() {
                    work.grant_items = effect.grant_items;
                }
                if work.outcomes.is_empty() {
                    work.outcomes = effect.outcomes;
                }
                if effect.teleport_id > 0 {
                    if let Some(&(dest, heading)) = teleports.get(&effect.teleport_id) {
                        work.teleport_id = effect.teleport_id;
                        work.destination = Some(dest);
                        if heading.is_some() {
                            work.teleport_heading = heading;
                        }
                    } else if work.destination.is_none() {
                        work.teleport_id = effect.teleport_id;
                    }
                }
            }
        }
        let mut territory_dirty = false;
        for instance in content.instance_quests {
            let Some(quest) = self.quests.get_mut(&instance.quest_id) else {
                continue;
            };
            if instance.required_quest_id > 0 {
                quest.required_quest_id = instance.required_quest_id;
            }
            if let Some(area) = instance.start_area {
                quest.requires_explicit_start = false;
                quest.start_area = Some(QuestArea::new(
                    area.zone_id,
                    area.territory_id,
                    area.fence.into_iter().map(|v| (v.x, v.y)).collect(),
                    area.min_z,
                    area.max_z,
                ));
                territory_dirty = true;
            }
            for stage in instance.stages {
                let Some(task) = quest.tasks.iter_mut().find(|t| t.id == stage.task_id) else {
                    continue;
                };
                for spawn in stage.encounter_spawns {
                    let npc = QuestNpc {
                        hunting_zone_id: spawn.npc.hunting_zone_id,
                        template_id: spawn.npc.template_id,
                    };
                    let position = QuestPosition {
                        zone_id: spawn.position.zone_id,
                        x: spawn.position.x,
                        y: spawn.position.y,
                        z: spawn.position.z,
                    };
                    if self.combat.npc(npc).is_none() {
                        continue;
                    }
                    let entries = self
                        .encounters
                        .entry(position.zone_id)
                        .or_default()
                        .entry((instance.quest_id, stage.task_id))
                        .or_default();
                    let spawn = EncounterSpawn {
                        npc,
                        position,
                        heading: spawn.heading,
                        delay_ms: spawn.delay_ms,
                        boss: spawn.boss,
                    };
                    if !entries.contains(&spawn) {
                        entries.push(spawn);
                    }
                }
                if let Some(area) = stage.area {
                    let territory_id = area.territory_id;
                    task.kind = 8;
                    task.area = Some(QuestArea::new(
                        area.zone_id,
                        territory_id,
                        area.fence.into_iter().map(|v| (v.x, v.y)).collect(),
                        area.min_z,
                        area.max_z,
                    ));
                    if task.objectives.is_empty() {
                        task.objectives.push(JournalObjective {
                            targets: Vec::new(),
                            required_count: 1,
                            work_object_id: 0,
                            collection_id: 0,
                            item_id: 0,
                            territory_id,
                            credit_percents: Vec::new(),
                            skill_id: 0,
                        });
                    } else {
                        for obj in &mut task.objectives {
                            if obj.territory_id == 0 {
                                obj.territory_id = territory_id;
                            }
                            if obj.required_count <= 0 {
                                obj.required_count = 1;
                            }
                        }
                    }
                    territory_dirty = true;
                }
                if stage.movie_id > 0 {
                    task.kind = 9;
                    task.movie_id = stage.movie_id;
                }
                if stage.use_item_id > 0 {
                    task.kind = 6;
                    if let Some(goal) = task
                        .objectives
                        .iter_mut()
                        .find(|goal| goal.item_id == stage.use_item_id)
                    {
                        goal.required_count = goal.required_count.max(1);
                    } else {
                        task.objectives.push(JournalObjective {
                            targets: Vec::new(),
                            required_count: 1,
                            work_object_id: 0,
                            collection_id: 0,
                            item_id: stage.use_item_id,
                            territory_id: 0,
                            credit_percents: Vec::new(),
                            skill_id: 0,
                        });
                    }
                }
                if let Some(dest) = stage.destination {
                    task.kind = 10;
                    task.destination = Some(QuestPosition {
                        zone_id: dest.zone_id,
                        x: dest.x,
                        y: dest.y,
                        z: dest.z,
                    });
                    if stage.arrival_heading.is_some() {
                        task.arrival_heading = stage.arrival_heading;
                    }
                }
            }
        }
        if territory_dirty {
            let mut quests_by_territory: HashMap<i32, Vec<i32>> = HashMap::new();
            for quest in self.quests.values() {
                let zones: std::collections::BTreeSet<_> = quest
                    .start_area
                    .iter()
                    .chain(quest.tasks.iter().filter_map(JournalTask::reach_area))
                    .map(|area| area.zone_id)
                    .collect();
                for zone in zones {
                    quests_by_territory
                        .entry(zone)
                        .or_default()
                        .push(quest.quest_id);
                }
            }
            for ids in quests_by_territory.values_mut() {
                ids.sort_unstable();
            }
            self.quests_by_territory = quests_by_territory;
        }
        Ok(())
    }

    pub fn shop_items(&self) -> &[ShopCatalogItem] {
        &self.shop_items
    }

    pub fn npc_template_count(&self) -> usize {
        self.combat.npc_template_count()
    }

    pub fn quests_for_npc(&self, npc: QuestNpc) -> impl Iterator<Item = &JournalQuest> {
        self.quests_by_npc
            .get(&npc)
            .into_iter()
            .flatten()
            .filter_map(|&id| self.quest(id))
    }

    pub fn chained_quests(&self, quest_id: i32) -> impl Iterator<Item = &JournalQuest> {
        self.quests.values().filter(move |quest| {
            !quest.unavailable
                && quest.prerequisites().any(|id| id == quest_id)
                && quest.start_npc.is_none()
                && quest.start_area.is_none()
                && !quest.requires_explicit_start
        })
    }

    pub fn quest_actors(&self, zone_id: i32) -> impl Iterator<Item = (usize, &QuestActor)> {
        self.quest_actors
            .iter()
            .enumerate()
            .filter(move |(_, actor)| actor.zone_id() == zone_id)
    }

    pub fn quest_actor(&self, index: usize) -> Option<&QuestActor> {
        self.quest_actors.get(index)
    }

    pub fn territory_quests(&self, zone: i32) -> impl Iterator<Item = &JournalQuest> {
        self.quests_by_territory
            .get(&zone)
            .into_iter()
            .flatten()
            .filter_map(|&id| self.quest(id))
    }

    pub fn is_companion_item(&self, item: u32) -> bool {
        self.companion_items.contains_key(&item)
    }

    pub fn companion(&self, item: u32) -> Option<ActorTemplate> {
        self.companion_items.get(&item).copied().flatten()
    }

    pub fn gathering_nodes(&self, zone_id: i32) -> &[GatheringNode] {
        self.gathering_nodes
            .get(&zone_id)
            .map_or(&[], Vec::as_slice)
    }

    pub fn storefronts(&self) -> &[Storefront] {
        &self.storefronts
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

    pub fn achievements(&self, class: i32) -> impl Iterator<Item = &Achievement> {
        self.achievements
            .iter()
            .filter(move |achievement| achievement.eligible(class))
    }

    /// Class skills above `level` for the race and gender, in catalog order.
    pub fn upcoming_skills(
        &self,
        class: i32,
        level: i32,
        race: i32,
        gender: i32,
    ) -> Vec<LearnableSkill> {
        let mut seen = std::collections::HashSet::new();
        [class, -1]
            .into_iter()
            .filter_map(|class| self.class_skills.get(&class))
            .flatten()
            .filter(|skill| {
                skill.required_level > level
                    && (skill.race < 0 || skill.race == race)
                    && (skill.gender < 0 || skill.gender == gender)
                    && seen.insert((skill.skill_id, skill.is_active))
            })
            .map(|skill| LearnableSkill {
                skill_id: skill.skill_id,
                is_active: skill.is_active,
                required_level: skill.required_level,
            })
            .collect()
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
        let skills = current_ranks(skills);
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

/// Keeps the highest rank of each active skill. An active skill ID is
/// `group * 10000 + rank * 100 + variant`; a higher rank replaces the lower ones, and the client
/// lists one entry per skill, so sending every rank only multiplies the skill window's work.
/// Passive IDs follow other numbering and stay as they are.
fn current_ranks(skills: Vec<(u64, bool)>) -> Vec<(u64, bool)> {
    let key = |id: u64| (id / 10_000, id % 100);
    let mut best = HashMap::<(u64, u64), u64>::new();
    for &(id, active) in &skills {
        if active {
            best.entry(key(id))
                .and_modify(|current| *current = (*current).max(id))
                .or_insert(id);
        }
    }
    skills
        .into_iter()
        .filter(|&(id, active)| !active || best.get(&key(id)) == Some(&id))
        .collect()
}

pub(crate) fn read_json<T: Default + DeserializeOwned>(path: &Path) -> io::Result<T> {
    match crate::catalog::binary::read(path) {
        Ok(value) => Ok(value),
        Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(T::default()),
        Err(error) => Err(error),
    }
}

#[cfg(test)]
mod journal_task_tests {
    use super::*;

    fn quest(json: &str) -> JournalQuest {
        serde_json::from_str(json).unwrap()
    }

    #[test]
    fn kill_credits_cap_each_objective_at_its_required_count() {
        let quest = quest(
            r#"{"QuestId":1,"IsMission":false,"Tasks":[{"Id":1,"Kind":2,"Objectives":[
                {"Targets":[{"HuntingZoneId":2,"TemplateId":7}],"RequiredCount":5}]}]}"#,
        );
        let wolf = QuestNpc {
            hunting_zone_id: 2,
            template_id: 7,
        };
        assert_eq!(quest.task(1).unwrap().kill_credits(wolf), [(0, 5)]);
    }

    #[test]
    fn world_content_restores_stripped_teleport_movie_and_use_item_tasks() {
        let directory = tempfile::tempdir().unwrap();
        std::fs::write(
            directory.path().join("quests.json"),
            r#"[{"QuestId":7,"IsMission":false,"Tasks":[
                {"Id":1,"NextId":2,"Kind":0},
                {"Id":2,"NextId":3,"Kind":0},
                {"Id":3,"NextId":4,"Kind":0,"Objectives":[{"ItemId":500,"RequiredCount":1}]},
                {"Id":4,"Kind":0}]}]"#,
        )
        .unwrap();
        let overlay = directory.path().join("world.json");
        std::fs::write(
            &overlay,
            r#"{"instanceQuests":[{"questId":7,"stages":[
                {"taskId":1,"destination":{"zoneId":5,"x":1,"y":2,"z":3},"arrivalHeading":3640},
                {"taskId":2,"movieId":3004},
                {"taskId":3,"useItemId":500},
                {"taskId":4,"useItemId":600}]}]}"#,
        )
        .unwrap();
        let mut catalog = RuntimeCatalog::from_cache(directory.path()).unwrap();
        catalog.load_world_content(&overlay).unwrap();
        let quest = catalog.quest(7).unwrap();
        let teleport = quest.task(1).unwrap();
        assert_eq!(teleport.kind(), 10);
        assert_eq!(teleport.arrival_heading, Some(3640));
        assert!(teleport.destination.is_some_and(|dest| dest.zone_id == 5));
        assert_eq!(quest.task(2).unwrap().kind(), 9);
        assert_eq!(quest.task(3).unwrap().kind(), 6);
        assert_eq!(quest.task(3).unwrap().target_count(), Some(1));
        // A use-item task without the objective gains it.
        assert_eq!(quest.task(4).unwrap().kind(), 6);
        assert!(
            quest
                .task(4)
                .unwrap()
                .objectives
                .iter()
                .any(|goal| goal.item_id == 600)
        );
    }

    #[test]
    fn hunt_delivery_collects_then_delivers_to_its_npc() {
        let quest = quest(
            r#"{"QuestId":223,"IsMission":false,"Tasks":[{"Id":1,"Kind":11,"Objectives":[
                {"Targets":[{"HuntingZoneId":2,"TemplateId":57},{"HuntingZoneId":2,"TemplateId":7}],
                 "RequiredCount":7,"CreditPercents":[90,80]},
                {"Targets":[{"HuntingZoneId":202,"TemplateId":1031}],"RequiredCount":1}]}]}"#,
        );
        let task = quest.task(1).unwrap();
        let monster = QuestNpc {
            hunting_zone_id: 2,
            template_id: 7,
        };
        let npc = QuestNpc {
            hunting_zone_id: 202,
            template_id: 1031,
        };
        assert_eq!(task.kill_credits(monster), [(0, 7)]);
        assert!(task.kill_credits(npc).is_empty());
        assert_eq!(task.kill_credit_percent(0, monster), 80);
        assert_eq!(task.target_count(), Some(8));
        assert_eq!(task.tracked_objectives(), 1);
        assert!(task.delivery_credits(npc, 6).is_empty());
        assert_eq!(task.delivery_credits(npc, 7), [(1, 1)]);
        assert!(task.delivery_credits(monster, 7).is_empty());
        assert_eq!(task.incomplete_target_npcs(&[3, 0]).len(), 2);
        assert!(task.incomplete_target_npcs(&[7, 0]) == [npc]);
        assert!(quest.turn_in_npc() == Some(npc));
    }

    #[test]
    fn gather_delivery_requires_the_collection_count_and_the_delivery_npc() {
        let quest = quest(
            r#"{"QuestId":1,"IsMission":false,"Tasks":[{"Id":1,"Kind":13,"Objectives":[
                {"CollectionId":42,"RequiredCount":3},
                {"Targets":[{"HuntingZoneId":2,"TemplateId":7}],"RequiredCount":1}]}]}"#,
        );
        let task = quest.task(1).unwrap();
        let npc = QuestNpc {
            hunting_zone_id: 2,
            template_id: 7,
        };
        assert_eq!(task.collection_ids().collect::<Vec<_>>(), [42]);
        assert_eq!(task.gather_credits(42), [(0, 3)]);
        assert!(task.gather_credits(43).is_empty());
        assert!(task.delivery_credits(npc, 2).is_empty());
        assert_eq!(task.delivery_credits(npc, 3), [(1, 1)]);
    }

    #[test]
    fn item_and_skill_conditions_require_their_own_trigger() {
        let quest = quest(
            r#"{"QuestId":1,"IsMission":false,"Tasks":[
                {"Id":1,"Kind":14,"Objectives":[{"ItemId":500,"RequiredCount":2}]},
                {"Id":2,"Kind":15,"Objectives":[{"SkillId":500,"RequiredCount":1}]}]}"#,
        );
        let item = quest.task(1).unwrap();
        let skill = quest.task(2).unwrap();
        assert_eq!(item.condition_item_credits(500), [(0, 2)]);
        assert!(item.condition_item_credits(501).is_empty());
        assert!(item.learned_skill_credits(500).is_empty());
        assert_eq!(skill.learned_skill_credits(500), [(0, 1)]);
        assert!(skill.learned_skill_credits(501).is_empty());
        assert!(skill.condition_item_credits(500).is_empty());
    }
}

#[cfg(test)]
mod rank_tests {
    use super::current_ranks;

    #[test]
    fn keeps_the_highest_rank_of_each_active_skill() {
        let skills = vec![
            (10100, true),
            (10200, true),
            (11200, true),
            (10101, true),
            (9020100, true),
            (19100, false),
            (19101, false),
        ];
        assert_eq!(
            current_ranks(skills),
            [
                (11200, true),
                (10101, true),
                (9020100, true),
                (19100, false),
                (19101, false)
            ]
        );
    }
}
