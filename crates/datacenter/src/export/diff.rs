// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    collections::{BTreeMap, BTreeSet},
    fs::{self, File},
    io::{self, BufReader, Write},
    path::Path,
};

use serde::{
    Deserialize, Deserializer, Serialize,
    de::{self, SeqAccess, Visitor},
};
use sha2::{Digest, Sha256};

use super::{Attribute, ImageMetadata, Text, Value, read_image, read_metadata, walk, words, xml};
use crate::word;

#[derive(Default)]
struct SheetHash {
    occurrences: usize,
    elements: usize,
    attributes: usize,
    digest: Sha256,
}

impl SheetHash {
    fn row(&mut self, depth: usize, name: &Text, words: [u32; 6], attributes: &[Attribute]) {
        self.occurrences += usize::from(depth == 1);
        self.elements += 1;
        self.attributes += attributes.len();
        self.digest.update((depth as u64).to_le_bytes());
        hash_text(&mut self.digest, name);
        // Name indexes and child/attribute addresses are assigned by the image layout.
        for word in [words[0] >> 16, words[1], words[3], words[5]] {
            self.digest.update(word.to_le_bytes());
        }
        for attribute in attributes {
            hash_text(&mut self.digest, &attribute.name);
            self.digest.update(attribute.type_code.to_le_bytes());
            self.digest.update(attribute.words[2].to_le_bytes());
            if let Value::Unclassified {
                string_candidate: Some(text),
            } = &attribute.value
            {
                self.digest.update([1]);
                hash_text(&mut self.digest, text);
            } else {
                self.digest.update([0]);
                self.digest.update(attribute.words[1].to_le_bytes());
            }
        }
    }

    fn finish(self) -> Sheet {
        Sheet {
            occurrences: self.occurrences,
            elements: self.elements,
            attributes: self.attributes,
            sha256: format!("{:x}", self.digest.finalize()),
        }
    }
}

fn hash_text(digest: &mut Sha256, value: &Text) {
    digest.update((value.text.len() as u64).to_le_bytes());
    digest.update(value.text.as_bytes());
    if let Some(units) = &value.utf16 {
        digest.update((units.len() as u64).to_le_bytes());
        for unit in units {
            digest.update(unit.to_le_bytes());
        }
    } else {
        digest.update(0_u64.to_le_bytes());
    }
}

#[derive(PartialEq, Eq, Serialize)]
struct Sheet {
    occurrences: usize,
    elements: usize,
    attributes: usize,
    sha256: String,
}

#[derive(Deserialize)]
pub(super) struct ExportRow {
    pub(super) depth: usize,
    pub(super) name: Text,
    pub(super) words: [u32; 6],
    pub(super) attributes: Vec<Attribute>,
}

struct Rows<'a> {
    selected: &'a BTreeSet<String>,
    metadata: &'a ImageMetadata,
}

impl<'de> Visitor<'de> for Rows<'_> {
    type Value = BTreeMap<String, SheetHash>;

    fn expecting(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        formatter.write_str("the preorder DataCenter export")
    }

    fn visit_seq<A: SeqAccess<'de>>(self, mut rows: A) -> Result<Self::Value, A::Error> {
        self.hash_rows(|| rows.next_element::<ExportRow>())
    }
}

impl Rows<'_> {
    fn hash_rows<E: de::Error>(
        &self,
        mut next: impl FnMut() -> Result<Option<ExportRow>, E>,
    ) -> Result<BTreeMap<String, SheetHash>, E> {
        let mut hashes = BTreeMap::<_, SheetHash>::new();
        let root = next()?.ok_or_else(|| de::Error::custom("missing root element"))?;
        if root.depth != 0 || (root.words[1] & 0xFFFF) as usize != root.attributes.len() {
            return Err(de::Error::custom("invalid root depth"));
        }
        let mut pending = vec![(root.words[1] >> 16) as usize];
        let mut elements = 1;
        let mut attributes = root.attributes.len();
        let mut sheets = 0;
        let mut active = None;
        while let Some(row) = next()? {
            while pending.len() > row.depth && pending.last() == Some(&0) {
                pending.pop();
            }
            if row.depth == 0 || pending.len() != row.depth || pending.last() == Some(&0) {
                return Err(de::Error::custom("invalid element depth or child count"));
            }
            if row.depth == 1 {
                sheets += 1;
                let name = &row.name.text;
                active = (self.selected.is_empty() || self.selected.contains(name))
                    .then(|| name.clone());
                if let Some(name) = &active {
                    hashes.entry(name.clone()).or_default();
                }
            }
            if let Some(hash) = active.as_ref().and_then(|name| hashes.get_mut(name)) {
                hash.row(row.depth, &row.name, row.words, &row.attributes);
            }
            if (row.words[1] & 0xFFFF) as usize != row.attributes.len() {
                return Err(de::Error::custom("invalid attribute count"));
            }
            *pending.last_mut().unwrap() -= 1;
            pending.push((row.words[1] >> 16) as usize);
            elements += 1;
            attributes += row.attributes.len();
        }
        // A selective export retains the original root child count.
        if pending.iter().skip(1).any(|&remaining| remaining > 0) {
            return Err(de::Error::custom("missing child elements"));
        }
        if sheets != self.metadata.sheet_occurrences
            || elements != self.metadata.elements
            || attributes != self.metadata.attributes
        {
            return Err(de::Error::custom(
                "element totals differ from the extraction summary",
            ));
        }
        Ok(hashes)
    }
}

fn sheet_hashes(
    directory: &Path,
    metadata: &ImageMetadata,
    selected: &BTreeSet<String>,
) -> io::Result<BTreeMap<String, Sheet>> {
    let hashes = if metadata.unpacked_image_bytes.is_some() {
        let (_, document) = read_image(directory)?;
        let mut hashes = BTreeMap::<_, SheetHash>::new();
        for sheet in document.children(document.root()?)? {
            let name = document.name(sheet)?;
            if !selected.is_empty() && !selected.contains(&name) {
                continue;
            }
            let hash = hashes.entry(name).or_default();
            walk(&document, sheet, |element, depth| {
                let name = Text::name(&document, word(element.0, 0))?;
                let attributes = document
                    .attribute_records(element)?
                    .iter()
                    .map(|record| Attribute::read(&document, record))
                    .collect::<io::Result<Vec<_>>>()?;
                hash.row(depth, &name, words(element.0), &attributes);
                Ok(())
            })?;
        }
        hashes
    } else if metadata.elements_format.as_deref() == Some("xml") {
        let file = BufReader::new(File::open(directory.join("elements.xml"))?);
        let mut rows = xml::Rows::open(file, metadata.datacenter_revision)?;
        Rows { selected, metadata }.hash_rows(|| {
            rows.next()
                .map_err(<serde_json::Error as de::Error>::custom)
        })?
    } else {
        let mut json = serde_json::Deserializer::from_reader(BufReader::new(File::open(
            directory.join("elements.json"),
        )?));
        let hashes = json.deserialize_seq(Rows { selected, metadata })?;
        json.end()?;
        hashes
    };
    Ok(hashes
        .into_iter()
        .map(|(name, hash)| (name, hash.finish()))
        .collect())
}

#[derive(Serialize)]
struct Change<'a> {
    sheet: &'a str,
    status: &'static str,
    old: Option<&'a Sheet>,
    new: Option<&'a Sheet>,
}

#[derive(Serialize)]
struct Report<'a> {
    old_revision: u32,
    new_revision: u32,
    unchanged_sheets: usize,
    changes: Vec<Change<'a>>,
}

fn invalid(message: impl Into<String>) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidInput, message.into())
}

/// Compares the ordered contents of comparable DataCenter sheet selections.
pub fn diff(
    old: &Path,
    new: &Path,
    selected: &BTreeSet<String>,
    out: &mut impl Write,
) -> io::Result<()> {
    let old_metadata = read_metadata(old)?;
    let new_metadata = read_metadata(new)?;
    if selected.is_empty() && old_metadata.selected_sheets != new_metadata.selected_sheets {
        return Err(invalid(
            "Extraction selections differ. Specify common sheets with --sheet",
        ));
    }
    for metadata in [&old_metadata, &new_metadata] {
        if !metadata.selected_sheets.is_empty() && !selected.is_subset(&metadata.selected_sheets) {
            return Err(invalid(
                "A selected sheet was omitted from one of the extractions",
            ));
        }
    }
    let old_sheets = sheet_hashes(old, &old_metadata, selected)?;
    let new_sheets = if fs::canonicalize(old)? == fs::canonicalize(new)? {
        None
    } else {
        Some(sheet_hashes(new, &new_metadata, selected)?)
    };
    let new_sheets = new_sheets.as_ref().unwrap_or(&old_sheets);
    if let Some(missing) = selected
        .iter()
        .find(|&name| !old_sheets.contains_key(name) && !new_sheets.contains_key(name))
    {
        return Err(invalid(format!(
            "Sheet {missing} is absent from both extractions"
        )));
    }
    let names: BTreeSet<_> = old_sheets.keys().chain(new_sheets.keys()).collect();
    let mut report = Report {
        old_revision: old_metadata.datacenter_revision,
        new_revision: new_metadata.datacenter_revision,
        unchanged_sheets: 0,
        changes: Vec::new(),
    };
    for name in names {
        let old = old_sheets.get(name);
        let new = new_sheets.get(name);
        let status = match (old, new) {
            (None, Some(_)) => "added",
            (Some(_), None) => "removed",
            _ if old == new => {
                report.unchanged_sheets += 1;
                continue;
            }
            _ => "changed",
        };
        report.changes.push(Change {
            sheet: name,
            status,
            old,
            new,
        });
    }
    serde_json::to_writer_pretty(&mut *out, &report)?;
    writeln!(out)
}
