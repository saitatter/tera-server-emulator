// SPDX-License-Identifier: AGPL-3.0-only

pub struct Vitals {
    pub hp: i64,
    pub mp: i32,
    pub max_hp: i64,
    pub max_mp: i32,
}

impl Vitals {
    pub fn from_saved(class: i32, level: i32, hp: i64, mp: i32) -> Self {
        let (max_hp, max_mp) = tera_database::class_max_vitals(class, level);
        Self {
            hp: if hp > 0 { hp.min(max_hp) } else { max_hp },
            mp: mp.clamp(0, max_mp),
            max_hp,
            max_mp,
        }
    }
}
