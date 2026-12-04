// SPDX-License-Identifier: AGPL-3.0-only
//! JSON launcher configuration with atomic, field-preserving writes.

use serde::{Serialize, de::DeserializeOwned};
use serde_json::{Map, Value};
use std::{
    fs, io,
    path::{Path, PathBuf},
};

/// A JSON object file. Saving merges the given fields into the existing
/// object, so keys written by other tools or newer versions survive.
pub struct JsonConfig {
    path: PathBuf,
}

impl JsonConfig {
    pub fn new(path: impl Into<PathBuf>) -> Self {
        Self { path: path.into() }
    }

    pub fn path(&self) -> &Path {
        &self.path
    }

    /// Reads the file, or `T::default()` when it does not exist.
    pub fn load<T: DeserializeOwned + Default>(&self) -> io::Result<T> {
        match fs::read(&self.path) {
            Ok(raw) => serde_json::from_slice(&raw).map_err(io::Error::from),
            Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(T::default()),
            Err(e) => Err(e),
        }
    }

    /// Writes every top-level field of `value` into the file.
    pub fn save<T: Serialize>(&self, value: &T) -> io::Result<()> {
        match serde_json::to_value(value)? {
            Value::Object(fields) => self.save_fields(fields),
            _ => Err(invalid("Launcher settings must serialize to a JSON object")),
        }
    }

    /// Merges `fields` into the stored object and replaces the file atomically.
    pub fn save_fields(&self, fields: Map<String, Value>) -> io::Result<()> {
        let mut config = match fs::read(&self.path) {
            Ok(raw) => serde_json::from_slice(&raw)?,
            Err(e) if e.kind() == io::ErrorKind::NotFound => Value::Object(Map::new()),
            Err(e) => return Err(e),
        };
        let stored = config
            .as_object_mut()
            .ok_or_else(|| invalid("Launcher settings must be a JSON object"))?;
        stored.extend(fields);
        if let Some(parent) = self.path.parent() {
            fs::create_dir_all(parent)?;
        }
        let temporary = self.path.with_extension("tmp");
        fs::write(&temporary, serde_json::to_vec_pretty(&config)?)?;
        fs::rename(temporary, &self.path)
    }
}

fn invalid(message: &str) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, message)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde::Deserialize;

    #[derive(Default, Deserialize, Serialize, PartialEq, Debug)]
    #[serde(default)]
    struct Sample {
        host: String,
        port: u16,
    }

    #[test]
    fn save_merges_and_keeps_unknown_fields() {
        let dir = std::env::temp_dir().join(format!("emu-launcher-config-{}", std::process::id()));
        let config = JsonConfig::new(dir.join("launcher.json"));
        assert_eq!(config.load::<Sample>().unwrap(), Sample::default());
        fs::create_dir_all(&dir).unwrap();
        fs::write(config.path(), r#"{"extra": 1, "port": 1}"#).unwrap();
        let sample = Sample {
            host: "127.0.0.1".into(),
            port: 7801,
        };
        config.save(&sample).unwrap();
        assert_eq!(config.load::<Sample>().unwrap(), sample);
        let raw: Value = serde_json::from_slice(&fs::read(config.path()).unwrap()).unwrap();
        assert_eq!(raw["extra"], 1);
        fs::remove_dir_all(&dir).unwrap();
    }
}
