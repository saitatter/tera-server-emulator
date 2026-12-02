// SPDX-License-Identifier: AGPL-3.0-only
use crate::settings::Settings;
use serde::Deserialize;
use std::{
    env,
    fs::{self, File},
    io,
    os::windows::process::CommandExt,
    process::{Child, Command, ExitStatus, Stdio},
    time::Duration,
};

const CREATE_NO_WINDOW: u32 = 0x0800_0000;

pub struct LocalServer(Child);

impl LocalServer {
    pub fn start(settings: &Settings) -> io::Result<Self> {
        let exe = env::var_os("TERA_SERVER_EXE")
            .map_or_else(
                || env::current_exe().map(|exe| exe.with_file_name("tera-server.exe")),
                |path| Ok(path.into()),
            )?
            .canonicalize()
            .map_err(|e| {
                io::Error::new(e.kind(), format!("Could not find tera-server.exe: {e}"))
            })?;
        let data = settings.root.join("data");
        fs::create_dir_all(&data)?;
        let output = File::options()
            .create(true)
            .append(true)
            .open(data.join("rust_server.log"))?;
        let mut command = Command::new(exe);
        command
            .current_dir(&settings.root)
            .arg("--managed")
            .env("TERA_PORT", settings.port.to_string())
            .env("TERA_STATUS_PORT", settings.status_port.to_string())
            .stdin(Stdio::piped())
            .stdout(output.try_clone()?)
            .stderr(output)
            .creation_flags(CREATE_NO_WINDOW);
        if env::var_os("TERA_DATACENTER_PATH").is_none()
            && let Some(root) = settings
                .client_exe_path
                .parent()
                .and_then(std::path::Path::parent)
        {
            let datacenter = settings
                .root
                .join(root)
                .join("S1Game/S1Data/DataCenter_Final_EUR.dat");
            if datacenter.is_file() {
                command.env("TERA_DATACENTER_PATH", datacenter.canonicalize()?);
            }
        }
        let child = command.spawn()?;
        Ok(Self(child))
    }

    pub fn stop(&mut self) {
        drop(self.0.stdin.take());
    }

    pub fn exit_status(&mut self) -> io::Result<Option<ExitStatus>> {
        self.0.try_wait()
    }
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

pub fn status(port: u16) -> io::Result<Status> {
    reqwest::blocking::Client::builder()
        .no_proxy()
        .redirect(reqwest::redirect::Policy::none())
        .timeout(Duration::from_secs(2))
        .build()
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
    let reply: GmReply = reqwest::blocking::Client::builder()
        .no_proxy()
        .redirect(reqwest::redirect::Policy::none())
        .timeout(Duration::from_secs(3))
        .build()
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

pub fn tail_log(root: &std::path::Path, max_lines: usize) -> Vec<String> {
    let Ok(text) = fs::read_to_string(root.join("data/rust_server.log")) else {
        return Vec::new();
    };
    let lines: Vec<String> = text.lines().map(ToOwned::to_owned).collect();
    let start = lines.len().saturating_sub(max_lines);
    lines[start..].to_vec()
}

pub fn probe_tcp(host: &str, port: u16) -> bool {
    use std::net::{TcpStream, ToSocketAddrs};
    let Ok(mut addrs) = (host, port).to_socket_addrs() else {
        return false;
    };
    addrs
        .next()
        .is_some_and(|addr| TcpStream::connect_timeout(&addr, Duration::from_millis(600)).is_ok())
}

#[derive(Clone)]
pub struct CommitEntry {
    pub hash: String,
    pub date: String,
    pub subject: String,
}

pub fn load_changelog(root: &std::path::Path) -> (String, Vec<CommitEntry>) {
    let branch = Command::new("git")
        .current_dir(root)
        .args(["rev-parse", "--abbrev-ref", "HEAD"])
        .creation_flags(CREATE_NO_WINDOW)
        .output()
        .ok()
        .filter(|o| o.status.success())
        .map(|o| String::from_utf8_lossy(&o.stdout).trim().to_string())
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| "main".into());

    let output = Command::new("git")
        .current_dir(root)
        .args([
            "log",
            "-n",
            "48",
            "--date=short",
            "--pretty=format:%h|%ad|%s",
        ])
        .creation_flags(CREATE_NO_WINDOW)
        .output();

    let commits = match output {
        Ok(o) if o.status.success() => String::from_utf8_lossy(&o.stdout)
            .lines()
            .filter_map(|line| {
                let mut parts = line.splitn(3, '|');
                Some(CommitEntry {
                    hash: parts.next()?.to_string(),
                    date: parts.next()?.to_string(),
                    subject: parts.next()?.to_string(),
                })
            })
            .collect(),
        _ => Vec::new(),
    };
    (branch, commits)
}
