// SPDX-License-Identifier: AGPL-3.0-only
use std::{
    collections::{BTreeMap, BTreeSet},
    env,
    fmt::Write as _,
    fs, io,
    path::Path,
};
fn manual() -> io::Result<BTreeMap<String, String>> {
    let mut results = BTreeMap::new();
    for entry in fs::read_dir("docs/manual")? {
        let dir = entry?.path();
        if !dir.is_dir() {
            continue;
        }
        let (mut done, mut total) = (0, 0);
        for file in fs::read_dir(&dir)? {
            let path = file?.path();
            if !path.extension().is_some_and(|s| s == "md") {
                continue;
            }
            for line in fs::read_to_string(path)?.lines() {
                let pass = line.starts_with("- [x] ") || line.starts_with("- [X] ");
                done += usize::from(pass);
                total += usize::from(pass || line.starts_with("- [ ] "));
            }
        }
        results.insert(
            dir.file_name().unwrap().to_string_lossy().into_owned(),
            format!("{done}/{total}"),
        );
    }
    Ok(results)
}

fn scan_tests(dir: &Path, names: &mut BTreeSet<String>) -> io::Result<()> {
    for path in fs::read_dir(dir)? {
        let path = path?.path();
        if path.is_dir() {
            scan_tests(&path, names)?
        } else if path.extension().is_some_and(|s| s == "rs") {
            let text = fs::read_to_string(path)?;
            let mut test = false;
            for line in text.lines().map(str::trim) {
                if line.starts_with("#[test]") || line.starts_with("#[tokio::test") {
                    test = true;
                } else if test && let Some((_, tail)) = line.split_once("fn ") {
                    if let Some((name, _)) = tail.split_once('(') {
                        names.insert(name.to_string());
                    }
                    test = false;
                }
            }
        }
    }
    Ok(())
}

fn tests(names: &BTreeSet<String>, word: &str) -> String {
    if word.is_empty() {
        return "-".into();
    }
    let hits: Vec<_> = names.iter().filter(|n| n.contains(word)).collect();
    hits.first().map_or_else(
        || "-".into(),
        |first| format!("{} e.g. {}", hits.len(), first),
    )
}

fn save(report: String) -> io::Result<()> {
    let path = "docs/DATASHEETS.md";
    if env::args().any(|a| a == "--check") {
        if fs::read_to_string(path)?.replace("\r\n", "\n") != report {
            return Err(io::Error::other(
                "Datasheet baseline changed. Regenerate and review git diff.",
            ));
        }
        Ok(())
    } else {
        fs::write(path, report)
    }
}

use serde_json::Value;
use tera_datacenter::Document;

fn inventory(input: &Path) -> io::Result<BTreeMap<String, usize>> {
    let doc = Document::parse(fs::read(input.join("image.dat"))?)?;
    let mut counts = BTreeMap::new();
    for sheet in doc.children(doc.root()?)? {
        let count = counts.entry(doc.name(sheet)?).or_default();
        let mut stack = vec![sheet];
        while let Some(node) = stack.pop() {
            *count += 1;
            stack.extend(doc.children(node)?);
        }
    }
    Ok(counts)
}

fn main() -> io::Result<()> {
    let args: Vec<_> = env::args().skip(1).filter(|s| s != "--check").collect();
    let [input, catalog] = args.as_slice() else {
        return Err(io::Error::other(
            "Expected extraction and catalog directories",
        ));
    };
    let dir = Path::new(catalog);
    let sheets: BTreeMap<String, Value> =
        serde_json::from_slice(&fs::read(Path::new(input).join("sheet_coverage.json"))?)?;
    let manifest: Value = serde_json::from_slice(&fs::read(dir.join("catalog_manifest.json"))?)?;
    let source: Value =
        serde_json::from_slice(&fs::read(Path::new(input).join("extraction_summary.json"))?)?;
    if source["datacenter_revision"] != manifest["datacenter_revision"]
        || source["sheet_names"].as_u64() != Some(sheets.len() as u64)
    {
        return Err(io::Error::other("Mismatched extraction"));
    }
    let loaded = tera_datacenter::RuntimeCatalog::from_cache(dir)?.projection_counts();
    let counts = inventory(Path::new(input))?;
    if counts.keys().ne(sheets.keys()) {
        return Err(io::Error::other("Sheet inventory mismatch"));
    }
    let mut names = BTreeSet::new();
    scan_tests(Path::new("crates/server/src"), &mut names)?;
    let qa = manual()?;
    let mut literals = BTreeSet::new();
    let mut dirs = vec![Path::new("crates/datacenter/src/runtime_extraction").to_owned()];
    while let Some(dir) = dirs.pop() {
        for file in fs::read_dir(dir)? {
            let path = file?.path();
            if path.is_dir() {
                dirs.push(path);
                continue;
            }
            if path.extension().is_some_and(|s| s == "rs") {
                let text = fs::read_to_string(path)?;
                literals.extend(text.split('"').skip(1).step_by(2).map(str::to_string));
            }
        }
    }
    let mut out = String::from(
        "# DataCenter coverage\n\nRun `cargo run --locked -p tera-datacenter --example datasheets -- data/extracted-115 data/game_data` from the repository root. Add `--check` to compare with this baseline. Run the separate `coverage` command for source integrity and field-level projection evidence.\n\nSource counts walk the unpacked image. Extracted counts use the export inventory. Both include wrapper and child nodes. Records count the named element only. Projection counts use the manifest or generated array length. Loaded counts use the runtime cache reader. Dashes mean unmeasured. Test names are search leads, not execution results. Client counts are human checks by related area. Field candidates lack exact string literals in runtime_extraction and require review for indirect reads.\n\n| Sheet | Source | Extracted | Records | Projected | Loaded | Feature | Test leads | Client | Field candidates |\n|---|---:|---:|---|---:|---:|---|---|---|---:|\n",
    );
    let mut gaps = String::from("\n## Field candidates by sheet\n\n");
    for (sheet, row) in sheets {
        let key = sheet.as_str();
        let (element, table, feature, word, area) = match key {
            "AchievementList" => (
                "Achievement",
                "achievements.json",
                "Achievements",
                "achievement",
                "Achievements",
            ),
            "Quest" => ("Quest", "quests", "Journal", "quest", "Quests"),
            "NpcData" => ("Template", "npc_templates", "NPC templates", "npc", "NPCs"),
            "ItemData" => (
                "Item",
                "item_categories",
                "Item categories",
                "item",
                "Inventory",
            ),
            "SkillData" => ("Skill", "player_skills", "Player skills", "skill", "Combat"),
            "SkillGetConList" => (
                "SkillList",
                "class_skill_grants",
                "Class grants",
                "skill",
                "Classes",
            ),
            "WorkObjectData" => (
                "WorkObject",
                "work_objects",
                "Interactions",
                "work_object",
                "Quest-steps",
            ),
            "CrestData" => ("CrestItem", "crests.json", "Glyphs", "crest", "Glyphs"),
            "Abnormality" => (
                "Abnormal",
                "abnormalities.json",
                "Effects",
                "abnormal",
                "Combat",
            ),
            "Passivity" => (
                "Passive",
                "passivities.json",
                "Passive effects",
                "passiv",
                "Combat",
            ),
            _ => ("", "", "-", "", ""),
        };
        let elements = row["element_names"]
            .as_object()
            .ok_or_else(|| io::Error::other("Missing element breakdown"))?;
        let all = elements
            .values()
            .map(|e| e["occurrences"].as_u64().unwrap_or_default())
            .sum::<u64>();
        if Some(all) != row["elements"].as_u64() {
            return Err(io::Error::other(format!(
                "Incomplete extraction of {sheet}"
            )));
        }
        let records = if element.is_empty() {
            "-".into()
        } else {
            format!("{} {element}", elements[element]["occurrences"])
        };
        let projected = if table.ends_with(".json") {
            serde_json::from_slice::<Vec<serde::de::IgnoredAny>>(&fs::read(dir.join(table))?)?
                .len()
                .to_string()
        } else {
            manifest[table]
                .as_u64()
                .map_or("-".into(), |n| n.to_string())
        };
        let candidates: BTreeSet<_> = elements
            .values()
            .filter_map(|e| e["attributes"].as_object())
            .flat_map(|m| m.keys())
            .filter(|k| !literals.contains(*k) && k.as_str() != "__value__")
            .map(String::as_str)
            .collect();
        let label = if key.is_empty() { "(unnamed)" } else { key };
        if !candidates.is_empty() {
            writeln!(
                gaps,
                "- {label} - {}",
                candidates.iter().copied().collect::<Vec<_>>().join(", ")
            )
            .unwrap();
        }
        writeln!(
            out,
            "| {label} | {} | {all} | {records} | {projected} | {} | {feature} | {} | {} | {} |",
            counts[key],
            loaded.get(key).map_or("-".into(), usize::to_string),
            tests(&names, word),
            qa.get(area).map_or("-", String::as_str),
            candidates.len()
        )
        .unwrap();
    }
    save(out + &gaps)
}
