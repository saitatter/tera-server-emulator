// SPDX-License-Identifier: AGPL-3.0-only
//! The GM commands page: a searchable catalog, parameter fields, a command
//! line, pinned macros, a target player and an output log.
//!
//! The console does not send anything itself. It emits
//! [`GmConsoleEvent::Send`] for commands the game can deliver remotely, and
//! the host reports replies with [`GmConsole::push_output`]. Chat-only
//! commands are copied to the clipboard.

use crate::{ActiveTheme, TextInput, TextInputEvent, Theme, components::*};
use emu_launcher_core::gm::{self, Delivery, GmCommand, ParamKind, Pin};
use gpui::{prelude::*, *};
use std::path::PathBuf;

const OUTPUT_LINES: usize = 80;

pub enum GmConsoleEvent {
    /// Send these commands, in order, to `target` (the first online
    /// character when `None`).
    Send {
        commands: Vec<String>,
        target: Option<String>,
    },
    /// The user asked for a fresh list of online characters.
    RefreshTargets,
}

pub struct GmConsole {
    catalog: Vec<GmCommand>,
    remote_note: SharedString,
    search: Entity<TextInput>,
    line: Entity<TextInput>,
    selected: Option<usize>,
    params: Vec<Entity<TextInput>>,
    pins: Vec<Pin>,
    pins_path: PathBuf,
    targets: Vec<String>,
    target: Option<String>,
    output: Vec<(String, bool)>,
    _subscriptions: Vec<Subscription>,
    _param_subscriptions: Vec<Subscription>,
}

impl EventEmitter<GmConsoleEvent> for GmConsole {}

impl GmConsole {
    /// `remote_note` explains where remote commands go; pins are stored at `pins_path`.
    pub fn new(
        cx: &mut Context<Self>,
        catalog: Vec<GmCommand>,
        remote_note: impl Into<SharedString>,
        pins_path: PathBuf,
    ) -> Self {
        let search = cx.new(|cx| {
            TextInput::new(cx, "")
                .placeholder("Search commands")
                .max_len(64)
        });
        let line = cx.new(|cx| TextInput::new(cx, "").placeholder("!command args; !next command"));
        let subscriptions = vec![
            cx.subscribe(&search, |_, _, event, cx| {
                if matches!(event, TextInputEvent::Changed) {
                    cx.notify();
                }
            }),
            cx.subscribe(&line, |console, _, event, cx| {
                if matches!(event, TextInputEvent::Submitted) {
                    console.send_line(cx);
                }
            }),
        ];
        let (pins, error) = match gm::load_pins(&pins_path) {
            Ok(pins) => (pins, None),
            Err(error) => (Vec::new(), Some(format!("Could not read pins: {error}"))),
        };
        let mut console = Self {
            catalog,
            remote_note: remote_note.into(),
            search,
            line,
            selected: None,
            params: Vec::new(),
            pins,
            pins_path,
            targets: Vec::new(),
            target: None,
            output: Vec::new(),
            _subscriptions: subscriptions,
            _param_subscriptions: Vec::new(),
        };
        if let Some(error) = error {
            console.output.push((error, false));
        }
        console
    }

    /// Replaces the online character list, keeping the chosen target if present.
    pub fn set_targets(&mut self, targets: Vec<String>, cx: &mut Context<Self>) {
        if self.target.as_ref().is_some_and(|t| !targets.contains(t)) {
            self.target = None;
        }
        if self.targets != targets {
            self.targets = targets;
            cx.notify();
        }
    }

    /// Appends a reply line; `ok` selects the color.
    pub fn push_output(&mut self, line: impl Into<String>, ok: bool, cx: &mut Context<Self>) {
        self.output.push((line.into(), ok));
        let excess = self.output.len().saturating_sub(OUTPUT_LINES);
        self.output.drain(..excess);
        cx.notify();
    }

    fn select(&mut self, index: usize, cx: &mut Context<Self>) {
        self.selected = Some(index);
        let command = self.catalog[index].clone();
        self._param_subscriptions.clear();
        self.params = command
            .params
            .iter()
            .map(|param| {
                let default = param.default.clone();
                let hint = param.name.clone();
                cx.new(|cx| {
                    let input = TextInput::new(cx, default).placeholder(hint);
                    match param.kind {
                        ParamKind::Integer { .. } => {
                            input.accept(|c| c.is_ascii_digit() || c == '-').max_len(20)
                        }
                        ParamKind::Text => input,
                    }
                })
            })
            .collect();
        for input in self.params.clone() {
            let subscription = cx.subscribe(&input, |console, _, event, cx| match event {
                TextInputEvent::Changed => console.compose(cx),
                TextInputEvent::Submitted => console.send_line(cx),
            });
            self._param_subscriptions.push(subscription);
        }
        self.compose(cx);
    }

    fn compose(&mut self, cx: &mut Context<Self>) {
        let Some(command) = self.selected.and_then(|i| self.catalog.get(i)) else {
            return;
        };
        let values: Vec<String> = self
            .params
            .iter()
            .map(|input| input.read(cx).text().to_string())
            .collect();
        let line = command.compose(&values);
        self.line.update(cx, |input, cx| input.set_text(line, cx));
        cx.notify();
    }

    fn line_text(&self, cx: &App) -> String {
        self.line.read(cx).text().trim().to_string()
    }

    fn send_line(&mut self, cx: &mut Context<Self>) {
        let commands = gm::split_macro(&self.line_text(cx));
        self.run(commands, cx);
    }

    fn run(&mut self, commands: Vec<String>, cx: &mut Context<Self>) {
        if commands.is_empty() {
            self.push_output("Enter a command first.", false, cx);
            return;
        }
        let (chat, remote): (Vec<String>, Vec<String>) = commands.into_iter().partition(|line| {
            gm::find(&self.catalog, line).is_some_and(|c| c.delivery == Delivery::Chat)
        });
        if !chat.is_empty() {
            let text = chat.join("\n");
            cx.write_to_clipboard(ClipboardItem::new_string(text));
            for line in &chat {
                self.push_output(format!("Copied for game chat: {line}"), true, cx);
            }
        }
        if !remote.is_empty() {
            for line in &remote {
                self.push_output(format!("> {line}"), true, cx);
            }
            cx.emit(GmConsoleEvent::Send {
                commands: remote,
                target: self.target.clone(),
            });
        }
    }

    fn copy_line(&mut self, cx: &mut Context<Self>) {
        let line = self.line_text(cx);
        if !line.is_empty() {
            cx.write_to_clipboard(ClipboardItem::new_string(line.clone()));
            self.push_output(format!("Copied: {line}"), true, cx);
        }
    }

    fn pin_line(&mut self, cx: &mut Context<Self>) {
        let Some(pin) = Pin::from_text(&self.line_text(cx)) else {
            self.push_output("Enter a command to pin.", false, cx);
            return;
        };
        if !self.pins.contains(&pin) {
            self.pins.push(pin);
            self.save_pins(cx);
        }
    }

    fn unpin(&mut self, index: usize, cx: &mut Context<Self>) {
        if index < self.pins.len() {
            self.pins.remove(index);
            self.save_pins(cx);
        }
    }

    fn save_pins(&mut self, cx: &mut Context<Self>) {
        if let Err(error) = gm::save_pins(&self.pins_path, &self.pins) {
            self.push_output(format!("Could not save pins: {error}"), false, cx);
        }
        cx.notify();
    }

    fn command_list(&self, t: &Theme, cx: &mut Context<Self>) -> Stateful<Div> {
        let query = self.search.read(cx).text().to_string();
        let mut list = div()
            .id("gm-commands")
            .flex_1()
            .min_h_0()
            .overflow_y_scroll()
            .flex()
            .flex_col()
            .gap(px(3.));
        let mut category = "";
        let selected_bg = t.nav_active;
        for (index, command) in self.catalog.iter().enumerate() {
            if !command.matches(&query) {
                continue;
            }
            if command.category != category {
                category = &command.category;
                list = list.child(category_heading(t, category.to_uppercase()));
            }
            let selected = self.selected == Some(index);
            list = list.child(
                div()
                    .id(("gm-command", index))
                    .cursor_pointer()
                    .px(px(10.))
                    .py(px(6.))
                    .rounded(px(t.radius))
                    .bg(rgb(if selected { selected_bg } else { t.bg_card_alt }))
                    .border_1()
                    .border_color(rgb(if selected { t.accent } else { t.border }))
                    .hover(|s| s.border_color(rgb(t.border_hover)))
                    .flex()
                    .items_center()
                    .gap(px(10.))
                    .on_click(cx.listener(move |console, _, _, cx| console.select(index, cx)))
                    .child(
                        div()
                            .w(px(130.))
                            .flex_none()
                            .font_family("Consolas")
                            .text_size(px(12.5))
                            .text_color(rgb(t.link))
                            .child(command.name.clone()),
                    )
                    .child(
                        div()
                            .flex_1()
                            .min_w_0()
                            .truncate()
                            .text_size(px(12.))
                            .text_color(rgb(t.text_dim))
                            .child(command.summary.clone()),
                    )
                    .when(command.delivery == Delivery::Chat, |row| {
                        row.child(source_tag(t, "chat"))
                    }),
            );
        }
        list
    }

    fn details(&self, t: &Theme) -> Div {
        let panel = div()
            .w(px(300.))
            .flex_none()
            .p(px(12.))
            .rounded(px(t.radius))
            .bg(rgb(t.bg_card_alt))
            .border_1()
            .border_color(rgb(t.border))
            .flex()
            .flex_col()
            .gap(px(8.));
        let Some(command) = self.selected.and_then(|i| self.catalog.get(i)) else {
            return panel
                .child(section_title(t, "Select a GM command"))
                .child(
                    div()
                        .text_size(px(12.))
                        .text_color(rgb(t.text_dim))
                        .child("Search on the left, fill the parameters, then Send. Separate several commands with ';' and pin them as a macro."),
                );
        };
        let delivery = match command.delivery {
            Delivery::Remote => self.remote_note.to_string(),
            Delivery::Chat => "Type in the game chat. Send copies it to the clipboard.".into(),
        };
        let mut panel = panel
            .child(section_title(t, command.usage()))
            .child(
                div()
                    .text_size(px(11.))
                    .text_color(rgb(t.text_muted))
                    .child(delivery),
            )
            .child(
                div()
                    .text_size(px(12.))
                    .text_color(rgb(t.text_main))
                    .child(command.summary.clone()),
            );
        for (param, input) in command.params.iter().zip(&self.params) {
            let range = match param.kind {
                ParamKind::Integer { min, max } => format!(" ({min}\u{2013}{max})"),
                ParamKind::Text => String::new(),
            };
            let label = format!(
                "{}{}{}",
                param.name,
                if param.optional { ", optional" } else { "" },
                range
            );
            panel = panel
                .child(field(t, label, input.clone()))
                .when(!param.hint.is_empty(), |p| {
                    p.child(
                        div()
                            .mt(px(-4.))
                            .text_size(px(11.))
                            .text_color(rgb(t.text_muted))
                            .child(param.hint.clone()),
                    )
                });
        }
        panel
    }

    fn targets_bar(&self, t: &Theme, cx: &mut Context<Self>) -> Div {
        let mut bar = div().flex().items_center().gap(px(4.)).child(
            div()
                .text_size(px(11.5))
                .font_weight(FontWeight::BOLD)
                .text_color(rgb(t.text_dim))
                .child("Target:"),
        );
        bar = bar.child(
            segment_button(t, "gm-target-auto", "Auto", self.target.is_none())
                .flex_none()
                .px(px(8.))
                .on_click(cx.listener(|console, _, _, cx| {
                    console.target = None;
                    cx.notify();
                })),
        );
        for (index, name) in self.targets.iter().enumerate() {
            let chosen = self.target.as_ref() == Some(name);
            let value = name.clone();
            bar = bar.child(
                segment_button(t, ("gm-target", index), name.clone(), chosen)
                    .flex_none()
                    .px(px(8.))
                    .on_click(cx.listener(move |console, _, _, cx| {
                        console.target = Some(value.clone());
                        cx.notify();
                    })),
            );
        }
        bar.child(
            header_button(t, "gm-refresh", "Refresh")
                .on_click(cx.listener(|_, _, _, cx| cx.emit(GmConsoleEvent::RefreshTargets))),
        )
    }

    fn pins_bar(&self, t: &Theme, cx: &mut Context<Self>) -> Div {
        let mut bar = div().flex().flex_wrap().items_center().gap(px(5.)).child(
            div()
                .text_size(px(11.5))
                .font_weight(FontWeight::BOLD)
                .text_color(rgb(t.gold))
                .child("PINNED"),
        );
        if self.pins.is_empty() {
            bar = bar.child(
                div()
                    .text_size(px(11.5))
                    .text_color(rgb(t.text_muted))
                    .child("Pin a command or a ';' macro to run it with one click."),
            );
        }
        for (index, pin) in self.pins.iter().enumerate() {
            let commands = pin.commands.clone();
            bar = bar.child(
                div()
                    .flex()
                    .items_center()
                    .child(
                        chip_button(t, ("gm-pin", index), pin.label.clone()).on_click(
                            cx.listener(move |console, _, _, cx| console.run(commands.clone(), cx)),
                        ),
                    )
                    .child(
                        header_button(t, ("gm-unpin", index), "\u{00D7}").on_click(
                            cx.listener(move |console, _, _, cx| console.unpin(index, cx)),
                        ),
                    ),
            );
        }
        bar
    }
}

impl Render for GmConsole {
    fn render(&mut self, _: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let t = *cx.theme();
        let mut output = console_box(&t).h(px(110.)).flex_none();
        if self.output.is_empty() {
            output = output.child(
                div()
                    .text_color(rgb(t.text_muted))
                    .child("Replies from the server appear here."),
            );
        }
        let skip = self.output.len().saturating_sub(6);
        for (line, ok) in &self.output[skip..] {
            output = output.child(
                div()
                    .truncate()
                    .text_color(rgb(if *ok { t.text_dim } else { t.err }))
                    .child(line.clone()),
            );
        }
        card(&t)
            .size_full()
            .child(
                card_header(&t, "GM COMMANDS")
                    .child(div().w(px(220.)).child(self.search.clone()))
                    .child(div().flex_1())
                    .child(self.targets_bar(&t, cx)),
            )
            .child(
                div()
                    .flex_1()
                    .min_h_0()
                    .p(px(10.))
                    .flex()
                    .flex_col()
                    .gap(px(8.))
                    .child(
                        div()
                            .flex_1()
                            .min_h_0()
                            .flex()
                            .gap(px(10.))
                            .child(self.command_list(&t, cx))
                            .child(self.details(&t)),
                    )
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .gap(px(6.))
                            .child(
                                div()
                                    .font_family("Consolas")
                                    .text_size(px(14.))
                                    .font_weight(FontWeight::BOLD)
                                    .text_color(rgb(t.gold))
                                    .child("\u{203A}"),
                            )
                            .child(div().flex_1().child(self.line.clone()))
                            .child(
                                button(&t, "gm-copy", "Copy").on_click(
                                    cx.listener(|console, _, _, cx| console.copy_line(cx)),
                                ),
                            )
                            .child(
                                button(&t, "gm-pin-line", "Pin").on_click(
                                    cx.listener(|console, _, _, cx| console.pin_line(cx)),
                                ),
                            )
                            .child(
                                play_button(&t, "gm-send", "Send")
                                    .py(px(8.))
                                    .text_size(px(12.5))
                                    .on_click(
                                        cx.listener(|console, _, _, cx| console.send_line(cx)),
                                    ),
                            ),
                    )
                    .child(self.pins_bar(&t, cx))
                    .child(output),
            )
    }
}
