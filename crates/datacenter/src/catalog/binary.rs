// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    fs::{self, File},
    io::{self, BufReader, BufWriter, Write},
    path::{Path, PathBuf},
};

use rayon::prelude::*;
use serde::de::DeserializeOwned;
use serde_json::Value;

use super::{FORMAT_VERSION, integrity};

const MANIFEST: &str = "catalog_manifest.mpk";
pub(super) const VERSION: u32 = 1;

pub(super) fn path(directory: &Path, file: &str, packed: bool) -> PathBuf {
    let path = directory.join(file);
    if packed && path.extension().is_some_and(|ext| ext == "json") {
        path.with_extension("mpk")
    } else {
        path
    }
}

pub(super) fn is_packed(directory: &Path) -> io::Result<bool> {
    directory.join(MANIFEST).try_exists()
}

pub(crate) fn read<T: DeserializeOwned>(source: &Path) -> io::Result<T> {
    let directory = source.parent().unwrap_or_else(|| Path::new(""));
    let file = source
        .file_name()
        .and_then(|name| name.to_str())
        .ok_or_else(|| integrity::invalid("Invalid catalog table name"))?;
    let packed = is_packed(directory)?;
    let actual = path(directory, file, packed);
    let input = BufReader::new(File::open(&actual)?);
    let error = |message: &dyn std::fmt::Display| {
        integrity::invalid(format!("{}: {message}", actual.display()))
    };
    if packed {
        let mut input = input;
        // The intermediate data model preserves JSON's numeric map keys and null defaults.
        let value: Value = rmp_serde::from_read(&mut input).map_err(|err| error(&err))?;
        if !io::BufRead::fill_buf(&mut input)?.is_empty() {
            return Err(error(&"trailing bytes in MessagePack table"));
        }
        serde_json::from_value(value).map_err(|err| error(&err))
    } else {
        serde_json::from_reader(input).map_err(|err| error(&err))
    }
}

fn write(path: &Path, value: &impl serde::Serialize) -> io::Result<()> {
    let mut output = BufWriter::new(File::create_new(path)?);
    rmp_serde::encode::write_named(&mut output, value).map_err(io::Error::other)?;
    output.flush()
}

/// Converts a verified catalog into a directory of independently readable MessagePack tables.
/// Returns the number of tables reused from a previous packed catalog.
pub fn pack(input: &Path, output: &Path, previous: Option<&Path>) -> io::Result<usize> {
    super::pool(None)?.install(|| pack_tables(input, output, previous))
}

pub(super) fn pack_tables(
    input: &Path,
    output: &Path,
    previous: Option<&Path>,
) -> io::Result<usize> {
    let mut manifest = integrity::read_manifest(input)?;
    if manifest.catalog_format_version != FORMAT_VERSION {
        return Err(integrity::invalid("Packing requires a checksummed catalog"));
    }
    super::references::inspect(input, &manifest)?;
    let packed = is_packed(input)?;
    let previous = previous
        .map(|directory| integrity::read_manifest(directory).map(|manifest| (directory, manifest)))
        .transpose()?;
    let previous = previous
        .as_ref()
        .filter(|(_, manifest)| manifest.packer.as_deref() == Some(super::GENERATOR));
    fs::create_dir(output)?;
    let reuse_count = integrity::TABLE_FILES
        .par_iter()
        .map(|&name| {
            let destination = path(output, name, true);
            if !packed
                && let Some((directory, old)) = previous
                && old.packed_from.get(name) == manifest.files.get(name)
            {
                fs::copy(path(directory, name, true), destination)?;
                return Ok::<_, io::Error>(1);
            }
            let source = path(input, name, packed);
            if name.ends_with(".tsv") || packed {
                fs::copy(source, destination)?;
            } else {
                write(&destination, &read::<Value>(&source)?)?;
            }
            Ok(0)
        })
        .try_reduce(|| 0, |left, right| Ok(left + right))?;
    if !packed {
        manifest.packed_from = manifest.files;
        manifest.packer = Some(super::GENERATOR.to_owned());
        manifest.binary_format_version = Some(VERSION);
    }
    manifest.files = integrity::file_inventory(output, true)?;
    write(&output.join(MANIFEST), &manifest)?;
    Ok(reuse_count)
}
