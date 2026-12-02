// SPDX-License-Identifier: AGPL-3.0-only
mod actors;
mod combat;
mod companions;
mod consumables;
mod dialog;
mod enchanting;
mod gathering;
mod handlers;
mod inventory;
mod journal;
mod lobby;
mod merchant;
mod npcs;
mod online;
mod party;
mod peers;
mod progression;
mod services;
mod social;
mod status;
mod territory;
#[cfg(test)]
mod tests;
mod vitals;
mod work_objects;
mod world;
use std::{
    env, io,
    sync::Arc,
    time::{Duration, SystemTime, UNIX_EPOCH},
};
use tera_crypto::Session;
use tera_datacenter::RuntimeCatalog;
use tera_protocol::{OpcodeMap, field_u16, frame, invalid, opcode};
use tera_protocol::{packets::*, wire::Packet};
use tokio::{
    io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt},
    net::{TcpListener, TcpStream},
    sync::watch,
    task::JoinSet,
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

#[cfg(test)]
async fn read_frame(
    stream: &mut (impl AsyncRead + Unpin),
    cipher: &mut tera_crypto::Pike,
) -> io::Result<Vec<u8>> {
    let mut bytes = Vec::new();
    read_frame_into(stream, cipher, &mut bytes).await?;
    Ok(bytes)
}

async fn read_frame_into(
    stream: &mut (impl AsyncRead + Unpin),
    cipher: &mut tera_crypto::Pike,
    bytes: &mut Vec<u8>,
) -> io::Result<()> {
    let mut header = [0; 4];
    stream.read_exact(&mut header).await?;
    cipher.apply(&mut header);
    let length = usize::from(field_u16(&header, 0)?);
    if length < 4 {
        return Err(invalid());
    }
    bytes.resize(length, 0);
    bytes[..4].copy_from_slice(&header);
    stream.read_exact(&mut bytes[4..]).await?;
    cipher.apply(&mut bytes[4..]);
    Ok(())
}

async fn send_frame(
    stream: &mut (impl AsyncWrite + Unpin),
    cipher: &mut tera_crypto::Pike,
    opcodes: &OpcodeMap,
    mut frame: Vec<u8>,
) -> io::Result<()> {
    let code = opcodes
        .outgoing(field_u16(&frame, 2)?)
        .ok_or_else(invalid)?;
    frame[2..4].copy_from_slice(&code.to_le_bytes());
    cipher.apply(&mut frame);
    stream.write_all(&frame).await
}

#[derive(Clone)]
struct ServerContext {
    name: Arc<str>,
    db: lobby::Database,
    players: online::Players,
    parties: party::Parties,
    npcs: npcs::WorldNpcs,
    opcodes: Arc<OpcodeMap>,
    catalog: Arc<RuntimeCatalog>,
    status_port: u16,
}

async fn serve(mut stream: TcpStream, ctx: ServerContext) -> io::Result<()> {
    let ServerContext {
        name,
        db,
        players,
        parties,
        npcs,
        opcodes,
        catalog,
        status_port,
    } = ctx;
    let name = name.as_ref();
    let opcodes = opcodes.as_ref();
    stream.set_nodelay(true)?;
    let mut crypto =
        tokio::time::timeout(Duration::from_secs(10), accept_keys(&mut stream)).await??;
    let (mut reader, mut writer) = stream.into_split();
    let mut account: Option<String> = None;
    let mut visit: Option<world::Visit> = None;
    let mut last_character_id: Option<i32> = None;
    let mut packet = Vec::with_capacity(4096);
    loop {
        // Keep the frame read alive while sending peer messages. Dropping a partial
        // read here would misalign both TCP framing and the inbound cipher.
        {
            let frame = read_frame_into(&mut reader, &mut crypto.inbound, &mut packet);
            tokio::pin!(frame);
            if let Some(active) = &mut visit {
                loop {
                    let abnormality_deadline = active.abnormality_deadline();
                    tokio::select! {
                        packet = &mut frame => break packet?,
                        Some(message) = active.inbox.recv() => {
                            send_frame(&mut writer, &mut crypto.outbound, opcodes, message).await?;
                        }
                        _ = gathering::wait(active.gathering.deadline()) => {
                            for reply in gathering::tick(db.clone(), catalog.clone(), active).await? {
                                send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                            }
                            if active.entered() {
                                for reply in dialog::sync_world_npcs(db.clone(), catalog.clone(), npcs.clone(), active).await? {
                                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                                }
                            }
                        }
                        _ = gathering::wait(active.work_objects.deadline()) => {
                            for reply in work_objects::tick(db.clone(), catalog.clone(), active).await? {
                                send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                            }
                            if active.entered() {
                                for reply in dialog::refresh_markers(db.clone(), catalog.clone(), active).await? {
                                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                                }
                                for reply in gathering::sync_quest_collections(db.clone(), catalog.clone(), active).await? {
                                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                                }
                                for reply in dialog::sync_world_npcs(db.clone(), catalog.clone(), npcs.clone(), active).await? {
                                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                                }
                            }
                        }
                        _ = gathering::wait(active.combat.deadline()) => {
                            for reply in combat::tick(db.clone(), catalog.clone(), npcs.clone(), active).await? {
                                send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                            }
                        }
                        _ = gathering::wait(abnormality_deadline) => {
                            for reply in active.expire_abnormalities()? {
                                send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                            }
                        }
                        _ = gathering::wait(active.companion_tick) => {
                            for reply in active.move_companion()? {
                                send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                            }
                        }
                    }
                }
            } else {
                frame.await?
            }
        }
        let Some(code) = opcodes.incoming(field_u16(&packet, 2)?) else {
            continue;
        };
        packet[2..4].copy_from_slice(&code.to_le_bytes());
        if handlers::Registry::has(code, handlers::Handler::SelectUser) && visit.is_none() {
            if let Some(owner) = &account {
                visit = world::Visit::select(
                    db.clone(),
                    players.clone(),
                    parties.clone(),
                    owner.clone(),
                    &packet,
                    catalog.npc_template_count() > 10,
                )
                .await?;
                if let Some(v) = &visit {
                    last_character_id = Some(v.character().Id);
                    for reply in v.load()? {
                        send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                    }
                }
            }
            continue;
        }
        if handlers::Registry::has(code, handlers::Handler::WorldVisit) {
            if let Some(v) = &mut visit {
                let before = v.location();
                let mut replies = v.handle(code, &packet)?;
                if code == opcode::C_PLAYER_LOCATION {
                    replies.extend(merchant::close_if_outside(v)?);
                    let (user, location) = (v.game_id(), v.location());
                    replies.extend(v.gathering.on_movement(user, location)?);
                    replies.extend(v.dialogs.on_movement(&catalog, user, location)?);
                    v.schedule_companion();
                    if v.entered() && before != location {
                        let changes =
                            territory::apply(db.clone(), catalog.clone(), v, Some(before)).await?;
                        if changes.journal {
                            replies.extend(journal::refresh(db.clone(), catalog.clone(), v).await?);
                            replies.extend(
                                dialog::refresh_markers(db.clone(), catalog.clone(), v).await?,
                            );
                        }
                        if changes.inventory {
                            replies
                                .extend(inventory::initial(db.clone(), catalog.clone(), v).await?);
                        }
                        replies.extend(
                            dialog::sync_world_npcs(db.clone(), catalog.clone(), npcs.clone(), v)
                                .await?,
                        );
                    }
                }
                if code == opcode::C_LOAD_TOPO_FIN
                    && !replies.is_empty()
                    && let Some(owner) = account.as_ref()
                {
                    let item_level = inventory::current_item_level(
                        db.clone(),
                        catalog.clone(),
                        v.character().Id,
                    )
                    .await?;
                    replies.extend(v.initial_vitals_packets(item_level)?);
                    territory::apply(db.clone(), catalog.clone(), v, None).await?;
                    replies.extend(inventory::initial(db.clone(), catalog.clone(), v).await?);
                    replies.extend(journal::initial(db.clone(), catalog.clone(), v).await?);
                    replies.push(services::crest_info(db.clone(), v.character().Id).await?);
                    replies.extend(v.load_settings(owner.clone()).await?);
                    replies.push(
                        social::initial_block_list(db.clone(), players.clone(), v.character().Id)
                            .await?,
                    );
                    v.gathering = gathering::Gathering::load(
                        db.clone(),
                        &catalog,
                        v.character().Id,
                        v.location().0,
                    )
                    .await?;
                    replies.extend(v.gathering.spawn_ready(tokio::time::Instant::now())?);
                    replies.extend(
                        gathering::sync_quest_collections(db.clone(), catalog.clone(), v).await?,
                    );
                    replies.extend(dialog::spawn_initial(db.clone(), catalog.clone(), v).await?);
                    replies.extend(
                        dialog::sync_world_npcs(db.clone(), catalog.clone(), npcs.clone(), v)
                            .await?,
                    );
                    replies.extend(work_objects::sync(db.clone(), catalog.clone(), v).await?);
                }
                if code == opcode::C_RETURN_TO_LOBBY {
                    let char_id = v.character().Id;
                    npcs.lock().unwrap().cleanup_solo(char_id);
                    visit.take();
                }
                for reply in replies {
                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                }
            }
            continue;
        }
        if handlers::Registry::has(code, handlers::Handler::Combat) {
            if let Some(active) = visit.as_mut().filter(|v| v.entered()) {
                for reply in combat::dispatch(
                    db.clone(),
                    catalog.clone(),
                    npcs.clone(),
                    active,
                    code,
                    &packet,
                )
                .await?
                {
                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                }
            }
            continue;
        }
        if handlers::Registry::has(code, handlers::Handler::NpcDialog) {
            if let Some(active) = visit.as_mut().filter(|v| v.entered()) {
                for reply in
                    dialog::dispatch(db.clone(), catalog.clone(), active, code, &packet).await?
                {
                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                }
                if active.entered() {
                    for reply in work_objects::sync(db.clone(), catalog.clone(), active).await? {
                        send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                    }
                    for reply in
                        gathering::sync_quest_collections(db.clone(), catalog.clone(), active)
                            .await?
                    {
                        send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                    }
                    for reply in
                        dialog::sync_world_npcs(db.clone(), catalog.clone(), npcs.clone(), active)
                            .await?
                    {
                        send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                    }
                }
            }
            continue;
        }
        if handlers::Registry::has(code, handlers::Handler::WorkObject) {
            if let Some(active) = visit.as_mut().filter(|v| v.entered()) {
                for reply in
                    work_objects::dispatch(db.clone(), catalog.clone(), active, code, &packet)
                        .await?
                {
                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                }
            }
            continue;
        }
        if handlers::Registry::has(code, handlers::Handler::Gathering) {
            if let Some(active) = visit.as_mut().filter(|v| v.entered()) {
                for reply in gathering::dispatch(active, code, &packet)? {
                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                }
            }
            continue;
        }
        if handlers::Registry::has(code, handlers::Handler::Consumable)
            && let Some(active) = visit.as_mut().filter(|v| v.entered())
            && let Some(replies) =
                consumables::use_configured_item(db.clone(), catalog.clone(), active, &packet)
                    .await?
        {
            for reply in replies {
                send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
            }
            if active.entered() {
                for reply in work_objects::sync(db.clone(), catalog.clone(), active).await? {
                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                }
                for reply in
                    gathering::sync_quest_collections(db.clone(), catalog.clone(), active).await?
                {
                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                }
                for reply in
                    dialog::sync_world_npcs(db.clone(), catalog.clone(), npcs.clone(), active)
                        .await?
                {
                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                }
            }
            continue;
        }
        if handlers::Registry::has(code, handlers::Handler::Enchanting)
            && let Some(active) = visit.as_mut().filter(|v| v.entered())
            && let Some(replies) =
                enchanting::dispatch(db.clone(), catalog.clone(), active, code, &packet).await?
        {
            for reply in replies {
                send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
            }
            continue;
        }
        if handlers::Registry::has(code, handlers::Handler::Merchant)
            && let Some(active) = visit.as_mut().filter(|v| v.entered())
            && let Some(replies) =
                merchant::dispatch(db.clone(), catalog.clone(), active, code, &packet).await?
        {
            for reply in replies {
                send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
            }
            continue;
        }
        if handlers::Registry::has(code, handlers::Handler::Inventory) {
            if let Some(active) = visit.as_ref().filter(|v| v.entered()) {
                let mut update = inventory::dispatch(
                    db.clone(),
                    catalog.clone(),
                    active,
                    code,
                    std::mem::take(&mut packet),
                )
                .await?;
                if let Some(appearance) = update.appearance {
                    update.frames.push(active.publish_equipment(appearance)?);
                }
                for reply in update.frames {
                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                }
            }
            continue;
        }
        if handlers::Registry::has(code, handlers::Handler::Journal) {
            if let Some(active) = visit.as_mut().filter(|v| v.entered()) {
                for reply in
                    journal::dispatch(db.clone(), catalog.clone(), active, code, &packet).await?
                {
                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                }
                if code == opcode::C_CANCEL_QUEST {
                    for reply in
                        dialog::refresh_markers(db.clone(), catalog.clone(), active).await?
                    {
                        send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                    }
                }
            }
            continue;
        }
        if handlers::Registry::has(code, handlers::Handler::Services) {
            if let Some(active) = visit.as_mut().filter(|v| v.entered()) {
                for reply in services::dispatch(
                    db.clone(),
                    catalog.clone(),
                    active,
                    status_port,
                    code,
                    &packet,
                )
                .await?
                {
                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                }
            }
            continue;
        }
        if handlers::Registry::has(code, handlers::Handler::AccountSettings) {
            if let Some(owner) = account.clone() {
                let request = C_SAVE_CLIENT_ACCOUNT_SETTING::decode(&packet)?;
                if !request.Data.is_empty() {
                    lobby::with_database(db.clone(), move |db| {
                        db.save_client_settings(
                            tera_database::SettingsOwner::Account(&owner),
                            &request.Data,
                        )
                        .map_err(io::Error::other)
                    })
                    .await?;
                }
            }
            continue;
        }
        if handlers::Registry::has(code, handlers::Handler::UserSettings) {
            if let Some(v) = &visit {
                v.save_settings(&packet).await?;
            } else if let Some(char_id) = last_character_id {
                let request = C_SAVE_CLIENT_USER_SETTING::decode(&packet)?;
                if !request.Data.is_empty() {
                    lobby::with_database(db.clone(), move |db| {
                        db.save_client_settings(
                            tera_database::SettingsOwner::Character(char_id),
                            &request.Data,
                        )
                        .map_err(io::Error::other)
                    })
                    .await?;
                }
            }
            continue;
        }
        if handlers::Registry::has(code, handlers::Handler::SectionVisit) {
            if let Some(v) = &visit
                && v.entered()
            {
                let reply = v.visit_section(&packet).await?;
                send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
            }
            continue;
        }
        if handlers::Registry::has(code, handlers::Handler::Social) {
            if let Some(active) = visit.as_ref().filter(|v| v.entered()) {
                for reply in social::dispatch(
                    db.clone(),
                    players.clone(),
                    active,
                    code,
                    std::mem::take(&mut packet),
                )
                .await?
                {
                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                }
            }
            continue;
        }
        if handlers::Registry::has(code, handlers::Handler::Chat) {
            if let Some(active) = visit.as_mut().filter(|v| v.entered()) {
                let request = C_CHAT::decode(&packet)?;
                let plain = social::plain_chat(&request.Message);
                let replies = if let Some(replies) =
                    companions::command(db.clone(), &catalog, active, plain).await?
                {
                    replies
                } else if let Some(replies) = world_chat_command(active, plain)? {
                    replies
                } else {
                    social::chat(&players, &parties, active, request)?
                };
                for reply in replies {
                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                }
            }
            continue;
        }
        if handlers::Registry::has(code, handlers::Handler::Party) {
            if let Some(active) = visit.as_ref().filter(|v| v.entered()) {
                if code == opcode::C_REQUEST_CONTRACT
                    && let Some(replies) =
                        inventory::open_warehouse(db.clone(), catalog.clone(), active, &packet)
                            .await?
                {
                    for reply in replies {
                        send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                    }
                    continue;
                }
                for reply in party::dispatch(
                    db.clone(),
                    &players,
                    &parties,
                    active.character().Id,
                    code,
                    &packet,
                )
                .await?
                {
                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                }
            }
            continue;
        }
        let system_replies = if handlers::Registry::has(code, handlers::Handler::System) {
            match code {
                opcode::C_EXIT => {
                    visit.take();
                    vec![
                        S_PREPARE_EXIT::default().encode()?,
                        S_EXIT::default().encode()?,
                    ]
                }
                opcode::C_CANCEL_EXIT => vec![S_CANCEL_EXIT::default().encode()?],
                opcode::C_CANCEL_RETURN_TO_LOBBY if visit.is_some() => {
                    vec![S_CANCEL_RETURN_TO_LOBBY::default().encode()?]
                }
                _ => Vec::new(),
            }
        } else {
            Vec::new()
        };
        if !system_replies.is_empty() {
            for reply in system_replies {
                send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
            }
            continue;
        }
        if handlers::Registry::has(code, handlers::Handler::Lobby) {
            if visit.is_some() {
                continue;
            }
            if let Some(owner) = account.as_ref()
                && let Some(reply) = lobby::dispatch(
                    db.clone(),
                    owner.clone(),
                    code,
                    std::mem::take(&mut packet),
                    catalog.npc_template_count() > 10,
                )
                .await?
            {
                send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
            }
            continue;
        }
        if !handlers::Registry::has(code, handlers::Handler::Handshake) {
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
            let reply = frame(opcode, &body)?;
            send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
        }
    }
}

fn world_chat_command(visit: &mut world::Visit, text: &str) -> io::Result<Option<Vec<Vec<u8>>>> {
    let mut parts = text.split_whitespace();
    match parts.next() {
        Some("!mount") => {
            let id = parts
                .next()
                .and_then(|s| s.parse::<u32>().ok())
                .unwrap_or(0);
            Ok(Some(visit.set_mount(id, 0)?))
        }
        Some("!buff") => {
            let Some(id) = parts.next().and_then(|s| s.parse::<u32>().ok()) else {
                return Ok(Some(Vec::new()));
            };
            let ms = parts
                .next()
                .and_then(|s| s.parse::<u64>().ok())
                .unwrap_or(10_000)
                .clamp(50, 3_600_000);
            Ok(Some(visit.apply_abnormality(id, ms)?))
        }
        _ => Ok(None),
    }
}

async fn shutdown(managed: bool) {
    if managed {
        // A pipe owned by the launcher closes on Stop or when the launcher exits.
        let (sender, receiver) = tokio::sync::oneshot::channel();
        std::thread::spawn(move || {
            let _ = io::copy(&mut io::stdin().lock(), &mut io::sink());
            let _ = sender.send(());
        });
        tokio::select! { _ = receiver => {}, _ = tokio::signal::ctrl_c() => {} }
    } else {
        let _ = tokio::signal::ctrl_c().await;
    }
}

#[tokio::main]
async fn main() -> io::Result<()> {
    handlers::Registry::validate()?;
    eprintln!(
        "Registered {} packet handler routes",
        handlers::Registry::route_count()
    );
    let host = env::var("TERA_BIND_ADDRESS").unwrap_or_else(|_| "127.0.0.1".into());
    let port = env::var("TERA_PORT")
        .ok()
        .and_then(|s| s.parse().ok())
        .unwrap_or(7801);
    let name: Arc<str> = env::var("TERA_SERVER_NAME")
        .unwrap_or_else(|_| "TeraEmu-115.02".into())
        .into();
    let listener = TcpListener::bind((host.as_str(), port)).await?;
    let status_port = env::var("TERA_STATUS_PORT")
        .ok()
        .and_then(|v| v.parse::<u16>().ok())
        .unwrap_or(7802);
    let status_listener = TcpListener::bind(("127.0.0.1", status_port)).await?;
    let path = std::path::PathBuf::from(
        env::var_os("TERA_DB_PATH").unwrap_or_else(|| "data/tera.db".into()),
    );
    if let Some(dir) = path.parent().filter(|dir| !dir.as_os_str().is_empty()) {
        std::fs::create_dir_all(dir)?;
    }
    let db = Arc::new(std::sync::Mutex::new(
        tera_database::Store::open(&path).map_err(io::Error::other)?,
    ));
    let path = env::var_os("TERA_OPCODE_MAP").map(std::path::PathBuf::from);
    let opcodes = Arc::new(OpcodeMap::load(path.as_deref())?);
    let players = online::Players::default();
    players.lock().unwrap().solo_zones = env::var("TERA_SOLO_ZONES")
        .unwrap_or_default()
        .split(',')
        .map(str::trim)
        .filter(|zone| !zone.is_empty())
        .map(str::parse)
        .collect::<Result<_, _>>()
        .map_err(|error| io::Error::new(io::ErrorKind::InvalidInput, error))?;
    let parties = party::Parties::default();
    let world_npcs = npcs::WorldNpcs::default();
    let cache_path = env::var_os("TERA_GAME_DATA_PATH").unwrap_or_else(|| "data/game_data".into());
    let dc_path = env::var_os("TERA_DATACENTER_PATH")
        .unwrap_or_else(|| "client/S1Game/S1Data/DataCenter_Final_EUR.dat".into());
    let mut catalog = RuntimeCatalog::load(
        std::path::Path::new(&cache_path),
        std::path::Path::new(&dc_path),
    )?;
    if let Some(path) = env::var_os("TERA_WORLD_CONTENT_PATH") {
        catalog.load_world_content(std::path::Path::new(&path))?;
    } else {
        catalog.load_world_content(std::path::Path::new("config/world_content.json"))?;
        catalog.load_world_content(std::path::Path::new("data/world_content.local.json"))?;
    }
    if let Some(path) = env::var_os("TERA_GAMEPLAY_RULES_PATH") {
        catalog.load_gameplay_rules(std::path::Path::new(&path))?;
    }
    let catalog = Arc::new(catalog);
    let router = status::router(status::HttpState {
        server: name.clone(),
        players: players.clone(),
        db: db.clone(),
        catalog: catalog.clone(),
    });
    let status_task = tokio::spawn(async move { axum::serve(status_listener, router).await });
    eprintln!("Rust game server listening on {}", listener.local_addr()?);
    let (closing, _) = watch::channel(false);
    let sim_npcs = world_npcs.clone();
    let sim_players = players.clone();
    let mut sim_close = closing.subscribe();
    let sim_task = tokio::spawn(async move {
        let mut interval = tokio::time::interval(Duration::from_millis(200));
        let mut ticks: u64 = 0;
        loop {
            tokio::select! {
                _ = interval.tick() => {
                    ticks = ticks.wrapping_add(1);
                    let mut npcs = sim_npcs.lock().unwrap();
                    npcs.tick(&sim_players);
                    if ticks.is_multiple_of(10) {
                        npcs.regenerate_vitals(&sim_players);
                    }
                }
                _ = sim_close.changed() => break,
            }
        }
    });
    let shutdown = shutdown(env::args_os().any(|arg| arg == "--managed"));
    tokio::pin!(shutdown);
    let mut sessions = JoinSet::new();
    loop {
        let (stream, _) = tokio::select! {
            result = listener.accept() => result?,
            _ = &mut shutdown => break,
            Some(result) = sessions.join_next() => {
                if let Err(e) = result { eprintln!("Session task ended: {e}"); }
                continue;
            }
        };
        let ctx = ServerContext {
            name: Arc::clone(&name),
            db: Arc::clone(&db),
            players: players.clone(),
            parties: parties.clone(),
            npcs: world_npcs.clone(),
            opcodes: opcodes.clone(),
            catalog: catalog.clone(),
            status_port,
        };
        let mut signal = closing.subscribe();
        sessions.spawn(async move {
            let result = tokio::select! {
                result = serve(stream, ctx) => result,
                _ = signal.changed() => Ok(()),
            };
            if let Err(err) = result
                && !matches!(
                    err.kind(),
                    io::ErrorKind::UnexpectedEof | io::ErrorKind::ConnectionReset
                )
            {
                eprintln!("Session ended: {err}");
            }
        });
    }
    closing.send_replace(true);
    let _ = sim_task.await;
    while sessions.join_next().await.is_some() {}
    status_task.abort();
    Ok(())
}
