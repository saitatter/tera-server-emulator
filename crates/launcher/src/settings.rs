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
    pub client_count: usize,
    #[serde(skip)]
    pub root: PathBuf,
    #[serde(skip)]
    pub status_port: u16,
}

impl Default for Settings {
    fn default() -> Self {
        Self {
            client_exe_path: PathBuf::from("client/Binaries/TERA.exe"),
            host: "127.0.0.1".into(),
            port: 7801,
            language: "EUR".into(),
            account: "dev".into(),
            client_count: 1,
            root: PathBuf::new(),
            status_port: 7802,
        }
    }
}

impl Settings {
    pub fn load() -> io::Result<Self> {
        let cwd = env::current_dir()?;
        let root = cwd
            .ancestors()
            .find(|p| p.join("crates/launcher/Cargo.toml").is_file())
            .unwrap_or(&cwd);
        let mut settings: Self = match fs::read(root.join("data/launcher_config.json")) {
            Ok(raw) => serde_json::from_slice(&raw)?,
            Err(e) if e.kind() == io::ErrorKind::NotFound => Self::default(),
            Err(e) => return Err(e),
        };
        settings.root = root.to_path_buf();
        if let Ok(value) = env::var("TERA_STATUS_PORT") {
            settings.status_port = value.parse().ok().filter(|&p| p != 0).ok_or_else(|| {
                io::Error::new(io::ErrorKind::InvalidInput, "Invalid TERA_STATUS_PORT")
            })?;
        }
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
                "--clients" => {
                    settings.client_count = value
                        .parse()
                        .ok()
                        .filter(|&n| (1..=4).contains(&n))
                        .ok_or_else(invalid)?
                }
                _ => return Err(invalid()),
            }
        }
        settings.client_count = settings.client_count.clamp(1, 4);
        if settings.client_exe_path.is_relative() {
            settings.client_exe_path = root.join(settings.client_exe_path);
        }
        Ok(settings)
    }

    pub fn set_client_count(&mut self, count: usize) -> io::Result<()> {
        self.client_count = count.clamp(1, 4);
        self.save_field("ClientCount", serde_json::to_value(self.client_count)?)
    }

    pub fn set_language(&mut self, language: &str) -> io::Result<()> {
        self.language = language.to_string();
        self.save_field("Language", serde_json::to_value(&self.language)?)
    }

    pub fn save_all(&self) -> io::Result<()> {
        self.save_field(
            "ClientExePath",
            serde_json::to_value(&self.client_exe_path)?,
        )?;
        self.save_field("Host", serde_json::to_value(&self.host)?)?;
        self.save_field("Port", serde_json::to_value(self.port)?)?;
        self.save_field("Language", serde_json::to_value(&self.language)?)?;
        self.save_field("Account", serde_json::to_value(&self.account)?)?;
        self.save_field("ClientCount", serde_json::to_value(self.client_count)?)
    }

    pub fn multibox_accounts(&self) -> Vec<String> {
        (0..self.client_count.clamp(1, 4))
            .map(|i| {
                if i == 0 {
                    self.account.clone()
                } else {
                    format!("{}{}", self.account, i + 1)
                }
            })
            .collect()
    }

    pub fn set_client(&mut self, client: PathBuf) -> io::Result<()> {
        let client = client.canonicalize()?;
        if !client.is_file()
            || !client
                .extension()
                .is_some_and(|ext| ext.eq_ignore_ascii_case("exe"))
        {
            return Err(io::Error::new(
                io::ErrorKind::InvalidInput,
                "Select a Windows executable",
            ));
        }
        self.save_field("ClientExePath", serde_json::to_value(&client)?)?;
        self.client_exe_path = client;
        Ok(())
    }

    fn save_field(&self, key: &str, value: serde_json::Value) -> io::Result<()> {
        let data = self.root.join("data");
        fs::create_dir_all(&data)?;
        let path = data.join("launcher_config.json");
        let mut config: serde_json::Value = match fs::read(&path) {
            Ok(raw) => serde_json::from_slice(&raw)?,
            Err(e) if e.kind() == io::ErrorKind::NotFound => serde_json::json!({}),
            Err(e) => return Err(e),
        };
        let fields = config.as_object_mut().ok_or_else(|| {
            io::Error::new(
                io::ErrorKind::InvalidData,
                "Launcher settings must be a JSON object",
            )
        })?;
        fields.insert(key.into(), value);
        let temporary = path.with_extension("tmp");
        fs::write(&temporary, serde_json::to_vec_pretty(&config)?)?;
        fs::rename(temporary, path)?;
        Ok(())
    }
}
