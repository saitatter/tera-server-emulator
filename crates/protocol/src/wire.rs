// SPDX-License-Identifier: AGPL-3.0-only
use crate::{field_u16, invalid};
use std::io;

pub trait Record: Sized {
    fn write(&self, out: &mut Vec<u8>) -> io::Result<()>;
    fn read(bytes: &[u8], pos: &mut usize) -> io::Result<Self>;
}
pub trait Packet: Record {
    const OPCODE: u16;
    fn encode(&self) -> io::Result<Vec<u8>> {
        let mut out = vec![0, 0];
        out.extend(Self::OPCODE.to_le_bytes());
        self.write(&mut out)?;
        patch(&mut out, 0)?;
        Ok(out)
    }
    fn decode(bytes: &[u8]) -> io::Result<Self> {
        if usize::from(field_u16(bytes, 0)?) != bytes.len() || field_u16(bytes, 2)? != Self::OPCODE
        {
            return Err(invalid());
        }
        Self::read(bytes, &mut 4)
    }
}
pub(crate) fn patch(out: &mut [u8], pos: usize) -> io::Result<()> {
    let count = u16::try_from(out.len()).map_err(|_| invalid())?;
    out[pos..pos + 2].copy_from_slice(&count.to_le_bytes());
    Ok(())
}
pub(crate) fn take<'a>(bytes: &'a [u8], pos: &mut usize, len: usize) -> io::Result<&'a [u8]> {
    let end = pos.checked_add(len).ok_or_else(invalid)?;
    let value = bytes.get(*pos..end).ok_or_else(invalid)?;
    *pos = end;
    Ok(value)
}
macro_rules! numbers { ($($t:ty),*)=>{$(impl Record for $t{
    fn write(&self,out:&mut Vec<u8>)->io::Result<()>{out.extend(self.to_le_bytes());Ok(())}
    fn read(bytes:&[u8],pos:&mut usize)->io::Result<Self>{
        Ok(Self::from_le_bytes(take(bytes,pos,size_of::<Self>())?.try_into().unwrap()))
    }
})*};}
numbers!(u8, i16, u16, i32, u32, i64, u64, f32);
impl Record for bool {
    fn write(&self, out: &mut Vec<u8>) -> io::Result<()> {
        u8::from(*self).write(out)
    }
    fn read(bytes: &[u8], pos: &mut usize) -> io::Result<Self> {
        Ok(u8::read(bytes, pos)? != 0)
    }
}
pub(crate) fn text(bytes: &[u8], offset: u16) -> io::Result<String> {
    if offset == 0 {
        return Ok(String::new());
    }
    let mut pos = usize::from(offset);
    let mut words = Vec::new();
    loop {
        let word = u16::read(bytes, &mut pos)?;
        if word == 0 {
            break;
        }
        words.push(word);
    }
    String::from_utf16(&words).map_err(|_| invalid())
}
pub(crate) fn write_list<T: Record>(
    out: &mut Vec<u8>,
    mut link: usize,
    rows: &[T],
) -> io::Result<()> {
    for row in rows {
        patch(out, link)?;
        let here = u16::try_from(out.len()).map_err(|_| invalid())?;
        here.write(out)?;
        link = out.len();
        0u16.write(out)?;
        row.write(out)?;
    }
    Ok(())
}
pub(crate) fn read_list<T: Record>(bytes: &[u8], pos: &mut usize) -> io::Result<Vec<T>> {
    let count = u16::read(bytes, pos)?;
    let mut next = usize::from(u16::read(bytes, pos)?);
    let mut rows = Vec::new();
    for _ in 0..count {
        let start = next;
        if start < 4 || usize::from(u16::read(bytes, &mut next)?) != start {
            return Err(invalid());
        }
        let link = usize::from(u16::read(bytes, &mut next)?);
        if link != 0 && link <= start {
            return Err(invalid());
        }
        rows.push(T::read(bytes, &mut next)?);
        next = link;
    }
    if next != 0 {
        return Err(invalid());
    }
    Ok(rows)
}
