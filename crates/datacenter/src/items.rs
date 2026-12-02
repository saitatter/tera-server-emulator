// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    collections::{BTreeMap, HashMap},
    io,
    path::Path,
};

use serde::{Deserialize, Serialize, Serializer};

use crate::cache::read_json;

#[derive(Clone, Copy, Default, Serialize)]
#[serde(rename_all = "PascalCase")]
pub(crate) struct EquipmentCombatStats {
    pub(crate) min_atk: i32,
    pub(crate) max_atk: i32,
    pub(crate) defense: i32,
    pub(crate) impact: i32,
    pub(crate) balance: i32,
}

#[derive(Clone, Copy, Deserialize, Serialize)]
#[serde(rename_all = "PascalCase")]
pub(crate) struct EquipmentStats {
    pub(crate) item_id: u32,
    #[serde(flatten, skip_deserializing)]
    pub(crate) combat: EquipmentCombatStats,
    pub(crate) item_level: i32,
    #[serde(default)]
    pub(crate) cool_time_sec: i32,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct ItemUse {
    template_id: u32,
    category: String,
}

pub(crate) const ITEM_METADATA_FILE: &str = "item_metadata.json";

#[derive(Default, Deserialize, Serialize)]
pub struct ItemCatalog {
    #[serde(serialize_with = "serialize_ordered")]
    pub(crate) equipment: HashMap<u32, i32>,
    #[serde(serialize_with = "serialize_ordered")]
    pub(crate) categories: HashMap<u32, String>,
    #[serde(serialize_with = "serialize_ordered")]
    pub(crate) cooldowns: HashMap<u32, i32>,
}

fn serialize_ordered<T: Serialize, S: Serializer>(
    map: &HashMap<u32, T>,
    serializer: S,
) -> Result<S::Ok, S::Error> {
    map.iter().collect::<BTreeMap<_, _>>().serialize(serializer)
}

impl ItemCatalog {
    pub fn from_cache(directory: &Path) -> io::Result<Self> {
        if let Some(items) = read_json::<Option<Self>>(&directory.join(ITEM_METADATA_FILE))? {
            return Ok(items);
        }
        let equipment = read_json::<Vec<EquipmentStats>>(&directory.join("equipment_stats.json"))?;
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
