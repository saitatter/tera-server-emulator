// SPDX-License-Identifier: AGPL-3.0-only

use std::io;

use tera_database::{Container, Item, Store};
use tera_datacenter::{EquipmentCombatStats, RuntimeCatalog};

pub(crate) struct Inputs {
    pub gear: EquipmentCombatStats,
    pub item_level: f32,
    pub crests: Vec<i32>,
}

impl Inputs {
    pub fn load(store: &Store, catalog: &RuntimeCatalog, owner: i32) -> io::Result<Self> {
        let equipment = store
            .items(owner, Container::Equipment)
            .map_err(io::Error::other)?;
        let mut gear = EquipmentCombatStats::default();
        for item in &equipment {
            let stats = catalog.items.combat_stats(item.template);
            let scale = 1.0 + item.enchant as f32 * 0.03;
            let scaled = |value: i32| (value.max(0) as f32 * scale).round_ties_even() as i32;
            gear.min_atk = gear.min_atk.saturating_add(scaled(stats.min_atk));
            gear.max_atk = gear.max_atk.saturating_add(scaled(stats.max_atk));
            gear.defense = gear.defense.saturating_add(scaled(stats.defense));
            gear.impact = gear.impact.saturating_add(stats.impact.max(0));
            gear.balance = gear.balance.saturating_add(stats.balance.max(0));
        }
        Ok(Self {
            gear,
            item_level: item_level(catalog, &equipment),
            crests: store.active_crests(owner).map_err(io::Error::other)?,
        })
    }
}

pub(crate) fn item_level(catalog: &RuntimeCatalog, equipped: &[Item]) -> f32 {
    let mut total = 0.0;
    let mut count = 0;
    for item in equipped {
        if let Some(level) = catalog.items.item_level(item.template) {
            total += level as f32 + item.enchant as f32 * 2.0;
            count += 1;
        }
    }
    if count > 0 {
        total / count as f32
    } else if equipped.is_empty() {
        0.0
    } else {
        100.0
            + equipped
                .iter()
                .map(|item| 15.0 + item.enchant as f32 * 5.0)
                .sum::<f32>()
    }
}

#[derive(Clone, Copy, Default)]
pub(crate) struct CombatStats {
    pub gear: EquipmentCombatStats,
    pub power_bonus: i32,
    pub endurance_bonus: i32,
}

impl CombatStats {
    pub fn outgoing_damage(
        self,
        level: i32,
        variance: i64,
        multiplier: f32,
        critical: bool,
    ) -> i64 {
        let baseline = 50 + level * 2;
        let power = i64::from(baseline) + i64::from(self.power_bonus);
        let scale = power.max(1) as f32 / baseline as f32;
        let raw = 150 + i64::from(level) * 85 + variance + i64::from(self.gear.max_atk);
        (raw as f32 * multiplier * scale * if critical { 2.0 } else { 1.0 })
            .round()
            .max(1.0) as i64
    }
}

#[derive(Clone, Default)]
pub(crate) struct IncomingStats {
    pub gear_defense: i32,
    pub endurance: Vec<(tokio::time::Instant, i32)>,
}

impl IncomingStats {
    /// Endurance from active abnormalities.
    pub fn endurance_bonus(&self) -> i32 {
        let now = tokio::time::Instant::now();
        self.endurance
            .iter()
            .filter(|(until, _)| *until > now)
            .fold(0_i32, |total, &(_, delta)| total.saturating_add(delta))
    }

    pub fn damage(&self, level: i32, damage: i64) -> i64 {
        let level = i64::from(level.max(1));
        let now = tokio::time::Instant::now();
        let endurance = self
            .endurance
            .iter()
            .filter(|(until, _)| *until > now)
            .fold(0_i32, |total, &(_, delta)| total.saturating_add(delta));
        let endurance_defense = i64::from(endurance) * (80 + level * 15) / (50 + level * 2);
        let mitigation = (i64::from(self.gear_defense) + endurance_defense) / 4;
        damage.saturating_sub(mitigation).max(10)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::Duration;

    #[test]
    fn combat_modifiers_apply_and_expired_endurance_is_ignored() {
        let now = tokio::time::Instant::now();
        let defenses = IncomingStats {
            gear_defense: 160,
            endurance: vec![
                (now - Duration::from_secs(1), 200),
                (now + Duration::from_secs(1), 52),
            ],
        };
        assert_eq!(defenses.damage(1, 200), 137);
        assert_eq!(
            CombatStats::default().outgoing_damage(1, 0, 1.0, false),
            235
        );
        let stronger = CombatStats {
            power_bonus: 52,
            ..CombatStats::default()
        };
        assert_eq!(stronger.outgoing_damage(1, 0, 1.0, false), 470);
    }
}
