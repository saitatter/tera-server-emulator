// SPDX-License-Identifier: AGPL-3.0-only
//! Release plumbing: where updates come from, and the runtime catalog the server needs.
//!
//! The server loads a catalog generated from the player's own client DataCenter (game data
//! is never shipped). A release therefore builds `data/game_data` on first start, and again
//! whenever an update changes the catalog format, with the bundled `tera-datacenter`.

use std::{
    io,
    path::{Path, PathBuf},
    process::Command,
};

use emu_launcher_core::{
    process::hide_console,
    update::{UpdateSource, Version},
};

use crate::{catalog::RUNTIME_CATALOG_ENV, settings::Settings};

/// Folders an update never writes.
pub const PROTECTED: &[&str] = &["data"];
const CATALOG: &str = "data/game_data";

pub fn update_source() -> UpdateSource {
    UpdateSource {
        repository: "saitatter/tera-server-emulator".into(),
        package: "tera-emulator".into(),
        prereleases: true,
    }
}

pub fn version() -> Version {
    Version::parse(env!("CARGO_PKG_VERSION")).expect("package version is semver")
}

pub fn uses_default_catalog(settings: &Settings) -> bool {
    settings
        .server_options
        .get(RUNTIME_CATALOG_ENV)
        .map(|path| path.trim())
        .filter(|path| !path.is_empty())
        .is_none_or(|path| settings.root.join(path) == settings.root.join(CATALOG))
}

/// The client's DataCenter for the selected language: `<client>/S1Game/S1Data/...` next to
/// `Binaries/TERA.exe`.
pub fn datacenter(settings: &Settings) -> Option<PathBuf> {
    let client_root = settings.client_exe_path.parent()?.parent()?;
    let data = client_root.join("S1Game/S1Data");
    [
        format!("DataCenter_Final_{}.dat", settings.language),
        "DataCenter_Final_EUR.dat".into(),
    ]
    .into_iter()
    .map(|name| data.join(name))
    .find(|path| path.is_file())
}

/// The bundled `tera-datacenter`, started without a console window.
fn tool() -> io::Result<Command> {
    let mut command = Command::new(std::env::current_exe()?.with_file_name("tera-datacenter.exe"));
    hide_console(&mut command);
    Ok(command)
}

/// True when `data/game_data` holds a catalog in the format this build expects.
pub fn catalog_ready(root: &Path) -> io::Result<bool> {
    Ok(tool()?
        .arg("check-catalog")
        .arg("--catalog")
        .arg(root.join(CATALOG))
        .output()?
        .status
        .success())
}

/// Builds the catalog from the client DataCenter into a new folder, then swaps it in. The
/// previous catalog is kept as `data/game_data.previous` until the next build.
pub fn build_catalog(root: &Path, datacenter: &Path) -> io::Result<()> {
    let target = root.join(CATALOG);
    let fresh = root.join("data/game_data.new");
    let previous = root.join("data/game_data.previous");
    std::fs::create_dir_all(root.join("data"))?;
    if fresh.exists() {
        std::fs::remove_dir_all(&fresh)?;
    }
    let output = tool()?
        .arg("build-catalog")
        .arg("--input")
        .arg(datacenter)
        .arg("--output")
        .arg(&fresh)
        .output()?;
    if !output.status.success() {
        return Err(io::Error::other(format!(
            "tera-datacenter build-catalog failed: {}",
            String::from_utf8_lossy(&output.stderr).trim()
        )));
    }
    if target.exists() {
        if previous.exists() {
            std::fs::remove_dir_all(&previous)?;
        }
        std::fs::rename(&target, &previous)?;
    }
    std::fs::rename(&fresh, &target)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_the_default_catalog_is_managed_by_the_launcher() {
        let mut settings = Settings {
            root: std::env::temp_dir().join("tera-launcher-catalog-test"),
            ..Settings::default()
        };
        assert!(uses_default_catalog(&settings));

        let default_path = settings.root.join(CATALOG);
        let custom_path = settings.root.join("data/custom");
        for (path, expected) in [
            ("   ", true),
            (" data/game_data ", true),
            (default_path.to_str().unwrap(), true),
            ("data/custom", false),
            (custom_path.to_str().unwrap(), false),
        ] {
            settings
                .server_options
                .insert(RUNTIME_CATALOG_ENV.into(), path.into());
            assert_eq!(uses_default_catalog(&settings), expected, "{path:?}");
        }
    }
}
