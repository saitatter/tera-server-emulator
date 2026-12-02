// SPDX-License-Identifier: AGPL-3.0-only
use crate::CREATE_NO_WINDOW;
use std::{os::windows::process::CommandExt, process::Command};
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
