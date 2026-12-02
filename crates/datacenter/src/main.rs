// SPDX-License-Identifier: AGPL-3.0-only
use std::{collections::BTreeSet, env, fs, io};
use tera_datacenter::{Document, GF_IV, GF_KEY, unpack};
fn main() -> io::Result<()> {
    let path = env::args_os()
        .nth(1)
        .or_else(|| env::var_os("TERA_DATACENTER_PATH"))
        .ok_or_else(|| {
            io::Error::new(
                io::ErrorKind::InvalidInput,
                "expected a DataCenter file path",
            )
        })?;
    let document = Document::parse(unpack(fs::read(path)?, &GF_KEY, &GF_IV)?)?;
    let sheets = document
        .children(document.root()?)?
        .map(|e| document.name(e))
        .collect::<io::Result<BTreeSet<_>>>()?;
    println!(
        "Revision {}, {} sheet names",
        document.version,
        sheets.len()
    );
    for name in sheets {
        println!("{name}");
    }
    Ok(())
}
