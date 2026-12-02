// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    collections::{BTreeMap, HashMap},
    io,
};

use crate::{Document, Element, ItemCatalog, Value, cache::SkillGrant};

pub(crate) mod combat_skills;
pub(crate) mod quest_objects;
pub(crate) mod quests;
pub(crate) mod world_npcs;

struct Attributes(Vec<(String, Value)>);

impl Attributes {
    fn value(&self, name: &str) -> Option<&Value> {
        self.0
            .iter()
            .find(|(key, _)| key == name)
            .map(|(_, value)| value)
    }

    fn number(&self, name: &str) -> u32 {
        match self.value(name) {
            Some(Value::Integer(number)) => (*number as i32).max(0) as u32,
            Some(Value::Text(text)) => text.parse().unwrap_or_default(),
            _ => 0,
        }
    }

    fn text(&self, name: &str) -> &str {
        match self.value(name) {
            Some(Value::Text(text)) => text,
            _ => "",
        }
    }

    fn flag(&self, name: &str) -> bool {
        match self.value(name) {
            Some(Value::Bool(value)) => *value,
            Some(Value::Integer(number)) => *number != 0,
            Some(Value::Text(text)) => text == "1" || text.eq_ignore_ascii_case("true"),
            _ => false,
        }
    }

    fn integer(&self, name: &str, fallback: i32) -> i32 {
        match self.value(name) {
            Some(Value::Integer(value)) => *value as i32,
            Some(Value::Text(text)) => text.trim().parse().unwrap_or(fallback),
            _ => fallback,
        }
    }

    fn float(&self, name: &str, fallback: f32) -> f32 {
        match self.value(name) {
            Some(Value::Float(value)) => *value,
            Some(Value::Integer(value)) => *value as f32,
            _ => fallback,
        }
    }
}

fn fields(doc: &Document, row: Option<Element<'_>>) -> io::Result<Attributes> {
    Ok(Attributes(
        row.map(|row| doc.attributes(row))
            .transpose()?
            .unwrap_or_default(),
    ))
}

fn first_child<'a>(
    doc: &'a Document,
    parent: Option<Element<'a>>,
    name: &str,
) -> io::Result<Option<Element<'a>>> {
    if let Some(parent) = parent {
        for child in doc.children(parent)? {
            if doc.name(child)? == name {
                return Ok(Some(child));
            }
        }
    }
    Ok(None)
}

fn sheets<'a>(doc: &'a Document, name: &str) -> io::Result<Vec<Element<'a>>> {
    let mut matching = Vec::new();
    for sheet in doc.children(doc.root()?)? {
        if doc.name(sheet)? == name {
            matching.push(sheet);
        }
    }
    Ok(matching)
}

fn rows(doc: &Document, sheet_name: &str, mut visit: impl FnMut(Attributes)) -> io::Result<()> {
    for sheet in sheets(doc, sheet_name)? {
        for entry in doc.children(sheet)? {
            visit(fields(doc, Some(entry))?);
        }
    }
    Ok(())
}

fn read_position<'a>(parts: &mut impl Iterator<Item = &'a str>) -> Option<[f32; 3]> {
    let mut position = [0.0; 3];
    for coordinate in &mut position {
        let value = parts.next()?.trim().parse::<f32>().ok()?;
        if !value.is_finite() {
            return None;
        }
        *coordinate = value;
    }
    Some(position)
}

pub(crate) fn items(doc: &Document, items: &mut ItemCatalog) -> io::Result<()> {
    let mut levels = HashMap::new();
    rows(doc, "EquipmentData", |row| {
        let id = row.number("equipmentId");
        if id > 0 {
            levels.insert(id, row.number("level") as i32);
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
        let equipment_level = levels
            .get(&row.number("linkEquipmentId"))
            .or_else(|| levels.get(&id))
            .copied();
        if equipment_level.is_some() || cooldown > 0 {
            let level = equipment_level
                .filter(|&level| level > 0)
                .unwrap_or_else(|| row.number("level") as i32);
            items.equipment.entry(id).or_insert(level);
        }
    })
}

fn class_index(class: &str) -> Option<i32> {
    const CLASSES: [&str; 13] = [
        "warrior",
        "lancer",
        "slayer",
        "berserker",
        "sorcerer",
        "archer",
        "priest",
        "elementalist",
        "soulless",
        "engineer",
        "fighter",
        "assassin",
        "glaiver",
    ];
    CLASSES
        .iter()
        .position(|name| class.eq_ignore_ascii_case(name))
        .map(|index| index as i32)
}

fn selector(row: &Attributes) -> Option<(i32, i32, i32)> {
    let class = row.text("class").trim();
    let class = if class.eq_ignore_ascii_case("common") {
        -1
    } else {
        class_index(class)?
    };
    let race = match row.text("race").trim().to_ascii_lowercase().as_str() {
        "human" => 0,
        "highelf" => 1,
        "aman" => 2,
        "castanic" => 3,
        "popori" | "elin" => 4,
        "baraka" => 5,
        _ => -1,
    };
    let gender = match row.text("gender").trim().to_ascii_lowercase().as_str() {
        _ if row.text("race").trim().eq_ignore_ascii_case("elin") => 1,
        "male" => 0,
        "female" => 1,
        _ => -1,
    };
    Some((class, race, gender))
}

pub(crate) fn skills(doc: &Document) -> io::Result<HashMap<i32, Vec<SkillGrant>>> {
    let mut grants = BTreeMap::<_, i32>::new();
    let mut record = |(class, race, gender), id, active, level: i32| {
        if id != 0 {
            let level = level.max(1);
            grants
                .entry((class, id, active, race, gender))
                .and_modify(|saved| *saved = (*saved).min(level))
                .or_insert(level);
        }
    };
    rows(doc, "DefaultSkillSet", |row| {
        if let Some(selection) = selector(&row) {
            for (field, active) in [("activeSkillIdList", true), ("passiveSkillIdList", false)] {
                for id in row
                    .text(field)
                    .split(';')
                    .filter_map(|id| id.trim().parse::<u64>().ok())
                {
                    record(selection, id, active, 1);
                }
            }
        }
    })?;
    rows(doc, "SkillGetConList", |row| {
        if let Some((class, race, gender)) = selector(&row)
            && (class >= 0 || race >= 0)
        {
            record(
                (class, race, gender),
                u64::from(row.number("skillId")),
                row.flag("isActive"),
                row.number("level") as i32,
            );
        }
    })?;
    let mut skills = HashMap::<_, Vec<_>>::new();
    for ((class, skill_id, is_active, race, gender), required_level) in grants {
        skills.entry(class).or_default().push(SkillGrant {
            skill_id,
            is_active,
            race,
            gender,
            required_level,
        });
    }
    for class_skills in skills.values_mut() {
        class_skills.sort_by_key(|skill| (skill.required_level, skill.skill_id));
    }
    Ok(skills)
}
