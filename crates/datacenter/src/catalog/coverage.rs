// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    collections::BTreeMap,
    fs::{self, File},
    io::{self, BufWriter, Write},
    path::Path,
};

use serde::{Deserialize, Serialize};

use super::{
    Manifest,
    integrity::{check_source, invalid, read_json, read_manifest},
    references,
};
use crate::{
    export::{ImageMetadata, write_json},
    runtime_extraction::{field_coverage, reference_sources},
};

#[derive(Deserialize)]
struct RawSheet {
    occurrences: usize,
    elements: usize,
    attributes: usize,
    #[serde(default)]
    unclassified_types: BTreeMap<u16, usize>,
    unresolved_string_candidates: BTreeMap<u16, usize>,
}

#[derive(Serialize)]
struct UnknownAttributes<'a> {
    datacenter_revision: u32,
    scope: &'static str,
    sheets: BTreeMap<&'a str, &'a BTreeMap<u16, usize>>,
    unclassified_types_by_sheet: BTreeMap<&'a str, &'a BTreeMap<u16, usize>>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct QuestTasks {
    tasks: Vec<TaskKind>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct TaskKind {
    kind: u8,
}

#[derive(Serialize)]
struct UnresolvedSkills<'a> {
    scope: &'static str,
    references: Vec<&'a references::MissingReference>,
}

/// Writes coverage reports for an extraction and its generated catalog.
pub fn coverage(input: &Path, directory: &Path, output: &Path) -> io::Result<()> {
    let manifest = read_manifest(directory)?;
    let (source, document, _) = check_source(input, &manifest)?;
    let unresolved = references::inspect(directory, &manifest)?;
    let sheets: BTreeMap<String, RawSheet> = read_json(input, "sheet_coverage.json")?;
    if sheets.len() != source.sheet_names
        || sheets
            .values()
            .map(|sheet| sheet.occurrences)
            .sum::<usize>()
            != source.sheet_occurrences
        || sheets
            .values()
            .map(|sheet| sheet.elements)
            .sum::<usize>()
            .checked_add(1)
            != Some(source.elements)
        || sheets.values().map(|sheet| sheet.attributes).sum::<usize>() > source.attributes
    {
        return Err(invalid(
            "Sheet coverage totals differ from the extraction summary",
        ));
    }

    let unknown = UnknownAttributes {
        datacenter_revision: manifest.datacenter_revision,
        scope: "Raw attribute types with unresolved string candidates, grouped by sheet",
        sheets: sheets
            .iter()
            .filter(|(_, row)| !row.unresolved_string_candidates.is_empty())
            .map(|(name, row)| (name.as_str(), &row.unresolved_string_candidates))
            .collect(),
        unclassified_types_by_sheet: sheets
            .iter()
            .filter(|(_, row)| !row.unclassified_types.is_empty())
            .map(|(name, row)| (name.as_str(), &row.unclassified_types))
            .collect(),
    };
    let skills = UnresolvedSkills {
        scope: "Skill grants, redirects, chains and template references missing from the player skill projection",
        references: unresolved
            .iter()
            .filter(|row| {
                matches!(
                    row.table,
                    "player_skills.json" | "class_skills.json" | "skills.tsv"
                )
            })
            .collect(),
    };
    let quests: Vec<QuestTasks> = read_json(directory, "quests.json")?;
    let mut tasks = BTreeMap::new();
    for task in quests.into_iter().flat_map(|quest| quest.tasks) {
        *tasks.entry(task.kind).or_default() += 1;
    }
    let fields = field_coverage::report(&document, directory)?;
    let reference_sources = reference_sources::report(&document, &unresolved)?;
    fs::create_dir(output)?;
    write_json(&output.join("unknown_attributes.json"), &unknown)?;
    write_json(&output.join("unsupported_skills.json"), &skills)?;
    write_json(&output.join("world_field_coverage.json"), &fields)?;
    write_json(
        &output.join("unresolved_references.json"),
        &reference_sources,
    )?;
    let mut report = BufWriter::new(File::create_new(output.join("gameplay_coverage.md"))?);
    write_markdown(
        &mut report,
        &manifest,
        &source,
        &tasks,
        unresolved.len(),
        skills.references.len(),
    )?;
    report.flush()
}

fn write_markdown(
    out: &mut impl Write,
    manifest: &Manifest,
    source: &ImageMetadata,
    tasks: &BTreeMap<u8, usize>,
    unresolved: usize,
    unresolved_skills: usize,
) -> io::Result<()> {
    writeln!(
        out,
        "# Gameplay data coverage\n\nDataCenter revision `{}`\n",
        manifest.datacenter_revision
    )?;
    writeln!(out, "## Raw extraction\n\n| Metric | Count |\n|---|---:|")?;
    for (name, count) in [
        ("Sheet names", source.sheet_names),
        ("Sheet occurrences", source.sheet_occurrences),
        ("Elements", source.elements),
        ("Attributes", source.attributes),
    ] {
        writeln!(out, "| {name} | {count} |")?;
    }
    writeln!(
        out,
        "\n## Typed interpretation\n\n| Metric | Count |\n|---|---:|"
    )?;
    for (name, count) in [
        ("Quests", manifest.quests),
        ("Quest tasks", manifest.quest_tasks),
        (
            "Supported task projections",
            manifest.quest_tasks - manifest.unsupported_quest_tasks,
        ),
        (
            "Unsupported task projections",
            manifest.unsupported_quest_tasks,
        ),
        ("Player skill definitions", manifest.player_skills),
        ("NPC attack definitions", manifest.npc_attack_skills),
        ("Unresolved catalog references", unresolved),
        ("Unresolved player skill references", unresolved_skills),
    ] {
        writeln!(out, "| {name} | {count} |")?;
    }
    writeln!(out, "\n| Quest task kind | Count |\n|---|---:|")?;
    let names = [
        "Unsupported",
        "NPC visit",
        "Kill",
        "Work object",
        "Work sample delivery",
        "Gathering",
        "Item use",
        "Item delivery",
        "Area reach",
        "Movie",
        "Teleport",
    ];
    for (&kind, count) in tasks {
        let name = names.get(usize::from(kind)).unwrap_or(&"Unrecognized kind");
        writeln!(out, "| {name} ({kind}) | {count} |")?;
    }
    writeln!(
        out,
        "\n[World field coverage](world_field_coverage.json) describes NPC phases, work-object effects, teleport payloads, quest events and combat fields. [Unresolved references](unresolved_references.json) records whether each target exists in its source sheet.\n\n## Runtime verification\n\nThis report measures extraction and interpretation. The project status tracks encrypted tests and desktop observations independently."
    )
}
