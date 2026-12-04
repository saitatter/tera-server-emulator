// SPDX-License-Identifier: AGPL-3.0-only

use std::io::{self, BufRead, Write};

use quick_xml::{Reader, Writer, events::Event};
use roxmltree::Node;

use super::{Attribute, Row, Text, Value, diff::ExportRow};

pub(super) fn write_row(out: &mut impl Write, row: &Row<'_>) -> io::Result<()> {
    write!(
        out,
        "<element depth=\"{}\" offset=\"{}\"",
        row.depth, row.offset
    )?;
    write_words(out, &row.words)?;
    writeln!(out, ">")?;
    write_text(out, "name", row.name)?;
    for attribute in row.attributes {
        write!(out, "<attribute type-code=\"{}\"", attribute.type_code)?;
        write_words(out, &attribute.words)?;
        writeln!(out, ">")?;
        write_text(out, "name", &attribute.name)?;
        match &attribute.value {
            Value::Integer { value } => writeln!(out, "<integer value=\"{value}\"/>")?,
            Value::Float { bits } => writeln!(out, "<float bits=\"{bits:08x}\"/>")?,
            Value::Bool { value } => writeln!(out, "<bool value=\"{value}\"/>")?,
            Value::Unclassified { string_candidate } => {
                if let Some(text) = string_candidate {
                    write_text(out, "string-candidate", text)?;
                } else {
                    writeln!(out, "<unclassified/>")?;
                }
            }
        }
        writeln!(out, "</attribute>")?;
    }
    writeln!(out, "</element>")
}

fn write_words(out: &mut impl Write, words: &[u32]) -> io::Result<()> {
    write!(out, " words=\"")?;
    for (index, word) in words.iter().enumerate() {
        if index != 0 {
            write!(out, " ")?;
        }
        write!(out, "{word:08x}")?;
    }
    write!(out, "\"")
}

fn write_text(out: &mut impl Write, tag: &str, value: &Text) -> io::Result<()> {
    write!(out, "<{tag}")?;
    let forbidden = |c: char| matches!(c, '\u{0}'..='\u{8}' | '\u{b}' | '\u{c}' | '\u{e}'..='\u{1f}' | '\u{fffe}' | '\u{ffff}');
    if value.utf16.is_some() || value.text.chars().any(forbidden) {
        write!(out, " utf16=\"")?;
        if let Some(units) = &value.utf16 {
            for unit in units {
                write!(out, "{unit:04x}")?;
            }
        } else {
            for unit in value.text.encode_utf16() {
                write!(out, "{unit:04x}")?;
            }
        }
        write!(out, "\"")?;
    }
    write!(out, ">")?;
    let mut start = 0;
    for (index, character) in value.text.char_indices() {
        let escaped = match character {
            '&' => "&amp;",
            '<' => "&lt;",
            '>' => "&gt;",
            '\r' => "&#13;",
            c if forbidden(c) => "\u{fffd}",
            _ => continue,
        };
        out.write_all(&value.text.as_bytes()[start..index])?;
        out.write_all(escaped.as_bytes())?;
        start = index + character.len_utf8();
    }
    out.write_all(&value.text.as_bytes()[start..])?;
    writeln!(out, "</{tag}>")
}

pub(super) struct Rows<R> {
    reader: Reader<R>,
    buffer: Vec<u8>,
    row: Writer<Vec<u8>>,
}

impl<R: BufRead> Rows<R> {
    pub(super) fn open(input: R, revision: u32) -> io::Result<Self> {
        let mut reader = Reader::from_reader(input);
        let mut buffer = Vec::new();
        loop {
            match reader.read_event_into(&mut buffer).map_err(invalid_xml)? {
                Event::Start(header) if header.name().as_ref() == "datacenter" => {
                    let version = header.try_get_attribute("revision").map_err(invalid_xml)?;
                    if version.as_ref().and_then(|value| value.value.parse().ok()) != Some(revision)
                    {
                        return Err(invalid("XML extraction revision differs from the summary"));
                    }
                    break;
                }
                Event::Decl(_) | Event::Comment(_) => {}
                Event::Text(text) if text.xml10_content().trim_ascii().is_empty() => {}
                _ => return Err(invalid("Invalid XML extraction header")),
            }
            buffer.clear();
        }
        Ok(Self {
            reader,
            buffer,
            row: Writer::new(Vec::new()),
        })
    }

    pub(super) fn next(&mut self) -> io::Result<Option<ExportRow>> {
        loop {
            self.buffer.clear();
            match self
                .reader
                .read_event_into(&mut self.buffer)
                .map_err(invalid_xml)?
            {
                Event::Start(start) if start.name().as_ref() == "element" => {
                    self.row.get_mut().clear();
                    self.row.write_event(Event::Start(start))?;
                    return self.read_record().map(Some);
                }
                Event::End(end) if end.name().as_ref() == "datacenter" => {
                    self.finish()?;
                    return Ok(None);
                }
                Event::Comment(_) => {}
                Event::Text(text) if text.xml10_content().trim_ascii().is_empty() => {}
                _ => return Err(invalid("Expected an XML element row or closing root tag")),
            }
        }
    }

    fn read_record(&mut self) -> io::Result<ExportRow> {
        let mut depth = 1;
        while depth > 0 {
            self.buffer.clear();
            let event = self
                .reader
                .read_event_into(&mut self.buffer)
                .map_err(invalid_xml)?;
            match &event {
                Event::Start(_) => depth += 1,
                Event::End(_) => depth -= 1,
                Event::Eof | Event::DocType(_) | Event::Decl(_) => {
                    return Err(invalid("Invalid XML element row"));
                }
                _ => {}
            }
            self.row.write_event(event)?;
        }
        let record = std::str::from_utf8(self.row.get_ref()).map_err(invalid_xml)?;
        let parsed = roxmltree::Document::parse(record).map_err(invalid_xml)?;
        read_row(parsed.root_element())
    }

    fn finish(&mut self) -> io::Result<()> {
        loop {
            self.buffer.clear();
            match self
                .reader
                .read_event_into(&mut self.buffer)
                .map_err(invalid_xml)?
            {
                Event::Eof => return Ok(()),
                Event::Comment(_) => {}
                Event::Text(text) if text.xml10_content().trim_ascii().is_empty() => {}
                _ => return Err(invalid("Unexpected content after XML extraction root")),
            }
        }
    }
}

fn read_row(row: Node<'_, '_>) -> io::Result<ExportRow> {
    let mut children = row.children().filter(Node::is_element);
    if !row.has_tag_name("element") {
        return Err(invalid("Expected an XML element row"));
    }
    let name = read_text(children.next(), "name")?;
    let attributes = children.map(read_attribute).collect::<io::Result<_>>()?;
    Ok(ExportRow {
        depth: parse(row, "depth")?,
        name,
        words: read_words(row)?,
        attributes,
    })
}

fn read_attribute(row: Node<'_, '_>) -> io::Result<Attribute> {
    if !row.has_tag_name("attribute") {
        return Err(invalid("Expected an XML attribute record"));
    }
    let mut children = row.children().filter(Node::is_element);
    let name = read_text(children.next(), "name")?;
    let value = children
        .next()
        .ok_or_else(|| invalid("Missing XML attribute value"))?;
    let value = match value.tag_name().name() {
        "integer" => Value::Integer {
            value: parse(value, "value")?,
        },
        "float" => Value::Float {
            bits: u32::from_str_radix(value.attribute("bits").unwrap_or_default(), 16)
                .map_err(|_| invalid("Invalid XML float bits"))?,
        },
        "bool" => Value::Bool {
            value: parse(value, "value")?,
        },
        "unclassified" => Value::Unclassified {
            string_candidate: None,
        },
        "string-candidate" => Value::Unclassified {
            string_candidate: Some(read_text(Some(value), "string-candidate")?),
        },
        _ => return Err(invalid("Unknown XML attribute value")),
    };
    if children.next().is_some() {
        return Err(invalid("Unexpected child of XML attribute"));
    }
    Ok(Attribute {
        name,
        type_code: parse(row, "type-code")?,
        words: read_words(row)?,
        value,
    })
}

fn read_text(node: Option<Node<'_, '_>>, expected: &str) -> io::Result<Text> {
    let node = node
        .filter(|node| node.has_tag_name(expected))
        .ok_or_else(|| invalid("Missing XML text field"))?;
    if node.children().any(|child| child.is_element()) {
        return Err(invalid("Unexpected child of XML text"));
    }
    let Some(hex) = node.attribute("utf16") else {
        return Ok(Text {
            text: node.text().unwrap_or_default().into(),
            utf16: None,
        });
    };
    let (digits, remainder) = hex.as_bytes().as_chunks::<4>();
    if !remainder.is_empty() {
        return Err(invalid("Invalid XML UTF-16 length"));
    }
    let units = digits
        .iter()
        .map(|digits| {
            std::str::from_utf8(digits)
                .ok()
                .and_then(|hex| u16::from_str_radix(hex, 16).ok())
                .ok_or_else(|| invalid("Invalid XML UTF-16 unit"))
        })
        .collect::<io::Result<Vec<_>>>()?;
    Ok(match String::from_utf16(&units) {
        Ok(text) => Text { text, utf16: None },
        Err(_) => Text {
            text: String::from_utf16_lossy(&units),
            utf16: Some(units),
        },
    })
}

fn read_words<const N: usize>(node: Node<'_, '_>) -> io::Result<[u32; N]> {
    let mut fields = node
        .attribute("words")
        .unwrap_or_default()
        .split_ascii_whitespace();
    let mut words = [0; N];
    for word in &mut words {
        *word = u32::from_str_radix(fields.next().unwrap_or_default(), 16)
            .map_err(|_| invalid("Invalid XML record word"))?;
    }
    if fields.next().is_some() {
        return Err(invalid("Too many XML record words"));
    }
    Ok(words)
}

fn parse<T: std::str::FromStr>(node: Node<'_, '_>, field: &str) -> io::Result<T> {
    node.attribute(field)
        .and_then(|text| text.parse().ok())
        .ok_or_else(|| invalid(format!("Invalid XML {field}")))
}

fn invalid(message: impl Into<String>) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, message.into())
}

fn invalid_xml(error: impl std::error::Error + Send + Sync + 'static) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, error)
}
