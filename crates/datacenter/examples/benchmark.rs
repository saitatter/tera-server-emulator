// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    collections::BTreeSet,
    env, fs,
    io::{self, Write},
    path::{Path, PathBuf},
    time::Instant,
};

use serde::Serialize;
use tera_datacenter::{Document, GF_IV, GF_KEY, RuntimeCatalog, catalog, export, unpack};

struct Options {
    input: PathBuf,
    scratch: PathBuf,
    runs: usize,
}

fn invalid(message: impl Into<String>) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidInput, message.into())
}

impl Options {
    fn read() -> io::Result<Option<Self>> {
        let mut args = env::args_os().skip(1);
        let mut input = None;
        let mut scratch = None;
        let mut runs = None;
        while let Some(flag) = args.next() {
            if flag == "--help" {
                println!("benchmark --input FILE [--scratch DIRECTORY] [--runs COUNT]");
                return Ok(None);
            }
            let value = args
                .next()
                .ok_or_else(|| invalid(format!("Missing value for {}", flag.to_string_lossy())))?;
            match flag.to_str() {
                Some("--input") if input.is_none() => input = Some(PathBuf::from(value)),
                Some("--scratch") if scratch.is_none() => scratch = Some(PathBuf::from(value)),
                Some("--runs") if runs.is_none() => {
                    runs = Some(
                        value
                            .to_str()
                            .and_then(|text| text.parse::<usize>().ok())
                            .filter(|&count| count > 0)
                            .ok_or_else(|| invalid("Expected a positive run count"))?,
                    );
                }
                _ => {
                    return Err(invalid(format!(
                        "Unexpected option {}",
                        flag.to_string_lossy()
                    )));
                }
            }
        }
        Ok(Some(Self {
            input: input.ok_or_else(|| invalid("Missing --input file"))?,
            scratch: scratch.unwrap_or_else(|| PathBuf::from("data")),
            runs: runs.unwrap_or(3),
        }))
    }
}

#[derive(Serialize)]
struct Sample {
    unpack_and_parse_ms: f64,
    export_ms: f64,
    catalog_generation_ms: f64,
    catalog_load_ms: f64,
}

fn measure<T>(operation: impl FnOnce() -> io::Result<T>) -> io::Result<(T, f64)> {
    let start = Instant::now();
    let result = operation()?;
    Ok((result, start.elapsed().as_secs_f64() * 1000.0))
}

fn run(input: &Path, scratch: &Path) -> io::Result<(u32, Sample)> {
    let temp = tempfile::Builder::new()
        .prefix("tera-datacenter-bench-")
        .tempdir_in(scratch)?;
    let extracted = temp.path().join("extracted");
    let catalog_dir = temp.path().join("catalog");
    let (document, unpack_and_parse_ms) =
        measure(|| Document::parse(unpack(fs::read(input)?, &GF_KEY, &GF_IV)?))?;
    let revision = document.version;
    let (_, export_ms) = measure(|| export::extract(&document, &extracted, &BTreeSet::new()))?;
    drop(document);
    let (_, catalog_generation_ms) = measure(|| catalog::generate(&extracted, &catalog_dir))?;
    let (_, catalog_load_ms) = measure(|| RuntimeCatalog::from_cache(&catalog_dir))?;
    temp.close()?;
    Ok((
        revision,
        Sample {
            unpack_and_parse_ms,
            export_ms,
            catalog_generation_ms,
            catalog_load_ms,
        },
    ))
}

#[derive(Serialize)]
struct Report {
    datacenter_revision: u32,
    runs: Vec<Sample>,
    median_ms: Sample,
}

fn median(runs: &[Sample], field: impl Fn(&Sample) -> f64) -> f64 {
    let mut values: Vec<_> = runs.iter().map(field).collect();
    values.sort_by(f64::total_cmp);
    let middle = values.len() / 2;
    if values.len().is_multiple_of(2) {
        f64::midpoint(values[middle - 1], values[middle])
    } else {
        values[middle]
    }
}

fn main() -> io::Result<()> {
    let Some(options) = Options::read()? else {
        return Ok(());
    };
    fs::create_dir_all(&options.scratch)?;
    let mut runs = Vec::new();
    let mut datacenter_revision = 0;
    for iteration in 0..options.runs {
        let (revision, sample) = run(&options.input, &options.scratch)?;
        if iteration > 0 && revision != datacenter_revision {
            return Err(invalid("DataCenter revision changed between samples"));
        }
        datacenter_revision = revision;
        runs.push(sample);
    }
    let median_ms = Sample {
        unpack_and_parse_ms: median(&runs, |sample| sample.unpack_and_parse_ms),
        export_ms: median(&runs, |sample| sample.export_ms),
        catalog_generation_ms: median(&runs, |sample| sample.catalog_generation_ms),
        catalog_load_ms: median(&runs, |sample| sample.catalog_load_ms),
    };
    let mut out = io::stdout().lock();
    serde_json::to_writer_pretty(
        &mut out,
        &Report {
            datacenter_revision,
            runs,
            median_ms,
        },
    )?;
    writeln!(out)
}
