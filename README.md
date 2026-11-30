# tera-server-emulator

A clean-room, open-source **TERA Online** PC server emulator written in **C# (.NET 9)**, targeting the final official PC client (**Gameforge `115.02` x64**).

Licensed under the **GNU Affero General Public License v3.0 (AGPL-3.0)**. See [LICENSE](LICENSE).

## Architecture

| Project | Responsibility |
|---|---|
| `src/Tera.Crypto` | Clean-room implementation of TERA's network cryptography (SHA-0 key expansion, 128-byte handshake key derivation, Bluehole 3-register stream cipher). |
| `src/Tera.Protocol` | Binary packet framing (`length` + `opcode`), `PacketReader` / `PacketWriter` (including TERA offset-based UTF-16LE strings and arrays), `OpcodeMap` loader, and packet definitions. |
| `src/Tera.Portal` | Minimal HTTP Portal / ServerList server so the TERA client can discover and connect to the local game server. |
| `src/Tera.Server` | Async TCP game server handling handshake, encryption, packet dispatch, and game sessions. |
| `src/Tera.Launcher` | Lightweight Windows launcher implementing `WM_COPYDATA` IPC (`LAUNCHER_CLASS`) + Protobuf `ServerList` for unmodified `TERA.exe` (GF `115.02` x64). |
| `tests/Tera.Crypto.Tests` | Unit tests for SHA-0, key utilities, stream cipher, and client/server crypto session roundtrips. |
| `tests/Tera.Protocol.Tests` | Unit tests for binary serialization, offset strings/arrays, opcode maps, and handshake packets. |

## Prerequisites

- [.NET 9 SDK](https://dotnet.microsoft.com/)
- TERA PC client **GF `115.02` (x64)** (not included in this repository)

## Build & Test

```bash
dotnet build
dotnet test
```

## Run

```bash
# Terminal 1: Game TCP server (default 127.0.0.1:7801, GF 115.02 opcodes built-in)
dotnet run --project src/Tera.Server

# Terminal 2: Launch unmodified TERA.exe (GF 115.02 x64) via WM_COPYDATA IPC
dotnet run --project src/Tera.Launcher -- --client "C:\path\to\Binaries\TERA.exe" --account dev

# Optional: Portal / ServerList HTTP endpoint (default http://127.0.0.1:8080)
dotnet run --project src/Tera.Portal
```

## Roadmap

- [x] Solution scaffold & AGPL-3.0 license
- [x] Network cryptography (`Tera.Crypto`) + unit tests
- [x] Binary packet reader/writer, framing, `OpcodeMap`, and handshake packets (`Tera.Protocol`)
- [x] Async TCP server (`Tera.Server`) & Portal ServerList endpoint (`Tera.Portal`)
- [ ] GF `115.02` opcode map & `DataCenter_Final_EUR.dat` reader
- [ ] Custom launcher for `TERA.exe` (x64)
- [ ] Character creation, selection, and world entry (`S_LOGIN`, `S_LOAD_TOPO`, `S_SPAWN_ME`)
- [ ] Movement, chat, NPCs, combat, and persistence (SQLite/PostgreSQL)
