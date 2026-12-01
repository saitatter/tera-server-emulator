# Architecture

**tera-server-emulator** is a modular **.NET 9 (C#)** solution organized by responsibility so networking, cryptography, protocol serialization, launcher IPC, and game logic stay cleanly decoupled.

## Solution Layout

```text
tera-server-emulator/
├── src/
│   ├── Tera.Crypto/          # Clean-room SHA-0, 128-byte key utils, Pike stream cipher, session crypto
│   ├── Tera.Protocol/        # PacketReader/Writer, OpcodeMap, typed GF 115.02 packet definitions
│   ├── Tera.Server/          # Async TCP listener, ClientSession handshake/framing, packet dispatch
│   ├── Tera.Portal/          # Minimal HTTP Portal (/serverlist.xml, /health)
│   └── Tera.Launcher/        # Native Windows WM_COPYDATA launcher + Protobuf ServerList encoder
├── tests/
│   ├── Tera.Crypto.Tests/    # xUnit tests (FIPS 180 SHA-0, Pike keystream vectors, session roundtrip)
│   └── Tera.Protocol.Tests/  # xUnit tests (UTF-16LE offsets, linked arrays, OpcodeMap, handshake packets)
├── docs/                     # SESSION_HANDOFF, STATUS, PROTOCOL, ARCHITECTURE
├── AGENTS.md                 # Agent collaboration, evidence discipline, and semantic commit rules
├── CONTRIBUTING.md           # Clean-room AGPL-3.0 contribution guide
└── ROADMAP.md                # Phased implementation milestones
```

## Design Rules

1. **No hardcoded integer opcodes in handlers:** Register opcodes in `OpcodeMap` and dispatch by canonical packet name or typed packet definition.
2. **Typed packet records:** Every client/server packet lives in `Tera.Protocol.Packets` with explicit `Decode` / `Encode` methods and unit tests.
3. **Zero external dependencies in core protocol & launcher:** `Tera.Crypto`, `Tera.Protocol`, and `Tera.Launcher` rely only on the .NET 9 BCL.
4. **Headless-first testing:** Every crypto primitive, wire encoder/decoder, and handler flow must be covered by `dotnet test` before live client verification.

## World and Persistence Ownership

- `GameServer` composes the same packet handlers and SQLite stores for the server executable and encrypted TCP tests. The dispatcher gates handlers by session phase.
- `ClientSession` serializes gameplay packets, targeted GM commands, and delayed skill completions. A skill completion belongs to the action and zone visit that started it. Failed encrypted writes close the connection so subsequent packets cannot use an advanced cipher stream.
- `WorldManager` holds the reservation for a selected character through topology loads, and separately publishes zone presence after the loading acknowledgement. Returning to the lobby or disconnecting removes zone presence, saves the character snapshot, and releases the reservation. Party membership changes are serialized with their notifications.
- SQLite transactions cover slot allocation and inventory changes, starter item grants, logout snapshots, and quest reward claims. A loot pickup checks the current zone and 3D distance, then claims a drop after the reward write succeeds.
- The NPC simulation indexes catalog spawn points when a zone first loads. One 200 ms loop updates active NPCs and respawn deadlines. A shared visibility lock orders entity updates with initial zone publication and per-player spawn/despawn changes. Player damage is applied through the target session's serialized execution.
- Quest definitions come from the local DataCenter cache. Kill and NPC-contact events match the active task and its NPC targets. SQLite stores counts by character, quest, task, and objective index, and advances a task in the same transaction as its final credit.
- Active quest state controls collection visibility, work objects, and checks for the tutorial village territory. The quest transaction applies the supported ingredient consumption and item grants with the final objective credit. Inventory moves and sort operations refresh the bag from persisted slots.
- DarkBlood's composition and World ownership notes and MHServerEmu's game-loop organization informed the state ownership review. [DarkBlood architecture](https://github.com/saitatter/darkblood-server-emulator/blob/61476456632f50c6f15c16210945c256d086cc13/docs/ARCHITECTURE.md) · [MHServerEmu game loop](https://github.com/Crypto137/MHServerEmu/blob/1a309e526a74b2066ea6705e7ca4e17c4ba32489/src/MHServerEmu.Games/Game.cs#L207)
