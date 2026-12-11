// SPDX-License-Identifier: AGPL-3.0-only
//! GF `115.02` system message IDs (`S_SYSTEM_MESSAGE`).
//!
//! The client resolves `@<id>` against its `SMT_*` enum, whose order the table below records;
//! the DataCenter `StrSheet_SystemMessage` sheet holds each name's text, style and sound.
//! Parameters follow as `\x0b<name>\x0b<value>` pairs.

use std::{collections::HashMap, sync::OnceLock};

const TABLE: &str = include_str!("../../../assets/protocol/sysmsg.115.02.tsv");

fn ids() -> &'static HashMap<&'static str, u32> {
    static IDS: OnceLock<HashMap<&'static str, u32>> = OnceLock::new();
    IDS.get_or_init(|| {
        TABLE
            .lines()
            .skip(1)
            .filter_map(|row| {
                let (id, name) = row.trim_end().split_once('\t')?;
                Some((name, id.parse().ok()?))
            })
            .collect()
    })
}

/// The client ID of system message `name` (`SMT_*`).
pub fn id(name: &str) -> Option<u32> {
    ids().get(name).copied()
}

/// The `S_SYSTEM_MESSAGE` text for `name` with its `{parameter}` values.
///
/// # Panics
///
/// When `name` is not a GF `115.02` system message; names are compile-time constants.
pub fn format(name: &str, params: &[(&str, &str)]) -> String {
    let id = id(name).unwrap_or_else(|| panic!("unknown system message {name}"));
    let mut text = format!("@{id}");
    for (key, value) in params {
        text.push('\x0b');
        text.push_str(key);
        text.push('\x0b');
        text.push_str(value);
    }
    text
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resolves_client_ids() {
        // The loot popup ID the GF desktop renders, and the enum bounds.
        assert_eq!(id("SMT_LOOTED_ITEM"), Some(379));
        assert_eq!(id("SMT_UNDEFINED"), Some(0));
        assert_eq!(id("SMT_INVEN_FULL"), Some(39));
        assert_eq!(id("SMT_NOT_A_MESSAGE"), None);
        assert_eq!(
            format("SMT_LOOTED_MONEY", &[("Money", "250")]),
            format!("@{}\x0bMoney\x0b250", id("SMT_LOOTED_MONEY").unwrap())
        );
    }
}
