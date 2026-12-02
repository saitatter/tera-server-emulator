// SPDX-License-Identifier: AGPL-3.0-only
use std::{env, fmt::Write, fs, path::PathBuf};
mod schema;

fn main() {
    let manifest = PathBuf::from(env::var_os("CARGO_MANIFEST_DIR").unwrap());
    let root = manifest.parent().unwrap().parent().unwrap();
    let target = PathBuf::from(env::var_os("OUT_DIR").unwrap());
    schema::generate(&root.join("schemas"), &target);
    let path = root.join("assets/protocol/opcodes.115.02.tsv");
    println!("cargo:rerun-if-changed={}", path.display());
    let mut constants = String::from("#[allow(non_upper_case_globals)]\npub mod opcode {\n");
    for line in fs::read_to_string(path).unwrap().lines().skip(1) {
        let fields: Vec<_> = line.split('\t').collect();
        let code: u16 = fields[0].parse().unwrap();
        writeln!(constants, "pub const {}: u16 = {code};", fields[1]).unwrap();
    }
    constants.push('}');
    fs::write(target.join("opcode.rs"), constants).unwrap();
}
