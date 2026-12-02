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
