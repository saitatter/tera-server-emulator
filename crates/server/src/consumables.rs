// SPDX-License-Identifier: AGPL-3.0-only
use crate::quests::effects::task_item_changes;

use std::{io, sync::Arc, time::Duration};

use tera_database::{QuestEffects, QuestTransition};
use tera_datacenter::RuntimeCatalog;
use tera_protocol::{packets::*, wire::Packet};

use crate::{
    dialog, inventory,
    persistence::{Database, with_database},
    quests::journal,
    social::system_chat,
    world::Visit,
};

const HEALTH_POTION: u32 = 6550;
const MANA_POTION: u32 = 6552;

pub async fn use_configured_item(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &mut Visit,
    packet: &[u8],
) -> io::Result<Option<Vec<Vec<u8>>>> {
    let request = C_USE_ITEM::decode(packet)?;
    let item = request.ItemId;
    let owner = visit.character().Id;
    let game_id = visit.game_id();
    if request.OwnerId != 0 && request.OwnerId != game_id && request.OwnerId != owner as u64 {
        return Ok(Some(Vec::new()));
    }
    let id = match request.DbId {
        0 => None,
        id => match i64::try_from(id) {
            Ok(id) => Some(id),
            Err(_) => return Ok(Some(Vec::new())),
        },
    };
    if let Some(frames) = try_use_quest_item(db.clone(), catalog.clone(), visit, item, id).await? {
        return Ok(Some(frames));
    }
    let companion = catalog.is_companion_item(item);
    if !companion
        && !matches!(item, HEALTH_POTION | MANA_POTION)
        && !matches!(catalog.items.category(item), Some("combat" | "cooking"))
    {
        return Ok(None);
    }
    if companion {
        return register_companion(db, catalog, visit, item, id)
            .await
            .map(Some);
    }
    if !visit.item_ready(item) {
        return Ok(Some(Vec::new()));
    }
    let mut vitals = visit.vitals();
    if item != MANA_POTION {
        vitals.hp = (vitals.hp + (vitals.max_hp / 2).max(1000)).min(vitals.max_hp);
    }
    if item != HEALTH_POTION {
        vitals.mp = (vitals.mp + (vitals.max_mp / 2).max(500)).min(vitals.max_mp);
    }
    let (hp, mp) = (vitals.hp, vitals.mp);
    if !with_database(db.clone(), move |db| {
        db.consume_healing_item(owner, item, id, hp, mp)
            .map_err(io::Error::other)
    })
    .await?
    {
        return Ok(Some(Vec::new()));
    }
    let cooldown = catalog.items.cooldown_sec(item);
    visit.start_item_cooldown(item, Duration::from_secs(cooldown as u64));
    let mut frames = visit.apply_vitals(vitals)?;
    frames.push(
        S_START_COOLTIME_ITEM {
            ItemId: item,
            Cooldown: cooldown,
        }
        .encode()?,
    );
    frames.extend(inventory::initial(db, catalog, visit).await?);
    Ok(Some(frames))
}

async fn try_use_quest_item(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &mut Visit,
    item_id: u32,
    item_instance: Option<i64>,
) -> io::Result<Option<Vec<Vec<u8>>>> {
    if item_id == 0 {
        return Ok(None);
    }
    let owner = visit.character().Id;
    let cat = catalog.clone();
    let (used, deliver_hint, inventory_changed, matched) =
        with_database(db.clone(), move |store| {
            let rows = store.quest_journal(owner).map_err(io::Error::other)?;
            let mut used = false;
            let mut deliver_hint = false;
            let mut inventory_changed = false;
            let mut matched = false;
            for row in rows.into_iter().filter(|r| !r.completed && r.step > 0) {
                let Some(quest) = cat.quest(row.id) else {
                    continue;
                };
                let Some(task) = quest.task(row.step) else {
                    continue;
                };
                let credits = task.use_item_credits(item_id);
                if !credits.is_empty() {
                    matched = true;
                    let (next_step, next_target_count) = if let Some(next_id) = task.next_id {
                        let Some(goal) = quest
                            .task(next_id)
                            .and_then(|next| next.target_count())
                            .filter(|_| next_id > task.id)
                        else {
                            continue;
                        };
                        (next_id, goal)
                    } else {
                        (0, 0)
                    };
                    let items = task_item_changes(task);
                    let transition = QuestTransition {
                        next_step,
                        next_target_count,
                        complete: next_step == 0 && quest.auto_complete,
                        effects: QuestEffects {
                            items,
                            ..Default::default()
                        },
                    };
                    if let Some(updated) = store
                        .record_objectives_with_item(
                            owner,
                            row.id,
                            task.id,
                            &credits,
                            &transition,
                            Some((item_id, item_instance)),
                        )
                        .map_err(io::Error::other)?
                    {
                        used = true;
                        if updated.step != row.step && !transition.effects.items.is_empty() {
                            inventory_changed = true;
                        }
                        break;
                    }
                } else if task.matches_deliver_item(item_id) {
                    deliver_hint = true;
                }
            }
            Ok((used, deliver_hint, inventory_changed, matched))
        })
        .await?;
    if used {
        let mut frames = journal::refresh(db.clone(), catalog.clone(), visit).await?;
        frames.extend(dialog::refresh_markers(db.clone(), catalog.clone(), visit).await?);
        if inventory_changed {
            frames.extend(inventory::initial(db, catalog, visit).await?);
        }
        return Ok(Some(frames));
    }
    if deliver_hint {
        return Ok(Some(system_chat(
            "Bring this quest item to the NPC marked on your quest tracker.",
        )?));
    }
    if matched {
        return Ok(Some(Vec::new()));
    }
    Ok(None)
}

async fn register_companion(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &Visit,
    item: u32,
    db_id: Option<i64>,
) -> io::Result<Vec<Vec<u8>>> {
    let owner = visit.character().Id;
    let registered = with_database(db.clone(), move |db| {
        db.register_companion(owner, item, db_id)
            .map_err(io::Error::other)
    })
    .await?;
    if !registered {
        return system_chat(
            "Companion registration failed. Check the selected item and registration.",
        );
    }
    let mut frames = inventory::initial(db, catalog, visit).await?;
    frames.extend(system_chat(&format!("Registered companion #{item}."))?);
    Ok(frames)
}
