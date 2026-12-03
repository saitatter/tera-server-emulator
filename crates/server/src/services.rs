// SPDX-License-Identifier: AGPL-3.0-only

use std::{io, sync::Arc};

use tera_datacenter::RuntimeCatalog;
use tera_protocol::{opcode, packets::*, wire::Packet};

use crate::{
    inventory,
    persistence::{Database, with_database},
    world::Visit,
};

const MAX_GLYPH_POINTS: i32 = 55;
const SAFE_VILLAGE_ZONE: i32 = 5;
const SAFE_VILLAGE_XYZ: [f32; 3] = [16260.0, 1253.0, -4410.0];

pub async fn crest_info(db: Database, owner: i32) -> io::Result<Vec<u8>> {
    let crests = with_database(db, move |store| {
        store.active_crests(owner).map_err(io::Error::other)
    })
    .await?;
    let active_points = (crests.len() as i32 * 3).min(MAX_GLYPH_POINTS);
    S_CREST_INFO {
        Crests: crests
            .into_iter()
            .map(|id| CrestEntry {
                Id: id,
                Enable: true,
            })
            .collect(),
        Points: MAX_GLYPH_POINTS,
        PointsActive: active_points,
    }
    .encode()
}

pub async fn dispatch(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &mut Visit,
    status_port: u16,
    code: u16,
    packet: &[u8],
) -> io::Result<Vec<Vec<u8>>> {
    let owner = visit.character().Id;
    match code {
        opcode::C_CREST_APPLY => {
            let req = C_CREST_APPLY::decode(packet)?;
            if req.Id <= 0 {
                return Ok(Vec::new());
            }
            with_database(db.clone(), move |store| {
                store
                    .set_crest(owner, req.Id, req.Enable)
                    .map_err(io::Error::other)
            })
            .await?;
            visit.refresh_stat_inputs().await?;
            Ok(vec![
                S_CREST_APPLY {
                    Id: req.Id,
                    Enable: req.Enable,
                }
                .encode()?,
                crest_info(db, owner).await?,
            ])
        }
        opcode::C_CREST_APPLY_LIST => {
            let req = C_CREST_APPLY_LIST::decode(packet)?;
            let ids: Vec<i32> = req.Glyphs.into_iter().map(|g| g.Id).collect();
            with_database(db.clone(), move |store| {
                store.replace_crests(owner, &ids).map_err(io::Error::other)
            })
            .await?;
            visit.refresh_stat_inputs().await?;
            Ok(vec![crest_info(db, owner).await?])
        }
        opcode::C_CREST_DISAPPLY_ALL => {
            with_database(db.clone(), move |store| {
                store.replace_crests(owner, &[]).map_err(io::Error::other)
            })
            .await?;
            visit.refresh_stat_inputs().await?;
            Ok(vec![crest_info(db, owner).await?])
        }
        opcode::C_LIST_PARCEL => {
            let req = C_LIST_PARCEL::decode(packet)?;
            let parcels = with_database(db, move |store| {
                store.list_parcels(owner).map_err(io::Error::other)
            })
            .await?;
            let total = parcels.len() as i32;
            let messages = parcels
                .into_iter()
                .map(|p| ParcelListEntry {
                    Sender: p.sender,
                    Title: p.title,
                    Id: p.id,
                    Type: 0,
                    Status: p.status,
                    ExpireTime: 86_400 * 30,
                    Money: p.money,
                })
                .collect();
            Ok(vec![
                S_LIST_PARCEL {
                    Messages: messages,
                    Type: req.Type,
                    TotalCount: total,
                    Page: req.Page,
                }
                .encode()?,
            ])
        }
        opcode::C_SHOW_PARCEL_MESSAGE => {
            let req = C_SHOW_PARCEL_MESSAGE::decode(packet)?;
            let parcel = with_database(db, move |store| {
                let parcel = store.get_parcel(owner, req.Id).map_err(io::Error::other)?;
                if parcel.is_some() {
                    store
                        .mark_parcel_read(owner, req.Id)
                        .map_err(io::Error::other)?;
                }
                Ok(parcel)
            })
            .await?;
            let Some(p) = parcel else {
                return Ok(Vec::new());
            };
            let items = if p.item_id > 0 && p.item_amount > 0 {
                vec![ParcelItemEntry {
                    Id: p.item_id as i32,
                    Amount: p.item_amount as i32,
                    Enchant: 0,
                }]
            } else {
                Vec::new()
            };
            Ok(vec![
                S_SHOW_PARCEL_MESSAGE {
                    Items: items,
                    Sender: p.sender,
                    Title: p.title,
                    Body: p.body,
                    Id: p.id,
                    Type: 0,
                    Money: p.money,
                }
                .encode()?,
            ])
        }
        opcode::C_RECV_PARCEL => {
            let req = C_RECV_PARCEL::decode(packet)?;
            let claimed = with_database(db.clone(), move |store| {
                store.claim_parcel(owner, req.Id).map_err(io::Error::other)
            })
            .await?;
            let mut frames = vec![
                S_RECV_PARCEL {
                    Id: req.Id,
                    Success: claimed,
                }
                .encode()?,
            ];
            if claimed {
                frames.extend(inventory::initial(db, catalog, visit).await?);
            }
            Ok(frames)
        }
        opcode::C_DELETE_PARCEL => {
            let req = C_DELETE_PARCEL::decode(packet)?;
            let ids: Vec<u32> = req.Ids.into_iter().map(|e| e.Id).collect();
            let deleted = with_database(db, move |store| {
                store.delete_parcels(owner, &ids).map_err(io::Error::other)
            })
            .await?;
            Ok(vec![
                S_DELETE_PARCEL {
                    Ids: deleted
                        .into_iter()
                        .map(|id| ParcelIdEntry { Id: id })
                        .collect(),
                }
                .encode()?,
            ])
        }
        opcode::C_SHOW_AWESOMIUMWEB_SHOP => {
            let link = format!(
                "http://127.0.0.1:{status_port}/shop?player={}",
                visit.character().Name
            );
            Ok(vec![S_SHOW_AWESOMIUMWEB_SHOP { Link: link }.encode()?])
        }
        opcode::C_REQUEST_COUPON_LIST => {
            let req = C_REQUEST_COUPON_LIST::decode(packet)?;
            Ok(vec![
                S_COUPON_LIST {
                    Page: req.Page,
                    ..Default::default()
                }
                .encode()?,
            ])
        }
        opcode::C_TELEPORT_TO_VILLAGE => {
            let owner = visit.character().Id;
            with_database(db, move |store| {
                store
                    .save_location(owner, SAFE_VILLAGE_XYZ, 0)
                    .map_err(io::Error::other)
            })
            .await?;
            visit.teleport_to(SAFE_VILLAGE_ZONE, SAFE_VILLAGE_XYZ, 0)
        }
        _ => Ok(Vec::new()),
    }
}
