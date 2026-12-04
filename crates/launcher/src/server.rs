// SPDX-License-Identifier: AGPL-3.0-only
use crate::settings::Settings;
use emu_launcher_core::process::ManagedProcess;
use serde::Deserialize;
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
    if env::var_os("TERA_DATACENTER_PATH").is_none()
        && let Some(client_root) = settings
            .client_exe_path
            .parent()
            .and_then(std::path::Path::parent)
    {
        let datacenter = settings
            .root
            .join(client_root)
            .join("S1Game/S1Data/DataCenter_Final_EUR.dat");
        if datacenter.is_file() {
            command.env("TERA_DATACENTER_PATH", datacenter.canonicalize()?);
        }
    }
    ManagedProcess::spawn(command, &settings.root.join(SERVER_LOG))
}

#[derive(Clone, Deserialize)]
pub struct OnlinePlayer {
    pub name: String,
    pub level: i32,
}

#[derive(Deserialize)]
pub struct Status {
    pub server: String,
    #[serde(default)]
    pub players: Vec<OnlinePlayer>,
}

#[derive(Deserialize)]
struct GmReply {
    message: String,
}

fn http(timeout: Duration) -> reqwest::Result<reqwest::blocking::Client> {
    reqwest::blocking::Client::builder()
        .no_proxy()
        .redirect(reqwest::redirect::Policy::none())
        .timeout(timeout)
        .build()
}

pub fn status(port: u16) -> io::Result<Status> {
    http(Duration::from_secs(2))
        .and_then(|client| {
            client
                .get(format!("http://127.0.0.1:{port}/api/status"))
                .send()?
                .error_for_status()?
                .json()
        })
        .map_err(io::Error::other)
}

pub fn send_gm_command(port: u16, player: &str, command: &str) -> io::Result<String> {
    let reply: GmReply = http(Duration::from_secs(3))
        .and_then(|client| {
            client
                .post(format!("http://127.0.0.1:{port}/api/gm/command"))
                .json(&serde_json::json!({ "player": player, "command": command }))
                .send()?
                .json()
        })
        .map_err(io::Error::other)?;
    Ok(reply.message)
}
