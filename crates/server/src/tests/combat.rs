// SPDX-License-Identifier: AGPL-3.0-only

use super::*;
use tera_database::{Container, QuestStart};

#[tokio::test]
async fn castanic_running_buff_and_warrior_roll_use_separate_resources() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = empty_inventory_fixture(&path);
    rusqlite::Connection::open(&path)
        .unwrap()
        .execute("UPDATE characters SET race = 3 WHERE id = 1", [])
        .unwrap();
    std::fs::write(
        temp.path().join("player_skills.json"),
        r#"[
            {"TemplateId":10701,"SkillId":9020100,"CooldownMs":1800000,"StageDurationsMs":[500],"IsNonDamaging":true,"SelfAbnormalities":[{"DelayMs":300,"AbnormalityId":90300}]},
            {"TemplateId":10701,"SkillId":20100,"StaminaCost":500,"IsNonDamaging":true,"StageDurationsMs":[150]},
            {"TemplateId":10701,"SkillId":10100,"IsNonDamaging":true,"StageDurationsMs":[150]}
        ]"#,
    )
    .unwrap();
    std::fs::write(
        temp.path().join("abnormalities.json"),
        r#"[{"Id":90300,"DurationMs":180000,"CombatSpeedBonus":30}]"#,
    )
    .unwrap();
    let catalog = Arc::new(RuntimeCatalog::from_cache(temp.path()).unwrap());
    let (address, server) = host_test_world(db, catalog, None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;
    let cast = |id| C_START_SKILL {
        SkillId: (1u64 << 28) | id,
        X: 16260.0,
        Y: 1253.0,
        Z: -4410.0,
        DestX: 16260.0,
        DestY: 1253.0,
        DestZ: -4410.0,
        ..Default::default()
    };

    client.send(cast(9_020_100)).await;
    let cd = client.receive::<S_START_COOLTIME_SKILL>().await;
    assert_eq!(
        (cd.Milliseconds, cd.UsedStacks, cd.NextStackMilliseconds),
        (1_800_000, 0, 0)
    );
    client.expect(opcode::S_ACTION_STAGE).await;
    let buff = client.receive::<S_ABNORMALITY_BEGIN>().await;
    assert_eq!((buff.Id, buff.Duration), (90_300, 180_000));
    assert_eq!(
        client.receive::<S_PLAYER_STAT_UPDATE>().await.RunSpeedBonus,
        0
    );
    client.expect(opcode::S_ACTION_END).await;

    // Warrior RE follows combat/stamina.tsv: 1,500 maximum, 10 % per one-second tick.
    for remaining in [1000, 500, 0] {
        client.send(cast(20_100)).await;
        let update = client.receive::<S_PLAYER_CHANGE_STAMINA>().await;
        assert_eq!(
            (update.Current, update.Max, update.MaxBonus),
            (remaining, 1500, 0)
        );
        client.expect(opcode::S_ACTION_STAGE).await;
        client.expect(opcode::S_ACTION_END).await;
    }
    client.send(cast(20_100)).await;
    assert_eq!(
        client.receive::<S_CANNOT_START_SKILL>().await.SkillId,
        (1u64 << 28) | 20_100
    );
    client.send(cast(10_100)).await;
    client.expect(opcode::S_USER_STATUS).await;
    let stats = client.receive::<S_PLAYER_STAT_UPDATE>().await;
    assert_eq!((stats.RunSpeedBonus, stats.Stamina), (30, 0));
    client.expect(opcode::S_ACTION_STAGE).await;
    client.expect(opcode::S_ACTION_END).await;
    let recovery = client.receive::<S_PLAYER_CHANGE_STAMINA>().await;
    assert_eq!((recovery.Current, recovery.MaxBonus), (150, 0));
    drop(client);
    server.await.unwrap();
}

#[tokio::test]
async fn equipped_stats_passive_and_eligible_glyphs_apply_to_combat() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = empty_inventory_fixture(&path);
    rusqlite::Connection::open(&path)
        .unwrap()
        .execute_batch(
            "INSERT INTO inventory_items (character_id,item_id,container,slot,amount)
         VALUES (1,840001,14,1,1);",
        )
        .unwrap();
    for id in [9002, 9003, 9004] {
        db.lock().unwrap().set_crest(1, id, true).unwrap();
    }
    for (name, data) in [
        (
            "equipment_stats.json",
            r#"[{"ItemId":840001,"MinAtk":900,"MaxAtk":1000,"Defense":160,"ItemLevel":15}]"#,
        ),
        (
            "class_skills.json",
            r#"{"0":[{"SkillId":10001,"IsActive":false,"RequiredLevel":1,"Race":-1,"Gender":-1}]}"#,
        ),
        (
            "player_skills.json",
            r#"[{"TemplateId":10101,"SkillId":10100,"Categories":[1013],"MpCost":50,"CooldownMs":1000,"AttackRange":300,"AttackAngle":360,"CriticalChanceBasisPoints":0}]"#,
        ),
        (
            "crests.json",
            r#"[
            {"Id":9002,"CharacterClass":0,"RequiredLevel":1,"CostPoints":2,"PassivityId":9002},
            {"Id":9003,"CharacterClass":0,"RequiredLevel":1,"CostPoints":2,"PassivityId":9003},
            {"Id":9004,"CharacterClass":1,"RequiredLevel":1,"CostPoints":2,"PassivityId":9004}]"#,
        ),
        ("crest_max_points.json", r#"{"1":4}"#),
        (
            "passivities.json",
            r#"[
            {"Id":10001,"Type":18,"Method":2,"Value":50,"Condition":0},
            {"Id":9002,"Type":71,"Method":3,"Value":0.5,"Condition":0,"SkillCategory":1013},
            {"Id":9003,"Type":72,"Method":2,"Value":-20,"Condition":0,"SkillCategory":1013},
            {"Id":9004,"Type":72,"Method":2,"Value":-50,"Condition":0,"SkillCategory":1013}]"#,
        ),
        (
            "npcs.tsv",
            "hunting_zone_id\ttemplate_id\tshape_id\tlevel\tmax_hp\tscale\tvillager\tname\n9\t501\t0\t1\t5000\t1\t0\tDummy\n",
        ),
        (
            "spawns.tsv",
            "continent_id\thunting_zone_id\ttemplate_id\tx\ty\tz\n5\t9\t501\t16280\t1253\t-4410\n",
        ),
    ] {
        std::fs::write(temp.path().join(name), data).unwrap();
    }
    let catalog = Arc::new(RuntimeCatalog::from_cache(temp.path()).unwrap());
    let (address, server) = host_test_world(db, catalog, None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;
    assert_eq!(
        (
            client.stats.AttackMax,
            client.stats.Defense,
            client.stats.RunSpeedBonus
        ),
        (1155, 255, 50)
    );
    let mob = client.receive::<S_SPAWN_NPC>().await;
    client
        .send(C_START_SKILL {
            SkillId: (1 << 28) | 10100,
            X: 16260.0,
            Y: 1253.0,
            Z: -4410.0,
            DestX: mob.X,
            DestY: mob.Y,
            DestZ: mob.Z,
            Target: mob.GameId,
            ..Default::default()
        })
        .await;
    assert_eq!(
        client
            .receive::<S_START_COOLTIME_SKILL>()
            .await
            .Milliseconds,
        500
    );
    assert_eq!(client.receive::<S_PLAYER_CHANGE_MP>().await.Diff, -30);
    client.expect(opcode::S_USER_STATUS).await;
    client.expect(opcode::S_ACTION_STAGE).await;
    assert!(client.receive::<S_EACH_SKILL_RESULT>().await.Value >= 1235);
    drop(client);
    server.await.unwrap();
}

#[tokio::test]
async fn combat_skills_kill_quests_loot_respawn_and_cooldowns_work_end_to_end() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = empty_inventory_fixture(&path);

    // Seed an active kill quest (3001) requiring 1 kill of NPC 9:501.
    db.lock()
        .unwrap()
        .accept_quest(
            1,
            QuestStart {
                id: 3001,
                step: 1,
                target_count: 1,
            },
        )
        .unwrap();

    std::fs::write(
        temp.path().join("quests.json"),
        r#"[{
            "QuestId": 3001,
            "IsMission": true,
            "Title": "Cull Mobs",
            "Tasks": [{
                "Id": 1,
                "Kind": 2,
                "Objectives": [{
                    "Targets": [{"HuntingZoneId": 9, "TemplateId": 501}],
                    "RequiredCount": 1
                }]
            }]
        }]"#,
    )
    .unwrap();

    // Character 1 is race=0, gender=0, class=0 => template_id = 10101.
    std::fs::write(
        temp.path().join("player_skills.json"),
        r#"[
            {
                "TemplateId": 10101,
                "SkillId": 10100,
                "MpCost": 50,
                "CooldownMs": 4000,
                "AttackRange": 300.0,
                "AttackAngle": 360.0,
                "DamageMultiplier": 1.0,
                "StageDurationsMs": [150]
            },
            {
                "TemplateId": 10101,
                "SkillId": 10200,
                "RedirectSkillId": 10201,
                "CooldownMs": 5000,
                "IsNonDamaging": true
            },
            {
                "TemplateId": 10101,
                "SkillId": 10201,
                "CooldownMs": 0,
                "IsNonDamaging": true,
                "StageDurationsMs": [150, 150]
            },
            {
                "TemplateId": 10101,
                "SkillId": 10300,
                "RedirectSkillId": 10310,
                "IsNonDamaging": true
            },
            {
                "TemplateId": 10101,
                "SkillId": 10310,
                "IsNonDamaging": true,
                "StageDurationsMs": [150]
            },
            {
                "TemplateId": 10101,
                "SkillId": 10400,
                "ShowCooldownMs": 3000,
                "IsNonDamaging": true,
                "StageDurationsMs": [150]
            }
        ]"#,
    )
    .unwrap();

    let rules_path = temp.path().join("gameplay.json");
    std::fs::write(
        &rules_path,
        r#"{"Npcs":[{
            "Npc": {"HuntingZoneId": 9, "TemplateId": 501},
            "Name": "Training Slime",
            "Level": 2,
            "MaxHp": 100,
            "Exp": 120,
            "Behavior": {"RespawnMs": 350},
            "Loot": [{"ItemId": 777, "MinAmount": 3, "MaxAmount": 3, "ChanceBasisPoints": 10000}],
            "Spawns": [{"ZoneId": 5, "X": 16280.0, "Y": 1253.0, "Z": -4410.0}]
        }]}"#,
    )
    .unwrap();

    let mut catalog = RuntimeCatalog::from_cache(temp.path()).unwrap();
    catalog.load_gameplay_rules(&rules_path).unwrap();
    let (address, server) = host_test_world(db, Arc::new(catalog), None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;

    // World entry spawns the combat NPC.
    let mob = client.receive::<S_SPAWN_NPC>().await;
    assert_eq!(
        (mob.HuntingZoneId, mob.TemplateId, mob.MaxHp),
        (9, 501, 100)
    );
    assert_eq!(mob.Relation, 10);

    // Target HP query returns current and max HP.
    client.send(C_SET_TARGET_INFO { Target: mob.GameId }).await;
    let hp_info = client.receive::<S_SHOW_HP>().await;
    assert_eq!(
        (hp_info.GameId, hp_info.CurHp, hp_info.MaxHp),
        (mob.GameId, 100, 100)
    );
    assert!(hp_info.Enemy);

    // Cast skill 10100: consumes 50 MP, starts 4000ms cooldown, kills mob (100 HP),
    // awards 120 XP, advances kill quest 3001 to turn-in, and drops item 777 x3.
    let cast = C_START_SKILL {
        SkillId: (1u64 << 28) | 10100,
        X: 16260.0,
        Y: 1253.0,
        Z: -4410.0,
        DestX: 16280.0,
        DestY: 1253.0,
        DestZ: -4410.0,
        Target: mob.GameId,
        ..Default::default()
    };
    client.send(cast.clone()).await;

    let cd = client.receive::<S_START_COOLTIME_SKILL>().await;
    assert_eq!(cd.Milliseconds, 4000);
    let mp = client.receive::<S_PLAYER_CHANGE_MP>().await;
    assert_eq!(mp.Diff, -50);
    let stance = client.receive::<S_USER_STATUS>().await;
    assert_eq!(stance.Status, 1);
    client.expect(opcode::S_ACTION_STAGE).await;
    let hit = client.receive::<S_EACH_SKILL_RESULT>().await;
    assert_eq!(hit.Target, mob.GameId);
    assert_eq!(hit.Value, 100);
    let mob_hp = client.receive::<S_CREATURE_CHANGE_HP>().await;
    assert_eq!((mob_hp.Target, mob_hp.CurHp), (mob.GameId, 0));
    assert_eq!(mob_hp.Diff, -100);
    let status = client.receive::<S_NPC_STATUS>().await;
    assert_eq!(
        (status.GameId, status.HpLevel, status.Status),
        (mob.GameId, 0, 4)
    );
    let show_hp = client.receive::<S_SHOW_HP>().await;
    assert_eq!((show_hp.GameId, show_hp.CurHp), (mob.GameId, 0));
    let death = client.receive::<S_DESPAWN_NPC>().await;
    assert_eq!((death.GameId, death.Type), (mob.GameId, 5));
    let exp = client.receive::<S_PLAYER_CHANGE_EXP>().await;
    assert_eq!(exp.GainedTotalExp, 120);

    // Kill quest 3001 updated.
    client.expect(opcode::S_CLEAR_QUEST_INFO).await;
    client
        .expect(opcode::S_CLEAR_WORLD_QUEST_VILLAGER_INFO)
        .await;
    client.expect(opcode::S_COMPLETED_MISSION_INFO).await;
    let quest_info = client.receive::<S_QUEST_INFO>().await;
    assert_eq!(quest_info.Quests[0].Id, 3001);
    let update = client.receive::<S_UPDATE_QUEST>().await;
    assert_eq!((update.Id, update.Step), (3001, 1));
    assert!(update.StepCompleted && update.Dialogs.is_empty());

    // Loot drop spawned.
    let drop_pkt = client.receive::<S_SPAWN_DROPITEM>().await;
    assert_eq!((drop_pkt.Item, drop_pkt.Amount), (777, 3));

    // Action ends asynchronously after stage duration (150ms) so the client can play the animation.
    client.expect(opcode::S_ACTION_END).await;

    // Immediate recast is rejected by cooldown.
    client.send(cast).await;
    client.expect(opcode::S_CANNOT_START_SKILL).await;

    // Pick up the loot drop.
    client
        .send(C_TRY_LOOT_DROPITEM {
            GameId: drop_pkt.GameId,
        })
        .await;
    let looted = client.receive::<S_LOOT_DROPITEM>().await;
    assert_eq!((looted.DropId, looted.Success), (drop_pkt.GameId, true));
    let drop_gone = client.receive::<S_DESPAWN_DROPITEM>().await;
    assert_eq!(drop_gone.GameId, drop_pkt.GameId);
    assert!(client.receive::<S_CHAT>().await.Message.contains("777"));
    client.expect(opcode::S_INVEN_USERDATA).await;
    let bag = client.receive::<S_ITEMLIST>().await;
    assert_eq!(
        bag.Items
            .iter()
            .map(|i| (i.Id, i.Amount))
            .collect::<Vec<_>>(),
        [(777, 3)]
    );
    client.expect(opcode::S_ITEMLIST).await;
    client.expect(opcode::S_USER_ITEMLEVEL_INFO).await;

    // Wait for mob respawn (350ms).
    let respawned = client.receive::<S_SPAWN_NPC>().await;
    assert_eq!((respawned.GameId, respawned.MaxHp), (mob.GameId, 100));

    // Redirected skill 10201 resolves parent 10200's 5000ms cooldown and plays both animation stages.
    let redirected = C_START_SKILL {
        SkillId: (1u64 << 28) | 10201,
        X: 16260.0,
        Y: 1253.0,
        Z: -4410.0,
        DestX: 16260.0,
        DestY: 1253.0,
        DestZ: -4410.0,
        ..Default::default()
    };
    client.send(redirected.clone()).await;
    let red_cd = client.receive::<S_START_COOLTIME_SKILL>().await;
    assert_eq!(red_cd.SkillId, (1u64 << 28) | 10200);
    assert_eq!(red_cd.Milliseconds, 5000);
    let stage0 = client.receive::<S_ACTION_STAGE>().await;
    assert_eq!(stage0.Stage, 0);
    let stage1 = client.receive::<S_ACTION_STAGE>().await;
    assert_eq!(stage1.Stage, 1);
    let red_end = client.receive::<S_ACTION_END>().await;
    assert_eq!(red_end.ActionId, stage0.ActionId);
    client.send(redirected).await;
    client.expect(opcode::S_CANNOT_START_SKILL).await;

    // A `change` skill without stages plays its connect skill instead of an empty action.
    let change = C_START_SKILL {
        SkillId: (1u64 << 28) | 10300,
        X: 16260.0,
        Y: 1253.0,
        Z: -4410.0,
        DestX: 16260.0,
        DestY: 1253.0,
        DestZ: -4410.0,
        ..Default::default()
    };
    client.send(change.clone()).await;
    let changed = client.receive::<S_ACTION_STAGE>().await;
    assert_eq!(changed.SkillId, (1u64 << 28) | 10310);
    let changed_end = client.receive::<S_ACTION_END>().await;
    assert_eq!(
        (changed_end.SkillId, changed_end.ActionId),
        (changed.SkillId, changed.ActionId)
    );

    // A skill with only a displayed cooldown (`showCoolTime`) still starts and enforces it.
    let dash = C_START_SKILL {
        SkillId: (1u64 << 28) | 10400,
        ..change
    };
    client.send(dash.clone()).await;
    let dash_cd = client.receive::<S_START_COOLTIME_SKILL>().await;
    assert_eq!(
        (dash_cd.SkillId, dash_cd.Milliseconds),
        (dash.SkillId, 3000)
    );
    client.expect(opcode::S_ACTION_STAGE).await;
    client.expect(opcode::S_ACTION_END).await;
    client.send(dash).await;
    client.expect(opcode::S_CANNOT_START_SKILL).await;

    drop(client);
    server.await.unwrap();

    let store = Store::open(&path).unwrap();
    let items = store.items(1, Container::Inventory).unwrap();
    assert_eq!(items.len(), 1);
    assert_eq!((items[0].template, items[0].amount), (777, 3));
    let journal = store.quest_journal(1).unwrap();
    assert_eq!((journal[0].id, journal[0].step), (3001, 0));
}

#[tokio::test]
async fn aggressive_npc_kills_player_and_revive_restores_vitals() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = test_store(&path);
    let rules_path = temp.path().join("gameplay.json");
    std::fs::write(
        &rules_path,
        r#"{"Npcs":[{
            "Npc": {"HuntingZoneId": 9, "TemplateId": 502},
            "Name": "Fierce Wolf",
            "Level": 5,
            "MaxHp": 5000,
            "Behavior": {
                "Aggressive": true,
                "AggroRadius": 300.0,
                "AlertRadius": 350.0,
                "AttackRange": 250.0,
                "AttackDamage": 99999,
                "AttackCooldownMs": 500
            },
            "Spawns": [{"ZoneId": 5, "X": 16280.0, "Y": 1253.0, "Z": -4410.0}]
        }]}"#,
    )
    .unwrap();
    std::fs::write(
        temp.path().join("npc_skills.json"),
        r#"[{"HuntingZoneId": 9, "TemplateId": 502, "Skills": [{"SkillId": 1106, "DurationMs": 1400, "AttackRange": 250.0}]}]"#,
    )
    .unwrap();
    let mut catalog = RuntimeCatalog::from_cache(temp.path()).unwrap();
    catalog.load_gameplay_rules(&rules_path).unwrap();
    let (address, server) = host_test_world(db, Arc::new(catalog), None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;

    let wolf = client.receive::<S_SPAWN_NPC>().await;
    assert!(wolf.Aggressive);

    // The first tick that spots the player turns the wolf toward it in the caution state (the
    // `!` marker), even though the player already stands inside its aggro radius.
    let turn = client.receive::<S_NPC_LOCATION>().await;
    assert_eq!(turn.GameId, wolf.GameId);
    let caution = client.receive::<S_NPC_STATUS>().await;
    assert_eq!(
        (caution.GameId, caution.Target != 0, caution.Status),
        (wolf.GameId, true, 1)
    );
    let event = client.receive::<S_NPC_AI_EVENT>().await;
    assert_eq!((event.GameId, event.Event), (wolf.GameId, 4));

    // A later tick enters the combat state, marks aggro, attacks, and kills the player.
    let combat = client.receive::<S_NPC_STATUS>().await;
    assert_eq!(
        (combat.GameId, combat.Target != 0, combat.Status),
        (wolf.GameId, true, 2)
    );
    let aggro = client.receive::<S_NPC_TARGET_USER>().await;
    assert_eq!((aggro.Target, aggro.Status), (wolf.GameId, 1));
    let mob_stage = client.receive::<S_ACTION_STAGE>().await;
    assert_eq!(mob_stage.SkillId & 0xFFFF, 1106);
    assert_eq!(mob_stage.Speed, 1.0);
    let hit = client.receive::<S_EACH_SKILL_RESULT>().await;
    assert_eq!((hit.Source, hit.Target), (wolf.GameId, online::game_id(1)));
    let hp = client.receive::<S_CREATURE_CHANGE_HP>().await;
    assert_eq!((hp.Target, hp.CurHp), (online::game_id(1), 0));
    let dead = client.receive::<S_CREATURE_LIFE>().await;
    assert!(!dead.Alive);
    client.expect(opcode::S_SHOW_REVIVE_UI).await;
    let clear = client.receive::<S_NPC_TARGET_USER>().await;
    assert_eq!((clear.Target, clear.Status), (wolf.GameId, 0));
    client.expect(opcode::S_ACTION_END).await;

    client.send(C_CANCEL_REVIVE {}).await;
    let panel = client.receive::<S_SHOW_DEAD_UI>().await;
    assert!(!panel.AlternateRevive);

    // Revival restores `Revival@recoveryRateHp` of maximum HP and full MP.
    client.send(C_REVIVE_NOW { Type: 0, Id: 0 }).await;
    let revived_hp = client.receive::<S_CREATURE_CHANGE_HP>().await;
    let expected = (revived_hp.MaxHp as f64 * tera_assets::constant("revival_hp_rate"))
        .round_ties_even() as i64;
    assert_eq!(revived_hp.CurHp, expected);
    client.expect(opcode::S_PLAYER_CHANGE_MP).await;
    let alive = client.receive::<S_CREATURE_LIFE>().await;
    assert!(alive.Alive);
    assert!(!alive.RelativePosition && !alive.RevivedByItem && !alive.RevivedByPassive);
    let stats = client.receive::<S_PLAYER_STAT_UPDATE>().await;
    assert_eq!(stats.Hp, expected);

    drop(client);
    server.await.unwrap();

    let store = Store::open(&path).unwrap();
    let progression = store.progression(1).unwrap().unwrap();
    assert_eq!(progression.hp, expected);
}

#[tokio::test]
async fn skill_learning_mounts_and_timed_abnormalities_work_over_encrypted_transport() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = test_store(&path);
    db.lock()
        .unwrap()
        .accept_quest(
            1,
            QuestStart {
                id: 4015,
                step: 1,
                target_count: 1,
            },
        )
        .unwrap();
    std::fs::write(
        temp.path().join("quests.json"),
        r#"[{"QuestId":4015,"IsMission":false,"Tasks":[
            {"Id":1,"Kind":15,"Objectives":[{"SkillId":220100,"RequiredCount":1}]}
        ]}]"#,
    )
    .unwrap();
    std::fs::write(
        temp.path().join("abnormalities.json"),
        r#"[{"Id":98270001,"DurationMs":300,
             "TooltipValues":[{"EffectType":3,"Value":1.125},{"EffectType":4,"Value":25.0}]}]"#,
    )
    .unwrap();
    let catalog = Arc::new(RuntimeCatalog::from_cache(temp.path()).unwrap());
    let (address, server) = host_test_world(db, catalog, None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;

    // Learn a new skill and verify S_SKILL_LEARN_RESULT + updated S_SKILL_LIST.
    client
        .send(C_SKILL_LEARN_REQUEST {
            Id: 220100,
            Active: true,
            ..Default::default()
        })
        .await;
    let learned = client.receive::<S_SKILL_LEARN_RESULT>().await;
    assert!(learned.Success && learned.NewSkill == 220100);
    let skill_list = client.receive::<S_SKILL_LIST>().await;
    assert!(skill_list.Skills.iter().any(|s| s.Id == 220100));
    client.expect(opcode::S_CLEAR_QUEST_INFO).await;
    client
        .expect(opcode::S_CLEAR_WORLD_QUEST_VILLAGER_INFO)
        .await;
    client.expect(opcode::S_COMPLETED_MISSION_INFO).await;
    client.expect(opcode::S_QUEST_INFO).await;
    client.expect(opcode::S_UPDATE_QUEST).await;

    // Mount via !mount, then verify auto-dismount on skill cast.
    client
        .send(C_CHAT {
            Message: "!mount 214".into(),
            Channel: 0,
        })
        .await;
    let mounted = client.receive::<S_MOUNT_VEHICLE>().await;
    assert_eq!((mounted.GameId, mounted.Id), (online::game_id(1), 214));
    client.expect(opcode::S_CHAT).await;
    client
        .send(C_START_SKILL {
            SkillId: (1u64 << 28) | 10100,
            X: 16260.0,
            Y: 1253.0,
            Z: -4410.0,
            DestX: 16260.0,
            DestY: 1253.0,
            DestZ: -4410.0,
            ..Default::default()
        })
        .await;
    assert_eq!(
        client.receive::<S_UNMOUNT_VEHICLE>().await.GameId,
        online::game_id(1)
    );
    client.expect(opcode::S_USER_STATUS).await;
    client.expect(opcode::S_ACTION_STAGE).await;
    client.expect(opcode::S_ACTION_END).await;

    // Apply abnormality, refresh it, then observe timed expiration.
    client
        .send(C_CHAT {
            Message: "!buff 98270001 300".into(),
            Channel: 0,
        })
        .await;
    let begin = client.receive::<S_ABNORMALITY_BEGIN>().await;
    assert_eq!((begin.Id, begin.Duration), (98270001, 300));
    client.expect(opcode::S_CHAT).await;
    let tooltip_request = C_REQUEST_ABNORMALITY_TOOLTIP_VALUE {
        Target: online::game_id(1),
        Id: begin.Id,
    };
    client.send(tooltip_request.clone()).await;
    let tooltip = client.receive::<S_ABNORMALITY_TOOLTIP_VALUE>().await;
    assert_eq!(
        (tooltip.Target, tooltip.Id),
        (tooltip_request.Target, begin.Id)
    );
    assert_eq!(
        tooltip
            .Values
            .iter()
            .map(|value| (value.Type, value.Value))
            .collect::<Vec<_>>(),
        [(3, 1.125), (4, 25.0)]
    );
    client
        .send(C_CHAT {
            Message: "!buff 98270001 300".into(),
            Channel: 0,
        })
        .await;
    let refresh = client.receive::<S_ABNORMALITY_REFRESH>().await;
    assert_eq!(refresh.Id, 98270001);
    client.expect(opcode::S_CHAT).await;
    let ended = client.receive::<S_ABNORMALITY_END>().await;
    assert_eq!((ended.Target, ended.Id), (online::game_id(1), 98270001));
    client.send(tooltip_request).await;
    client
        .write(frame(opcode::C_REQUEST_GAMESTAT_PING, &[]).unwrap())
        .await;
    client.expect(opcode::S_RESPONSE_GAMESTAT_PONG).await;

    drop(client);
    server.await.unwrap();

    let store = Store::open(&path).unwrap();
    assert!(store.learned_skills(1).unwrap().contains(&220100));
    assert_eq!(store.quest_journal(1).unwrap()[0].terminal_task, Some(1));
}

#[tokio::test]
async fn crests_parcels_web_shop_and_unstuck_persist_and_roundtrip() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = empty_inventory_fixture(&path);
    let parcel_id = db
        .lock()
        .unwrap()
        .create_parcel(1, "GM", "Welcome", "Starter gift", 500, 777, 2)
        .unwrap();

    let (address, server) = host_test_world(db, Arc::default(), None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;

    // 1. Glyphs / Crests: apply, replace list, disapply all.
    client
        .send(C_CREST_APPLY {
            Id: 25001,
            Enable: true,
        })
        .await;
    let applied = client.receive::<S_CREST_APPLY>().await;
    assert_eq!((applied.Id, applied.Enable), (25001, true));
    let info = client.receive::<S_CREST_INFO>().await;
    assert_eq!(info.Crests.len(), 1);
    assert_eq!(info.Crests[0].Id, 25001);

    client
        .send(C_CREST_APPLY_LIST {
            Glyphs: vec![CrestApplyEntry { Id: 25002 }, CrestApplyEntry { Id: 25003 }],
            UseResetItem: false,
        })
        .await;
    let replaced = client.receive::<S_CREST_INFO>().await;
    assert_eq!(
        replaced.Crests.iter().map(|c| c.Id).collect::<Vec<_>>(),
        [25002, 25003]
    );

    // 2. Native Mail / Parcel UI: list, open, claim money + item, delete.
    client.send(C_LIST_PARCEL::default()).await;
    let list = client.receive::<S_LIST_PARCEL>().await;
    assert_eq!(list.TotalCount, 1);
    assert_eq!(
        (list.Messages[0].Id, list.Messages[0].Money),
        (parcel_id, 500)
    );

    client.send(C_SHOW_PARCEL_MESSAGE { Id: parcel_id }).await;
    let msg = client.receive::<S_SHOW_PARCEL_MESSAGE>().await;
    assert_eq!(
        (msg.Id, msg.Title.as_str(), msg.Items[0].Id),
        (parcel_id, "Welcome", 777)
    );

    client
        .send(C_RECV_PARCEL {
            Id: parcel_id,
            ..Default::default()
        })
        .await;
    let recvd = client.receive::<S_RECV_PARCEL>().await;
    assert!(recvd.Success && recvd.Id == parcel_id);
    client.expect(opcode::S_INVEN_USERDATA).await;
    let bag = client.receive::<S_ITEMLIST>().await;
    assert_eq!((bag.Items[0].Id, bag.Items[0].Amount), (777, 2));
    client.expect(opcode::S_ITEMLIST).await;
    client.expect(opcode::S_USER_ITEMLEVEL_INFO).await;

    client
        .send(C_DELETE_PARCEL {
            Ids: vec![ParcelIdEntry { Id: parcel_id }],
        })
        .await;
    let deleted = client.receive::<S_DELETE_PARCEL>().await;
    assert_eq!(deleted.Ids.len(), 1);
    assert_eq!(deleted.Ids[0].Id, parcel_id);

    // 3. Web shop link + Unstuck.
    client
        .write(frame(opcode::C_SHOW_AWESOMIUMWEB_SHOP, &[]).unwrap())
        .await;
    let shop = client.receive::<S_SHOW_AWESOMIUMWEB_SHOP>().await;
    assert!(shop.Link.contains("/shop?player=Alice"));

    client.send(C_TELEPORT_TO_VILLAGE::default()).await;
    let topo = client.receive::<S_LOAD_TOPO>().await;
    assert_eq!(topo.Zone, 5);

    drop(client);
    server.await.unwrap();

    let store = Store::open(&path).unwrap();
    assert_eq!(store.active_crests(1).unwrap(), [25002, 25003]);
    assert!(store.list_parcels(1).unwrap().is_empty());
    assert_eq!(store.money(1).unwrap(), 100_500);
}

#[tokio::test]
async fn ambient_critters_world_npc_dialogs_held_skills_and_logout_ui_settings_work() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = test_store(&path);

    // 1 villager NPC (599:121) from spawns.tsv + 1 ambient critter (599:700) from ambient_npcs.json.
    std::fs::write(
        temp.path().join("npcs.tsv"),
        "huntingZoneId\ttemplateId\tshapeId\tlevel\tmaxHp\tscale\tvillager\tname\n\
         599\t121\t100\t1\t5000\t1.0\t1\tGuide\n\
         599\t700\t200\t1\t100\t1.0\t0\tMole\n",
    )
    .unwrap();
    std::fs::write(
        temp.path().join("spawns.tsv"),
        "continent_id\thunting_zone_id\ttemplate_id\tx\ty\tz\n\
         5\t599\t121\t16290.0\t1253.0\t-4410.0\n",
    )
    .unwrap();
    std::fs::write(
        temp.path().join("ambient_npcs.json"),
        r#"[{"Spawn":{"ContinentId":5,"HuntingZoneId":599,"TemplateId":700,"X":16310.0,"Y":1253.0,"Z":-4410.0},"Heading":0,"PatrolPoints":[]}]"#,
    )
    .unwrap();
    std::fs::write(
        temp.path().join("quests.json"),
        r#"[{
            "QuestId": 4001,
            "IsMission": true,
            "Title": "Meet Guide",
            "StartNpc": {"HuntingZoneId": 599, "TemplateId": 121},
            "Tasks": [{"Id": 1, "Kind": 1, "Objectives": [{"Targets": [{"HuntingZoneId": 599, "TemplateId": 121}], "RequiredCount": 1}]}]
        }]"#,
    )
    .unwrap();
    std::fs::write(
        temp.path().join("player_skills.json"),
        r#"[{
            "TemplateId": 10101,
            "SkillId": 20100,
            "AttackRange": 250.0,
            "AttackAngle": 360.0,
            "HitOnRelease": true,
            "StageDurationsMs": [200]
        }]"#,
    )
    .unwrap();

    let catalog = Arc::new(RuntimeCatalog::from_cache(temp.path()).unwrap());
    let (address, server) = host_test_world(db, catalog, None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;

    // Both the spawns.tsv villager (with quest marker) and the ambient_npcs.json critter spawn.
    let mut guide_id = 0u64;
    let mut mole_id = 0u64;
    let mut saw_villager_marker = false;
    let mut saw_world_marker = false;
    for _ in 0..4 {
        let packet = tokio::time::timeout(
            Duration::from_secs(2),
            read_frame(&mut client.stream, &mut client.crypto.inbound),
        )
        .await
        .unwrap()
        .unwrap();
        match field_u16(&packet, 2).unwrap() {
            opcode::S_SPAWN_NPC => {
                let npc = S_SPAWN_NPC::decode(&packet).unwrap();
                if npc.TemplateId == 121 {
                    guide_id = npc.GameId;
                    assert_eq!(npc.QuestInfo, 13); // AVAILABLE_MISSION_MARKER
                } else if npc.TemplateId == 700 {
                    mole_id = npc.GameId;
                }
            }
            opcode::S_QUEST_VILLAGER_INFO => saw_villager_marker = true,
            opcode::S_WORLD_QUEST_VILLAGER_INFO => saw_world_marker = true,
            other => panic!("unexpected packet {other}"),
        }
    }
    assert!(guide_id != 0 && mole_id != 0 && saw_villager_marker && saw_world_marker);

    // Contacting the real spawns.tsv villager opens S_DIALOG with quest 4001 offered.
    client.send(C_NPC_CONTACT { GameId: guide_id }).await;
    let dialog = client.receive::<S_DIALOG>().await;
    assert_eq!(dialog.GameId, guide_id);
    assert!(dialog.Buttons.iter().any(|b| b.Text.contains("Meet Guide")));

    // Held skill (C_PRESS_SKILL Press=true -> hold 300ms > 200ms stage -> Press=false resolves hit & ends).
    client
        .send(C_PRESS_SKILL {
            SkillId: (1u64 << 28) | 20100,
            Press: true,
            X: 16260.0,
            Y: 1253.0,
            Z: -4410.0,
            Heading: 0,
        })
        .await;
    client.expect(opcode::S_USER_STATUS).await;
    client.expect(opcode::S_ACTION_STAGE).await;
    tokio::time::sleep(Duration::from_millis(300)).await;
    client
        .send(C_PRESS_SKILL {
            SkillId: (1u64 << 28) | 20100,
            Press: false,
            X: 16260.0,
            Y: 1253.0,
            Z: -4410.0,
            Heading: 0,
        })
        .await;
    let hit = client.receive::<S_EACH_SKILL_RESULT>().await;
    assert_eq!(hit.Target, mole_id);
    client.expect(opcode::S_CREATURE_CHANGE_HP).await;
    client.expect(opcode::S_NPC_STATUS).await;
    let mole_hp = client.receive::<S_SHOW_HP>().await;
    assert_eq!(
        (mole_hp.GameId, mole_hp.CurHp, mole_hp.Enemy),
        (mole_id, 0, true)
    );
    client.expect(opcode::S_DESPAWN_NPC).await;
    client.expect(opcode::S_PLAYER_CHANGE_EXP).await;
    client.expect(opcode::S_SPAWN_DROPITEM).await;
    client.expect(opcode::S_ACTION_END).await;

    // Return to lobby, then send C_SAVE_CLIENT_USER_SETTING (as GF client does on logout).
    client
        .write(frame(opcode::C_RETURN_TO_LOBBY, &[]).unwrap())
        .await;
    client.expect(opcode::S_PREPARE_RETURN_TO_LOBBY).await;
    client.expect(opcode::S_RETURN_TO_LOBBY).await;
    client
        .send(C_SAVE_CLIENT_USER_SETTING {
            Data: vec![1, 2, 3, 4, 5],
        })
        .await;
    client
        .write(frame(opcode::C_REQUEST_GAMESTAT_PING, &[]).unwrap())
        .await;
    client.expect(opcode::S_RESPONSE_GAMESTAT_PONG).await;
    drop(client);
    server.await.unwrap();

    let store = Store::open(&path).unwrap();
    assert_eq!(
        store
            .client_settings(tera_database::SettingsOwner::Character(1))
            .unwrap(),
        Some(vec![1, 2, 3, 4, 5])
    );
}

#[tokio::test]
async fn world_content_phases_filter_npcs_and_quest_collections_spawn_sticky_grass() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = test_store(&path);
    // Character 1 is on quest 59902 step 6 (Gather Sticky Grass #402).
    db.lock()
        .unwrap()
        .accept_quest(
            1,
            QuestStart {
                id: 59902,
                step: 6,
                target_count: 1,
            },
        )
        .unwrap();

    std::fs::write(
        temp.path().join("npcs.tsv"),
        "huntingZoneId\ttemplateId\tshapeId\tlevel\tmaxHp\tscale\tvillager\tname\n\
         599\t122\t400020\t1\t5000\t1.0\t1\tAnyaCrying\n\
         599\t116\t400020\t1\t5000\t1.0\t1\tAnyaAfterDoll\n\
         599\t201\t905721\t1\t5000\t1.0\t1\tTornZoZo\n",
    )
    .unwrap();
    std::fs::write(
        temp.path().join("spawns.tsv"),
        "continent_id\thunting_zone_id\ttemplate_id\tx\ty\tz\n\
         5\t599\t122\t16280.0\t1253.0\t-4410.0\n\
         5\t599\t116\t16290.0\t1253.0\t-4410.0\n\
         5\t599\t201\t16300.0\t1253.0\t-4410.0\n",
    )
    .unwrap();
    std::fs::write(
        temp.path().join("quests.json"),
        r#"[{
            "QuestId": 59902,
            "IsMission": true,
            "Tasks": [
                {"Id": 6, "NextId": 7, "Kind": 5, "Objectives": [{"CollectionId": 402, "RequiredCount": 1}]},
                {"Id": 7, "Kind": 1, "Objectives": [{"Targets": [{"HuntingZoneId": 599, "TemplateId": 122}], "RequiredCount": 1}]}
            ]
        }]"#,
    )
    .unwrap();
    std::fs::write(
        temp.path().join("quest_collections.json"),
        r#"[{"TemplateId": 402, "Locations": [{"ZoneId": 5, "X": 16310.0, "Y": 1253.0, "Z": -4410.0}]}]"#,
    )
    .unwrap();
    let world_content = temp.path().join("world_content.json");
    std::fs::write(
        &world_content,
        r#"{
            "npcPhases": [
                {"npc": {"huntingZoneId": 599, "templateId": 116}, "shapeId": 400020, "appear": {"questId": 59902, "taskId": 8}, "hide": {"questId": 59902, "taskId": 10}},
                {"npc": {"huntingZoneId": 599, "templateId": 122}, "shapeId": 400020, "hide": {"questId": 59902, "taskId": 8}},
                {"npc": {"huntingZoneId": 599, "templateId": 201}, "shapeId": 905721, "appear": {"questId": 59902, "taskId": 4}, "hide": {"questId": 59902, "taskId": 4}, "hideAfterTask": true}
            ]
        }"#,
    )
    .unwrap();

    let mut catalog = RuntimeCatalog::from_cache(temp.path()).unwrap();
    catalog.load_world_content(&world_content).unwrap();
    let (address, server) = host_test_world(db, Arc::new(catalog), None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;

    // Sticky Grass (402) spawns from quest_collections.json!
    let col = client.receive::<S_SPAWN_COLLECTION>().await;
    assert_eq!(col.TemplateId, 402);

    // Only AnyaCrying (122) spawns; AnyaAfterDoll (116, task 8+) and TornZoZo (201, hidden after task 4) are filtered out!
    let npc = client.receive::<S_SPAWN_NPC>().await;
    assert_eq!(npc.TemplateId, 122);

    // Confirm no extra NPCs spawned by pinging.
    client
        .write(frame(opcode::C_REQUEST_GAMESTAT_PING, &[]).unwrap())
        .await;
    client.expect(opcode::S_RESPONSE_GAMESTAT_PONG).await;

    drop(client);
    server.await.unwrap();
}

#[tokio::test]
async fn needle_and_thread_use_item_repairs_doll_and_swaps_phased_anya() {
    verify_needle_and_thread(false).await;
    verify_needle_and_thread(true).await;
}

async fn verify_needle_and_thread(native_contract: bool) {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = test_store(&path);
    {
        let mut store = db.lock().unwrap();
        store
            .accept_quest(
                1,
                QuestStart {
                    id: 59902,
                    step: 7,
                    target_count: 1,
                },
            )
            .unwrap();
    }
    {
        let conn = rusqlite::Connection::open(&path).unwrap();
        conn.execute_batch(
            "INSERT INTO inventory_items (db_id, character_id, item_id, container, slot, amount)
             VALUES (101, 1, 81251, 0, 0, 1), (102, 1, 81255, 0, 1, 1), (103, 1, 81252, 0, 2, 1);",
        )
        .unwrap();
    }
    std::fs::write(
        temp.path().join("npcs.tsv"),
        "huntingZoneId\ttemplateId\tshapeId\tlevel\tmaxHp\tscale\tvillager\tname\n\
         599\t122\t400020\t1\t5000\t1.0\t1\tAnyaCrying\n\
         599\t116\t400020\t1\t5000\t1.0\t1\tAnyaAfterDoll\n",
    )
    .unwrap();
    std::fs::write(
        temp.path().join("spawns.tsv"),
        "continent_id\thunting_zone_id\ttemplate_id\tx\ty\tz\n\
         5\t599\t122\t16280.0\t1253.0\t-4410.0\n\
         5\t599\t116\t16290.0\t1253.0\t-4410.0\n",
    )
    .unwrap();
    std::fs::write(
        temp.path().join("quests.json"),
        r#"[{
            "QuestId": 59902,
            "IsMission": true,
            "Tasks": [
                {
                    "Id": 7,
                    "NextId": 8,
                    "Kind": 6,
                    "ItemUseDurationMs": 250,
                    "ItemUseSocial": 37,
                    "Objectives": [{"ItemId": 81252, "RequiredCount": 1}],
                    "ConsumedItems": [{"ItemId": 81251, "Amount": 1}, {"ItemId": 81255, "Amount": 1}],
                    "GrantedItems": [{"ItemId": 81253, "Amount": 1}]
                },
                {
                    "Id": 8,
                    "Kind": 7,
                    "Objectives": [{"Targets": [{"HuntingZoneId": 599, "TemplateId": 116}], "ItemId": 81253, "RequiredCount": 1}]
                }
            ]
        }]"#,
    )
    .unwrap();
    let world_content = temp.path().join("world_content.json");
    std::fs::write(
        &world_content,
        r#"{
            "npcPhases": [
                {"npc": {"huntingZoneId": 599, "templateId": 116}, "shapeId": 400020, "appear": {"questId": 59902, "taskId": 8}, "hide": {"questId": 59902, "taskId": 10}},
                {"npc": {"huntingZoneId": 599, "templateId": 122}, "shapeId": 400020, "hide": {"questId": 59902, "taskId": 8}}
            ]
        }"#,
    )
    .unwrap();

    std::fs::write(
        temp.path().join("item_metadata.json"),
        r#"{"equipment":{},"categories":{},"cooldowns":{},"mix_timing":{"81252":{"duration_ms":5000,"social":37}}}"#,
    )
    .unwrap();
    let mut catalog = RuntimeCatalog::from_cache(temp.path()).unwrap();
    catalog.load_world_content(&world_content).unwrap();
    let (address, server) = host_test_world(db, Arc::new(catalog), None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;

    // Initially only AnyaCrying (122) is visible.
    let crying = client.receive::<S_SPAWN_NPC>().await;
    assert_eq!(crying.TemplateId, 122);

    client
        .send(C_USE_ITEM {
            OwnerId: online::game_id(1),
            DbId: 99_999,
            ItemId: 81252,
            ..Default::default()
        })
        .await;
    client
        .write(frame(opcode::C_REQUEST_GAMESTAT_PING, &[]).unwrap())
        .await;
    client.expect(opcode::S_RESPONSE_GAMESTAT_PONG).await;

    // Use Needle and Thread (81252) -> advances 59902 to step 8, grants Patched Zo-Zo (81253),
    // despawns AnyaCrying (122), and spawns AnyaAfterDoll (116) with active quest marker!
    let contract = if native_contract {
        client
            .send(C_MERGE_ITEM {
                FirstItem: 103,
                SecondItem: 101,
            })
            .await;
        let contract = client.receive::<S_REQUEST_CONTRACT>().await;
        assert_eq!(contract.Type, 33);
        Some(contract.Id)
    } else {
        client
            .send(C_USE_ITEM {
                OwnerId: online::game_id(1),
                ItemId: 81252,
                ..Default::default()
            })
            .await;
        assert_eq!(client.receive::<S_START_PRODUCE>().await.DurationMs, 250);
        None
    };
    assert_eq!(client.receive::<S_SOCIAL>().await.Animation, 37);
    client
        .write(frame(opcode::C_REQUEST_GAMESTAT_PING, &[]).unwrap())
        .await;
    client.expect(opcode::S_RESPONSE_GAMESTAT_PONG).await;
    assert_eq!(
        Store::open(&path).unwrap().quest_journal(1).unwrap()[0].step,
        7
    );
    if let Some(id) = contract {
        client
            .send(C_MERGE_ITEM_EXECUTE { ContractId: id + 1 })
            .await;
        tokio::time::sleep(Duration::from_millis(300)).await;
        client
            .write(frame(opcode::C_REQUEST_GAMESTAT_PING, &[]).unwrap())
            .await;
        client.expect(opcode::S_RESPONSE_GAMESTAT_PONG).await;
        client.send(C_MERGE_ITEM_EXECUTE { ContractId: id }).await;
        let result = client.receive::<S_MERGE_ITEM_EXECUTE_RESULT>().await;
        assert_eq!((result.ContractId, result.Success), (id, true));
        assert_eq!(client.receive::<S_CANCEL_CONTRACT>().await.Id, id);
    } else {
        assert!(client.receive::<S_END_PRODUCE>().await.Success);
    }
    client.expect(opcode::S_SOCIAL_CANCEL).await;
    client.expect(opcode::S_CLEAR_QUEST_INFO).await;
    client
        .expect(opcode::S_CLEAR_WORLD_QUEST_VILLAGER_INFO)
        .await;
    client.expect(opcode::S_COMPLETED_MISSION_INFO).await;
    let journal = client.receive::<S_QUEST_INFO>().await;
    assert_eq!((journal.Quests[0].Id, journal.Quests[0].Step), (59902, 8));
    client.expect(opcode::S_INVEN_USERDATA).await;
    let bag = client.receive::<S_ITEMLIST>().await;
    assert!(bag.Items.iter().any(|i| i.Id == 81253));
    assert!(!bag.Items.iter().any(|i| i.Id == 81251 || i.Id == 81255));
    client.expect(opcode::S_ITEMLIST).await;
    client.expect(opcode::S_USER_ITEMLEVEL_INFO).await;
    let despawned = client.receive::<S_DESPAWN_NPC>().await;
    assert_eq!(despawned.GameId, crying.GameId);
    let after_doll = client.receive::<S_SPAWN_NPC>().await;
    assert_eq!((after_doll.TemplateId, after_doll.QuestInfo), (116, 11));

    drop(client);
    server.await.unwrap();
}

#[tokio::test]
async fn repaired_doll_deduplicates_routes_to_work_object_teleport_and_charge_skill_chains_release()
{
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = test_store(&path);
    db.lock()
        .unwrap()
        .accept_quest(
            1,
            QuestStart {
                id: 59902,
                step: 9,
                target_count: 1,
            },
        )
        .unwrap();

    std::fs::write(
        temp.path().join("npcs.tsv"),
        "huntingZoneId\ttemplateId\tshapeId\tlevel\tmaxHp\tscale\tvillager\tname\n\
         599\t202\t905720\t1\t5000\t1.0\t1\tRepairedZoZo\n",
    )
    .unwrap();
    std::fs::write(
        temp.path().join("ambient_npcs.json"),
        r#"[{"Spawn":{"ContinentId":5,"HuntingZoneId":599,"TemplateId":202,"X":16290.0,"Y":1253.0,"Z":-4410.0},"Heading":0,"PatrolPoints":[]}]"#,
    )
    .unwrap();
    std::fs::write(
        temp.path().join("quests.json"),
        r#"[{
            "QuestId": 59902,
            "IsMission": true,
            "AutoComplete": true,
            "Tasks": [{"Id": 9, "Kind": 3, "Objectives": [{"WorkObjectId": 81813, "RequiredCount": 1}]}]
        }]"#,
    )
    .unwrap();
    std::fs::write(
        temp.path().join("work_objects.json"),
        r#"[{"TemplateId": 81813, "QuestId": 59902, "FirstTask": 9, "LastTask": 9, "PrepareMs": 120, "Locations": [{"ZoneId": 5, "X": 16290.0, "Y": 1253.0, "Z": -4410.0}]}]"#,
    )
    .unwrap();
    std::fs::write(
        temp.path().join("player_skills.json"),
        r#"[
            {"TemplateId": 10101, "SkillId": 30100, "HitOnRelease": true},
            {"TemplateId": 10101, "SkillId": 30110, "IsNonDamaging": true, "StageDurationsMs": [150]}
        ]"#,
    )
    .unwrap();
    let world_content = temp.path().join("world_content.json");
    std::fs::write(
        &world_content,
        r#"{
            "npcPlacements": [
                {"continentId": 5, "huntingZoneId": 599, "templateId": 202, "x": 16288.0, "y": 1253.0, "z": -4410.0}
            ],
            "workVisuals": [
                {"templateId": 81813, "npc": {"huntingZoneId": 599, "templateId": 202}}
            ],
            "workEffects": [
                {"templateId": 81813, "questId": 59902, "firstTask": 9, "lastTask": 9, "teleportId": 5990200, "departureScriptId": 5990001}
            ],
            "teleports": [
                {"id": 5990200, "zoneId": 9827, "destination": {"zoneId": 9827, "x": -12142, "y": -27790, "z": -4393}}
            ]
        }"#,
    )
    .unwrap();

    let mut catalog = RuntimeCatalog::from_cache(temp.path()).unwrap();
    catalog.load_world_content(&world_content).unwrap();
    let (address, server) = host_test_world(db, Arc::new(catalog), None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;

    // Only ONE 599:202 doll spawns (deduplicated against ambient_npcs.json), plus work object 81813.
    let doll = client.receive::<S_SPAWN_NPC>().await;
    assert_eq!(doll.TemplateId, 202);
    let work = client.receive::<S_SPAWN_WORKOBJECT>().await;
    assert_eq!(work.TemplateId, 81813);
    client.expect(opcode::S_SET_WORKOBJECT).await;

    // Charge skill 30100 press -> release chains into 30110!
    client
        .send(C_PRESS_SKILL {
            SkillId: (1u64 << 28) | 30100,
            Press: true,
            X: 16260.0,
            Y: 1253.0,
            Z: -4410.0,
            Heading: 0,
        })
        .await;
    client.expect(opcode::S_USER_STATUS).await;
    let charge_stage = client.receive::<S_ACTION_STAGE>().await;
    assert_eq!(charge_stage.SkillId, (1u64 << 28) | 30100);
    client
        .send(C_PRESS_SKILL {
            SkillId: (1u64 << 28) | 30100,
            Press: false,
            X: 16260.0,
            Y: 1253.0,
            Z: -4410.0,
            Heading: 0,
        })
        .await;
    let cancel_charge = client.receive::<S_ACTION_END>().await;
    assert_eq!(
        (cancel_charge.SkillId, cancel_charge.Type),
        ((1u64 << 28) | 30100, 4)
    );
    let release_stage = client.receive::<S_ACTION_STAGE>().await;
    assert_eq!(release_stage.SkillId, (1u64 << 28) | 30110);
    let release_end = client.receive::<S_ACTION_END>().await;
    assert_eq!(release_end.SkillId, (1u64 << 28) | 30110);

    // Contacting the visual doll NPC (599:202) triggers work object 81813 -> departure script -> Shadetree 9827!
    client
        .send(C_NPC_CONTACT {
            GameId: doll.GameId,
        })
        .await;
    client.expect(opcode::S_SET_WORKOBJECT).await;
    let prep = client.receive::<S_PREPARE_WORKOBJECT>().await;
    assert_eq!(prep.WorkObject, work.GameId);
    client.expect(opcode::S_PREPARE_DONE_WORKOBJECT).await;
    client.expect(opcode::S_CLEAR_QUEST_INFO).await;
    client
        .expect(opcode::S_CLEAR_WORLD_QUEST_VILLAGER_INFO)
        .await;
    client.expect(opcode::S_COMPLETED_MISSION_INFO).await;
    client.expect(opcode::S_QUEST_INFO).await;
    let depart = client.receive::<S_START_ACTION_SCRIPT>().await;
    assert_eq!(depart.ScriptId, 5990001);
    let topo = client.receive::<S_LOAD_TOPO>().await;
    assert_eq!(topo.Zone, 9827);

    drop(client);
    server.await.unwrap();
}

#[tokio::test]
async fn npc_perception_turns_to_watch_axe_block_deals_no_damage_and_melee_hits_once() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = test_store(&path);

    std::fs::write(
        temp.path().join("npcs.tsv"),
        "huntingZoneId\ttemplateId\tshapeId\tlevel\tmaxHp\tscale\tvillager\tname\n\
         827\t5017\t300930\t2\t5000\t1.0\t0\tGhilliedhu\n",
    )
    .unwrap();
    std::fs::write(
        temp.path().join("spawns.tsv"),
        "continent_id\thunting_zone_id\ttemplate_id\tx\ty\tz\n\
         5\t827\t5017\t16360.0\t1253.0\t-4410.0\n",
    )
    .unwrap();
    std::fs::write(
        temp.path().join("player_skills.json"),
        r#"[
            {
                "TemplateId": 10101,
                "SkillId": 20100,
                "IsNonDamaging": false,
                "HitOnRelease": false,
                "AttackRange": 280.0,
                "AttackAngle": 360.0
            },
            {
                "TemplateId": 10101,
                "SkillId": 10100,
                "AttackRange": 250.0,
                "AttackAngle": 360.0,
                "StageDurationsMs": [240],
                "Impacts": [
                    {"DelayMs": 0, "DamageMultiplier": 1.0},
                    {"DelayMs": 80, "DamageMultiplier": 1.0},
                    {"DelayMs": 140, "DamageMultiplier": 1.0}
                ]
            }
        ]"#,
    )
    .unwrap();
    let world_content = temp.path().join("world_content.json");
    std::fs::write(
        &world_content,
        r#"{
            "npcPerceptions": [
                {"npc": {"huntingZoneId": 827, "templateId": 5017}, "shapeId": 300930, "perception": {"alertRadius": 200, "alertAngle": 360, "viewRadius": 150, "viewAngle": 360, "aggressive": false, "leashRange": 2000}}
            ]
        }"#,
    )
    .unwrap();

    let mut catalog = RuntimeCatalog::from_cache(temp.path()).unwrap();
    catalog.load_world_content(&world_content).unwrap();
    let (address, server) = host_test_world(db, Arc::new(catalog), None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;

    let mob = client.receive::<S_SPAWN_NPC>().await;
    assert_eq!(mob.TemplateId, 5017);

    // Non-aggressive mob with alertRadius=200 turns to watch the player (S_NPC_LOCATION + S_NPC_STATUS Status=1).
    let turn = client.receive::<S_NPC_LOCATION>().await;
    assert_eq!(turn.GameId, mob.GameId);
    let alert = client.receive::<S_NPC_STATUS>().await;
    assert_eq!(
        (alert.GameId, alert.Target, alert.Status),
        (mob.GameId, online::game_id(1), 1)
    );
    let event = client.receive::<S_NPC_AI_EVENT>().await;
    assert_eq!((event.GameId, event.Event), (mob.GameId, 4));

    // Axe Block (C_PRESS_SKILL 20100, hit_on_release=false) deals ZERO damage on press and release.
    client
        .send(C_PRESS_SKILL {
            SkillId: (1u64 << 28) | 20100,
            Press: true,
            X: 16260.0,
            Y: 1253.0,
            Z: -4410.0,
            Heading: 0,
        })
        .await;
    client.expect(opcode::S_USER_STATUS).await;
    client.expect(opcode::S_ACTION_STAGE).await;
    client
        .send(C_PRESS_SKILL {
            SkillId: (1u64 << 28) | 20100,
            Press: false,
            X: 16260.0,
            Y: 1253.0,
            Z: -4410.0,
            Heading: 0,
        })
        .await;
    client.expect(opcode::S_ACTION_END).await;

    // Basic attack 10100 with Impacts [0, 80, 140] skips t=0 and hits mob ONCE (not 3 times!).
    client
        .send(C_START_SKILL {
            SkillId: (1u64 << 28) | 10100,
            X: 16260.0,
            Y: 1253.0,
            Z: -4410.0,
            DestX: 16360.0,
            DestY: 1253.0,
            DestZ: -4410.0,
            Target: mob.GameId,
            ..Default::default()
        })
        .await;
    client.expect(opcode::S_ACTION_STAGE).await;
    let hit = client.receive::<S_EACH_SKILL_RESULT>().await;
    assert_eq!(hit.Target, mob.GameId);
    client.expect(opcode::S_CREATURE_CHANGE_HP).await;
    client.expect(opcode::S_NPC_STATUS).await;
    client.expect(opcode::S_SHOW_HP).await;
    client.expect(opcode::S_NPC_TARGET_USER).await;
    // Wait for player's S_ACTION_END and verify no second hit from the player occurred.
    loop {
        let packet = tokio::time::timeout(
            Duration::from_secs(2),
            read_frame(&mut client.stream, &mut client.crypto.inbound),
        )
        .await
        .unwrap()
        .unwrap();
        match field_u16(&packet, 2).unwrap() {
            opcode::S_EACH_SKILL_RESULT => {
                let r = S_EACH_SKILL_RESULT::decode(&packet).unwrap();
                assert_ne!(r.Source, online::game_id(1), "melee swing hit twice!");
            }
            opcode::S_ACTION_END => {
                let end = S_ACTION_END::decode(&packet).unwrap();
                if end.GameId == online::game_id(1) {
                    break;
                }
            }
            _ => {}
        }
    }

    drop(client);
    server.await.unwrap();
}

/// Reads frames until one of type `P` arrives.
async fn receive_next<P: Packet>(client: &mut TestClient) -> P {
    loop {
        let bytes = tokio::time::timeout(
            Duration::from_secs(3),
            read_frame(&mut client.stream, &mut client.crypto.inbound),
        )
        .await
        .expect("response deadline")
        .unwrap();
        if field_u16(&bytes, 2).unwrap() == P::OPCODE {
            return P::decode(&bytes).unwrap();
        }
    }
}

#[tokio::test]
async fn lock_on_accepts_visible_enemies_once_and_targeted_skills_hit_each_lock() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = test_store(&path);
    std::fs::write(
        temp.path().join("player_skills.json"),
        r#"[{
            "TemplateId": 10101, "SkillId": 10100, "AttackRange": 100.0, "AttackAngle": 360.0,
            "StageDurationsMs": [150]
        }]"#,
    )
    .unwrap();
    let rules_path = temp.path().join("gameplay.json");
    std::fs::write(
        &rules_path,
        r#"{"Npcs":[{
            "Npc": {"HuntingZoneId": 9, "TemplateId": 501},
            "Name": "Distant Slime", "Level": 2, "MaxHp": 100000,
            "Spawns": [{"ZoneId": 5, "X": 17160.0, "Y": 1253.0, "Z": -4410.0}]
        }]}"#,
    )
    .unwrap();
    let mut catalog = RuntimeCatalog::from_cache(temp.path()).unwrap();
    catalog.load_gameplay_rules(&rules_path).unwrap();
    let (address, server) = host_test_world(db, Arc::new(catalog), None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;
    let mob = client.receive::<S_SPAWN_NPC>().await;

    let lock = C_CAN_LOCKON_TARGET {
        Target: mob.GameId,
        Unk: 3,
        SkillId: (1u64 << 28) | 10100,
    };
    client.send(lock.clone()).await;
    let accepted = receive_next::<S_CAN_LOCKON_TARGET>(&mut client).await;
    assert_eq!(
        (
            accepted.Target,
            accepted.Unk,
            accepted.SkillId,
            accepted.Success
        ),
        (mob.GameId, 3, lock.SkillId, true)
    );
    client.send(lock.clone()).await;
    assert!(
        !receive_next::<S_CAN_LOCKON_TARGET>(&mut client)
            .await
            .Success
    );
    client
        .send(C_CAN_LOCKON_TARGET {
            Target: 0xDEAD,
            ..lock.clone()
        })
        .await;
    assert!(
        !receive_next::<S_CAN_LOCKON_TARGET>(&mut client)
            .await
            .Success
    );

    // The mob stands 900 units away, far outside the 100-unit area, yet the locked target is hit.
    client
        .send(C_START_TARGETED_SKILL {
            Targets: vec![TargetedSkillTarget {
                GameId: mob.GameId,
                HitCylinderId: 0,
            }],
            SkillId: lock.SkillId,
            X: 16260.0,
            Y: 1253.0,
            Z: -4410.0,
            DestX: 16260.0,
            DestY: 1253.0,
            DestZ: -4410.0,
            ..Default::default()
        })
        .await;
    let hit = receive_next::<S_EACH_SKILL_RESULT>(&mut client).await;
    assert_eq!(hit.Target, mob.GameId);
    assert!(hit.Value > 0);

    drop(client);
    server.await.unwrap();
}

#[tokio::test]
async fn connected_skills_follow_category_and_abnormality_rules() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = empty_inventory_fixture(&path);
    // 11200 opens a category chain into 11230. 12100 shows its follow-up 12130 only while the
    // opener's on-shot abnormality 112 lasts, and 13100 is a change button that becomes 13110.
    std::fs::write(
        temp.path().join("player_skills.json"),
        r#"[
            {"TemplateId":10101,"SkillId":11200,"IsNonDamaging":true,"StageDurationsMs":[1000],"Categories":[110],
             "ConnectionEffect":{"AbnormalityId":113,"DelayMs":0}},
            {"TemplateId":10101,"SkillId":11100,"IsNonDamaging":true,"StageDurationsMs":[1000],"Categories":[999],
             "Connections":[{"SkillId":11230,"RequiredCategories":[110]}]},
            {"TemplateId":10101,"SkillId":11230,"IsNonDamaging":true,"StageDurationsMs":[150]},
            {"TemplateId":10101,"SkillId":12000,"IsNonDamaging":true,"StageDurationsMs":[150],
             "ConnectionEffect":{"AbnormalityId":112,"DelayMs":0}},
            {"TemplateId":10101,"SkillId":12100,"IsNonDamaging":true,"StageDurationsMs":[150],
             "Connections":[{"SkillId":12130,"RequiredAbnormality":112}]},
            {"TemplateId":10101,"SkillId":12130,"IsNonDamaging":true,"StageDurationsMs":[150]},
            {"TemplateId":10101,"SkillId":13100,"RedirectSkillId":13110},
            {"TemplateId":10101,"SkillId":13110,"IsNonDamaging":true,"StageDurationsMs":[150]}
        ]"#,
    )
    .unwrap();
    std::fs::write(
        temp.path().join("abnormalities.json"),
        r#"[{"Id":112,"DurationMs":5000},{"Id":113,"DurationMs":5000}]"#,
    )
    .unwrap();
    let catalog = Arc::new(RuntimeCatalog::from_cache(temp.path()).unwrap());
    let (address, server) = host_test_world(db, catalog, None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;
    let cast = |id| C_START_SKILL {
        SkillId: (1u64 << 28) | id,
        X: 16260.0,
        Y: 1253.0,
        Z: -4410.0,
        DestX: 16260.0,
        DestY: 1253.0,
        DestZ: -4410.0,
        ..Default::default()
    };
    let stage = |id: u32| (1u64 << 28) | u64::from(id);

    // Without a previous category match the button plays itself.
    client.send(cast(11_100)).await;
    assert_eq!(
        receive_next::<S_ACTION_STAGE>(&mut client).await.SkillId,
        stage(11_100)
    );
    client.send(cast(11_200)).await;
    assert_eq!(receive_next::<S_ACTION_END>(&mut client).await.Type, 4);
    assert_eq!(
        receive_next::<S_ACTION_STAGE>(&mut client).await.SkillId,
        stage(11_200)
    );
    // During the category-110 opener the same button resolves to its connected skill.
    client.send(cast(11_100)).await;
    assert_eq!(receive_next::<S_ACTION_END>(&mut client).await.Type, 4);
    assert_eq!(
        receive_next::<S_ACTION_STAGE>(&mut client).await.SkillId,
        stage(11_230)
    );
    assert_eq!(
        receive_next::<S_ACTION_END>(&mut client).await.SkillId,
        stage(11_230)
    );

    // Once the opener's action has ended, the chain starts over even though the opener's
    // connection abnormality still lasts.
    client.send(cast(11_200)).await;
    assert_eq!(
        receive_next::<S_ACTION_STAGE>(&mut client).await.SkillId,
        stage(11_200)
    );
    assert_eq!(
        receive_next::<S_ACTION_END>(&mut client).await.SkillId,
        stage(11_200)
    );
    client.send(cast(11_100)).await;
    assert_eq!(
        receive_next::<S_ACTION_STAGE>(&mut client).await.SkillId,
        stage(11_100)
    );
    receive_next::<S_ACTION_END>(&mut client).await;

    // The opener's on-shot abnormality enables the abnormality connection.
    client.send(cast(12_000)).await;
    receive_next::<S_ACTION_STAGE>(&mut client).await;
    assert_eq!(
        receive_next::<S_ABNORMALITY_BEGIN>(&mut client).await.Id,
        112
    );
    receive_next::<S_ACTION_END>(&mut client).await;
    client.send(cast(12_100)).await;
    assert_eq!(
        receive_next::<S_ACTION_STAGE>(&mut client).await.SkillId,
        stage(12_130)
    );
    receive_next::<S_ACTION_END>(&mut client).await;

    // A change button with no action of its own plays its redirect.
    client.send(cast(13_100)).await;
    assert_eq!(
        receive_next::<S_ACTION_STAGE>(&mut client).await.SkillId,
        stage(13_110)
    );
    receive_next::<S_ACTION_END>(&mut client).await;

    drop(client);
    server.await.unwrap();
}

#[tokio::test]
async fn chasing_npc_sends_the_end_of_its_approach_as_destination() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = test_store(&path);
    let rules_path = temp.path().join("gameplay.json");
    std::fs::write(
        &rules_path,
        r#"{"Npcs":[{
            "Npc": {"HuntingZoneId": 9, "TemplateId": 503},
            "Name": "Runner",
            "Level": 5,
            "MaxHp": 5000,
            "Behavior": {
                "Aggressive": true,
                "AggroRadius": 1000.0,
                "AlertRadius": 1100.0,
                "AttackRange": 100.0,
                "AttackDamage": 1,
                "AttackCooldownMs": 500
            },
            "Spawns": [{"ZoneId": 5, "X": 16860.0, "Y": 1253.0, "Z": -4410.0}]
        }]}"#,
    )
    .unwrap();
    let mut catalog = RuntimeCatalog::from_cache(temp.path()).unwrap();
    catalog.load_gameplay_rules(&rules_path).unwrap();
    let (address, server) = host_test_world(db, Arc::new(catalog), None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;
    let runner = client.receive::<S_SPAWN_NPC>().await;
    let step = loop {
        let movement = receive_next::<S_NPC_LOCATION>(&mut client).await;
        if movement.GameId == runner.GameId && movement.MoveType == 0 {
            break movement;
        }
    };
    let travel = ((step.DestX - step.X).powi(2) + (step.DestY - step.Y).powi(2)).sqrt();
    // One 200 ms tick covers at most a few dozen units; the destination is the approach end.
    assert!(travel > 300.0, "destination only {travel} units ahead");
    assert!(step.DestX > 16260.0 && step.DestX < step.X);
    drop(client);
    server.await.unwrap();
}

#[tokio::test]
async fn skill_window_lists_are_answered_over_encrypted_transport() {
    let db = test_store(Path::new(":memory:"));
    let (address, server) = host_test_world(db, Arc::default(), None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;
    // The client asks for these lists at login and whenever the skill window opens.
    for request in [
        opcode::C_RQ_SKILL_POLISHING_LIST,
        opcode::C_RQ_SKILL_POLISHING_EXP_INFO,
        opcode::C_CLASS_ENHANCE_SKILL_LIST,
    ] {
        client.write(frame(request, &[]).unwrap()).await;
    }
    let polishing = client.receive::<S_RP_SKILL_POLISHING_LIST>().await;
    assert!(polishing.Options.is_empty() && polishing.Levels.is_empty());
    let exp = client.receive::<S_RP_SKILL_POLISHING_EXP_INFO>().await;
    assert_eq!((exp.Level, exp.Exp), (1, 0));
    let enhance = client.receive::<S_CLASS_ENHANCE_SKILL_LIST>().await;
    assert!(enhance.Skills.is_empty());
    drop(client);
    server.await.unwrap();
}

#[tokio::test]
async fn contact_area_at_cast_start_does_not_hit_a_target_in_skill_range() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = test_store(&path);
    std::fs::write(
        temp.path().join("npcs.tsv"),
        "huntingZoneId\ttemplateId\tshapeId\tlevel\tmaxHp\tscale\tvillager\tname\n\
         827\t5017\t300930\t2\t500000\t1.0\t0\tGhilliedhu\n",
    )
    .unwrap();
    // The target stands 70 units ahead: inside the punch's 80-unit area, outside the
    // radius-1 contact area every Brawler punch opens with at t=0.
    std::fs::write(
        temp.path().join("spawns.tsv"),
        "continent_id\thunting_zone_id\ttemplate_id\tx\ty\tz\n\
         5\t827\t5017\t16330.0\t1253.0\t-4410.0\n",
    )
    .unwrap();
    std::fs::write(
        temp.path().join("player_skills.json"),
        r#"[{
            "TemplateId": 10101,
            "SkillId": 10100,
            "AttackRange": 80.0,
            "AttackAngle": 160.0,
            "StageDurationsMs": [600],
            "TotalAtk": 10.0,
            "Impacts": [
                {"DelayMs": 0, "Power": 4.0,
                 "Areas": [{"Radius": 1.0, "Angle": 360.0, "MaxTargets": 20, "Atk": 0.4}]},
                {"DelayMs": 250, "Power": 10.0,
                 "Areas": [{"Radius": 80.0, "Angle": 160.0, "MaxTargets": 10, "Atk": 1.0}]}
            ]
        }]"#,
    )
    .unwrap();
    let catalog = Arc::new(RuntimeCatalog::from_cache(temp.path()).unwrap());
    let (address, server) = host_test_world(db, catalog, None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;
    let mob = client.receive::<S_SPAWN_NPC>().await;

    client
        .send(C_START_SKILL {
            SkillId: (1u64 << 28) | 10100,
            X: 16260.0,
            Y: 1253.0,
            Z: -4410.0,
            DestX: 16330.0,
            DestY: 1253.0,
            DestZ: -4410.0,
            Target: mob.GameId,
            ..Default::default()
        })
        .await;
    receive_next::<S_ACTION_STAGE>(&mut client).await;
    let started = std::time::Instant::now();
    let hit = receive_next::<S_EACH_SKILL_RESULT>(&mut client).await;
    assert_eq!(hit.Target, mob.GameId);
    assert!(
        started.elapsed() >= Duration::from_millis(200),
        "the first hit landed {:?} after the action started",
        started.elapsed()
    );
    drop(client);
    server.await.unwrap();
}
