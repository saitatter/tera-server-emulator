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

    fn poll(&self, cx: &mut Context<Self>) {
        let port = self.settings.status_port;
        let executor = cx.background_executor().clone();
        cx.spawn(async move |view, cx| {
            loop {
                let status = executor.spawn(async move { server::status(port) }).await;
                if view
                    .update(cx, |view, cx| {
                        view.clients = view.ipc.running();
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
                            "Stopping local server".into()
                        } else {
                            match status {
                                Ok(status) => {
                                    format!("{} · {} online", status.server, status.online)
                                }
                                Err(_) if view.local_server.is_some() => {
                                    "Waiting for local server".into()
                                }
                                Err(_) => "Local server offline".into(),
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

fn button(id: &'static str, label: &'static str, primary: bool) -> Stateful<Div> {
    let color = if primary { 0x9fe0c8 } else { 0x253a45 };
    let text = if primary { 0x102e29 } else { 0xf3eee6 };
    div()
        .id(id)
        .cursor_pointer()
        .rounded_md()
        .px_4()
        .py_2()
        .bg(rgb(color))
        .text_color(rgb(text))
        .hover(|style| style.opacity(0.85))
        .child(label)
}

impl Render for Launcher {
    fn render(&mut self, _: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        div()
            .size_full()
            .p_8()
            .flex()
            .flex_col()
            .gap_5()
            .bg(rgb(0x14232e))
            .text_color(rgb(0xf3eee6))
            .child(div().text_3xl().child("TERA Launcher"))
            .child(div().text_color(rgb(0xb7c9d0)).child(format!(
                "{} · {}:{}",
                self.settings.account, self.settings.host, self.settings.port
            )))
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
                            .text_sm()
                            .text_color(rgb(0xb7c9d0))
                            .child("Client executable"),
                    )
                    .child(
                        div()
                            .truncate()
                            .child(self.settings.client_exe_path.display().to_string()),
                    )
                    .child(
                        div()
                            .flex()
                            .gap_2()
                            .child(button("play", "Play", true).on_click(cx.listener(
                                |view, _, _, cx| {
                                    view.message = match view.ipc.launch(&view.settings) {
                                        Ok(id) => format!("Started client {id}."),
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
                    .items_center()
                    .justify_between()
                    .child(self.local_status.clone())
                    .when(!self.stopping, |row| {
                        if self.local_server.is_some() {
                            row.child(button("stop-server", "Stop local server", false).on_click(
                                cx.listener(|view, _, _, cx| {
                                    if let Some(server) = &mut view.local_server {
                                        server.stop();
                                        view.stopping = true;
                                        view.local_status = "Stopping local server".into();
                                        cx.notify();
                                    }
                                }),
                            ))
                        } else {
                            row.child(
                                button("start-server", "Start local server", false).on_click(
                                    cx.listener(|view, _, _, cx| {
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
                                    }),
                                ),
                            )
                        }
                    }),
            )
            .child(
                div()
                    .text_sm()
                    .text_color(rgb(0xb7c9d0))
                    .child(self.message.clone()),
            )
    }
}

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let settings = Settings::load()?;
    let ipc = ipc::Broker::new()?;
    Application::new().run(move |cx: &mut App| {
        let bounds = Bounds::centered(None, size(px(620.), px(390.)), cx);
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
