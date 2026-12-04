// SPDX-License-Identifier: AGPL-3.0-only
//! Server reachability probes.

use std::{
    net::{TcpStream, ToSocketAddrs},
    time::{Duration, Instant},
};

/// Connects to `host:port` and returns the connect time, or `None` when the
/// address does not resolve or nothing accepts within `timeout`.
pub fn tcp_latency(host: &str, port: u16, timeout: Duration) -> Option<Duration> {
    let addr = (host, port).to_socket_addrs().ok()?.next()?;
    let started = Instant::now();
    TcpStream::connect_timeout(&addr, timeout).ok()?;
    Some(started.elapsed())
}

/// `Online (4 ms)` / `Offline`, the label launchers show for a probe result.
pub fn describe(latency: Option<Duration>) -> String {
    match latency {
        Some(elapsed) => format!("Online ({} ms)", elapsed.as_millis()),
        None => "Offline".into(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::net::TcpListener;

    #[test]
    fn listening_port_reports_latency() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        assert!(tcp_latency("127.0.0.1", port, Duration::from_secs(1)).is_some());
        drop(listener);
    }

    #[test]
    fn unresolvable_host_is_offline() {
        assert_eq!(tcp_latency("", 1, Duration::from_millis(50)), None);
        assert_eq!(describe(None), "Offline");
        assert_eq!(describe(Some(Duration::from_millis(4))), "Online (4 ms)");
    }
}
