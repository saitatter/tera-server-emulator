// SPDX-License-Identifier: AGPL-3.0-only
use super::transport::{accept_keys, read_frame_into, send_frame, send_work_frames};
use crate::{
    combat, companions, consumables, dialog, enchanting, gathering, handlers, inventory, lobby,
    merchant, npcs, online, party, persistence, quests::journal, services, social, territory,
    work_objects, world,
};
use std::{
    io,
    sync::Arc,
    time::{Duration, SystemTime, UNIX_EPOCH},
};
use tera_datacenter::RuntimeCatalog;
use tera_protocol::{OpcodeMap, field_u16, frame, opcode, packets::*, wire::Packet};
use tokio::{net::TcpStream, time::Instant};
async fn wait_until(deadline: Option<Instant>) {
    if let Some(deadline) = deadline {
        tokio::time::sleep_until(deadline).await;
    } else {
        std::future::pending::<()>().await;
    }
}
#[derive(Clone)]
pub(crate) struct ServerContext {
    pub(crate) name: Arc<str>,
    pub(crate) db: persistence::Database,
    pub(crate) players: online::Players,
    pub(crate) parties: party::Parties,
    pub(crate) npcs: npcs::WorldNpcs,
    pub(crate) opcodes: Arc<OpcodeMap>,
    pub(crate) catalog: Arc<RuntimeCatalog>,
    pub(crate) fallback_usage: Arc<crate::fallbacks::Usage>,
    pub(crate) trace_work_travel: bool,
    pub(crate) timing: Option<Arc<crate::timing::Trace>>,
    pub(crate) status_port: u16,
}

pub(crate) async fn serve(mut stream: TcpStream, ctx: ServerContext) -> io::Result<()> {
    let ServerContext {
        name,
        db,
        players,
        parties,
        npcs,
        opcodes,
        catalog,
        fallback_usage,
        trace_work_travel,
        timing,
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
        // The simulation can target this player from newly visible NPCs after
        // the previous dispatch writes the spawn frames to this connection.
        if let Some(active) = &visit {
            active.sync_online_visible_npcs();
        }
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
                        Some(event) = active.work_inbox.recv(), if active.entered() => {
                            let frames = match event {
                                online::WorkEvent::RefreshNpcs => {
                                    dialog::sync_world_npcs(db.clone(), catalog.clone(), npcs.clone(), active).await?
                                }
                                online::WorkEvent::Abnormality { origin, radius, id, duration_ms }
                                    if active.vitals().hp > 0
                                        && npcs::dist_sq_2d(active.location().1, origin) <= radius * radius =>
                                {
                                    active.apply_abnormality(id, duration_ms)?
                                }
                                _ => Vec::new(),
                            };
                            for reply in frames {
                                send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                            }
                            active.sync_online_visible_npcs();
                        }
                        _ = wait_until(active.gathering.deadline()) => {
                            for reply in gathering::tick(db.clone(), catalog.clone(), active).await? {
                                send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                            }
                            if active.entered() {
                                for reply in dialog::sync_world_npcs(db.clone(), catalog.clone(), npcs.clone(), active).await? {
                                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                                }
                                active.sync_online_visible_npcs();
                            }
                        }
                        _ = wait_until(active.pending_recipe.as_ref().map(|recipe| recipe.ready_at)) => {
                            for reply in consumables::finish_recipe(db.clone(), catalog.clone(), active).await? {
                                send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                            }
                            if active.entered() {
                                for reply in dialog::sync_world_npcs(db.clone(), catalog.clone(), npcs.clone(), active).await? {
                                    send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                                }
                                active.sync_online_visible_npcs();
                            }
                        }
                        _ = wait_until(active.work_objects.deadline()) => {
                            let replies = work_objects::tick(db.clone(), catalog.clone(), &npcs, active).await?;
                            send_work_frames(&mut writer, &mut crypto.outbound, opcodes, replies, trace_work_travel, active.game_id()).await?;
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
                                active.sync_online_visible_npcs();
                            }
                        }
                        _ = wait_until(active.combat.deadline()) => {
                            for reply in combat::tick(db.clone(), catalog.clone(), npcs.clone(), active, timing.as_deref()).await? {
                                send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                            }
                        }
                        _ = wait_until(abnormality_deadline) => {
                            for reply in active.expire_abnormalities()? {
                                send_frame(&mut writer, &mut crypto.outbound, opcodes, reply).await?;
                            }
                        }
                        _ = wait_until(active.companion_tick) => {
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
                    fallback_usage.clone(),
                    catalog.clone(),
                    owner.clone(),
                    &packet,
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
                    v.dialogs.refresh_world_locations(&npcs, v.world_space());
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
                    replies.extend(v.initial_vitals_packets()?);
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
                active
                    .dialogs
                    .refresh_world_locations(&npcs, active.world_space());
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
            if let Some(active) = visit.as_mut().filter(|v| v.entered()) {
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
                    active.refresh_stat_inputs().await?;
                    update.frames.push(active.build_stat_update().encode()?);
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
                    persistence::with_database(db.clone(), move |db| {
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
                    persistence::with_database(db.clone(), move |db| {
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
                // Local servers report unlimited play time (type 6, zero seconds).
                opcode::C_REQUEST_PLAYTIME => vec![frame(
                    opcode::S_REMAIN_PLAY_TIME,
                    &[6, 0, 0, 0, 0, 0, 0, 0],
                )?],
                opcode::C_SIMPLE_TIP_REPEAT_CHECK => {
                    let tip = packet
                        .get(4..8)
                        .map_or([0; 4], |b| [b[0], b[1], b[2], b[3]]);
                    let mut body = tip.to_vec();
                    body.push(0);
                    vec![frame(opcode::S_SIMPLE_TIP_REPEAT_CHECK, &body)?]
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
                && let Some(reply) =
                    lobby::dispatch(db.clone(), owner.clone(), code, std::mem::take(&mut packet))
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
