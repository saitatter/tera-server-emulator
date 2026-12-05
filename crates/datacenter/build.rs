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
    embed_world_tables()
}

/// Lists every `assets/world/*.tsv` for `include_str!`, so new child tables need no code change.
fn embed_world_tables() -> io::Result<()> {
    let directory = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../assets/world");
    println!("cargo:rerun-if-changed={}", directory.display());
    let mut names: Vec<String> = fs::read_dir(&directory)?
        .filter_map(|entry| {
            let path = entry.ok()?.path();
            (path.extension()? == "tsv").then(|| path.file_stem()?.to_str().map(str::to_owned))?
        })
        .collect();
    names.sort();
    let mut code = String::from("&[\n");
    for name in names {
        let path = directory.join(format!("{name}.tsv"));
        println!("cargo:rerun-if-changed={}", path.display());
        code.push_str(&format!(
            "    ({name:?}, include_str!({:?})),\n",
            path.canonicalize()?
        ));
    }
    code.push(']');
    let out = std::env::var_os("OUT_DIR").expect("OUT_DIR");
    fs::write(Path::new(&out).join("world_tables.rs"), code)
}
