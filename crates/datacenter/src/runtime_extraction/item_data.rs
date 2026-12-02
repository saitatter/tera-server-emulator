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
}

impl ItemTables {
    pub(crate) fn read(doc: &Document, items: &mut ItemCatalog) -> io::Result<Self> {
        let offers = shop_offers(doc)?;
        let ids: HashSet<_> = offers.iter().map(|offer| offer.id).collect();
        let mut metadata = HashMap::new();
        let mut equipment = BTreeMap::new();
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
        })?;

        let mut localized = HashMap::new();
        rows(doc, "StrSheet_Item", |row| {
            let id = row.number("id");
            let name = row.text("string").trim();
            if ids.contains(&id) && !name.is_empty() {
                localized.insert(id, (name.to_owned(), clean_tooltip(row.text("toolTip"))));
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
        })
    }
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
