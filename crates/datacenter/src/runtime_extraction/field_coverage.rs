// SPDX-License-Identifier: AGPL-3.0-only

use std::{collections::BTreeMap, io, path::Path};

use serde::{Deserialize, Serialize};

use crate::{Document, QuestPosition, QuestWorkObject, cache::read_json, combat::load_npcs_tsv};

use super::{Attributes, fields, quest_objects, sheets};

mod quest_events;
mod skills;

#[derive(Clone, Copy, Default)]
enum Source {
    #[default]
    Absent,
    Unusable,
    Present,
}

impl Source {
    fn attribute(row: &Attributes, name: &str, usable: bool) -> Self {
        if usable {
            Self::Present
        } else if row.value(name).is_some() {
            Self::Unusable
        } else {
            Self::Absent
        }
    }

    fn mark(&mut self, usable: bool) {
        if usable {
            *self = Self::Present;
        } else if matches!(self, Self::Absent) {
            *self = Self::Unusable;
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Serialize)]
#[serde(rename_all = "snake_case")]
enum Status {
    SourceAndCatalog,
    SourceOnly,
    CatalogOnly,
    Derived,
    Partial,
    Fallback,
    Estimated,
    NotApplicable,
    SourceAbsent,
    SourceUnusable,
    SourceRowMissing,
}

fn status(source: Option<Source>, projected: bool) -> Status {
    match (source, projected) {
        (Some(Source::Present), true) => Status::SourceAndCatalog,
        (Some(Source::Present), false) => Status::SourceOnly,
        (_, true) => Status::CatalogOnly,
        (Some(Source::Absent), false) => Status::SourceAbsent,
        (Some(Source::Unusable), false) => Status::SourceUnusable,
        (None, false) => Status::SourceRowMissing,
    }
}

type FieldCounts = BTreeMap<&'static str, BTreeMap<Status, usize>>;

#[derive(Clone, Copy, Default, Serialize)]
struct SourceCounts {
    absent: usize,
    unusable: usize,
    present: usize,
}

struct Records<K, const N: usize> {
    rows: BTreeMap<K, [Source; N]>,
    duplicates: usize,
    fields: [SourceCounts; N],
}

impl<K: Ord, const N: usize> Default for Records<K, N> {
    fn default() -> Self {
        Self {
            rows: BTreeMap::new(),
            duplicates: 0,
            fields: [SourceCounts::default(); N],
        }
    }
}

impl<K: Ord, const N: usize> Records<K, N> {
    fn insert(&mut self, key: K, value: [Source; N], keep_first: bool) {
        use std::collections::btree_map::Entry;
        for (total, source) in self.fields.iter_mut().zip(value) {
            match source {
                Source::Absent => total.absent += 1,
                Source::Unusable => total.unusable += 1,
                Source::Present => total.present += 1,
            }
        }
        match self.rows.entry(key) {
            Entry::Vacant(entry) => {
                entry.insert(value);
            }
            Entry::Occupied(mut entry) => {
                self.duplicates += 1;
                if !keep_first {
                    entry.insert(value);
                }
            }
        }
    }
}

#[derive(Serialize)]
struct Section<K: Ord = i32> {
    unique_source_records: usize,
    duplicate_source_records: usize,
    catalog_records: usize,
    source_fields: BTreeMap<&'static str, SourceCounts>,
    fields: FieldCounts,
    #[serde(skip_serializing_if = "BTreeMap::is_empty")]
    records: BTreeMap<K, BTreeMap<&'static str, Status>>,
}

impl<K: Ord> Section<K> {
    fn new<const N: usize>(
        source: &Records<impl Ord, N>,
        catalog_records: usize,
        source_names: [&'static str; N],
        fields: &[&'static str],
    ) -> Self {
        Self {
            unique_source_records: source.rows.len(),
            duplicate_source_records: source.duplicates,
            catalog_records,
            source_fields: source_names.into_iter().zip(source.fields).collect(),
            fields: fields
                .iter()
                .map(|&field| (field, BTreeMap::new()))
                .collect(),
            records: BTreeMap::new(),
        }
    }

    fn observe<const N: usize>(&mut self, key: Option<K>, values: [(&'static str, Status); N]) {
        for (field, state) in values {
            *self
                .fields
                .entry(field)
                .or_default()
                .entry(state)
                .or_default() += 1;
        }
        if let Some(key) = key {
            self.records.insert(key, values.into_iter().collect());
        }
    }
}

#[derive(Serialize)]
pub(crate) struct Report {
    format_version: u32,
    datacenter_revision: u32,
    scope: &'static str,
    npc_phases: Section,
    teleports: Section,
    work_objects: Section,
    quest_events: quest_events::Report,
    player_skills: Section,
    npc_attacks: Section,
}

pub(crate) fn report(doc: &Document, directory: &Path) -> io::Result<Report> {
    let teleport_source = teleport_fields(doc)?;
    let teleports = teleport_report(directory, &teleport_source)?;
    let work_objects = work_report(doc, directory, &teleport_source)?;
    let (player_skills, npc_attacks) = skills::report(doc, directory)?;
    Ok(Report {
        format_version: 2,
        datacenter_revision: doc.version,
        scope: "Raw source availability and native catalog population before overlays or runtime defaults",
        npc_phases: npc_report(doc, directory)?,
        teleports,
        work_objects,
        quest_events: quest_events::report(doc, directory)?,
        player_skills,
        npc_attacks,
    })
}

fn npc_report(doc: &Document, directory: &Path) -> io::Result<Section> {
    const FIELDS: [&str; 4] = [
        "appearQuestId",
        "appearQuestTaskId",
        "hideQuestId",
        "hideQuestTaskId",
    ];
    let mut source = Records::default();
    for sheet in sheets(doc, "NpcData")? {
        let zone = fields(doc, Some(sheet))?.integer("huntingZoneId", 0);
        if zone == 0 {
            continue;
        }
        for row in doc.children(sheet)? {
            let row = fields(doc, Some(row))?;
            let id = row.integer("id", 0);
            if id != 0 {
                source.insert(
                    (zone, id),
                    FIELDS.map(|field| Source::attribute(&row, field, row.integer(field, 0) > 0)),
                    false,
                );
            }
        }
    }
    let catalog = load_npcs_tsv(&directory.join("npcs.tsv"))?;
    let mut report = Section::new(&source, catalog.len(), FIELDS, &FIELDS);
    for npc in catalog.values() {
        let key = (
            i32::from(npc.key.hunting_zone_id),
            npc.key.template_id as i32,
        );
        let raw = source.rows.get(&key);
        let saved = [
            npc.appear_quest_id,
            npc.appear_quest_task_id,
            npc.hide_quest_id,
            npc.hide_quest_task_id,
        ];
        report.observe(
            None,
            std::array::from_fn::<_, 4, _>(|i| {
                (FIELDS[i], status(raw.map(|row| row[i]), saved[i] > 0))
            }),
        );
    }
    Ok(report)
}

fn teleport_fields(doc: &Document) -> io::Result<Records<i32, 2>> {
    let mut source = Records::default();
    for sheet in sheets(doc, "TeleportData")? {
        for group in doc.children(sheet)? {
            for entry in doc.children(group)? {
                let row = fields(doc, Some(entry))?;
                let id = row.integer("uniqueId", 0);
                let zone = row.integer("continentId", 0);
                if id > 0 && zone > 0 {
                    source.insert(
                        id,
                        [
                            Source::attribute(
                                &row,
                                "pos",
                                quest_objects::exact_position(zone, row.text("pos")).is_some(),
                            ),
                            Source::attribute(
                                &row,
                                "dir",
                                quest_objects::packed_heading(row.text("dir")).is_some(),
                            ),
                        ],
                        true,
                    );
                }
            }
        }
    }
    Ok(source)
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct CatalogTeleport {
    id: i32,
    destination: Option<QuestPosition>,
    heading: Option<i16>,
}

fn teleport_report(directory: &Path, source: &Records<i32, 2>) -> io::Result<Section> {
    let rows = read_json::<Vec<CatalogTeleport>>(&directory.join("teleports.json"))?;
    let mut report = Section::new(
        source,
        rows.len(),
        ["pos", "dir"],
        &["destination", "heading"],
    );
    for row in rows {
        let raw = source.rows.get(&row.id);
        report.observe(
            Some(row.id),
            [
                (
                    "destination",
                    status(raw.map(|fields| fields[0]), row.destination.is_some()),
                ),
                (
                    "heading",
                    status(raw.map(|fields| fields[1]), row.heading.is_some()),
                ),
            ],
        );
    }
    Ok(report)
}

fn work_report(
    doc: &Document,
    directory: &Path,
    teleports: &Records<i32, 2>,
) -> io::Result<Section> {
    let mut source = Records::default();
    let rows = read_json::<Vec<QuestWorkObject>>(&directory.join("work_objects.json"))?;
    let projected: std::collections::BTreeSet<_> = rows.iter().map(|row| row.template_id).collect();
    let mut authored_scopes = std::collections::BTreeSet::new();
    for sheet in sheets(doc, "WorkObjectData")? {
        for entry in doc.children(sheet)? {
            let row = fields(doc, Some(entry))?;
            let id = row.integer("templateId", 0);
            let authored_scope = row.integer("isForQuestId", 0) > 0;
            if authored_scope {
                authored_scopes.insert(id);
            } else if !projected.contains(&id) {
                continue;
            }
            let mut effects = [Source::Absent; 3];
            for group in doc.children(entry)? {
                if doc.name(group)? != "WorkGroup" {
                    continue;
                }
                for effect in doc.children(group)? {
                    let attrs = fields(doc, Some(effect))?;
                    match attrs.text("type") {
                        "teleport" => effects[0].mark(attrs.integer("teleportId", 0) > 0),
                        "item" => effects[1].mark(attrs.integer("itemId", 0) > 0),
                        "npc" | "abnormality" => effects[2].mark(true),
                        _ => {}
                    }
                }
            }
            source.insert(id, effects, false);
        }
    }
    let mut report = Section::new(
        &source,
        rows.len(),
        ["teleport_id", "grant_items", "outcomes"],
        &[
            "teleport_id",
            "grant_items",
            "outcomes",
            "destination",
            "quest_scope",
        ],
    );
    for row in rows {
        let raw = source.rows.get(&row.template_id);
        let direct_destination = teleports.rows.get(&row.teleport_id).map(|row| row[0]);
        let destination = if row.destination.is_some()
            && row.teleport_id > 0
            && let Some(Source::Absent | Source::Unusable) = direct_destination
        {
            Status::Derived
        } else {
            status(
                direct_destination.or_else(|| raw.map(|_| Source::Absent)),
                row.destination.is_some(),
            )
        };
        report.observe(
            Some(row.template_id),
            [
                (
                    "teleport_id",
                    status(raw.map(|row| row[0]), row.teleport_id > 0),
                ),
                (
                    "grant_items",
                    status(raw.map(|row| row[1]), !row.grant_items.is_empty()),
                ),
                (
                    "outcomes",
                    status(raw.map(|row| row[2]), !row.outcomes.is_empty()),
                ),
                ("destination", destination),
                (
                    "quest_scope",
                    if authored_scopes.contains(&row.template_id) {
                        Status::SourceAndCatalog
                    } else if raw.is_some() {
                        Status::Derived
                    } else {
                        Status::SourceRowMissing
                    },
                ),
            ],
        );
    }
    Ok(report)
}
