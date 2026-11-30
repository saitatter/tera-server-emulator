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
