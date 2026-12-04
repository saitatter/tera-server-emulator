// SPDX-License-Identifier: AGPL-3.0-only
//! Themeable GPUI building blocks shared by emulator launchers.
//!
//! Call [`init`] once with the game's [`Theme`], then build the window from
//! [`shell`] parts and [`components`]. Every color comes from the theme, so a
//! game changes its look by overriding [`Theme`] fields only.

pub mod components;
pub mod gm_console;
pub mod input;
pub mod options_panel;
pub mod shell;
pub mod theme;

pub use gm_console::{GmConsole, GmConsoleEvent};
pub use input::{TextInput, TextInputEvent};
pub use options_panel::{OptionsEvent, OptionsPanel};
pub use theme::{ActiveTheme, Theme};

/// Installs the theme as a global and registers the text input key bindings.
pub fn init(cx: &mut gpui::App, theme: Theme) {
    cx.set_global(theme);
    input::bind_keys(cx);
}
