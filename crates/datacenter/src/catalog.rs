// SPDX-License-Identifier: AGPL-3.0-only

use std::{collections::BTreeMap, fs, io, path::Path};

use serde::Serialize;

use crate::{ItemCatalog, export, items::ITEM_METADATA_FILE, runtime_extraction};

#[derive(Serialize)]
struct Manifest {
    catalog_format_version: u32,
    extraction_format_version: u32,
    datacenter_revision: u32,
    equipment_levels: usize,
    item_categories: usize,
    item_cooldowns: usize,
    class_skill_groups: usize,
    class_skill_grants: usize,
}

/// Projects the supported runtime tables from a full Rust extraction into a new directory.
pub fn generate(input: &Path, output: &Path) -> io::Result<()> {
    let (source, document) = export::read_image(input)?;
    let mut items = ItemCatalog::default();
    runtime_extraction::items(&document, &mut items)?;
    let skills: BTreeMap<_, _> = runtime_extraction::skills(&document)?.into_iter().collect();

    fs::create_dir(output)?;
    export::write_json(&output.join(ITEM_METADATA_FILE), &items)?;
    export::write_json(&output.join("class_skills.json"), &skills)?;
    export::write_json(
        &output.join("catalog_manifest.json"),
        &Manifest {
            catalog_format_version: 1,
            extraction_format_version: source.format_version,
            datacenter_revision: source.datacenter_revision,
            equipment_levels: items.equipment.len(),
            item_categories: items.categories.len(),
            item_cooldowns: items.cooldowns.len(),
            class_skill_groups: skills.len(),
            class_skill_grants: skills.values().map(Vec::len).sum(),
        },
    )
}
