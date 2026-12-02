// SPDX-License-Identifier: AGPL-3.0-only
use crate::settings::Settings;
use std::{
    cell::RefCell,
    collections::HashMap,
    io,
    net::Ipv4Addr,
    process::{Child, Command},
    ptr,
};
use windows_sys::{
    Win32::{
        Foundation::*,
        System::{DataExchange::COPYDATASTRUCT, LibraryLoader::GetModuleHandleW},
        UI::WindowsAndMessaging::*,
    },
    core::w,
};

struct Client {
    process: Child,
    account: String,
    servers: Vec<u8>,
}

thread_local! { static CLIENTS: RefCell<HashMap<u32, Client>> = RefCell::default(); }

fn fixed(out: &mut Vec<u8>, field: u8, value: u32) {
    out.push(field << 3 | 5);
    out.extend(value.to_le_bytes());
}

fn bytes(out: &mut Vec<u8>, field: u8, value: &[u8]) {
    out.push(field << 3 | 2);
    let mut length = value.len();
    while length >= 128 {
        out.push(length as u8 | 128);
        length >>= 7;
    }
    out.push(length as u8);
    out.extend(value);
}

fn utf16(value: &str) -> Vec<u8> {
    value.encode_utf16().flat_map(u16::to_le_bytes).collect()
}

fn server_list(settings: &Settings) -> Vec<u8> {
    let mut entry = Vec::new();
    fixed(&mut entry, 1, 2800);
    for (field, value) in [
        (2, "TeraEmu-115.02"),
        (3, r##"<font color="#0ea5e9">PvE</font>"##),
        (4, r##"<font color="#ffffff">TeraEmu-115.02</font>"##),
        (5, r##"<font color="#7f7f7f">0</font>"##),
        (6, r##"<font color="#3ddc84">Online</font>"##),
    ] {
        bytes(&mut entry, field, &utf16(value));
    }
    let ip = settings
        .host
        .parse::<Ipv4Addr>()
        .map(u32::from)
        .unwrap_or_default();
    fixed(&mut entry, 7, ip);
    fixed(&mut entry, 8, settings.port.into());
    fixed(&mut entry, 9, 1);
    bytes(&mut entry, 10, &[]);
    if ip == 0 && !settings.host.is_empty() {
        bytes(&mut entry, 11, &utf16(&settings.host));
    }
    let mut result = Vec::new();
    bytes(&mut result, 1, &entry);
    fixed(&mut result, 2, 2800);
    fixed(&mut result, 3, 3);
    result
}

unsafe extern "system" fn procedure(hwnd: HWND, msg: u32, sender: WPARAM, data: LPARAM) -> LRESULT {
    if msg != WM_COPYDATA || data == 0 {
        return unsafe { DefWindowProcW(hwnd, msg, sender, data) };
    }
    // WM_COPYDATA owns the request storage until the window procedure returns.
    let request = unsafe { &*(data as *const COPYDATASTRUCT) };
    let mut pid = 0;
    unsafe { GetWindowThreadProcessId(sender as HWND, &mut pid) };
    let payload = CLIENTS.with_borrow(|clients| {
        let client = clients.get(&pid)?;
        match request.dwData {
            1 => Some(utf16(&client.account)),
            3 => Some(format!("dev-local-ticket-{}", client.account).into_bytes()),
            5 => Some(client.servers.clone()),
            7 if request.cbData == 0 => Some(Vec::new()),
            7 if !request.lpData.is_null() => Some(
                unsafe {
                    std::slice::from_raw_parts(request.lpData.cast(), request.cbData as usize)
                }
                .to_vec(),
            ),
            _ => None,
        }
    });
    if let Some(payload) = payload {
        let reply = COPYDATASTRUCT {
            dwData: request.dwData + 1,
            cbData: payload.len() as u32,
            lpData: payload.as_ptr().cast_mut().cast(),
        };
        unsafe {
            SendMessageW(
                sender as HWND,
                WM_COPYDATA,
                hwnd as usize,
                &reply as *const _ as isize,
            )
        };
    }
    1
}

pub struct Broker(HWND);

impl Broker {
    pub fn new() -> io::Result<Self> {
        unsafe {
            let name = w!("LAUNCHER_CLASS");
            if !FindWindowW(name, w!("LAUNCHER_WINDOW")).is_null() {
                return Err(io::Error::new(
                    io::ErrorKind::AlreadyExists,
                    "Another TERA launcher is running",
                ));
            }
            let instance = GetModuleHandleW(ptr::null());
            let class = WNDCLASSW {
                lpfnWndProc: Some(procedure),
                hInstance: instance,
                lpszClassName: name,
                ..Default::default()
            };
            if RegisterClassW(&class) == 0 {
                return Err(io::Error::last_os_error());
            }
            let hwnd = CreateWindowExW(
                0,
                name,
                w!("LAUNCHER_WINDOW"),
                0,
                0,
                0,
                0,
                0,
                ptr::null_mut(),
                ptr::null_mut(),
                instance,
                ptr::null(),
            );
            if hwnd.is_null() {
                let error = io::Error::last_os_error();
                UnregisterClassW(name, instance);
                return Err(error);
            }
            Ok(Self(hwnd))
        }
    }

    pub fn launch_multibox(&self, settings: &Settings) -> io::Result<Vec<u32>> {
        let count = settings.client_count.clamp(1, 4);
        let mut ids = Vec::with_capacity(count);
        for index in 0..count {
            let account = if index == 0 {
                settings.account.clone()
            } else {
                format!("{}{}", settings.account, index + 1)
            };
            ids.push(self.launch_with_account(settings, account)?);
        }
        Ok(ids)
    }

    pub fn launch_with_account(&self, settings: &Settings, account: String) -> io::Result<u32> {
        let exe = settings.client_exe_path.canonicalize()?;
        let process = Command::new(&exe)
            .current_dir(exe.parent().unwrap())
            .arg(format!("-LANGUAGEEXT={}", settings.language))
            .spawn()?;
        let id = process.id();
        CLIENTS.with_borrow_mut(|clients| {
            clients.retain(|_, c| matches!(c.process.try_wait(), Ok(None)));
            clients.insert(
                id,
                Client {
                    process,
                    account,
                    servers: server_list(settings),
                },
            );
        });
        Ok(id)
    }

    pub fn running(&self) -> usize {
        CLIENTS.with_borrow_mut(|clients| {
            clients.retain(|_, client| !matches!(client.process.try_wait(), Ok(Some(_))));
            clients.len()
        })
    }

    pub fn stop_clients(&self) -> io::Result<()> {
        CLIENTS.with_borrow_mut(|clients| {
            let mut last_error = None;
            for client in clients.values_mut() {
                if let Err(error) = client.process.kill()
                    && !matches!(client.process.try_wait(), Ok(Some(_)))
                {
                    last_error = Some(error);
                }
            }
            last_error.map_or(Ok(()), Err)
        })
    }
}

impl Drop for Broker {
    fn drop(&mut self) {
        unsafe {
            DestroyWindow(self.0);
            UnregisterClassW(w!("LAUNCHER_CLASS"), GetModuleHandleW(ptr::null()));
        }
    }
}
