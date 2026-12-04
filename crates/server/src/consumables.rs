// SPDX-License-Identifier: AGPL-3.0-only
use crate::quests::effects::task_item_changes;

use std::{io, sync::Arc, time::Duration};

use tera_database::{Container, QuestEffects, QuestTransition};
use tera_datacenter::RuntimeCatalog;
use tera_protocol::{packets::*, wire::Packet};

use crate::{
    dialog, inventory,
    persistence::{Database, with_database},
    quests::journal,
    social::system_chat,
    world::{ItemCooldown, Visit},
};

pub(crate) struct PendingRecipe {
    item: u32,
    item_instance: i64,
    task: (i32, i32),
    motion: u32,
    zone: i32,
    pub(crate) ready_at: tokio::time::Instant,
}

enum QuestItemResult {
    Unmatched,
    Rejected,
    Delivery,
    Applied {
        inventory_changed: bool,
    },
    Prepare {
        duration: u32,
        motion: u32,
        task: (i32, i32),
        item_instance: i64,
    },
}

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
    if let Some(frames) =
        try_use_quest_item(db.clone(), catalog.clone(), visit, item, id, None).await?
    {
        return Ok(Some(frames));
    }
    let companion = catalog.is_companion_item(item);
    let effect = catalog.items.use_effect(item).cloned();
    if !companion && effect.is_none() {
        return Ok(None);
    }
    if companion {
        return register_companion(db, catalog, visit, item, id)
            .await
            .map(Some);
    }
    let cooldown_key = catalog
        .items
        .cooldown_group(item)
        .map_or(ItemCooldown::Item(item), ItemCooldown::Group);
    if !visit.item_ready(cooldown_key) {
        return Ok(Some(Vec::new()));
    }
    // The linked common skill's `HpDiff`, `MpDiff` and abnormalities define the effect.
    let effect = effect.unwrap_or_default();
    let mut vitals = visit.vitals();
    vitals.hp = (vitals.hp + i64::from(effect.hp_diff)).clamp(0, vitals.max_hp);
    let class = visit.character().Class;
    vitals.mp = (vitals.mp + effect.mp_for(class)).clamp(0, vitals.max_mp);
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
    let mut frames = visit.apply_vitals(vitals)?;
    for &abnormality in &effect.abnormalities {
        let duration = catalog.abnormality_duration(abnormality).unwrap_or(10_000);
        frames.extend(visit.apply_abnormality(abnormality, duration)?);
    }
    if cooldown > 0 {
        visit.start_item_cooldown(cooldown_key, Duration::from_secs(cooldown as u64));
        frames.push(
            S_START_COOLTIME_ITEM {
                ItemId: item,
                Cooldown: cooldown,
            }
            .encode()?,
        );
    }
    frames.extend(inventory::initial(db, catalog, visit).await?);
    Ok(Some(frames))
}

async fn try_use_quest_item(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &mut Visit,
    item_id: u32,
    item_instance: Option<i64>,
    finishing: Option<(i32, i32)>,
) -> io::Result<Option<Vec<Vec<u8>>>> {
    if item_id == 0 {
        return Ok(None);
    }
    let owner = visit.character().Id;
    let cat = catalog.clone();
    let recipe_pending = visit.pending_recipe.is_some();
    let alive = visit.vitals().hp > 0;
    let result = with_database(db.clone(), move |store| {
        let rows = store.quest_journal(owner).map_err(io::Error::other)?;
        let mut deliver_hint = false;
        let mut matched = false;
        for row in rows.into_iter().filter(|r| !r.completed && r.step > 0) {
            if finishing.is_some_and(|task| task != (row.id, row.step)) {
                continue;
            }
            let Some(quest) = cat.quest(row.id) else {
                continue;
            };
            let Some(task) = quest.task(row.step) else {
                continue;
            };
            let credits = task.use_item_credits(item_id);
            if !credits.is_empty() {
                matched = true;
                if !alive {
                    continue;
                }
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
                let (duration, motion) = if task.item_use_duration_ms > 0 {
                    (task.item_use_duration_ms, task.item_use_social)
                } else {
                    cat.items
                        .mix_timing(item_id)
                        .map_or((0, 0), |timing| (timing.duration_ms, timing.social))
                };
                if duration > 0 && finishing.is_none() {
                    if recipe_pending {
                        return Ok(QuestItemResult::Rejected);
                    }
                    let bag = store
                        .items(owner, Container::Inventory)
                        .map_err(io::Error::other)?;
                    let Some(tool) = bag.iter().find(|item| {
                        item.template == item_id && item_instance.is_none_or(|id| id == item.db_id)
                    }) else {
                        return Ok(QuestItemResult::Rejected);
                    };
                    if task.consumed_items.iter().any(|required| {
                        bag.iter()
                            .filter(|item| item.template == required.item_id)
                            .map(|item| i64::from(item.amount))
                            .sum::<i64>()
                            < i64::from(required.amount)
                    }) {
                        return Ok(QuestItemResult::Rejected);
                    }
                    return Ok(QuestItemResult::Prepare {
                        duration,
                        motion,
                        task: (row.id, row.step),
                        item_instance: tool.db_id,
                    });
                }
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
                    return Ok(QuestItemResult::Applied {
                        inventory_changed: updated.step != row.step
                            && !transition.effects.items.is_empty(),
                    });
                }
            } else if task.matches_deliver_item(item_id) {
                deliver_hint = true;
            }
        }
        Ok(if deliver_hint {
            QuestItemResult::Delivery
        } else if matched {
            QuestItemResult::Rejected
        } else {
            QuestItemResult::Unmatched
        })
    })
    .await?;
    match result {
        QuestItemResult::Applied { inventory_changed } => {
            let mut frames = journal::refresh(db.clone(), catalog.clone(), visit).await?;
            frames.extend(dialog::refresh_markers(db.clone(), catalog.clone(), visit).await?);
            if inventory_changed {
                frames.extend(inventory::initial(db, catalog, visit).await?);
            }
            Ok(Some(frames))
        }
        QuestItemResult::Prepare {
            duration,
            motion,
            task,
            item_instance,
        } => {
            let mut frames = vec![
                S_START_PRODUCE {
                    DurationMs: i64::from(duration),
                }
                .encode()?,
            ];
            if motion != 0 {
                let social = S_SOCIAL {
                    Target: visit.game_id(),
                    Animation: motion,
                    ..Default::default()
                }
                .encode()?;
                visit.broadcast_space_except(&social);
                frames.push(social);
            }
            visit.pending_recipe = Some(PendingRecipe {
                item: item_id,
                item_instance,
                task,
                motion,
                zone: visit.location().0,
                ready_at: tokio::time::Instant::now() + Duration::from_millis(u64::from(duration)),
            });
            Ok(Some(frames))
        }
        QuestItemResult::Delivery if finishing.is_none() => Ok(Some(system_chat(
            "Bring this quest item to the NPC marked on your quest tracker.",
        )?)),
        QuestItemResult::Rejected if finishing.is_none() => Ok(Some(Vec::new())),
        _ => Ok(None),
    }
}

pub(crate) async fn finish_recipe(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &mut Visit,
) -> io::Result<Vec<Vec<u8>>> {
    let Some(recipe) = visit.pending_recipe.take() else {
        return Ok(Vec::new());
    };
    let result = if visit.location().0 == recipe.zone {
        try_use_quest_item(
            db,
            catalog,
            visit,
            recipe.item,
            Some(recipe.item_instance),
            Some(recipe.task),
        )
        .await?
    } else {
        None
    };
    let mut frames = vec![
        S_END_PRODUCE {
            Success: result.is_some(),
        }
        .encode()?,
    ];
    if recipe.motion != 0 {
        let cancel = S_SOCIAL_CANCEL {
            Target: visit.game_id(),
        }
        .encode()?;
        visit.broadcast_space_except(&cancel);
        frames.push(cancel);
    }
    frames.extend(result.into_iter().flatten());
    Ok(frames)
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
