// SPDX-License-Identifier: AGPL-3.0-only
//! Abnormalities (buffs and debuffs) on the player and the GM damage guard.

use super::*;

impl Visit {
    pub fn apply_abnormality(&mut self, id: u32, duration_ms: u64) -> io::Result<Vec<Vec<u8>>> {
        if id == 0 || duration_ms == 0 {
            return Ok(Vec::new());
        }
        let (id, duration_ms) = if let Some(trigger) =
            self.catalog.abnormality_stats(id).stack_trigger
        {
            let now = tokio::time::Instant::now();
            let Some(until) = now.checked_add(Duration::from_millis(duration_ms)) else {
                return Ok(Vec::new());
            };
            let (count, expiry) = self.abnormality_stacks.entry(id).or_insert((0, until));
            if *expiry <= now {
                *count = 0;
            }
            *count = count.saturating_add(1);
            *expiry = until;
            if *count < trigger.threshold {
                return Ok(Vec::new());
            }
            *count = trigger
                .remaining_stacks
                .min(trigger.threshold.saturating_sub(1));
            if trigger.no_refresh
                && self.can_inspect_abnormality(self.game_id(), trigger.abnormality_id)
            {
                return Ok(Vec::new());
            }
            let Some(duration) = self.catalog.abnormality_duration(trigger.abnormality_id) else {
                return Ok(Vec::new());
            };
            (trigger.abnormality_id, duration)
        } else {
            (id, duration_ms)
        };
        let Some(deadline) =
            tokio::time::Instant::now().checked_add(Duration::from_millis(duration_ms))
        else {
            return Ok(Vec::new());
        };
        let refreshed = self.abnormalities.insert(id, deadline).is_some();
        self.achievement_events
            .push(crate::achievements::Event::Abnormality(id));
        if let Some(player) = self.online.lock().players.get_mut(&self.character().Id) {
            player.abnormalities.insert(id, deadline);
        }
        let frame = if refreshed {
            S_ABNORMALITY_REFRESH {
                Target: self.game_id(),
                Id: id,
                Duration: duration_ms as i64,
                ..Default::default()
            }
            .encode()?
        } else {
            S_ABNORMALITY_BEGIN {
                Target: self.game_id(),
                Source: self.game_id(),
                Id: id,
                Duration: duration_ms as i64,
                ..Default::default()
            }
            .encode()?
        };
        self.broadcast_space_except(&frame);
        let effect = self.catalog.abnormality_stats(id);
        if effect.attack_speed_bonus != 0
            || effect.power_bonus != 0
            || effect.endurance_bonus != 0
            || effect.speed_bonus != 0
            || effect.combat_speed_bonus != 0
        {
            self.sync_combat_stats();
            return Ok(vec![frame, self.build_stat_update().encode()?]);
        }
        Ok(vec![frame])
    }

    /// Ends the active abnormalities `which` selects, as if they expired now.
    pub fn end_abnormalities(&mut self, which: impl Fn(u32) -> bool) -> io::Result<Vec<Vec<u8>>> {
        let now = tokio::time::Instant::now();
        self.abnormality_stacks.retain(|&id, _| !which(id));
        let ids: Vec<u32> = self
            .abnormalities
            .keys()
            .copied()
            .filter(|&id| which(id))
            .collect();
        if ids.is_empty() {
            return Ok(Vec::new());
        }
        if let Some(player) = self.online.lock().players.get_mut(&self.character().Id) {
            for id in &ids {
                player.abnormalities.insert(*id, now);
            }
        }
        for id in ids {
            self.abnormalities.insert(id, now);
        }
        self.expire_abnormalities()
    }

    /// Active abnormalities with their remaining milliseconds.
    pub fn active_abnormalities(&self) -> Vec<(u32, u64)> {
        let now = tokio::time::Instant::now();
        let mut list: Vec<_> = self
            .abnormalities
            .iter()
            .filter(|&(_, &until)| until > now)
            .map(|(&id, &until)| (id, until.duration_since(now).as_millis() as u64))
            .collect();
        list.sort_unstable();
        list
    }

    pub fn damage_guard(&self) -> crate::online::DamageGuard {
        self.damage_guard
    }

    pub fn set_damage_guard(&mut self, guard: crate::online::DamageGuard) {
        self.damage_guard = guard;
        if let Some(player) = self.online.lock().players.get_mut(&self.character().Id) {
            player.damage_guard = guard;
        }
    }

    pub fn abnormality_deadline(&self) -> Option<tokio::time::Instant> {
        self.abnormalities
            .values()
            .copied()
            .chain(
                self.abnormality_stacks
                    .values()
                    .map(|&(_, deadline)| deadline),
            )
            .min()
    }

    pub fn can_inspect_abnormality(&self, target: u64, id: u32) -> bool {
        let now = tokio::time::Instant::now();
        if target == self.game_id() {
            return self
                .abnormalities
                .get(&id)
                .is_some_and(|&until| now < until);
        }
        let online = self.online.lock();
        let Some(player) = online.players.get(&self.character().Id) else {
            return false;
        };
        player.displayed.iter().any(|id_in_view| {
            online.players.get(id_in_view).is_some_and(|peer| {
                peer.game_id() == target
                    && online.same_space(player, peer)
                    && peer
                        .abnormalities
                        .get(&id)
                        .is_some_and(|&until| now < until)
            })
        })
    }

    pub fn expire_abnormalities(&mut self) -> io::Result<Vec<Vec<u8>>> {
        let now = tokio::time::Instant::now();
        self.abnormality_stacks
            .retain(|_, (_, deadline)| *deadline > now);
        let expired: Vec<u32> = self
            .abnormalities
            .iter()
            .filter(|&(_, &until)| until <= now)
            .map(|(&id, _)| id)
            .collect();
        let mut frames = Vec::with_capacity(expired.len());
        let refresh = expired.iter().any(|&id| {
            let effect = self.catalog.abnormality_stats(id);
            effect.attack_speed_bonus != 0
                || effect.power_bonus != 0
                || effect.endurance_bonus != 0
                || effect.speed_bonus != 0
                || effect.combat_speed_bonus != 0
        });
        if !expired.is_empty()
            && let Some(player) = self.online.lock().players.get_mut(&self.character().Id)
        {
            player.abnormalities.retain(|_, until| now < *until);
        }
        for id in expired {
            self.abnormalities.remove(&id);
            let frame = S_ABNORMALITY_END {
                Target: self.game_id(),
                Id: id,
            }
            .encode()?;
            self.broadcast_space_except(&frame);
            frames.push(frame);
        }
        if refresh {
            self.sync_combat_stats();
            frames.push(self.build_stat_update().encode()?);
        }
        Ok(frames)
    }
}
