// SPDX-License-Identifier: AGPL-3.0-only

//! Named-scope profiler.
//!
//! Wrap any block with a scope and read the totals later:
//!
//! ```
//! tera_profile::enable(true);
//! {
//!     let _scope = tera_profile::scope!("npc.tick");
//!     // work
//! }
//! print!("{}", tera_profile::report());
//! ```
//!
//! - Scope names are dot-separated paths. A scope's parent is the name before its last dot, and
//!   the report shows each scope's share of its parent and the parent's time not covered by
//!   children (`(self)`).
//! - While profiling is disabled, a scope costs one relaxed atomic load and records nothing.
//! - Counters are atomics, so scopes can be entered from any thread without locking. `scope!`
//!   uses a static counter per call site; [`span`] looks a name up at run time for names chosen
//!   dynamically (one read lock per call).
//! - Timing a scope reads the monotonic clock twice. Scopes entered millions of times per second
//!   inflate the totals they measure; keep per-entity scopes for diagnosis, not permanent use.

use std::{
    collections::HashMap,
    fmt::Write as _,
    io::{self, Write as _},
    path::Path,
    sync::{
        Mutex, OnceLock, RwLock,
        atomic::{AtomicBool, AtomicU64, Ordering::Relaxed},
    },
    time::{Duration, Instant},
};

static ENABLED: AtomicBool = AtomicBool::new(false);

/// Turns recording on or off for every scope.
pub fn enable(on: bool) {
    ENABLED.store(on, Relaxed);
}

pub fn enabled() -> bool {
    ENABLED.load(Relaxed)
}

/// Enables profiling when the environment variable is set and returns its value (the report
/// path).
pub fn enable_from_env(variable: &str) -> Option<std::path::PathBuf> {
    let path = std::env::var_os(variable).map(std::path::PathBuf::from)?;
    enable(true);
    Some(path)
}

/// Accumulated timings for one named scope.
pub struct Scope {
    name: &'static str,
    count: AtomicU64,
    total_ns: AtomicU64,
    max_ns: AtomicU64,
    registered: AtomicBool,
}

impl Scope {
    pub const fn new(name: &'static str) -> Self {
        Self {
            name,
            count: AtomicU64::new(0),
            total_ns: AtomicU64::new(0),
            max_ns: AtomicU64::new(0),
            registered: AtomicBool::new(false),
        }
    }

    /// Starts timing; the returned guard records the elapsed time when dropped.
    #[inline]
    pub fn start(&'static self) -> Guard {
        Guard(enabled().then(|| (self, Instant::now())))
    }

    /// Adds one measured duration.
    pub fn record(&'static self, elapsed: Duration) {
        if !self.registered.swap(true, Relaxed) {
            registry().lock().unwrap().push(self);
        }
        let ns = u64::try_from(elapsed.as_nanos()).unwrap_or(u64::MAX);
        self.count.fetch_add(1, Relaxed);
        self.total_ns.fetch_add(ns, Relaxed);
        self.max_ns.fetch_max(ns, Relaxed);
    }
}

/// Records the time since it was created into its scope when dropped.
#[must_use = "a scope guard measures until it is dropped"]
pub struct Guard(Option<(&'static Scope, Instant)>);

impl Guard {
    /// Stops timing early.
    pub fn stop(self) {}
}

impl Drop for Guard {
    #[inline]
    fn drop(&mut self) {
        if let Some((scope, started)) = self.0.take() {
            scope.record(started.elapsed());
        }
    }
}

/// Times the rest of the enclosing block under a static scope name.
#[macro_export]
macro_rules! scope {
    ($name:expr) => {{
        static SCOPE: $crate::Scope = $crate::Scope::new($name);
        SCOPE.start()
    }};
}

fn registry() -> &'static Mutex<Vec<&'static Scope>> {
    static REGISTRY: OnceLock<Mutex<Vec<&'static Scope>>> = OnceLock::new();
    REGISTRY.get_or_init(Default::default)
}

/// Times a scope whose name is chosen at run time, such as a handler label.
pub fn span(name: &'static str) -> Guard {
    if !enabled() {
        return Guard(None);
    }
    static DYNAMIC: OnceLock<RwLock<HashMap<&'static str, &'static Scope>>> = OnceLock::new();
    let scopes = DYNAMIC.get_or_init(Default::default);
    let existing = scopes.read().unwrap().get(name).copied();
    let scope = existing.unwrap_or_else(|| {
        *scopes
            .write()
            .unwrap()
            .entry(name)
            .or_insert_with(|| Box::leak(Box::new(Scope::new(name))))
    });
    scope.start()
}

/// Totals of one scope.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Entry {
    pub name: &'static str,
    pub count: u64,
    pub total: Duration,
    pub max: Duration,
}

impl Entry {
    pub fn mean(&self) -> Duration {
        self.total
            .checked_div(u32::try_from(self.count).unwrap_or(u32::MAX))
            .unwrap_or_default()
    }
}

/// All scopes that recorded at least once, sorted by name.
pub fn snapshot() -> Vec<Entry> {
    let mut entries: HashMap<&'static str, Entry> = HashMap::new();
    for scope in registry().lock().unwrap().iter() {
        let entry = entries.entry(scope.name).or_insert(Entry {
            name: scope.name,
            count: 0,
            total: Duration::ZERO,
            max: Duration::ZERO,
        });
        entry.count += scope.count.load(Relaxed);
        entry.total += Duration::from_nanos(scope.total_ns.load(Relaxed));
        entry.max = entry
            .max
            .max(Duration::from_nanos(scope.max_ns.load(Relaxed)));
    }
    let mut entries: Vec<Entry> = entries.into_values().filter(|e| e.count > 0).collect();
    entries.sort_by_key(|entry| entry.name);
    entries
}

/// Clears every counter, for example between benchmark phases.
pub fn reset() {
    for scope in registry().lock().unwrap().iter() {
        scope.count.store(0, Relaxed);
        scope.total_ns.store(0, Relaxed);
        scope.max_ns.store(0, Relaxed);
    }
}

fn parent(name: &str) -> Option<&str> {
    name.rsplit_once('.').map(|(parent, _)| parent)
}

/// Text table: calls, total, mean and max per scope, share of the parent, and `(self)` rows for
/// parent time that no child covers.
pub fn report() -> String {
    let entries = snapshot();
    let totals: HashMap<&str, Duration> = entries.iter().map(|e| (e.name, e.total)).collect();
    let mut out = String::new();
    let _ = writeln!(
        out,
        "{:<48} {:>10} {:>12} {:>10} {:>10} {:>7}",
        "scope", "calls", "total ms", "mean us", "max us", "parent"
    );
    let row = |out: &mut String,
               label: String,
               count: Option<u64>,
               e: (Duration, Duration, Duration),
               share: Option<f64>| {
        let (total, mean, max) = e;
        let _ = writeln!(
            out,
            "{label:<48} {:>10} {:>12.3} {:>10} {:>10} {:>7}",
            count.map_or_else(String::new, |c| c.to_string()),
            total.as_secs_f64() * 1e3,
            count.map_or_else(String::new, |_| format!("{:.2}", mean.as_secs_f64() * 1e6)),
            count.map_or_else(String::new, |_| format!("{:.1}", max.as_secs_f64() * 1e6)),
            share.map_or_else(String::new, |s| format!("{:.1}%", s * 100.0)),
        );
    };
    for entry in &entries {
        let depth = entry.name.matches('.').count();
        let share = parent(entry.name)
            .and_then(|p| totals.get(p))
            .filter(|t| !t.is_zero())
            .map(|t| entry.total.as_secs_f64() / t.as_secs_f64());
        row(
            &mut out,
            format!("{}{}", "  ".repeat(depth), entry.name),
            Some(entry.count),
            (entry.total, entry.mean(), entry.max),
            share,
        );
        let children: Duration = entries
            .iter()
            .filter(|child| parent(child.name) == Some(entry.name))
            .map(|child| child.total)
            .sum();
        if !children.is_zero() && !entry.total.is_zero() {
            let own = entry.total.saturating_sub(children);
            row(
                &mut out,
                format!("{}(self)", "  ".repeat(depth + 1)),
                None,
                (own, Duration::ZERO, Duration::ZERO),
                Some(own.as_secs_f64() / entry.total.as_secs_f64()),
            );
        }
    }
    out
}

/// Writes `scope,calls,total_us,mean_us,max_us` rows.
pub fn write_csv(path: &Path) -> io::Result<()> {
    let mut out = io::BufWriter::new(std::fs::File::create(path)?);
    writeln!(out, "scope,calls,total_us,mean_us,max_us")?;
    for entry in snapshot() {
        writeln!(
            out,
            "{},{},{:.3},{:.3},{:.3}",
            entry.name,
            entry.count,
            entry.total.as_secs_f64() * 1e6,
            entry.mean().as_secs_f64() * 1e6,
            entry.max.as_secs_f64() * 1e6
        )?;
    }
    out.flush()
}

#[cfg(test)]
mod tests {
    use super::*;

    // One test owns the global switch so parallel tests cannot interleave.
    #[test]
    fn scopes_record_only_while_enabled_and_report_hierarchy() {
        enable(false);
        {
            let _off = scope!("test.disabled");
        }
        enable(true);
        for _ in 0..3 {
            let _outer = scope!("test.outer");
            let _inner = scope!("test.outer.inner");
            std::thread::sleep(Duration::from_millis(1));
        }
        {
            let _dynamic = span("test.dynamic");
        }
        enable(false);
        let entries = snapshot();
        let names: Vec<_> = entries.iter().map(|e| e.name).collect();
        assert!(!names.contains(&"test.disabled"));
        let outer = entries.iter().find(|e| e.name == "test.outer").unwrap();
        let inner = entries
            .iter()
            .find(|e| e.name == "test.outer.inner")
            .unwrap();
        assert_eq!((outer.count, inner.count), (3, 3));
        assert!(outer.total >= inner.total && inner.total >= Duration::from_millis(3));
        assert!(names.contains(&"test.dynamic"));
        let text = report();
        assert!(text.contains("    test.outer.inner") && text.contains("(self)"));
        reset();
        assert!(snapshot().iter().all(|e| !e.name.starts_with("test.")));
    }
}
