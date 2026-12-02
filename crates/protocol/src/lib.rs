// SPDX-License-Identifier: AGPL-3.0-only
use std::io::{self, ErrorKind};
mod map;
pub use map::OpcodeMap;
include!(concat!(env!("OUT_DIR"), "/opcode.rs"));
pub mod wire;
#[allow(non_camel_case_types, non_snake_case, unused_variables, clippy::all)]
pub mod packets {
    use super::{invalid, opcode, wire::*};
    use std::io;
    include!(concat!(env!("OUT_DIR"), "/packets.rs"));
    #[cfg(test)]
    fn check<P: Packet + Default>(bytes: &[u8], default: bool) {
        let value = P::decode(bytes).unwrap();
        assert_eq!(value.encode().unwrap(), bytes, "opcode {}", P::OPCODE);
        if default {
            assert_eq!(
                P::default().encode().unwrap(),
                bytes,
                "opcode {}",
                P::OPCODE
            );
        }
    }
    #[test]
    fn csharp_schema_vectors() {
        // Each C# packet contributes its default and populated encoding in opcode order.
        for (i, line) in include_str!("../tests/schema-vectors.hex")
            .lines()
            .enumerate()
        {
            let bytes = (0..line.len())
                .step_by(2)
                .map(|p| u8::from_str_radix(&line[p..p + 2], 16).unwrap())
                .collect::<Vec<_>>();
            check_fixture(&bytes, i % 2 == 0);
        }
    }
}

pub fn frame(opcode: u16, payload: &[u8]) -> io::Result<Vec<u8>> {
    let len = u16::try_from(payload.len().saturating_add(4))
        .map_err(|_| io::Error::new(ErrorKind::InvalidInput, "frame too long"))?;
    let mut result = Vec::with_capacity(len.into());
    result.extend(len.to_le_bytes());
    result.extend(opcode.to_le_bytes());
    result.extend(payload);
    Ok(result)
}
pub fn invalid() -> io::Error {
    io::Error::new(ErrorKind::InvalidData, "invalid packet layout")
}
pub fn field_u16(bytes: &[u8], pos: usize) -> io::Result<u16> {
    let field = bytes
        .get(pos..)
        .and_then(|b| b.get(..2))
        .ok_or_else(invalid)?;
    Ok(u16::from_le_bytes(field.try_into().unwrap()))
}
pub fn account(bytes: &[u8]) -> io::Result<String> {
    let offset = usize::from(field_u16(bytes, 4)?);
    let ticket = usize::from(field_u16(bytes, 6)?);
    let length = usize::from(field_u16(bytes, 8)?);
    bytes.get(ticket..ticket + length).ok_or_else(invalid)?;
    let mut name = Vec::new();
    for pair in bytes.get(offset..).ok_or_else(invalid)?.chunks_exact(2) {
        let word = u16::from_le_bytes(pair.try_into().unwrap());
        if word == 0 {
            return String::from_utf16(&name).map_err(|_| invalid());
        }
        name.push(word);
    }
    Err(invalid())
}
pub fn versions(bytes: &[u8]) -> io::Result<()> {
    let count = field_u16(bytes, 4)?;
    let mut next = usize::from(field_u16(bytes, 6)?);
    for _ in 0..count {
        if next < 8 || field_u16(bytes, next)? as usize != next {
            return Err(invalid());
        }
        bytes.get(next..next + 12).ok_or_else(invalid)?;
        let link = usize::from(field_u16(bytes, next + 2)?);
        if link != 0 && link < next + 12 {
            return Err(invalid());
        }
        next = link;
    }
    if next != 0 {
        return Err(invalid());
    }
    Ok(())
}
