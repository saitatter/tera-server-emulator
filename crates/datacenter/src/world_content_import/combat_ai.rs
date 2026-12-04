// SPDX-License-Identifier: AGPL-3.0-only

use roxmltree::Node;

use super::{children, integer, number};
use crate::{NpcAiAction, NpcAiAttack, NpcAiCondition, NpcAttackSkill, NpcCombatAi, NpcFlee};

pub(super) fn read(ai: Node<'_, '_>) -> Option<NpcCombatAi> {
    let state = children(ai, "CombatState").next()?;
    if state.attribute("enable") == Some("false") {
        return None;
    }
    let flee = children(state, "MonsterFlee").next().and_then(|row| {
        let health_ratio = number(row.attribute("hpRate"))?;
        let probability = number(row.attribute("executionRate"))?;
        let distance = number(row.attribute("fleeDistance"))?;
        (health_ratio > 0.0 && probability > 0.0 && distance > 0.0).then_some(NpcFlee {
            health_ratio: health_ratio.min(1.0),
            probability: probability.min(1.0),
            distance,
        })
    });
    let mut attacks = Vec::new();
    if let Some(attack) = children(state, "Attack").next() {
        let selected = children(state, "PatternList")
            .flat_map(|list| children(list, "Pattern"))
            .find(|row| row.attribute("default") == Some("true"))
            .and_then(|row| children(row, "NormalMode").next())
            .and_then(|row| children(row, "Tension").next())
            .map(|row| integer(row, "attackTension"))
            .unwrap_or(1);
        let works = || children(attack, "WorkList").flat_map(|list| children(list, "Work"));
        let entries = children(attack, "TensionList")
            .flat_map(|list| children(list, "Tension"))
            .filter(|row| integer(*row, "id") == selected)
            .flat_map(|row| children(row, "Info"));
        for info in entries {
            let id = integer(info, "workId");
            let Some(work) = works().find(|row| integer(*row, "id") == id) else {
                continue;
            };
            let Some(probability) = number(info.attribute("prob")).filter(|p| *p > 0.0) else {
                continue;
            };
            let Some(conditions) = conditions(work.attribute("preProcess").unwrap_or_default())
            else {
                continue;
            };
            let behavior = integer(work, "normalBehaviorId");
            let action = match (work.attribute("normalBehaviorType"), behavior) {
                (Some("skill"), 1..) => NpcAiAction::Skill(behavior as u32),
                (Some("activeMove"), 888) => {
                    let Some(flee) = flee else { continue };
                    NpcAiAction::Flee(flee.distance)
                }
                _ => continue,
            };
            let distance_rate = number(info.attribute("distanceRate"))
                .or_else(|| number(work.attribute("distanceRate")))
                .unwrap_or(1.0)
                .clamp(0.0, 4.0);
            attacks.push(NpcAiAttack {
                id: id as u32,
                action,
                probability: probability.min(1.0),
                distance_rate,
                cooldown_ms: integer(work, "coolTime").max(0) as u32,
                conditions,
            });
        }
    }
    (!attacks.is_empty() || flee.is_some()).then_some(NpcCombatAi { attacks, flee })
}

fn conditions(raw: &str) -> Option<Vec<NpcAiCondition>> {
    let mut parsed = Vec::new();
    for expression in raw.split(" AND ") {
        let expression: String = expression
            .chars()
            .filter(|ch| !ch.is_whitespace())
            .collect();
        if matches!(expression.as_str(), "" | "1") {
            continue;
        }
        let condition = if let Some(ms) = expression.strip_prefix("GetCombatTime()<") {
            NpcAiCondition::CombatTimeBelow(ms.parse().ok()?)
        } else if let Some(ms) = expression.strip_prefix("GetCombatTime()>") {
            NpcAiCondition::CombatTimeAbove(ms.parse().ok()?)
        } else if let Some(ratio) = expression.strip_prefix("GetHpRatio()<") {
            NpcAiCondition::HealthBelow(number(Some(ratio))?)
        } else if let Some(ratio) = expression.strip_prefix("GetHpRatio()>") {
            NpcAiCondition::HealthAbove(number(Some(ratio))?)
        } else {
            let radius = expression
                .strip_prefix("PcTargetByDirection(360,360,1,")?
                .strip_suffix(",0)")?;
            NpcAiCondition::TargetWithin(number(Some(radius))?)
        };
        parsed.push(condition);
    }
    Some(parsed)
}

pub(super) fn compatible(ai: &NpcCombatAi, skills: &[NpcAttackSkill]) -> Option<NpcCombatAi> {
    let mut profile = ai.clone();
    profile.attacks.retain(|attack| match attack.action {
        NpcAiAction::Skill(id) => skills.iter().any(|skill| skill.skill_id == id),
        NpcAiAction::Flee(_) => true,
    });
    // Keep the existing attack selection if no compatible damage work survived import.
    let has_attack = profile.attacks.iter().any(|attack| {
        matches!(attack.action, NpcAiAction::Skill(id) if skills.iter().any(|s| s.skill_id == id && (s.total_atk > 0.0 || !s.impacts.is_empty())))
    });
    if !has_attack {
        profile.attacks.clear();
    }
    (has_attack || profile.flee.is_some()).then_some(profile)
}
