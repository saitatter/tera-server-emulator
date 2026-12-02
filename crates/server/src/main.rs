// SPDX-License-Identifier: AGPL-3.0-only
mod lobby;
use std::{
    env, io,
    sync::Arc,
    time::{SystemTime, UNIX_EPOCH},
};
use tera_crypto::Session;
use tera_protocol::{field_u16, frame, invalid, opcode};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::{TcpListener, TcpStream},
};

async fn accept_keys(stream: &mut TcpStream) -> io::Result<Session> {
    stream.write_all(&1u32.to_le_bytes()).await?;
    let mut clients = [[0u8; 128]; 2];
    let mut servers = [[0u8; 128]; 2];
    for (client, server) in clients.iter_mut().zip(&mut servers) {
        stream.read_exact(client).await?;
        getrandom::fill(server).map_err(|e| io::Error::other(e.to_string()))?;
        stream.write_all(server).await?;
    }
    Ok(Session::server(
        &clients[0],
        &clients[1],
        &servers[0],
        &servers[1],
    ))
}

async fn read_frame(stream: &mut TcpStream, cipher: &mut tera_crypto::Pike) -> io::Result<Vec<u8>> {
    let mut header = [0; 4];
    stream.read_exact(&mut header).await?;
    cipher.apply(&mut header);
    let length = usize::from(field_u16(&header, 0)?);
    if length < 4 {
        return Err(invalid());
    }
    let mut bytes = vec![0; length];
    bytes[..4].copy_from_slice(&header);
    stream.read_exact(&mut bytes[4..]).await?;
    cipher.apply(&mut bytes[4..]);
    Ok(bytes)
}
async fn serve(mut stream: TcpStream, name: &str, db: lobby::Database) -> io::Result<()> {
    let mut crypto = accept_keys(&mut stream).await?;
    let mut account: Option<String> = None;
    loop {
        let packet = read_frame(&mut stream, &mut crypto.inbound).await?;
        let code = field_u16(&packet, 2)?;
        if lobby::handles(code) {
            if let Some(owner) = account.as_ref()
                && let Some(mut reply) =
                    lobby::dispatch(db.clone(), owner.clone(), code, packet).await?
            {
                crypto.outbound.apply(&mut reply);
                stream.write_all(&reply).await?;
            }
            continue;
        }
        let replies = match code {
            opcode::C_CHECK_VERSION => {
                tera_protocol::versions(&packet)?;
                vec![(opcode::S_CHECK_VERSION, vec![1])]
            }
            opcode::C_LOGIN_ARBITER if account.is_none() => {
                let owner = tera_protocol::account(&packet)?;
                account = Some(if owner.trim().is_empty() {
                    "dev".to_owned()
                } else {
                    owner
                });
                let mut info = 14u16.to_le_bytes().to_vec();
                info.extend(1u64.to_le_bytes());
                info.extend(name.encode_utf16().chain([0]).flat_map(u16::to_le_bytes));
                vec![
                    (opcode::S_LOADING_SCREEN_CONTROL_INFO, vec![0]),
                    (opcode::S_REMAIN_PLAY_TIME, vec![6, 0, 0, 0, 0, 0, 0, 0]),
                    (opcode::S_LOGIN_ARBITER, vec![1, 0, 0, 0, 0]),
                    (opcode::S_LOGIN_ACCOUNT_INFO, info),
                ]
            }
            opcode::C_REQUEST_GAMESTAT_PING => vec![(opcode::S_RESPONSE_GAMESTAT_PONG, vec![])],
            opcode::C_GUARD_PK_POLICY => vec![(opcode::S_GUARD_PK_POLICY, vec![0])],
            opcode::C_SERVER_TIME => {
                let now = SystemTime::now()
                    .duration_since(UNIX_EPOCH)
                    .map_err(io::Error::other)?;
                vec![(opcode::S_SERVER_TIME, now.as_secs().to_le_bytes().to_vec())]
            }
            _ => continue,
        };
        for (opcode, body) in replies {
            let mut reply = frame(opcode, &body)?;
            crypto.outbound.apply(&mut reply);
            stream.write_all(&reply).await?;
        }
    }
}

#[tokio::main]
async fn main() -> io::Result<()> {
    let host = env::var("TERA_BIND_ADDRESS").unwrap_or_else(|_| "127.0.0.1".into());
    let port = env::var("TERA_PORT")
        .ok()
        .and_then(|s| s.parse().ok())
        .unwrap_or(7801);
    let name: Arc<str> = env::var("TERA_SERVER_NAME")
        .unwrap_or_else(|_| "TeraEmu-115.02".into())
        .into();
    let listener = TcpListener::bind((host.as_str(), port)).await?;
    let path = std::path::PathBuf::from(
        env::var_os("TERA_DB_PATH").unwrap_or_else(|| "data/tera.db".into()),
    );
    if let Some(dir) = path.parent().filter(|dir| !dir.as_os_str().is_empty()) {
        std::fs::create_dir_all(dir)?;
    }
    let db = Arc::new(std::sync::Mutex::new(
        tera_database::Store::open(&path).map_err(io::Error::other)?,
    ));
    eprintln!("Rust game server listening on {}", listener.local_addr()?);
    loop {
        let (stream, _) = listener.accept().await?;
        let name = Arc::clone(&name);
        let db = Arc::clone(&db);
        tokio::spawn(async move {
            if let Err(err) = serve(stream, &name, db).await
                && err.kind() != io::ErrorKind::UnexpectedEof
            {
                eprintln!("Session ended: {err}");
            }
        });
    }
}
