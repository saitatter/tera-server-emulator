// SPDX-License-Identifier: AGPL-3.0-only
mod ipc;
mod server;
mod settings;
use gpui::{prelude::*, *};
use settings::Settings;
use std::time::Duration;

// TERA Online (Arborea / Valkyon) Dark Theme Palette — 1:1 with Avalonia/DarkBlood layout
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
    commits: Vec<server::CommitEntry>,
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
                .spawn(async move { server::load_changelog(&root) })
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

    fn render_header(&self, cx: &mut Context<Self>) -> impl IntoElement {
        let dot_color = if self.stopping {
            WARN_AMBER
        } else if self.game_online {
            OK_GREEN
        } else if self.local_server.is_some() {
            WARN_AMBER
        } else {
            ERR_RED
        };
        let status_label = if self.stopping {
            "Stopping local server...".into()
        } else if self.game_online {
            format!(
                "{}:{} Online ({} online)",
                self.settings.host,
                self.settings.port,
                self.players.len()
            )
        } else if self.local_server.is_some() {
            format!("{}:{} Starting...", self.settings.host, self.settings.port)
        } else {
            format!("{}:{} Offline", self.settings.host, self.settings.port)
        };
        let client_ready = self.settings.client_exe_path.is_file();
        let sub_status = format!(
            "{} • IPC {}",
            if client_ready {
                "Client Ready"
            } else {
                "Client Not Set"
            },
            if self.clients > 0 {
                format!("Active ({})", self.clients)
            } else {
                "Standby".into()
            }
        );

        div()
            .h(px(68.))
            .px(px(18.))
            .bg(rgb(BG_HEADER))
            .flex()
            .items_center()
            .justify_between()
            .child(
                // Brand & Arborea Emblem
                div()
                    .flex()
                    .items_center()
                    .gap(px(13.))
                    .child(
                        div()
                            .w(px(40.))
                            .h(px(40.))
                            .rounded(px(8.))
                            .bg(rgb(0x132238))
                            .border_1()
                            .border_color(rgb(0x1F4E75))
                            .flex()
                            .items_center()
                            .justify_center()
                            .child(
                                div()
                                    .w(px(18.))
                                    .h(px(18.))
                                    .rounded(px(4.))
                                    .bg(rgb(0x1A3A57))
                                    .border_2()
                                    .border_color(rgb(GOLD))
                                    .flex()
                                    .items_center()
                                    .justify_center()
                                    .child(
                                        div()
                                            .w(px(6.))
                                            .h(px(6.))
                                            .rounded_full()
                                            .bg(rgb(ACCENT_HOVER)),
                                    ),
                            ),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(1.))
                            .child(
                                div()
                                    .text_size(px(19.))
                                    .font_weight(FontWeight::BOLD)
                                    .text_color(rgb(TEXT_MAIN))
                                    .child("TERA ONLINE"),
                            )
                            .child(
                                div()
                                    .text_size(px(10.5))
                                    .font_weight(FontWeight::SEMIBOLD)
                                    .text_color(rgb(GOLD))
                                    .child("OFFLINE SERVER EMULATOR • CUSTOM LAUNCHER"),
                            ),
                    ),
            )
            .child(
                // Center Navigation Tabs
                div()
                    .h_full()
                    .flex()
                    .items_center()
                    .gap(px(2.))
                    .child(
                        nav_tab("tab-news", "NEWS & SERVER", self.tab == Tab::News).on_click(
                            cx.listener(|view, _, _, cx| {
                                view.tab = Tab::News;
                                cx.notify();
                            }),
                        ),
                    )
                    .child(
                        nav_tab("tab-gm", "GM CONSOLE", self.tab == Tab::Gm).on_click(cx.listener(
                            |view, _, _, cx| {
                                view.tab = Tab::Gm;
                                cx.notify();
                            },
                        )),
                    )
                    .child(
                        nav_tab("tab-logs", "IPC & LOGS", self.tab == Tab::Logs).on_click(
                            cx.listener(|view, _, _, cx| {
                                view.tab = Tab::Logs;
                                cx.notify();
                            }),
                        ),
                    ),
            )
            .child(
                // Right Status Pill
                div()
                    .flex()
                    .flex_col()
                    .items_end()
                    .gap(px(4.))
                    .child(
                        div()
                            .px(px(11.))
                            .py(px(4.))
                            .rounded(px(5.))
                            .bg(rgb(0x132336))
                            .border_1()
                            .border_color(rgb(0x1E3A54))
                            .flex()
                            .items_center()
                            .gap(px(7.))
                            .child(div().w(px(8.)).h(px(8.)).rounded_full().bg(rgb(dot_color)))
                            .child(
                                div()
                                    .text_size(px(12.))
                                    .font_weight(FontWeight::SEMIBOLD)
                                    .text_color(rgb(TEXT_MAIN))
                                    .child(status_label),
                            ),
                    )
                    .child(
                        div()
                            .text_size(px(11.))
                            .text_color(rgb(TEXT_DIM))
                            .child(sub_status),
                    ),
            )
    }

    fn render_news_tab(&self, cx: &mut Context<Self>) -> impl IntoElement {
        let total_pages = self.commits.len().div_ceil(COMMITS_PER_PAGE).max(1);
        let page = self.page.min(total_pages - 1);
        let start = page * COMMITS_PER_PAGE;
        let end = (start + COMMITS_PER_PAGE).min(self.commits.len());

        let mut commit_list = div()
            .flex_1()
            .flex()
            .flex_col()
            .gap(px(7.))
            .overflow_hidden();
        if self.commits.is_empty() {
            commit_list = commit_list.child(
                div()
                    .text_size(px(12.))
                    .text_color(rgb(TEXT_MUTED))
                    .child("No git commits found."),
            );
        } else {
            for commit in &self.commits[start..end] {
                commit_list = commit_list.child(
                    div()
                        .px(px(11.))
                        .py(px(8.))
                        .rounded(px(5.))
                        .bg(rgb(BG_CARD_ALT))
                        .border_1()
                        .border_color(rgb(BORDER))
                        .flex()
                        .flex_col()
                        .gap(px(3.))
                        .child(
                            div()
                                .flex()
                                .items_center()
                                .justify_between()
                                .child(
                                    div()
                                        .text_size(px(11.5))
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .text_color(rgb(LINK_BLUE))
                                        .child(commit.hash.clone()),
                                )
                                .child(
                                    div()
                                        .text_size(px(11.))
                                        .text_color(rgb(TEXT_MUTED))
                                        .child(commit.date.clone()),
                                ),
                        )
                        .child(
                            div()
                                .text_size(px(12.5))
                                .text_color(rgb(TEXT_MAIN))
                                .truncate()
                                .child(commit.subject.clone()),
                        ),
                );
            }
        }

        let mut pagination = div().flex().items_center().gap(px(5.));
        pagination = pagination.child(page_btn("pg-prev", "<", false).on_click(cx.listener(
            |view, _, _, cx| {
                view.page = view.page.saturating_sub(1);
                cx.notify();
            },
        )));
        for p in 0..total_pages.min(6) {
            let label = format!("{}", p + 1);
            let id = match p {
                0 => "pg-0",
                1 => "pg-1",
                2 => "pg-2",
                3 => "pg-3",
                4 => "pg-4",
                _ => "pg-5",
            };
            pagination = pagination.child(page_btn(id, label, p == page).on_click(cx.listener(
                move |view, _, _, cx| {
                    view.page = p;
                    cx.notify();
                },
            )));
        }
        pagination = pagination.child(page_btn("pg-next", ">", false).on_click(cx.listener(
            move |view, _, _, cx| {
                if view.page + 1 < total_pages {
                    view.page += 1;
                    cx.notify();
                }
            },
        )));

        let accounts = self.settings.multibox_accounts();
        let queue_text = format!(
            "Launch queue ({} {}): {}",
            accounts.len(),
            if accounts.len() == 1 {
                "client"
            } else {
                "clients"
            },
            accounts.join(", ")
        );
        let online_summary = if self.players.is_empty() {
            "Online characters: none".into()
        } else {
            let names: Vec<String> = self
                .players
                .iter()
                .map(|p| format!("{} (Lv.{})", p.name, p.level))
                .collect();
            format!("Online characters: {}", names.join(", "))
        };
        let probe_line = format!(
            "Game :{} {} | GM Bridge :{} {}",
            self.settings.port,
            if self.game_online {
                "Online"
            } else {
                "Offline"
            },
            self.settings.status_port,
            if self.bridge_online {
                "Online"
            } else {
                "Offline"
            }
        );

        let left_card = card()
            .flex_grow()
            .w(px(585.))
            .h_full()
            .flex()
            .flex_col()
            .gap(px(10.))
            .child(
                div()
                    .flex()
                    .items_center()
                    .justify_between()
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .gap(px(8.))
                            .child(section_title("RELEASE CHANGELOG"))
                            .child(
                                div()
                                    .text_size(px(11.5))
                                    .text_color(rgb(TEXT_MUTED))
                                    .child(format!("({} commits)", self.commits.len())),
                            ),
                    )
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .gap(px(8.))
                            .child(
                                div()
                                    .px(px(9.))
                                    .py(px(3.))
                                    .rounded(px(4.))
                                    .bg(rgb(0x132D2E))
                                    .border_1()
                                    .border_color(rgb(0x1F5654))
                                    .text_size(px(11.5))
                                    .font_weight(FontWeight::SEMIBOLD)
                                    .text_color(rgb(OK_GREEN))
                                    .child(self.branch.clone()),
                            )
                            .child(secondary_btn("refresh-log", "Refresh").on_click(
                                cx.listener(|view, _, _, cx| view.refresh_changelog(cx)),
                            )),
                    ),
            )
            .child(commit_list)
            .child(
                div()
                    .flex()
                    .items_center()
                    .justify_between()
                    .child(pagination)
                    .child(
                        div()
                            .text_size(px(11.5))
                            .text_color(rgb(TEXT_MUTED))
                            .child(format!("Page {}/{}", page + 1, total_pages)),
                    ),
            );

        let lang = self.settings.language.as_str();
        let right_col = div()
            .w(px(420.))
            .h_full()
            .flex()
            .flex_col()
            .gap(px(12.))
            .child(
                // Card 1: SERVER CONNECTION
                card()
                    .flex()
                    .flex_col()
                    .gap(px(9.))
                    .child(section_title("SERVER CONNECTION"))
                    .child(
                        div()
                            .flex()
                            .flex_col()
                            .child(field_label("Server IP / Host"))
                            .child(input_box(self.settings.host.clone())),
                    )
                    .child(
                        div()
                            .flex()
                            .gap(px(10.))
                            .child(
                                div()
                                    .flex_1()
                                    .flex()
                                    .flex_col()
                                    .child(field_label("Game Port"))
                                    .child(input_box(self.settings.port.to_string())),
                            )
                            .child(
                                div()
                                    .flex_1()
                                    .flex()
                                    .flex_col()
                                    .child(field_label("Language"))
                                    .child(
                                        div()
                                            .flex()
                                            .gap(px(4.))
                                            .child(
                                                lang_btn("lang-eur", "EUR", lang == "EUR")
                                                    .on_click(cx.listener(|v, _, _, cx| {
                                                        let _ = v.settings.set_language("EUR");
                                                        cx.notify();
                                                    })),
                                            )
                                            .child(
                                                lang_btn("lang-usa", "USA", lang == "USA")
                                                    .on_click(cx.listener(|v, _, _, cx| {
                                                        let _ = v.settings.set_language("USA");
                                                        cx.notify();
                                                    })),
                                            )
                                            .child(
                                                lang_btn("lang-ger", "GER", lang == "GER")
                                                    .on_click(cx.listener(|v, _, _, cx| {
                                                        let _ = v.settings.set_language("GER");
                                                        cx.notify();
                                                    })),
                                            ),
                                    ),
                            ),
                    )
                    .child(
                        div()
                            .flex()
                            .gap(px(10.))
                            .child(
                                div()
                                    .flex_1()
                                    .flex()
                                    .flex_col()
                                    .child(field_label("Account Name"))
                                    .child(input_box(self.settings.account.clone())),
                            )
                            .child(
                                div()
                                    .flex_1()
                                    .flex()
                                    .flex_col()
                                    .child(field_label("Clients (1-4)"))
                                    .child(
                                        div()
                                            .flex()
                                            .items_center()
                                            .gap(px(5.))
                                            .child(page_btn("mb-dec", "-", false).on_click(
                                                cx.listener(|v, _, _, cx| {
                                                    let n = v
                                                        .settings
                                                        .client_count
                                                        .saturating_sub(1)
                                                        .max(1);
                                                    let _ = v.settings.set_client_count(n);
                                                    cx.notify();
                                                }),
                                            ))
                                            .child(
                                                div()
                                                    .flex_1()
                                                    .px(px(8.))
                                                    .py(px(4.))
                                                    .rounded(px(4.))
                                                    .bg(rgb(BG_INPUT))
                                                    .border_1()
                                                    .border_color(rgb(BORDER))
                                                    .flex()
                                                    .justify_center()
                                                    .text_size(px(13.))
                                                    .child(self.settings.client_count.to_string()),
                                            )
                                            .child(page_btn("mb-inc", "+", false).on_click(
                                                cx.listener(|v, _, _, cx| {
                                                    let n = (v.settings.client_count + 1).min(4);
                                                    let _ = v.settings.set_client_count(n);
                                                    cx.notify();
                                                }),
                                            )),
                                    ),
                            ),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_col()
                            .child(field_label("Client Executable (TERA.exe)"))
                            .child(
                                div()
                                    .flex()
                                    .gap(px(8.))
                                    .items_center()
                                    .child(
                                        input_box(
                                            self.settings.client_exe_path.display().to_string(),
                                        )
                                        .flex_1(),
                                    )
                                    .child(
                                        secondary_btn("browse", "Browse").on_click(
                                            cx.listener(|view, _, _, cx| view.browse(cx)),
                                        ),
                                    ),
                            ),
                    )
                    .child(
                        div()
                            .flex()
                            .gap(px(10.))
                            .pt(px(2.))
                            .child(
                                secondary_btn("test-srv", "Test Server")
                                    .flex_1()
                                    .on_click(cx.listener(|view, _, _, cx| view.probe_now(cx))),
                            )
                            .child(if self.local_server.is_some() {
                                secondary_btn("toggle-srv", "Stop Local Server")
                                    .flex_1()
                                    .on_click(cx.listener(|view, _, _, cx| {
                                        if let Some(srv) = &mut view.local_server {
                                            srv.stop();
                                            view.stopping = true;
                                            view.log_event("[Server] Stopping local server...");
                                            cx.notify();
                                        }
                                    }))
                            } else {
                                secondary_btn("toggle-srv", "Start Local Server")
                                    .flex_1()
                                    .on_click(cx.listener(|view, _, _, cx| {
                                        match server::LocalServer::start(&view.settings) {
                                            Ok(srv) => {
                                                view.local_server = Some(srv);
                                                view.message =
                                                    "Starting local Rust server...".into();
                                                view.log_event("[Server] Started tera-server.exe");
                                            }
                                            Err(error) => {
                                                view.message = error.to_string();
                                                view.log_event(format!(
                                                    "[Server] Start failed: {error}"
                                                ));
                                            }
                                        }
                                        cx.notify();
                                    }))
                            }),
                    )
                    .child(
                        div()
                            .text_size(px(11.5))
                            .text_color(rgb(TEXT_DIM))
                            .child(probe_line),
                    ),
            )
            .child(
                // Card 2: MULTIBOX & SESSIONS
                card()
                    .flex_1()
                    .flex()
                    .flex_col()
                    .gap(px(8.))
                    .child(section_title("MULTIBOX & SESSIONS"))
                    .child(
                        div()
                            .text_size(px(12.))
                            .text_color(rgb(TEXT_MAIN))
                            .child(queue_text),
                    )
                    .child(
                        div()
                            .p(px(10.))
                            .rounded(px(4.))
                            .bg(rgb(BG_CARD_ALT))
                            .border_1()
                            .border_color(rgb(BORDER))
                            .flex()
                            .flex_col()
                            .gap(px(4.))
                            .child(
                                div()
                                    .text_size(px(12.))
                                    .text_color(rgb(TEXT_DIM))
                                    .child(format!("Active TERA.exe processes: {}", self.clients)),
                            )
                            .child(
                                div()
                                    .text_size(px(12.))
                                    .text_color(rgb(TEXT_DIM))
                                    .child(online_summary),
                            ),
                    ),
            );

        div()
            .size_full()
            .flex()
            .gap(px(14.))
            .child(left_card)
            .child(right_col)
    }

    fn render_gm_tab(&self, cx: &mut Context<Self>) -> impl IntoElement {
        let target_label = self
            .players
            .first()
            .map(|p| format!("{} (Lv.{})", p.name, p.level))
            .unwrap_or_else(|| "No online player".into());
        let mut output_box = div()
            .flex_1()
            .p(px(12.))
            .rounded(px(4.))
            .bg(rgb(BG_CONSOLE))
            .border_1()
            .border_color(rgb(BORDER))
            .flex()
            .flex_col()
            .gap(px(4.))
            .overflow_hidden()
            .text_size(px(12.5))
            .text_color(rgb(TEXT_MAIN));
        if self.gm_output.is_empty() {
            output_box = output_box.child(div().text_color(rgb(TEXT_MUTED)).child(
                "Click a quick command chip above to send a live command to the Rust server.",
            ));
        } else {
            for line in self.gm_output.iter().rev().take(20).rev() {
                output_box = output_box.child(div().truncate().child(line.clone()));
            }
        }

        card()
            .size_full()
            .flex()
            .flex_col()
            .gap(px(12.))
            .child(
                div()
                    .flex()
                    .items_center()
                    .justify_between()
                    .child(
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(2.))
                            .child(section_title("GM COMMAND CONSOLE"))
                            .child(
                                div()
                                    .text_size(px(11.5))
                                    .text_color(rgb(TEXT_MUTED))
                                    .child(format!(
                                        "Sends live commands to the local server GM Bridge (http://127.0.0.1:{}/api/gm/command).",
                                        self.settings.status_port
                                    )),
                            ),
                    )
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .gap(px(8.))
                            .child(
                                div()
                                    .text_size(px(12.))
                                    .text_color(rgb(TEXT_DIM))
                                    .child(format!("Target: {target_label}")),
                            )
                            .child(
                                secondary_btn("gm-refresh", "Refresh")
                                    .on_click(cx.listener(|view, _, _, cx| view.probe_now(cx))),
                            ),
                    ),
            )
            .child(
                div()
                    .flex()
                    .flex_wrap()
                    .gap(px(6.))
                    .child(chip_btn("chip-gold", "!gold 100000").on_click(cx.listener(
                        |v, _, _, cx| v.run_gm("!gold 100000", cx),
                    )))
                    .child(chip_btn("chip-pot", "!item 6550 5").on_click(cx.listener(
                        |v, _, _, cx| v.run_gm("!item 6550 5", cx),
                    )))
                    .child(chip_btn("chip-mail", "!mail 6550 5 1000").on_click(cx.listener(
                        |v, _, _, cx| v.run_gm("!mail 6550 5 1000", cx),
                    )))
                    .child(chip_btn("chip-ann", "!announce Welcome to TeraEmu!").on_click(
                        cx.listener(|v, _, _, cx| {
                            v.run_gm("!announce Welcome to TeraEmu!", cx)
                        }),
                    )),
            )
            .child(output_box)
    }

    fn render_logs_tab(&self, cx: &mut Context<Self>) -> impl IntoElement {
        let mut console = div()
            .flex_1()
            .p(px(12.))
            .rounded(px(4.))
            .bg(rgb(BG_CONSOLE))
            .border_1()
            .border_color(rgb(BORDER))
            .flex()
            .flex_col()
            .gap(px(3.))
            .overflow_hidden()
            .text_size(px(12.))
            .text_color(rgb(TEXT_DIM));
        if self.ipc_logs.is_empty() && self.server_log_tail.is_empty() {
            console = console.child(
                div()
                    .text_color(rgb(TEXT_MUTED))
                    .child("No IPC or server log entries yet."),
            );
        } else {
            for line in &self.ipc_logs {
                console = console.child(
                    div()
                        .text_color(rgb(LINK_BLUE))
                        .truncate()
                        .child(line.clone()),
                );
            }
            for line in &self.server_log_tail {
                console = console.child(div().truncate().child(line.clone()));
            }
        }

        card()
            .size_full()
            .flex()
            .flex_col()
            .gap(px(10.))
            .child(
                div()
                    .flex()
                    .items_center()
                    .justify_between()
                    .child(
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(2.))
                            .child(section_title("WM_COPYDATA IPC & LAUNCHER LOGS"))
                            .child(
                                div()
                                    .text_size(px(11.5))
                                    .text_color(rgb(TEXT_MUTED))
                                    .child("Live client IPC handshakes (LAUNCHER_CLASS) and local Rust server output (data/rust_server.log)."),
                            ),
                    )
                    .child(
                        secondary_btn("clear-logs", "Clear Logs").on_click(cx.listener(
                            |view, _, _, cx| {
                                view.ipc_logs.clear();
                                cx.notify();
                            },
                        )),
                    ),
            )
            .child(console)
    }

    fn render_footer(&self, cx: &mut Context<Self>) -> impl IntoElement {
        let footer_text = if self.message.is_empty() {
            "Config: data/launcher_config.json".into()
        } else {
            format!("Config: data/launcher_config.json  •  {}", self.message)
        };
        let play_label = if self.settings.client_count > 1 {
            format!("▶  PLAY TERA ({}x)", self.settings.client_count)
        } else {
            "▶  PLAY TERA".into()
        };

        div()
            .px(px(16.))
            .py(px(11.))
            .bg(rgb(BG_HEADER))
            .border_t_1()
            .border_color(rgb(BORDER))
            .flex()
            .items_center()
            .justify_between()
            .child(
                div()
                    .text_size(px(11.5))
                    .text_color(rgb(TEXT_MUTED))
                    .truncate()
                    .child(footer_text),
            )
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(10.))
                    .child(
                        secondary_btn("save-cfg", "Save Config").on_click(cx.listener(
                            |view, _, _, cx| {
                                view.message = match view.settings.save_all() {
                                    Ok(()) => "Configuration saved.".into(),
                                    Err(error) => error.to_string(),
                                };
                                cx.notify();
                            },
                        )),
                    )
                    .child(
                        secondary_btn("stop-clients", "Stop Clients").on_click(cx.listener(
                            |view, _, _, cx| {
                                view.message = match view.ipc.stop_clients() {
                                    Ok(()) => "Sent stop to launched clients.".into(),
                                    Err(error) => error.to_string(),
                                };
                                view.log_event(format!("[IPC] {}", view.message));
                                cx.notify();
                            },
                        )),
                    )
                    .child(play_btn("play-tera", play_label).on_click(cx.listener(
                        |view, _, _, cx| {
                            view.message = match view.ipc.launch_multibox(&view.settings) {
                                Ok(ids) => format!("Launched {} client(s): {ids:?}", ids.len()),
                                Err(error) => error.to_string(),
                            };
                            view.clients = view.ipc.running();
                            view.log_event(format!("[IPC] {}", view.message));
                            cx.notify();
                        },
                    ))),
            )
    }
}

fn card() -> Div {
    div()
        .p(px(14.))
        .rounded(px(6.))
        .bg(rgb(BG_CARD))
        .border_1()
        .border_color(rgb(BORDER))
}

fn section_title(text: &'static str) -> Div {
    div()
        .text_size(px(12.5))
        .font_weight(FontWeight::BOLD)
        .text_color(rgb(GOLD))
        .child(text)
}

fn field_label(text: &'static str) -> Div {
    div()
        .text_size(px(11.5))
        .text_color(rgb(TEXT_DIM))
        .mb(px(4.))
        .child(text)
}

fn input_box(value: String) -> Div {
    div()
        .px(px(9.))
        .py(px(6.))
        .rounded(px(4.))
        .bg(rgb(BG_INPUT))
        .border_1()
        .border_color(rgb(BORDER))
        .text_size(px(13.))
        .text_color(rgb(TEXT_MAIN))
        .truncate()
        .child(value)
}

fn nav_tab(id: &'static str, label: &'static str, active: bool) -> Stateful<Div> {
    let bg = if active { 0x1B273D } else { BG_HEADER };
    let fg = if active { TEXT_MAIN } else { TEXT_DIM };
    div()
        .id(id)
        .cursor_pointer()
        .px(px(18.))
        .h_full()
        .bg(rgb(bg))
        .text_color(rgb(fg))
        .text_size(px(12.5))
        .font_weight(FontWeight::SEMIBOLD)
        .flex()
        .items_center()
        .hover(|s| s.bg(rgb(0x182235)).text_color(rgb(TEXT_MAIN)))
        .child(label)
}

fn secondary_btn(id: &'static str, label: &'static str) -> Stateful<Div> {
    div()
        .id(id)
        .cursor_pointer()
        .px(px(14.))
        .py(px(7.))
        .rounded(px(4.))
        .bg(rgb(0x212B40))
        .border_1()
        .border_color(rgb(BORDER))
        .text_size(px(12.5))
        .font_weight(FontWeight::SEMIBOLD)
        .text_color(rgb(TEXT_MAIN))
        .flex()
        .items_center()
        .justify_center()
        .hover(|s| s.bg(rgb(0x2B3854)).border_color(rgb(0x3E547A)))
        .child(label)
}

fn play_btn(id: &'static str, label: String) -> Stateful<Div> {
    div()
        .id(id)
        .cursor_pointer()
        .px(px(22.))
        .py(px(9.))
        .rounded(px(4.))
        .bg(rgb(ACCENT))
        .text_size(px(14.))
        .font_weight(FontWeight::BOLD)
        .text_color(rgb(0x07131E))
        .flex()
        .items_center()
        .justify_center()
        .hover(|s| s.bg(rgb(ACCENT_HOVER)))
        .child(label)
}

fn page_btn(id: &'static str, label: impl Into<SharedString>, active: bool) -> Stateful<Div> {
    let (bg, fg, border) = if active {
        (ACCENT, 0x06121C, ACCENT)
    } else {
        (0x1F293D, TEXT_DIM, BORDER)
    };
    div()
        .id(id)
        .cursor_pointer()
        .min_w(px(28.))
        .h(px(26.))
        .px(px(6.))
        .rounded(px(3.))
        .bg(rgb(bg))
        .border_1()
        .border_color(rgb(border))
        .text_size(px(12.))
        .font_weight(FontWeight::SEMIBOLD)
        .text_color(rgb(fg))
        .flex()
        .items_center()
        .justify_center()
        .child(label.into())
}

fn lang_btn(id: &'static str, label: &'static str, active: bool) -> Stateful<Div> {
    let (bg, fg, border) = if active {
        (ACCENT, 0x06121C, ACCENT)
    } else {
        (BG_INPUT, TEXT_DIM, BORDER)
    };
    div()
        .id(id)
        .cursor_pointer()
        .flex_1()
        .py(px(5.))
        .rounded(px(4.))
        .bg(rgb(bg))
        .border_1()
        .border_color(rgb(border))
        .text_size(px(11.5))
        .font_weight(FontWeight::SEMIBOLD)
        .text_color(rgb(fg))
        .flex()
        .items_center()
        .justify_center()
        .child(label)
}

fn chip_btn(id: &'static str, label: &'static str) -> Stateful<Div> {
    div()
        .id(id)
        .cursor_pointer()
        .px(px(10.))
        .py(px(5.))
        .rounded(px(4.))
        .bg(rgb(0x1B2538))
        .border_1()
        .border_color(rgb(0x2A3C5A))
        .text_size(px(12.))
        .text_color(rgb(LINK_BLUE))
        .hover(|s| s.bg(rgb(0x25344E)))
        .child(label)
}

impl Render for Launcher {
    fn render(&mut self, _: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        div()
            .size_full()
            .bg(rgb(BG_DARK))
            .text_color(rgb(TEXT_MAIN))
            .flex()
            .flex_col()
            .child(self.render_header(cx))
            // 2px Arcane Cyan Accent Divider
            .child(div().h(px(2.)).w_full().bg(rgb(ACCENT)))
            // Main Tab Content
            .child(
                div()
                    .flex_1()
                    .p(px(14.))
                    .overflow_hidden()
                    .child(match self.tab {
                        Tab::News => self.render_news_tab(cx).into_any_element(),
                        Tab::Gm => self.render_gm_tab(cx).into_any_element(),
                        Tab::Logs => self.render_logs_tab(cx).into_any_element(),
                    }),
            )
            // Bottom Footer Bar
            .child(self.render_footer(cx))
    }
}

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let settings = Settings::load()?;
    let (branch, commits) = server::load_changelog(&settings.root);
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
