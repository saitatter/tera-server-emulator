// SPDX-License-Identifier: AGPL-3.0-only
//! What other players and the NPC simulation see of this player.

use super::*;

impl Visit {
    pub fn sync_online_visible_npcs(&self) {
        if let Some(player) = self.online.lock().players.get_mut(&self.state.character.Id)
            && player.visible_npcs != self.visible_npcs
        {
            for id in self.visible_npcs.difference(&player.visible_npcs) {
                tracing::debug!(target: "npc", "Sent gid={id:#x} to character {}", player.id);
            }
            player.visible_npcs.clone_from(&self.visible_npcs);
        }
    }

    pub fn revoke_hidden_npcs(&self) {
        if let Some(player) = self.online.lock().players.get_mut(&self.state.character.Id) {
            player
                .visible_npcs
                .retain(|id| self.visible_npcs.contains(id));
        }
    }

    pub fn world_space(&self) -> WorldSpace {
        WorldSpace::for_player(&self.online.lock(), self.state.zone, self.character().Id)
    }

    /// Whether the living player with `target` game ID shares this player's world space.
    pub fn sees_player(&self, target: u64) -> bool {
        let online = self.online.lock();
        let space = WorldSpace::for_player(&online, self.state.zone, self.character().Id);
        online.players.values().any(|player| {
            game_id(player.id) == target
                && player.hp > 0
                && space.contains_player(player.id, player.zone)
        })
    }

    pub fn broadcast_space_except(&self, frame: &[u8]) {
        let online = self.online.lock();
        let space = WorldSpace::for_player(&online, self.state.zone, self.character().Id);
        broadcast_space_except(&online, space, self.character().Id, frame);
    }

    pub fn broadcast_npc_viewers(&self, npc_id: u64, frame: &[u8]) {
        let online = self.online.lock();
        let owner = self.character().Id;
        let space = WorldSpace::for_player(&online, self.state.zone, owner);
        broadcast_npc_viewers(&online, space, npc_id, Some(owner), frame);
    }

    pub fn notify_work_peers(&self, event: impl Fn(&Player) -> Option<WorkEvent>) {
        let online = self.online.lock();
        let Some(player) = online.players.get(&self.character().Id) else {
            return;
        };
        for peer in online.players.values() {
            if peer.id != player.id
                && online.same_space(peer, player)
                && let Some(message) = event(peer)
            {
                let _ = peer.work_mailbox.try_send(message);
            }
        }
    }

    /// Offers a quest to every other player in this space; returns how many received it.
    pub fn share_quest(&self, quest_id: i32) -> usize {
        let mut online = self.online.lock();
        let Some(sharer) = online.players.get(&self.character().Id).cloned() else {
            return 0;
        };
        let peers: Vec<i32> = online
            .players
            .values()
            .filter(|peer| peer.id != sharer.id && online.same_space(peer, &sharer))
            .map(|peer| peer.id)
            .collect();
        for id in &peers {
            if let Some(peer) = online.players.get_mut(id) {
                peer.pending_quest_share = Some(quest_id);
            }
        }
        peers.len()
    }

    /// Removes and returns the quest shared with this player.
    pub fn take_quest_share(&self) -> Option<i32> {
        self.online
            .lock()
            .players
            .get_mut(&self.character().Id)
            .and_then(|player| player.pending_quest_share.take())
    }

    /// Names, zones and levels of every online player.
    pub fn online_roster(&self) -> Vec<(String, i32, i32)> {
        self.online
            .lock()
            .players
            .values()
            .map(|player| (player.name.clone(), player.zone, player.level))
            .collect()
    }

    /// Queues `frame` for every online player except this one.
    pub fn broadcast_all_except(&self, frame: &[u8]) {
        let online = self.online.lock();
        for player in online
            .players
            .values()
            .filter(|player| player.id != self.character().Id)
        {
            let _ = player.mailbox.try_send(frame.to_vec());
        }
    }

    pub fn publish_equipment(&self, appearance: S_USER_EXTERNAL_CHANGE) -> io::Result<Vec<u8>> {
        self.online
            .lock()
            .equipment(self.character().Id, appearance)
    }
}
