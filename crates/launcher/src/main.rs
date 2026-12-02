mod ipc;
mod settings;
use gpui::{prelude::*, *};
use settings::Settings;

struct Launcher {
    settings: Settings,
    status: String,
    ipc: ipc::Broker,
}

impl Render for Launcher {
    fn render(&mut self, _: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        div()
            .size_full()
            .p_8()
            .flex()
            .flex_col()
            .justify_center()
            .gap_4()
            .bg(rgb(0x14232e))
            .text_color(rgb(0xf3eee6))
            .child(div().text_3xl().child("TERA"))
            .child(format!(
                "{}  ·  {}:{}",
                self.settings.account, self.settings.host, self.settings.port
            ))
            .child(
                div()
                    .id("play")
                    .cursor_pointer()
                    .rounded_md()
                    .p_3()
                    .bg(rgb(0x28645c))
                    .child("Play")
                    .on_click(cx.listener(|view, _, _, cx| {
                        view.status = match view.ipc.launch(&view.settings) {
                            Ok(id) => format!("Started client {id}"),
                            Err(e) => e.to_string(),
                        };
                        cx.notify();
                    })),
            )
            .child(self.status.clone())
    }
}
fn main() -> Result<(), Box<dyn std::error::Error>> {
    let settings = Settings::load()?;
    let ipc = ipc::Broker::new()?;
    Application::new().run(move |cx: &mut App| {
        let bounds = Bounds::centered(None, size(px(520.), px(300.)), cx);
        cx.on_window_closed(|cx| {
            if cx.windows().is_empty() {
                cx.quit()
            }
        })
        .detach();
        cx.open_window(
            WindowOptions {
                window_bounds: Some(WindowBounds::Windowed(bounds)),
                ..Default::default()
            },
            move |_, cx| {
                cx.new(move |_| Launcher {
                    settings,
                    status: String::new(),
                    ipc,
                })
            },
        )
        .expect("open launcher window");
        cx.activate(true);
    });
    Ok(())
}
