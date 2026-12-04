// SPDX-License-Identifier: AGPL-3.0-only

use serde::{Deserialize, Serialize};

#[derive(Clone, Debug, Default, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NpcCombatAi {
    pub attacks: Vec<NpcAiAttack>,
    pub flee: Option<NpcFlee>,
}

#[derive(Clone, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NpcAiAttack {
    pub id: u32,
    pub action: NpcAiAction,
    pub probability: f32,
    pub distance_rate: f32,
    pub cooldown_ms: u32,
    pub conditions: Vec<NpcAiCondition>,
}

#[derive(Clone, Copy, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum NpcAiAction {
    Skill(u32),
    Flee(f32),
}

#[derive(Clone, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum NpcAiCondition {
    CombatTimeBelow(u64),
    CombatTimeAbove(u64),
    HealthBelow(f32),
    HealthAbove(f32),
    TargetWithin(f32),
}

#[derive(Clone, Copy, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NpcFlee {
    pub health_ratio: f32,
    pub probability: f32,
    pub distance: f32,
}
