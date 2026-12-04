// SPDX-License-Identifier: AGPL-3.0-only
//! Game options shown on the launcher's options page.
//!
//! A game describes its switches with [`OptionSpec`]s grouped by category.
//! Values are kept as strings keyed by [`OptionSpec::key`], so each game can
//! store them wherever its server or client reads them (environment
//! variables, an INI file, JSON).

use std::collections::BTreeMap;

/// The editor and validation for one option.
#[derive(Clone, Debug, PartialEq)]
pub enum OptionKind {
    /// A checkbox. Stored as `"1"` or `"0"`.
    Toggle { default: bool },
    /// A number clamped to `min..=max`, with quick-set presets.
    Number {
        default: f64,
        min: f64,
        max: f64,
        /// Accept whole numbers only.
        integer: bool,
        presets: Vec<f64>,
    },
    /// Free text; empty means unset.
    Text { placeholder: String },
}

/// One option on the options page.
#[derive(Clone, Debug, PartialEq)]
pub struct OptionSpec {
    /// Storage key, for example an environment variable or an INI key.
    pub key: String,
    /// Category id; see [`OptionCategory`].
    pub category: String,
    pub label: String,
    pub description: String,
    /// Where the option takes effect, shown as a tag (a source file or variable).
    pub source: String,
    pub kind: OptionKind,
}

/// A titled group of options. Categories render in the order given.
#[derive(Clone, Debug, PartialEq)]
pub struct OptionCategory {
    pub id: String,
    pub title: String,
}

/// Stored option values by key.
pub type OptionValues = BTreeMap<String, String>;

impl OptionSpec {
    pub fn toggle(
        key: &str,
        category: &str,
        label: &str,
        description: &str,
        default: bool,
    ) -> Self {
        Self::new(
            key,
            category,
            label,
            description,
            OptionKind::Toggle { default },
        )
    }

    pub fn text(
        key: &str,
        category: &str,
        label: &str,
        description: &str,
        placeholder: &str,
    ) -> Self {
        Self::new(
            key,
            category,
            label,
            description,
            OptionKind::Text {
                placeholder: placeholder.into(),
            },
        )
    }

    pub fn new(
        key: &str,
        category: &str,
        label: &str,
        description: &str,
        kind: OptionKind,
    ) -> Self {
        Self {
            key: key.into(),
            category: category.into(),
            label: label.into(),
            description: description.into(),
            source: key.into(),
            kind,
        }
    }

    /// Replaces the source tag, which defaults to the key.
    pub fn source(mut self, source: &str) -> Self {
        self.source = source.into();
        self
    }

    /// The value as stored when nothing has been set.
    pub fn default_value(&self) -> String {
        match &self.kind {
            OptionKind::Toggle { default } => bool_value(*default).into(),
            OptionKind::Number { default, .. } => format_number(*default),
            OptionKind::Text { .. } => String::new(),
        }
    }

    /// The stored value, normalized, or the default.
    pub fn value(&self, values: &OptionValues) -> String {
        match values.get(&self.key) {
            Some(raw) => self.normalize(raw),
            None => self.default_value(),
        }
    }

    /// Clamps numbers, canonicalizes toggles and trims text.
    pub fn normalize(&self, raw: &str) -> String {
        let raw = raw.trim();
        match &self.kind {
            OptionKind::Toggle { default } => {
                bool_value(parse_bool(raw).unwrap_or(*default)).into()
            }
            OptionKind::Number {
                default,
                min,
                max,
                integer,
                ..
            } => {
                let mut value = raw
                    .parse::<f64>()
                    .ok()
                    .filter(|v| v.is_finite())
                    .unwrap_or(*default);
                if *integer {
                    value = value.round();
                }
                format_number(value.clamp(*min, *max))
            }
            OptionKind::Text { .. } => raw.to_string(),
        }
    }

    /// Whether the option changes behavior: a checked toggle, a number other
    /// than its default, or non-empty text.
    pub fn is_active(&self, values: &OptionValues) -> bool {
        let value = self.value(values);
        match &self.kind {
            OptionKind::Toggle { .. } => value == "1",
            OptionKind::Number { .. } => value != self.default_value(),
            OptionKind::Text { .. } => !value.is_empty(),
        }
    }
}

/// `"1"` or `"0"`.
pub fn bool_value(value: bool) -> &'static str {
    if value { "1" } else { "0" }
}

/// Accepts `1/0`, `true/false`, `yes/no` and `on/off`.
pub fn parse_bool(raw: &str) -> Option<bool> {
    match raw.trim().to_ascii_lowercase().as_str() {
        "1" | "true" | "yes" | "on" => Some(true),
        "0" | "false" | "no" | "off" => Some(false),
        _ => None,
    }
}

/// Shortest decimal form: `2`, `0.5`, `1.25`.
pub fn format_number(value: f64) -> String {
    let text = format!("{value:.6}");
    let text = text.trim_end_matches('0').trim_end_matches('.');
    if text == "-0" {
        "0".into()
    } else {
        text.into()
    }
}

/// Labels of the active options, in spec order.
pub fn active_labels(specs: &[OptionSpec], values: &OptionValues) -> Vec<String> {
    specs
        .iter()
        .filter(|spec| spec.is_active(values))
        .map(|spec| match &spec.kind {
            OptionKind::Toggle { .. } => spec.label.clone(),
            _ => format!("{}: {}", spec.label, spec.value(values)),
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn number() -> OptionSpec {
        OptionSpec::new(
            "rate",
            "multiplier",
            "Rate",
            "",
            OptionKind::Number {
                default: 1.0,
                min: 0.5,
                max: 10.0,
                integer: false,
                presets: vec![0.5, 2.0],
            },
        )
    }

    #[test]
    fn numbers_clamp_and_format() {
        let spec = number();
        assert_eq!(spec.normalize("25"), "10");
        assert_eq!(spec.normalize("abc"), "1");
        assert_eq!(spec.normalize("1.50"), "1.5");
        assert_eq!(format_number(-0.0), "0");
    }

    #[test]
    fn activity_and_summary() {
        let toggle = OptionSpec::toggle("A", "c", "Toggle", "", false);
        let text = OptionSpec::text("B", "c", "Zones", "", "");
        let specs = vec![toggle.clone(), text, number()];
        let mut values = OptionValues::new();
        assert!(active_labels(&specs, &values).is_empty());
        values.insert("A".into(), "true".into());
        values.insert("B".into(), " 9828 ".into());
        values.insert("rate".into(), "2".into());
        assert_eq!(toggle.value(&values), "1");
        assert_eq!(
            active_labels(&specs, &values),
            ["Toggle", "Zones: 9828", "Rate: 2"]
        );
    }
}
