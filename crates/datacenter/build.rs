// SPDX-License-Identifier: AGPL-3.0-only

use std::{fs, io, path::Path};

use sha2::{Digest, Sha256};

fn fingerprint(path: &Path, digest: &mut Sha256) -> io::Result<()> {
    if path.is_dir() {
        let mut files = fs::read_dir(path)?
            .map(|entry| entry.map(|entry| entry.path()))
            .collect::<io::Result<Vec<_>>>()?;
        files.sort();
        for file in files {
            fingerprint(&file, digest)?;
        }
    } else {
        let text = fs::read_to_string(path)?;
        let bytes = text.replace("\r\n", "\n");
        digest.update((bytes.len() as u64).to_le_bytes());
        digest.update(bytes);
    }
    Ok(())
}

fn main() -> io::Result<()> {
    let mut digest = Sha256::new();
    for path in ["src", "Cargo.toml", "build.rs", "../../Cargo.lock"] {
        println!("cargo:rerun-if-changed={path}");
        fingerprint(Path::new(path), &mut digest)?;
    }
    println!(
        "cargo:rustc-env=TERA_CATALOG_GENERATOR={:x}",
        digest.finalize()
    );
    Ok(())
}
