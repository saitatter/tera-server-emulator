// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    collections::{BTreeMap, HashMap, HashSet},
    io,
};

use serde::Serialize;

use crate::{
    Document, ItemCatalog,
    cache::ShopCatalogItem,
    items::{EquipmentCombatStats, EquipmentStats},
};

use super::{Attributes, fields, rows, sheets};

#[derive(Clone, Copy, Default)]
struct EquipmentTemplate {
    combat: EquipmentCombatStats,
    level: i32,
}

pub(crate) fn populate_items(doc: &Document, items: &mut ItemCatalog) -> io::Result<()> {
    read_items(doc, items, |_, _, _| {})
}

fn read_items(
    doc: &Document,
    items: &mut ItemCatalog,
    mut visit: impl FnMut(u32, &Attributes, Option<EquipmentStats>),
) -> io::Result<()> {
    let mut templates = HashMap::new();
    rows(doc, "EquipmentData", |row| {
        let id = row.number("equipmentId");
        if id > 0 {
            templates.insert(
                id,
                EquipmentTemplate {
                    combat: EquipmentCombatStats {
                        min_atk: row.integer("minAtk", 0).max(0),
                        max_atk: row.integer("maxAtk", 0).max(0),
                        defense: row.integer("def", 0).max(0),
                        impact: row.integer("impact", 0).max(0),
                        balance: row.integer("balance", 0).max(0),
                    },
                    level: row.number("level") as i32,
                },
            );
        }
    })?;
    rows(doc, "ItemData", |row| {
        let id = row.number("id");
        if id == 0 {
            return;
        }
        let cooldown = row.number("coolTime") as i32;
        if cooldown > 0 {
            items.cooldowns.entry(id).or_insert(cooldown);
        }
        let category = row.text("category");
        if !category.is_empty() {
            items
                .categories
                .entry(id)
                .or_insert_with(|| category.to_owned());
        }
        let template = templates
            .get(&row.number("linkEquipmentId"))
            .or_else(|| templates.get(&id));
        let equipment = (template.is_some() || cooldown > 0).then(|| {
            let template = template.copied().unwrap_or_default();
            let item_level = if template.level > 0 {
                template.level
            } else {
                row.number("level") as i32
            };
            items.equipment.entry(id).or_insert(item_level);
            items.combat_stats.entry(id).or_insert(template.combat);
            EquipmentStats {
                item_id: id,
                combat: template.combat,
                item_level,
                cool_time_sec: cooldown,
            }
        });
        visit(id, &row, equipment);
    })
}

#[derive(Default)]
struct ShopMetadata {
    category: String,
    rare_grade: i32,
    icon: String,
}

#[derive(Serialize)]
#[serde(rename_all = "PascalCase")]
pub(crate) struct ShopEntry {
    #[serde(flatten)]
    item: ShopCatalogItem,
    rare_grade: i32,
    icon: String,
    tooltip: String,
}

pub(crate) struct ItemTables {
    pub(crate) equipment: Vec<EquipmentStats>,
    pub(crate) shop: Vec<ShopEntry>,
    pub(crate) item_use: Vec<ItemUse>,
}

impl ItemTables {
    pub(crate) fn read(doc: &Document, items: &mut ItemCatalog) -> io::Result<Self> {
        let offers = shop_offers(doc)?;
        let ids: HashSet<_> = offers.iter().map(|offer| offer.id).collect();
        let mount_vehicles = mount_vehicles(doc)?;
        let mut localized = HashMap::new();
        rows(doc, "StrSheet_Item", |row| {
            let id = row.number("id");
            let name = row.text("string").trim();
            if id > 0 && !name.is_empty() {
                let tooltip = if ids.contains(&id) {
                    clean_tooltip(row.text("toolTip"))
                } else {
                    String::new()
                };
                localized.insert(id, (name.to_owned(), tooltip));
            }
        })?;
        let mut metadata = HashMap::new();
        let mut equipment = BTreeMap::new();
        let mut item_use = BTreeMap::new();
        read_items(doc, items, |id, row, stats| {
            if let Some(stats) = stats {
                equipment.insert(id, stats);
            }
            if ids.contains(&id) {
                metadata.insert(
                    id,
                    ShopMetadata {
                        category: row.text("category").to_owned(),
                        rare_grade: row.integer("rareGrade", 0),
                        icon: row.text("icon").to_owned(),
                    },
                );
            }
            let text = localized.get(&id);
            if let Some(item) = item_use_row(
                id,
                row,
                &mount_vehicles,
                text.map(|(name, _)| name.as_str()),
                ids.contains(&id) && text.is_some(),
            ) {
                item_use.insert(id, item);
            }
        })?;
        let shop = offers
            .into_iter()
            .filter_map(|offer| {
                let (name, tooltip) = localized.remove(&offer.id)?;
                let meta = metadata.remove(&offer.id).unwrap_or_default();
                Some(ShopEntry {
                    item: ShopCatalogItem {
                        template_id: offer.id,
                        shop_category: shop_category(&meta.category, &name).to_owned(),
                        raw_category: meta.category,
                        source: offer.source.to_owned(),
                        price: offer.price,
                        amount: offer.amount,
                        name,
                    },
                    rare_grade: meta.rare_grade,
                    icon: meta.icon,
                    tooltip,
                })
            })
            .collect();
        Ok(Self {
            equipment: equipment.into_values().collect(),
            shop,
            item_use: item_use.into_values().collect(),
        })
    }
}

#[derive(Serialize)]
#[serde(rename_all = "PascalCase")]
pub(crate) struct ItemUse {
    template_id: u32,
    name: String,
    category: String,
    combat_item_type: String,
    link_skill_id: i32,
    vehicle_id: u32,
}

fn mount_vehicles(doc: &Document) -> io::Result<HashMap<i32, u32>> {
    let mut vehicles = HashMap::new();
    for sheet in sheets(doc, "SkillData")? {
        for skill in doc.children(sheet)? {
            let skill_id = fields(doc, Some(skill))?.integer("id", 0);
            if skill_id <= 0 {
                continue;
            }
            for entry in doc.children(skill)? {
                if doc.name(entry)? == "Mount" {
                    let vehicle_id = fields(doc, Some(entry))?.integer("vehicleId", 0) as u32;
                    if vehicle_id > 0 {
                        vehicles.insert(skill_id, vehicle_id);
                        break;
                    }
                }
            }
        }
    }
    Ok(vehicles)
}

fn item_use_row(
    id: u32,
    row: &Attributes,
    mount_vehicles: &HashMap<i32, u32>,
    name: Option<&str>,
    offered: bool,
) -> Option<ItemUse> {
    let category = row.text("category");
    let combat_item_type = row.text("combatItemType");
    let link_skill_id = row.integer("linkSkillId", 0);
    if link_skill_id <= 0
        && !offered
        && !category.to_ascii_lowercase().starts_with("style_")
        && !["underwear", "skillbook"]
            .iter()
            .any(|key| category.eq_ignore_ascii_case(key))
        && ![
            "GET_SERVANT",
            "POTION",
            "DISPEL",
            "TELEPORT",
            "SKILLBOOK",
            "BOX",
            "CAMPFIRE",
        ]
        .iter()
        .any(|key| combat_item_type.eq_ignore_ascii_case(key))
    {
        return None;
    }
    Some(ItemUse {
        template_id: id,
        name: name.map_or_else(|| format!("Item #{id}"), str::to_owned),
        category: category.to_owned(),
        combat_item_type: combat_item_type.to_owned(),
        link_skill_id,
        vehicle_id: mount_vehicles.get(&link_skill_id).copied().unwrap_or(0),
    })
}

struct Offer {
    id: u32,
    source: &'static str,
    amount: u32,
    price: u32,
}

fn shop_offers(doc: &Document) -> io::Result<Vec<Offer>> {
    let mut offers = Vec::new();
    let mut seen = HashSet::new();
    for sheet in sheets(doc, "VIPShop")? {
        for slots in doc.children(sheet)? {
            for list in doc.children(slots)? {
                for entry in doc.children(list)? {
                    let attrs = fields(doc, Some(entry))?;
                    let id = attrs.number("templateId");
                    if id > 0 && seen.insert(id) {
                        offers.push(Offer {
                            id,
                            source: "VIPShop",
                            amount: attrs.integer("amount", 1).max(1) as u32,
                            price: attrs.integer("token", 0).max(0) as u32,
                        });
                    }
                }
            }
        }
    }
    rows(doc, "StyleShopItemList", |row| {
        let id = row.number("id");
        if id > 0 && seen.insert(id) {
            offers.push(Offer {
                id,
                source: "StyleShop",
                amount: 1,
                price: 0,
            });
        }
    })?;
    Ok(offers)
}

fn shop_category(category: &str, name: &str) -> &'static str {
    match category.to_ascii_lowercase().as_str() {
        "skillbook" => "Mounts",
        "servant" => "Pets",
        "style_body" | "underwear" => "Costumes",
        "style_hair" | "style_face" | "style_back" | "style_foot_print" => "Accessories",
        category if category.starts_with("style_") => "Weapon Skins",
        "combat" | "cooking" | "fishing" | "service" => "Consumables",
        "magical" => {
            let name = name.to_ascii_lowercase();
            if name.contains("weapon") {
                "Weapon Skins"
            } else if [
                "costume", "dress", "uniform", "suit", "wrap", "yukata", "hanbok",
            ]
            .iter()
            .any(|token| name.contains(token))
            {
                "Costumes"
            } else {
                "Boxes & Emotes"
            }
        }
        _ => "Other",
    }
}

fn clean_tooltip(raw: &str) -> String {
    let mut text = String::new();
    let mut in_tag = false;
    for character in raw.chars() {
        match character {
            '<' => in_tag = true,
            '>' => {
                in_tag = false;
                text.push(' ');
            }
            '\r' | '\n' if !in_tag => text.push(' '),
            character if !in_tag => text.push(character),
            _ => {}
        }
    }
    for (token, replacement) in [
        ("$BR", " "),
        ("$H_W_GOOD", ""),
        ("$H_W_BAD", ""),
        ("$COLOR_END", ""),
    ] {
        let uppercase = text.to_ascii_uppercase();
        for (start, _) in uppercase.rmatch_indices(token) {
            text.replace_range(start..start + token.len(), replacement);
        }
    }
    let cleaned = text
        .split(' ')
        .filter(|part| !part.is_empty())
        .collect::<Vec<_>>()
        .join(" ");
    let cleaned = cleaned.trim();
    let utf16: Vec<_> = cleaned.encode_utf16().collect();
    if utf16.len() <= 220 {
        cleaned.to_owned()
    } else {
        String::from_utf16_lossy(&utf16[..217]) + "..."
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tooltip_cleanup_preserves_unicode_and_uses_utf16_length() {
        assert_eq!(
            clean_tooltip(" <b>Șir</b>$br\r\n$h_w_good B $COLOR_END"),
            "Șir B"
        );
        let input = "😀".repeat(111);
        let output = clean_tooltip(&input);
        assert_eq!(output.encode_utf16().count(), 220);
        assert!(output.ends_with("�..."));
    }
}
