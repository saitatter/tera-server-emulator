// SPDX-License-Identifier: AGPL-3.0-only

use serde_json::Value;
use std::{fs, path::Path, process::Command};
use tera_datacenter::RuntimeCatalog;

fn write(path: &Path, name: &str, content: &str) {
    fs::write(path.join(name), content).unwrap();
}

#[test]
fn imports_compatible_world_content_and_rejects_ambiguous_rules() {
    let temp = tempfile::tempdir().unwrap();
    let source = temp.path().join("source");
    let catalog = temp.path().join("catalog");
    fs::create_dir_all(source.join("QuestData")).unwrap();
    fs::create_dir_all(&catalog).unwrap();
    write(
        &catalog,
        "npcs.tsv",
        concat!(
            "hunting_zone_id\ttemplate_id\tshape_id\tlevel\tmax_hp\tscale\tvillager\tname\n",
            "77\t1\t31\t1\t100\t1\t0\tActor\n",
            "77\t2\t32\t1\t100\t1\t0\tTarget\n",
            "77\t3\t33\t1\t100\t1\t0\tConflicting\n",
        ),
    );
    write(
        &catalog,
        "quests.json",
        r#"[{
        "QuestId":700,"IsMission":false,"StartNpc":{"HuntingZoneId":77,"TemplateId":2},
        "Tasks":[{"Id":5,"Kind":3,"Objectives":[{"WorkObjectId":9101}]}]
    }]"#,
    );
    write(
        &catalog,
        "work_objects.json",
        r#"[
        {"TemplateId":9101,"QuestId":700,"FirstTask":5,"LastTask":5,"Locations":[
            {"ZoneId":20,"X":10,"Y":20,"Z":30},
            {"ZoneId":20,"X":100,"Y":20,"Z":30}
        ]},
        {"TemplateId":9102,"QuestId":700,"FirstTask":5,"LastTask":5},
        {"TemplateId":9103,"QuestId":700,"FirstTask":5,"LastTask":5},
        {"TemplateId":9104,"QuestId":700,"FirstTask":5,"LastTask":5}
    ]"#,
    );
    write(
        &source,
        "WorkObjectTerritory_77.xml",
        r#"<WorkObjectTerritory>
        <WorkObject templateId="9101" pos="10,21,30" dir="90" />
        <WorkObject templateId="9101" pos="100,20,30" dir="45" />
        <WorkObject templateId="9101" pos="100,20,30" dir="120" />
    </WorkObjectTerritory>"#,
    );
    write(
        &catalog,
        "teleports.json",
        r#"[{"Id":900,"ZoneId":20},{"Id":901,"ZoneId":20}]"#,
    );
    write(&catalog, "abnormalities.json", r#"[{"Id":600}]"#);
    write(
        &catalog,
        "npc_skills.json",
        r#"[{"HuntingZoneId":77,"TemplateId":3,"Skills":[{"SkillId":1101,"TotalAtk":10.0}]}]"#,
    );
    write(
        &source,
        "NpcData_77.xml",
        r#"<NpcData>
        <Template id="1" shapeId="31" appearQuestId="700" appearQuestTaskId="5" hideQuestId="700" hideQuestTaskId="5"/>
        <Template id="2" shapeId="32" appearQuestId="700" appearQuestTaskId="5"/>
        <Template id="3" shapeId="33" aiid="54"/>
    </NpcData>"#,
    );
    write(
        &source,
        "AIData_77.xml",
        r#"<AIData huntingZoneId="77">
        <Ai id="54">
            <PeaceState checkInterval="5000">
                <RandomMove moveMinDistance="50" moveMaxDistance="150" probSocial="0.3" moveRadius="200" probMove="0.5">
                    <Social motionId="2"/>
                    <Social motionId="3"/>
                </RandomMove>
            </PeaceState>
            <CombatState>
                <Attack>
                    <WorkList>
                        <Work id="1" normalBehaviorId="1101" normalBehaviorType="skill"
                            preProcess="GetCombatTime() &lt; 15000" coolTime="20000" />
                        <Work id="2" normalBehaviorId="1101" normalBehaviorType="skill"
                            preProcess="UnsupportedCondition()" />
                    </WorkList>
                    <TensionList><Tension id="1">
                        <Info workId="1" prob="0.5" distanceRate="0.8" />
                        <Info workId="2" prob="1" />
                    </Tension></TensionList>
                </Attack>
            </CombatState>
        </Ai>
    </AIData>"#,
    );
    write(
        &source,
        "QuestData/000700.quest",
        r#"<Quest><Task><Header><Id>8</Id></Header>
        <Body><오브젝트Id>9101</오브젝트Id></Body></Task></Quest>"#,
    );
    write(
        &source,
        "TerritoryData_77.xml",
        r#"<TerritoryData>
        <Territory id="456"><Npc npcTemplateId="1" spawnCount="1" alertRadius="200" returnDistance="99999999"/>
        <Npc npcTemplateId="1" spawnCount="2" alertRadius="200" returnDistance="100000000"/>
        <Npc npcTemplateId="3" spawnCount="1" alertRadius="200" returnDistance="500"/>
        <Npc npcTemplateId="3" spawnCount="1" alertRadius="300" returnDistance="500"/></Territory>
    </TerritoryData>"#,
    );
    write(
        &source,
        "TeleportData.xml",
        r#"<TeleportData>
        <Teleport uniqueId="900" continentId="20" pos="1,2,3" dir="180"/>
        <Teleport uniqueId="901" continentId="21" pos="1,2,3"/>
    </TeleportData>"#,
    );
    write(
        &source,
        "WorkObjectData.xml",
        r#"<WorkObjectData>
        <WorkObject templateId="9101" isForQuestId="700" firstTaskId="8" lastTaskId="8">
            <WorkGroup><Work type="teleport" teleportId="900" pcDespawnScriptId="7"/>
            <Work type="item" itemId="88" amountMin="2" amountMax="2"/></WorkGroup>
        </WorkObject>
        <WorkObject templateId="9102" isForQuestId="700" firstTaskId="5" lastTaskId="5">
            <WorkGroup prob="0.5"><Work type="npc" huntingZoneId="77" territoryId="456" distMin="2" distMax="5"/></WorkGroup>
            <WorkGroup prob="0.5"><Work type="abnormality" abnormalityId="600" maxRadius="15"/></WorkGroup>
        </WorkObject>
        <WorkObject templateId="9103" isForQuestId="700" firstTaskId="5" lastTaskId="5">
            <WorkGroup><Work type="teleport" teleportId="901"/></WorkGroup>
        </WorkObject>
        <WorkObject templateId="9104" isForQuestId="700" firstTaskId="5" lastTaskId="5">
            <WorkGroup><Work type="item" itemId="88" amountMin="1" amountMax="2"/></WorkGroup>
        </WorkObject>
    </WorkObjectData>"#,
    );

    let output_path = temp.path().join("output/world.json");
    let import = || {
        Command::new(env!("CARGO_BIN_EXE_tera-datacenter"))
            .arg("import-world-content")
            .arg("--input")
            .arg(&source)
            .arg("--catalog")
            .arg(&catalog)
            .arg("--output")
            .arg(&output_path)
            .output()
            .unwrap()
    };
    let result = import();
    assert!(
        result.status.success(),
        "{}",
        String::from_utf8_lossy(&result.stderr)
    );
    let report: Value = serde_json::from_slice(&result.stdout).unwrap();
    assert_eq!(
        report,
        serde_json::json!({
            "added_npc_phases":1,"added_npc_placements":0,"added_npc_random_moves":1,"added_npc_combat_profiles":1,
            "added_perception_profiles":1,"added_work_effects":2,"added_work_headings":1,
            "added_quest_movies":0,"added_quest_teleports":0,"added_quest_item_uses":0,
            "skipped_npc_phases":1,"incompatible_work_templates":[9103],
            "remapped_work_windows":[9101],"unsupported_work_effects":[9104]
        })
    );
    let output = fs::read(&output_path).unwrap();
    let content: Value = serde_json::from_slice(&output).unwrap();
    assert_eq!(
        content["npcRandomMoves"],
        serde_json::json!([{
            "npc": {"huntingZoneId": 77, "templateId": 3},
            "checkIntervalMs": 5000, "moveProbability": 0.5, "socialProbability": 0.3,
            "minDistance": 50.0, "maxDistance": 150.0, "radius": 200.0, "socials": [2, 3]
        }])
    );
    let phase = content["npcPhases"]
        .as_array()
        .unwrap()
        .iter()
        .find(|row| row["npc"]["huntingZoneId"] == 77)
        .unwrap();
    assert_eq!(phase["hideAfterTask"], true);
    let weighted = content["workEffects"]
        .as_array()
        .unwrap()
        .iter()
        .find(|row| row["templateId"] == 9102)
        .unwrap();
    assert_eq!(weighted["outcomes"][0]["spawns"][0]["count"], 3);
    assert_eq!(weighted["outcomes"][1]["abnormalities"][0]["id"], 600);
    let mut runtime = RuntimeCatalog::from_cache(&catalog).unwrap();
    runtime.load_world_content(&output_path).unwrap();
    let ai = runtime
        .combat
        .npc(tera_datacenter::QuestNpc {
            hunting_zone_id: 77,
            template_id: 3,
        })
        .unwrap()
        .behavior
        .combat_ai
        .as_ref()
        .unwrap();
    assert_eq!(ai.attacks.len(), 1);
    assert!(matches!(
        ai.attacks[0].conditions.as_slice(),
        [tera_datacenter::NpcAiCondition::CombatTimeBelow(15_000)]
    ));
    assert_eq!(ai.attacks[0].cooldown_ms, 20_000);
    let work = runtime.work_object(9101).unwrap();
    assert_eq!(
        runtime.work_object_heading(9101, work.locations[0]),
        Some(16384)
    );
    assert_eq!(runtime.work_object_heading(9101, work.locations[1]), None);
    assert_eq!(
        (work.teleport_id, work.teleport_heading),
        (900, Some(i16::MIN))
    );
    assert_eq!(
        (work.grant_items[0].item_id, work.grant_items[0].amount),
        (88, 2)
    );
    assert!(import().status.success());
    assert_eq!(fs::read(&output_path).unwrap(), output);
    write(&source, "WorkObjectData.xml", "<unclosed>");
    assert!(!import().status.success());
    assert_eq!(fs::read(&output_path).unwrap(), output);
}

#[test]
fn imports_movie_teleport_and_item_use_tasks_that_gf_ships_empty() {
    let temp = tempfile::tempdir().unwrap();
    let source = temp.path().join("source");
    let catalog = temp.path().join("catalog");
    fs::create_dir_all(source.join("QuestData")).unwrap();
    fs::create_dir_all(&catalog).unwrap();
    for (name, content) in [
        ("teleports.json", "[]"),
        ("abnormalities.json", "[]"),
        ("npc_skills.json", "[]"),
        ("work_objects.json", "[]"),
        (
            "npcs.tsv",
            "hunting_zone_id	template_id	shape_id	level	max_hp	scale	villager	name
",
        ),
    ] {
        write(&catalog, name, content);
    }
    write(&source, "TeleportData.xml", "<TeleportData />");
    write(&source, "WorkObjectData.xml", "<WorkObjectData />");
    // Tasks 1-4 have no kind in GF; task 5 is already a GF task and keeps its own definition.
    write(
        &catalog,
        "quests.json",
        r#"[{"QuestId":800,"IsMission":false,"Tasks":[
            {"Id":1,"NextId":2,"Kind":0},{"Id":2,"NextId":3,"Kind":0},
            {"Id":3,"NextId":4,"Kind":0},{"Id":4,"NextId":5,"Kind":0},
            {"Id":5,"Kind":1,"Objectives":[{"Targets":[{"HuntingZoneId":1,"TemplateId":2}],"RequiredCount":1}]}
        ]}]"#,
    );
    write(
        &source.join("QuestData"),
        "000800.quest",
        r#"<?xml version="1.0" encoding="utf-8"?>
<Quest id="800"><Tasks>
  <Task id="1"><Header><Id>1</Id><이름>동영상재생Task</이름></Header><Body><동영상Id>3004</동영상Id></Body></Task>
  <Task id="2"><Header><Id>2</Id><이름>텔레포트Task</이름></Header>
    <Body><대륙Id>5</대륙Id><좌표>29295,12756,-1923</좌표><방향>3640</방향></Body></Task>
  <Task id="3"><Header><Id>3</Id><이름>아이템사용Task</이름></Header>
    <Body><아이템지정><아이템지정><아이템Id>81258</아이템Id><사용횟수>1</사용횟수></아이템지정></아이템지정></Body></Task>
  <Task id="4"><Header><Id>4</Id><이름>호위Task</이름></Header><Body /></Task>
  <Task id="5"><Header><Id>5</Id><이름>동영상재생Task</이름></Header><Body><동영상Id>9999</동영상Id></Body></Task>
</Tasks></Quest>"#,
    );
    let output = temp.path().join("world.json");
    let tables = temp.path().join("tables");
    let status = Command::new(env!("CARGO_BIN_EXE_tera-datacenter"))
        .arg("import-world-content")
        .arg("--input")
        .arg(&source)
        .arg("--catalog")
        .arg(&catalog)
        .arg("--output")
        .arg(&output)
        .arg("--tables")
        .arg(&tables)
        .output()
        .unwrap();
    assert!(
        status.status.success(),
        "{}",
        String::from_utf8_lossy(&status.stderr)
    );
    let world: Value = serde_json::from_slice(&fs::read(&output).unwrap()).unwrap();
    // The compact tables rebuild the same document.
    let rebuilt = tera_datacenter::world_tables::read_dir(&tables).unwrap();
    for (section, entries) in world.as_object().unwrap() {
        assert_eq!(&rebuilt[section], entries, "{section}");
    }
    let check = Command::new(env!("CARGO_BIN_EXE_tera-datacenter"))
        .args(["world-tables", "--check", "--input"])
        .arg(&output)
        .arg("--output")
        .arg(&tables)
        .output()
        .unwrap();
    assert!(
        check.status.success(),
        "{}",
        String::from_utf8_lossy(&check.stderr)
    );
    let quest = world["instanceQuests"]
        .as_array()
        .unwrap()
        .iter()
        .find(|entry| entry["questId"] == 800)
        .unwrap();
    let stages = quest["stages"].as_array().unwrap();
    assert_eq!(stages.len(), 3, "{stages:?}");
    assert_eq!(stages[0]["movieId"], 3004);
    assert_eq!(stages[1]["destination"]["zoneId"], 5);
    assert_eq!(stages[1]["destination"]["x"], 29295.0);
    // 3640 degrees wraps to 40 degrees.
    assert_eq!(stages[1]["arrivalHeading"], 7281);
    assert_eq!(stages[2]["useItemId"], 81258);

    let mut loaded = RuntimeCatalog::from_cache(&catalog).unwrap();
    loaded.load_world_content(&output).unwrap();
    let quest = loaded.quest(800).unwrap();
    assert_eq!(
        (1..=5)
            .map(|id| quest.task(id).unwrap().kind())
            .collect::<Vec<_>>(),
        [9, 10, 6, 0, 1]
    );
}

#[test]
fn an_npc_the_hide_task_targets_hides_after_that_task() {
    let temp = tempfile::tempdir().unwrap();
    let source = temp.path().join("source");
    let catalog = temp.path().join("catalog");
    fs::create_dir_all(&source).unwrap();
    fs::create_dir_all(&catalog).unwrap();
    for (name, content) in [
        ("teleports.json", "[]"),
        ("abnormalities.json", "[]"),
        ("npc_skills.json", "[]"),
        ("work_objects.json", "[]"),
        (
            "npcs.tsv",
            "hunting_zone_id\ttemplate_id\tshape_id\tlevel\tmax_hp\tscale\tvillager\tname\n\
             90\t1\t41\t1\t100\t1\t1\tSapling\n\
             90\t2\t42\t1\t100\t1\t1\tLater\n",
        ),
    ] {
        write(&catalog, name, content);
    }
    // Task 2 talks to NPC 1, the NPC the historical row hides at task 2. NPC 2 is the target of
    // task 3, after its hide task, so its row stays rejected.
    write(
        &catalog,
        "quests.json",
        r#"[{"QuestId":900,"IsMission":false,"Tasks":[
            {"Id":1,"NextId":2,"Kind":1,"Objectives":[{"Targets":[{"HuntingZoneId":90,"TemplateId":3}],"RequiredCount":1}]},
            {"Id":2,"NextId":3,"Kind":1,"Objectives":[{"Targets":[{"HuntingZoneId":90,"TemplateId":1}],"RequiredCount":1}]},
            {"Id":3,"Kind":1,"Objectives":[{"Targets":[{"HuntingZoneId":90,"TemplateId":2}],"RequiredCount":1}]}
        ]}]"#,
    );
    write(&source, "TeleportData.xml", "<TeleportData />");
    write(&source, "WorkObjectData.xml", "<WorkObjectData />");
    write(
        &source,
        "NpcData_90.xml",
        r#"<NpcData>
        <Template id="1" shapeId="41" hideQuestId="900" hideQuestTaskId="2"/>
        <Template id="2" shapeId="42" hideQuestId="900" hideQuestTaskId="2"/>
    </NpcData>"#,
    );
    let output = temp.path().join("world.json");
    let result = Command::new(env!("CARGO_BIN_EXE_tera-datacenter"))
        .args(["import-world-content", "--input"])
        .arg(&source)
        .arg("--catalog")
        .arg(&catalog)
        .arg("--output")
        .arg(&output)
        .output()
        .unwrap();
    assert!(
        result.status.success(),
        "{}",
        String::from_utf8_lossy(&result.stderr)
    );
    let world: Value = serde_json::from_slice(&fs::read(&output).unwrap()).unwrap();
    let phases: Vec<&Value> = world["npcPhases"]
        .as_array()
        .unwrap()
        .iter()
        .filter(|phase| phase["npc"]["huntingZoneId"] == 90)
        .collect();
    assert_eq!(phases.len(), 1, "{phases:?}");
    assert_eq!(phases[0]["npc"]["templateId"], 1);
    assert_eq!(phases[0]["hide"]["taskId"], 2);
    assert_eq!(phases[0]["hideAfterTask"], true);
}

#[test]
fn monster_loot_shares_identical_item_lists() {
    let temp = tempfile::tempdir().unwrap();
    let source = temp.path().join("source");
    let catalog = temp.path().join("catalog");
    fs::create_dir_all(source.join("CompensationData")).unwrap();
    fs::create_dir_all(&catalog).unwrap();
    for (name, content) in [
        ("teleports.json", "[]"),
        ("abnormalities.json", "[]"),
        ("npc_skills.json", "[]"),
        ("work_objects.json", "[]"),
        ("quests.json", "[]"),
        (
            "npcs.tsv",
            "hunting_zone_id\ttemplate_id\tshape_id\tlevel\tmax_hp\tscale\tvillager\tname\n\
             91\t1\t41\t5\t100\t1\t0\tWolf\n\
             91\t2\t42\t5\t100\t1\t0\tBear\n",
        ),
    ] {
        write(&catalog, name, content);
    }
    write(&source, "TeleportData.xml", "<TeleportData />");
    write(&source, "WorkObjectData.xml", "<WorkObjectData />");
    // Both NPCs repeat the same mote bag; only the wolf drops gold. NPC 3 is not in the catalog.
    write(
        &source.join("CompensationData"),
        "ECompensation_91.xml",
        r#"<ECompensationData huntingZoneId="91">
        <Compensation npcTemplateId="1">
            <GoldBag probability="0.25" min="10" max="20" />
            <ItemBag probability="0.5">
                <Item templateId="8001" min="1" max="1" probability="0.7" />
                <Item templateId="8002" min="1" max="1" probability="0.3" />
            </ItemBag>
        </Compensation>
        <Compensation npcTemplateId="2">
            <ItemBag probability="0.00001">
                <Item templateId="8001" min="1" max="1" probability="0.7" />
                <Item templateId="8002" min="1" max="1" probability="0.3" />
            </ItemBag>
        </Compensation>
        <Compensation npcTemplateId="3">
            <ItemBag probability="1"><Item templateId="1" probability="1" /></ItemBag>
        </Compensation>
    </ECompensationData>"#,
    );
    let output = temp.path().join("world.json");
    let result = Command::new(env!("CARGO_BIN_EXE_tera-datacenter"))
        .args(["import-world-content", "--input"])
        .arg(&source)
        .arg("--catalog")
        .arg(&catalog)
        .arg("--output")
        .arg(&output)
        .output()
        .unwrap();
    assert!(
        result.status.success(),
        "{}",
        String::from_utf8_lossy(&result.stderr)
    );
    let world: Value = serde_json::from_slice(&fs::read(&output).unwrap()).unwrap();
    let bags = world["lootBags"].as_array().unwrap();
    assert_eq!(bags.len(), 2, "{bags:?}");
    assert_eq!(bags[0]["items"][0]["itemId"], 20_000_000);
    assert_eq!(bags[1]["items"][1]["weightBp"], 3000);
    let loot = world["npcLoot"].as_array().unwrap();
    assert_eq!(loot.len(), 2, "{loot:?}");
    assert_eq!(
        loot[0]["bags"][0],
        serde_json::json!({"chanceBp": 2500, "bag": 1})
    );
    assert_eq!(
        loot[0]["bags"][1],
        serde_json::json!({"chanceBp": 5000, "bag": 2})
    );
    // The tiny chance keeps one basis point and shares the wolf's list.
    assert_eq!(
        loot[1]["bags"][0],
        serde_json::json!({"chanceBp": 1, "bag": 2})
    );

    let mut loaded = RuntimeCatalog::from_cache(&catalog).unwrap();
    loaded.load_world_content(&output).unwrap();
    let wolf = loaded
        .combat
        .npc(tera_datacenter::QuestNpc {
            hunting_zone_id: 91,
            template_id: 1,
        })
        .unwrap();
    assert_eq!(wolf.loot_bags.len(), 2);
    assert_eq!(wolf.loot_bags[1].items.len(), 2);
}
