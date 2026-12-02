// SPDX-License-Identifier: AGPL-3.0-only

use std::io;

use tera_datacenter::RuntimeCatalog;
use tera_protocol::{opcode, packets::*, wire::Packet};

use crate::{actors, merchant, world::Visit};

#[derive(Default)]
pub struct Dialogs {
    actors: Vec<(u64, usize)>,
    active: Option<Dialog>,
    next_id: u32,
}

struct Dialog {
    id: u32,
    storefront: usize,
}

impl Dialogs {
    pub fn spawn_storefronts(
        &mut self,
        catalog: &RuntimeCatalog,
        zone: i32,
    ) -> io::Result<Vec<Vec<u8>>> {
        let mut frames = Vec::new();
        for (index, storefront) in catalog
            .storefronts()
            .iter()
            .enumerate()
            .filter(|(_, shop)| shop.zone_id == zone)
        {
            if let Some(template) = storefront.npc {
                let mut packet = actors::spawn(template, storefront.position);
                packet.NpcName = storefront.name.clone();
                frames.push(packet.encode()?);
                self.actors.push((packet.GameId, index));
            }
        }
        Ok(frames)
    }

    fn close(&mut self, user: u64) -> io::Result<Vec<Vec<u8>>> {
        self.active
            .take()
            .map(|_| {
                S_DIALOG_CLOSE {
                    Target: user,
                    ..Default::default()
                }
                .encode()
                .map(|frame| vec![frame])
            })
            .unwrap_or_else(|| Ok(Vec::new()))
    }

    pub fn on_movement(
        &mut self,
        catalog: &RuntimeCatalog,
        user: u64,
        (zone, xyz): (i32, [f32; 3]),
    ) -> io::Result<Vec<Vec<u8>>> {
        if self
            .active
            .as_ref()
            .is_some_and(|dialog| !catalog.storefronts()[dialog.storefront].in_range(zone, xyz))
        {
            return self.close(user);
        }
        Ok(Vec::new())
    }
}

pub fn dispatch(
    catalog: &RuntimeCatalog,
    visit: &mut Visit,
    code: u16,
    packet: &[u8],
) -> io::Result<Vec<Vec<u8>>> {
    let user = visit.game_id();
    if visit.vitals().hp <= 0 {
        return visit.dialogs.close(user);
    }
    let (zone, xyz) = visit.location();
    if code == opcode::C_NPC_CONTACT && packet.len() == 12 {
        let actor = C_NPC_CONTACT::decode(packet)?.GameId;
        let Some((_, index)) = visit
            .dialogs
            .actors
            .iter()
            .find(|&&(id, _)| id == actor)
            .copied()
        else {
            return Ok(Vec::new());
        };
        let storefront = &catalog.storefronts()[index];
        if !storefront.in_range(zone, xyz) {
            return Ok(Vec::new());
        }
        let mut frames = visit.dialogs.close(user)?;
        visit.dialogs.next_id = visit.dialogs.next_id.wrapping_add(1).max(1);
        let id = visit.dialogs.next_id;
        let template = storefront.npc.unwrap();
        frames.push(
            S_DIALOG {
                Buttons: vec![button("Open Shop", 1), button("Goodbye", 2)],
                GameId: actor,
                Type: 0,
                Key1: template.template_id,
                Key2: u32::from(template.hunting_zone_id),
                Id: id,
                ..Default::default()
            }
            .encode()?,
        );
        visit.dialogs.active = Some(Dialog {
            id,
            storefront: index,
        });
        return Ok(frames);
    }
    if code == opcode::C_DIALOG && packet.len() == 28 {
        let request = C_DIALOG::decode(packet)?;
        if let Some(dialog) = &visit.dialogs.active
            && request.Id == dialog.id
            && matches!(request.Index, 1 | 2)
        {
            let storefront = &catalog.storefronts()[dialog.storefront];
            let mut frames = if request.Index == 1 && storefront.in_range(zone, xyz) {
                merchant::open(storefront, visit)?
            } else {
                Vec::new()
            };
            frames.extend(visit.dialogs.close(user)?);
            return Ok(frames);
        }
    }
    Ok(Vec::new())
}

fn button(label: &str, index: u32) -> DialogButtonEntry {
    DialogButtonEntry {
        Text: label.into(),
        Id: index,
        Index: index,
        Type: 1,
        ..Default::default()
    }
}
