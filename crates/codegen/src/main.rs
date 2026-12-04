// SPDX-License-Identifier: AGPL-3.0-only

//! Repository code generation for the Rust implementation.
//!
//! `tera-codegen progress` writes the per-system protocol progress into `README.md` and
//! `docs/OPCODE_REGISTRY.md`. `--check` exits with an error when either file is stale.

mod datasheets;
mod schema;
mod systems;

use std::{
    collections::{BTreeMap, BTreeSet},
    fmt::Write,
    fs, io,
    path::{Path, PathBuf},
    process::ExitCode,
};

use schema::{FieldCount, Schemas};

const START: &str = "<!-- PROGRESS:START -->";
const END: &str = "<!-- PROGRESS:END -->";

struct Opcode {
    id: u16,
    name: String,
    request: bool,
    system: &'static str,
}

struct Row<'a> {
    opcode: &'a Opcode,
    implemented: bool,
    fields: Option<FieldCount>,
}

#[derive(Default)]
struct Totals {
    total: usize,
    implemented: usize,
    known: usize,
    fields: usize,
}

impl Totals {
    fn add(&mut self, row: &Row) {
        self.total += 1;
        if row.implemented {
            self.implemented += 1;
            if let Some(fields) = &row.fields {
                self.known += fields.known;
                self.fields += fields.total;
            }
        }
    }

    fn opcode_share(&self) -> f64 {
        ratio(self.implemented, self.total)
    }

    fn field_share(&self) -> f64 {
        ratio(self.known, self.fields)
    }

    fn overall(&self) -> f64 {
        self.opcode_share() * self.field_share()
    }
}

fn ratio(part: usize, whole: usize) -> f64 {
    if whole == 0 {
        1.0
    } else {
        part as f64 / whole as f64
    }
}

fn percent(share: f64) -> usize {
    (share * 100.0).floor() as usize
}

fn bar(share: f64) -> String {
    let filled = (share * 20.0).floor() as usize;
    format!("`{}{}`", "█".repeat(filled), "░".repeat(20 - filled))
}

fn main() -> ExitCode {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let root = std::env::var_os("CARGO_MANIFEST_DIR")
        .map(|dir| PathBuf::from(dir).join("../.."))
        .unwrap_or_else(|| PathBuf::from("."));
    let result = match args.first().map(String::as_str) {
        Some("progress") => progress(&root, args.iter().any(|arg| arg == "--check")),
        Some("datasheets") => {
            let input = args
                .iter()
                .position(|arg| arg == "--input")
                .and_then(|index| args.get(index + 1))
                .map(PathBuf::from)
                .or_else(|| std::env::var_os("TERA_DATASHEETS_PATH").map(PathBuf::from));
            match input {
                Some(input) => {
                    datasheets::run(&root, &input, args.iter().any(|arg| arg == "--check"))
                }
                None => {
                    eprintln!(
                        "usage: tera-codegen datasheets --input <Datasheet directory> [--check]"
                    );
                    return ExitCode::from(2);
                }
            }
        }
        _ => {
            eprintln!(
                "usage: tera-codegen progress [--check] | datasheets --input <dir> [--check]"
            );
            return ExitCode::from(2);
        }
    };
    match result {
        Ok(true) => ExitCode::SUCCESS,
        Ok(false) => ExitCode::FAILURE,
        Err(error) => {
            eprintln!("tera-codegen: {error}");
            ExitCode::FAILURE
        }
    }
}

fn load_opcodes(path: &Path) -> io::Result<Vec<Opcode>> {
    let mut opcodes = Vec::new();
    for line in fs::read_to_string(path)?.lines().skip(1) {
        let fields: Vec<&str> = line.trim().split('\t').collect();
        if fields.len() < 3 || line.starts_with('#') {
            continue;
        }
        let Ok(id) = fields[0].parse() else { continue };
        opcodes.push(Opcode {
            id,
            name: fields[1].to_owned(),
            request: fields[2] == "C2S",
            system: systems::classify(fields[1]),
        });
    }
    Ok(opcodes)
}

/// Request routes registered in the Rust dispatcher (`C_NAME => Type => Handler,`).
fn rust_routes(path: &Path) -> io::Result<BTreeSet<String>> {
    Ok(fs::read_to_string(path)?
        .lines()
        .filter_map(|line| {
            let parts: Vec<&str> = line.trim().trim_end_matches(',').split(" => ").collect();
            (parts.len() == 3 && parts[0].starts_with("C_")).then(|| parts[0].to_owned())
        })
        .collect())
}

/// Server-to-client packets the Rust server constructs outside its tests.
fn rust_replies(directory: &Path, replies: &mut BTreeSet<String>) -> io::Result<()> {
    for entry in fs::read_dir(directory)? {
        let path = entry?.path();
        let name = path
            .file_name()
            .and_then(|name| name.to_str())
            .unwrap_or("");
        if path.is_dir() {
            if name != "tests" {
                rust_replies(&path, replies)?;
            }
            continue;
        }
        if name == "tests.rs" || path.extension().is_none_or(|ext| ext != "rs") {
            continue;
        }
        let source = fs::read_to_string(&path)?;
        let source = source
            .find("#[cfg(test)]\nmod")
            .or_else(|| source.find("#[cfg(test)]\r\nmod"))
            .map_or(source.as_str(), |end| &source[..end]);
        let bytes = source.as_bytes();
        let mut index = 0;
        while let Some(offset) = source[index..].find("S_") {
            let start = index + offset;
            index = start + 2;
            if start > 0 && (bytes[start - 1].is_ascii_alphanumeric() || bytes[start - 1] == b'_') {
                continue;
            }
            let end = start
                + source[start..]
                    .find(|c: char| !(c.is_ascii_uppercase() || c.is_ascii_digit() || c == '_'))
                    .unwrap_or(source.len() - start);
            let packet = &source[start..end];
            let rest = source[end..].trim_start();
            let preceded = source[..start].ends_with("opcode::");
            if preceded || rest.starts_with('{') || rest.starts_with("::default(") {
                replies.insert(packet.to_owned());
            }
        }
    }
    Ok(())
}

fn progress(root: &Path, check: bool) -> io::Result<bool> {
    let opcodes = load_opcodes(&root.join("assets/protocol/opcodes.115.02.tsv"))?;
    let schemas = Schemas::load(&root.join("schemas"))?;
    let server = root.join("crates/server/src");
    let routes = rust_routes(&server.join("handlers.rs"))?;
    let mut replies = BTreeSet::new();
    rust_replies(&server, &mut replies)?;

    let known: BTreeSet<&str> = opcodes.iter().map(|o| o.name.as_str()).collect();
    if let Some(route) = routes.iter().find(|route| !known.contains(route.as_str())) {
        return Err(io::Error::other(format!(
            "route {route} is not in the opcode map"
        )));
    }
    let rows: Vec<Row> = opcodes
        .iter()
        .map(|opcode| Row {
            opcode,
            implemented: if opcode.request {
                routes.contains(&opcode.name)
            } else {
                replies.contains(&opcode.name)
            },
            fields: schemas.count(&opcode.name),
        })
        .collect();

    let summary = summary(&rows);
    let registry = registry(&rows, &summary);
    let readme_path = root.join("README.md");
    let readme = fs::read_to_string(&readme_path)?;
    let updated_readme = replace_block(&readme, &summary)?;
    let registry_path = root.join("docs/OPCODE_REGISTRY.md");
    let current_registry = fs::read_to_string(&registry_path).unwrap_or_default();

    let stale = normalize(&readme) != normalize(&updated_readme)
        || normalize(&current_registry) != normalize(&registry);
    if check {
        if stale {
            eprintln!(
                "README.md or docs/OPCODE_REGISTRY.md is stale; run `cargo run -p tera-codegen -- progress`."
            );
        }
        return Ok(!stale);
    }
    if stale {
        fs::write(&readme_path, with_newlines(&updated_readme, &readme))?;
        fs::write(&registry_path, &registry)?;
    }
    let implemented = rows.iter().filter(|row| row.implemented).count();
    println!(
        "[progress] {implemented} implemented opcodes ({} requests, {} replies)",
        routes.len(),
        implemented - routes.len()
    );
    Ok(true)
}

fn normalize(text: &str) -> String {
    text.replace("\r\n", "\n")
}

fn with_newlines(text: &str, original: &str) -> String {
    let text = normalize(text);
    if original.contains("\r\n") {
        text.replace('\n', "\r\n")
    } else {
        text
    }
}

fn replace_block(readme: &str, block: &str) -> io::Result<String> {
    let text = normalize(readme);
    let (Some(start), Some(end)) = (text.find(START), text.find(END)) else {
        return Err(io::Error::other("README.md has no progress markers"));
    };
    Ok(format!(
        "{}{START}\n{block}{END}{}",
        &text[..start],
        &text[end + END.len()..]
    ))
}

fn systems<'a>(rows: &'a [Row<'a>]) -> BTreeMap<&'static str, Vec<&'a Row<'a>>> {
    let mut systems: BTreeMap<&str, Vec<&Row>> = BTreeMap::new();
    for row in rows {
        systems.entry(row.opcode.system).or_default().push(row);
    }
    systems
}

fn summary(rows: &[Row]) -> String {
    let systems = systems(rows);
    let mut table: Vec<(&str, Totals)> = systems
        .iter()
        .filter(|(system, _)| **system != systems::OUT_OF_SCOPE)
        .map(|(system, rows)| {
            let mut totals = Totals::default();
            rows.iter().for_each(|row| totals.add(row));
            (*system, totals)
        })
        .collect();
    table.sort_by(|a, b| {
        b.1.overall()
            .total_cmp(&a.1.overall())
            .then_with(|| a.0.cmp(b.0))
    });
    let mut total = Totals::default();
    for (_, totals) in &table {
        total.total += totals.total;
        total.implemented += totals.implemented;
        total.known += totals.known;
        total.fields += totals.fields;
    }
    let excluded = systems.get(systems::OUT_OF_SCOPE).map_or(0, Vec::len);

    let mut out = String::new();
    out.push_str(
        "_Generated by `cargo run -p tera-codegen -- progress`; do not edit by hand._\n\n",
    );
    let _ = writeln!(
        out,
        "**Opcodes** counts the GF `115.02` x64 opcodes of each system that the Rust server implements: a request with a registered route or a reply the server constructs. **Missing** is the number of remaining opcodes in that system. **Fields** is the share of fields in implemented packets with a recovered meaning; `Unk*` fields and `pad<N>` gaps in `schemas/*.prot` count as unknown, and implemented packets without a shared schema are left out. **Overall** = opcodes × fields. Out of scope (excluded): {excluded} {}.\n",
        systems::OUT_OF_SCOPE
    );
    out.push_str(
        "| System | Opcodes | Missing | Fields | Overall |\n| :--- | ---: | ---: | ---: | :--- |\n",
    );
    let row = |out: &mut String, name: &str, totals: &Totals| {
        let _ = writeln!(
            out,
            "| {name} | {}/{} ({}%) | {} | {}/{} ({}%) | {} {}% |",
            totals.implemented,
            totals.total,
            percent(totals.opcode_share()),
            totals.total - totals.implemented,
            totals.known,
            totals.fields,
            percent(totals.field_share()),
            bar(totals.overall()),
            percent(totals.overall()),
        );
    };
    for (name, totals) in &table {
        row(&mut out, name, totals);
    }
    row(&mut out, "**Total**", &total);
    out.push_str("\nOpcode coverage measures Rust source, not gameplay fidelity. Desktop verification is tracked in [Status](docs/STATUS.md) and the [Roadmap](ROADMAP.md). Every unknown field and every missing opcode is listed in the [opcode registry](docs/OPCODE_REGISTRY.md).\n\n");

    out.push_str(&gm_summary());

    let mut details = String::new();
    let mut count = 0;
    for (system, rows) in &systems {
        let mut names: Vec<String> = rows
            .iter()
            .filter(|row| row.implemented)
            .filter_map(|row| {
                let fields = row.fields.as_ref()?;
                (fields.known < fields.total)
                    .then(|| format!("`{}` ({})", row.opcode.name, fields.total - fields.known))
            })
            .collect();
        if names.is_empty() {
            continue;
        }
        names.sort();
        count += names.len();
        let _ = writeln!(
            details,
            "**{system}** ({})\n\n{}\n",
            names.len(),
            names.join(", ")
        );
    }
    let _ = writeln!(
        out,
        "<details><summary>Implemented packets that still contain unknown fields ({count})</summary>\n\n{details}</details>\n"
    );
    out
}

/// GM command coverage against the historical server's console, by category.
fn gm_summary() -> String {
    use tera_assets::gm::{self, Source};
    let mut out = String::from(
        "### GM commands\n\n**Commands** counts the keywords of the historical server's GM console (`assets/gm/commands.tsv`) that the Rust server runs, through in-game chat (`!command`) or the launcher bridge. Out of scope (excluded): ",
    );
    let historical = || {
        gm::commands()
            .iter()
            .filter(|command| command.source == Source::Historical)
    };
    let excluded = historical().filter(|command| !command.in_scope).count();
    let extras: Vec<String> = gm::commands()
        .iter()
        .filter(|command| command.source == Source::Emulator)
        .map(|command| format!("`!{}`", command.name))
        .collect();
    let _ = writeln!(
        out,
        "{excluded} diagnostics, anti-cheat and billing commands. Emulator additions (not counted): {}.\n",
        extras.join(", ")
    );
    out.push_str("| Category | Commands | Missing | Coverage |\n| :--- | ---: | ---: | :--- |\n");
    let mut rows: Vec<(&str, usize, usize)> = gm::categories()
        .iter()
        .map(|category| {
            let commands: Vec<_> = historical()
                .filter(|command| command.in_scope && command.category == category.id)
                .collect();
            let done = commands
                .iter()
                .filter(|command| gm::IMPLEMENTED.contains(&command.name))
                .count();
            (category.title, done, commands.len())
        })
        .filter(|(_, _, total)| *total > 0)
        .collect();
    rows.sort_by(|a, b| {
        ratio(b.1, b.2)
            .total_cmp(&ratio(a.1, a.2))
            .then_with(|| a.0.cmp(b.0))
    });
    let line = |out: &mut String, name: &str, done: usize, total: usize| {
        let share = ratio(done, total);
        let _ = writeln!(
            out,
            "| {name} | {done}/{total} ({}%) | {} | {} {}% |",
            percent(share),
            total - done,
            bar(share),
            percent(share)
        );
    };
    let (mut done, mut total) = (0, 0);
    for (name, category_done, category_total) in &rows {
        line(&mut out, name, *category_done, *category_total);
        done += category_done;
        total += category_total;
    }
    line(&mut out, "**Total**", done, total);
    out.push('\n');
    out
}

fn registry(rows: &[Row], summary: &str) -> String {
    let mut out = String::from("# GF 115.02 Opcode Registry\n\n");
    out.push_str(
        &summary
            .replace("](docs/STATUS.md)", "](STATUS.md)")
            .replace("](ROADMAP.md)", "](../ROADMAP.md)")
            .replace("](docs/OPCODE_REGISTRY.md)", "](#opcodes-by-system)"),
    );
    out.push_str(
        "## Unknown fields\n\n| Packet | System | Unknown fields |\n| :--- | :--- | :--- |\n",
    );
    let mut sorted: Vec<&Row> = rows.iter().collect();
    sorted
        .sort_by(|a, b| (a.opcode.system, &a.opcode.name).cmp(&(b.opcode.system, &b.opcode.name)));
    for row in sorted.iter().filter(|row| row.implemented) {
        if let Some(fields) = &row.fields
            && !fields.unknown.is_empty()
        {
            let _ = writeln!(
                out,
                "| `{}` | {} | {} |",
                row.opcode.name,
                row.opcode.system,
                fields
                    .unknown
                    .iter()
                    .map(|field| format!("`{field}`"))
                    .collect::<Vec<_>>()
                    .join(", ")
            );
        }
    }
    out.push_str("\n## Opcodes by system\n\nStatus is **Implemented** for a registered request route or a constructed reply. Fields shows recovered/total fields from the shared schema, or `—` without one.\n");
    let mut current = "";
    for row in sorted {
        if row.opcode.system != current {
            current = row.opcode.system;
            let _ = writeln!(
                out,
                "\n### {current}\n\n| Opcode | Name | Direction | Status | Fields |\n| ---: | :--- | :--- | :--- | ---: |"
            );
        }
        let status = if current == systems::OUT_OF_SCOPE {
            "Out of scope"
        } else if row.implemented {
            "Implemented"
        } else {
            "Missing"
        };
        let fields = row
            .fields
            .as_ref()
            .map_or_else(|| "—".to_owned(), |f| format!("{}/{}", f.known, f.total));
        let _ = writeln!(
            out,
            "| `{}` | `{}` | {} | {status} | {fields} |",
            row.opcode.id,
            row.opcode.name,
            if row.opcode.request { "C2S" } else { "S2C" },
        );
    }
    out
}
