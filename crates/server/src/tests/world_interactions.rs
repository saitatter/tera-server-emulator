// SPDX-License-Identifier: AGPL-3.0-only

use super::*;
use tera_database::Container;

fn rules(temp: &tempfile::TempDir, json: &str) -> Arc<RuntimeCatalog> {
    let path = temp.path().join("gameplay.json");
    std::fs::write(&path, json).unwrap();
    let mut catalog = RuntimeCatalog::default();
    catalog.load_gameplay_rules(&path).unwrap();
    Arc::new(catalog)
}

async fn ping(client: &mut TestClient) {
    client
        .write(frame(opcode::C_REQUEST_GAMESTAT_PING, &[]).unwrap())
        .await;
    client.expect(opcode::S_RESPONSE_GAMESTAT_PONG).await;
}

async fn move_to(client: &mut TestClient, x: f32) {
    client
        .send(C_PLAYER_LOCATION {
            X: x,
            Y: 1253.0,
            Z: -4410.0,
            DestX: x,
            DestY: 1253.0,
            DestZ: -4410.0,
            ..Default::default()
        })
        .await;
}

#[tokio::test]
async fn merchant_contact_binds_the_dialog_and_basket_to_the_selected_actor() {
    let temp = tempfile::tempdir().unwrap();
    let db = test_store(&temp.path().join("test.db"));
    let catalog = rules(
        &temp,
        r#"{"Storefronts":[
        {"Name":"Central Shop","ZoneId":5,"Position":[16260,1253,-4410],"Radius":350,
         "Offers":[{"ItemId":500,"BuyPrice":10}]},
        {"Name":"Garden Shop","ZoneId":5,"Position":[16300,1253,-4410],"Radius":350,
         "Npc":{"HuntingZoneId":9,"TemplateId":90},
         "Offers":[{"ItemId":500,"BuyPrice":250}]}
    ]}"#,
    );
    let (address, server) = host_test_world(db, catalog, None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;
    let actor = client.receive::<S_SPAWN_NPC>().await;
    assert_eq!((actor.HuntingZoneId, actor.TemplateId), (9, 90));
    client
        .send(C_NPC_CONTACT {
            GameId: actor.GameId + 1,
        })
        .await;
    ping(&mut client).await;
    let contact = C_NPC_CONTACT {
        GameId: actor.GameId,
    };
    client.send(contact.clone()).await;
    let dialog = client.receive::<S_DIALOG>().await;
    assert_eq!(dialog.GameId, actor.GameId);
    assert_eq!(dialog.Buttons[0].Text, "Open Shop");
    let choice = C_DIALOG {
        Id: dialog.Id,
        Index: dialog.Buttons[0].Index,
        ..Default::default()
    };
    move_to(&mut client, 17300.0).await;
    assert_eq!(
        client.receive::<S_DIALOG_CLOSE>().await.Target,
        online::game_id(1)
    );
    client.send(contact.clone()).await;
    client.send(choice.clone()).await;
    ping(&mut client).await;

    move_to(&mut client, 16260.0).await;
    client.send(contact).await;
    let fresh = client.receive::<S_DIALOG>().await;
    assert_ne!(fresh.Id, dialog.Id);
    client.send(choice.clone()).await;
    ping(&mut client).await;
    client
        .send(C_DIALOG {
            Id: fresh.Id,
            ..choice
        })
        .await;
    client.expect(opcode::S_REPLY_REQUEST_CONTRACT).await;
    let contract = client.receive::<S_REQUEST_CONTRACT>().await;
    assert_eq!(contract.RecipientName, "Garden Shop");
    client.expect(opcode::S_STORE_BASKET).await;
    assert_eq!(
        client.receive::<S_DIALOG_CLOSE>().await.Target,
        online::game_id(1)
    );
    client
        .send(C_STORE_BUY_ADD_BASKET {
            GameId: online::game_id(1),
            ContractId: contract.Id,
            ItemId: 500,
            Amount: 2,
        })
        .await;
    assert_eq!(client.receive::<S_STORE_BASKET>().await.Cost, 500);
    drop(client);
    server.await.unwrap();
}

#[tokio::test]
async fn configured_gathering_checks_attempt_ownership_and_restores_cooldown_on_reconnect() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = empty_inventory_fixture(&path);
    let catalog = rules(
        &temp,
        r#"{"GatheringNodes":[{
        "Id":4,"TemplateId":90,"Position":{"ZoneId":5,"X":16260,"Y":1253,"Z":-4410},
        "Reward":{"ItemId":500,"Amount":2},"PrepareMs":350,"RespawnMs":1800
    }]}"#,
    );
    let (address, server) = host_test_world(db, catalog, Some(5), 3).await;
    let mut alice = TestClient::connect(address, "first", 1).await;
    let mut boris = TestClient::connect(address, "second", 2).await;
    let owned = alice.receive::<S_SPAWN_COLLECTION>().await;
    let foreign = boris.receive::<S_SPAWN_COLLECTION>().await;
    assert_eq!(owned.TemplateId, 90);
    assert_ne!(owned.GameId, foreign.GameId);
    alice
        .send(C_COLLECTION_PICKSTART {
            GameId: foreign.GameId,
        })
        .await;
    ping(&mut alice).await;
    let start = C_COLLECTION_PICKSTART {
        GameId: owned.GameId,
    };
    alice.send(start.clone()).await;
    let started = alice.receive::<S_COLLECTION_PICKSTART>().await;
    assert_eq!((started.User, started.Duration), (online::game_id(1), 350));
    alice
        .send(C_COLLECTION_PICKEND {
            Type: 0,
            ..Default::default()
        })
        .await;
    assert_eq!(alice.receive::<S_COLLECTION_PICKEND>().await.Type, 1);
    alice.send(start.clone()).await;
    alice.expect(opcode::S_COLLECTION_PICKSTART).await;
    move_to(&mut alice, 16760.0).await;
    assert_eq!(alice.receive::<S_COLLECTION_PICKEND>().await.Type, 0);
    alice.send(start.clone()).await;
    ping(&mut alice).await;

    move_to(&mut alice, 16260.0).await;
    alice.send(start.clone()).await;
    alice.send(start.clone()).await;
    alice.expect(opcode::S_COLLECTION_PICKSTART).await;
    assert_eq!(alice.receive::<S_COLLECTION_PICKEND>().await.Type, 3);
    let despawn = alice.receive::<S_DESPAWN_COLLECTION>().await;
    assert_eq!(despawn.GameId, owned.GameId);
    assert!(despawn.Collected);
    alice.expect(opcode::S_INVEN_USERDATA).await;
    let item = alice.receive::<S_ITEMLIST>().await.Items.remove(0);
    assert_eq!((item.Id, item.Amount), (500, 2));
    alice.expect(opcode::S_ITEMLIST).await;
    alice.expect(opcode::S_USER_ITEMLEVEL_INFO).await;
    alice
        .write(frame(opcode::C_RETURN_TO_LOBBY, &[]).unwrap())
        .await;
    alice.expect(opcode::S_PREPARE_RETURN_TO_LOBBY).await;
    alice.expect(opcode::S_RETURN_TO_LOBBY).await;
    drop(alice);
    let mut alice = TestClient::connect(address, "first", 1).await;
    alice.send(start).await;
    ping(&mut alice).await;
    ping(&mut boris).await;
    let respawn = alice.receive::<S_SPAWN_COLLECTION>().await;
    assert_ne!(respawn.GameId, owned.GameId);
    drop(alice);
    drop(boris);
    server.await.unwrap();

    let store = Store::open(&path).unwrap();
    assert_eq!(store.items(1, Container::Inventory).unwrap()[0].amount, 2);
    assert!(store.items(2, Container::Inventory).unwrap().is_empty());
}

#[tokio::test]
async fn learned_companion_follows_and_leaves_with_its_owner() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = test_store(&path);
    rusqlite::Connection::open(&path)
        .unwrap()
        .execute(
            "INSERT INTO character_companions (character_id, item_id) VALUES (1, 500)",
            [],
        )
        .unwrap();
    let catalog = rules(
        &temp,
        r#"{"Companions":[{
        "ItemId":500,"Template":{"HuntingZoneId":9,"TemplateId":92,"ShapeId":3}
    }]}"#,
    );
    let (address, server) = host_test_world(db, catalog, None, 2).await;
    let mut alice = TestClient::connect(address, "first", 1).await;
    let summon = C_CHAT {
        Message: "<FONT>!companion 500</FONT>".into(),
        Channel: 0,
    };
    alice.send(summon.clone()).await;
    let companion = alice.receive::<S_SPAWN_NPC>().await;
    assert_eq!(
        (companion.Owner, companion.TemplateId),
        (online::game_id(1), 92)
    );
    assert!(alice.receive::<S_CHAT>().await.Message.contains("Summoned"));
    let mut boris = TestClient::connect(address, "second", 2).await;
    alice.expect(opcode::S_SPAWN_USER).await;
    boris.expect(opcode::S_SPAWN_USER).await;
    assert_eq!(boris.receive::<S_SPAWN_NPC>().await, companion);
    boris.send(summon).await;
    assert!(
        boris
            .receive::<S_CHAT>()
            .await
            .Message
            .contains("unavailable")
    );
    move_to(&mut alice, 16290.0).await;
    alice.expect(opcode::S_DESPAWN_USER).await;
    alice.expect(opcode::S_SPAWN_USER).await;
    boris.expect(opcode::S_USER_LOCATION).await;
    let movement = boris.receive::<S_NPC_LOCATION>().await;
    assert_eq!(movement.GameId, companion.GameId);
    assert!(movement.DestX > movement.X);
    assert_eq!(alice.receive::<S_NPC_LOCATION>().await, movement);
    alice
        .send(C_CHAT {
            Message: "!companion 0".into(),
            Channel: 0,
        })
        .await;
    assert_eq!(
        alice.receive::<S_DESPAWN_NPC>().await.GameId,
        companion.GameId
    );
    assert!(
        alice
            .receive::<S_CHAT>()
            .await
            .Message
            .contains("dismissed")
    );
    assert_eq!(
        boris.receive::<S_DESPAWN_NPC>().await.GameId,
        companion.GameId
    );

    alice
        .send(C_CHAT {
            Message: "!companion 500".into(),
            Channel: 0,
        })
        .await;
    let again = alice.receive::<S_SPAWN_NPC>().await;
    assert_ne!(again.GameId, companion.GameId);
    alice.expect(opcode::S_CHAT).await;
    assert_eq!(boris.receive::<S_SPAWN_NPC>().await, again);
    alice
        .write(frame(opcode::C_RETURN_TO_LOBBY, &[]).unwrap())
        .await;
    alice.expect(opcode::S_PREPARE_RETURN_TO_LOBBY).await;
    alice.expect(opcode::S_RETURN_TO_LOBBY).await;
    assert_eq!(boris.receive::<S_DESPAWN_NPC>().await.GameId, again.GameId);
    boris.expect(opcode::S_DESPAWN_USER).await;
    drop(alice);
    drop(boris);
    server.await.unwrap();
}

#[tokio::test]
async fn territory_quests_start_on_entry_and_credit_only_new_crossings() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = empty_inventory_fixture(&path);
    let area = |territory, x1, x2| {
        format!(
            r#"{{
        "ZoneId":5,"TerritoryId":{territory},"MinZ":-4450,"MaxZ":-4350,
        "Fence":[{{"X":{x1},"Y":1200}},{{"X":{x1},"Y":1300}},{{"X":{x2},"Y":1300}},{{"X":{x2},"Y":1200}}]
    }}"#
        )
    };
    let start = area(1, 16200, 16300);
    let first = area(2, 16400, 16600);
    let last = area(3, 16700, 16900);
    let quests = format!(
        r#"[{{
        "QuestId": 1001, "IsMission": true, "StartArea": {start}, "AutoComplete": true,
        "Tasks": [
            {{"Id":1,"NextId":2,"Kind":8,"Objectives":[{{"TerritoryId":2,"RequiredCount":2}}],
              "Area":{first},"GrantedItems":[{{"ItemId":500,"Amount":2}}]}},
            {{"Id":2,"Kind":8,"Objectives":[{{"TerritoryId":3,"RequiredCount":1}}],"Area":{last},
              "ConsumedItems":[{{"ItemId":500,"Amount":1}}],"GrantedItems":[{{"ItemId":501,"Amount":1}}]}}
        ]
    }}, {{
        "QuestId":1002,"IsMission":true,"RequiredQuestId":1001,"StartArea":{start},
        "Tasks":[{{"Id":1,"Kind":8,"Objectives":[{{"TerritoryId":1,"RequiredCount":1}}],"Area":{start}}}]
    }}, {{
        "QuestId":1003,"IsMission":false,"RequiresExplicitStart":true,"StartArea":{start},
        "Tasks":[{{"Id":1,"Kind":8,"Objectives":[{{"TerritoryId":1,"RequiredCount":1}}],"Area":{start}}}]
    }}]"#
    );
    std::fs::write(temp.path().join("quests.json"), quests).unwrap();
    let catalog = Arc::new(RuntimeCatalog::from_cache(temp.path()).unwrap());
    let (address, server) = host_test_world(db, catalog, None, 2).await;
    let mut client = TestClient::connect(address, "first", 1).await;
    assert_eq!(client.journal.Quests.len(), 1);
    assert_eq!(client.journal.Quests[0].Id, 1001);
    assert_eq!(client.journal.Quests[0].Goals[0].Count, 0);

    move_to(&mut client, 16500.0).await;
    let row = next_quest_snapshot(&mut client).await.Quests.remove(0);
    assert_eq!((row.Step, row.Goals[0].Count), (1, 1));
    move_to(&mut client, 16540.0).await;
    ping(&mut client).await;
    move_to(&mut client, 16260.0).await;
    move_to(&mut client, 16500.0).await;
    let row = next_quest_snapshot(&mut client).await.Quests.remove(0);
    assert_eq!((row.Step, row.Goals[0].Count), (2, 0));
    client.expect(opcode::S_INVEN_USERDATA).await;
    let reward = client.receive::<S_ITEMLIST>().await.Items.remove(0);
    assert_eq!((reward.Id, reward.Amount), (500, 2));
    client.expect(opcode::S_ITEMLIST).await;
    client.expect(opcode::S_USER_ITEMLEVEL_INFO).await;
    client
        .write(frame(opcode::C_RETURN_TO_LOBBY, &[]).unwrap())
        .await;
    client.expect(opcode::S_PREPARE_RETURN_TO_LOBBY).await;
    client.expect(opcode::S_RETURN_TO_LOBBY).await;
    drop(client);

    let mut client = TestClient::connect(address, "first", 1).await;
    assert_eq!(client.journal.Quests[0].Step, 2);
    move_to(&mut client, 16800.0).await;
    client.expect(opcode::S_CLEAR_QUEST_INFO).await;
    client
        .expect(opcode::S_CLEAR_WORLD_QUEST_VILLAGER_INFO)
        .await;
    assert_eq!(
        client.receive::<S_COMPLETED_MISSION_INFO>().await.Missions[0].QuestId,
        1001
    );
    assert!(client.receive::<S_QUEST_INFO>().await.Quests.is_empty());
    client.expect(opcode::S_INVEN_USERDATA).await;
    let bag = client.receive::<S_ITEMLIST>().await;
    assert_eq!(
        bag.Items
            .iter()
            .map(|item| (item.Id, item.Amount))
            .collect::<Vec<_>>(),
        [(500, 1), (501, 1)]
    );
    client.expect(opcode::S_ITEMLIST).await;
    client.expect(opcode::S_USER_ITEMLEVEL_INFO).await;
    move_to(&mut client, 16260.0).await;
    let follow_up = next_quest_snapshot(&mut client).await.Quests.remove(0);
    assert_eq!((follow_up.Id, follow_up.Goals[0].Count), (1002, 1));
    move_to(&mut client, 16800.0).await;
    ping(&mut client).await;
    drop(client);
    server.await.unwrap();

    let store = Store::open(&path).unwrap();
    let journal = store.quest_journal(1).unwrap();
    assert_eq!(journal.len(), 2);
    assert_eq!((journal[0].step, journal[0].target_count), (0, 1));
    assert!(journal[0].completed);
    assert_eq!(
        (journal[1].id, journal[1].step, journal[1].completed),
        (1002, 0, false)
    );
    assert_eq!(store.quest_completion_times(1).unwrap().len(), 1);
    assert_eq!(store.items(1, Container::Inventory).unwrap()[0].amount, 1);
}

#[tokio::test]
async fn quest_dialogs_reconcile_markers_offer_visit_turn_in_and_chain_follow_ups() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = empty_inventory_fixture(&path);
    let quests = r#"[
        {
            "QuestId": 2001,
            "IsMission": true,
            "Title": "Meet#Guide",
            "StartNpc": {"HuntingZoneId": 9, "TemplateId": 93},
            "OfferTextId": 200101,
            "Rewards": [{
                "Exp": 900,
                "Money": 250,
                "Items": [
                    {"ItemId": 500, "Amount": 1, "CharacterClass": 0},
                    {"ItemId": 501, "Amount": 1, "CharacterClass": 4}
                ]
            }],
            "Tasks": [
                {
                    "Id": 1,
                    "NextId": 2,
                    "Kind": 1,
                    "DialogTextId": 200102,
                    "Objectives": [{
                        "Targets": [{"HuntingZoneId": 9, "TemplateId": 94}],
                        "RequiredCount": 1
                    }]
                },
                {
                    "Id": 2,
                    "Kind": 1,
                    "DialogTextId": 200103,
                    "Objectives": [{
                        "Targets": [{"HuntingZoneId": 9, "TemplateId": 93}],
                        "RequiredCount": 1
                    }]
                }
            ]
        },
        {
            "QuestId": 2002,
            "IsMission": true,
            "Title": "Next Step",
            "RequiredQuestId": 2001,
            "Tasks": [
                {
                    "Id": 1,
                    "Kind": 1,
                    "Objectives": [{
                        "Targets": [{"HuntingZoneId": 9, "TemplateId": 94}],
                        "RequiredCount": 1
                    }]
                }
            ]
        }
    ]"#;
    std::fs::write(temp.path().join("quests.json"), quests).unwrap();
    let rules_path = temp.path().join("gameplay.json");
    std::fs::write(
        &rules_path,
        r#"{"QuestActors":[
            {
                "Name": "Quest Giver",
                "Template": {"HuntingZoneId": 9, "TemplateId": 93},
                "Position": {"ZoneId": 5, "X": 16260, "Y": 1253, "Z": -4410},
                "Radius": 350,
                "DialogueTextId": 9300,
                "Services": ["Banker", "SkillTrainer"]
            },
            {
                "Name": "Scout",
                "Template": {"HuntingZoneId": 9, "TemplateId": 94},
                "Position": {"ZoneId": 5, "X": 16300, "Y": 1253, "Z": -4410},
                "Radius": 350
            }
        ]}"#,
    )
    .unwrap();
    let mut catalog = RuntimeCatalog::from_cache(temp.path()).unwrap();
    catalog.load_gameplay_rules(&rules_path).unwrap();
    let (address, server) = host_test_world(db, Arc::new(catalog), None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;

    // Initial spawn: Quest Giver has available mission marker (13); Scout has no marker (0).
    let giver = client.receive::<S_SPAWN_NPC>().await;
    assert_eq!((giver.TemplateId, giver.QuestInfo), (93, 13));
    let marker = client.receive::<S_QUEST_VILLAGER_INFO>().await;
    assert_eq!((marker.GameId, marker.Marker), (giver.GameId, 13));
    let scout = client.receive::<S_SPAWN_NPC>().await;
    assert_eq!((scout.TemplateId, scout.QuestInfo), (94, 0));
    let world_villagers = client.receive::<S_WORLD_QUEST_VILLAGER_INFO>().await;
    assert_eq!(world_villagers.Npcs.len(), 1);
    assert_eq!(world_villagers.Npcs[0].Template, 93);

    // NPC contact opens the menu. Choosing the quest displays the offer and its rewards.
    client
        .send(C_NPC_CONTACT {
            GameId: giver.GameId,
        })
        .await;
    let menu = client.receive::<S_DIALOG>().await;
    assert_eq!((menu.Type, menu.Key1), (0, 93));
    assert_eq!(menu.Buttons[0].Text, "Meet Guide");
    assert_eq!(menu.Buttons[1].Text, "Open Bank");
    assert_eq!(menu.Buttons[2].Text, "Tactics & Skills");
    assert!(menu.QuestRewards.is_empty());
    client
        .send(C_DIALOG {
            Id: menu.Id,
            Index: menu.Buttons[0].Index,
            ..Default::default()
        })
        .await;
    let offer = client.receive::<S_DIALOG>().await;
    assert_eq!((offer.Type, offer.Key1, offer.TextId), (2, 2001, 200101));
    assert_eq!(offer.Buttons[0].Text, "Accept Meet Guide");
    assert_eq!(offer.QuestRewards.len(), 1);
    assert_eq!(
        offer.QuestRewards[0]
            .Items
            .iter()
            .map(|item| (item.Id, item.Amount))
            .collect::<Vec<_>>(),
        [(500, 1)]
    );

    // Accept quest 2001: giver marker clears (0), scout marker becomes active mission (11).
    client
        .send(C_DIALOG {
            Id: offer.Id,
            Index: offer.Buttons[0].Index,
            ..Default::default()
        })
        .await;
    let accepted = next_quest_snapshot(&mut client).await;
    assert_eq!((accepted.Quests[0].Id, accepted.Quests[0].Step), (2001, 1));
    assert_eq!(client.receive::<S_QUEST_VILLAGER_INFO>().await.Marker, 0);
    let scout_active = client.receive::<S_QUEST_VILLAGER_INFO>().await;
    assert_eq!(
        (scout_active.GameId, scout_active.Marker),
        (scout.GameId, 11)
    );
    client.expect(opcode::S_DIALOG_CLOSE).await;

    // Contact Scout: credits task 1, advances to task 2, clears scout marker, sets giver active (11).
    client
        .send(C_NPC_CONTACT {
            GameId: scout.GameId,
        })
        .await;
    let after_visit = next_quest_snapshot(&mut client).await;
    assert_eq!(after_visit.Quests[0].Step, 2);
    let giver_active = client.receive::<S_QUEST_VILLAGER_INFO>().await;
    assert_eq!(
        (giver_active.GameId, giver_active.Marker),
        (giver.GameId, 11)
    );
    let scout_clear = client.receive::<S_QUEST_VILLAGER_INFO>().await;
    assert_eq!((scout_clear.GameId, scout_clear.Marker), (scout.GameId, 0));
    let story = client.receive::<S_DIALOG>().await;
    assert_eq!(
        (story.Type, story.QuestTaskId, story.TextId),
        (3, 1, 200102)
    );

    // Contact Quest Giver: credits task 2 -> step 0 (turn-in), sets giver marker to 2, offers turn-in.
    client
        .send(C_NPC_CONTACT {
            GameId: giver.GameId,
        })
        .await;
    let ready = next_quest_snapshot(&mut client).await;
    assert_eq!(ready.Quests[0].Step, 2);
    let giver_turnin = client.receive::<S_QUEST_VILLAGER_INFO>().await;
    assert_eq!(
        (giver_turnin.GameId, giver_turnin.Marker),
        (giver.GameId, 2)
    );
    let turnin = client.receive::<S_DIALOG>().await;
    assert_eq!(
        (turnin.Type, turnin.QuestTaskId, turnin.TextId),
        (3, 2, 200103)
    );
    assert_eq!(turnin.Buttons[0].Text, "Complete Meet Guide");

    // Turn in quest 2001: awards XP/gold/item 500, levels up to 2, auto-chains 2002, reconciles markers.
    client
        .send(C_DIALOG {
            Id: turnin.Id,
            Index: turnin.Buttons[0].Index,
            ..Default::default()
        })
        .await;
    let exp = client.receive::<S_PLAYER_CHANGE_EXP>().await;
    assert_eq!(exp.GainedTotalExp, 900);
    let levelup = client.receive::<S_USER_LEVELUP>().await;
    assert_eq!(levelup.Level, 2);
    client.expect(opcode::S_PLAYER_STAT_UPDATE).await;
    client.expect(opcode::S_INVEN_USERDATA).await;
    let bag = client.receive::<S_ITEMLIST>().await;
    assert_eq!(
        bag.Items
            .iter()
            .map(|item| (item.Id, item.Amount))
            .collect::<Vec<_>>(),
        [(500, 1)]
    );
    client.expect(opcode::S_ITEMLIST).await;
    client.expect(opcode::S_USER_ITEMLEVEL_INFO).await;
    client.expect(opcode::S_SKILL_LIST).await;
    client.expect(opcode::S_CLEAR_QUEST_INFO).await;
    client
        .expect(opcode::S_CLEAR_WORLD_QUEST_VILLAGER_INFO)
        .await;
    assert_eq!(
        client.receive::<S_COMPLETED_MISSION_INFO>().await.Missions[0].QuestId,
        2001
    );
    let chained = client.receive::<S_QUEST_INFO>().await;
    assert_eq!(chained.Quests.len(), 1);
    assert_eq!((chained.Quests[0].Id, chained.Quests[0].Step), (2002, 1));
    client.expect(opcode::S_DAILY_QUEST_COMPLETE_COUNT).await;
    let giver_done = client.receive::<S_QUEST_VILLAGER_INFO>().await;
    assert_eq!((giver_done.GameId, giver_done.Marker), (giver.GameId, 0));
    let scout_chained = client.receive::<S_QUEST_VILLAGER_INFO>().await;
    assert_eq!(
        (scout_chained.GameId, scout_chained.Marker),
        (scout.GameId, 11)
    );
    assert!(
        client
            .receive::<S_CHAT>()
            .await
            .Message
            .contains("Completed Quest #2001")
    );
    client.expect(opcode::S_DIALOG_CLOSE).await;

    drop(client);
    server.await.unwrap();

    let store = Store::open(&path).unwrap();
    let progression = store.progression(1).unwrap().unwrap();
    assert_eq!((progression.level, progression.money), (2, 100_250));
    let items = store.items(1, Container::Inventory).unwrap();
    assert_eq!(items.len(), 1);
    assert_eq!((items[0].template, items[0].amount), (500, 1));
    let rows = store.quest_journal(1).unwrap();
    assert_eq!(rows.len(), 2);
    assert!(rows[0].completed);
    assert_eq!(
        (rows[1].id, rows[1].step, rows[1].completed),
        (2002, 1, false)
    );
}

#[tokio::test]
async fn work_object_advances_into_movie_and_atomic_quest_teleport() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = empty_inventory_fixture(&path);
    db.lock()
        .unwrap()
        .accept_quest(
            1,
            tera_database::QuestStart {
                id: 4001,
                step: 1,
                target_count: 1,
            },
        )
        .unwrap();
    std::fs::write(
        temp.path().join("quests.json"),
        r#"[{
            "QuestId": 4001,
            "IsMission": true,
            "AutoComplete": true,
            "Tasks": [
                {
                    "Id": 1,
                    "NextId": 2,
                    "Kind": 3,
                    "Objectives": [{"WorkObjectId": 81809, "RequiredCount": 1}]
                },
                {
                    "Id": 2,
                    "NextId": 3,
                    "Kind": 9,
                    "MovieId": 3002
                },
                {
                    "Id": 3,
                    "Kind": 10,
                    "Destination": {"ZoneId": 9827, "X": 100.0, "Y": 200.0, "Z": 300.0},
                    "ArrivalHeading": 1200
                }
            ]
        }]"#,
    )
    .unwrap();
    std::fs::write(
        temp.path().join("work_objects.json"),
        r#"[{
            "TemplateId": 81809,
            "QuestId": 4001,
            "FirstTask": 1,
            "LastTask": 1,
            "DespawnAfterWork": false,
            "PrepareMs": 120,
            "SocialMotionId": 78,
            "StartScriptId": 101,
            "EndScriptId": 102,
            "GrantItems": [{"ItemId": 500, "Amount": 1}],
            "Locations": [{"ZoneId": 5, "X": 16270.0, "Y": 1253.0, "Z": -4410.0}]
        }]"#,
    )
    .unwrap();

    let catalog = Arc::new(RuntimeCatalog::from_cache(temp.path()).unwrap());
    let (address, server) = host_test_world(db, catalog, None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;

    // Work object spawns on world entry.
    let work = client.receive::<S_SPAWN_WORKOBJECT>().await;
    assert_eq!(work.TemplateId, 81809);
    let ready = client.receive::<S_SET_WORKOBJECT>().await;
    assert_eq!(
        (ready.GameId, ready.State, work.Status),
        (work.GameId, 2, 2)
    );

    // Prepare work object.
    client
        .send(C_PREPARE_WORKOBJECT {
            GameId: work.GameId,
        })
        .await;
    let busy = client.receive::<S_SET_WORKOBJECT>().await;
    assert_eq!((busy.GameId, busy.State), (work.GameId, 1));
    client.expect(opcode::S_PREPARE_WORKOBJECT).await;
    let start_script = client.receive::<S_START_ACTION_SCRIPT>().await;
    assert_eq!(start_script.ScriptId, 101);
    let social = client.receive::<S_SOCIAL>().await;
    assert_eq!(social.Animation, 78);

    // After 120ms: done, social cancel, end script, inventory grant, journal refresh,
    // play movie 3002 and disable the used object while keeping its model.
    let done = client.receive::<S_PREPARE_DONE_WORKOBJECT>().await;
    assert!(done.Success);
    client.expect(opcode::S_SOCIAL_CANCEL).await;
    let end_script = client.receive::<S_START_ACTION_SCRIPT>().await;
    assert_eq!(end_script.ScriptId, 102);
    client.expect(opcode::S_INVEN_USERDATA).await;
    let bag = client.receive::<S_ITEMLIST>().await;
    assert_eq!(bag.Items[0].Id, 500);
    client.expect(opcode::S_ITEMLIST).await;
    client.expect(opcode::S_USER_ITEMLEVEL_INFO).await;
    let after_work = next_quest_snapshot(&mut client).await;
    assert_eq!(after_work.Quests[0].Step, 2);
    let movie = client.receive::<S_PLAY_MOVIE>().await;
    assert_eq!(movie.Movie, 3002);
    let inactive = client.receive::<S_SET_WORKOBJECT>().await;
    assert_eq!((inactive.GameId, inactive.State), (work.GameId, 0));
    client
        .send(C_PREPARE_WORKOBJECT {
            GameId: work.GameId,
        })
        .await;
    client
        .write(frame(opcode::C_REQUEST_GAMESTAT_PING, &[]).unwrap())
        .await;
    client.expect(opcode::S_RESPONSE_GAMESTAT_PONG).await;

    // Acknowledge movie end -> triggers Task 3 (Teleport to zone 9827) and auto-completes 4001.
    client
        .send(C_END_MOVIE {
            Movie: 3002,
            ..Default::default()
        })
        .await;
    let at_teleport = next_quest_snapshot(&mut client).await;
    assert_eq!(at_teleport.Quests[0].Step, 3);
    let after_teleport = next_quest_snapshot(&mut client).await;
    assert!(after_teleport.Quests.is_empty());
    let topo = client.receive::<S_LOAD_TOPO>().await;
    assert_eq!(
        (topo.Zone, topo.X, topo.Y, topo.Z),
        (9827, 100.0, 200.0, 300.0)
    );

    drop(client);
    server.await.unwrap();

    let store = Store::open(&path).unwrap();
    let rows = store.quest_journal(1).unwrap();
    assert!(rows[0].completed);
    let items = store.items(1, Container::Inventory).unwrap();
    assert_eq!((items[0].template, items[0].amount), (500, 1));
}

#[tokio::test]
async fn counted_gather_requires_two_collections_before_delivery() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = empty_inventory_fixture(&path);
    db.lock()
        .unwrap()
        .accept_quest(
            1,
            tera_database::QuestStart {
                id: 4013,
                step: 1,
                target_count: 3,
            },
        )
        .unwrap();
    std::fs::write(
        temp.path().join("quests.json"),
        r#"[{"QuestId":4013,"IsMission":false,"Tasks":[
            {"Id":1,"Kind":13,"Objectives":[{"CollectionId":42,"RequiredCount":2},
              {"Targets":[{"HuntingZoneId":9,"TemplateId":93}],"RequiredCount":1}]}
        ]}]"#,
    )
    .unwrap();
    std::fs::write(
        temp.path().join("quest_collections.json"),
        r#"[{"TemplateId":42,"Locations":[
            {"ZoneId":5,"X":16270,"Y":1253,"Z":-4410},
            {"ZoneId":5,"X":16280,"Y":1253,"Z":-4410}]}]"#,
    )
    .unwrap();
    let rules = temp.path().join("gameplay.json");
    std::fs::write(
        &rules,
        r#"{"QuestActors":[{"Name":"Guide","Template":{"HuntingZoneId":9,"TemplateId":93},
              "Position":{"ZoneId":5,"X":16260,"Y":1253,"Z":-4410},"Radius":350}]}"#,
    )
    .unwrap();
    let mut catalog = RuntimeCatalog::from_cache(temp.path()).unwrap();
    catalog.load_gameplay_rules(&rules).unwrap();
    let (address, server) = host_test_world(db, Arc::new(catalog), None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;
    let first = client.receive::<S_SPAWN_COLLECTION>().await;
    let second = client.receive::<S_SPAWN_COLLECTION>().await;
    let guide = client.receive::<S_SPAWN_NPC>().await;
    let contact = C_NPC_CONTACT {
        GameId: guide.GameId,
    };
    for (node, progress) in [(first, 1), (second, 2)] {
        client
            .send(C_COLLECTION_PICKSTART {
                GameId: node.GameId,
            })
            .await;
        client.expect(opcode::S_COLLECTION_PICKSTART).await;
        assert_eq!(client.receive::<S_COLLECTION_PICKEND>().await.Type, 3);
        assert_eq!(
            client.receive::<S_DESPAWN_COLLECTION>().await.GameId,
            node.GameId
        );
        next_quest_snapshot(&mut client).await;
        let store = Store::open(&path).unwrap();
        assert_eq!(store.quest_journal(1).unwrap()[0].progress, progress);
        if progress == 1 {
            client.send(contact.clone()).await;
            let menu = client.receive::<S_DIALOG>().await;
            assert_eq!(menu.Buttons[0].Text, "Goodbye");
        }
    }
    assert_eq!(client.receive::<S_QUEST_VILLAGER_INFO>().await.Marker, 19);
    client.send(contact).await;
    next_quest_snapshot(&mut client).await;
    assert_eq!(client.receive::<S_QUEST_VILLAGER_INFO>().await.Marker, 4);
    assert!(
        client.receive::<S_DIALOG>().await.Buttons[0]
            .Text
            .starts_with("Complete ")
    );
    assert_eq!(
        Store::open(&path).unwrap().quest_journal(1).unwrap()[0].step,
        0
    );
    server.abort();
}

#[tokio::test]
async fn quest_branches_persist_the_chosen_path_and_ignore_stale_dialogs() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = empty_inventory_fixture(&path);
    db.lock()
        .unwrap()
        .accept_quest(
            1,
            tera_database::QuestStart {
                id: 4016,
                step: 1,
                target_count: 1,
            },
        )
        .unwrap();
    std::fs::write(
        temp.path().join("quests.json"),
        r#"[{"QuestId":4016,"IsMission":false,
            "Rewards":[{"Exp":0,"Money":0,"Items":[{"ItemId":500,"Amount":1}]},
                       {"Exp":0,"Money":0,"Items":[{"ItemId":501,"Amount":2}]}],
            "Tasks":[
            {"Id":1,"Kind":16,"DialogTextId":3,"Objectives":[{"Targets":[{"HuntingZoneId":9,"TemplateId":93}],"RequiredCount":1}],
             "Branches":[{"NextId":2,"Label":"Take the road"},{"NextId":3,"Label":"Take the trail"}]},
            {"Id":2,"Kind":1,"NextId":4,"Objectives":[{"Targets":[{"HuntingZoneId":9,"TemplateId":93}],"RequiredCount":1}]},
            {"Id":3,"Kind":16,"BranchAuto":true,"Objectives":[{"Targets":[{"HuntingZoneId":9,"TemplateId":93}],"RequiredCount":1}],
             "Branches":[{"NextId":4,"Percent":0},{"NextId":5,"Percent":100}]},
            {"Id":4,"Kind":1,"RewardGroup":1,"Objectives":[{"Targets":[{"HuntingZoneId":9,"TemplateId":93}],"RequiredCount":1}]},
            {"Id":5,"Kind":1,"NextId":6,"Objectives":[{"Targets":[{"HuntingZoneId":9,"TemplateId":93}],"RequiredCount":1}]},
            {"Id":6,"Kind":1,"RewardGroup":2,"Objectives":[{"Targets":[{"HuntingZoneId":9,"TemplateId":93}],"RequiredCount":1}]}
        ]}]"#,
    )
    .unwrap();
    let rules = temp.path().join("gameplay.json");
    std::fs::write(
        &rules,
        r#"{"QuestActors":[{"Name":"Guide","Template":{"HuntingZoneId":9,"TemplateId":93},
              "Position":{"ZoneId":5,"X":16260,"Y":1253,"Z":-4410},"Radius":350}]}"#,
    )
    .unwrap();
    let mut catalog = RuntimeCatalog::from_cache(temp.path()).unwrap();
    catalog.load_gameplay_rules(&rules).unwrap();
    let (address, server) = host_test_world(db, Arc::new(catalog), None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;
    let guide = client.receive::<S_SPAWN_NPC>().await;
    assert_eq!((guide.TemplateId, guide.QuestInfo), (93, 19));
    client.expect(opcode::S_QUEST_VILLAGER_INFO).await;
    client.expect(opcode::S_WORLD_QUEST_VILLAGER_INFO).await;
    let contact = C_NPC_CONTACT {
        GameId: guide.GameId,
    };
    client.send(contact.clone()).await;
    let first = client.receive::<S_DIALOG>().await;
    client.send(contact.clone()).await;
    let menu = client.receive::<S_DIALOG>().await;
    assert_eq!((menu.Type, menu.QuestTaskId), (3, 1));
    assert_eq!(menu.Buttons[0].Text, "Take the road");
    assert_eq!(menu.Buttons[1].Text, "Take the trail");
    for (id, index) in [(first.Id, 1), (menu.Id, 2)] {
        client
            .send(C_DIALOG {
                Id: id,
                Index: index,
                ..Default::default()
            })
            .await;
    }
    assert_eq!(next_quest_snapshot(&mut client).await.Quests[0].Step, 3);
    client.expect(opcode::S_DIALOG_CLOSE).await;
    client.send(contact.clone()).await;
    assert_eq!(next_quest_snapshot(&mut client).await.Quests[0].Step, 5);
    client.receive::<S_DIALOG>().await;
    client.send(contact.clone()).await;
    assert_eq!(next_quest_snapshot(&mut client).await.Quests[0].Step, 6);
    client.receive::<S_DIALOG>().await;
    client.send(contact).await;
    assert_eq!(next_quest_snapshot(&mut client).await.Quests[0].Step, 6);
    assert_eq!(client.receive::<S_QUEST_VILLAGER_INFO>().await.Marker, 4);
    let turn_in = client.receive::<S_DIALOG>().await;
    let reward = &turn_in.QuestRewards[0].Items[0];
    assert_eq!((reward.Id, reward.Amount), (501, 2));
    let store = Store::open(&path).unwrap();
    let saved = &store.quest_journal(1).unwrap()[0];
    assert_eq!((saved.step, saved.terminal_task), (0, Some(6)));
    client
        .send(C_DIALOG {
            Id: turn_in.Id,
            Index: turn_in.Buttons[0].Index,
            ..Default::default()
        })
        .await;
    client.expect(opcode::S_PLAYER_CHANGE_EXP).await;
    client.expect(opcode::S_INVEN_USERDATA).await;
    let bag = client.receive::<S_ITEMLIST>().await;
    assert_eq!((bag.Items[0].Id, bag.Items[0].Amount), (501, 2));
    assert!(store.quest_journal(1).unwrap()[0].completed);
    server.abort();
}

async fn next_quest_snapshot(client: &mut TestClient) -> S_QUEST_INFO {
    client.expect(opcode::S_CLEAR_QUEST_INFO).await;
    client
        .expect(opcode::S_CLEAR_WORLD_QUEST_VILLAGER_INFO)
        .await;
    client.expect(opcode::S_COMPLETED_MISSION_INFO).await;
    client.receive().await
}

#[tokio::test]
async fn moving_cancels_work_object_preparation() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = empty_inventory_fixture(&path);
    db.lock()
        .unwrap()
        .accept_quest(
            1,
            tera_database::QuestStart {
                id: 4001,
                step: 1,
                target_count: 1,
            },
        )
        .unwrap();
    std::fs::write(
        temp.path().join("quests.json"),
        r#"[{
            "QuestId": 4001,
            "IsMission": true,
            "Tasks": [{
                "Id": 1,
                "Kind": 3,
                "Objectives": [{"WorkObjectId": 81809, "RequiredCount": 1}]
            }]
        }]"#,
    )
    .unwrap();
    std::fs::write(
        temp.path().join("work_objects.json"),
        r#"[{
            "TemplateId": 81809,
            "QuestId": 4001,
            "FirstTask": 1,
            "LastTask": 1,
            "DespawnAfterWork": false,
            "PrepareMs": 10000,
            "SocialMotionId": 78,
            "Locations": [{"ZoneId": 5, "X": 16270.0, "Y": 1253.0, "Z": -4410.0}]
        }]"#,
    )
    .unwrap();

    let catalog = Arc::new(RuntimeCatalog::from_cache(temp.path()).unwrap());
    let (address, server) = host_test_world(db, catalog, None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;
    let work = client.receive::<S_SPAWN_WORKOBJECT>().await;
    client.expect(opcode::S_SET_WORKOBJECT).await;
    client
        .send(C_PREPARE_WORKOBJECT {
            GameId: work.GameId,
        })
        .await;
    let busy = client.receive::<S_SET_WORKOBJECT>().await;
    assert_eq!(busy.State, 1);
    client.expect(opcode::S_PREPARE_WORKOBJECT).await;
    client.expect(opcode::S_SOCIAL).await;

    // The client reports the start of a walk from the current spot toward a distant
    // destination; that alone interrupts the 10 s preparation.
    client
        .send(C_PLAYER_LOCATION {
            X: 16262.0,
            Y: 1253.0,
            Z: -4410.0,
            DestX: 16420.0,
            DestY: 1253.0,
            DestZ: -4410.0,
            ..Default::default()
        })
        .await;
    let done = client.receive::<S_PREPARE_DONE_WORKOBJECT>().await;
    assert!(!done.Success);
    let ready = client.receive::<S_SET_WORKOBJECT>().await;
    assert_eq!((ready.GameId, ready.State), (work.GameId, 2));
    client.expect(opcode::S_SOCIAL_CANCEL).await;

    drop(client);
    server.await.unwrap();
    let store = Store::open(&path).unwrap();
    assert_eq!(store.quest_journal(1).unwrap()[0].step, 1);
}

#[tokio::test]
async fn quest_collections_stay_in_the_world_and_only_the_gathered_node_leaves() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = empty_inventory_fixture(&path);
    std::fs::write(
        temp.path().join("quests.json"),
        r#"[{"QuestId":4014,"IsMission":false,"Tasks":[
            {"Id":1,"Kind":5,"NextId":2,"Objectives":[{"CollectionId":43,"RequiredCount":1}]},
            {"Id":2,"Kind":1,"Objectives":[{"Targets":[{"HuntingZoneId":9,"TemplateId":93}],"RequiredCount":1}]}
        ]}]"#,
    )
    .unwrap();
    std::fs::write(
        temp.path().join("quest_collections.json"),
        r#"[{"TemplateId":43,"Locations":[
            {"ZoneId":5,"X":16270,"Y":1253,"Z":-4410},
            {"ZoneId":5,"X":16280,"Y":1253,"Z":-4410}]}]"#,
    )
    .unwrap();
    let catalog = Arc::new(RuntimeCatalog::from_cache(temp.path()).unwrap());
    let (address, server) = host_test_world(db.clone(), catalog, None, 2).await;

    // Without the quest the grass is visible but cannot be gathered.
    let mut client = TestClient::connect(address, "first", 1).await;
    let first = client.receive::<S_SPAWN_COLLECTION>().await;
    let second = client.receive::<S_SPAWN_COLLECTION>().await;
    client
        .send(C_COLLECTION_PICKSTART {
            GameId: first.GameId,
        })
        .await;
    assert!(
        tokio::time::timeout(
            Duration::from_millis(300),
            receive_next::<S_COLLECTION_PICKSTART>(&mut client)
        )
        .await
        .is_err()
    );
    drop(client);

    db.lock()
        .unwrap()
        .accept_quest(
            1,
            tera_database::QuestStart {
                id: 4014,
                step: 1,
                target_count: 1,
            },
        )
        .unwrap();
    let mut client = TestClient::connect(address, "first", 1).await;
    let first = client.receive::<S_SPAWN_COLLECTION>().await;
    let second_id = client.receive::<S_SPAWN_COLLECTION>().await.GameId;
    assert_ne!(second_id, second.GameId);
    client
        .send(C_COLLECTION_PICKSTART {
            GameId: first.GameId,
        })
        .await;
    client.expect(opcode::S_COLLECTION_PICKSTART).await;
    assert_eq!(client.receive::<S_COLLECTION_PICKEND>().await.Type, 3);
    assert_eq!(
        client.receive::<S_DESPAWN_COLLECTION>().await.GameId,
        first.GameId
    );
    assert_eq!(next_quest_snapshot(&mut client).await.Quests.len(), 1);
    // The task advanced, yet the other node stays in the world.
    assert!(
        tokio::time::timeout(
            Duration::from_millis(500),
            receive_next::<S_DESPAWN_COLLECTION>(&mut client)
        )
        .await
        .is_err()
    );
    server.abort();
}

async fn receive_next<P: Packet>(client: &mut TestClient) -> P {
    loop {
        let bytes = read_frame(&mut client.stream, &mut client.crypto.inbound)
            .await
            .unwrap();
        if field_u16(&bytes, 2).unwrap() == P::OPCODE {
            return P::decode(&bytes).unwrap();
        }
    }
}

#[tokio::test]
async fn persistent_work_objects_are_visible_before_their_quest() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = empty_inventory_fixture(&path);
    std::fs::write(
        temp.path().join("work_objects.json"),
        r#"[{"TemplateId":81809,"QuestId":59901,"FirstTask":2,"LastTask":2,"DespawnAfterWork":false,"PrepareMs":100,
             "Locations":[{"ZoneId":5,"X":16290,"Y":1253,"Z":-4410}]},
            {"TemplateId":81810,"QuestId":59901,"FirstTask":2,"LastTask":2,"PrepareMs":100,
             "Locations":[{"ZoneId":5,"X":16295,"Y":1253,"Z":-4410}]}]"#,
    )
    .unwrap();
    let catalog = Arc::new(RuntimeCatalog::from_cache(temp.path()).unwrap());
    let (address, server) = host_test_world(db, catalog, None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;
    // Tiaran's Root stays in the world without interaction; the object that despawns after its
    // work keeps following the task window and is not sent.
    let root = client.receive::<S_SPAWN_WORKOBJECT>().await;
    assert_eq!((root.TemplateId, root.Status), (81809, 0));
    assert_eq!(client.receive::<S_SET_WORKOBJECT>().await.State, 0);
    assert!(
        tokio::time::timeout(
            Duration::from_millis(300),
            receive_next::<S_SPAWN_WORKOBJECT>(&mut client)
        )
        .await
        .is_err()
    );
    server.abort();
}
