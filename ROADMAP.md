# Roadmap

Development milestones for **tera-server-emulator** targeting **TERA Online PC (Gameforge EU `115.02` x64)**.

## Phase 1 — Transport, Crypto & Launcher *(In Progress)*
- [x] .NET 9 solution scaffold under AGPL-3.0 (`Tera.Crypto`, `Tera.Protocol`, `Tera.Server`, `Tera.Portal`, `Tera.Launcher`)
- [x] Clean-room SHA-0 + Bluehole/Pike stream cipher (`Tera.Crypto`) verified against FIPS 180 and Pike keystream vectors
- [x] Native Windows launcher (`Tera.Launcher`) using `WM_COPYDATA` IPC (`LAUNCHER_CLASS`) and Protobuf `ServerList`
- [x] Unmodified `TERA.exe` (GF `115.02`) displays `TeraEmu-115.02` in Server Select and completes TCP + 4×128-byte key exchange
- [ ] Verify live `C_CHECK_VERSION` → `S_CHECK_VERSION` and `C_LOGIN_ARBITER` → `S_LOGIN_ARBITER` flow

## Phase 2 — Character Lobby & Persistence
- [ ] Full `S_GET_USER_LIST` serialization for GF `115.02`
- [ ] Character name check, creation (`C_CAN_CREATE_USER`, `C_CREATE_USER`), and deletion
- [ ] SQLite persistence (`Tera.Database`) for accounts and characters
- [ ] Character selection (`C_SELECT_USER` → `S_SELECT_USER`)

## Phase 3 — World Entry & Movement
- [ ] `DataCenter_Final_EUR.dat` reader for static game tables (continents, zones, skills, items, NPC templates)
- [ ] World login sequence (`S_LOGIN`, `S_LOAD_TOPO`, `C_LOAD_TOPO_FIN`, `S_SPAWN_ME`)
- [ ] Player movement (`C_PLAYER_LOCATION` / `S_USER_LOCATION`) and multi-client visibility (`S_SPAWN_USER`, `S_DESPAWN_USER`)
- [ ] Chat (`C_CHAT` / `S_CHAT`) and GM commands

## Phase 4 — Gameplay Systems
- [ ] NPCs, monsters, spawning, and aggro/AI
- [ ] Action combat, skills (`C_START_SKILL` / `S_ACTION_STAGE` / `S_EACH_SKILL_RESULT`), HP/MP/stamina
- [ ] Inventory, equipment, loot drops, and NPC merchants
- [ ] Quests, dungeons, parties, and guilds
