// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    collections::{BTreeMap, HashMap, HashSet},
    io,
};

use serde::Serialize;

use crate::{
    Document, QuestPosition, QuestWorkObject, Value,
    cache::{QuestCollectionEntry, QuestItemAmount},
};

use super::{fields, first_child, quests, read_position, rows, sheets};

#[derive(Serialize)]
#[serde(rename_all = "PascalCase")]
pub(crate) struct WorkObject {
    #[serde(flatten)]
    work: QuestWorkObject,
    teleport_id: i32,
}

#[derive(Serialize)]
#[serde(rename_all = "PascalCase")]
pub(crate) struct Teleport {
    id: i32,
    zone_id: i32,
    destination: Option<QuestPosition>,
    heading: Option<i16>,
}

pub(crate) struct QuestObjects {
    pub(crate) work_objects: Vec<WorkObject>,
    pub(crate) collections: Vec<QuestCollectionEntry>,
    pub(crate) teleports: Vec<Teleport>,
}

impl QuestObjects {
    pub(crate) fn read(doc: &Document, quests: &BTreeMap<i32, quests::Quest>) -> io::Result<Self> {
        let teleports = teleports(doc)?;
        Ok(Self {
            work_objects: work_objects(doc, quests, &teleports)?,
            collections: collections(doc)?,
            teleports: teleports.into_values().collect(),
        })
    }

    pub(crate) fn work_locations(&self) -> usize {
        self.work_objects
            .iter()
            .map(|record| record.work.locations.len())
            .sum()
    }
}

fn object_positions(doc: &Document, sheet: &str) -> io::Result<HashMap<i32, Vec<QuestPosition>>> {
    let mut positions = HashMap::<_, Vec<_>>::new();
    rows(doc, sheet, |row| {
        let locations = positions.entry(row.integer("templateId", 0)).or_default();
        for token in row.text("string").split('|') {
            let Some((zone, coordinates)) = token.split_once('#') else {
                continue;
            };
            let Ok(zone_id) = zone.trim().parse::<i32>() else {
                continue;
            };
            if let Some(position) = exact_position(zone_id, coordinates) {
                locations.push(position);
            }
        }
    })?;
    for locations in positions.values_mut() {
        let mut seen = HashSet::new();
        locations.retain(|p| {
            let bits = [p.x, p.y, p.z].map(|coordinate| {
                if coordinate == 0.0 {
                    0
                } else {
                    coordinate.to_bits()
                }
            });
            seen.insert((p.zone_id, bits))
        });
    }
    Ok(positions)
}

fn exact_position(zone_id: i32, text: &str) -> Option<QuestPosition> {
    let mut coordinates = text.split(',');
    let [x, y, z] = read_position(&mut coordinates)?;
    coordinates
        .next()
        .is_none()
        .then_some(QuestPosition { zone_id, x, y, z })
}

fn teleports(doc: &Document) -> io::Result<BTreeMap<i32, Teleport>> {
    let mut teleports = BTreeMap::new();
    for sheet in sheets(doc, "TeleportData")? {
        for group in doc.children(sheet)? {
            for entry in doc.children(group)? {
                let attrs = fields(doc, Some(entry))?;
                let id = attrs.integer("uniqueId", 0);
                let zone_id = attrs.integer("continentId", 0);
                if id > 0 && zone_id > 0 {
                    let heading = attrs
                        .text("dir")
                        .trim()
                        .parse::<f32>()
                        .ok()
                        .filter(|v| v.is_finite())
                        .map(|deg| (deg % 360.0 * (65536.0 / 360.0)) as i32 as i16);
                    teleports.entry(id).or_insert_with(|| Teleport {
                        id,
                        zone_id,
                        destination: exact_position(zone_id, attrs.text("pos")),
                        heading,
                    });
                }
            }
        }
    }
    Ok(teleports)
}

fn work_objects(
    doc: &Document,
    quests: &BTreeMap<i32, quests::Quest>,
    teleports: &BTreeMap<i32, Teleport>,
) -> io::Result<Vec<WorkObject>> {
    let positions = object_positions(doc, "StrSheet_WorkObjectLoc")?;
    let mut work_objects = BTreeMap::new();
    for sheet in sheets(doc, "WorkObjectData")? {
        for item in doc.children(sheet)? {
            let attrs = fields(doc, Some(item))?;
            let template_id = attrs.integer("templateId", 0);
            let quest_id = attrs.integer("isForQuestId", 0);
            let Some(locations) = positions
                .get(&template_id)
                .filter(|locations| !locations.is_empty())
            else {
                continue;
            };
            if quest_id <= 0 {
                continue;
            }
            let script = fields(doc, first_child(doc, Some(item), "ActionScript")?)?;
            let mut effect_groups = Vec::new();
            for child in doc.children(item)? {
                if doc.name(child)? == "WorkGroup" {
                    effect_groups.push(child);
                }
            }
            let mut teleport = None;
            let mut grant_items = Vec::new();
            if let [group] = effect_groups.as_slice()
                && fields(doc, Some(*group))?.float("prob", 1.0) == 1.0
            {
                for effect in doc.children(*group)? {
                    let attrs = fields(doc, Some(effect))?;
                    if attrs.float("prob", 1.0) != 1.0 {
                        continue;
                    }
                    match attrs.text("type") {
                        "teleport" if teleport.is_none() => {
                            teleport = Some((
                                attrs.integer("teleportId", 0),
                                attrs.integer("pcDespawnScriptId", 0).max(0) as u32,
                            ));
                        }
                        "item" => {
                            let id = attrs.integer("itemId", 0);
                            let amount = attrs.integer("amountMin", 0);
                            if id > 0 && amount > 0 && amount == attrs.integer("amountMax", 0) {
                                grant_items.push(QuestItemAmount {
                                    item_id: id as u32,
                                    amount,
                                });
                            }
                        }
                        _ => {}
                    }
                }
            }
            let first_task = attrs.integer("firstTaskId", 0);
            let last_task = attrs.integer("lastTaskId", 0);
            let (teleport_id, departure_script_id) = teleport.unwrap_or_default();
            let record = teleports.get(&teleport_id);
            let destination = record.and_then(|teleport| {
                teleport.destination.or_else(|| {
                    quests.get(&quest_id)?.work_destination(
                        template_id,
                        first_task..=last_task,
                        teleport.zone_id,
                    )
                })
            });
            work_objects.insert(
                template_id,
                WorkObject {
                    teleport_id,
                    work: QuestWorkObject {
                        template_id,
                        quest_id,
                        first_task,
                        last_task,
                        prepare_ms: attrs.integer("prepareDuration", 0).max(0) as u64,
                        locations: locations.clone(),
                        social_motion_id: attrs.integer("socialMotionId", 0),
                        visual_npc: None,
                        start_script_id: script.integer("start", 0).max(0) as u32,
                        end_script_id: script.integer("end", 0).max(0) as u32,
                        departure_script_id,
                        destination,
                        teleport_heading: record.and_then(|teleport| teleport.heading),
                        grant_items,
                    },
                },
            );
        }
    }
    Ok(work_objects.into_values().collect())
}

fn collections(doc: &Document) -> io::Result<Vec<QuestCollectionEntry>> {
    let positions = object_positions(doc, "StrSheet_CollectionLoc")?;
    let mut collections = BTreeMap::new();
    rows(doc, "Collections", |row| {
        let template_id = row.integer("collectionId", 0);
        if matches!(row.value("questCollection"), Some(Value::Bool(true)))
            && let Some(locations) = positions
                .get(&template_id)
                .filter(|locations| !locations.is_empty())
        {
            collections.insert(
                template_id,
                QuestCollectionEntry {
                    template_id,
                    locations: locations.clone(),
                },
            );
        }
    })?;
    Ok(collections.into_values().collect())
}
