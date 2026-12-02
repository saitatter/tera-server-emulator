// SPDX-License-Identifier: AGPL-3.0-only

use std::{io, sync::Arc, time::Duration};

use tera_datacenter::RuntimeCatalog;
use tera_protocol::{packets::*, wire::Packet};

use crate::{
    inventory,
    lobby::{Database, with_database},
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
    let companion = catalog.is_companion_item(item);
    if !companion
        && !matches!(item, HEALTH_POTION | MANA_POTION)
        && !matches!(catalog.items.category(item), Some("combat" | "cooking"))
    {
        return Ok(None);
    }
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
