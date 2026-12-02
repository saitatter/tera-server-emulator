// SPDX-License-Identifier: AGPL-3.0-only

use serde::Deserialize;

#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct ActorTemplate {
    #[serde(alias = "huntingZoneId")]
    pub hunting_zone_id: u16,
    #[serde(alias = "templateId")]
    pub template_id: u32,
    #[serde(alias = "shapeId", default)]
    pub shape_id: i32,
}

impl ActorTemplate {
    pub(crate) fn valid(self) -> bool {
        self.template_id != 0 && self.shape_id >= 0
    }
}

#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct GatheringNode {
    #[serde(alias = "id")]
    pub id: i32,
    #[serde(alias = "templateId")]
    pub template_id: i32,
    #[serde(alias = "position")]
    position: NodePosition,
    #[serde(alias = "reward")]
    reward: NodeReward,
    #[serde(alias = "prepareMs", default = "default_prepare")]
    pub prepare_ms: u32,
    #[serde(alias = "respawnMs", default = "default_respawn")]
    pub respawn_ms: u32,
}

#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct NodePosition {
    #[serde(alias = "zoneId")]
    zone_id: i32,
    #[serde(alias = "x")]
    x: f32,
    #[serde(alias = "y")]
    y: f32,
    #[serde(alias = "z")]
    z: f32,
}

#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct NodeReward {
    #[serde(alias = "itemId")]
    item_id: u32,
    #[serde(alias = "amount")]
    amount: u32,
}

fn default_prepare() -> u32 {
    3_000
}

fn default_respawn() -> u32 {
    30_000
}

pub(crate) fn valid_position(xyz: [f32; 3]) -> bool {
    xyz.iter()
        .all(|value| (-1_000_000.0..=1_000_000.0).contains(value))
}

pub fn distance_squared(a: [f32; 3], b: [f32; 3]) -> f32 {
    a.into_iter().zip(b).map(|(a, b)| (a - b).powi(2)).sum()
}

impl GatheringNode {
    pub(crate) fn valid(self) -> bool {
        self.id > 0
            && self.template_id > 0
            && self.zone_id() > 0
            && valid_position(self.xyz())
            && self.reward.item_id != 0
            && (1..=i32::MAX as u32).contains(&self.reward.amount)
            && self.prepare_ms > 0
            && self.respawn_ms > 0
    }

    pub fn zone_id(self) -> i32 {
        self.position.zone_id
    }

    pub fn xyz(self) -> [f32; 3] {
        [self.position.x, self.position.y, self.position.z]
    }

    pub fn reward(self) -> (u32, u32) {
        (self.reward.item_id, self.reward.amount)
    }
}
