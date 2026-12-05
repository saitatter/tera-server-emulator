// SPDX-License-Identifier: AGPL-3.0-only
//! Server logging. `TERA_LOG` takes a `tracing` filter such as `info`, `combat=debug` or
//! `info,npc=debug,world=debug`; the default is `info`. Diagnostic targets: `combat` (NPC hits on
//! players), `npc` (spawns sent to clients), `world` (client view settings) and `work_travel`.

use std::io::IsTerminal;

use tracing_subscriber::EnvFilter;

pub fn init() {
    let filter = EnvFilter::try_from_env("TERA_LOG").unwrap_or_else(|_| EnvFilter::new("info"));
    let _ = tracing_subscriber::fmt()
        .with_env_filter(filter)
        .with_writer(std::io::stderr)
        .with_ansi(std::io::stderr().is_terminal())
        .with_target(true)
        .try_init();
}
