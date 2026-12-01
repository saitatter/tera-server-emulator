# Research & Implementation Status

## Verified Target Client

| Field | Value |
| :--- | :--- |
| Region / Build | Gameforge EU `115.02` (final official PC build, x64) |
| Executable | `Client\Binaries\TERA.exe` (PE32+ x64, 24,069,176 bytes, packed on disk) |
| `TERA.exe` SHA-256 | `9fe1a5d6e53a89cca11cb9ea8eb2378e89984edd202cd4ea7e5be0fa71534b95` |
| DataCenter | `Client\S1Game\S1Data\DataCenter_Final_EUR.dat` (64,141,378 bytes) |
| `DataCenter_Final_EUR.dat` SHA-256 | `8d08c8e2a8db146fea9ef2732ab8a48646b3ac836e81359b211a888c1409174e` |
| DataCenter Revision | `387463` (651 sheet types, 86 element segments, 286 attribute segments) |
| DataCenter AES-128-CFB Key | `3347A174F9040D4768A0B05558DC866B` (RVA `0x11F4AF4`) |
| DataCenter AES-128-CFB IV | `E490562821AF3E1176C98D3CB9EC4601` (RVA `0x11F4AF4`) |

## Component Status

| Component | Status | Notes |
| :--- | :--- | :--- |
| `Tera.Crypto` | Verified | SHA-0 matches FIPS 180 vectors; Pike cipher matches known keystream vectors; bidirectional session crypto tested (7/7 tests). |
| `Tera.Launcher` | Verified (Build + IPC) | Native Avalonia UI desktop launcher (Arborea cyan/gold theme) with release changelog, server probe, 1–4 client multiboxing (per-PID `WM_COPYDATA` IPC + mutex release + window tiling), GM Console, and live IPC logs. |
| `Tera.Server` (Transport & Lobby) | Verified (Live) | Encrypted handshake, `C_CHECK_VERSION`, `C_LOGIN_ARBITER`, character creation/selection/deletion, and world entry (`S_LOGIN`, `S_LOAD_TOPO`, `S_SPAWN_ME`). |
| `Tera.DataCenter` | Verified (Local Artifact) | Decrypts `DataCenter_Final_EUR.dat` v387463 and caches 102 skill sets, 25,979 NPCs, 42,002 spawns, 2,591 quests, and 1,337 curated shop items (`VIPShop` + `StyleShopItemList`). The task reader recognized 3,082 single-NPC visit tasks and 980 kill tasks without unsupported conditions. |
| `Tera.Database` | Verified (Unit + Headless) | Tests cover account slot limits, logout snapshots, inventory capacity, persisted equipment, per-objective quest counters, and atomic quest turn-in rewards. Existing local SQLite data loaded at startup. |
| `Tera.Protocol` | Verified (Unit + Live) | 2,156 GF `115.02` opcodes registered and 199 with routes/send sites. Live traces confirm NPC contact, dialog events and selections, bag drag, collection, and the web shop request. Headless coverage includes inventory sort, shop contract replies, skill cooldowns, per-NPC marker updates, crests, tooltips, item level, blocklist enforcement, and native party contracts/leader transfer. |
| World Session Lifecycle | Verified (Headless) | Single character reservation, visibility after topology acknowledgement, same-zone reload, position validation, lobby return, party cleanup, and disconnect persistence. |
| Gameplay Systems (Combat, Loot, Quests, Social) | Verified (Partial Headless) | Encrypted loopback tests cover damage, NPC chase, viewer-scoped death/respawn, player death and revive, equipment persistence, contested loot, objective-specific quest progression, and quest marker coordinates. Official-client gameplay verification is pending. |
| `Tera.Portal` | Scaffolded | Serves `/serverlist.xml` and `/health` on `http://127.0.0.1:8080`. |

## Gameplay Fidelity Audit

The audit compares emulator commit `62d640f` with the installed GF client and DataCenter. Both hashes matched the table above. A fresh export of DataCenter revision `387463` with cache schema 14 classified **2,822 of 7,094 tasks** as unsupported across 1,619 quests. That count measures the parser's coverage. Encrypted loopback verifies the simplified quest path, and the live desktop evidence covers the tutorial through `59902`. The quest, combat and service gaps below still apply after the party, visibility and critter updates in `1af4a4f`.

| Area | GF evidence | Emulator behavior at the audit baseline |
| :--- | :--- | :--- |
| Stepstone story progression | Quest `59906` declares a territory-entry start condition `828:82800128`, a separate movement objective `828:82800127`, then dialogue, kills, a movie, and a teleport. The client data identifies the task types and later tracker destination. The movie ID and exact arrival pose for these task effects still need GF confirmation. | Accepts a no-NPC follow-up on prerequisite completion. It advances all `Unsupported` tasks, including movement, movie, and teleport steps. Its travel fallback infers a destination from a later tracker position. Login quest synchronization can advance a step without applying the inferred travel. |
| Encounter scope | The catalog contains one boss placement (`828:5000`), seven `828:5006` placements, and ten `828:5011` placements in zone `9828`. Quest goals refer to these templates at different steps. | Loads these placements with the ordinary shared zone population. Players in the same zone share NPC state. The generic quest spawn fallback only adds templates missing from the static index and has no encounter wave or cleanup state. |
| Damage and NPC simulation | GF `SkillData` provides stages and targeting rows. The projectile start/end schemas are defined locally. | Uses one hit time and an aggregate hit area per skill with a common damage and critical-hit formula. Projectile hit reports are routed without a server-side launch record. NPCs aggro on hit, chase in straight lines, pick an attack skill at random, and use a common leash and respawn timer. |
| XP, rewards, and loot | GF `QuestCompensationData` includes reward groups for every quest in `59901`–`59906`, with two groups for `59904`. The catalog already reads NPC XP from `NpcData`. | Quest previews and completion use formula XP and gold. Level thresholds remain formula-based. Monster loot uses formula gold and a potion roll, with pickup based on zone and range. |
| Player services | The GF registry maps merchant basket and commit requests, companion lifecycle requests, and equipment progression requests. GF DataCenter includes companion and equipment progression sheets. | The embedded web shop grants items locally, while native shop contracts stream empty catalogs. NPC merchant transactions, pets and partners, enchanting, and broker transactions have no gameplay implementation. Revive supports type 0 in place. |

The [roadmap](../ROADMAP.md#phase-6--gameplay-fidelity) gives the implementation order. [Protocol evidence](PROTOCOL.md#gameplay-fidelity-evidence) records the current wire and test boundaries.

## Configurable Gameplay Runtime

- Original quest definitions can use territory triggers, acknowledgement-gated movies, durable teleport steps, and private encounters with delayed spawns and phase cleanup. Unknown steps remain active. The shipped GF data still needs confirmed effect parameters for the later Stepstone quests.
- Player and NPC skills resolve separate hit timings and areas. Configured player skills can share cooldowns, launch server-resolved projectiles, and set damage and critical behavior. NPCs can use configured perception, leash, respawn and attack rules, plus top-down obstacle navigation.
- The runtime reads GF normal and class-filtered quest compensation groups. Stage and final rewards commit with quest and inventory changes. Local rules can set XP requirements, loot tables, pickup reservations, and nearby party credit.
- The schema-15 export and reload verified 1,688 normal reward groups and multiple impact times for 15,374 player skill rows and 13,421 NPC skill rows in the local GF DataCenter.
- Configured gathering, crafting, merchant, companion, revive, upgrade, vault and broker flows use the [local rules and commands](ARCHITECTURE.md#local-gameplay-rules). Native GF merchant, companion, crafting, enchanting, storage and broker panels remain open for protocol and desktop verification.
- The Release build succeeded with zero warnings and errors. All 47 tests passed. New encrypted cases exercise teleport resumption, separate territory starts, gathering and cooldown, multi-impact combat, projectile launch and expiry, party rewards, pickup reservations, services, and configured revive.

## Verification on 2026-12-01

- Protocol, appearance, persistence, and social audit updates passed all **66** Release tests (`Tera.Crypto.Tests` 7, `Tera.DataCenter.Tests` 2, `Tera.Protocol.Tests` 57) with zero warnings and errors: verified `S_SHOW_HP.3`, `S_CREATURE_CHANGE_HP.6`, aligned GF `115.02` client wire layouts, `S_USER_EXTERNAL_CHANGE` + peer gear in `S_SPAWN_USER`, SQLite PRAGMAs + direct `ICharacterSettingsStore` injection, chat channel routing, party vitals sync, persisted visited sections, and tick-driven abnormality refresh/expiry.
- The native mapping follow-up passed 61 Release tests. Encrypted loopback covers endpoint decoding, non-owner and repeated projectile reports, dash blockers, work scripts, and fresh markers after kill objectives and turn-in. GF schema 19 smoke sessions verified the doll's script and teleport, and confirmed that goats are phased out after quest completion. Desktop visuals and live hit-report reconciliation remain open. [Protocol evidence](PROTOCOL.md#native-mapping-follow-up)
- A disposable encrypted session with GF DataCenter revision `387463` verified the Fireball launch and single-target hit, the position retained at Backstep's action end, ten noncombat goats, and work-object activation and travel through the doll's visible NPC. Release passed all 58 tests. Desktop rendering and the Backstep request sequence remain open. [Protocol evidence](PROTOCOL.md#projectile-dash-and-work-object-evidence)
- The second desktop report reproduced one-way peer visibility and missing cooldown sweeps on the previous build. The follow-up passed 56 Release tests and an encrypted GF DataCenter smoke for Zo-Zo placement and interaction, Torn Zo-Zo phasing, abandonment, the level 1 Sorcerer passive, and its 5,000 ms skill timer. Both desktop views, the party panel, the skill labels and sweeps, and the Add to Quest Tracker click remain open for desktop observation. [Follow-up protocol evidence](PROTOCOL.md#desktop-follow-up-evidence)
- Desktop regression fixes passed all 51 Release tests. The client and DataCenter hashes matched. Encrypted TCP checks cover receiver-specific peer rebuild order, packed cooldown and rejection IDs, rejected skill releases, passive critter damage, saved mission history, and the active toy-delivery NPC. A disposable run with the local GF DataCenter completed `59902` from the gathering step and reported both completed missions. Desktop rendering and cooldown sweeps await a live retest. [Regression evidence](PROTOCOL.md#desktop-regression-evidence)
- The audit build succeeded in Release with zero warnings and errors. All **41 tests** passed (`Tera.Crypto.Tests` 7, `Tera.DataCenter.Tests` 2, `Tera.Protocol.Tests` 32).
- Completed solution-wide modularization: `SqliteDatabase` + `SqliteCharacterSettingsStore`, `GameDataCatalog` partial split (`Cache`/`Extraction`), `Resources/shop.html` embedded asset, `PlayerState` extraction from `ClientSession`, `QuestHandlers.Markers.cs` & `InventoryHandlers.Loot.cs` splits, `PacketGenerator` `Decode()` support for `array<T>` packets, and `LoopbackTestHarness.cs` + `ProgressionAndSocialLoopbackTests.cs`.
- Implemented `S_SHOW_ITEM_TOOLTIP.18` for inventory/equipment hover tooltips (`C_SHOW_ITEM_TOOLTIP_EX`), `S_SKILL_LIST` `Union` field fix + auto-dismount on combat/hit, equipped gear stat bonuses (`BonusAttack`/`BonusDefense`), `S_SKILL_LEARN_LIST` + `C_SKILL_LEARN_REQUEST`/`S_SKILL_LEARN_RESULT`, and native party invite contracts (`C_REQUEST_CONTRACT` type 4 + `C_ACCEPT_CONTRACT`/`C_REJECT_CONTRACT`).
- Implemented DataCenter-driven combat hitboxes (`AttackRange`/`AttackAngle`/`OffsetDistance`) + `<Targeting time="...">` hit timing + `C_NOTIFY_LOCATION_IN_ACTION`, `NpcSkillData` telegraph durations & dodgeable impact windows + `S_EACH_SKILL_RESULT` on mob hits, `S_USER_STATUS` combat stance, progressive XP curve + level-diff scaling, periodic position persistence + shutdown flush, `C_SAVE_CLIENT_USER_SETTING` / `S_LOAD_CLIENT_USER_SETTING` hotbar persistence, `S_START_COOLTIME_ITEM`, per-character learned Riding Skill mounts (`character_learned_skills` -> `S_SKILL_LIST` Ride tab + `C_START_SKILL` mount toggle), and starter class weapons/armor (`CreateCharData` IDs).
- Remaining desktop verification, including the generated `S_SHOW_ITEM_TOOLTIP` serializer, is tracked in [Roadmap](../ROADMAP.md).
- Earlier on 2026-12-01: The GF desktop client completed Sticky Grass, used the quest recipe, interacted with the work object, entered zone `9827`, and turned in `59902`. The client sent nine 44-byte bag drags and received snapshots. SQLite confirmed the quest completion. [Dialogue, collection, and inventory evidence](PROTOCOL.md#npc-dialogue-collection-and-inventory-movement)
- Encrypted tests verify the saved collection step, recipe and delivery, teleport, and rejection of a territory visit outside its height bounds. A separate run with the real GF catalog and a disposable database completed `59902`, `59903`, and `59904` in sequence.

## Verification on 2026-11-30

- Executable and DataCenter SHA-256 values matched this page. The headless server loaded DataCenter v387463 and answered the localhost GM status endpoint using the existing development database.
- The solution builds with zero warnings and errors, and all 32 tests pass. Encrypted TCP tests cover the local shop, timed skill rejection and recharge, and quest marker updates through turn-in.
- A separate encrypted smoke test with the real catalog completed quest `59901` and received achievement `5991`. The compiled catalog contains 2,743 achievements and 122 single-quest completion rules.
- The desktop client gathered the bark and reached the delivery step. It displayed a zero sample count and unresolved keyboard shortcut labels. Local GF movie inspection identified the label separator, and the updated 28-byte dialog selection offsets and objective-count array encoding were implemented.
- The real-catalog smoke test checks the start and stop of collection motion, one sample in the delivery tracker, 28-byte dialog selection, and persistent completion. After deployment, the GF desktop client completed quest `59901` with Glennock and accepted `59902`. SQLite recorded the completed row and timestamp, and the server sent the achievement and level updates. Rendering and native shop panels remain under investigation.
- An additional encrypted smoke test used the real local catalog and a disposable SQLite database. World entry sent six nearby NPC spawns, contact with the declared quest NPC advanced only task 1 of quest 59901, and the server returned the client to the lobby.
- Client analysis and the remaining packet questions are recorded in [Protocol](PROTOCOL.md#5-client-evidence-and-headless-coverage).
- Native store category and product stream wire layouts are documented and implemented. The verified GF `115.02` client movie exposes tabs, filters, pagination, and item details. Encrypted loopback verifies the `!tikat` contract replacement and empty catalog stream. GF desktop rendering and populated catalogs remain open. [Native store wire layouts](PROTOCOL.md#native-store-wire-layouts)
- Cache schema 6 holds 46,835 GF character-template skill records, including 24,985 with an MP cost. It indexes default redirects and immediate invulnerability windows, plus the mission category for quest markers. The new build started with the existing SQLite database. [Cooldown and marker evidence](PROTOCOL.md#skill-cooldowns-and-npc-quest-markers)
- The GF desktop retest observed MP and cooldown updates for accepted Glaiver casts, seven early recast rejections, and mission marker 11 sent for Anya. The client rendering result remains open.
