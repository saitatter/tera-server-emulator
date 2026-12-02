// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    collections::BTreeMap,
    fs,
    io::{self, BufWriter, Write},
    path::Path,
};

use serde::{Deserialize, Serialize};

use crate::{ItemCatalog, PlayerSkill, export, items::ITEM_METADATA_FILE, runtime_extraction};

mod coverage;
mod integrity;
mod references;

pub use coverage::coverage;
pub use integrity::{audit, validate};

const FORMAT_VERSION: u32 = 7;

#[derive(Deserialize, Serialize)]
#[cfg_attr(test, derive(Default))]
struct Manifest {
    catalog_format_version: u32,
    extraction_format_version: u32,
    datacenter_revision: u32,
    equipment_levels: usize,
    equipment_stats: usize,
    item_categories: usize,
    item_cooldowns: usize,
    class_skill_groups: usize,
    class_skill_grants: usize,
    player_skills: usize,
    player_template_skill_sets: usize,
    npc_skill_groups: usize,
    npc_attack_skills: usize,
    #[serde(flatten)]
    world_npcs: runtime_extraction::world_npcs::Counts,
    quests: usize,
    quest_tasks: usize,
    unsupported_quest_tasks: usize,
    work_objects: usize,
    work_object_locations: usize,
    quest_collections: usize,
    quest_collection_locations: usize,
    teleports: usize,
    shop_items: usize,
    item_use: usize,
    service_tables: BTreeMap<String, usize>,
    #[serde(default)]
    source_image_sha256: Option<String>,
    #[serde(default)]
    files: BTreeMap<String, integrity::FileIntegrity>,
}

fn write_template_skills(path: &Path, players: &[PlayerSkill]) -> io::Result<usize> {
    let mut groups = BTreeMap::<_, Vec<_>>::new();
    for skill in players.iter().filter(|skill| skill.skill_id % 100 == 0) {
        groups
            .entry(skill.template_id)
            .or_default()
            .push(skill.skill_id.to_string());
    }
    let mut out = BufWriter::new(fs::File::create_new(path)?);
    writeln!(out, "template_id\tskill_ids")?;
    for (template, ids) in &groups {
        writeln!(out, "{template}\t{}", ids.join(","))?;
    }
    out.flush()?;
    Ok(groups.len())
}

/// Projects the supported runtime tables from a full Rust extraction into a new directory.
pub fn generate(input: &Path, output: &Path) -> io::Result<()> {
    let (source, document) = export::read_image(input)?;
    let mut items = ItemCatalog::default();
    let item_tables = runtime_extraction::item_data::ItemTables::read(&document, &mut items)?;
    let skills: BTreeMap<_, _> = runtime_extraction::skills(&document)?.into_iter().collect();
    let combat_skills = runtime_extraction::combat_skills::read(&document)?;
    let world_npcs = runtime_extraction::world_npcs::WorldNpcs::read(&document)?;
    let quests = runtime_extraction::quests::read(&document)?;
    let (quest_tasks, unsupported_tasks) = runtime_extraction::quests::task_inventory(&quests);
    let objects = runtime_extraction::quest_objects::QuestObjects::read(&document, &quests)?;

    fs::create_dir(output)?;
    export::write_json(&output.join(ITEM_METADATA_FILE), &items)?;
    export::write_json(&output.join("equipment_stats.json"), &item_tables.equipment)?;
    export::write_json(&output.join("shop_items.json"), &item_tables.shop)?;
    export::write_json(&output.join("item_use.json"), &item_tables.item_use)?;
    export::write_json(&output.join("class_skills.json"), &skills)?;
    export::write_json(&output.join("player_skills.json"), &combat_skills.players)?;
    export::write_json(&output.join("npc_skills.json"), &combat_skills.npcs)?;
    let template_skill_sets =
        write_template_skills(&output.join("skills.tsv"), &combat_skills.players)?;
    let mut service_tables = BTreeMap::new();
    runtime_extraction::world_services::write(&document, &world_npcs, output, &mut service_tables)?;
    runtime_extraction::character_services::write(&document, output, &mut service_tables)?;
    let world_npcs = world_npcs.write(output)?;
    let quest_rows: Vec<_> = quests.values().collect();
    export::write_json(&output.join("quests.json"), &quest_rows)?;
    export::write_json(&output.join("unsupported_quests.json"), &unsupported_tasks)?;
    export::write_json(&output.join("work_objects.json"), &objects.work_objects)?;
    export::write_json(&output.join("quest_collections.json"), &objects.collections)?;
    export::write_json(&output.join("teleports.json"), &objects.teleports)?;
    export::write_json(
        &output.join("catalog_manifest.json"),
        &Manifest {
            catalog_format_version: FORMAT_VERSION,
            extraction_format_version: source.format_version,
            datacenter_revision: source.datacenter_revision,
            equipment_levels: items.equipment.len(),
            equipment_stats: item_tables.equipment.len(),
            item_categories: items.categories.len(),
            item_cooldowns: items.cooldowns.len(),
            class_skill_groups: skills.len(),
            class_skill_grants: skills.values().map(Vec::len).sum(),
            player_skills: combat_skills.players.len(),
            player_template_skill_sets: template_skill_sets,
            npc_skill_groups: combat_skills.npcs.len(),
            npc_attack_skills: combat_skills
                .npcs
                .iter()
                .map(|group| group.skills.len())
                .sum(),
            world_npcs,
            quests: quests.len(),
            quest_tasks,
            unsupported_quest_tasks: unsupported_tasks.len(),
            work_objects: objects.work_objects.len(),
            work_object_locations: objects.work_locations(),
            quest_collections: objects.collections.len(),
            quest_collection_locations: objects
                .collections
                .iter()
                .map(|row| row.locations.len())
                .sum(),
            teleports: objects.teleports.len(),
            shop_items: item_tables.shop.len(),
            item_use: item_tables.item_use.len(),
            service_tables: service_tables
                .into_iter()
                .map(|(key, value)| (key.to_owned(), value))
                .collect(),
            source_image_sha256: Some(integrity::sha256(&document.bytes)),
            files: integrity::file_inventory(output)?,
        },
    )
}
