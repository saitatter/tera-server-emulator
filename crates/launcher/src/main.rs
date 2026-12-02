// SPDX-License-Identifier: AGPL-3.0-only
mod ipc;
mod server;
mod settings;
use gpui::{prelude::*, *};
use settings::Settings;
use std::time::Duration;

struct Launcher {
    settings: Settings,
    message: String,
    ipc: ipc::Broker,
    local_server: Option<server::LocalServer>,
    local_status: String,
    players: Vec<server::OnlinePlayer>,
    log_tail: Vec<String>,
    stopping: bool,
    clients: usize,
}

impl Launcher {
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
                            view.message = match view.settings.set_client(client) {
                                Ok(()) => "Client path saved.".into(),
                                Err(error) => error.to_string(),
                            };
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

    fn run_gm(&mut self, command: &'static str, cx: &mut Context<Self>) {
        let port = self.settings.status_port;
        let player = self
            .players
            .first()
            .map(|p| p.name.clone())
            .unwrap_or_default();
        let executor = cx.background_executor().clone();
        cx.spawn(async move |view, cx| {
            let reply = executor
                .spawn(async move { server::send_gm_command(port, &player, command) })
                .await;
            let _ = view.update(cx, |view, cx| {
                view.message = match reply {
                    Ok(msg) => msg,
                    Err(error) => format!("GM request failed: {error}"),
                };
                cx.notify();
            });
        })
        .detach();
    }

    fn poll(&self, cx: &mut Context<Self>) {
        let port = self.settings.status_port;
        let root = self.settings.root.clone();
        let executor = cx.background_executor().clone();
        cx.spawn(async move |view, cx| {
            loop {
                let log_root = root.clone();
                let (status, tail) = executor
                    .spawn(async move { (server::status(port), server::tail_log(&log_root, 5)) })
                    .await;
                if view
                    .update(cx, |view, cx| {
                        view.clients = view.ipc.running();
                        view.log_tail = tail;
                        if let Some(process) = &mut view.local_server {
                            match process.exit_status() {
                                Ok(Some(exit)) => {
                                    view.local_server = None;
                                    view.stopping = false;
                                    view.message = if exit.success() {
                                        "Local server stopped.".into()
                                    } else {
                                        format!(
                                            "Server exited with {exit}. See data/rust_server.log."
                                        )
                                    };
                                }
                                Ok(None) => {}
                                Err(error) => view.message = error.to_string(),
                            }
                        }
                        view.local_status = if view.stopping {
                            view.players.clear();
                            "Stopping local server".into()
                        } else {
                            match status {
                                Ok(status) => {
                                    let text =
                                        format!("{} · {} online", status.server, status.online);
                                    view.players = status.players;
                                    text
                                }
                                Err(_) if view.local_server.is_some() => {
                                    view.players.clear();
                                    "Waiting for local server".into()
                                }
                                Err(_) => {
                                    view.players.clear();
                                    "Local server offline".into()
                                }
                            }
                        };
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

fn button(id: &'static str, label: impl Into<SharedString>, primary: bool) -> Stateful<Div> {
    let color = if primary { 0x9fe0c8 } else { 0x253a45 };
    let text = if primary { 0x102e29 } else { 0xf3eee6 };
    div()
        .id(id)
        .cursor_pointer()
        .rounded_md()
        .px_3()
        .py_2()
        .text_sm()
        .bg(rgb(color))
        .text_color(rgb(text))
        .hover(|style| style.opacity(0.85))
        .child(label.into())
}

impl Render for Launcher {
    fn render(&mut self, _: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let count = self.settings.client_count;
        let play_label = if count > 1 {
            format!("Play ({count}x)")
        } else {
            "Play".into()
        };
        let mut roster = div().flex().flex_wrap().gap_2();
        for player in &self.players {
            roster = roster.child(
                div()
                    .px_2()
                    .py_1()
                    .rounded_sm()
                    .bg(rgb(0x223845))
                    .text_xs()
                    .child(format!(
                        "{} · Lv.{} · Zone {}",
                        player.name, player.level, player.zone
                    )),
            );
        }
        let mut logs = div()
            .flex()
            .flex_col()
            .gap_1()
            .rounded_md()
            .p_3()
            .bg(rgb(0x0f1b24))
            .text_xs()
            .text_color(rgb(0x9cb3bc));
        if self.log_tail.is_empty() {
            logs = logs.child("No server log entries yet.");
        } else {
            for line in &self.log_tail {
                logs = logs.child(div().truncate().child(line.clone()));
            }
        }

        div()
            .size_full()
            .p_6()
            .flex()
            .flex_col()
            .gap_4()
            .bg(rgb(0x14232e))
            .text_color(rgb(0xf3eee6))
            .child(
                div()
                    .flex()
                    .items_center()
                    .justify_between()
                    .child(div().text_2xl().child("TERA Launcher (Rust / GPUI)"))
                    .child(div().text_sm().text_color(rgb(0xb7c9d0)).child(format!(
                        "{} · {}:{}",
                        self.settings.account, self.settings.host, self.settings.port
                    ))),
            )
            .child(
                div()
                    .flex()
                    .flex_col()
                    .gap_2()
                    .rounded_md()
                    .p_4()
                    .bg(rgb(0x1b2e39))
                    .child(
                        div()
                            .text_xs()
                            .text_color(rgb(0xb7c9d0))
                            .child("Client executable"),
                    )
                    .child(
                        div()
                            .text_sm()
                            .truncate()
                            .child(self.settings.client_exe_path.display().to_string()),
                    )
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .gap_2()
                            .child(button("play", play_label, true).on_click(cx.listener(
                                |view, _, _, cx| {
                                    view.message = match view.ipc.launch_multibox(&view.settings) {
                                        Ok(ids) => {
                                            format!("Started {} client(s): {ids:?}.", ids.len())
                                        }
                                        Err(error) => error.to_string(),
                                    };
                                    view.clients = view.ipc.running();
                                    cx.notify();
                                },
                            )))
                            .child(
                                button("browse", "Browse…", false)
                                    .on_click(cx.listener(|view, _, _, cx| view.browse(cx))),
                            )
                            .child(button("mb-1", "1x", count == 1).on_click(cx.listener(
                                |view, _, _, cx| {
                                    let _ = view.settings.set_client_count(1);
                                    cx.notify();
                                },
                            )))
                            .child(button("mb-2", "2x", count == 2).on_click(cx.listener(
                                |view, _, _, cx| {
                                    let _ = view.settings.set_client_count(2);
                                    cx.notify();
                                },
                            )))
                            .child(button("mb-3", "3x", count == 3).on_click(cx.listener(
                                |view, _, _, cx| {
                                    let _ = view.settings.set_client_count(3);
                                    cx.notify();
                                },
                            )))
                            .child(button("mb-4", "4x", count == 4).on_click(cx.listener(
                                |view, _, _, cx| {
                                    let _ = view.settings.set_client_count(4);
                                    cx.notify();
                                },
                            )))
                            .when(self.clients > 0, |row| {
                                row.child(button("stop-clients", "Stop clients", false).on_click(
                                    cx.listener(|view, _, _, cx| {
                                        view.message = match view.ipc.stop_clients() {
                                            Ok(()) => "Sent stop to launched clients.".into(),
                                            Err(error) => error.to_string(),
                                        };
                                        cx.notify();
                                    }),
                                ))
                            }),
                    ),
            )
            .child(
                div()
                    .flex()
                    .flex_col()
                    .gap_2()
                    .rounded_md()
                    .p_4()
                    .bg(rgb(0x1b2e39))
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .justify_between()
                            .child(self.local_status.clone())
                            .when(!self.stopping, |row| {
                                if self.local_server.is_some() {
                                    row.child(
                                        button("stop-server", "Stop local server", false).on_click(
                                            cx.listener(|view, _, _, cx| {
                                                if let Some(server) = &mut view.local_server {
                                                    server.stop();
                                                    view.stopping = true;
                                                    view.local_status =
                                                        "Stopping local server".into();
                                                    cx.notify();
                                                }
                                            }),
                                        ),
                                    )
                                } else {
                                    row.child(
                                        button("start-server", "Start local server", false)
                                            .on_click(cx.listener(|view, _, _, cx| {
                                                match server::LocalServer::start(&view.settings) {
                                                    Ok(server) => {
                                                        view.local_server = Some(server);
                                                        view.local_status =
                                                            "Waiting for local server".into();
                                                        view.message.clear();
                                                    }
                                                    Err(error) => view.message = error.to_string(),
                                                }
                                                cx.notify();
                                            })),
                                    )
                                }
                            }),
                    )
                    .when(!self.players.is_empty(), |card| card.child(roster)),
            )
            .child(
                div()
                    .flex()
                    .flex_col()
                    .gap_2()
                    .rounded_md()
                    .p_4()
                    .bg(rgb(0x1b2e39))
                    .child(
                        div()
                            .text_xs()
                            .text_color(rgb(0xb7c9d0))
                            .child("GM Console (localhost bridge)"),
                    )
                    .child(
                        div()
                            .flex()
                            .gap_2()
                            .child(button("gm-gold", "+100k Copper", false).on_click(
                                cx.listener(|view, _, _, cx| view.run_gm("!gold 100000", cx)),
                            ))
                            .child(button("gm-potions", "Mail 5x Potions", false).on_click(
                                cx.listener(|view, _, _, cx| view.run_gm("!mail 6550 5 1000", cx)),
                            ))
                            .child(
                                button("gm-announce", "Announce", false).on_click(cx.listener(
                                    |view, _, _, cx| {
                                        view.run_gm("!announce Welcome to TeraEmu Rust!", cx)
                                    },
                                )),
                            ),
                    ),
            )
            .child(logs)
            .child(
                div()
                    .text_sm()
                    .text_color(rgb(0x9fe0c8))
                    .child(self.message.clone()),
            )
    }
}

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let settings = Settings::load()?;
    let ipc = ipc::Broker::new()?;
    Application::new().run(move |cx: &mut App| {
        let bounds = Bounds::centered(None, size(px(740.), px(580.)), cx);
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
                        ipc,
                        message: String::new(),
                        local_server: None,
                        local_status: "Checking local server".into(),
                        players: Vec::new(),
                        log_tail: Vec::new(),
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
