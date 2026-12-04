// SPDX-License-Identifier: AGPL-3.0-only

//! Request routes. `handlers::Registry` declares which handler groups own each opcode, in
//! order; `run` executes one group and reports whether it answered the request. An opcode with
//! several groups (`C_USE_ITEM`, the contract requests) tries them in declaration order until
//! one returns [`Outcome::Handled`].

use super::dispatch::{ServerContext, Session};
use crate::{
    combat, companions, consumables, dialog, enchanting, gathering, handlers::Handler, inventory,
    lobby, merchant, party, persistence, quests::journal, services, social, territory,
    work_objects, world,
};
use std::{
    io,
    time::{SystemTime, UNIX_EPOCH},
};
use tera_protocol::{frame, opcode, packets::*, wire::Packet};

#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum Outcome {
    Handled,
    /// The group declined the request; the next registered group may answer it.
    Pass,
}

use Outcome::{Handled, Pass};

pub(super) async fn run(
    handler: Handler,
    session: &mut Session,
    ctx: &ServerContext,
    code: u16,
    packet: &mut Vec<u8>,
) -> io::Result<Outcome> {
    match handler {
        Handler::SelectUser => select_user(session, ctx, packet).await,
        Handler::WorldVisit => world_visit(session, ctx, code, packet).await,
        Handler::Combat => combat(session, ctx, code, packet).await,
        Handler::NpcDialog => npc_dialog(session, ctx, code, packet).await,
        Handler::WorkObject => work_object(session, ctx, code, packet).await,
        Handler::Gathering => gathering(session, code, packet).await,
        Handler::Consumable => consumable(session, ctx, packet).await,
        Handler::Enchanting => enchanting(session, ctx, code, packet).await,
        Handler::Merchant => merchant(session, ctx, code, packet).await,
        Handler::Inventory => inventory(session, ctx, code, packet).await,
        Handler::Journal => journal(session, ctx, code, packet).await,
        Handler::Services => services(session, ctx, code, packet).await,
        Handler::AccountSettings => account_settings(session, ctx, packet).await,
        Handler::UserSettings => user_settings(session, ctx, packet).await,
        Handler::SectionVisit => section_visit(session, packet).await,
        Handler::Social => social(session, ctx, code, packet).await,
        Handler::Chat => chat(session, ctx, packet).await,
        Handler::Party => party(session, ctx, code, packet).await,
        Handler::System => system(session, code, packet).await,
        Handler::Lobby => lobby(session, ctx, code, packet).await,
        Handler::Handshake => handshake(session, ctx, code, packet).await,
        Handler::Ignore => Ok(Handled),
    }
}

fn entered(visit: &mut Option<world::Visit>) -> Option<&mut world::Visit> {
    visit.as_mut().filter(|v| v.entered())
}

/// Quest-dependent world state the client sees after an interaction changes quest progress.
async fn sync_quest_world(
    session: &mut Session,
    ctx: &ServerContext,
    include_work_objects: bool,
) -> io::Result<()> {
    let Some(active) = entered(&mut session.visit) else {
        return Ok(());
    };
    if include_work_objects {
        let frames = work_objects::sync(ctx.db.clone(), ctx.catalog.clone(), active).await?;
        session.out.send_all(frames).await?;
    }
    let frames =
        gathering::sync_quest_collections(ctx.db.clone(), ctx.catalog.clone(), active).await?;
    session.out.send_all(frames).await?;
    let frames = dialog::sync_world_npcs(
        ctx.db.clone(),
        ctx.catalog.clone(),
        ctx.npcs.clone(),
        active,
    )
    .await?;
    session.out.send_all(frames).await
}

async fn select_user(
    session: &mut Session,
    ctx: &ServerContext,
    packet: &[u8],
) -> io::Result<Outcome> {
    if session.visit.is_some() {
        return Ok(Pass);
    }
    let Some(owner) = session.account.clone() else {
        return Ok(Handled);
    };
    session.visit = world::Visit::select(
        ctx.db.clone(),
        ctx.players.clone(),
        ctx.parties.clone(),
        ctx.fallback_usage.clone(),
        ctx.catalog.clone(),
        owner,
        packet,
    )
    .await?;
    if let Some(v) = &session.visit {
        session.last_character_id = Some(v.character().Id);
        session.out.send_all(v.load()?).await?;
    }
    Ok(Handled)
}

async fn world_visit(
    session: &mut Session,
    ctx: &ServerContext,
    code: u16,
    packet: &[u8],
) -> io::Result<Outcome> {
    let Some(v) = &mut session.visit else {
        return Ok(Handled);
    };
    let (db, catalog, npcs) = (&ctx.db, &ctx.catalog, &ctx.npcs);
    let before = v.location();
    let mut replies = v.handle(code, packet)?;
    if code == opcode::C_PLAYER_LOCATION {
        replies.extend(merchant::close_if_outside(v)?);
        let (user, location) = (v.game_id(), v.location());
        replies.extend(v.gathering.on_movement(user, location)?);
        let report = C_PLAYER_LOCATION::decode(packet)?;
        replies.extend(work_objects::on_movement(
            v,
            [report.DestX, report.DestY, report.DestZ],
        )?);
        v.dialogs.refresh_world_locations(npcs, v.world_space());
        replies.extend(v.dialogs.on_movement(catalog, user, location)?);
        v.schedule_companion();
        if v.entered() && before != location {
            let changes = territory::apply(db.clone(), catalog.clone(), v, Some(before)).await?;
            if changes.journal {
                replies.extend(journal::refresh(db.clone(), catalog.clone(), v).await?);
                replies.extend(dialog::refresh_markers(db.clone(), catalog.clone(), v).await?);
            }
            if changes.inventory {
                replies.extend(inventory::initial(db.clone(), catalog.clone(), v).await?);
            }
            replies.extend(
                dialog::sync_world_npcs(db.clone(), catalog.clone(), npcs.clone(), v).await?,
            );
        }
    }
    if code == opcode::C_LOAD_TOPO_FIN
        && !replies.is_empty()
        && let Some(owner) = session.account.as_ref()
    {
        replies.extend(v.initial_vitals_packets()?);
        territory::apply(db.clone(), catalog.clone(), v, None).await?;
        replies.extend(inventory::initial(db.clone(), catalog.clone(), v).await?);
        replies.extend(journal::initial(db.clone(), catalog.clone(), v).await?);
        replies.push(services::crest_info(db.clone(), v.character().Id).await?);
        replies.extend(v.load_settings(owner.clone()).await?);
        replies.push(
            social::initial_block_list(db.clone(), ctx.players.clone(), v.character().Id).await?,
        );
        v.gathering =
            gathering::Gathering::load(db.clone(), catalog, v.character().Id, v.location().0)
                .await?;
        replies.extend(v.gathering.spawn_ready(tokio::time::Instant::now())?);
        replies.extend(gathering::sync_quest_collections(db.clone(), catalog.clone(), v).await?);
        replies.extend(dialog::spawn_initial(db.clone(), catalog.clone(), v).await?);
        replies
            .extend(dialog::sync_world_npcs(db.clone(), catalog.clone(), npcs.clone(), v).await?);
        replies.extend(work_objects::sync(db.clone(), catalog.clone(), v).await?);
    }
    if code == opcode::C_RETURN_TO_LOBBY {
        npcs.lock().unwrap().cleanup_solo(v.character().Id);
        session.visit = None;
    }
    session.out.send_all(replies).await?;
    Ok(Handled)
}

async fn combat(
    session: &mut Session,
    ctx: &ServerContext,
    code: u16,
    packet: &[u8],
) -> io::Result<Outcome> {
    if let Some(active) = entered(&mut session.visit) {
        let frames = combat::dispatch(
            ctx.db.clone(),
            ctx.catalog.clone(),
            ctx.npcs.clone(),
            active,
            code,
            packet,
        )
        .await?;
        session.out.send_all(frames).await?;
    }
    Ok(Handled)
}

async fn npc_dialog(
    session: &mut Session,
    ctx: &ServerContext,
    code: u16,
    packet: &[u8],
) -> io::Result<Outcome> {
    let Some(active) = entered(&mut session.visit) else {
        return Ok(Handled);
    };
    active
        .dialogs
        .refresh_world_locations(&ctx.npcs, active.world_space());
    let frames =
        dialog::dispatch(ctx.db.clone(), ctx.catalog.clone(), active, code, packet).await?;
    session.out.send_all(frames).await?;
    sync_quest_world(session, ctx, true).await?;
    Ok(Handled)
}

async fn work_object(
    session: &mut Session,
    ctx: &ServerContext,
    code: u16,
    packet: &[u8],
) -> io::Result<Outcome> {
    if let Some(active) = entered(&mut session.visit) {
        let frames =
            work_objects::dispatch(ctx.db.clone(), ctx.catalog.clone(), active, code, packet)
                .await?;
        session.out.send_all(frames).await?;
    }
    Ok(Handled)
}

async fn gathering(session: &mut Session, code: u16, packet: &[u8]) -> io::Result<Outcome> {
    if let Some(active) = entered(&mut session.visit) {
        let frames = gathering::dispatch(active, code, packet)?;
        session.out.send_all(frames).await?;
    }
    Ok(Handled)
}

async fn consumable(
    session: &mut Session,
    ctx: &ServerContext,
    packet: &[u8],
) -> io::Result<Outcome> {
    let Some(active) = entered(&mut session.visit) else {
        return Ok(Pass);
    };
    let Some(frames) =
        consumables::use_configured_item(ctx.db.clone(), ctx.catalog.clone(), active, packet)
            .await?
    else {
        return Ok(Pass);
    };
    session.out.send_all(frames).await?;
    sync_quest_world(session, ctx, true).await?;
    Ok(Handled)
}

async fn enchanting(
    session: &mut Session,
    ctx: &ServerContext,
    code: u16,
    packet: &[u8],
) -> io::Result<Outcome> {
    let Some(active) = entered(&mut session.visit) else {
        return Ok(Pass);
    };
    match enchanting::dispatch(ctx.db.clone(), ctx.catalog.clone(), active, code, packet).await? {
        Some(frames) => {
            session.out.send_all(frames).await?;
            Ok(Handled)
        }
        None => Ok(Pass),
    }
}

async fn merchant(
    session: &mut Session,
    ctx: &ServerContext,
    code: u16,
    packet: &[u8],
) -> io::Result<Outcome> {
    let Some(active) = entered(&mut session.visit) else {
        return Ok(Pass);
    };
    match merchant::dispatch(ctx.db.clone(), ctx.catalog.clone(), active, code, packet).await? {
        Some(frames) => {
            session.out.send_all(frames).await?;
            Ok(Handled)
        }
        None => Ok(Pass),
    }
}

async fn inventory(
    session: &mut Session,
    ctx: &ServerContext,
    code: u16,
    packet: &mut Vec<u8>,
) -> io::Result<Outcome> {
    let Some(active) = entered(&mut session.visit) else {
        return Ok(Handled);
    };
    let mut update = inventory::dispatch(
        ctx.db.clone(),
        ctx.catalog.clone(),
        active,
        code,
        std::mem::take(packet),
    )
    .await?;
    if let Some(appearance) = update.appearance {
        update.frames.push(active.publish_equipment(appearance)?);
        active.refresh_stat_inputs().await?;
        update.frames.push(active.build_stat_update().encode()?);
    }
    session.out.send_all(update.frames).await?;
    Ok(Handled)
}

async fn journal(
    session: &mut Session,
    ctx: &ServerContext,
    code: u16,
    packet: &[u8],
) -> io::Result<Outcome> {
    let Some(active) = entered(&mut session.visit) else {
        return Ok(Handled);
    };
    let mut frames =
        journal::dispatch(ctx.db.clone(), ctx.catalog.clone(), active, code, packet).await?;
    if code == opcode::C_CANCEL_QUEST {
        frames.extend(dialog::refresh_markers(ctx.db.clone(), ctx.catalog.clone(), active).await?);
    }
    session.out.send_all(frames).await?;
    Ok(Handled)
}

async fn services(
    session: &mut Session,
    ctx: &ServerContext,
    code: u16,
    packet: &[u8],
) -> io::Result<Outcome> {
    if let Some(active) = entered(&mut session.visit) {
        let frames = services::dispatch(
            ctx.db.clone(),
            ctx.catalog.clone(),
            active,
            ctx.status_port,
            code,
            packet,
        )
        .await?;
        session.out.send_all(frames).await?;
    }
    Ok(Handled)
}

async fn save_settings(
    ctx: &ServerContext,
    owner: SettingsTarget,
    data: Vec<u8>,
) -> io::Result<()> {
    if data.is_empty() {
        return Ok(());
    }
    persistence::with_database(ctx.db.clone(), move |db| {
        let owner = match &owner {
            SettingsTarget::Account(account) => tera_database::SettingsOwner::Account(account),
            SettingsTarget::Character(id) => tera_database::SettingsOwner::Character(*id),
        };
        db.save_client_settings(owner, &data)
            .map_err(io::Error::other)
    })
    .await
}

enum SettingsTarget {
    Account(String),
    Character(i32),
}

async fn account_settings(
    session: &mut Session,
    ctx: &ServerContext,
    packet: &[u8],
) -> io::Result<Outcome> {
    if let Some(owner) = session.account.clone() {
        let request = C_SAVE_CLIENT_ACCOUNT_SETTING::decode(packet)?;
        save_settings(ctx, SettingsTarget::Account(owner), request.Data).await?;
    }
    Ok(Handled)
}

async fn user_settings(
    session: &mut Session,
    ctx: &ServerContext,
    packet: &[u8],
) -> io::Result<Outcome> {
    if let Some(v) = &session.visit {
        v.save_settings(packet).await?;
    } else if let Some(char_id) = session.last_character_id {
        let request = C_SAVE_CLIENT_USER_SETTING::decode(packet)?;
        save_settings(ctx, SettingsTarget::Character(char_id), request.Data).await?;
    }
    Ok(Handled)
}

async fn section_visit(session: &mut Session, packet: &[u8]) -> io::Result<Outcome> {
    if let Some(v) = session.visit.as_ref().filter(|v| v.entered()) {
        let reply = v.visit_section(packet).await?;
        session.out.send(reply).await?;
    }
    Ok(Handled)
}

async fn social(
    session: &mut Session,
    ctx: &ServerContext,
    code: u16,
    packet: &mut Vec<u8>,
) -> io::Result<Outcome> {
    if let Some(active) = session.visit.as_ref().filter(|v| v.entered()) {
        let frames = social::dispatch(
            ctx.db.clone(),
            ctx.players.clone(),
            active,
            code,
            std::mem::take(packet),
        )
        .await?;
        session.out.send_all(frames).await?;
    }
    Ok(Handled)
}

async fn chat(session: &mut Session, ctx: &ServerContext, packet: &[u8]) -> io::Result<Outcome> {
    let Some(active) = entered(&mut session.visit) else {
        return Ok(Handled);
    };
    let request = C_CHAT::decode(packet)?;
    let plain = social::plain_chat(&request.Message);
    let frames = if let Some(frames) =
        companions::command(ctx.db.clone(), &ctx.catalog, active, plain).await?
    {
        frames
    } else if let Some(frames) = world_chat_command(active, plain)? {
        frames
    } else {
        social::chat(&ctx.players, &ctx.parties, active, request)?
    };
    session.out.send_all(frames).await?;
    Ok(Handled)
}

async fn party(
    session: &mut Session,
    ctx: &ServerContext,
    code: u16,
    packet: &[u8],
) -> io::Result<Outcome> {
    let Some(active) = session.visit.as_ref().filter(|v| v.entered()) else {
        return Ok(Handled);
    };
    if code == opcode::C_REQUEST_CONTRACT
        && let Some(frames) =
            inventory::open_warehouse(ctx.db.clone(), ctx.catalog.clone(), active, packet).await?
    {
        session.out.send_all(frames).await?;
        return Ok(Handled);
    }
    let frames = party::dispatch(
        ctx.db.clone(),
        &ctx.players,
        &ctx.parties,
        active.character().Id,
        code,
        packet,
    )
    .await?;
    session.out.send_all(frames).await?;
    Ok(Handled)
}

async fn system(session: &mut Session, code: u16, packet: &[u8]) -> io::Result<Outcome> {
    let frames = match code {
        opcode::C_EXIT => {
            session.visit = None;
            vec![
                S_PREPARE_EXIT::default().encode()?,
                S_EXIT::default().encode()?,
            ]
        }
        opcode::C_CANCEL_EXIT => vec![S_CANCEL_EXIT::default().encode()?],
        opcode::C_CANCEL_RETURN_TO_LOBBY if session.visit.is_some() => {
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
        _ => return Ok(Pass),
    };
    session.out.send_all(frames).await?;
    Ok(Handled)
}

async fn lobby(
    session: &mut Session,
    ctx: &ServerContext,
    code: u16,
    packet: &mut Vec<u8>,
) -> io::Result<Outcome> {
    if session.visit.is_some() {
        return Ok(Handled);
    }
    if let Some(owner) = session.account.clone()
        && let Some(reply) =
            lobby::dispatch(ctx.db.clone(), owner, code, std::mem::take(packet)).await?
    {
        session.out.send(reply).await?;
    }
    Ok(Handled)
}

async fn handshake(
    session: &mut Session,
    ctx: &ServerContext,
    code: u16,
    packet: &[u8],
) -> io::Result<Outcome> {
    let replies = match code {
        opcode::C_CHECK_VERSION => {
            tera_protocol::versions(packet)?;
            vec![(opcode::S_CHECK_VERSION, vec![1])]
        }
        opcode::C_LOGIN_ARBITER if session.account.is_none() => {
            let owner = tera_protocol::account(packet)?;
            session.account = Some(if owner.trim().is_empty() {
                "dev".to_owned()
            } else {
                owner
            });
            let mut info = 14u16.to_le_bytes().to_vec();
            info.extend(1u64.to_le_bytes());
            info.extend(
                ctx.name
                    .encode_utf16()
                    .chain([0])
                    .flat_map(u16::to_le_bytes),
            );
            let mut arbiter = Vec::new();
            tera_protocol::wire::Record::write(&S_LOGIN_ARBITER::default(), &mut arbiter)?;
            vec![
                (opcode::S_LOADING_SCREEN_CONTROL_INFO, vec![0]),
                (opcode::S_REMAIN_PLAY_TIME, vec![6, 0, 0, 0, 0, 0, 0, 0]),
                (opcode::S_LOGIN_ARBITER, arbiter),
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
        _ => return Ok(Handled),
    };
    for (opcode, body) in replies {
        session.out.send(frame(opcode, &body)?).await?;
    }
    Ok(Handled)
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
        Some("!passive") => {
            let state = parts.next().and_then(crate::npcs::toggle_debug_passive);
            eprintln!("[Debug] passive NPC toggle: {state:?}");
            Ok(Some(Vec::new()))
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
