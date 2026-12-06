// SPDX-License-Identifier: AGPL-3.0-only
use crate::settings::Settings;
pub use emu_launcher_core::gm_bridge::{OnlinePlayer, ServerStatus as Status};
use emu_launcher_core::{gm_bridge::GmBridgeClient, process::ManagedProcess};
use std::{env, io, path::PathBuf, process::Command, time::Duration};

pub const SERVER_LOG: &str = "data/rust_server.log";

pub fn start_local(settings: &Settings) -> io::Result<ManagedProcess> {
    let exe = env::var_os("TERA_SERVER_EXE")
        .map_or_else(
            || env::current_exe().map(|exe| exe.with_file_name("tera-server.exe")),
            |path| Ok(PathBuf::from(path)),
        )?
        .canonicalize()
        .map_err(|e| io::Error::new(e.kind(), format!("Could not find tera-server.exe: {e}")))?;
    let mut command = Command::new(exe);
    command
        .current_dir(&settings.root)
        .arg("--managed")
        .env("TERA_PORT", settings.port.to_string())
        .env("TERA_STATUS_PORT", settings.status_port.to_string());
    for spec in crate::catalog::server_options() {
        if spec.is_active(&settings.server_options) {
            command.env(&spec.key, spec.value(&settings.server_options));
        } else {
            command.env_remove(&spec.key);
        }
    }
    ManagedProcess::spawn(command, &settings.root.join(SERVER_LOG))
}

pub fn status(port: u16) -> io::Result<Status> {
    GmBridgeClient::localhost(port)
        .timeout(Duration::from_secs(2))
        .status()
}

pub fn send_gm_command(port: u16, player: &str, command: &str) -> io::Result<String> {
    let reply = GmBridgeClient::localhost(port)
        .timeout(Duration::from_secs(3))
        .send_command(player, command)?;
    if reply.ok {
        Ok(reply.message)
    } else {
        Err(io::Error::other(reply.message))
    }
}
