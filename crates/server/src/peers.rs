// SPDX-License-Identifier: AGPL-3.0-only

use std::io;

use tera_protocol::{
    packets::{S_DESPAWN_NPC, S_DESPAWN_USER, S_USER_EXTERNAL_CHANGE, S_USER_LOCATION},
    wire::Packet,
};

use crate::online::Online;

impl Online {
    pub fn equipment(&mut self, actor: i32, change: S_USER_EXTERNAL_CHANGE) -> io::Result<Vec<u8>> {
        if let Some(player) = self.players.get_mut(&actor) {
            let avatar = std::sync::Arc::make_mut(&mut player.avatar);
            macro_rules! copy_fields {
                ($($field:ident),* $(,)?) => { $(avatar.$field = change.$field;)* };
            }
            copy_fields!(
                Weapon,
                Body,
                Hand,
                Feet,
                Underwear,
                Head,
                Face,
                WeaponEnchant,
                StyleHead,
                StyleFace,
                StyleBack,
                StyleWeapon,
                StyleBody,
                StyleFootprint,
            );
        }
        let frame = change.encode()?;
        for peer in self
            .players
            .values()
            .filter(|peer| peer.displayed.contains(&actor))
        {
            let _ = peer.mailbox.try_send(frame.clone());
        }
        Ok(frame)
    }

    pub fn reconcile(&mut self, player: i32, rebuild_receiver: bool) -> io::Result<()> {
        let Some(viewer) = self.players.get(&player) else {
            return Ok(());
        };
        let peers: Vec<_> = self
            .players
            .values()
            .filter(|peer| peer.id != player && self.same_space(viewer, peer))
            .map(|peer| peer.id)
            .collect();
        for peer in peers {
            if rebuild_receiver {
                self.despawn(player, peer)?;
            }
            self.spawn(player, peer)?;
            self.spawn(peer, player)?;
            self.sync_companion(player, peer)?;
            self.sync_companion(peer, player)?;
        }
        Ok(())
    }

    pub fn reconcile_companions(&mut self, owner: i32) -> io::Result<()> {
        let Some(source) = self.players.get(&owner) else {
            return Ok(());
        };
        let viewers: Vec<_> = self
            .players
            .values()
            .filter(|viewer| viewer.id != owner && self.same_space(source, viewer))
            .map(|viewer| viewer.id)
            .collect();
        for viewer in viewers {
            self.sync_companion(viewer, owner)?;
        }
        Ok(())
    }

    fn sync_companion(&mut self, viewer: i32, owner: i32) -> io::Result<()> {
        let actor = self
            .players
            .get(&owner)
            .and_then(|owner| owner.companion.as_ref());
        let shown = self.players[&viewer]
            .displayed_companions
            .get(&owner)
            .copied();
        if shown == actor.map(|actor| actor.GameId) {
            return Ok(());
        }
        let spawn = actor
            .map(|actor| Ok::<_, io::Error>((actor.GameId, actor.encode()?)))
            .transpose()?;
        let viewer = self.players.get_mut(&viewer).unwrap();
        if let Some(id) = shown {
            let packet = S_DESPAWN_NPC {
                GameId: id,
                ..Default::default()
            };
            if viewer.mailbox.try_send(packet.encode()?).is_err() {
                return Ok(());
            }
            viewer.displayed_companions.remove(&owner);
        }
        if viewer.displayed.contains(&owner)
            && let Some((id, frame)) = spawn
            && viewer.mailbox.try_send(frame).is_ok()
        {
            viewer.displayed_companions.insert(owner, id);
        }
        Ok(())
    }

    fn spawn(&mut self, viewer: i32, actor: i32) -> io::Result<()> {
        if self.players[&viewer].displayed.contains(&actor) {
            return Ok(());
        }
        let source = &self.players[&actor];
        let mut packet = (*source.avatar).clone();
        (packet.X, packet.Y, packet.Z) = (source.x, source.y, source.z);
        packet.Heading = source.heading;
        let viewer = self.players.get_mut(&viewer).unwrap();
        if viewer.mailbox.try_send(packet.encode()?).is_ok() {
            viewer.displayed.insert(actor);
        }
        Ok(())
    }

    fn despawn(&mut self, viewer: i32, actor: i32) -> io::Result<()> {
        let viewer = self.players.get_mut(&viewer).unwrap();
        if viewer.displayed.contains(&actor) {
            let packet = S_DESPAWN_USER {
                GameId: crate::online::game_id(actor),
                ..Default::default()
            };
            if viewer.mailbox.try_send(packet.encode()?).is_ok() {
                viewer.displayed.remove(&actor);
            }
        }
        Ok(())
    }

    pub fn remove(&mut self, actor: i32) {
        self.players.remove(&actor);
        let viewers: Vec<_> = self
            .players
            .values()
            .filter(|viewer| viewer.displayed_companions.contains_key(&actor))
            .map(|viewer| viewer.id)
            .collect();
        for viewer in viewers {
            let _ = self.sync_companion(viewer, actor);
        }
        for viewer in self.players.values_mut() {
            if viewer.displayed.remove(&actor) {
                let packet = S_DESPAWN_USER {
                    GameId: crate::online::game_id(actor),
                    ..Default::default()
                };
                if let Ok(frame) = packet.encode() {
                    let _ = viewer.mailbox.try_send(frame);
                }
            }
        }
    }

    pub fn movement(&mut self, actor: i32, motion: S_USER_LOCATION, first: bool) -> io::Result<()> {
        let Some(player) = self.players.get_mut(&actor) else {
            return Ok(());
        };
        (player.x, player.y, player.z) = (motion.X, motion.Y, motion.Z);
        player.heading = motion.Heading;
        self.reconcile(actor, first)?;
        let frame = motion.encode()?;
        for peer in self
            .players
            .values()
            .filter(|peer| peer.displayed.contains(&actor))
        {
            let _ = peer.mailbox.try_send(frame.clone());
        }
        Ok(())
    }
}
