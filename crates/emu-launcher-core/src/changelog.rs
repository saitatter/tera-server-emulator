// SPDX-License-Identifier: AGPL-3.0-only
//! Changelog entries read from local Git history.

use std::{path::Path, process::Command};

/// One commit, with its Conventional Commit type and scope split out.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CommitEntry {
    pub hash: String,
    pub date: String,
    pub author: String,
    /// Conventional Commit type (`feat`, `fix`, ...); empty when the subject has none.
    pub kind: String,
    /// Conventional Commit scope; empty when the subject has none.
    pub scope: String,
    /// Subject without the `type(scope):` prefix.
    pub summary: String,
}

/// Splits `type(scope)!: summary` into its parts. Subjects without a prefix
/// keep their full text as the summary.
pub fn parse_subject(subject: &str) -> (String, String, String) {
    let fallback = || (String::new(), String::new(), subject.trim().to_string());
    let Some((head, summary)) = subject.split_once(':') else {
        return fallback();
    };
    let head = head.trim_end_matches('!');
    let (kind, scope) = match head.split_once('(') {
        Some((kind, rest)) => match rest.strip_suffix(')') {
            Some(scope) => (kind, scope),
            None => return fallback(),
        },
        None => (head, ""),
    };
    if kind.is_empty() || !kind.chars().all(|c| c.is_ascii_alphabetic()) {
        return fallback();
    }
    (
        kind.to_ascii_lowercase(),
        scope.to_string(),
        summary.trim().to_string(),
    )
}

const SEPARATOR: char = '\u{1f}';

/// Parses `git log` output written with [`SEPARATOR`] between
/// hash, date, author and subject.
pub fn parse_log(output: &str) -> Vec<CommitEntry> {
    output
        .lines()
        .filter_map(|line| {
            let mut parts = line.splitn(4, SEPARATOR);
            let hash = parts.next()?.to_string();
            let date = parts.next()?.to_string();
            let author = parts.next()?.to_string();
            let (kind, scope, summary) = parse_subject(parts.next()?);
            Some(CommitEntry {
                hash,
                date,
                author,
                kind,
                scope,
                summary,
            })
        })
        .collect()
}

fn git(root: &Path, args: &[&str]) -> Option<String> {
    let mut command = Command::new("git");
    command.current_dir(root).args(args);
    crate::process::hide_console(&mut command);
    let output = command.output().ok().filter(|o| o.status.success())?;
    Some(String::from_utf8_lossy(&output.stdout).into_owned())
}

/// Reads the current branch and up to `limit` non-merge commits from the
/// repository at `root`. A missing repository yields `main` and no commits.
pub fn load_git_log(root: &Path, limit: usize) -> (String, Vec<CommitEntry>) {
    let branch = git(root, &["rev-parse", "--abbrev-ref", "HEAD"])
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| "main".into());
    let limit = limit.to_string();
    let format = format!("--pretty=format:%h{SEPARATOR}%ad{SEPARATOR}%an{SEPARATOR}%s");
    let commits = git(
        root,
        &["log", "--no-merges", "-n", &limit, "--date=short", &format],
    )
    .map(|out| parse_log(&out))
    .unwrap_or_default();
    (branch, commits)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn subject_with_scope_and_breaking_marker() {
        assert_eq!(
            parse_subject("feat(protocol)!: add login packets"),
            ("feat".into(), "protocol".into(), "add login packets".into())
        );
    }

    #[test]
    fn subject_without_scope() {
        assert_eq!(
            parse_subject("Fix: typo"),
            ("fix".into(), String::new(), "typo".into())
        );
    }

    #[test]
    fn subject_without_prefix_is_kept() {
        for subject in ["Merge branch main", "v1.2: release", "fix(scope: broken"] {
            assert_eq!(
                parse_subject(subject),
                (String::new(), String::new(), subject.to_string())
            );
        }
    }

    #[test]
    fn log_lines_split_into_entries() {
        let s = SEPARATOR;
        let log = format!("abc1234{s}2026-12-04{s}saitatter{s}docs(handoff): note | pipes\n");
        let entries = parse_log(&log);
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].author, "saitatter");
        assert_eq!(entries[0].kind, "docs");
        assert_eq!(entries[0].summary, "note | pipes");
    }
}
