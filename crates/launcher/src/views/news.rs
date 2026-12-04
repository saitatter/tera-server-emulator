// SPDX-License-Identifier: AGPL-3.0-only
use super::*;

impl Launcher {
    pub(super) fn render_news_tab(&self, t: &Theme, cx: &mut Context<Self>) -> Div {
        div()
            .size_full()
            .flex()
            .gap(px(12.))
            .child(self.changelog(t, cx))
            .child(
                div()
                    .w(px(340.))
                    .flex_none()
                    .h_full()
                    .flex()
                    .flex_col()
                    .gap(px(12.))
                    .child(self.server_connection(t, cx))
                    .child(self.options_summary(t, cx)),
            )
    }

    fn changelog(&self, t: &Theme, cx: &mut Context<Self>) -> Div {
        let total = self.commits.len();
        let total_pages = total.div_ceil(COMMITS_PER_PAGE).max(1);
        let page = self.page.min(total_pages - 1);
        let start = page * COMMITS_PER_PAGE;
        let end = (start + COMMITS_PER_PAGE).min(total);

        let mut list = div()
            .id("changelog-list")
            .flex_1()
            .min_h_0()
            .overflow_y_scroll()
            .p(px(8.))
            .flex()
            .flex_col()
            .gap(px(6.));
        if self.commits.is_empty() {
            list = list.child(
                div()
                    .p(px(4.))
                    .text_size(px(12.))
                    .text_color(rgb(t.text_muted))
                    .child("No Git history found next to the launcher."),
            );
        }
        for commit in &self.commits[start..end] {
            list = list.child(
                list_row(t)
                    .flex_none()
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .gap(px(8.))
                            .child(commit_badge(t, &commit.kind, &commit.scope))
                            .child(div().flex_1())
                            .child(
                                div()
                                    .text_size(px(11.))
                                    .text_color(rgb(t.text_muted))
                                    .child(commit.date.clone()),
                            )
                            .child(
                                div()
                                    .text_size(px(11.))
                                    .text_color(rgb(t.link))
                                    .underline()
                                    .child(commit.hash.clone()),
                            ),
                    )
                    .child(
                        div()
                            .text_size(px(12.5))
                            .font_weight(FontWeight::BOLD)
                            .text_color(rgb(t.text_main))
                            .child(commit.summary.clone()),
                    )
                    .child(
                        div()
                            .text_size(px(11.))
                            .text_color(rgb(t.text_muted))
                            .child(format!("by {}", commit.author)),
                    ),
            );
        }

        let mut pager = div().flex().items_center().gap(px(4.)).child(
            page_button(t, "page-prev", "\u{2039}", false, page == 0).on_click(cx.listener(
                |view, _, _, cx| {
                    view.page = view.page.saturating_sub(1);
                    cx.notify();
                },
            )),
        );
        for (slot, entry) in page_window(page, total_pages).into_iter().enumerate() {
            pager = pager.child(match entry {
                Some(target) => page_button(
                    t,
                    ("page", target),
                    (target + 1).to_string(),
                    target == page,
                    false,
                )
                .on_click(cx.listener(move |view, _, _, cx| {
                    view.page = target;
                    cx.notify();
                })),
                None => page_button(t, ("page-gap", slot), "\u{2026}", false, true),
            });
        }
        pager = pager.child(
            page_button(t, "page-next", "\u{203A}", false, page + 1 >= total_pages).on_click(
                cx.listener(move |view, _, _, cx| {
                    if view.page + 1 < total_pages {
                        view.page += 1;
                        cx.notify();
                    }
                }),
            ),
        );

        card(t)
            .flex_1()
            .min_w_0()
            .h_full()
            .child(
                card_header(t, "RELEASE CHANGELOG")
                    .child(
                        div()
                            .text_size(px(11.5))
                            .text_color(rgb(t.text_muted))
                            .child(format!("({}, {total})", self.branch)),
                    )
                    .child(div().flex_1())
                    .child(
                        header_button(t, "refresh-changelog", "Refresh")
                            .on_click(cx.listener(|view, _, _, cx| view.refresh_changelog(cx))),
                    ),
            )
            .child(list)
            .child(
                div()
                    .flex_none()
                    .h(px(36.))
                    .px(px(10.))
                    .bg(rgb(t.bg_card_alt))
                    .border_t_1()
                    .border_color(rgb(t.border))
                    .flex()
                    .items_center()
                    .justify_between()
                    .child(pager)
                    .child(
                        div()
                            .text_size(px(11.5))
                            .text_color(rgb(t.text_muted))
                            .child(format!(
                                "Page {}/{total_pages}  \u{2022}  {total} changes",
                                page + 1
                            )),
                    ),
            )
    }

    fn server_connection(&self, t: &Theme, cx: &mut Context<Self>) -> Div {
        let lang = self.settings.language.as_str();
        let language = div()
            .flex()
            .gap(px(4.))
            .children(["EUR", "USA", "GER"].map(|code| {
                segment_button(t, code, code, lang == code).on_click(cx.listener(
                    move |view, _, _, cx| {
                        view.settings.language = code.into();
                        cx.notify();
                    },
                ))
            }));
        let count = self.settings.client_count;
        let clients = div()
            .flex()
            .items_center()
            .gap(px(4.))
            .child(
                page_button(t, "clients-dec", "\u{2212}", false, count <= 1).on_click(cx.listener(
                    |view, _, _, cx| {
                        view.settings.client_count =
                            view.settings.client_count.saturating_sub(1).max(1);
                        cx.notify();
                    },
                )),
            )
            .child(
                value_box(t, count.to_string())
                    .flex_1()
                    .flex()
                    .justify_center(),
            )
            .child(
                page_button(t, "clients-inc", "+", false, count >= 4).on_click(cx.listener(
                    |view, _, _, cx| {
                        view.settings.client_count = (view.settings.client_count + 1).min(4);
                        cx.notify();
                    },
                )),
            );
        let server_button = if self.local_server.is_some() {
            "Stop Local Server"
        } else {
            "Start Local Server"
        };
        let probe_color = if self.game_latency.is_some() {
            t.ok
        } else {
            t.text_muted
        };

        card(t)
            .flex_none()
            .child(card_header(t, "SERVER CONNECTION"))
            .child(
                card_body()
                    .child(field(t, "Server IP / Host", self.inputs.host.clone()))
                    .child(
                        div()
                            .flex()
                            .gap(px(8.))
                            .child(field(t, "Game Port", self.inputs.port.clone()))
                            .child(field(t, "Language", language)),
                    )
                    .child(
                        div()
                            .flex()
                            .gap(px(8.))
                            .child(field(t, "Account Name", self.inputs.account.clone()))
                            .child(field(t, "Clients (1-4)", clients)),
                    )
                    .child(field(
                        t,
                        "Client Executable (TERA.exe)",
                        div()
                            .flex()
                            .gap(px(6.))
                            .child(
                                value_box(t, self.settings.client_exe_path.display().to_string())
                                    .flex_1()
                                    .min_w_0(),
                            )
                            .child(
                                button(t, "browse", "Browse")
                                    .on_click(cx.listener(|view, _, _, cx| view.browse(cx))),
                            ),
                    ))
                    .child(
                        div()
                            .pt(px(2.))
                            .flex()
                            .gap(px(6.))
                            .child(
                                button(t, "test-server", "Test Server")
                                    .flex_1()
                                    .on_click(cx.listener(|view, _, _, cx| view.probe_now(cx))),
                            )
                            .child(button(t, "toggle-server", server_button).flex_1().on_click(
                                cx.listener(|view, _, _, cx| view.toggle_local_server(cx)),
                            )),
                    )
                    .child(
                        div()
                            .text_size(px(11.5))
                            .text_color(rgb(probe_color))
                            .child(self.probe_summary()),
                    ),
            )
    }

    fn options_summary(&self, t: &Theme, cx: &mut Context<Self>) -> Div {
        let specs = catalog::server_options();
        let active =
            emu_launcher_core::options::active_labels(&specs, &self.settings.server_options);
        let players = if self.players.is_empty() {
            "none".into()
        } else {
            self.players
                .iter()
                .map(|p| format!("{} (Lv.{})", p.name, p.level))
                .collect::<Vec<_>>()
                .join(", ")
        };
        let server = if self.bridge_online && !self.server_name.is_empty() {
            self.server_name.as_str()
        } else {
            "offline"
        };
        let mut list = div()
            .flex()
            .flex_col()
            .gap(px(2.))
            .text_size(px(12.))
            .text_color(rgb(t.text_main));
        if active.is_empty() {
            list = list.child(
                div()
                    .text_color(rgb(t.text_muted))
                    .child("All switches at their defaults."),
            );
        }
        for label in active.iter().take(4) {
            list = list.child(div().truncate().child(format!("\u{2022} {label}")));
        }
        if active.len() > 4 {
            list = list.child(format!("\u{2022} +{} more\u{2026}", active.len() - 4));
        }
        card(t)
            .flex_1()
            .min_h_0()
            .child(card_header(t, "SERVER OPTIONS"))
            .child(
                card_body()
                    .flex_1()
                    .min_h_0()
                    .child(
                        div()
                            .text_size(px(12.))
                            .text_color(rgb(t.text_dim))
                            .child(format!("{} / {} active", active.len(), specs.len())),
                    )
                    .child(list)
                    .child(div().flex_1())
                    .child(
                        div()
                            .text_size(px(11.5))
                            .text_color(rgb(t.text_muted))
                            .truncate()
                            .child(format!(
                                "{server}  \u{2022}  clients {}  \u{2022}  online: {players}",
                                self.running_clients
                            )),
                    )
                    .child(
                        button(t, "configure-options", "Configure Server Options  \u{2192}")
                            .text_color(rgb(t.link))
                            .on_click(cx.listener(|view, _, _, cx| {
                                view.tab = Tab::Options;
                                cx.notify();
                            })),
                    ),
            )
    }
}
