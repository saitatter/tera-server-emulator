// SPDX-License-Identifier: AGPL-3.0-only
use std::{collections::HashMap, io, path::Path};

const REGISTRY: &str = include_str!("../../../assets/protocol/opcodes.115.02.tsv");

pub struct OpcodeMap {
    inbound: HashMap<u16, u16>,
    outbound: HashMap<u16, u16>,
}

impl OpcodeMap {
    pub fn load(path: Option<&Path>) -> io::Result<Self> {
        let overlay = path.map(std::fs::read_to_string).transpose()?;
        Self::from_overlay(overlay.as_deref().unwrap_or_default())
    }

    fn from_overlay(overlay: &str) -> io::Result<Self> {
        let built_in: HashMap<_, _> = REGISTRY
            .lines()
            .skip(1)
            .map(|row| {
                let mut fields = row.split('\t');
                let code: u16 = fields.next().unwrap().parse().unwrap();
                (fields.next().unwrap(), code)
            })
            .collect();
        let mut active = built_in.clone();
        for line in overlay.lines() {
            let line = line.split('#').next().unwrap().trim();
            if line.starts_with("//") {
                continue;
            }
            let mut fields = line
                .split(|c: char| c == '=' || c.is_whitespace())
                .filter(|field| !field.is_empty());
            if let (Some(name), Some(code)) = (fields.next(), fields.next())
                && let Ok(code) = code.parse::<u16>()
            {
                active.insert(name, code);
            }
        }
        let mut names = HashMap::new();
        let mut inbound = HashMap::new();
        let mut outbound = HashMap::new();
        for (name, code) in active {
            if let Some(other) = names.insert(code, name) {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    format!("Opcode {code} is assigned to both {name} and {other}"),
                ));
            }
            if let Some(&canonical) = built_in.get(name) {
                inbound.insert(code, canonical);
                outbound.insert(canonical, code);
            }
        }
        Ok(Self { inbound, outbound })
    }

    pub fn incoming(&self, code: u16) -> Option<u16> {
        self.inbound.get(&code).copied()
    }

    pub fn outgoing(&self, code: u16) -> Option<u16> {
        self.outbound.get(&code).copied()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::opcode::{C_CHECK_VERSION, S_CHECK_VERSION};

    #[test]
    fn can_swap_two_codes_and_reports_collisions() {
        let map = OpcodeMap::from_overlay(&format!(
            "C_CHECK_VERSION = {S_CHECK_VERSION} # override\nS_CHECK_VERSION {C_CHECK_VERSION}"
        ))
        .unwrap();
        assert_eq!(map.incoming(S_CHECK_VERSION), Some(C_CHECK_VERSION));
        assert_eq!(map.outgoing(S_CHECK_VERSION), Some(C_CHECK_VERSION));
        assert!(OpcodeMap::from_overlay(&format!("C_CHECK_VERSION {S_CHECK_VERSION}")).is_err());
    }
}
