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
| `Tera.DataCenter` | Verified (Live) | Decrypts `DataCenter_Final_EUR.dat` v387463 and caches 102 skill sets, 25,979 NPCs, 42,002 spawns, and 2,591 quests in `data/game_data/`. |
| `Tera.Database` | Verified (Unit + Headless) | Account slot limits, position/progression snapshots, inventory capacity and one-time starter items, and atomic quest turn-in rewards are covered by tests. Existing local SQLite data loaded at startup. |
| `Tera.Protocol` | Verified (Unit + Live Lobby) | 2,156 GF `115.02` opcodes registered, with 133 listed as implemented in the registry. The headless game server registers 65 incoming handlers, including telemetry handlers. An encrypted loopback test exercises opcode overrides in both directions. |
| World Session Lifecycle | Verified (Headless) | Single character reservation, visibility after topology acknowledgement, same-zone reload, position validation, lobby return, party cleanup, and disconnect persistence. |
| Gameplay Systems (Combat, Loot, Quests, Social) | Verified (Partial Headless) | Encrypted loopback test covers damage, NPC death, gold pickup contention and range, XP, and quest reward persistence with synthetic test data. Original-client compatibility for these packets and broader gameplay flows is pending. |
| `Tera.Portal` | Scaffolded | Serves `/serverlist.xml` and `/health` on `http://127.0.0.1:8080`. |

## Verification on 2026-11-30

- Executable and DataCenter SHA-256 values matched this page. The headless server loaded DataCenter v387463 and answered the localhost GM status endpoint using the existing development database.
- The solution builds with zero warnings and errors, and all 24 tests pass. Four exercise encrypted TCP sessions through the production handler composition.
- Client analysis and the remaining packet questions are recorded in [Protocol](PROTOCOL.md#5-client-evidence-and-headless-coverage).
