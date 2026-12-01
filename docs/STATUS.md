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
| `Tera.Launcher` | Verified (Live) | Borderless WebView2 desktop launcher with `WM_COPYDATA` IPC (`LAUNCHER_CLASS`), Protobuf `ServerList`, GM Console, and live IPC logs. |
| `Tera.Server` (Transport & Lobby) | Verified (Live) | Encrypted handshake, `C_CHECK_VERSION`, `C_LOGIN_ARBITER`, character creation/selection/deletion, and world entry (`S_LOGIN`, `S_LOAD_TOPO`, `S_SPAWN_ME`). |
| `Tera.DataCenter` | Verified (Local Artifact) | Decrypts `DataCenter_Final_EUR.dat` v387463 and caches 102 skill sets, 25,979 NPCs, 42,002 spawns, 2,591 quests, and 1,337 curated shop items (`VIPShop` + `StyleShopItemList`). The task reader recognized 3,082 single-NPC visit tasks and 980 kill tasks without unsupported conditions. |
| `Tera.Database` | Verified (Unit + Headless) | Tests cover account slot limits, logout snapshots, inventory capacity, persisted equipment, per-objective quest counters, and atomic quest turn-in rewards. Existing local SQLite data loaded at startup. |
| `Tera.Protocol` | Verified (Unit + Live) | 2,156 GF `115.02` opcodes registered and 187 with routes/send sites. Live traces confirm NPC contact, dialog events and selections, bag drag, collection, and the web shop request. Headless coverage includes inventory sort, shop contract replies, skill cooldowns, per-NPC marker updates, crests, tooltips, item level, blocklist enforcement, and native party contracts/leader transfer. |
| World Session Lifecycle | Verified (Headless) | Single character reservation, visibility after topology acknowledgement, same-zone reload, position validation, lobby return, party cleanup, and disconnect persistence. |
| Gameplay Systems (Combat, Loot, Quests, Social) | Verified (Partial Headless) | Encrypted loopback tests cover damage, NPC chase, viewer-scoped death/respawn, player death and revive, equipment persistence, contested loot, objective-specific quest progression, and quest marker coordinates. Official-client gameplay verification is pending. |
| `Tera.Portal` | Scaffolded | Serves `/serverlist.xml` and `/health` on `http://127.0.0.1:8080`. |

## Verification on 2026-12-01

- The solution built with zero warnings and errors. All **39 tests** passed (`Tera.Crypto.Tests` 7, `Tera.DataCenter.Tests` 2, `Tera.Protocol.Tests` 30).
- Refactored `CombatHandlers` into partial files (`CombatHandlers.cs`, `CombatHandlers.Progression.cs`, `CombatHandlers.NpcCombat.cs`), persisted active crests and blocked users in SQLite, parsed linked glyph arrays in `C_CREST_APPLY_LIST`, added level/gold validation in `C_SKILL_LEARN_REQUEST`, wired `C_CHANGE_PARTY_MANAGER` leadership transfer + party invite cancellation/expiry + blocklist enforcement, and synced equipped gear stats, item level, crests, and blocklist on world entry and equip/unequip (verified with encrypted loopback tests).
- Implemented `S_SHOW_ITEM_TOOLTIP.18` for inventory/equipment hover tooltips (`C_SHOW_ITEM_TOOLTIP_EX`), `S_SKILL_LIST` `Union` field fix + auto-dismount on combat/hit, equipped gear stat bonuses (`BonusAttack`/`BonusDefense`), `S_SKILL_LEARN_LIST` + `C_SKILL_LEARN_REQUEST`/`S_SKILL_LEARN_RESULT`, and native party invite contracts (`C_REQUEST_CONTRACT` type 4 + `C_ACCEPT_CONTRACT`/`C_REJECT_CONTRACT`).
- Implemented DataCenter-driven combat hitboxes (`AttackRange`/`AttackAngle`/`OffsetDistance`) + `<Targeting time="...">` hit timing + `C_NOTIFY_LOCATION_IN_ACTION`, `NpcSkillData` telegraph durations & dodgeable impact windows + `S_EACH_SKILL_RESULT` on mob hits, `S_USER_STATUS` combat stance, progressive XP curve + level-diff scaling, periodic position persistence + shutdown flush, `C_SAVE_CLIENT_USER_SETTING` / `S_LOAD_CLIENT_USER_SETTING` hotbar persistence, `S_START_COOLTIME_ITEM`, per-character learned Riding Skill mounts (`character_learned_skills` -> `S_SKILL_LIST` Ride tab + `C_START_SKILL` mount toggle), and starter class weapons/armor (`CreateCharData` IDs).
- Remaining live-client verification & `S_SHOW_ITEM_TOOLTIP` serializer extraction are tracked in [Roadmap](../ROADMAP.md).
- Earlier on 2026-12-01: The GF desktop client completed Sticky Grass, used the quest recipe, interacted with the work object, entered zone `9827`, and turned in `59902`. The client sent nine 44-byte bag drags and received snapshots. SQLite confirmed the quest completion. [Dialogue, collection, and inventory evidence](PROTOCOL.md#npc-dialogue-collection-and-inventory-movement)
- Encrypted tests verify the saved collection step, recipe and delivery, teleport, and rejection of a territory visit outside its height bounds. A separate run with the real GF catalog and a disposable database completed `59902`, `59903`, and `59904` in sequence.

## Verification on 2026-11-30

- Executable and DataCenter SHA-256 values matched this page. The headless server loaded DataCenter v387463 and answered the localhost GM status endpoint using the existing development database.
- The solution builds with zero warnings and errors, and all 32 tests pass. Encrypted TCP tests cover the local shop, timed skill rejection and recharge, and quest marker updates through turn-in.
- A separate encrypted smoke test with the real catalog completed quest `59901` and received achievement `5991`. The compiled catalog contains 2,743 achievements and 122 single-quest completion rules.
- The desktop client gathered the bark and reached the delivery step. It displayed a zero sample count and unresolved keyboard shortcut labels. Local GF movie inspection identified the label separator, and static analysis of the older TW server identified the selection offsets and objective-count encoding.
- The real-catalog smoke test checks the start and stop of collection motion, one sample in the delivery tracker, 28-byte dialog selection, and persistent completion. After deployment, the GF desktop client completed quest `59901` with Glennock and accepted `59902`. SQLite recorded the completed row and timestamp, and the server sent the achievement and level updates. Rendering and native shop panels remain under investigation.
- An additional encrypted smoke test used the real local catalog and a disposable SQLite database. World entry sent six nearby NPC spawns, contact with the declared quest NPC advanced only task 1 of quest 59901, and the server returned the client to the lobby.
- Client analysis and the remaining packet questions are recorded in [Protocol](PROTOCOL.md#5-client-evidence-and-headless-coverage).
- Ghidra established the TW `100.02` category and product stream layouts. The verified GF `115.02` client movie exposes tabs, filters, pagination, and item details. Encrypted loopback verifies the `!tikat` contract replacement and empty catalog stream. GF desktop rendering and populated catalogs remain open. [Native store evidence](PROTOCOL.md#native-store-wire-layouts-in-tw-10002)
- Cache schema 6 holds 46,835 GF character-template skill records, including 24,985 with an MP cost. It indexes default redirects and immediate invulnerability windows, plus the mission category for quest markers. The new build started with the existing SQLite database. [Cooldown and marker evidence](PROTOCOL.md#skill-cooldowns-and-npc-quest-markers)
- The GF desktop retest observed MP and cooldown updates for accepted Glaiver casts, seven early recast rejections, and mission marker 11 sent for Anya. The client rendering result remains open.
