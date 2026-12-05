# TERA Online — Offline & LAN Server Emulator (`GF 115.02` x64)

An open-source **TERA Online** PC server emulator and custom launcher written in **Rust** with a **GPUI** launcher, targeting the final official PC client (**Gameforge EU `115.02` x64**). The code is original. Curated gameplay tables in `assets/game` and `assets/world` hold balance data and world rules (NPC AI, aggro, wandering, quest phases) that the client DataCenter does not ship, taken from publicly available TERA datasheets.

Run the unmodified `TERA.exe` client locally or over LAN with native Bluehole/Pike stream cipher cryptography, typed binary packet serialization, a GPUI launcher with `WM_COPYDATA` IPC, and an automated Rust test suite.

## Rust workspace

On Windows with Rust 1.93 or later, run `cargo build --workspace --locked` and `cargo test --workspace --locked`. The Rust server supports encrypted login, character management, world visits, peer visibility and movement, chat, contacts, party rosters, persistent inventory and warehouse operations, and saved quest journals. Configured NPC actors can offer quest dialogue, accept quests, advance NPC visit and delivery tasks, and turn in quests with persistent rewards. Rust zone replication and local chat honor `TERA_SOLO_ZONES`. From an interactive Windows desktop, run `cargo run -p tera-launcher -- --client <path-to-TERA.exe>`. The launcher can start the sibling `tera-server.exe`, save the client path, and query online status on localhost. Use `TERA_SERVER_EXE` to select the server executable and `TERA_STATUS_PORT` to override port 7802. Managed server output is recorded in `data/rust_server.log`. `TERA_LOG` sets the server log filter (default `info`; for example `info,combat=debug,npc=debug`).

Rust loads the generated runtime catalog from `TERA_GAME_DATA_PATH` or `data/game_data`. The server refuses to start unless the directory has a `catalog_manifest.json` with the current catalog format. Generate the catalog with `tera-datacenter extract` and `tera-datacenter catalog` (see below) and place the output in `data/game_data`.

Rust reads optional storefront, gathering, companion and quest actor definitions from `TERA_GAMEPLAY_RULES_PATH`. Storefronts define a range in one zone and authoritative buy and sell prices. An omitted or zero price disables that direction. `QuestActors` define the NPCs Rust spawns for quest and service contact; configure positions and templates from the local normalized catalog.

```json
{
  "Storefronts": [{
    "Name": "Local Supplies",
    "ZoneId": 5,
    "Position": [100.0, 200.0, 300.0],
    "Radius": 250.0,
    "Npc": {"HuntingZoneId": 9, "TemplateId": 90},
    "Offers": [{"ItemId": 900001, "BuyPrice": 600, "SellPrice": 40}]
  }],
  "GatheringNodes": [{
    "Id": 1,
    "TemplateId": 91,
    "Position": {"ZoneId": 5, "X": 150.0, "Y": 200.0, "Z": 300.0},
    "Reward": {"ItemId": 900002, "Amount": 2},
    "PrepareMs": 3000,
    "RespawnMs": 30000
  }],
  "Companions": [{
    "ItemId": 900003,
    "Template": {"HuntingZoneId": 9, "TemplateId": 92}
  }],
  "QuestActors": [{
    "Name": "Stepstone Guide",
    "Template": {"HuntingZoneId": 9, "TemplateId": 93},
    "Position": {"ZoneId": 5, "X": 170.0, "Y": 200.0, "Z": 300.0},
    "Radius": 300.0,
    "DialogueTextId": 0,
    "Services": ["Banker", "SkillTrainer"]
  }]
}
```

The example values illustrate the file format. Configure positions, templates and items for your local catalog. Adding `Npc` lets the player open the storefront by talking to that actor. The type 9 contract also supports direct opening at an in-range storefront. Gathering uses a stable, unique node `Id` to persist each character's cooldown. `PrepareMs` and `RespawnMs` default to the values shown.

Using a configured companion item registers it and consumes one unit of the selected stack. With an actor `Template` configured, use `!companion <item-id>` to summon it, `!companion` to list registered items, or `!companion 0` to dismiss it. An actor template may specify a `ShapeId` override. Quest actors can offer banker and skill list dialog choices; quest definitions in `quests.json` provide start NPCs, objective contacts, dialogue IDs, prerequisite IDs, and rewards.

Rust accepts eligible territorial quests on world entry or when a character crosses into a configured `StartArea`. In normalized `quests.json`, a reach task uses `Kind: 8`, an `Area` polygon with vertical bounds, and an objective with matching `TerritoryId` and `RequiredCount`. Its item consumption, grants and restoration apply on step advancement. Set `AutoComplete: true` on a quest whose final reach step completes it. NPC dialog now supports offers, turn-ins, visit and delivery task credit, reward previews, class-filtered item rewards, progression and automatic follow-ups. Other scripted quest triggers, marker reconciliation and desktop parity remain in progress.

Run `cargo run -p tera-portal` for the standalone HTTP portal. The Rust DataCenter tool supports read-only inspection and raw extraction. Omit `--input` to use `TERA_DATACENTER_PATH` or the default relative client path.

```powershell
cargo run -p tera-datacenter --locked -- inspect --input "<client-DataCenter-path>"
cargo run -p tera-datacenter --release --locked -- extract --input "<client-DataCenter-path>" --output data/extracted-115-skills --sheet SkillData
```

Omit `--sheet` for a full export. Use a new directory under the ignored `data/` directory. A full export includes the unpacked image and can use several gigabytes. The file format and inventory reports are described in [DataCenter extraction](docs/ARCHITECTURE.md#datacenter-extraction).

Generate the Rust runtime catalog from a full export:

```powershell
cargo run -p tera-datacenter --release --locked -- extract --input "<client-DataCenter-path>" --output data/extracted-115
cargo run -p tera-datacenter --release --locked -- catalog --input data/extracted-115 --output data/catalog-115
```

Pass `--format xml` to `extract` for the XML representation. A full export in either format can build a runtime catalog. Use `--jobs 1` for a serial catalog build, or pass `--reuse` with a previous catalog directory to reuse a verified build.

```powershell
cargo run -p tera-datacenter --release --locked -- pack --input data/catalog-115 --output data/catalog-115-binary
$env:TERA_GAME_DATA_PATH = "data/catalog-115-binary"
```

Use `catalog --format binary` to generate the packed format directly. Pass `pack --reuse PREVIOUS_BINARY_DIRECTORY` to reuse individual unchanged binary tables after rebuilding the JSON catalog. All outputs use new directories.

Set `TERA_GAME_DATA_PATH` to `data/catalog-115` to run the Rust server with the generated catalog. See [runtime catalog generation](docs/ARCHITECTURE.md#runtime-catalog-generation).

Use the optional world-content importer to validate local XML rules against that catalog and generate the server overlay. [World-content import](docs/ARCHITECTURE.md#world-content-import)

```powershell
cargo run -p tera-datacenter --release --locked -- validate --catalog data/catalog-115
cargo run -p tera-datacenter --release --locked -- audit --input data/extracted-115 --catalog data/catalog-115 --output data/unresolved_references.json
cargo run -p tera-datacenter --release --locked -- coverage --input data/extracted-115 --catalog data/catalog-115 --output data/coverage-115
cargo run -p tera-datacenter --release --locked -- diff --old data/extracted-100 --new data/extracted-115 --sheet SkillData
```

Measure full extraction, catalog generation and catalog loading with three repeated runs. Allow about 10 GB of free space in the scratch directory for the GF image.

```powershell
cargo run -p tera-datacenter --release --locked --example benchmark -- --input "<client-DataCenter-path>" --scratch data --runs 3
```

Format Rust files with the official `cargo fmt --all`. CI checks the result with stable Rust.

## Supported Client

The emulator targets the final Gameforge EU PC build (`115.02` x64). Opcode mappings and protocol layouts are verified against this build.

| | |
| :--- | :--- |
| Build | Gameforge EU `115.02` (final official PC release, 2022-06) |
| Executable | `Client\Binaries\TERA.exe` (PE32+ x64, 24,069,176 bytes, packed on disk) |
| `TERA.exe` SHA-256 | `9fe1a5d6e53a89cca11cb9ea8eb2378e89984edd202cd4ea7e5be0fa71534b95` |
| DataCenter | `Client\S1Game\S1Data\DataCenter_Final_EUR.dat` (64,141,378 bytes) |
| `DataCenter_Final_EUR.dat` SHA-256 | `8d08c8e2a8db146fea9ef2732ab8a48646b3ac836e81359b211a888c1409174e` |

The game client and its assets are not part of this repository.

## Progress by System

<!-- PROGRESS:START -->
_Generated by `cargo run -p tera-codegen -- progress`; do not edit by hand._

**Opcodes** counts the GF `115.02` x64 opcodes of each system that the Rust server implements: a request with a registered route or a reply the server constructs. **Missing** is the number of remaining opcodes in that system. **Fields** is the share of fields in implemented packets with a recovered meaning; `Unk*` fields and `pad<N>` gaps in `schemas/*.prot` count as unknown, and implemented packets without a shared schema are left out. **Overall** = opcodes × fields. Out of scope (excluded): 12 anti-cheat & telemetry.

| System | Opcodes | Missing | Fields | Overall |
| :--- | ---: | ---: | ---: | :--- |
| lobby | 32/69 (46%) | 37 | 111/130 (85%) | `███████░░░░░░░░░░░░░` 39% |
| stats & progression | 9/32 (28%) | 23 | 140/143 (97%) | `█████░░░░░░░░░░░░░░░` 27% |
| skills & combat | 43/148 (29%) | 105 | 225/241 (93%) | `█████░░░░░░░░░░░░░░░` 27% |
| mail | 8/28 (28%) | 20 | 32/34 (94%) | `█████░░░░░░░░░░░░░░░` 26% |
| quests | 35/124 (28%) | 89 | 160/184 (86%) | `████░░░░░░░░░░░░░░░░` 24% |
| system | 11/41 (26%) | 30 | 7/8 (87%) | `████░░░░░░░░░░░░░░░░` 23% |
| social & chat | 17/73 (23%) | 56 | 55/58 (94%) | `████░░░░░░░░░░░░░░░░` 22% |
| crafting & gathering | 8/48 (16%) | 40 | 25/25 (100%) | `███░░░░░░░░░░░░░░░░░` 16% |
| world & movement | 23/154 (14%) | 131 | 244/247 (98%) | `██░░░░░░░░░░░░░░░░░░` 14% |
| items & inventory | 27/212 (12%) | 185 | 254/276 (92%) | `██░░░░░░░░░░░░░░░░░░` 11% |
| commerce | 28/244 (11%) | 216 | 80/93 (86%) | `█░░░░░░░░░░░░░░░░░░░` 9% |
| party | 8/99 (8%) | 91 | 50/50 (100%) | `█░░░░░░░░░░░░░░░░░░░` 8% |
| character & appearance | 5/88 (5%) | 83 | 48/51 (94%) | `█░░░░░░░░░░░░░░░░░░░` 5% |
| dungeon | 6/116 (5%) | 110 | 36/45 (80%) | `░░░░░░░░░░░░░░░░░░░░` 4% |
| pets & mounts | 3/120 (2%) | 117 | 5/6 (83%) | `░░░░░░░░░░░░░░░░░░░░` 2% |
| pvp & matching | 2/237 (0%) | 235 | 1/1 (100%) | `░░░░░░░░░░░░░░░░░░░░` 0% |
| gm | 0/93 (0%) | 93 | 0/0 (100%) | `░░░░░░░░░░░░░░░░░░░░` 0% |
| guild | 0/218 (0%) | 218 | 0/0 (100%) | `░░░░░░░░░░░░░░░░░░░░` 0% |
| **Total** | 265/2144 (12%) | 1879 | 1473/1592 (92%) | `██░░░░░░░░░░░░░░░░░░` 11% |

Opcode coverage measures Rust source, not gameplay fidelity. Desktop verification is tracked in [Status](docs/STATUS.md) and the [Roadmap](ROADMAP.md). Every unknown field and every missing opcode is listed in the [opcode registry](docs/OPCODE_REGISTRY.md).

### GM commands

**Commands** counts the keywords of the historical server's GM console (`assets/gm/commands.tsv`) that the Rust server runs, through in-game chat (`!command`) or the launcher bridge. Out of scope (excluded): 35 diagnostics, anti-cheat and billing commands. Emulator additions (not counted): `!item`, `!gold`, `!mail`, `!complete_quest`, `!buff`, `!companion`, `!mount`, `!announce`, `!passive`.

| Category | Commands | Missing | Coverage |
| :--- | ---: | ---: | :--- |
| Abnormalities | 6/8 (75%) | 2 | `███████████████░░░░░` 75% |
| Skills & glyphs | 5/14 (35%) | 9 | `███████░░░░░░░░░░░░░` 35% |
| Money & economy | 3/9 (33%) | 6 | `██████░░░░░░░░░░░░░░` 33% |
| Movement & teleport | 6/19 (31%) | 13 | `██████░░░░░░░░░░░░░░` 31% |
| Quests | 7/27 (25%) | 20 | `█████░░░░░░░░░░░░░░░` 25% |
| Character & stats | 14/55 (25%) | 41 | `█████░░░░░░░░░░░░░░░` 25% |
| Server & administration | 4/32 (12%) | 28 | `██░░░░░░░░░░░░░░░░░░` 12% |
| Items & inventory | 3/44 (6%) | 41 | `█░░░░░░░░░░░░░░░░░░░` 6% |
| Achievements, factions & rankings | 0/21 (0%) | 21 | `░░░░░░░░░░░░░░░░░░░░` 0% |
| Battlegrounds & PvP | 0/37 (0%) | 37 | `░░░░░░░░░░░░░░░░░░░░` 0% |
| Combat | 0/11 (0%) | 11 | `░░░░░░░░░░░░░░░░░░░░` 0% |
| Crafting, gathering & fishing | 0/16 (0%) | 16 | `░░░░░░░░░░░░░░░░░░░░` 0% |
| Diagnostics | 0/7 (0%) | 7 | `░░░░░░░░░░░░░░░░░░░░` 0% |
| Dungeons | 0/18 (0%) | 18 | `░░░░░░░░░░░░░░░░░░░░` 0% |
| Events & Dark Rift | 0/70 (0%) | 70 | `░░░░░░░░░░░░░░░░░░░░` 0% |
| Guild | 0/14 (0%) | 14 | `░░░░░░░░░░░░░░░░░░░░` 0% |
| Mail | 0/5 (0%) | 5 | `░░░░░░░░░░░░░░░░░░░░` 0% |
| NPCs & spawns | 0/31 (0%) | 31 | `░░░░░░░░░░░░░░░░░░░░` 0% |
| Party | 0/8 (0%) | 8 | `░░░░░░░░░░░░░░░░░░░░` 0% |
| Pets, partners & mounts | 0/21 (0%) | 21 | `░░░░░░░░░░░░░░░░░░░░` 0% |
| Progression systems | 0/27 (0%) | 27 | `░░░░░░░░░░░░░░░░░░░░` 0% |
| Trade & stores | 0/12 (0%) | 12 | `░░░░░░░░░░░░░░░░░░░░` 0% |
| World | 0/7 (0%) | 7 | `░░░░░░░░░░░░░░░░░░░░` 0% |
| **Total** | 48/513 (9%) | 465 | `█░░░░░░░░░░░░░░░░░░░` 9% |

<details><summary>Implemented packets that still contain unknown fields (70)</summary>

**character & appearance** (1)

`S_CLASS_ENHANCE_SKILL_LIST` (3)

**commerce** (13)

`C_ACCEPT_CONTRACT` (1), `C_REJECT_CONTRACT` (1), `C_REQUEST_CONTRACT` (1), `C_STORE_BUY_ADD_BASKET` (1), `C_STORE_BUY_DEL_BASKET` (1), `C_STORE_COMMIT` (1), `C_STORE_SELL_ADD_BASKET` (1), `C_STORE_SELL_DEL_BASKET` (1), `S_INGAMESHOP_CATEGORY_BEGIN` (1), `S_INGAMESHOP_CATEGORY_END` (1), `S_INGAMESHOP_PRODUCT_BEGIN` (1), `S_INGAMESHOP_PRODUCT_END` (1), `S_REQUEST_CONTRACT` (1)

**dungeon** (4)

`C_START_INSTANCE_SKILL_EX` (2), `C_START_INSTANCE_SKILL` (2), `S_BOSS_GAGE_INFO` (3), `S_BOSS_GAGE_STACK_INFO` (2)

**items & inventory** (13)

`C_APPLY_INVEN_POCKET_SORT` (1), `C_DEL_ITEM` (1), `C_GET_WARE_ITEM` (1), `C_MERGE_ITEM_EXECUTE` (1), `C_MERGE_ITEM` (1), `C_MOVE_ITEM` (1), `C_PUT_WARE_ITEM` (1), `C_REGISTER_ENCHANT_ITEM` (1), `C_SHOW_ITEM_TOOLTIP_EX` (3), `C_UNEQUIP_ITEM` (1), `C_USE_ITEM` (5), `C_VIEW_WARE` (1), `S_SHOW_ITEM_TOOLTIP` (4)

**lobby** (5)

`S_GET_USER_LIST` (9), `S_LOADING_SCREEN_CONTROL_INFO` (1), `S_LOGIN_ACCOUNT_INFO` (1), `S_LOGIN` (5), `S_SELECT_USER` (3)

**mail** (2)

`C_LIST_PARCEL` (1), `C_RECV_PARCEL` (1)

**pets & mounts** (1)

`S_MOUNT_VEHICLE` (1)

**quests** (10)

`C_COMPLETE_QUEST` (1), `C_DIALOG_EVENT` (1), `C_DIALOG` (1), `C_END_MOVIE` (1), `C_REQUEST_SEREN_GUIDE` (4), `S_DAILY_QUEST_COMPLETE_COUNT` (3), `S_DESPAWN_WORKOBJECT` (1), `S_DIALOG` (1), `S_QUEST_INFO` (10), `S_WORLD_QUEST_VILLAGER_INFO` (1)

**skills & combat** (13)

`C_CAN_LOCKON_TARGET` (1), `C_CREST_APPLY` (1), `C_HIT_USER_PROJECTILE` (1), `C_PRESS_SKILL` (1), `C_SKILL_LEARN_REQUEST` (1), `C_START_COMBO_INSTANT_SKILL` (1), `C_START_SKILL` (3), `C_START_TARGETED_SKILL` (1), `S_CAN_LOCKON_TARGET` (1), `S_RP_SKILL_POLISHING_EXP_INFO` (2), `S_SHOW_DEAD_UI` (1), `S_SHOW_REVIVE_UI` (1), `S_START_ACTION_SCRIPT` (1)

**social & chat** (2)

`C_SOCIAL` (1), `S_SOCIAL` (2)

**stats & progression** (2)

`S_PLAYER_CHANGE_STAMINA` (2), `S_SHOW_HP` (1)

**system** (1)

`S_SIMPLE_TIP_REPEAT_CHECK` (1)

**world & movement** (3)

`C_TELEPORT_TO_VILLAGE` (1), `S_DESPAWN_NPC` (1), `S_SPAWN_NPC` (1)

</details>

<!-- PROGRESS:END -->

## Current Status & Implemented Features

* **Transport & Cryptography (`tera-crypto`)**: SHA-0 (FIPS 180) key expansion, 4×128-byte handshake key derivation, and the Pike 3-register stream cipher verified against known-answer keystream vectors.
* **Protocol (`tera-protocol`)**: GF `115.02` opcode map and typed packet codecs generated from `schemas/*.prot`.
* **Game Server (`tera-server`)**: Encrypted login, lobby, world visits, combat with the skill damage engine, NPC simulation, quests, inventory, social systems and parties.
* **DataCenter tooling (`tera-datacenter`)**: Reads the encrypted client DataCenter, extracts it losslessly and builds the runtime catalog.
* **Gameplay tables (`tera-assets`)**: Curated TSV tables in `assets/game` for class stats, combat constants, HP/MP and experience.
* **World tables**: Compact TSV tables in `assets/world` for NPC combat AI, perception, wandering, quest phases, placements and restored quest tasks, compiled into the server.
* **Launcher (`tera-launcher`)**: GPUI desktop launcher with editable server settings, latency probes, server control, a server options page for the `TERA_*` switches, a GM command catalog with pinned macros (grouped by category; see [GM commands](assets/gm/README.md)), multiboxing and logs. It is built on the shared [`emu-launcher`](https://github.com/saitatter/emu-launcher) kit, pinned by tag.
* **Portal (`tera-portal`)**: HTTP endpoint serving `/serverlist.xml` and `/health`.
* **Profiler (`tera-profile`)**: Named scopes with a hierarchical report, enabled with `TERA_PROFILE_PATH`. [Profiling](docs/PROFILING.md)

## Architecture & Codebase

```text
tera-server-emulator/
├── assets/
│   ├── game/                 # Curated gameplay tables (TSV), embedded by tera-assets
│   └── protocol/             # GF 115.02 opcode map
├── crates/
│   ├── assets/               # Typed access to assets/game
│   ├── codegen/              # Protocol progress and gameplay table generation
│   ├── crypto/               # SHA-0, key derivation, Pike stream cipher
│   ├── database/             # SQLite persistence
│   ├── datacenter/           # DataCenter reader, extraction, runtime catalog
│   ├── launcher/             # GPUI launcher
│   ├── portal/               # HTTP portal
│   ├── profile/              # Named-scope profiler
│   ├── protocol/             # Opcodes and schema-generated packet codecs
│   └── server/               # Game server
├── schemas/                  # Shared packet schemas
└── docs/                     # SESSION_HANDOFF, STATUS, PROTOCOL, ARCHITECTURE
```

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for design rules and module boundaries.

## Automated Test Suite

Run all unit and protocol tests headlessly (no game window required):

```powershell
cargo test --workspace --locked
cargo clippy --workspace --all-targets --locked -- -D warnings
```

## Installing a release

Alpha builds are on [GitHub Releases](https://github.com/saitatter/tera-server-emulator/releases); see [CHANGELOG.md](CHANGELOG.md) for what each contains.

1. You need your own **TERA GF `115.02` (x64)** client; no game files are included.
2. Run `tera-emulator-<version>-windows-x64-setup.exe` (per-user install, no administrator rights) or unpack `tera-emulator-<version>-windows-x64-portable.zip` anywhere writable.
3. Start **TERA Emulator**, click the client badge and select `Client\Binaries\TERA.exe`.
4. Start the local server. The first start builds the server's game data from your client's `DataCenter_Final_EUR.dat` into `data/game_data` (about 20 seconds).
5. Press **PLAY TERA**.

The launcher checks for a newer release at start and shows an update button. Updates replace the program files and keep `data/` (characters, settings, game data). Check a download against the release's `SHA256SUMS.txt` with `Get-FileHash`.

## Running Locally

### Prerequisites
* Windows 10/11 (x64)
* [Rust](https://rustup.rs/) 1.93 or later
* Extracted **TERA GF `115.02` (x64)** client

### 1. Build the game data and start the server
The server loads a catalog generated from your client DataCenter (the launcher does this on its own when it starts the server):
```powershell
cargo run --release -p tera-datacenter -- build-catalog --input "<path-to-tera>\Client\S1Game\S1Data\DataCenter_Final_EUR.dat" --output data/game_data
cargo run --release -p tera-server
```
*Listens on `127.0.0.1:7801` with built-in GF `115.02` opcodes.*

### 2. Launch Unmodified `TERA.exe`
From a desktop PowerShell window:
```powershell
cargo run --release -p tera-launcher -- --client "<path-to-tera>\Client\Binaries\TERA.exe"
```

### 3. Optional Portal HTTP Endpoint
```powershell
cargo run -p tera-portal
```
*Serves `/serverlist.xml` and `/health` on `http://127.0.0.1:8080`.*

### Local gameplay configuration

| Environment variable | Purpose |
| :--- | :--- |
| `TERA_SOLO_ZONES` | Comma-separated zone IDs that get a private world instance per visit. |
| `TERA_GAME_DATA_PATH` | Directory containing an explicitly selected normalized catalog. Use this with original quest and combat definitions. |
| `TERA_FALLBACK_USAGE_PATH` | Rust runtime fallback report path. Defaults to `data/fallback_usage.json` and refreshes every 30 seconds and at graceful shutdown. |
| `TERA_TRACE_WORK_TRAVEL` | Set to `1` to log the interval between a work-object departure script and the topology load in the same response sequence. |
| `TERA_WORLD_CONTENT_PATH` | JSON file with NPC phases, fallback placements, work effects, visual bindings, and teleport destinations. |
| `TERA_GAMEPLAY_RULES_PATH` | JSON file with local XP thresholds, NPC behavior, loot, gathering, recipes, merchants, companions, upgrades, revive points, and navigation blockers. |

See [Local gameplay rules](docs/ARCHITECTURE.md#local-gameplay-rules) for the configuration fields and chat commands.

## Documentation

* [Session Handoff](docs/SESSION_HANDOFF.md): Latest findings, active setup, and next investigation target.
* [Research & Status](docs/STATUS.md): Verified client SHA-256 hashes and per-component status.
* [Protocol Reference](docs/PROTOCOL.md): `WM_COPYDATA` launcher IPC, Pike cipher, framing, and GF `115.02` opcodes.
* [First Login and Client Panels](docs/CLIENT_UI.md): Tiaran's bark, NPC dialogs and markers, inventory, starting gear, achievements, calendar, and shop behavior.
* [Architecture](docs/ARCHITECTURE.md): Solution layout and implementation rules.
* [Roadmap](ROADMAP.md): Phased milestones from login to world gameplay.
* [Agent Guidelines](AGENTS.md): Working instructions, evidence discipline, and commit conventions.
* [Generalization plan](docs/GENERALIZATION.md): Data sources for current special cases, the dispatch refactor and the simulation cadence recommendation.
* [Contributing](CONTRIBUTING.md): AGPL-3.0, data policy and Conventional Commits guidelines.

## License

Copyright (C) 2026 the tera-server-emulator contributors.

This program is free software: you can redistribute it and/or modify it under
the terms of the GNU Affero General Public License as published by the Free
Software Foundation, either version 3 of the License, or (at your option) any
later version. It is distributed WITHOUT ANY WARRANTY; see [LICENSE](LICENSE)
for the full text. If you run a modified version as a network service, the
AGPL requires you to offer its users the corresponding source code.

The license covers this repository's source and documentation only. The TERA
Online client, its game data, and any extracted assets are not part of this
project and are not covered by it.
