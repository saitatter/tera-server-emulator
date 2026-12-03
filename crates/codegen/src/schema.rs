// SPDX-License-Identifier: AGPL-3.0-only

//! Field inventory for the shared `schemas/*.prot` packet definitions.

use std::{
    collections::{BTreeMap, BTreeSet},
    fs, io,
    path::Path,
};

struct Field {
    ty: String,
    name: String,
}

pub struct Schemas {
    definitions: BTreeMap<String, (bool, Vec<Field>)>,
}

/// Fields of one packet, including the fields of every struct it references once.
pub struct FieldCount {
    pub known: usize,
    pub total: usize,
    /// Unknown fields as `Struct.Field` paths, or bare names for packet fields.
    pub unknown: Vec<String>,
}

fn is_unknown(field: &Field) -> bool {
    let name = field.name.to_ascii_lowercase();
    field.ty.starts_with("pad<") || name.starts_with("unk")
}

fn element_type(ty: &str) -> &str {
    ty.strip_prefix("array<")
        .and_then(|inner| inner.strip_suffix('>'))
        .unwrap_or(ty)
}

impl Schemas {
    pub fn load(directory: &Path) -> io::Result<Self> {
        let mut paths: Vec<_> = fs::read_dir(directory)?
            .map(|entry| entry.map(|entry| entry.path()))
            .collect::<io::Result<_>>()?;
        paths.sort();
        let mut definitions = BTreeMap::new();
        for path in paths
            .iter()
            .filter(|p| p.extension().is_some_and(|e| e == "prot"))
        {
            let source = fs::read_to_string(path)?;
            let mut lines = source
                .lines()
                .map(|line| line.split('#').next().unwrap_or("").trim())
                .filter(|line| !line.is_empty());
            while let Some(header) = lines.next() {
                let invalid = || {
                    io::Error::new(
                        io::ErrorKind::InvalidData,
                        format!("{}: invalid definition `{header}`", path.display()),
                    )
                };
                let (kind, name) = header
                    .strip_suffix(" {")
                    .and_then(|header| header.split_once(' '))
                    .ok_or_else(invalid)?;
                let mut fields = Vec::new();
                for line in lines.by_ref() {
                    if line == "}" {
                        break;
                    }
                    let declaration = line.strip_suffix(';').ok_or_else(invalid)?;
                    let (ty, rest) = declaration.split_once(' ').ok_or_else(invalid)?;
                    let name = rest.split(" = ").next().unwrap_or(rest);
                    fields.push(Field {
                        ty: ty.to_owned(),
                        name: name.to_owned(),
                    });
                }
                definitions.insert(name.to_owned(), (kind == "packet", fields));
            }
        }
        Ok(Self { definitions })
    }

    pub fn count(&self, packet: &str) -> Option<FieldCount> {
        let (true, fields) = self.definitions.get(packet)? else {
            return None;
        };
        let mut count = FieldCount {
            known: 0,
            total: 0,
            unknown: Vec::new(),
        };
        let mut visited = BTreeSet::new();
        self.walk(None, fields, &mut visited, &mut count);
        Some(count)
    }

    fn walk(
        &self,
        owner: Option<&str>,
        fields: &[Field],
        visited: &mut BTreeSet<String>,
        count: &mut FieldCount,
    ) {
        for field in fields {
            count.total += 1;
            if is_unknown(field) {
                count.unknown.push(match owner {
                    Some(owner) => format!("{owner}.{}", field.name),
                    None => field.name.clone(),
                });
            } else {
                count.known += 1;
            }
            let element = element_type(&field.ty);
            if let Some((false, nested)) = self.definitions.get(element)
                && visited.insert(element.to_owned())
            {
                self.walk(Some(element), nested, visited, count);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn counts_nested_structs_once_and_marks_unknown_fields() {
        let directory = std::env::temp_dir().join(format!("tera-codegen-{}", std::process::id()));
        fs::create_dir_all(&directory).unwrap();
        fs::write(
            directory.join("test.prot"),
            "struct Entry {\n    uint32 Id;\n    byte Unk1;\n}\n\npacket S_TEST {\n    pad<8> Prefix;\n    array<Entry> Entries;\n    Entry Single;\n    uint64 GameId; # comment\n    bool Enabled = true;\n}\n",
        )
        .unwrap();
        let schemas = Schemas::load(&directory).unwrap();
        fs::remove_dir_all(&directory).unwrap();
        let count = schemas.count("S_TEST").unwrap();
        assert_eq!((count.known, count.total), (5, 7));
        assert_eq!(count.unknown, ["Prefix", "Entry.Unk1"]);
        assert!(schemas.count("Entry").is_none());
    }
}
