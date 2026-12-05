// SPDX-License-Identifier: AGPL-3.0-only

use super::*;

/// Sends `command` through chat and reads until its confirmation line. Returns the opcodes sent
/// before the confirmation and the confirmation text.
async fn run(client: &mut TestClient, command: &str) -> (Vec<u16>, String) {
    client
        .send(C_CHAT {
            Message: command.into(),
            Channel: 0,
        })
        .await;
    let mut seen = Vec::new();
    loop {
        let packet = client.read().await;
        let code = field_u16(&packet, 2).unwrap();
        if code == opcode::S_CHAT {
            let chat = S_CHAT::decode(&packet).unwrap();
            return (seen, chat.Message);
        }
        seen.push(code);
    }
}

#[tokio::test]
async fn gm_commands_change_level_quests_vitals_and_guards_over_encrypted_transport() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = test_store(&path);
    std::fs::write(
        temp.path().join("quests.json"),
        r#"[{"QuestId":59901,"IsMission":false,"Tasks":[
            {"Id":1,"NextId":2,"Kind":15,"Objectives":[{"SkillId":220100,"RequiredCount":1}]},
            {"Id":2,"NextId":3,"Kind":15,"Objectives":[{"SkillId":220100,"RequiredCount":1}]},
            {"Id":3,"Kind":15,"Objectives":[{"SkillId":220100,"RequiredCount":1}]}
        ]}]"#,
    )
    .unwrap();
    let catalog = Arc::new(RuntimeCatalog::from_cache(temp.path()).unwrap());
    let (address, server) = host_test_world(db, catalog, None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;

    let (seen, message) = run(&mut client, "!level 70").await;
    assert!(message.contains("Level 1 -> 70"), "{message}");
    assert!(seen.contains(&opcode::S_USER_LEVELUP));
    assert!(seen.contains(&opcode::S_PLAYER_CHANGE_EXP));
    let (_, message) = run(&mut client, "!level 71").await;
    assert!(message.contains("between 1 and 70"), "{message}");

    let (_, message) = run(&mut client, "!start_quest 59901").await;
    assert!(message.contains("task 1"), "{message}");
    let (_, message) = run(&mut client, "!next_task 59901").await;
    assert!(message.contains("task 2"), "{message}");
    let (_, message) = run(&mut client, "!jump_task 59901 3").await;
    assert!(message.contains("task 3"), "{message}");
    let (_, message) = run(&mut client, "!next_task 59901").await;
    assert!(message.contains("last task"), "{message}");
    let (_, message) = run(&mut client, "!get_quest 59901").await;
    assert!(message.contains("task 3"), "{message}");
    let (_, message) = run(&mut client, "!complete_quest 59901").await;
    assert!(message.contains("Completed quest #59901"), "{message}");

    let (_, message) = run(&mut client, "/@nodie on").await;
    assert!(message.contains("HP stays above 0"), "{message}");
    let (_, message) = run(&mut client, "/@nodie on").await;
    assert!(message.contains("HP stays above 0"), "{message}");
    let (_, message) = run(&mut client, "!nocool maybe").await;
    assert!(message.contains("on or off"), "{message}");
    let (seen, _) = run(&mut client, "!killme").await;
    assert!(seen.contains(&opcode::S_CREATURE_LIFE));
    assert!(seen.contains(&opcode::S_SHOW_REVIVE_UI));
    let (seen, message) = run(&mut client, "!resurrection").await;
    assert!(seen.contains(&opcode::S_CREATURE_LIFE), "{message}");

    let (_, message) = run(&mut client, "!start_quest 59901").await;
    assert!(message.contains("task 1"), "{message}");
    let (_, message) = run(&mut client, "/@clear_quest").await;
    assert!(message.contains("Forgot 1 quests"), "{message}");
    let (_, message) = run(&mut client, "!complete_quest 59901").await;
    assert!(message.contains("Completed quest #59901"), "{message}");
    let (_, message) = run(&mut client, "!setmoney 5000").await;
    assert!(message.contains("5000 copper"), "{message}");
    let (_, message) = run(&mut client, "!makemoney 250").await;
    assert!(message.contains("5250 copper"), "{message}");
    let (_, message) = run(&mut client, "!dr_open").await;
    assert!(message.contains("not implemented yet"), "{message}");
    let (_, message) = run(&mut client, "!no_such_command").await;
    assert!(message.contains("Unknown GM command"), "{message}");

    drop(client);
    server.await.unwrap();

    let store = Store::open(&path).unwrap();
    let progression = store.progression(1).unwrap().unwrap();
    assert_eq!((progression.level, progression.money), (70, 5250));
    let quest = &store.quest_journal(1).unwrap()[0];
    assert_eq!((quest.id, quest.completed), (59901, true));
}
