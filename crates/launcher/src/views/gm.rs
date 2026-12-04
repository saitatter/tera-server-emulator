// SPDX-License-Identifier: AGPL-3.0-only
use super::*;
impl Launcher {
    pub(super) fn render_gm_tab(&self, t: &Theme, cx: &mut Context<Self>) -> Div {
        let target_label = self
            .players
            .first()
            .map(|p| format!("{} (Lv.{})", p.name, p.level))
            .unwrap_or_else(|| "No online player".into());
        let mut output_box = div()
            .flex_1()
            .p(px(12.))
            .rounded(px(4.))
            .bg(rgb(t.bg_console))
            .border_1()
            .border_color(rgb(t.border))
            .flex()
            .flex_col()
            .gap(px(4.))
            .overflow_hidden()
            .text_size(px(12.5))
            .text_color(rgb(t.text_main));
        if self.gm_output.is_empty() {
            output_box = output_box.child(div().text_color(rgb(t.text_muted)).child(
                "Click a quick command chip above to send a live command to the Rust server.",
            ));
        } else {
            for line in self.gm_output.iter().rev().take(20).rev() {
                output_box = output_box.child(div().truncate().child(line.clone()));
            }
        }

        card(t)
            .size_full()
            .p(px(14.))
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
                            .child(section_title(t, "GM COMMAND CONSOLE"))
                            .child(
                                div()
                                    .text_size(px(11.5))
                                    .text_color(rgb(t.text_muted))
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
                                    .text_color(rgb(t.text_dim))
                                    .child(format!("Target: {target_label}")),
                            )
                            .child(
                                button(t, "gm-refresh", "Refresh")
                                    .on_click(cx.listener(|view, _, _, cx| view.probe_now(cx))),
                            ),
                    ),
            )
            .child(
                div()
                    .flex()
                    .flex_wrap()
                    .gap(px(6.))
                    .child(chip_button(t, "chip-gold", "!gold 100000").on_click(cx.listener(
                        |v, _, _, cx| v.run_gm("!gold 100000", cx),
                    )))
                    .child(chip_button(t, "chip-pot", "!item 6550 5").on_click(cx.listener(
                        |v, _, _, cx| v.run_gm("!item 6550 5", cx),
                    )))
                    .child(chip_button(t, "chip-mail", "!mail 6550 5 1000").on_click(cx.listener(
                        |v, _, _, cx| v.run_gm("!mail 6550 5 1000", cx),
                    )))
                    .child(chip_button(t, "chip-ann", "!announce Welcome to TeraEmu!").on_click(
                        cx.listener(|v, _, _, cx| {
                            v.run_gm("!announce Welcome to TeraEmu!", cx)
                        }),
                    )),
            )
            .child(output_box)
    }
}
