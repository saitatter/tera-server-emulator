// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    sync::Arc,
    time::{Duration, Instant},
};

use tera_datacenter::{QuestNpc, RuntimeCatalog};
use tera_protocol::packets::S_SPAWN_USER;
use tokio::sync::mpsc;

use super::super::{NpcRegistry, WorldSpace};
use crate::online::{Player, Players};

const ZONE: i32 = 9099;
const GUARD: QuestNpc = QuestNpc {
    hunting_zone_id: 99,
    template_id: 165,
};
const RAIDER: QuestNpc = QuestNpc {
    hunting_zone_id: 99,
    template_id: 5022,
};

/// A guard (villager placed aggressive, view radius 300, a stab with a hit area and no
/// `totalAtk`) stands 150 units from a raider that is not aggressive.
fn guard_catalog() -> RuntimeCatalog {
    let directory = tempfile::tempdir().unwrap();
    let write = |name: &str, content: &str| {
        std::fs::write(directory.path().join(name), content).unwrap();
    };
    write("teleports.json", "[]");
    write("work_objects.json", "[]");
    write("quests.json", "[]");
    write("abnormalities.json", "[]");
    write(
        "npc_skills.json",
        r#"[{"HuntingZoneId":99,"TemplateId":165,"Skills":[
            {"SkillId":1101,"DurationMs":700,"HitDelayMs":300,"AttackRange":200.0,"TotalAtk":0.0,
             "MotionOnly":true,"Impacts":[{"DelayMs":300,"Areas":[{"Radius":250.0}]}]}]},
           {"HuntingZoneId":99,"TemplateId":5022,"Skills":[
            {"SkillId":1101,"DurationMs":700,"HitDelayMs":300,"AttackRange":200.0,"TotalAtk":10.0,
             "Impacts":[{"DelayMs":300,"Areas":[{"Radius":250.0}]}]}]}]"#,
    );
    write(
        "npcs.tsv",
        "hunting_zone_id\ttemplate_id\tshape_id\tlevel\tmax_hp\tscale\tvillager\tname\n\
         99\t165\t61\t20\t4000\t1\t1\tGuard\n\
         99\t5022\t62\t5\t3000\t1\t0\tRaider\n",
    );
    write(
        "spawns.tsv",
        "continent_id\thunting_zone_id\ttemplate_id\tx\ty\tz\n\
         9099\t99\t165\t0\t0\t0\n\
         9099\t99\t5022\t150\t0\t0\n",
    );
    let mut catalog = RuntimeCatalog::from_cache(directory.path()).unwrap();
    catalog
        .apply_world_content(
            r#"{
            "npcPerceptions": [{"npc": {"huntingZoneId": 99, "templateId": 165}, "shapeId": 61,
                "perception": {"aggressive": true, "alertAngle": 360, "alertRadius": 300,
                    "leashRange": 2000, "viewAngle": 360, "viewRadius": 300}}],
            "npcCombatAi": [{"npc": {"huntingZoneId": 99, "templateId": 165},
                "attacks": [{"id": 101, "action": {"skill": 1101}, "probability": 1.0,
                    "distanceRate": 1.0, "cooldownMs": 0, "conditions": []}],
                "flee": null}]
        }"#,
        )
        .unwrap();
    catalog
}

fn find(registry: &NpcRegistry, key: QuestNpc) -> u64 {
    registry
        .npcs
        .values()
        .find(|npc| npc.template.key == key)
        .unwrap()
        .game_id
}

#[test]
fn a_guard_attacks_a_nearby_monster_which_fights_back_without_killing_it() {
    let catalog = Arc::new(guard_catalog());
    let space = WorldSpace::Shared(ZONE);
    let mut registry = NpcRegistry::default();
    registry.attach_catalog(catalog.clone());
    registry.ensure_space(space, &catalog);
    let (guard, raider) = (find(&registry, GUARD), find(&registry, RAIDER));
    let (mailbox, _inbox) = mpsc::channel(4096);
    let (work_mailbox, _work_inbox) = mpsc::channel(64);
    let players = Players::default();
    players.lock().players.insert(
        1,
        Player {
            id: 1,
            name: String::new(),
            zone: ZONE,
            level: 5,
            x: 3_000.0,
            y: 0.0,
            z: 0.0,
            class: 0,
            race: 0,
            gender: 0,
            hp: 100,
            mp: 100,
            max_hp: 100,
            max_mp: 100,
            mana: Default::default(),
            incoming_stats: Default::default(),
            abnormalities: Default::default(),
            mailbox,
            work_mailbox,
            avatar: Arc::new(S_SPAWN_USER::default()),
            heading: 0,
            displayed: Default::default(),
            companion: None,
            displayed_companions: Default::default(),
            pending_despawns: Vec::new(),
            visible_npcs: registry.npcs.keys().copied().collect(),
            shields: Default::default(),
            damage_guard: Default::default(),
            skill_hit_invincibility: None,
            block: Default::default(),
        },
    );
    let usage = crate::fallbacks::Usage::default();
    let deadline = Instant::now() + Duration::from_secs(4);
    loop {
        registry.tick(&players, &usage, None);
        let (guard_npc, raider_npc) = (&registry.npcs[&guard], &registry.npcs[&raider]);
        if raider_npc.hp < raider_npc.max_hp && guard_npc.hp < guard_npc.max_hp {
            assert_eq!(guard_npc.npc_target, Some(raider));
            assert_eq!(raider_npc.npc_target, Some(guard));
            break;
        }
        assert!(
            Instant::now() < deadline,
            "no fight: guard hp {} target {:?}, raider hp {} target {:?}",
            guard_npc.hp,
            guard_npc.npc_target,
            raider_npc.hp,
            raider_npc.npc_target
        );
        std::thread::sleep(Duration::from_millis(10));
    }

    // A guard never falls: its HP stops at 1.
    let hit = super::PendingNpcHit {
        attacker: raider,
        target: guard,
        skill_id: 1101,
        damage: 1_000_000,
        power: 0.0,
        stats: crate::damage::Attacker::npc(99, 5022, 5, 0.0),
        from: [150.0, 0.0, 0.0],
    };
    registry.npc_hits.push(hit);
    let online = players.lock();
    registry.apply_npc_hits(&online, Instant::now());
    assert!(registry.npcs[&guard].alive);
    assert_eq!(registry.npcs[&guard].hp, 1);
}
