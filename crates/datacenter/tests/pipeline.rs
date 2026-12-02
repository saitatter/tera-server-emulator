// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    fs,
    path::Path,
    process::{Command, Output},
};

use serde_json::Value;
use tera_datacenter::{GF_IV, GF_KEY, pack};

fn cli(args: &[&str]) -> Output {
    let result = Command::new(env!("CARGO_BIN_EXE_tera-datacenter"))
        .args(args)
        .output()
        .unwrap();
    assert!(
        result.status.success(),
        "{args:?}\n{}",
        String::from_utf8_lossy(&result.stderr)
    );
    result
}

fn path(path: &Path) -> &str {
    path.to_str().unwrap()
}

fn append_words(bytes: &mut Vec<u8>, words: impl IntoIterator<Item = u32>) {
    bytes.extend(words.into_iter().flat_map(u32::to_le_bytes));
}

fn element(name: u32, attrs: u32, attr_count: u32, children: u32, child_count: u32) -> [u32; 6] {
    [
        name,
        attr_count | child_count << 16,
        attrs << 16,
        0,
        children << 16,
        0,
    ]
}

fn string_table(bytes: &mut Vec<u8>, units: &[u16], buckets: usize, addresses: &[u32]) {
    let length = units.len() as u32;
    append_words(bytes, [1, length, length]);
    bytes.extend(units.iter().copied().flat_map(u16::to_le_bytes));
    bytes.resize(bytes.len() + buckets * 4, 0);
    append_words(bytes, [1 + addresses.len() as u32]);
    append_words(bytes, addresses.iter().copied());
}

fn fixture(revision: u32, edited: bool) -> Vec<u8> {
    let mut bytes = vec![0; 32];
    bytes[12..16].copy_from_slice(&revision.to_le_bytes());
    let string_offset = if edited { 2 } else { 0 };
    let text = if edited { "xxcombat\0" } else { "combat\0" };
    let position_offset = text.len() as u32;
    let position = "1,2,3\0";
    let heading_offset = position_offset + position.len() as u32;
    let heading = "0\0";
    let invalid_position_offset = heading_offset + heading.len() as u32;
    let attributes = [
        [5 | 1 << 16, if edited { 20 } else { 10 }, 0],
        [5 | 127 << 16, 100, 0],
        [6 | 1 << 16, 840_001, 0],
        [7 | 1 << 16, 12, 0],
        [8 | 1 << 16, 20, 0],
        [9 | 3 << 16, string_offset << 16, 0],
        [13 | 1 << 16, 101, 0],
        [14 | 1 << 16, 20, 0],
        [15 | 3 << 16, position_offset << 16, 0],
        [16 | 3 << 16, heading_offset << 16, 0],
        [13 | 1 << 16, 102, 0],
        [14 | 1 << 16, 20, 0],
        [15 | 3 << 16, invalid_position_offset << 16, 0],
        [13 | 1 << 16, 101, 0],
        [14 | 1 << 16, 20, 0],
        [15 | 3 << 16, invalid_position_offset << 16, 0],
    ];
    let elements = [
        element(0, 0, 0, 1, 4),
        element(1, 0, 0, 5, 1),
        element(2, 0, 0, 6, 1),
        element(3, 0, 0, 7, 1),
        element(10, 0, 0, 8, 1),
        element(4, 0, 2, 0, 0),
        element(4, 2, 4, 0, 0),
        element(4, 0, 0, 0, 0),
        element(11, 0, 0, 9, 3),
        element(12, 6, 4, 0, 0),
        element(12, 10, 3, 0, 0),
        element(12, 13, 3, 0, 0),
    ];
    append_words(
        &mut bytes,
        [0, 1, attributes.len() as u32, attributes.len() as u32],
    );
    append_words(&mut bytes, attributes.into_iter().flatten());
    append_words(
        &mut bytes,
        [1, elements.len() as u32, elements.len() as u32],
    );
    append_words(&mut bytes, elements.into_iter().flatten());
    string_table(
        &mut bytes,
        &format!("{text}{position}{heading}bad\0")
            .encode_utf16()
            .collect::<Vec<_>>(),
        1024,
        &[],
    );
    let third_sheet = if edited { "Added" } else { "Removed" };
    let mut names = Vec::new();
    let mut addresses = Vec::new();
    for name in [
        "Changed",
        "ItemData",
        third_sheet,
        "Entry",
        "Value",
        "id",
        "level",
        "coolTime",
        "category",
        "TeleportData",
        "Group",
        "Teleport",
        "uniqueId",
        "continentId",
        "pos",
        "dir",
    ] {
        addresses.push((names.len() as u32) << 16);
        names.extend(name.encode_utf16().chain([0]));
    }
    string_table(&mut bytes, &names, 512, &addresses);
    pack(&bytes, &GF_KEY, &GF_IV).unwrap()
}

#[test]
fn cli_extracts_checks_and_compares_synthetic_catalogs() {
    let temp = tempfile::tempdir().unwrap();
    let base = temp.path();
    let old_dat = base.join("old.dat");
    let new_dat = base.join("new.dat");
    fs::write(&old_dat, fixture(100, false)).unwrap();
    fs::write(&new_dat, fixture(101, true)).unwrap();
    let old = base.join("old");
    let new = base.join("new");
    let selected = base.join("selected");
    let catalog = base.join("catalog");
    let coverage = base.join("coverage");
    for (input, output) in [(&old_dat, &old), (&new_dat, &new)] {
        cli(&["extract", "--input", path(input), "--output", path(output)]);
    }
    cli(&[
        "extract",
        "--input",
        path(&old_dat),
        "--output",
        path(&selected),
        "--sheet",
        "ItemData",
    ]);
    cli(&["catalog", "--input", path(&old), "--output", path(&catalog)]);
    let validated = cli(&["validate", "--catalog", path(&catalog)]);
    let validated: Value = serde_json::from_slice(&validated.stdout).unwrap();
    assert_eq!(validated["checksums_verified"], 28);
    assert_eq!(validated["unresolved_references"], 0);
    let stats: Value =
        serde_json::from_slice(&fs::read(catalog.join("equipment_stats.json")).unwrap()).unwrap();
    assert_eq!(stats[0]["ItemId"], 840_001);
    assert_eq!(stats[0]["ItemLevel"], 12);
    let audited = cli(&["audit", "--input", path(&old), "--catalog", path(&catalog)]);
    let audited: Value = serde_json::from_slice(&audited.stdout).unwrap();
    assert_eq!(audited["source_checksum_verified"], true);
    cli(&[
        "coverage",
        "--input",
        path(&old),
        "--catalog",
        path(&catalog),
        "--output",
        path(&coverage),
    ]);
    let summary = fs::read_to_string(coverage.join("gameplay_coverage.md")).unwrap();
    assert!(summary.contains("| Elements | 12 |"));
    let attributes: Value =
        serde_json::from_slice(&fs::read(coverage.join("unknown_attributes.json")).unwrap())
            .unwrap();
    assert_eq!(attributes["sheets"]["Changed"]["127"], 1);
    let fields: Value =
        serde_json::from_slice(&fs::read(coverage.join("world_field_coverage.json")).unwrap())
            .unwrap();
    assert_eq!(fields["teleports"]["catalog_records"], 2);
    assert_eq!(fields["teleports"]["duplicate_source_records"], 1);
    assert_eq!(fields["teleports"]["source_fields"]["pos"]["unusable"], 2);
    assert_eq!(fields["teleports"]["source_fields"]["pos"]["present"], 1);
    assert_eq!(
        fields["teleports"]["fields"]["heading"]["source_and_catalog"],
        1
    );
    assert_eq!(
        fields["teleports"]["records"]["101"]["destination"],
        "source_and_catalog"
    );
    assert_eq!(
        fields["teleports"]["records"]["102"]["destination"],
        "source_unusable"
    );
    assert_eq!(
        fields["teleports"]["records"]["102"]["heading"],
        "source_absent"
    );
    assert_eq!(fields["npc_phases"]["catalog_records"], 0);
    let diff = cli(&["diff", "--old", path(&old), "--new", path(&new)]);
    let diff: Value = serde_json::from_slice(&diff.stdout).unwrap();
    assert_eq!(diff["old_revision"], 100);
    assert_eq!(diff["new_revision"], 101);
    assert_eq!(diff["unchanged_sheets"], 2);
    let changes = diff["changes"].as_array().unwrap();
    assert_eq!(changes.len(), 3);
    assert_eq!(changes[0]["status"], "added");
    assert_eq!(changes[1]["status"], "changed");
    assert_eq!(changes[2]["status"], "removed");
    let filtered = cli(&[
        "diff",
        "--old",
        path(&selected),
        "--new",
        path(&new),
        "--sheet",
        "ItemData",
    ]);
    let filtered: Value = serde_json::from_slice(&filtered.stdout).unwrap();
    assert_eq!(filtered["unchanged_sheets"], 1);
    assert_eq!(filtered["changes"].as_array().unwrap().len(), 0);
}
