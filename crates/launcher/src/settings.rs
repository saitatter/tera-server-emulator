// SPDX-License-Identifier: AGPL-3.0-only
use serde::Deserialize;
use std::{
    env, fs, io,
    path::{Path, PathBuf},
};

#[derive(Deserialize)]
#[serde(default, rename_all = "PascalCase")]
pub struct Settings {
    pub client_exe_path: PathBuf,
    pub host: String,
    pub port: u16,
    pub language: String,
    pub account: String,
}
impl Default for Settings {
    fn default() -> Self {
        Self {
            client_exe_path: PathBuf::from("client/Binaries/TERA.exe"),
            host: "127.0.0.1".into(),
            port: 7801,
            language: "EUR".into(),
            account: "dev".into(),
        }
    }
}
impl Settings {
    pub fn load() -> io::Result<Self> {
        let cwd = env::current_dir()?;
        let root = cwd
            .ancestors()
            .find(|p| p.join("TeraServerEmulator.sln").is_file())
            .unwrap_or(&cwd);
        let mut settings: Self = match fs::read(root.join("data/launcher_config.json")) {
            Ok(raw) => serde_json::from_slice(&raw)?,
            Err(e) if e.kind() == io::ErrorKind::NotFound => Self::default(),
            Err(e) => return Err(e),
        };
        if let Some(path) = env::var_os("TERA_CLIENT_EXE") {
            settings.client_exe_path = path.into();
        }
        let mut args = env::args().skip(1);
        while let Some(flag) = args.next() {
            let invalid = || {
                io::Error::new(
                    io::ErrorKind::InvalidInput,
                    format!("Invalid option or value: {flag}"),
                )
            };
            let value = args.next().ok_or_else(invalid)?;
            match flag.as_str() {
                "--client" => settings.client_exe_path = Path::new(&value).into(),
                "--account" => settings.account = value,
                "--host" => settings.host = value,
                "--port" => {
                    settings.port = value.parse().ok().filter(|&p| p != 0).ok_or_else(invalid)?
                }
                "--lang" => settings.language = value,
                _ => return Err(invalid()),
            }
        }
        Ok(settings)
    }
}
