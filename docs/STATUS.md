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
| `Tera.Crypto` | Verified | SHA-0 matches FIPS 180 vectors; Pike cipher matches known keystream vectors; bidirectional session crypto tested. |
| `Tera.Launcher` | Verified (Live) | `WM_COPYDATA` IPC (`LAUNCHER_CLASS`) + Protobuf `ServerList` works with unmodified `TERA.exe`. |
| `Tera.Server` (Handshake) | Verified (Live) | Accepts TCP connections from `TERA.exe` and completes 4-byte + 4×128-byte key exchange. |
| `Tera.Protocol` (Login) | In Progress | 28 core GF `115.02` opcodes loaded; live `C_CHECK_VERSION` & `C_LOGIN_ARBITER` verification pending next click. |
| `Tera.Portal` | Scaffolded | Serves `/serverlist.xml` and `/health` on `http://127.0.0.1:8080`. |
| DataCenter Reader | Not Started | Planned for Phase 3 (`DataCenter_Final_EUR.dat`). |
| Persistence (SQLite) | Not Started | Planned for Phase 2 (accounts & characters). |
| World & Gameplay | Not Started | Planned for Phases 3–4. |
