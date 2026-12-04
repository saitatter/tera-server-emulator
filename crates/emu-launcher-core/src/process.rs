// SPDX-License-Identifier: AGPL-3.0-only
//! A local server process managed by the launcher.

use std::{
    fs::{self, File},
    io,
    path::Path,
    process::{Child, Command, ExitStatus, Stdio},
};

/// Keeps child processes from opening a console window on Windows.
pub fn hide_console(command: &mut Command) {
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        command.creation_flags(CREATE_NO_WINDOW);
    }
    #[cfg(not(windows))]
    let _ = command;
}

/// A server started by the launcher. Its output is appended to a log file and
/// it is asked to stop by closing its standard input.
pub struct ManagedProcess(Child);

impl ManagedProcess {
    /// Spawns `command` without a console, appending stdout and stderr to `log`.
    pub fn spawn(mut command: Command, log: &Path) -> io::Result<Self> {
        if let Some(parent) = log.parent() {
            fs::create_dir_all(parent)?;
        }
        let output = File::options().create(true).append(true).open(log)?;
        command
            .stdin(Stdio::piped())
            .stdout(output.try_clone()?)
            .stderr(output);
        hide_console(&mut command);
        Ok(Self(command.spawn()?))
    }

    /// Requests a graceful stop by closing the process's standard input.
    pub fn request_stop(&mut self) {
        drop(self.0.stdin.take());
    }

    /// Returns the exit status once the process has ended.
    pub fn exit_status(&mut self) -> io::Result<Option<ExitStatus>> {
        self.0.try_wait()
    }

    pub fn id(&self) -> u32 {
        self.0.id()
    }
}

/// The last `max_lines` lines of a text file; empty when it cannot be read.
pub fn tail_lines(path: &Path, max_lines: usize) -> Vec<String> {
    let Ok(raw) = fs::read(path) else {
        return Vec::new();
    };
    let text = String::from_utf8_lossy(&raw);
    let lines: Vec<&str> = text.lines().collect();
    lines[lines.len().saturating_sub(max_lines)..]
        .iter()
        .map(|line| line.to_string())
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tail_keeps_the_last_lines() {
        let path =
            std::env::temp_dir().join(format!("emu-launcher-tail-{}.log", std::process::id()));
        fs::write(&path, "a\nb\nc\n").unwrap();
        assert_eq!(tail_lines(&path, 2), ["b", "c"]);
        assert_eq!(tail_lines(&path, 10), ["a", "b", "c"]);
        fs::remove_file(&path).unwrap();
        assert!(tail_lines(&path, 2).is_empty());
    }
}
