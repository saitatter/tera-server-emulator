// SPDX-License-Identifier: AGPL-3.0-only
//! Game-independent services for emulator launchers.
//!
//! Each game provides a [`Brand`] and a [`ClientLauncher`]; everything else here
//! (configuration storage, changelog, reachability probes and managed server
//! processes) is shared between launchers.

pub mod changelog;
pub mod config;
pub mod gm;
pub mod options;
pub mod probe;
pub mod process;

use std::{io, path::PathBuf};

/// Text identity a launcher shows in its window title, header and play button.
#[derive(Clone, Debug)]
pub struct Brand {
    /// Large header title, for example `TERA ONLINE`.
    pub title: String,
    /// Small header line under the title.
    pub subtitle: String,
    /// Operating system window title.
    pub window_title: String,
    /// Play button label without the leading glyph.
    pub play_label: String,
}

/// One request to start game clients.
#[derive(Clone, Debug)]
pub struct LaunchRequest {
    pub client_exe: PathBuf,
    pub host: String,
    pub port: u16,
    /// One account per client window.
    pub accounts: Vec<String>,
    /// Extra command-line arguments passed to every client.
    pub args: Vec<String>,
}

/// Starts and tracks the game clients for one game.
pub trait ClientLauncher {
    /// Starts one client per account and returns their process IDs.
    fn launch(&mut self, request: &LaunchRequest) -> io::Result<Vec<u32>>;
    /// Number of launched clients that are still running.
    fn running(&mut self) -> usize;
    /// Terminates every launched client.
    fn stop_all(&mut self) -> io::Result<()>;
}

/// Account names for a multibox launch: `base`, `base2`, `base3`, ...
pub fn multibox_accounts(base: &str, count: usize) -> Vec<String> {
    (0..count)
        .map(|index| {
            if index == 0 {
                base.to_string()
            } else {
                format!("{base}{}", index + 1)
            }
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn multibox_accounts_number_from_two() {
        assert_eq!(multibox_accounts("dev", 3), ["dev", "dev2", "dev3"]);
        assert!(multibox_accounts("dev", 0).is_empty());
    }
}
