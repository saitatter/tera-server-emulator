// SPDX-License-Identifier: AGPL-3.0-only
use super::*;
impl Launcher {
    pub(super) fn render_gm_tab(&self, cx: &mut Context<Self>) -> impl IntoElement {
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
}
