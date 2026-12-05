// SPDX-License-Identifier: AGPL-3.0-only
use super::{
    routes::{self, Outcome},
    transport::{accept_keys, read_frame_into, send_frame, send_work_frames},
};
use crate::{
    combat, consumables, dialog, gathering, gm, handlers, npcs, online, party, persistence, quests,
    social, work_objects, world,
};
use std::{io, sync::Arc, time::Duration};
use tera_datacenter::RuntimeCatalog;
use tera_protocol::{OpcodeMap, field_u16};
use tokio::{
    net::{TcpStream, tcp::OwnedWriteHalf},
    time::Instant,
};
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

/// Encrypted, opcode-mapped write half of a client connection.
pub(super) struct Outbound {
    writer: OwnedWriteHalf,
    cipher: tera_crypto::Pike,
    opcodes: Arc<OpcodeMap>,
    connection: u32,
}

impl Outbound {
    pub(super) async fn send(&mut self, frame: Vec<u8>) -> io::Result<()> {
        send_frame(
            &mut self.writer,
            &mut self.cipher,
            &self.opcodes,
            self.connection,
            frame,
        )
        .await
    }

    pub(super) async fn send_all(&mut self, frames: Vec<Vec<u8>>) -> io::Result<()> {
        for frame in frames {
            self.send(frame).await?;
        }
        Ok(())
    }
}

/// Per-connection state shared by every request route.
pub(super) struct Session {
    pub(super) account: Option<String>,
    pub(super) visit: Option<world::Visit>,
    pub(super) last_character_id: Option<i32>,
    pub(super) out: Outbound,
    npcs: npcs::WorldNpcs,
}

impl Drop for Session {
    fn drop(&mut self) {
        if let Some(visit) = &self.visit {
            self.npcs.lock().unwrap().cleanup_solo(visit.character().Id);
        }
    }
}

/// What a timer or work event changed, and so which quest-dependent views to resend.
#[derive(Clone, Copy)]
enum Change {
    /// NPC visibility may differ: resend nearby world NPCs.
    Npcs,
    /// Quest progress may differ: resend markers and quest collections as well.
    Quests,
}

/// Brings an entered player's view back in line after a world change, then mirrors the
/// visible NPCs to the simulation. Every timer branch goes through here so none skips a step.
async fn after_world_change(
    ctx: &ServerContext,
    out: &mut Outbound,
    active: &mut world::Visit,
    change: Change,
) -> io::Result<()> {
    if !active.entered() {
        return Ok(());
    }
    let frames = match change {
        Change::Npcs => {
            dialog::sync_world_npcs(
                ctx.db.clone(),
                ctx.catalog.clone(),
                ctx.npcs.clone(),
                active,
            )
            .await?
        }
        Change::Quests => {
            quests::sync_world(ctx.db.clone(), &ctx.catalog, &ctx.npcs, active, true).await?
        }
    };
    out.send_all(frames).await?;
    active.sync_online_visible_npcs();
    Ok(())
}

static NEXT_CONNECTION: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(1);

pub(crate) async fn serve(mut stream: TcpStream, ctx: ServerContext) -> io::Result<()> {
    stream.set_nodelay(true)?;
    let crypto = tokio::time::timeout(Duration::from_secs(10), accept_keys(&mut stream)).await??;
    let tera_crypto::Session {
        outbound,
        mut inbound,
    } = crypto;
    let (mut reader, writer) = stream.into_split();
    let mut session = Session {
        account: None,
        visit: None,
        last_character_id: None,
        npcs: ctx.npcs.clone(),
        out: Outbound {
            writer,
            cipher: outbound,
            opcodes: ctx.opcodes.clone(),
            connection: NEXT_CONNECTION.fetch_add(1, std::sync::atomic::Ordering::Relaxed),
        },
    };
    let mut packet = Vec::with_capacity(4096);
    loop {
        // The simulation can target this player from newly visible NPCs after
        // the previous dispatch writes the spawn frames to this connection.
        if let Some(active) = &session.visit {
            active.sync_online_visible_npcs();
        }
        // Keep the frame read alive while sending peer messages. Dropping a partial
        // read here would misalign both TCP framing and the inbound cipher.
        {
            let frame = read_frame_into(&mut reader, &mut inbound, &mut packet);
            tokio::pin!(frame);
            if let Some(active) = &mut session.visit {
                loop {
                    let abnormality_deadline = active.abnormality_deadline();
                    tokio::select! {
                        packet = &mut frame => break packet?,
                        Some(message) = active.inbox.recv() => {
                            session.out.send(message).await?;
                        }
                        Some(event) = active.work_inbox.recv(), if active.entered() => {
                            let frames = match event {
                                online::WorkEvent::RefreshNpcs => {
                                    after_world_change(&ctx, &mut session.out, active, Change::Npcs).await?;
                                    Vec::new()
                                }
                                online::WorkEvent::Abnormality { origin, radius, id, duration_ms }
                                    if active.vitals().hp > 0
                                        && npcs::dist_sq_2d(active.location().1, origin) <= radius * radius =>
                                {
                                    active.apply_abnormality(id, duration_ms)?
                                }
                                online::WorkEvent::Gm { line, reply } => {
                                    let outcome = gm::execute(&ctx, active, &line).await?;
                                    let mut frames = outcome.frames;
                                    if !outcome.message.is_empty() {
                                        frames.extend(social::system_chat(&format!("[GM] {}", outcome.message))?);
                                    }
                                    let _ = reply.send(online::GmReply { ok: outcome.ok, message: outcome.message });
                                    frames
                                }
                                _ => Vec::new(),
                            };
                            session.out.send_all(frames).await?;
                            active.sync_online_visible_npcs();
                        }
                        _ = wait_until(active.gathering.deadline()) => {
                            let frames = gathering::tick(ctx.db.clone(), ctx.catalog.clone(), active).await?;
                            session.out.send_all(frames).await?;
                            after_world_change(&ctx, &mut session.out, active, Change::Npcs).await?;
                        }
                        _ = wait_until(active.pending_recipe.as_ref().map(|recipe| recipe.deadline())) => {
                            let frames = consumables::finish_recipe(ctx.db.clone(), ctx.catalog.clone(), active).await?;
                            session.out.send_all(frames).await?;
                            after_world_change(&ctx, &mut session.out, active, Change::Npcs).await?;
                        }
                        _ = wait_until(active.work_objects.deadline()) => {
                            let replies = work_objects::tick(ctx.db.clone(), ctx.catalog.clone(), &ctx.npcs, active).await?;
                            send_work_frames(&mut session.out.writer, &mut session.out.cipher, &session.out.opcodes, session.out.connection, replies, ctx.trace_work_travel, active.game_id()).await?;
                            after_world_change(&ctx, &mut session.out, active, Change::Quests).await?;
                        }
                        _ = wait_until(active.combat.deadline()) => {
                            let _combat = tera_profile::scope!("session.combat_tick");
                            let frames = combat::tick(ctx.db.clone(), ctx.catalog.clone(), ctx.npcs.clone(), active, ctx.timing.as_deref()).await?;
                            session.out.send_all(frames).await?;
                            active.sync_online_visible_npcs();
                        }
                        _ = wait_until(active.encounter_deadline), if active.entered() => {
                            after_world_change(&ctx, &mut session.out, active, Change::Npcs).await?;
                        }
                        _ = wait_until(abnormality_deadline) => {
                            session.out.send_all(active.expire_abnormalities()?).await?;
                        }
                        _ = wait_until(active.companion_tick) => {
                            session.out.send_all(active.move_companion()?).await?;
                        }
                    }
                }
            } else {
                frame.await?
            }
        }
        let Some(code) = ctx.opcodes.incoming(field_u16(&packet, 2)?) else {
            continue;
        };
        packet[2..4].copy_from_slice(&code.to_le_bytes());
        crate::packet_trace::record(session.out.connection, false, &packet);
        let _request = tera_profile::scope!("session.request");
        for handler in handlers::Registry::routes(code) {
            let _route = tera_profile::span(handler.scope());
            if routes::run(handler, &mut session, &ctx, code, &mut packet).await?
                == Outcome::Handled
            {
                break;
            }
        }
    }
}
