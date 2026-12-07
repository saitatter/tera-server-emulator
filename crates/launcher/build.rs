// SPDX-License-Identifier: AGPL-3.0-only
//! Embeds `assets/ui/tera.ico` into the Windows executable resource table
//! so Explorer, the Windows taskbar, and the window titlebar display the icon.

fn main() {
    #[cfg(target_os = "windows")]
    {
        let ico = std::path::Path::new("../../assets/ui/tera.ico");
        println!("cargo:rerun-if-changed={}", ico.display());
        if ico.is_file() {
            let mut res = winresource::WindowsResource::new();
            res.set_icon(ico.to_str().expect("utf-8 icon path"));
            if let Err(err) = res.compile() {
                println!("cargo:warning=Could not embed tera.ico: {err}");
            }
        }
    }
}
