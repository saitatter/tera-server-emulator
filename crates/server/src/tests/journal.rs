// SPDX-License-Identifier: AGPL-3.0-only

use super::*;

#[tokio::test]
async fn journal_and_passives_restore_saved_state_and_abandon_only_active_owned_quests() {
    let temp = tempfile::tempdir().unwrap();
    let database = temp.path().join("test.db");
    let db = test_store(&database);
    {
        let connection = rusqlite::Connection::open(&database).unwrap();
        connection
            .execute_batch(
                "INSERT INTO character_quests (character_id, quest_id, step, progress, completed)
             VALUES (1, 825001, 2, 6, 0), (1, 825002, 1, 1, 1), (2, 825001, 2, 4, 0),
                    (1, 825003, 0, 3, 0);
             INSERT INTO quest_objective_progress VALUES (1, 825001, 2, 0, 2), (1, 825001, 2, 1, 4);
             INSERT INTO character_learned_skills VALUES (1, 9100900), (1, 10200);",
            )
            .unwrap();
    }
    std::fs::write(
        temp.path().join("quests.json"),
        r#"[
            {"QuestId":825001,"IsMission":false,"Tasks":[{"Id":2,"Kind":2,"Objectives":[{},{}]}]},
            {"QuestId":825002,"IsMission":true,"Tasks":[]},
            {"QuestId":825003,"IsMission":false,"Tasks":[
                 {"Id":1,"NextId":5,"Kind":2,"Objectives":[]},
                 {"Id":5,"Kind":1,"Objectives":[{}]}
            ]}
        ]"#,
    )
    .unwrap();
    std::fs::write(
        temp.path().join("class_skills.json"),
        r#"{
          "0":[
            {"SkillId":10100,"RequiredLevel":1,"IsActive":true,"Race":-1,"Gender":-1},
            {"SkillId":10200,"RequiredLevel":1,"IsActive":false,"Race":-1,"Gender":-1},
            {"SkillId":10300,"RequiredLevel":5,"IsActive":true,"Race":-1,"Gender":-1}
          ],
          "-1":[
            {"SkillId":20100,"RequiredLevel":1,"IsActive":false,"Race":0,"Gender":0},
            {"SkillId":20200,"RequiredLevel":1,"IsActive":false,"Race":1,"Gender":-1}
          ]
        }"#,
    )
    .unwrap();
    let catalog = Arc::new(RuntimeCatalog::from_cache(temp.path()).unwrap());
    let (address, server) = host_test_world(db, catalog, None, 4).await;
    let mut alice = TestClient::connect(address, "first", 1).await;
    let skills: Vec<_> = alice
        .skills
        .Skills
        .iter()
        .map(|skill| (skill.Id, skill.Active))
        .collect();
    assert_eq!(
        skills,
        [
            (10100, true),
            (10200, false),
            (20100, false),
            (9100900, true)
        ]
    );
    assert_eq!(alice.completed.Missions[0].QuestId, 825002);
    assert_eq!(
        (alice.journal.Quests[0].Id, alice.journal.Quests[0].Step),
        (825001, 2)
    );
    assert_eq!(
        alice.journal.Quests[0]
            .Goals
            .iter()
            .map(|goal| goal.Count)
            .collect::<Vec<_>>(),
        [2, 4]
    );
    assert_eq!(alice.journal.Quests[1].Step, 5);

    alice
        .send(C_TOGGLE_TASK_INFO_WINDOW {
            IsGroup: true,
            Show: false,
            ..Default::default()
        })
        .await;
    assert_eq!(
        alice.receive::<S_TOGGLE_TASK_INFO_WINDOW>().await.QuestId,
        825001
    );
    assert_eq!(
        alice.receive::<S_TOGGLE_TASK_INFO_WINDOW>().await.QuestId,
        825003
    );
    alice
        .send(C_TOGGLE_TASK_INFO_WINDOW {
            Id: 825003,
            Show: true,
            ..Default::default()
        })
        .await;
    assert!(alice.receive::<S_TOGGLE_TASK_INFO_WINDOW>().await.Show);
    alice
        .send(C_CANCEL_QUEST {
            Quests: vec![
                QuestCancelEntry { QuestId: 825002 },
                QuestCancelEntry { QuestId: 825003 },
            ],
        })
        .await;
    alice.expect(opcode::S_CLEAR_QUEST_INFO).await;
    alice
        .expect(opcode::S_CLEAR_WORLD_QUEST_VILLAGER_INFO)
        .await;
    assert_eq!(
        alice
            .receive::<S_COMPLETED_MISSION_INFO>()
            .await
            .Missions
            .len(),
        1
    );
    let active = alice.receive::<S_QUEST_INFO>().await.Quests;
    assert_eq!(active.len(), 1);
    assert_eq!(active[0].Id, 825001);
    assert!(!active[0].ShowTracker);
    assert!(alice.receive::<S_CHAT>().await.Message.contains("825003"));
    // A reconnect must restore the hidden tracker state from SQLite.
    // The second character's preferences remain independent.
    alice
        .write(frame(opcode::C_RETURN_TO_LOBBY, &[]).unwrap())
        .await;
    alice.expect(opcode::S_PREPARE_RETURN_TO_LOBBY).await;
    alice.expect(opcode::S_RETURN_TO_LOBBY).await;
    drop(alice);
    let mut alice = TestClient::connect(address, "first", 1).await;
    assert_eq!(alice.journal.Quests.len(), 1);
    assert_eq!(alice.journal.Quests[0].Id, 825001);
    assert!(!alice.journal.Quests[0].ShowTracker);
    let mut boris = TestClient::connect(address, "second", 2).await;
    assert_eq!(boris.journal.Quests[0].Id, 825001);
    assert!(boris.journal.Quests[0].ShowTracker);
    alice.expect(opcode::S_SPAWN_USER).await;
    boris.expect(opcode::S_SPAWN_USER).await;
    drop(boris);
    alice.expect(opcode::S_DESPAWN_USER).await;
    alice
        .send(C_TOGGLE_TASK_INFO_WINDOW {
            Id: 825001,
            Show: true,
            ..Default::default()
        })
        .await;
    assert!(alice.receive::<S_TOGGLE_TASK_INFO_WINDOW>().await.Show);
    alice
        .write(frame(opcode::C_RETURN_TO_LOBBY, &[]).unwrap())
        .await;
    alice.expect(opcode::S_PREPARE_RETURN_TO_LOBBY).await;
    alice.expect(opcode::S_RETURN_TO_LOBBY).await;
    drop(alice);
    let mut alice = TestClient::connect(address, "first", 1).await;
    assert!(alice.journal.Quests[0].ShowTracker);
    alice
        .send(C_TOGGLE_TASK_INFO_WINDOW {
            Id: 825001,
            Show: false,
            ..Default::default()
        })
        .await;
    assert!(!alice.receive::<S_TOGGLE_TASK_INFO_WINDOW>().await.Show);

    alice
        .send(C_CANCEL_QUEST {
            Quests: vec![QuestCancelEntry { QuestId: 825001 }],
        })
        .await;
    alice.expect(opcode::S_CLEAR_QUEST_INFO).await;
    alice
        .expect(opcode::S_CLEAR_WORLD_QUEST_VILLAGER_INFO)
        .await;
    alice.expect(opcode::S_COMPLETED_MISSION_INFO).await;
    assert!(alice.receive::<S_QUEST_INFO>().await.Quests.is_empty());
    alice.expect(opcode::S_CHAT).await;

    // The world session remains healthy after the tracker round trips.
    drop(alice);
    server.await.unwrap();
    let connection = rusqlite::Connection::open(&database).unwrap();
    let remaining: i32 = connection.query_row(
        "SELECT count(*) FROM quest_objective_progress WHERE character_id=1 AND quest_id=825001",
        [],
        |row| row.get(0),
    )
    .unwrap();
    assert_eq!(remaining, 0);
    let hidden: i32 = connection
        .query_row(
            "SELECT count(*) FROM character_hidden_quests WHERE character_id=1 AND quest_id=825001",
            [],
            |row| row.get(0),
        )
        .unwrap();
    assert_eq!(hidden, 0);
}

#[tokio::test]
async fn new_character_gets_lobby_starter_gear_full_vitals_and_opening_quest() {
    for npc_count in [0, 12] {
        verify_onboarding(npc_count).await;
    }
}

async fn verify_onboarding(npc_count: usize) {
    let temp = tempfile::tempdir().unwrap();
    let database = temp.path().join("test.db");
    let db = Arc::new(Mutex::new(Store::open(&database).unwrap()));
    // The same loadout must be available regardless of NPC catalog size.
    let mut npcs_tsv = String::from(
        "huntingZoneId\ttemplateId\tshapeId\tlevel\tmaxHp\tunused\tisVillager\tname\n",
    );
    for id in 1..=npc_count {
        npcs_tsv.push_str(&format!("599\t{id}\t0\t1\t1000\t0\t1\tNpc{id}\n"));
    }
    std::fs::write(temp.path().join("npcs.tsv"), npcs_tsv).unwrap();
    std::fs::write(
        temp.path().join("quests.json"),
        r#"[{"QuestId":59901,"IsMission":true,"Tasks":[{"Id":1,"NextId":2,"Kind":1,"Objectives":[{"RequiredCount":1}]}]}]"#,
    )
    .unwrap();
    let mut catalog = RuntimeCatalog::from_cache(temp.path()).unwrap();
    catalog
        .load_world_content(
            &std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
                .join("../../config/world_content.json"),
        )
        .unwrap();
    let catalog = Arc::new(catalog);
    let (address, server) = host_test_world(db, catalog, None, 1).await;

    let mut stream = TcpStream::connect(address).await.unwrap();
    assert_eq!(stream.read_u32_le().await.unwrap(), 1);
    let client_keys = [[0x17; 128], [0xfe; 128]];
    let mut server_keys = [[0; 128]; 2];
    for (client, server) in client_keys.iter().zip(&mut server_keys) {
        stream.write_all(client).await.unwrap();
        stream.read_exact(server).await.unwrap();
    }
    let crypto = Session::client(
        &client_keys[0],
        &client_keys[1],
        &server_keys[0],
        &server_keys[1],
    );
    let mut client = TestClient {
        stream,
        crypto,
        skills: S_SKILL_LIST::default(),
        completed: S_COMPLETED_MISSION_INFO::default(),
        journal: S_QUEST_INFO::default(),
        achievements: S_LOAD_ACHIEVEMENT_LIST::default(),
        stats: S_PLAYER_STAT_UPDATE::default(),
    };
    let mut login = vec![10, 0, 0, 0, 0, 0];
    login.extend("hero".encode_utf16().chain([0]).flat_map(u16::to_le_bytes));
    client
        .write(frame(opcode::C_LOGIN_ARBITER, &login).unwrap())
        .await;
    client.expect(opcode::S_LOADING_SCREEN_CONTROL_INFO).await;
    client.expect(opcode::S_REMAIN_PLAY_TIME).await;
    client.expect(opcode::S_LOGIN_ARBITER).await;
    client.expect(opcode::S_LOGIN_ACCOUNT_INFO).await;

    // Create a Berserker (class 3) and immediately inspect Character Select.
    client
        .send(C_CREATE_USER {
            Name: "Anothertest".into(),
            Class: 3,
            ..Default::default()
        })
        .await;
    let created = client.expect(opcode::S_CREATE_USER).await;
    assert_eq!(created[4], 1);

    client
        .write(frame(opcode::C_GET_USER_LIST, &[]).unwrap())
        .await;
    let list = client.receive::<S_GET_USER_LIST>().await;
    assert_eq!(list.Characters.len(), 1);
    let ch = &list.Characters[0];
    let (max_hp, max_mp) = tera_database::class_max_vitals(3, 1);
    assert_eq!((ch.Hp, ch.Mp), (max_hp, max_mp));
    let eq = |index: usize| {
        u32::from_le_bytes(ch.Equipment[index * 4..index * 4 + 4].try_into().unwrap())
    };
    assert_eq!((eq(0), eq(3), eq(4), eq(5)), (10004, 15001, 15002, 15003));

    // Enter zone 5 and verify full HP/MP, starter gear + potions, intro movie 3001, and quest 59901.
    client
        .write(frame(opcode::C_SELECT_USER, &ch.Id.to_le_bytes()).unwrap())
        .await;
    client.expect(opcode::S_SELECT_USER).await;
    client.expect(opcode::S_LOGIN).await;
    client.expect(opcode::S_LOAD_TOPO).await;
    client
        .write(frame(opcode::C_LOAD_TOPO_FIN, &[]).unwrap())
        .await;
    client.expect(opcode::S_SPAWN_ME).await;
    client.expect(opcode::S_CURRENT_CHANNEL).await;
    client.expect(opcode::S_SERVER_TIME).await;
    client.expect(opcode::S_GUARD_PK_POLICY).await;
    let stats = client.receive::<S_PLAYER_STAT_UPDATE>().await;
    assert_eq!(
        (stats.Hp, stats.MaxHp, stats.Mp, stats.MaxMp),
        (max_hp, max_hp, max_mp, max_mp)
    );
    client.expect(opcode::S_PLAYER_CHANGE_STAMINA).await;
    let mp_pkt = client.receive::<S_PLAYER_CHANGE_MP>().await;
    assert_eq!((mp_pkt.Current, mp_pkt.Max), (max_mp, max_mp));
    client.expect(opcode::S_INVEN_USERDATA).await;
    let bag = client.receive::<S_ITEMLIST>().await;
    assert_eq!(bag.Items.len(), 2);
    let gear = client.receive::<S_ITEMLIST>().await;
    assert_eq!(gear.Items.len(), 4);
    client.expect(opcode::S_USER_ITEMLEVEL_INFO).await;
    client.expect(opcode::S_SKILL_LIST).await;
    let movie = client.receive::<S_PLAY_MOVIE>().await;
    assert_eq!(movie.Movie, 3001);
    client.expect(opcode::S_CLEAR_QUEST_INFO).await;
    client
        .expect(opcode::S_CLEAR_WORLD_QUEST_VILLAGER_INFO)
        .await;
    client.expect(opcode::S_COMPLETED_MISSION_INFO).await;
    let journal = client.receive::<S_QUEST_INFO>().await;
    assert_eq!(journal.Quests.len(), 1);
    assert_eq!((journal.Quests[0].Id, journal.Quests[0].Step), (59901, 1));
    client.expect(opcode::S_DAILY_QUEST_COMPLETE_COUNT).await;

    drop(client);
    server.await.unwrap();
}
