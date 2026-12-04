// SPDX-License-Identifier: AGPL-3.0-only
//! Launcher color tokens. Colors are `0xRRGGBB`.

use gpui::{App, Global, Hsla, Rgba, rgb};

/// Every color and metric the shared components use. [`Theme::default`] is
/// a neutral dark palette; games override the fields they want to change.
#[derive(Clone, Copy, Debug)]
pub struct Theme {
    pub bg_dark: u32,
    pub bg_header: u32,
    pub bg_card: u32,
    pub bg_card_alt: u32,
    pub bg_input: u32,
    pub bg_console: u32,
    pub border: u32,
    pub border_hover: u32,
    pub button: u32,
    pub button_hover: u32,
    pub nav_active: u32,
    pub nav_hover: u32,
    pub accent: u32,
    pub accent_hover: u32,
    /// Text drawn on top of `accent`.
    pub on_accent: u32,
    /// Section titles and the header subtitle.
    pub gold: u32,
    pub text_main: u32,
    pub text_dim: u32,
    pub text_muted: u32,
    pub ok: u32,
    pub warn: u32,
    pub err: u32,
    pub link: u32,
    /// Corner radius of cards, buttons and inputs, in pixels.
    pub radius: f32,
}

impl Default for Theme {
    fn default() -> Self {
        Self {
            bg_dark: 0x111318,
            bg_header: 0x161922,
            bg_card: 0x1B1E29,
            bg_card_alt: 0x212533,
            bg_input: 0x262B3B,
            bg_console: 0x0E1016,
            border: 0x2E3447,
            border_hover: 0x3D455E,
            button: 0x212533,
            button_hover: 0x2E3447,
            nav_active: 0x1B1E29,
            nav_hover: 0x1F2330,
            accent: 0x5B7FD6,
            accent_hover: 0x7394E4,
            on_accent: 0xFFFFFF,
            gold: 0xD8AE58,
            text_main: 0xEEF1F8,
            text_dim: 0x9AA2B8,
            text_muted: 0x6A728A,
            ok: 0x3DDC84,
            warn: 0xF5B041,
            err: 0xFF5C5C,
            link: 0x58A6FF,
            radius: 2.0,
        }
    }
}

impl Global for Theme {}

impl Theme {
    /// Background and text colors of a Conventional Commit type badge.
    pub fn commit_badge(&self, kind: &str) -> (u32, u32) {
        match kind {
            "feat" => (0x1E4620, 0x5CE07A),
            "fix" => (0x4A3210, 0xF7B955),
            "docs" => (0x16324F, 0x6CB6FF),
            "refactor" => (0x37214D, 0xC792EA),
            "test" => (0x183F47, 0x56D4DD),
            "perf" => (0x47321A, 0xF0A35E),
            _ => (0x2B3040, 0xA6AFC4),
        }
    }

    /// `color` with the given opacity (0.0 to 1.0).
    pub fn alpha(color: u32, opacity: f32) -> Hsla {
        let mut rgba: Rgba = rgb(color);
        rgba.a = opacity;
        rgba.into()
    }
}

/// Access to the installed [`Theme`] from any GPUI context.
pub trait ActiveTheme {
    fn theme(&self) -> &Theme;
}

impl ActiveTheme for App {
    fn theme(&self) -> &Theme {
        self.global::<Theme>()
    }
}
