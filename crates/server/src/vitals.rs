// SPDX-License-Identifier: AGPL-3.0-only

pub struct Vitals {
    pub hp: i64,
    pub mp: i32,
    pub max_hp: i64,
    pub max_mp: i32,
}

impl Vitals {
    pub fn from_saved(class: i32, level: i32, hp: i64, mp: i32) -> Self {
        // Base and per-level HP and MP from the existing ClassBaseStats profiles.
        const BASE_POOLS: [(i64, i64, i32, i32); 13] = [
            (5100, 560, 1900, 100),
            (5600, 620, 1900, 100),
            (4900, 540, 1900, 100),
            (5300, 590, 1900, 100),
            (4500, 500, 1900, 100),
            (4700, 510, 1900, 100),
            (4600, 490, 2200, 120),
            (4600, 490, 2200, 120),
            (4850, 530, 1900, 100),
            (4950, 540, 1900, 100),
            (5500, 610, 1900, 100),
            (4650, 505, 1950, 100),
            (5000, 550, 1900, 100),
        ];
        let level = level.clamp(1, 70);
        let (base_hp, hp_per_level, base_mp, mp_per_level) = BASE_POOLS
            .get(class as usize)
            .copied()
            .unwrap_or((4500, 500, 1900, 100));
        let max_hp = base_hp + i64::from(level) * hp_per_level;
        let max_mp = base_mp + level * mp_per_level;
        Self {
            hp: if hp > 0 { hp.min(max_hp) } else { max_hp },
            mp: mp.clamp(0, max_mp),
            max_hp,
            max_mp,
        }
    }
}
