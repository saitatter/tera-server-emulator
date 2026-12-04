// SPDX-License-Identifier: AGPL-3.0-only
//! GM command catalog, parameter composition and pinned macros.

use serde::{Deserialize, Serialize};
use std::{fs, io, path::Path};

/// How a command reaches the game.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Delivery {
    /// The launcher sends it to the server (HTTP bridge, hook channel, ...).
    Remote,
    /// It must be typed in the game chat; the launcher can only copy it.
    Chat,
}

#[derive(Clone, Debug, PartialEq)]
pub enum ParamKind {
    /// A whole number in `min..=max`.
    Integer { min: i64, max: i64 },
    /// Free text. A text parameter in the last position may contain spaces.
    Text,
}

#[derive(Clone, Debug, PartialEq)]
pub struct GmParam {
    pub name: String,
    pub hint: String,
    pub kind: ParamKind,
    /// Prefilled value; also used when an optional parameter is left empty.
    pub default: String,
    pub optional: bool,
}

impl GmParam {
    pub fn integer(name: &str, hint: &str, min: i64, max: i64, default: &str) -> Self {
        Self {
            name: name.into(),
            hint: hint.into(),
            kind: ParamKind::Integer { min, max },
            default: default.into(),
            optional: false,
        }
    }

    pub fn text(name: &str, hint: &str, default: &str) -> Self {
        Self {
            name: name.into(),
            hint: hint.into(),
            kind: ParamKind::Text,
            default: default.into(),
            optional: false,
        }
    }

    pub fn optional(mut self) -> Self {
        self.optional = true;
        self
    }

    /// Clamps integers to their range; returns the trimmed text otherwise.
    pub fn normalize(&self, raw: &str) -> String {
        let raw = raw.trim();
        match self.kind {
            ParamKind::Integer { min, max } => match raw.parse::<i64>() {
                Ok(value) => value.clamp(min, max).to_string(),
                Err(_) => raw
                    .chars()
                    .filter(|c| c.is_ascii_digit() || *c == '-')
                    .collect(),
            },
            ParamKind::Text => raw.to_string(),
        }
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct GmCommand {
    /// The command word, including any prefix (`!gold`).
    pub name: String,
    pub category: String,
    pub summary: String,
    pub params: Vec<GmParam>,
    pub delivery: Delivery,
}

impl GmCommand {
    pub fn new(name: &str, category: &str, summary: &str, delivery: Delivery) -> Self {
        Self {
            name: name.into(),
            category: category.into(),
            summary: summary.into(),
            params: Vec::new(),
            delivery,
        }
    }

    pub fn param(mut self, param: GmParam) -> Self {
        self.params.push(param);
        self
    }

    /// `!gold <amount>` / `!item <item_id> [amount]`.
    pub fn usage(&self) -> String {
        let mut usage = self.name.clone();
        for param in &self.params {
            let (open, close) = if param.optional {
                ('[', ']')
            } else {
                ('<', '>')
            };
            usage.push_str(&format!(" {open}{}{close}", param.name));
        }
        usage
    }

    /// Builds the command line from parameter values. Empty optional values
    /// are dropped when nothing follows them.
    pub fn compose(&self, values: &[String]) -> String {
        let mut args: Vec<String> = self
            .params
            .iter()
            .enumerate()
            .map(|(index, param)| {
                let value = values.get(index).map(String::as_str).unwrap_or("");
                let value = param.normalize(value);
                if value.is_empty() && !param.optional {
                    param.default.clone()
                } else {
                    value
                }
            })
            .collect();
        while args.last().is_some_and(String::is_empty) {
            args.pop();
        }
        std::iter::once(self.name.clone())
            .chain(args)
            .collect::<Vec<_>>()
            .join(" ")
    }

    /// Whether the command name, category or summary contains every word of `query`.
    pub fn matches(&self, query: &str) -> bool {
        let haystack = format!("{} {} {}", self.name, self.category, self.summary).to_lowercase();
        query
            .split_whitespace()
            .all(|word| haystack.contains(&word.to_lowercase()))
    }
}

/// Finds the catalog entry for the first word of a command line.
pub fn find<'a>(catalog: &'a [GmCommand], line: &str) -> Option<&'a GmCommand> {
    let word = line.split_whitespace().next()?;
    catalog.iter().find(|c| c.name.eq_ignore_ascii_case(word))
}

/// Splits `cmd1; cmd2` into separate commands.
pub fn split_macro(text: &str) -> Vec<String> {
    text.split(';')
        .map(str::trim)
        .filter(|command| !command.is_empty())
        .map(str::to_string)
        .collect()
}

/// A pinned command or macro.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Pin {
    pub label: String,
    pub commands: Vec<String>,
}

impl Pin {
    /// A pin labelled after its first command.
    pub fn from_text(text: &str) -> Option<Self> {
        let commands = split_macro(text);
        let first = commands.first()?;
        let label = if commands.len() > 1 {
            format!("{first} (+{})", commands.len() - 1)
        } else {
            first.clone()
        };
        Some(Self { label, commands })
    }
}

/// Reads pins; a missing file yields none.
pub fn load_pins(path: &Path) -> io::Result<Vec<Pin>> {
    match fs::read(path) {
        Ok(raw) => serde_json::from_slice(&raw).map_err(io::Error::from),
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(Vec::new()),
        Err(e) => Err(e),
    }
}

/// Replaces the pin file only after the full JSON is written.
pub fn save_pins(path: &Path, pins: &[Pin]) -> io::Result<()> {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent)?;
    }
    let temporary = path.with_extension("tmp");
    fs::write(&temporary, serde_json::to_vec_pretty(pins)?)?;
    fs::rename(temporary, path)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn item() -> GmCommand {
        GmCommand::new("!item", "Items", "Grant an item", Delivery::Remote)
            .param(GmParam::integer("item_id", "", 1, 999_999, "6552"))
            .param(GmParam::integer("amount", "", 1, 9999, "1").optional())
    }

    #[test]
    fn compose_fills_defaults_and_clamps() {
        let command = item();
        assert_eq!(command.usage(), "!item <item_id> [amount]");
        assert_eq!(command.compose(&[]), "!item 6552");
        assert_eq!(
            command.compose(&["7".into(), "123456".into()]),
            "!item 7 9999"
        );
        assert_eq!(command.compose(&["x8".into()]), "!item 8");
    }

    #[test]
    fn search_and_lookup() {
        let catalog = [item()];
        assert!(catalog[0].matches("grant ITEM"));
        assert!(!catalog[0].matches("gold"));
        assert_eq!(
            find(&catalog, "!ITEM 5").map(|c| c.name.as_str()),
            Some("!item")
        );
    }

    #[test]
    fn macros_and_pins_round_trip() {
        assert_eq!(split_macro(" !gold 1 ;; !item 5 "), ["!gold 1", "!item 5"]);
        let pin = Pin::from_text("!gold 1; !item 5").unwrap();
        assert_eq!(pin.label, "!gold 1 (+1)");
        assert!(Pin::from_text(" ; ").is_none());
        let path =
            std::env::temp_dir().join(format!("emu-launcher-pins-{}.json", std::process::id()));
        assert!(load_pins(&path).unwrap().is_empty());
        save_pins(&path, std::slice::from_ref(&pin)).unwrap();
        assert_eq!(load_pins(&path).unwrap(), [pin]);
        fs::remove_file(path).unwrap();
    }
}
