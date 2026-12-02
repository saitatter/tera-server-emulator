// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    fs, io,
    path::{Path, PathBuf},
};

use serde::Deserialize;

use crate::{Document, GF_IV, GF_KEY, pack, unpack};

#[derive(Clone, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct StringPatch {
    #[serde(alias = "find")]
    pub find: String,
    #[serde(alias = "replace")]
    pub replace: String,
}

#[derive(Deserialize)]
struct PatchFile {
    #[serde(rename = "Patches", alias = "patches", default)]
    patches: Vec<StringPatch>,
}

pub fn load_patches(path: &Path) -> io::Result<Vec<StringPatch>> {
    let raw = fs::read_to_string(path)?;
    if let Ok(list) = serde_json::from_str::<Vec<StringPatch>>(&raw) {
        return Ok(list);
    }
    let wrapper: PatchFile = serde_json::from_str(&raw)
        .map_err(|error| io::Error::new(io::ErrorKind::InvalidData, error))?;
    Ok(wrapper.patches)
}

fn encode_utf16le(text: &str) -> Vec<u8> {
    text.encode_utf16().flat_map(u16::to_le_bytes).collect()
}

pub fn find_utf16le(raw: &[u8], needle: &str) -> Vec<usize> {
    let pattern = encode_utf16le(needle);
    if pattern.is_empty() || pattern.len() > raw.len() {
        return Vec::new();
    }
    let mut offsets = Vec::new();
    let mut pos = 0;
    while pos + pattern.len() <= raw.len() {
        if &raw[pos..pos + pattern.len()] == pattern.as_slice() {
            offsets.push(pos);
            pos += pattern.len();
        } else {
            pos += 2;
        }
    }
    offsets
}

pub fn patch_utf16le_in_place(raw: &mut [u8], find: &str, replace: &str) -> io::Result<usize> {
    let needle = encode_utf16le(find);
    let replacement = encode_utf16le(replace);
    if needle.is_empty() {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "patch search string cannot be empty",
        ));
    }
    if replacement.len() > needle.len() {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            format!(
                "replacement ({} UTF-16LE bytes) exceeds original ({} bytes)",
                replacement.len(),
                needle.len()
            ),
        ));
    }
    let offsets = find_utf16le(raw, find);
    for &offset in &offsets {
        raw[offset..offset + replacement.len()].copy_from_slice(&replacement);
        raw[offset + replacement.len()..offset + needle.len()].fill(0);
    }
    Ok(offsets.len())
}

pub fn backup_path(datacenter: &Path) -> PathBuf {
    let mut os = datacenter.as_os_str().to_os_string();
    os.push(".orig.bak");
    PathBuf::from(os)
}

pub fn patch_file(datacenter: &Path, patches: &[StringPatch]) -> io::Result<usize> {
    let backup = backup_path(datacenter);
    if !backup.exists() {
        fs::copy(datacenter, &backup)?;
    }
    let encrypted = fs::read(datacenter)?;
    let mut raw = unpack(encrypted, &GF_KEY, &GF_IV)?;
    let mut total = 0;
    for patch in patches {
        total += patch_utf16le_in_place(&mut raw, &patch.find, &patch.replace)?;
    }
    // Structural parse verification before writing back to disk.
    let _ = Document::parse(raw.clone())?;
    let repacked = pack(&raw, &GF_KEY, &GF_IV)?;
    let tmp = datacenter.with_extension("dat.tmp");
    fs::write(&tmp, repacked)?;
    fs::rename(tmp, datacenter)?;
    Ok(total)
}

pub fn restore_file(datacenter: &Path) -> io::Result<()> {
    let backup = backup_path(datacenter);
    if !backup.is_file() {
        return Err(io::Error::new(
            io::ErrorKind::NotFound,
            format!("Backup not found: {}", backup.display()),
        ));
    }
    fs::copy(&backup, datacenter)?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn utf16le_in_place_patch_replaces_and_nul_pads() {
        let mut buf = encode_utf16le("Hello Riding Skill World!");
        assert_eq!(find_utf16le(&buf, "Riding Skill"), vec![12]);
        let count = patch_utf16le_in_place(&mut buf, "Riding Skill", "Mount").unwrap();
        assert_eq!(count, 1);
        assert_eq!(find_utf16le(&buf, "Mount"), vec![12]);
        assert!(find_utf16le(&buf, "Riding Skill").is_empty());
        assert!(patch_utf16le_in_place(&mut buf, "Hello", "TooLongReplacement").is_err());
    }
}
