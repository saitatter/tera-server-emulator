// SPDX-License-Identifier: AGPL-3.0-only
mod changelog;
const CREATE_NO_WINDOW: u32 = 0x0800_0000;
mod ipc;
mod server;
mod settings;
mod views;
use gpui::{prelude::*, *};
use settings::Settings;
use std::time::Duration;

// TERA Online (Arborea / Valkyon) Dark Theme Palette â€” 1:1 with Avalonia/DarkBlood layout
const BG_DARK: u32 = 0x0C1018;
const BG_HEADER: u32 = 0x111722;
const BG_CARD: u32 = 0x161E2E;
const BG_CARD_ALT: u32 = 0x1C263B;
const BG_INPUT: u32 = 0x212D45;
const BG_CONSOLE: u32 = 0x0B0F17;
const BORDER: u32 = 0x2A3954;
const ACCENT: u32 = 0x0EA5E9;
const ACCENT_HOVER: u32 = 0x38BDF8;
const GOLD: u32 = 0xE2B765;
const TEXT_MAIN: u32 = 0xEDF2FA;
const TEXT_DIM: u32 = 0x97A7C2;
const TEXT_MUTED: u32 = 0x657694;
const OK_GREEN: u32 = 0x3DDC84;
const WARN_AMBER: u32 = 0xF5B041;
const ERR_RED: u32 = 0xFF5C5C;
const LINK_BLUE: u32 = 0x58C4FF;

const COMMITS_PER_PAGE: usize = 6;

#[derive(Clone, Copy, PartialEq, Eq)]
enum Tab {
    News,
    Gm,
    Logs,
}

struct Launcher {
    settings: Settings,
    tab: Tab,
    message: String,
    ipc: ipc::Broker,
    local_server: Option<server::LocalServer>,
    game_online: bool,
    bridge_online: bool,
    server_name: String,
    players: Vec<server::OnlinePlayer>,
    branch: String,
    commits: Vec<changelog::CommitEntry>,
    page: usize,
    gm_output: Vec<String>,
    ipc_logs: Vec<String>,
    server_log_tail: Vec<String>,
    stopping: bool,
    clients: usize,
}

impl Launcher {
    fn log_event(&mut self, entry: impl Into<String>) {
        self.ipc_logs.push(entry.into());
        if self.ipc_logs.len() > 80 {
            let drain = self.ipc_logs.len() - 80;
            self.ipc_logs.drain(..drain);
        }
    }

    fn browse(&mut self, cx: &mut Context<Self>) {
        let selection = cx.prompt_for_paths(PathPromptOptions {
            files: true,
            directories: false,
            multiple: false,
            prompt: Some("Select TERA.exe".into()),
        });
        cx.spawn(async move |view, cx| {
            let Ok(result) = selection.await else { return };
            let _ = view.update(cx, |view, cx| {
                match result {
                    Ok(Some(paths)) => {
                        if let Some(client) = paths.into_iter().next() {
                            match view.settings.set_client(client) {
                                Ok(()) => {
                                    view.message = "Client path saved.".into();
                                    view.log_event(format!(
                                        "[Config] Client set to {}",
                                        view.settings.client_exe_path.display()
                                    ));
                                }
                                Err(error) => view.message = error.to_string(),
                            }
                        }
                    }
                    Ok(None) => {}
                    Err(error) => view.message = error.to_string(),
                }
                cx.notify();
            });
        })
        .detach();
    }

    fn refresh_changelog(&mut self, cx: &mut Context<Self>) {
        let root = self.settings.root.clone();
        let executor = cx.background_executor().clone();
        cx.spawn(async move |view, cx| {
            let (branch, commits) = executor
                .spawn(async move { changelog::load_changelog(&root) })
                .await;
            let _ = view.update(cx, |view, cx| {
                view.branch = branch;
                view.commits = commits;
                view.page = 0;
                cx.notify();
            });
        })
        .detach();
    }

    fn probe_now(&mut self, cx: &mut Context<Self>) {
        let host = self.settings.host.clone();
        let game_port = self.settings.port;
        let status_port = self.settings.status_port;
        let executor = cx.background_executor().clone();
        cx.spawn(async move |view, cx| {
            let (tcp_ok, status) = executor
                .spawn(async move {
                    (
                        server::probe_tcp(&host, game_port),
                        server::status(status_port),
                    )
                })
                .await;
            let _ = view.update(cx, |view, cx| {
                view.game_online = tcp_ok;
                match status {
                    Ok(s) => {
                        view.bridge_online = true;
                        view.server_name = s.server;
                        view.players = s.players;
                    }
                    Err(_) => {
                        view.bridge_online = false;
                        view.players.clear();
                    }
                }
                view.message = format!(
                    "Probe complete: Game :{} {} | GM Bridge :{} {}",
                    game_port,
                    if tcp_ok { "Online" } else { "Offline" },
                    status_port,
                    if view.bridge_online {
                        "Online"
                    } else {
                        "Offline"
                    }
                );
                view.log_event(format!("[Probe] {}", view.message));
                cx.notify();
            });
        })
        .detach();
    }

    fn run_gm(&mut self, command: &'static str, cx: &mut Context<Self>) {
        let port = self.settings.status_port;
        let player = self
            .players
            .first()
            .map(|p| p.name.clone())
            .unwrap_or_default();
        self.gm_output.push(format!("> {command}"));
        let executor = cx.background_executor().clone();
        cx.spawn(async move |view, cx| {
            let reply = executor
                .spawn(async move { server::send_gm_command(port, &player, command) })
                .await;
            let _ = view.update(cx, |view, cx| {
                let line = match reply {
                    Ok(msg) => msg,
                    Err(error) => format!("GM request failed: {error}"),
                };
                view.message = line.clone();
                view.gm_output.push(format!("  {line}"));
                if view.gm_output.len() > 60 {
                    let drop_n = view.gm_output.len() - 60;
                    view.gm_output.drain(..drop_n);
                }
                cx.notify();
            });
        })
        .detach();
    }

    fn poll(&self, cx: &mut Context<Self>) {
        let host = self.settings.host.clone();
        let game_port = self.settings.port;
        let status_port = self.settings.status_port;
        let root = self.settings.root.clone();
        let executor = cx.background_executor().clone();
        cx.spawn(async move |view, cx| {
            loop {
                let h = host.clone();
                let log_root = root.clone();
                let (tcp_ok, status, tail) = executor
                    .spawn(async move {
                        (
                            server::probe_tcp(&h, game_port),
                            server::status(status_port),
                            server::tail_log(&log_root, 18),
                        )
                    })
                    .await;
                if view
                    .update(cx, |view, cx| {
                        view.clients = view.ipc.running();
                        view.game_online = tcp_ok;
                        view.server_log_tail = tail;
                        if let Some(process) = &mut view.local_server {
                            match process.exit_status() {
                                Ok(Some(exit)) => {
                                    view.local_server = None;
                                    view.stopping = false;
                                    let msg = if exit.success() {
                                        "Local server stopped.".into()
                                    } else {
                                        format!(
                                            "Server exited with {exit}. See data/rust_server.log."
                                        )
                                    };
                                    view.message = msg.clone();
                                    view.log_event(format!("[Server] {msg}"));
                                }
                                Ok(None) => {}
                                Err(error) => view.message = error.to_string(),
                            }
                        }
                        if view.stopping {
                            view.bridge_online = false;
                            view.players.clear();
                        } else {
                            match status {
                                Ok(s) => {
                                    view.bridge_online = true;
                                    view.server_name = s.server;
                                    view.players = s.players;
                                }
                                Err(_) => {
                                    view.bridge_online = false;
                                    view.players.clear();
                                }
                            }
                        }
                        cx.notify();
                    })
                    .is_err()
                {
                    break;
                }
                executor.timer(Duration::from_secs(2)).await;
            }
        })
        .detach();
    }
}
fn main() -> Result<(), Box<dyn std::error::Error>> {
    let settings = Settings::load()?;
    let (branch, commits) = changelog::load_changelog(&settings.root);
    let ipc = ipc::Broker::new()?;
    Application::new().run(move |cx: &mut App| {
        let bounds = Bounds::centered(None, size(px(1060.), px(680.)), cx);
        cx.on_window_closed(|cx| {
            if cx.windows().is_empty() {
                cx.quit()
            }
        })
        .detach();
        cx.open_window(
            WindowOptions {
                window_bounds: Some(WindowBounds::Windowed(bounds)),
                ..Default::default()
            },
            move |_, cx| {
                cx.new(move |cx| {
                    let view = Launcher {
                        settings,
                        tab: Tab::News,
                        ipc,
                        message: String::new(),
                        local_server: None,
                        game_online: false,
                        bridge_online: false,
                        server_name: "TeraEmu-115.02".into(),
                        players: Vec::new(),
                        branch,
                        commits,
                        page: 0,
                        gm_output: Vec::new(),
                        ipc_logs: Vec::new(),
                        server_log_tail: Vec::new(),
                        stopping: false,
                        clients: 0,
                    };
                    view.poll(cx);
                    view
                })
            },
        )
        .expect("open launcher window");
        cx.activate(true);
    });
    Ok(())
}
