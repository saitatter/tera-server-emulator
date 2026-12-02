// SPDX-License-Identifier: AGPL-3.0-only

use std::{collections::HashMap, io, path::Path};

use serde::Deserialize;

use crate::cache::read_json;

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Equipment {
    item_id: u32,
    item_level: i32,
    #[serde(default)]
    cool_time_sec: i32,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct ItemUse {
    template_id: u32,
    category: String,
}

#[derive(Default)]
pub struct ItemCatalog {
    pub(crate) equipment: HashMap<u32, i32>,
    pub(crate) categories: HashMap<u32, String>,
    pub(crate) cooldowns: HashMap<u32, i32>,
}

impl ItemCatalog {
    pub fn from_cache(directory: &Path) -> io::Result<Self> {
        let equipment = read_json::<Vec<Equipment>>(&directory.join("equipment_stats.json"))?;
        Ok(Self {
            cooldowns: equipment
                .iter()
                .filter(|row| row.cool_time_sec > 0)
                .map(|row| (row.item_id, row.cool_time_sec))
                .collect(),
            equipment: equipment
                .into_iter()
                .map(|row| (row.item_id, row.item_level))
                .collect(),
            categories: read_json::<Vec<ItemUse>>(&directory.join("item_use.json"))?
                .into_iter()
                .map(|row| (row.template_id, row.category))
                .collect(),
        })
    }

    pub fn item_level(&self, template: u32) -> Option<i32> {
        self.equipment
            .get(&template)
            .copied()
            .filter(|&level| level > 0)
    }

    pub fn cooldown_sec(&self, template: u32) -> i32 {
        self.cooldowns.get(&template).copied().unwrap_or(10)
    }

    pub fn category(&self, template: u32) -> Option<&str> {
        self.categories.get(&template).map(String::as_str)
    }
}
