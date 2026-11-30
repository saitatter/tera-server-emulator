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
| `Tera.Database` | Verified (Unit + Live) | SQLite stores for characters/progression (`SqliteCharacterStore`), inventory/equipment (`SqliteInventoryStore`), quests (`SqliteQuestStore`), and friends (`SqliteFriendStore`). |
| `Tera.Protocol` | Verified (Unit + Live) | 2,156 GF `115.02` opcodes registered; 120 implemented across 62 generated + hand-authored packet schemas (11/11 tests). |
| Gameplay Systems (Combat, Loot, Quests, Social) | Implemented (Pending Live Test) | Live damage/crits (`S_EACH_SKILL_RESULT`), mob HP/death/respawn, XP/level-up, persistent inventory/potions/equipment, loot drops, multiplayer `S_SPAWN_USER`, quest acceptance/kill-tracking/rewards, whispers, party, and friends. |
| `Tera.Portal` | Scaffolded | Serves `/serverlist.xml` and `/health` on `http://127.0.0.1:8080`. |
