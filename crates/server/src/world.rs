// SPDX-License-Identifier: AGPL-3.0-only
use crate::{
    lobby::{Database, with_database},
    status::{Player, Players},
};
use std::{
    io,
    time::{SystemTime, UNIX_EPOCH},
};
use tera_database::{Selected, SettingsOwner};
use tera_protocol::{
    frame, invalid, opcode,
    packets::*,
    wire::{Packet, Record},
};

pub struct Visit {
    db: Database,
    online: Players,
    state: Selected,
    entered: bool,
}
impl Drop for Visit {
    fn drop(&mut self) {
        if self.entered {
            self.online.lock().unwrap().remove(&self.state.character.Id);
        }
        if let Ok(mut db) = self.db.lock() {
            if self.entered
                && let Err(e) =
                    db.save_location(self.state.character.Id, self.state.xyz, self.state.heading)
            {
                eprintln!("Failed to persist character position: {e}");
            }
            db.release(self.state.character.Id);
        }
    }
}
impl Visit {
    pub async fn select(
        db: Database,
        online: Players,
        account: String,
        packet: &[u8],
    ) -> io::Result<Option<Self>> {
        let id = i32::read(packet, &mut 4)?;
        with_database(db.clone(), move |store| {
            let state = store.select(&account, id).map_err(io::Error::other)?;
            Ok(state.map(|state| Self {
                db,
                online,
                state,
                entered: false,
            }))
        })
        .await
    }
    fn update_status(&self) {
        let [x, y, z] = self
            .state
            .xyz
            .map(|value| (value * 10.0).round_ties_even() / 10.0);
        let mut online = self.online.lock().unwrap();
        let player = online
            .entry(self.state.character.Id)
            .or_insert_with(|| Player {
                name: self.state.character.Name.clone(),
                zone: self.state.zone,
                level: self.state.character.Level,
                x,
                y,
                z,
            });
        (player.x, player.y, player.z) = (x, y, z);
    }
    fn game_id(&self) -> u64 {
        0x0000_8000_0000_0000 | u64::from(self.state.character.Id as u32)
    }
    pub fn load(&self) -> io::Result<Vec<Vec<u8>>> {
        let c = &self.state.character;
        let mut equipped = [0; 28];
        for (dest, index) in equipped.chunks_exact_mut(4).zip([0, 3, 4, 5, 9, 10, 11]) {
            dest.copy_from_slice(&c.Equipment[index * 4..index * 4 + 4]);
        }
        let [x, y, z] = self.state.xyz;
        let level = c.Level.clamp(1, 70);
        let login = S_LOGIN {
            Name: c.Name.clone(),
            Details: c.Details.clone(),
            Shape: c.Shape.clone(),
            DbId: c.Id,
            GameId: self.game_id(),
            TemplateId: (10000i64
                + (i64::from(c.Race) * 2 + i64::from(c.Gender) + 1) * 100
                + i64::from(c.Class)
                + 1) as u32,
            Equipped: equipped,
            Styles: c.Styles,
            WeaponEnchant: c.WeaponEnchant,
            Appearance: c.Appearance,
            Appearance2: c.Appearance2,
            Level: level as i16,
            Exp: self.state.exp,
            LevelExp: self.state.exp,
            NextLevelExp: (500.0 * f64::from(level).powf(2.2)).round_ties_even() as i64,
            ServerTime: SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map_err(io::Error::other)?
                .as_secs(),
            ..Default::default()
        };
        Ok(vec![
            S_SELECT_USER::default().encode()?,
            login.encode()?,
            S_LOAD_TOPO {
                Zone: self.state.zone,
                X: x,
                Y: y,
                Z: z,
                ..Default::default()
            }
            .encode()?,
        ])
    }
    pub fn handle(&mut self, code: u16, packet: &[u8]) -> io::Result<Vec<Vec<u8>>> {
        match code {
            opcode::C_LOAD_TOPO_FIN if !self.entered => {
                self.entered = true;
                self.update_status();
                let [x, y, z] = self.state.xyz;
                Ok(vec![
                    S_SPAWN_ME {
                        GameId: self.game_id(),
                        X: x,
                        Y: y,
                        Z: z,
                        Heading: self.state.heading,
                        ..Default::default()
                    }
                    .encode()?,
                    S_CURRENT_CHANNEL {
                        Zone: self.state.zone,
                        ..Default::default()
                    }
                    .encode()?,
                ])
            }
            opcode::C_PLAYER_LOCATION if self.entered => {
                let mut pos = 4;
                let xyz = [
                    f32::read(packet, &mut pos)?,
                    f32::read(packet, &mut pos)?,
                    f32::read(packet, &mut pos)?,
                ];
                let heading = i16::read(packet, &mut pos)?;
                if packet.len() < 39 {
                    return Err(invalid());
                }
                if xyz.iter().all(|v| v.abs() <= 1_000_000.0) {
                    self.state.xyz = xyz;
                    self.state.heading = heading;
                    self.update_status();
                }
                Ok(vec![])
            }
            opcode::C_RETURN_TO_LOBBY => Ok(vec![
                S_PREPARE_RETURN_TO_LOBBY { Time: 0 }.encode()?,
                frame(opcode::S_RETURN_TO_LOBBY, &[])?,
            ]),
            _ => Ok(vec![]),
        }
    }

    pub fn entered(&self) -> bool {
        self.entered
    }

    pub async fn load_settings(&self, account: String) -> io::Result<Vec<Vec<u8>>> {
        let character = &self.state.character;
        let id = character.Id;
        let current = VisitedSectionEntry {
            MapId: character.WorldId as u32,
            GuardId: character.GuardId as u32,
            SectionId: character.SectionId as u32,
        };
        with_database(self.db.clone(), move |db| {
            db.visit_section(id, &current).map_err(io::Error::other)?;
            let sections = db.visited_sections(id).map_err(io::Error::other)?;
            let mut replies = vec![S_VISITED_SECTION_LIST { Sections: sections }.encode()?];
            if let Some(data) = db
                .client_settings(SettingsOwner::Account(&account))
                .map_err(io::Error::other)?
                .filter(|data| !data.is_empty())
            {
                replies.push(S_LOAD_CLIENT_ACCOUNT_SETTING { Data: data }.encode()?);
            }
            if let Some(data) = db
                .client_settings(SettingsOwner::Character(id))
                .map_err(io::Error::other)?
                .filter(|data| !data.is_empty())
            {
                replies.push(S_LOAD_CLIENT_USER_SETTING { Data: data }.encode()?);
            }
            Ok(replies)
        })
        .await
    }

    pub async fn save_settings(&self, packet: &[u8]) -> io::Result<()> {
        let id = self.state.character.Id;
        let req = C_SAVE_CLIENT_USER_SETTING::decode(packet)?;
        with_database(self.db.clone(), move |db| {
            db.save_client_settings(SettingsOwner::Character(id), &req.Data)
                .map_err(io::Error::other)
        })
        .await
    }

    pub async fn visit_section(&self, packet: &[u8]) -> io::Result<Vec<u8>> {
        let req = C_VISIT_NEW_SECTION::decode(packet)?;
        let id = self.state.character.Id;
        with_database(self.db.clone(), move |db| {
            let section = VisitedSectionEntry {
                MapId: req.MapId,
                GuardId: req.GuardId,
                SectionId: req.SectionId,
            };
            let first = db.visit_section(id, &section).map_err(io::Error::other)?;
            S_VISIT_NEW_SECTION {
                IsFirstVisit: first,
                MapId: req.MapId,
                GuardId: req.GuardId,
                SectionId: req.SectionId,
            }
            .encode()
        })
        .await
    }
}
