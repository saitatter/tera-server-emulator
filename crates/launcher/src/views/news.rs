// SPDX-License-Identifier: AGPL-3.0-only
use super::*;
impl Launcher {
    pub(super) fn render_news_tab(&self, cx: &mut Context<Self>) -> impl IntoElement {
        let right_col = div()
            .w(px(420.))
            .h_full()
            .flex()
            .flex_col()
            .gap(px(12.))
            .child(self.server_connection(cx))
            .child(self.sessions());
        div()
            .size_full()
            .flex()
            .gap(px(14.))
            .child(self.changelog(cx))
            .child(right_col)
    }
    fn changelog(&self, cx: &mut Context<Self>) -> Div {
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

        card()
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
            )
    }
    fn server_connection(&self, cx: &mut Context<Self>) -> Div {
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
        let lang = self.settings.language.as_str();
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
                                    .child(lang_btn("lang-eur", "EUR", lang == "EUR").on_click(
                                        cx.listener(|v, _, _, cx| {
                                            let _ = v.settings.set_language("EUR");
                                            cx.notify();
                                        }),
                                    ))
                                    .child(lang_btn("lang-usa", "USA", lang == "USA").on_click(
                                        cx.listener(|v, _, _, cx| {
                                            let _ = v.settings.set_language("USA");
                                            cx.notify();
                                        }),
                                    ))
                                    .child(lang_btn("lang-ger", "GER", lang == "GER").on_click(
                                        cx.listener(|v, _, _, cx| {
                                            let _ = v.settings.set_language("GER");
                                            cx.notify();
                                        }),
                                    )),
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
                                    .child(page_btn("mb-dec", "-", false).on_click(cx.listener(
                                        |v, _, _, cx| {
                                            let n =
                                                v.settings.client_count.saturating_sub(1).max(1);
                                            let _ = v.settings.set_client_count(n);
                                            cx.notify();
                                        },
                                    )))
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
                                    .child(page_btn("mb-inc", "+", false).on_click(cx.listener(
                                        |v, _, _, cx| {
                                            let n = (v.settings.client_count + 1).min(4);
                                            let _ = v.settings.set_client_count(n);
                                            cx.notify();
                                        },
                                    ))),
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
                                input_box(self.settings.client_exe_path.display().to_string())
                                    .flex_1(),
                            )
                            .child(
                                secondary_btn("browse", "Browse")
                                    .on_click(cx.listener(|view, _, _, cx| view.browse(cx))),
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
                                        view.message = "Starting local Rust server...".into();
                                        view.log_event("[Server] Started tera-server.exe");
                                    }
                                    Err(error) => {
                                        view.message = error.to_string();
                                        view.log_event(format!("[Server] Start failed: {error}"));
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
            )
    }
    fn sessions(&self) -> Div {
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
            )
    }
}
