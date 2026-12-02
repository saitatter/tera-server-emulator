// SPDX-License-Identifier: AGPL-3.0-only
use std::{
    io,
    sync::{Arc, Mutex},
};
use tera_database::Store;
use tera_protocol::{frame, invalid, opcode, packets::*, wire::Packet};

pub type Database = Arc<Mutex<Store>>;

pub async fn with_database<T: Send + 'static>(
    db: Database,
    action: impl FnOnce(&mut Store) -> io::Result<T> + Send + 'static,
) -> io::Result<T> {
    tokio::task::spawn_blocking(move || {
        let mut db = db
            .lock()
            .map_err(|_| io::Error::other("database lock poisoned"))?;
        action(&mut db)
    })
    .await
    .map_err(io::Error::other)?
}

pub async fn dispatch(
    db: Database,
    account: String,
    code: u16,
    packet: Vec<u8>,
    seed_starter: bool,
) -> io::Result<Option<Vec<u8>>> {
    with_database(db, move |db| {
        let valid =
            |name: &str| !name.trim().is_empty() && (2..=16).contains(&name.encode_utf16().count());
        let reply = match code {
            opcode::C_GET_USER_LIST => {
                let mut characters = db.list(&account).map_err(io::Error::other)?;
                if seed_starter {
                    let mut seeded = false;
                    for entry in &characters {
                        if entry.Equipment == [0; 48] {
                            db.ensure_starter_equipment(entry.Id, entry.Class)
                                .map_err(io::Error::other)?;
                            seeded = true;
                        }
                    }
                    if seeded {
                        characters = db.list(&account).map_err(io::Error::other)?;
                    }
                }
                S_GET_USER_LIST {
                    Characters: characters,
                    ..Default::default()
                }
                .encode()?
            }
            opcode::C_CAN_CREATE_USER => frame(
                opcode::S_CAN_CREATE_USER,
                &[db.can_create(&account).map_err(io::Error::other)? as u8],
            )?,
            opcode::C_CHECK_USERNAME => {
                let name = C_CHECK_USERNAME::decode(&packet)?.Name;
                let available = !name.trim().is_empty()
                    && db.name_available(&name).map_err(io::Error::other)?;
                frame(opcode::S_CHECK_USERNAME, &[available as u8])?
            }
            opcode::C_STR_EVALUATE_LIST => {
                let req = C_STR_EVALUATE_LIST::decode(&packet)?;
                S_STR_EVALUATE_LIST {
                    Result: (!valid(&req.Name)) as u32,
                    Type: req.Type,
                    Name: req.Name,
                }
                .encode()?
            }
            opcode::C_CREATE_USER => {
                let req = C_CREATE_USER::decode(&packet)?;
                let created = if valid(&req.Name) {
                    if let Some(id) = db
                        .create_with_id(&account, &req)
                        .map_err(io::Error::other)?
                    {
                        if seed_starter {
                            db.ensure_starter_equipment(id, req.Class)
                                .map_err(io::Error::other)?;
                            db.ensure_starter_items(id).map_err(io::Error::other)?;
                        }
                        true
                    } else {
                        false
                    }
                } else {
                    false
                };
                frame(opcode::S_CREATE_USER, &[created as u8])?
            }
            opcode::C_DELETE_USER => {
                let id =
                    i32::from_le_bytes(packet.get(4..8).ok_or_else(invalid)?.try_into().unwrap());
                frame(
                    opcode::S_DELETE_USER,
                    &[db.delete(&account, id).map_err(io::Error::other)? as u8],
                )?
            }
            opcode::C_CHANGE_USER_LOBBY_SLOT_ID => {
                let req = C_CHANGE_USER_LOBBY_SLOT_ID::decode(&packet)?;
                db.slots(&account, &req.Positions)
                    .map_err(io::Error::other)?;
                return Ok(None);
            }
            _ => return Err(invalid()),
        };
        Ok(Some(reply))
    })
    .await
}
