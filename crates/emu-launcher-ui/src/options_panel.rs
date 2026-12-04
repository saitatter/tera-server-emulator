// SPDX-License-Identifier: AGPL-3.0-only
//! The options page: categorized toggles, numbers with presets and text.

use crate::{ActiveTheme, TextInput, TextInputEvent, Theme, components::*};
use emu_launcher_core::options::{
    OptionCategory, OptionKind, OptionSpec, OptionValues, bool_value, format_number,
};
use gpui::{prelude::*, *};
use std::collections::HashMap;

type CharFilter = fn(char) -> bool;

pub enum OptionsEvent {
    /// A value changed; read them with [`OptionsPanel::values`].
    Changed,
}

pub struct OptionsPanel {
    title: SharedString,
    note: SharedString,
    categories: Vec<OptionCategory>,
    specs: Vec<OptionSpec>,
    values: OptionValues,
    inputs: HashMap<String, Entity<TextInput>>,
    _subscriptions: Vec<Subscription>,
}

impl EventEmitter<OptionsEvent> for OptionsPanel {}

impl OptionsPanel {
    pub fn new(
        cx: &mut Context<Self>,
        title: impl Into<SharedString>,
        categories: Vec<OptionCategory>,
        specs: Vec<OptionSpec>,
        values: OptionValues,
    ) -> Self {
        let mut panel = Self {
            title: title.into(),
            note: SharedString::default(),
            categories,
            specs,
            values,
            inputs: HashMap::new(),
            _subscriptions: Vec::new(),
        };
        panel.build_inputs(cx);
        panel
    }

    /// A line shown under the header, such as when changes take effect.
    pub fn note(mut self, note: impl Into<SharedString>) -> Self {
        self.note = note.into();
        self
    }

    pub fn specs(&self) -> &[OptionSpec] {
        &self.specs
    }

    /// Stored values, normalized, for every spec.
    pub fn values(&self) -> OptionValues {
        self.specs
            .iter()
            .map(|spec| (spec.key.clone(), spec.value(&self.values)))
            .collect()
    }

    pub fn reset_defaults(&mut self, cx: &mut Context<Self>) {
        self.values.clear();
        for spec in &self.specs {
            if let Some(input) = self.inputs.get(&spec.key) {
                let value = spec.default_value();
                input.update(cx, |input, cx| input.set_text(value, cx));
            }
        }
        cx.emit(OptionsEvent::Changed);
        cx.notify();
    }

    fn build_inputs(&mut self, cx: &mut Context<Self>) {
        for spec in self.specs.clone() {
            let (accept, placeholder): (Option<CharFilter>, String) = match &spec.kind {
                OptionKind::Toggle { .. } => continue,
                OptionKind::Number { integer: true, .. } => (
                    Some(|c: char| c.is_ascii_digit() || c == '-'),
                    String::new(),
                ),
                OptionKind::Number { .. } => (
                    Some(|c: char| c.is_ascii_digit() || c == '.' || c == '-'),
                    String::new(),
                ),
                OptionKind::Text { placeholder } => (None, placeholder.clone()),
            };
            let text = spec.value(&self.values);
            let input = cx.new(|cx| {
                let input = TextInput::new(cx, text).placeholder(placeholder);
                match accept {
                    Some(accept) => input.accept(accept).max_len(16),
                    None => input,
                }
            });
            let key = spec.key.clone();
            let subscription = cx.subscribe(&input, move |panel, input, event, cx| {
                if matches!(event, TextInputEvent::Changed) {
                    let raw = input.read(cx).text().to_string();
                    panel.values.insert(key.clone(), raw);
                    cx.emit(OptionsEvent::Changed);
                }
            });
            self.inputs.insert(spec.key.clone(), input);
            self._subscriptions.push(subscription);
        }
    }

    fn set_value(&mut self, key: &str, value: String, cx: &mut Context<Self>) {
        if let Some(input) = self.inputs.get(key) {
            let text = value.clone();
            input.update(cx, |input, cx| input.set_text(text, cx));
        }
        self.values.insert(key.to_string(), value);
        cx.emit(OptionsEvent::Changed);
        cx.notify();
    }

    fn row(
        &self,
        t: &Theme,
        index: usize,
        spec: &OptionSpec,
        cx: &mut Context<Self>,
    ) -> AnyElement {
        let description = div()
            .pl(px(25.))
            .text_size(px(11.5))
            .text_color(rgb(t.text_dim))
            .child(spec.description.clone());
        let label = div()
            .text_size(px(12.5))
            .font_weight(FontWeight::BOLD)
            .text_color(rgb(t.text_main))
            .child(spec.label.clone());
        let tag = source_tag(t, spec.source.clone());
        match &spec.kind {
            OptionKind::Toggle { .. } => {
                let checked = spec.value(&self.values) == "1";
                let key = spec.key.clone();
                list_row(t)
                    .id(("option", index))
                    .cursor_pointer()
                    .hover(|s| s.border_color(rgb(t.border_hover)))
                    .on_click(cx.listener(move |panel, _, _, cx| {
                        panel.set_value(&key, bool_value(!checked).into(), cx);
                    }))
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .gap(px(10.))
                            .child(checkbox(t, checked))
                            .child(label)
                            .child(div().flex_1())
                            .child(tag),
                    )
                    .child(description)
                    .into_any_element()
            }
            OptionKind::Number {
                default,
                min,
                max,
                presets,
                ..
            } => {
                let mut controls = div()
                    .flex()
                    .items_center()
                    .gap(px(6.))
                    .child(div().w(px(15.)))
                    .child(label)
                    .child(
                        div()
                            .w(px(80.))
                            .children(self.inputs.get(&spec.key).cloned()),
                    );
                for (slot, preset) in presets.iter().copied().enumerate() {
                    if preset < *min || preset > *max {
                        continue;
                    }
                    let key = spec.key.clone();
                    controls = controls.child(
                        header_button(
                            t,
                            ("preset", index * 16 + slot),
                            format!("x{}", format_number(preset)),
                        )
                        .on_click(cx.listener(move |panel, _, _, cx| {
                            panel.set_value(&key, format_number(preset), cx);
                        })),
                    );
                }
                list_row(t)
                    .child(controls.child(div().flex_1()).child(tag))
                    .child(description.child(format!(
                        "  Range {}\u{2013}{}, default {}.",
                        format_number(*min),
                        format_number(*max),
                        format_number(*default)
                    )))
                    .into_any_element()
            }
            OptionKind::Text { .. } => list_row(t)
                .child(
                    div()
                        .flex()
                        .items_center()
                        .gap(px(10.))
                        .child(div().w(px(15.)))
                        .child(label)
                        .child(div().flex_1().children(self.inputs.get(&spec.key).cloned()))
                        .child(tag),
                )
                .child(description)
                .into_any_element(),
        }
    }
}

impl Render for OptionsPanel {
    fn render(&mut self, _: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let t = *cx.theme();
        let mut list = div()
            .id("options-list")
            .flex_1()
            .min_h_0()
            .overflow_y_scroll()
            .px(px(8.))
            .pb(px(8.))
            .flex()
            .flex_col()
            .gap(px(5.));
        let specs = self.specs.clone();
        for category in self.categories.clone() {
            let rows: Vec<_> = specs
                .iter()
                .enumerate()
                .filter(|(_, spec)| spec.category == category.id)
                .collect();
            if rows.is_empty() {
                continue;
            }
            list = list.child(category_heading(&t, category.title.to_uppercase()));
            for (index, spec) in rows {
                list = list.child(self.row(&t, index, spec, cx));
            }
        }
        card(&t)
            .size_full()
            .child(
                card_header(&t, self.title.clone())
                    .child(div().flex_1())
                    .child(
                        header_button(&t, "options-reset", "Reset Defaults")
                            .on_click(cx.listener(|panel, _, _, cx| panel.reset_defaults(cx))),
                    ),
            )
            .when(!self.note.is_empty(), |card| {
                card.child(
                    div()
                        .px(px(12.))
                        .pt(px(8.))
                        .text_size(px(11.5))
                        .text_color(rgb(t.text_muted))
                        .child(self.note.clone()),
                )
            })
            .child(list)
    }
}
