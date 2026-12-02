// SPDX-License-Identifier: AGPL-3.0-only
use super::*;
pub(super) fn card() -> Div {
    div()
        .p(px(14.))
        .rounded(px(6.))
        .bg(rgb(BG_CARD))
        .border_1()
        .border_color(rgb(BORDER))
}

pub(super) fn section_title(text: &'static str) -> Div {
    div()
        .text_size(px(12.5))
        .font_weight(FontWeight::BOLD)
        .text_color(rgb(GOLD))
        .child(text)
}

pub(super) fn field_label(text: &'static str) -> Div {
    div()
        .text_size(px(11.5))
        .text_color(rgb(TEXT_DIM))
        .mb(px(4.))
        .child(text)
}

pub(super) fn input_box(value: String) -> Div {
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

pub(super) fn nav_tab(id: &'static str, label: &'static str, active: bool) -> Stateful<Div> {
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

pub(super) fn secondary_btn(id: &'static str, label: &'static str) -> Stateful<Div> {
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

pub(super) fn play_btn(id: &'static str, label: String) -> Stateful<Div> {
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

pub(super) fn page_btn(
    id: &'static str,
    label: impl Into<SharedString>,
    active: bool,
) -> Stateful<Div> {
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

pub(super) fn lang_btn(id: &'static str, label: &'static str, active: bool) -> Stateful<Div> {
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

pub(super) fn chip_btn(id: &'static str, label: &'static str) -> Stateful<Div> {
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
