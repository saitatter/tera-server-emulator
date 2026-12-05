// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    collections::{BTreeMap, BTreeSet, HashSet},
    fs::{self, File},
    io::{self, BufWriter, Write},
    path::Path,
};

use serde::{Deserialize, Serialize};

use crate::{Document, Element, StringTable, word};

mod diff;
mod xml;

pub use diff::diff;

pub(crate) const FORMAT_VERSION: u32 = 1;

#[derive(Deserialize, Serialize)]
struct Text {
    text: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    utf16: Option<Vec<u16>>,
}

impl Text {
    fn read(doc: &Document, table: &StringTable, address: &[u8]) -> io::Result<Self> {
        let mut units = doc.text_units(table, address)?;
        let mut invalid = false;
        let text = char::decode_utf16(&mut units)
            .map(|codepoint| {
                codepoint.unwrap_or_else(|_| {
                    invalid = true;
                    char::REPLACEMENT_CHARACTER
                })
            })
            .collect();
        Ok(Self {
            text,
            utf16: invalid
                .then(|| doc.text_units(table, address).map(Iterator::collect))
                .transpose()?,
        })
    }

    fn name(doc: &Document, index: usize) -> io::Result<Self> {
        match doc.name_address(index)? {
            Some(address) => Self::read(doc, &doc.names, address),
            None => Ok(Self {
                text: String::new(),
                utf16: None,
            }),
        }
    }
}

#[derive(Deserialize, Serialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
enum Value {
    Integer { value: i32 },
    Float { bits: u32 },
    Bool { value: bool },
    Unclassified { string_candidate: Option<Text> },
}

#[derive(Deserialize, Serialize)]
struct Attribute {
    name: Text,
    type_code: u16,
    words: [u32; 3],
    value: Value,
}

impl Attribute {
    fn read(doc: &Document, record: &[u8; 12]) -> io::Result<Self> {
        let words = words(record);
        let type_code = word(record, 2) as u16;
        let bits = words[1];
        let value = match type_code {
            1 => Value::Integer { value: bits as i32 },
            2 => Value::Float { bits },
            5 => Value::Bool { value: bits != 0 },
            _ => Value::Unclassified {
                string_candidate: Text::read(doc, &doc.strings, &record[4..8]).ok(),
            },
        };
        Ok(Self {
            name: Text::name(doc, word(record, 0))?,
            type_code,
            words,
            value,
        })
    }
}

fn words<const N: usize>(record: &[u8]) -> [u32; N] {
    std::array::from_fn(|index| {
        let start = index * 4;
        u32::from_le_bytes(record[start..start + 4].try_into().unwrap())
    })
}

#[derive(Serialize)]
struct Row<'a> {
    depth: usize,
    offset: usize,
    name: &'a Text,
    words: [u32; 6],
    attributes: &'a [Attribute],
}

#[derive(Clone, Copy, Default)]
pub enum ExtractFormat {
    #[default]
    Json,
    Xml,
    /// Only the unpacked image and the summary, enough to generate a catalog; no element dump.
    ImageOnly,
}

#[derive(Default, Serialize)]
struct Counts {
    elements: usize,
    attributes: usize,
    unclassified_types: BTreeMap<u16, usize>,
    unresolved_string_candidates: BTreeMap<u16, usize>,
}

impl Counts {
    fn count(&mut self, attributes: &[Attribute]) {
        self.elements += 1;
        self.attributes += attributes.len();
        for attr in attributes {
            if let Value::Unclassified { string_candidate } = &attr.value {
                *self.unclassified_types.entry(attr.type_code).or_default() += 1;
                if string_candidate.is_none() {
                    *self
                        .unresolved_string_candidates
                        .entry(attr.type_code)
                        .or_default() += 1;
                }
            }
        }
    }
}

#[derive(Default, Serialize)]
struct ElementCoverage {
    occurrences: usize,
    attributes: BTreeMap<String, BTreeMap<u16, usize>>,
}

#[derive(Default, Serialize)]
struct SheetCoverage {
    occurrences: usize,
    #[serde(flatten)]
    counts: Counts,
    element_names: BTreeMap<String, ElementCoverage>,
}

impl SheetCoverage {
    fn count(&mut self, row: &Row<'_>) {
        self.counts.count(row.attributes);
        let element = self.element_names.entry(row.name.text.clone()).or_default();
        element.occurrences += 1;
        for attr in row.attributes {
            let types = element
                .attributes
                .entry(attr.name.text.clone())
                .or_default();
            *types.entry(attr.type_code).or_default() += 1;
        }
    }
}

#[derive(Serialize)]
struct Summary<'a> {
    format_version: u32,
    #[serde(skip_serializing_if = "Option::is_none")]
    elements_format: Option<&'static str>,
    datacenter_revision: u32,
    selected_sheets: &'a BTreeSet<String>,
    sheet_names: usize,
    sheet_occurrences: usize,
    unpacked_image_bytes: Option<usize>,
    #[serde(flatten)]
    counts: Counts,
}

#[derive(Deserialize)]
pub(crate) struct ImageMetadata {
    pub(crate) format_version: u32,
    #[serde(default)]
    elements_format: Option<String>,
    pub(crate) datacenter_revision: u32,
    pub(crate) unpacked_image_bytes: Option<usize>,
    selected_sheets: BTreeSet<String>,
    pub(crate) sheet_names: usize,
    pub(crate) sheet_occurrences: usize,
    pub(crate) elements: usize,
    pub(crate) attributes: usize,
}

pub(crate) fn read_metadata(directory: &Path) -> io::Result<ImageMetadata> {
    let summary = File::open(directory.join("extraction_summary.json"))?;
    let metadata: ImageMetadata = serde_json::from_reader(io::BufReader::new(summary))?;
    if metadata.format_version != FORMAT_VERSION {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            format!("Unsupported extraction format {}", metadata.format_version),
        ));
    }
    Ok(metadata)
}

pub(crate) fn read_image(directory: &Path) -> io::Result<(ImageMetadata, Document)> {
    let metadata = read_metadata(directory)?;
    let image_bytes = metadata.unpacked_image_bytes.ok_or_else(|| {
        io::Error::new(
            io::ErrorKind::InvalidData,
            "Catalog generation requires a full extraction",
        )
    })?;
    let bytes = fs::read(directory.join("image.dat"))?;
    if bytes.len() != image_bytes {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "Unpacked image size differs from the extraction summary",
        ));
    }
    let document = Document::parse(bytes)?;
    if document.version != metadata.datacenter_revision {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "Unpacked image revision differs from the extraction summary",
        ));
    }
    Ok((metadata, document))
}

fn walk<'a>(
    doc: &'a Document,
    sheet: Element<'a>,
    mut emit: impl FnMut(Element<'a>, usize) -> io::Result<()>,
) -> io::Result<()> {
    // Shared records are output at every occurrence. Only a link to an ancestor is a cycle.
    let mut ancestors = HashSet::new();
    emit(sheet, 1)?;
    ancestors.insert(sheet.0.as_ptr());
    let mut stack = vec![(sheet, doc.children(sheet)?)];
    while let Some((parent, children)) = stack.last_mut() {
        if let Some(child) = children.next() {
            if !ancestors.insert(child.0.as_ptr()) {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    "DataCenter child link forms a cycle",
                ));
            }
            emit(child, stack.len() + 1)?;
            stack.push((child, doc.children(child)?));
        } else {
            ancestors.remove(&parent.0.as_ptr());
            stack.pop();
        }
    }
    Ok(())
}

pub(crate) fn write_json(path: &Path, value: &impl Serialize) -> io::Result<()> {
    let mut out = BufWriter::new(File::create_new(path)?);
    serde_json::to_writer_pretty(&mut out, value)?;
    writeln!(out)?;
    out.flush()
}

/// Exports the ordered, reachable tree to a new directory. An empty selection exports all sheets
/// and includes the unpacked image. The summary is written last.
pub fn extract(doc: &Document, output: &Path, selected: &BTreeSet<String>) -> io::Result<()> {
    extract_as(doc, output, selected, ExtractFormat::Json)
}

pub fn extract_as(
    doc: &Document,
    output: &Path,
    selected: &BTreeSet<String>,
    format: ExtractFormat,
) -> io::Result<()> {
    let root = doc.root()?;
    let mut sheets = Vec::new();
    let mut missing = selected.clone();
    for sheet in doc.children(root)? {
        let name = doc.name(sheet)?;
        if selected.is_empty() || selected.contains(&name) {
            missing.remove(&name);
            sheets.push((name, sheet));
        }
    }
    if !missing.is_empty() {
        return Err(io::Error::new(
            io::ErrorKind::NotFound,
            format!(
                "DataCenter sheets not found: {}",
                missing.into_iter().collect::<Vec<_>>().join(", ")
            ),
        ));
    }

    fs::create_dir(output)?;
    let mut out: Box<dyn Write> = match format {
        ExtractFormat::Json => {
            let mut out = BufWriter::new(File::create_new(output.join("elements.json"))?);
            writeln!(out, "[")?;
            Box::new(out)
        }
        ExtractFormat::Xml => {
            let mut out = BufWriter::new(File::create_new(output.join("elements.xml"))?);
            writeln!(out, "<?xml version=\"1.0\" encoding=\"UTF-8\"?>")?;
            writeln!(out, "<datacenter revision=\"{}\">", doc.version)?;
            Box::new(out)
        }
        ExtractFormat::ImageOnly => Box::new(io::sink()),
    };
    let mut counts = Counts::default();
    let mut coverage = BTreeMap::<String, SheetCoverage>::new();
    let mut emit = |element: Element<'_>, depth, sheet: Option<&mut SheetCoverage>| {
        let name = Text::name(doc, word(element.0, 0))?;
        let attributes = doc
            .attribute_records(element)?
            .iter()
            .map(|record| Attribute::read(doc, record))
            .collect::<io::Result<Vec<_>>>()?;
        let row = Row {
            depth,
            offset: element.0.as_ptr() as usize - doc.bytes.as_ptr() as usize,
            name: &name,
            words: words(element.0),
            attributes: &attributes,
        };
        match format {
            ExtractFormat::Json => {
                if counts.elements > 0 {
                    writeln!(out, ",")?;
                }
                serde_json::to_writer(&mut out, &row)?;
            }
            ExtractFormat::Xml => xml::write_row(&mut out, &row)?,
            ExtractFormat::ImageOnly => {}
        }
        counts.count(&attributes);
        if let Some(sheet) = sheet {
            sheet.count(&row);
        }
        Ok::<_, io::Error>(())
    };
    emit(root, 0, None)?;
    for (name, sheet) in &sheets {
        let entry = coverage.entry(name.clone()).or_default();
        entry.occurrences += 1;
        walk(doc, *sheet, |element, depth| {
            emit(element, depth, Some(entry))
        })?;
    }
    match format {
        ExtractFormat::Json => writeln!(out, "\n]")?,
        ExtractFormat::Xml => writeln!(out, "</datacenter>")?,
        ExtractFormat::ImageOnly => {}
    }
    out.flush()?;

    let unpacked_image_bytes = if selected.is_empty() {
        let mut image = File::create_new(output.join("image.dat"))?;
        image.write_all(&doc.bytes)?;
        Some(doc.bytes.len())
    } else {
        None
    };
    write_json(&output.join("sheet_coverage.json"), &coverage)?;
    write_json(
        &output.join("extraction_summary.json"),
        &Summary {
            format_version: FORMAT_VERSION,
            elements_format: match format {
                ExtractFormat::Json => None,
                ExtractFormat::Xml => Some("xml"),
                ExtractFormat::ImageOnly => Some("none"),
            },
            datacenter_revision: doc.version,
            selected_sheets: selected,
            sheet_names: coverage.len(),
            sheet_occurrences: sheets.len(),
            unpacked_image_bytes,
            counts,
        },
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::Value as Json;

    fn fixture() -> Document {
        let mut bytes = vec![0; 120];
        bytes[6..8].copy_from_slice(&2_u16.to_le_bytes());
        bytes[18..20].copy_from_slice(&1_u16.to_le_bytes());
        // Two separate sheets with the same name reference the same child.
        for start in [24, 48] {
            bytes[start..start + 2].copy_from_slice(&1_u16.to_le_bytes());
            bytes[start + 6..start + 8].copy_from_slice(&1_u16.to_le_bytes());
            bytes[start + 18..start + 20].copy_from_slice(&3_u16.to_le_bytes());
        }
        bytes[72..74].copy_from_slice(&2_u16.to_le_bytes());
        bytes[76..78].copy_from_slice(&2_u16.to_le_bytes());
        // Duplicate attribute names, exact NaN bits, opaque tag and record padding.
        bytes[96..100].copy_from_slice(&[3, 0, 2, 0]);
        bytes[100..104].copy_from_slice(&0x7fc0_0001_u32.to_le_bytes());
        bytes[108..112].copy_from_slice(&[3, 0, 127, 0]);
        bytes[116..120].copy_from_slice(&42_u32.to_le_bytes());
        for unit in "Sheet\0Entry\0Field\0".encode_utf16() {
            bytes.extend(unit.to_le_bytes());
        }
        let addresses = bytes.len();
        bytes.extend([0, 0, 0, 0, 0, 0, 6, 0, 0, 0, 12, 0]);
        let strings = bytes.len();
        bytes.extend([0, 0xd8, 0, 0]);
        Document {
            bytes,
            version: 123,
            elements: std::iter::once(0..96).collect(),
            attributes: std::iter::once(96..120).collect(),
            names: StringTable {
                segments: std::iter::once(120..addresses).collect(),
                addresses: addresses..strings,
            },
            strings: StringTable {
                segments: std::iter::once(strings..strings + 4).collect(),
                addresses: 0..0,
            },
        }
    }

    #[test]
    fn xml_roundtrips_opaque_fields_and_invalid_utf16() {
        let doc = fixture();
        let temp = tempfile::tempdir().unwrap();
        let selected = BTreeSet::from(["Sheet".to_owned()]);
        let json = temp.path().join("json");
        let xml = temp.path().join("xml");
        extract(&doc, &json, &selected).unwrap();
        extract_as(&doc, &xml, &selected, ExtractFormat::Xml).unwrap();

        let text = fs::read_to_string(xml.join("elements.xml")).unwrap();
        assert_eq!(text.matches("utf16=\"d800\"").count(), 2);
        assert_eq!(text.matches("bits=\"7fc00001\"").count(), 2);
        let mut report = Vec::new();
        diff(&json, &xml, &selected, &mut report).unwrap();
        let report: Json = serde_json::from_slice(&report).unwrap();
        assert_eq!(report["unchanged_sheets"], 1);
        assert_eq!(report["changes"], serde_json::json!([]));
    }

    #[test]
    fn export_preserves_duplicate_occurrences_and_raw_values() {
        let doc = fixture();
        let path = std::env::temp_dir().join(format!("tera-extract-{}", std::process::id()));
        extract(&doc, &path, &BTreeSet::new()).unwrap();

        let read =
            |file| -> Json { serde_json::from_slice(&fs::read(path.join(file)).unwrap()).unwrap() };
        let rows = read("elements.json");
        let summary = read("extraction_summary.json");
        let coverage = read("sheet_coverage.json");
        let image = fs::read(path.join("image.dat")).unwrap();
        for file in [
            "elements.json",
            "extraction_summary.json",
            "sheet_coverage.json",
            "image.dat",
        ] {
            fs::remove_file(path.join(file)).unwrap();
        }
        fs::remove_dir(path).unwrap();

        assert_eq!(rows.as_array().unwrap().len(), 5);
        assert_eq!(rows[2], rows[4]);
        assert_eq!(rows[2]["depth"], 2);
        let attributes = rows[2]["attributes"].as_array().unwrap();
        assert_eq!(attributes[0]["name"], attributes[1]["name"]);
        assert_eq!(attributes[0]["value"]["bits"], 0x7fc0_0001_u32);
        assert_eq!(attributes[1]["type_code"], 127);
        assert_eq!(attributes[1]["words"][2], 42);
        assert_eq!(
            attributes[1]["value"]["string_candidate"]["utf16"][0],
            0xd800
        );
        assert_eq!(summary["unclassified_types"]["127"], 2);
        assert_eq!(coverage["Sheet"]["occurrences"], 2);
        assert_eq!(
            coverage["Sheet"]["element_names"]["Entry"]["attributes"]["Field"]["2"],
            2
        );
        assert_eq!(image, doc.bytes);
    }

    #[test]
    fn traversal_rejects_cycles() {
        let mut doc = fixture();
        doc.bytes[78..80].copy_from_slice(&1_u16.to_le_bytes());
        doc.bytes[90..92].copy_from_slice(&3_u16.to_le_bytes());
        let error = walk(
            &doc,
            doc.children(doc.root().unwrap()).unwrap().next().unwrap(),
            |_, _| Ok(()),
        )
        .unwrap_err();
        assert_eq!(error.kind(), io::ErrorKind::InvalidData);
    }
}
