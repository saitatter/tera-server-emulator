// SPDX-License-Identifier: AGPL-3.0-only

use serde::Deserialize;

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct QuestArea {
    pub zone_id: i32,
    pub territory_id: i32,
    fence: Vec<Vertex>,
    min_z: f32,
    max_z: f32,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Vertex {
    x: f32,
    y: f32,
}

impl QuestArea {
    pub fn new(
        zone_id: i32,
        territory_id: i32,
        fence: Vec<(f32, f32)>,
        min_z: f32,
        max_z: f32,
    ) -> Self {
        Self {
            zone_id,
            territory_id,
            fence: fence.into_iter().map(|(x, y)| Vertex { x, y }).collect(),
            min_z,
            max_z,
        }
    }

    pub fn contains(&self, (zone, [x, y, z]): (i32, [f32; 3])) -> bool {
        if zone != self.zone_id || !(self.min_z..=self.max_z).contains(&z) || self.fence.len() < 3 {
            return false;
        }
        let mut inside = false;
        let mut previous = self.fence.last().unwrap();
        for vertex in &self.fence {
            if (vertex.y > y) != (previous.y > y)
                && x < (previous.x - vertex.x) * (y - vertex.y) / (previous.y - vertex.y) + vertex.x
            {
                inside = !inside;
            }
            previous = vertex;
        }
        inside
    }

    pub fn entered(&self, before: Option<(i32, [f32; 3])>, now: (i32, [f32; 3])) -> bool {
        self.contains(now) && before.is_none_or(|location| !self.contains(location))
    }
}
