// SPDX-License-Identifier: AGPL-3.0-only
//! Build the manual playtest register. Only a human can record a pass.
use std::{
    collections::{BTreeMap, BTreeSet},
    fs,
    path::Path,
};
type Result<T> = std::result::Result<T, Box<dyn std::error::Error>>;
type Cases = BTreeMap<String, BTreeSet<String>>;

fn add(c: &mut Cases, group: &str, key: impl ToString, actions: &[&str]) {
    let key = key.to_string();
    assert!(!key.trim().is_empty() && !key.contains(['\n', '`', '\r']));
    for action in actions {
        c.entry(group.into())
            .or_default()
            .insert(format!("`{key}` {action}"));
    }
}
fn tsv(path: &str, mut load: impl FnMut(&[&str])) -> Result<()> {
    for line in fs::read_to_string(path)?
        .lines()
        .skip(1)
        .filter(|l| !l.is_empty())
    {
        load(&line.split('\t').collect::<Vec<_>>());
    }
    Ok(())
}
fn previous(dir: &Path) -> Result<BTreeMap<String, bool>> {
    let mut old = BTreeMap::new();
    if dir.exists() {
        for file in fs::read_dir(dir)? {
            let path = file?.path();
            if path.extension().is_none_or(|s| s != "md") || path.ends_with("README.md") {
                continue;
            }
            for line in fs::read_to_string(&path)?
                .lines()
                .filter(|s| s.starts_with("- ["))
            {
                let (mark, id) = line.split_once("] ").ok_or("Malformed checklist")?;
                let passed = match mark {
                    "- [x" | "- [X" => true,
                    "- [ " => false,
                    _ => return Err("Unknown checkbox state".into()),
                };
                if old.insert(id.to_string(), passed).is_some() {
                    return Err(format!("Duplicate case in {path:?}: {id}").into());
                }
            }
        }
    }
    Ok(old)
}
fn render(dir: &Path, mut cases: Cases, command: &str) -> Result<()> {
    let mut index = format!(
        "# Manual playtests\n\nOnly mark a box after observing that exact result in the desktop client. Edit the relevant page on GitHub and change `[ ]` to `[x]`. Include the build, class, server revision and evidence in the commit or linked issue. Leave untested, blocked and failing checks open. Clear a pass on regression.\n\nIDs refer to the game tables. Some entries are candidates pending implementation. Use the first and last IDs below to find a page. Refresh counts from the workspace root with `{command} -- --summary`. Omit `-- --summary` to include new cases from the local GF catalog and world tables. Regeneration keeps previous cases and their marks. Change only the boxes on generated pages.\n\n| Area | Passed | Total |\n|---|---:|---:|\n"
    );
    if dir.exists() {
        for entry in fs::read_dir(dir)? {
            let e = entry?;
            if e.file_type()?.is_dir() {
                cases
                    .entry(e.file_name().into_string().map_err(|_| "Invalid folder")?)
                    .or_default();
            }
        }
    }
    let mut total = 0;
    let mut passed = 0;
    let mut files = Vec::new();
    for (group, ids) in cases {
        let folder = dir.join(&group);
        let mut rows = previous(&folder)?;
        for id in ids {
            rows.entry(id).or_default();
        }
        if rows.is_empty() {
            continue;
        }
        let n = rows.values().filter(|&&v| v).count();
        passed += n;
        total += rows.len();
        index += &format!("| [{group}]({group}/README.md) | {n} | {} |\n", rows.len());
        let mut list = format!(
            "# {group}\n\n[All checks](../README.md)\n\n| Page | First | Last | Passed | Total |\n|---|---|---|---:|---:|\n"
        );
        for (i, page) in rows.into_iter().collect::<Vec<_>>().chunks(175).enumerate() {
            let name = format!("{:04}.md", i + 1);
            let mut body = format!(
                "# {group} / {}\n\n[Pages](README.md) · [Instructions](../README.md)\n\n",
                i + 1
            );
            for (id, done) in page {
                body += &format!("- [{}] {id}\n", if *done { 'x' } else { ' ' });
            }
            let key = |i: usize| page[i].0.split_whitespace().next().unwrap();
            list += &format!(
                "| [{}]({name}) | {} | {} | {} | {} |\n",
                i + 1,
                key(0),
                key(page.len() - 1),
                page.iter().filter(|p| p.1).count(),
                page.len()
            );
            files.push((folder.join(name), body));
        }
        files.push((folder.join("README.md"), list));
    }
    index += &format!("| **Total** | **{passed}** | **{total}** |\n");
    files.push((dir.join("README.md"), index));
    for (path, text) in files {
        if fs::read_to_string(&path).is_ok_and(|s| s.replace("\r\n", "\n") == text) {
            continue;
        }
        fs::create_dir_all(path.parent().unwrap())?;
        fs::write(path, text)?;
    }
    Ok(())
}
fn main() -> Result<()> {
    std::env::set_current_dir(Path::new(env!("CARGO_MANIFEST_DIR")).join("../.."))?;
    let mut c = Cases::new();
    for (group, checks) in [
        (
            "Session",
            "Create a character|Reject duplicate name|Delete a character|Return to character select|Reconnect after network loss|Restore position on login|Restart server and restore character|Switch channels|Log out during combat",
        ),
        (
            "Social",
            "Local chat|Whisper|Party chat|Guild chat|Invite a friend|Remove a friend|Block a player|Create guild|Invite guild member|Promote member|Leave guild|Disband guild|Send mail|Claim attachment once|Trade accept|Trade cancel|Reject trade with full bag",
        ),
        (
            "Party",
            "Invite|Reject invitation|Transfer leadership|Kick member|Leave group|Reconnect member|Share XP|Share quest credit|Distribute loot once|Observe movement on second client|Isolate simultaneous dungeon groups",
        ),
        (
            "Inventory",
            "Split stack|Merge stacks|Move slot|Equip|Unequip|Repair|Buy|Sell|Buy back|Reject purchase without funds|Deposit in storage|Withdraw from storage|Reject duplicate claim|Persist quick slots|Reject full bag overflow|Dismantle|Enchant|Bind item",
        ),
        (
            "Combat",
            "Miss|Critical hit|Block|Interrupt cast|Stun|Knockdown|Recover|Die|Revive|Restore health|Restore mana|Apply buff|Expire buff|Cleanse debuff|Reset encounter on wipe|Observe peer attack animation|Duel start|Duel end",
        ),
        (
            "Launcher",
            "Save settings|Restore settings|Start local server|Stop local server|Join LAN host|Report unreachable host|Launch client|Reconnect after restart",
        ),
    ] {
        for check in checks.split('|') {
            add(
                &mut c,
                group,
                check,
                &["Verify expected client and server state"],
            );
        }
    }
    if std::env::args().nth(1).as_deref() == Some("--summary") {
        c.clear();
    } else {
        populate(&mut c)?;
    }
    render(
        Path::new("docs/manual"),
        c,
        "cargo run --locked -p tera-datacenter --example manual",
    )
}

#[test]
fn human_pass_survives_insertion_and_missing_source() -> Result<()> {
    let path = std::env::temp_dir().join(format!(
        "{}-manual-{}",
        env!("CARGO_PKG_NAME"),
        std::process::id()
    ));
    fs::create_dir(&path)?;
    let mut c = Cases::new();
    add(&mut c, "Quest", 2, &["Finish"]);
    render(&path, c, "test")?;
    let page = path.join("Quest/0001.md");
    fs::write(&page, fs::read_to_string(&page)?.replace("[ ]", "[X]"))?;
    let mut c = Cases::new();
    add(&mut c, "Quest", 1, &["Finish"]);
    render(&path, c, "test")?;
    let text = fs::read_to_string(page)?;
    assert!(text.contains("[x] `2` Finish") && text.contains("[ ] `1` Finish"));
    fs::remove_dir_all(path)?;
    Ok(())
}

fn populate(c: &mut Cases) -> Result<()> {
    use serde_json::Value;
    let table = |name: &str| -> Result<Value> {
        Ok(serde_json::from_reader(std::io::BufReader::new(
            fs::File::open(format!("data/game_data/{name}.json"))?,
        ))?)
    };
    for q in table("quests")?.as_array().ok_or("Missing quests")? {
        let id = q["QuestId"].as_u64().ok_or("Missing quest ID")?;
        add(
            c,
            "Quests",
            id,
            &[
                "Accept and open journal",
                "Turn in and verify rewards",
                "Restore progress after relog",
            ],
        );
        for t in q["Tasks"].as_array().ok_or("Missing tasks")? {
            add(
                c,
                "Quest-steps",
                format!("{id}/{}", t["Id"]),
                &["Complete objective and check tracker"],
            );
        }
    }
    for t in table("unsupported_quests")?
        .as_array()
        .ok_or("Missing candidates")?
    {
        add(
            c,
            "Quest-steps",
            format!("{}/{}", t["quest_id"], t["task_id"]),
            &["Complete objective and check tracker"],
        );
    }
    let mut classes = BTreeMap::new();
    tsv("assets/game/combat/class_skills_catalog.tsv", |r| {
        classes.insert(r[0].to_owned(), r[1].to_owned());
        add(
            c,
            "Classes",
            r[1],
            &[
                "Creation",
                "Starting equipment",
                "Resource recovery",
                "Basic attack",
                "Defensive action",
                "Class mechanic",
                "Party role",
                "Level up",
                "Skill bar after relog",
            ],
        );
    })?;
    for (class, skills) in table("class_skills")?
        .as_object()
        .ok_or("Missing classes")?
    {
        let name = classes.get(class).map_or("Common", String::as_str);
        for skill in skills.as_array().ok_or("Missing grants")? {
            add(
                c,
                &format!("Skills-{name}"),
                &skill["SkillId"],
                &[
                    "Learn at required level",
                    "Verify effect",
                    "Check costs and cooldown where applicable",
                ],
            );
        }
    }
    for (file, group, field, action) in [
        (
            "achievements",
            "Achievements",
            "Id",
            "Meet conditions and verify credit",
        ),
        (
            "crafting_recipes",
            "Crafting",
            "Id",
            "Verify ingredients and output",
        ),
        ("crests", "Glyphs", "Id", "Apply and verify effect"),
        (
            "pegasus_routes",
            "Travel",
            "PathId",
            "Fly and verify arrival",
        ),
        (
            "work_objects",
            "Work-objects",
            "TemplateId",
            "Interact and verify world state",
        ),
        (
            "item_use",
            "Item-use",
            "TemplateId",
            "Check allowed use and resulting state",
        ),
    ] {
        for row in table(file)?.as_array().ok_or("Invalid table")? {
            add(c, group, row[field].as_u64().ok_or(field)?, &[action]);
        }
    }
    tsv("data/game_data/npcs.tsv", |r| {
        add(
            c,
            "NPCs",
            format!("{}/{}", r[0], r[1]),
            &["Verify spawn and interaction or combat"],
        )
    })?;
    tsv("assets/world/dungeonEvents.tsv", |r| {
        add(
            c,
            "Dungeon-zones",
            r[7],
            &[
                "Entry",
                "Party visibility",
                "Encounter triggers",
                "Clear",
                "Rewards",
                "Reset",
            ],
        );
        if !r[5].is_empty() {
            add(
                c,
                "Encounter-phases",
                format!("{}/{}/{}%", r[7], r[5], r[6]),
                &["Trigger phase once at threshold"],
            );
        }
    })?;
    for (id, action) in [
        (7, "Clear markers without node respawn"),
        (18, "Show quest rewards once"),
        (20, "Show Sticky Grass correctly on receipt"),
        (21, "Keep Anya and Zo-Zo visible as required"),
        (24, "Show Shadetree dialogue balloons"),
        (25, "Emun joins combat"),
        (26, "Verify Lancer combo effects"),
        (27, "Trigger Predator low HP phase"),
        (28, "Verify Predator and Walgrey XP"),
        (29, "Open Emun's Note"),
        (30, "Keep Bertell available"),
        (31, "Soldiers engage enemies"),
        (32, "Keep Deplen prone on re-entry"),
        (33, "Use Flare and summon rescuers"),
    ] {
        add(c, "Regressions", id, &[action]);
    }
    Ok(())
}
