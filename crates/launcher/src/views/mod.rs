// SPDX-License-Identifier: AGPL-3.0-only
use super::*;
mod components;
mod gm;
mod logs;
mod news;
use components::*;
impl Launcher {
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
            "{} â€¢ IPC {}",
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
                                    .child("OFFLINE SERVER EMULATOR â€¢ CUSTOM LAUNCHER"),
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

    fn render_footer(&self, cx: &mut Context<Self>) -> impl IntoElement {
        let footer_text = if self.message.is_empty() {
            "Config: data/launcher_config.json".into()
        } else {
            format!("Config: data/launcher_config.json  â€¢  {}", self.message)
        };
        let play_label = if self.settings.client_count > 1 {
            format!("â–¶  PLAY TERA ({}x)", self.settings.client_count)
        } else {
            "â–¶  PLAY TERA".into()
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
