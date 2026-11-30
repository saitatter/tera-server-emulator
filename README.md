# TERA Online — Offline & LAN Server Emulator (`GF 115.02` x64)

A clean-room, open-source **TERA Online** PC server emulator and custom launcher written in **C# (.NET 9)**, targeting the final official PC client (**Gameforge EU `115.02` x64**).

Run the unmodified `TERA.exe` client locally or over LAN with native Bluehole/Pike stream cipher cryptography, typed binary packet serialization, a dependency-free `WM_COPYDATA` launcher, and an automated xUnit test suite.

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

## Current Status & Implemented Features

* **Transport & Cryptography (`Tera.Crypto`)**: Clean-room SHA-0 (FIPS 180) key expansion, 4×128-byte TCP handshake key derivation, and Bluehole/Pike 3-register stream cipher verified against known-answer keystream vectors.
* **Custom Native Launcher (`Tera.Launcher`)**: Hidden Win32 `LAUNCHER_CLASS` window implementing `WM_COPYDATA` IPC (`account_name`, `ticket`, `server_list`, `enter_lobby`) and a dependency-free Protobuf `ServerList` encoder for unmodified `TERA.exe`.
* **Protocol & Framing (`Tera.Protocol`)**: Little-endian `PacketReader` / `PacketWriter` supporting TERA's absolute-offset UTF-16LE strings and linked arrays, `OpcodeMap` loader with built-in GF `115.02` login/lobby/world opcodes, and typed handshake/login packets.
* **Async TCP Game Server (`Tera.Server`)**: Accepts live connections from `TERA.exe`, completes the encrypted handshake, and dispatches packets by opcode name.
* **Portal HTTP Endpoint (`Tera.Portal`)**: Minimal ASP.NET Core endpoint serving `/serverlist.xml` and `/health`.

## Architecture & Codebase

```text
tera-server-emulator/
├── src/
│   ├── Tera.Crypto/          # SHA-0, 128-byte key utils, Pike stream cipher, session crypto
│   ├── Tera.Protocol/        # PacketReader/Writer, OpcodeMap, typed GF 115.02 packets
│   ├── Tera.Server/          # Async TCP game server and session packet dispatch
│   ├── Tera.Portal/          # Minimal HTTP Portal (/serverlist.xml, /health)
│   └── Tera.Launcher/        # Native Windows WM_COPYDATA launcher + Protobuf ServerList encoder
├── tests/
│   ├── Tera.Crypto.Tests/    # xUnit tests (SHA-0 FIPS 180 vectors, Pike keystream vectors, session crypto)
│   └── Tera.Protocol.Tests/  # xUnit tests (UTF-16LE offsets, OpcodeMap, handshake packets)
└── docs/                     # SESSION_HANDOFF, STATUS, PROTOCOL, ARCHITECTURE
```

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for design rules and module boundaries.

## Automated Test Suite

Run all unit and protocol tests headlessly (no game window required):

```powershell
dotnet build
dotnet test
```

## Running Locally

### Prerequisites
* Windows 10/11 (x64)
* [.NET 9 SDK](https://dotnet.microsoft.com/)
* Extracted **TERA GF `115.02` (x64)** client

### 1. Start the Game Server
```powershell
dotnet run --project src/Tera.Server
```
*Listens on `127.0.0.1:7801` with built-in GF `115.02` opcodes.*

### 2. Launch Unmodified `TERA.exe`
From a desktop PowerShell window:
```powershell
dotnet run --project src/Tera.Launcher -- --client "C:\Games\Tera-115.02-GF\Tera\Client\Binaries\TERA.exe" --account dev
```

### 3. Optional Portal HTTP Endpoint
```powershell
dotnet run --project src/Tera.Portal
```
*Serves `/serverlist.xml` and `/health` on `http://127.0.0.1:8080`.*

## Documentation

* [Session Handoff](docs/SESSION_HANDOFF.md): Latest findings, active setup, and next investigation target.
* [Research & Status](docs/STATUS.md): Verified client SHA-256 hashes and per-component status.
* [Protocol Reference](docs/PROTOCOL.md): `WM_COPYDATA` launcher IPC, Pike cipher, framing, and GF `115.02` opcodes.
* [Architecture](docs/ARCHITECTURE.md): Solution layout and implementation rules.
* [Roadmap](ROADMAP.md): Phased milestones from login to world gameplay.
* [Agent Guidelines](AGENTS.md): Working instructions, evidence discipline, and commit conventions.
* [Contributing](CONTRIBUTING.md): Clean-room AGPL-3.0 and Conventional Commits guidelines.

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
