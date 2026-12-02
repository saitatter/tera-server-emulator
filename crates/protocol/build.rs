// SPDX-License-Identifier: AGPL-3.0-only
use std::{env, fmt::Write, fs, path::PathBuf};
mod schema;

fn main() {
    schema::generate(&PathBuf::from(env::var_os("OUT_DIR").unwrap()));
    let path = "../../assets/protocol/opcodes.115.02.tsv";
    println!("cargo:rerun-if-changed={path}");
    let mut constants = String::from("#[allow(non_upper_case_globals)]\npub mod opcode {\n");
    for line in fs::read_to_string(path).unwrap().lines().skip(1) {
        let fields: Vec<_> = line.split('\t').collect();
        let code: u16 = fields[0].parse().unwrap();
        writeln!(constants, "pub const {}: u16 = {code};", fields[1]).unwrap();
    }
    constants.push('}');
    fs::write(
        PathBuf::from(env::var_os("OUT_DIR").unwrap()).join("opcode.rs"),
        constants,
    )
    .unwrap();
}
