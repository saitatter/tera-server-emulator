// SPDX-License-Identifier: AGPL-3.0-only

//! Curated gameplay tables from `assets/game`, embedded at compile time.
//!
//! `tera-codegen datasheets` regenerates the TSV files. Each table is parsed once on first use;
//! a malformed table is a build defect, so parsing panics with the file and line.

use std::{collections::HashMap, sync::OnceLock};

macro_rules! table {
    ($path:literal) => {
        (
            $path,
            include_str!(concat!(
                env!("CARGO_MANIFEST_DIR"),
                "/../../assets/game/",
                $path
            )),
        )
    };
}

/// Rows of a TSV table without its header, split into trimmed cells.
fn rows((name, text): (&'static str, &'static str)) -> impl Iterator<Item = Row> {
    text.lines()
        .enumerate()
        .skip(1)
        .filter(|(_, line)| !line.trim().is_empty())
        .map(move |(index, line)| Row {
            name,
            line: index + 1,
            cells: line.split('\t').map(str::trim).collect(),
        })
}

struct Row {
    name: &'static str,
    line: usize,
    cells: Vec<&'static str>,
}

impl Row {
    fn get<T: std::str::FromStr>(&self, column: usize) -> T {
        self.cells
            .get(column)
            .and_then(|cell| cell.parse().ok())
            .unwrap_or_else(|| panic!("{}:{}: invalid column {column}", self.name, self.line))
    }

    fn text(&self, column: usize) -> &'static str {
        self.cells
            .get(column)
            .copied()
            .unwrap_or_else(|| panic!("{}:{}: missing column {column}", self.name, self.line))
    }
}

/// Per-class base stats (`combat/class_stats.tsv`).
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct ClassStats {
    pub power: f64,
    pub endurance: f64,
    pub attack_speed: f64,
    pub critical_factor: f64,
    pub critical_resist: f64,
    pub critical_power: f64,
    pub physical_critical_power: f64,
    pub magical_critical_power: f64,
    /// Critical chance multiplier when hit from the front, side and back.
    pub direction_adjust: [f64; 3],
}

fn classes() -> &'static [ClassStats] {
    static TABLE: OnceLock<Vec<ClassStats>> = OnceLock::new();
    TABLE.get_or_init(|| {
        let mut classes = Vec::new();
        for row in rows(table!("combat/class_stats.tsv")) {
            assert_eq!(row.get::<usize>(0), classes.len(), "class_stats.tsv order");
            classes.push(ClassStats {
                power: row.get(2),
                endurance: row.get(3),
                attack_speed: row.get(4),
                critical_factor: row.get(5),
                critical_resist: row.get(6),
                critical_power: row.get(7),
                physical_critical_power: row.get(8),
                magical_critical_power: row.get(9),
                direction_adjust: [row.get(10), row.get(11), row.get(12)],
            });
        }
        classes
    })
}

/// Base stats of a GF class ID; unknown classes use the Warrior row.
pub fn class_stats(class: i32) -> ClassStats {
    let classes = classes();
    usize::try_from(class)
        .ok()
        .and_then(|index| classes.get(index))
        .copied()
        .unwrap_or(classes[0])
}

/// Maximum HP and MP by class and level (`progression/class_levels.tsv`).
pub fn class_vitals(class: i32, level: i32) -> Option<(i64, i32)> {
    static TABLE: OnceLock<HashMap<(i32, i32), (i64, i32)>> = OnceLock::new();
    let table = TABLE.get_or_init(|| {
        rows(table!("progression/class_levels.tsv"))
            .map(|row| ((row.get(0), row.get(1)), (row.get(2), row.get(3))))
            .collect()
    });
    table.get(&(class, level)).copied()
}

/// Experience needed to advance from `level` (`progression/levels.tsv`).
pub fn exp_to_next(level: i32) -> Option<i64> {
    static TABLE: OnceLock<HashMap<i32, i64>> = OnceLock::new();
    TABLE
        .get_or_init(|| {
            rows(table!("progression/levels.tsv"))
                .map(|row| (row.get(0), row.get(1)))
                .collect()
        })
        .get(&level)
        .copied()
}

/// Highest level in `progression/levels.tsv`.
pub fn max_level() -> i32 {
    static MAX: OnceLock<i32> = OnceLock::new();
    *MAX.get_or_init(|| {
        rows(table!("progression/levels.tsv"))
            .map(|row| row.get::<i32>(0))
            .max()
            .unwrap_or(1)
    })
}

/// Named combat constant (`combat/constants.tsv`).
pub fn constant(key: &str) -> f64 {
    static TABLE: OnceLock<HashMap<&'static str, f64>> = OnceLock::new();
    *TABLE
        .get_or_init(|| {
            rows(table!("combat/constants.tsv"))
                .map(|row| (row.text(0), row.get(1)))
                .collect()
        })
        .get(key)
        .unwrap_or_else(|| panic!("combat/constants.tsv lacks {key}"))
}

/// NPC critical stats (`combat/npc_critical.tsv`).
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct NpcCritical {
    pub critical_factor: f64,
    pub critical_resist: f64,
    pub critical_power: f64,
    pub direction_adjust: [f64; 3],
}

/// Critical stats for an NPC template, or the common default.
pub fn npc_critical(hunting_zone_id: u16, template_id: u32) -> NpcCritical {
    static TABLE: OnceLock<HashMap<(u16, u32), NpcCritical>> = OnceLock::new();
    let table = TABLE.get_or_init(|| {
        rows(table!("combat/npc_critical.tsv"))
            .map(|row| {
                (
                    (row.get(0), row.get(1)),
                    NpcCritical {
                        critical_factor: row.get(2),
                        critical_resist: row.get(3),
                        critical_power: row.get(4),
                        direction_adjust: [row.get(5), row.get(6), row.get(7)],
                    },
                )
            })
            .collect()
    });
    table
        .get(&(hunting_zone_id, template_id))
        .or_else(|| table.get(&(0, 0)))
        .copied()
        .unwrap_or_else(|| panic!("combat/npc_critical.tsv lacks the default row"))
}

/// Level-gap adjustment (`combat/level_adjust.tsv`): per-level PvE rate and cap.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct LevelAdjust {
    pub pve: f64,
    pub pve_max: f64,
}

/// `kind` is `damage` or `critical`; `enemy` is `strong`, `strong_light_party`,
/// `strong_solo` or `weak`.
pub fn level_adjust(kind: &str, enemy: &str) -> LevelAdjust {
    static TABLE: OnceLock<HashMap<(&'static str, &'static str), LevelAdjust>> = OnceLock::new();
    *TABLE
        .get_or_init(|| {
            rows(table!("combat/level_adjust.tsv"))
                .map(|row| {
                    (
                        (row.text(0), row.text(1)),
                        LevelAdjust {
                            pve: row.get(2),
                            pve_max: row.get(3),
                        },
                    )
                })
                .collect()
        })
        .get(&(kind, enemy))
        .unwrap_or_else(|| panic!("combat/level_adjust.tsv lacks {kind}/{enemy}"))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tables_parse_and_cover_every_class_and_level() {
        assert_eq!(classes().len(), 13);
        assert_eq!(class_stats(0).power, 58.0);
        assert_eq!(class_stats(99), class_stats(0));
        for class in 0..13 {
            for level in 1..=max_level() {
                assert!(
                    class_vitals(class, level).is_some(),
                    "class {class} level {level}"
                );
            }
        }
        assert!(exp_to_next(1).is_some_and(|exp| exp > 0));
        assert_eq!(constant("type_attack_const"), 100_000.0);
        assert_eq!(npc_critical(0, 0).critical_resist, 180.0);
        assert!(level_adjust("critical", "weak").pve > 0.0);
    }
}
