# Working instructions

## Start here

Read `docs/SESSION_HANDOFF.md` first for the latest local setup, user preferences,
verified findings, and next investigation target. Update that handoff before ending
each session, along with roadmap/status and relevant evidence notes, then commit
and push the updates (directly on `main` for owner `saitatter`, or via PR for other contributors).

Read `README.md`, `docs/STATUS.md`, `docs/PROTOCOL.md`, `docs/ARCHITECTURE.md`, and `ROADMAP.md` before resuming implementation.

Write and maintain all project documentation in English, as explicitly requested by the user.

## Public repository layout

`main` is the clean source-only publication branch under **GNU AGPL-3.0**. Keep game binaries, raw extracted client assets, `DataCenter` dumps, packet captures, SQLite databases, local filesystem paths, and any third-party proprietary server references out of Git. Store machine-specific paths and local-only notes exclusively in gitignored files (e.g., `docs/LOCAL_NOTES.md`).

Goal: make the final official **TERA Online PC** client (**Gameforge EU `115.02` x64**) playable with an open-source local/LAN server emulator written in **Rust**, with **GPUI** for the Windows launcher. The existing .NET solution is the behavior and interoperability baseline during the port.

## Environment and configuration

- Configure the local GF `115.02` client path via `--client` or `TERA_CLIENT_EXE`, and the client DataCenter path via `TERA_DATACENTER_PATH` (default relative fallback: `client/S1Game/S1Data/DataCenter_Final_EUR.dat`).
- Keep machine-specific paths and local-only research notes in the gitignored `docs/LOCAL_NOTES.md`; never commit absolute local paths or proprietary server references to tracked files.
- .NET SDK: `.NET 9.0` (`dotnet --list-sdks`).

Use the `reverse-engineer-anything` skill for shipped binary analysis when needed. Do not spawn agents unless the user or an applicable skill explicitly asks for delegation.

## Evidence discipline

- Check the client SHA-256 in `docs/STATUS.md` before relying on build-specific opcodes or structures.
- The on-disk `TERA.exe` is packed (Themida). Do not assume static plaintext strings exist in the on-disk PE.
- Distinguish observed behavior, static reconstruction, and hypotheses. A completed crypto handshake is not login or gameplay; a server list entry is not character select.
- Write all code as original work under **AGPL-3.0**. Curated, compact gameplay tables in `assets/game` (TSV) may carry balance data the client DataCenter strips, taken from publicly available TERA datasheets; never commit raw datasheet dumps, binaries, decompiled code or binary addresses. Community projects (`tera-arise/arise`, `tera-toolbox/tera-data`, `almetica`, `tera-launcher-for-linux`) may be consulted as protocol documentation only.

## Implementation route

- Solution: `TeraServerEmulator.sln` (.NET 9, C#, nullable enabled, zero warnings policy).
- Projects: `src/Tera.Crypto`, `src/Tera.Protocol`, `src/Tera.Server`, `src/Tera.Launcher`, `tests/Tera.Crypto.Tests`, `tests/Tera.Protocol.Tests`.
- **No hardcoded integer opcodes in server handlers**: always register opcodes by canonical name in `OpcodeMap` (`C_CHECK_VERSION`, `C_LOGIN_ARBITER`, etc.) and resolve them by name or strongly-typed packet classes.
- **No legacy or data-migration code before the first release**: change persistence schemas freely and reset local `data/` instead of writing migration shims.
- **Headless tests first**: run `dotnet test` to verify crypto, serialization, opcode maps, and protocol flows before requesting a live client test.
- **Never launch GUI executables (`TERA.exe` / `Tera.Launcher`) from agent background sessions**: processes started in the agent's non-interactive session do not display their window on the user's desktop. Start only headless servers (`Tera.Server`, `Tera.Portal`) and let the user run `Tera.Launcher` from their desktop PowerShell.

## Mandatory Agent Collaboration & Synchronization Rule

Until the server emulator implementation is complete:
- **10-Minute Git Sync Cycle**: During active work (once a remote `origin` is configured), check for remote changes every **10 minutes** with `git fetch origin` and integrate upstream changes cleanly. For repository owner `saitatter`, commit and push verified changes **directly to `main`** without creating a separate PR. Other contributors push to feature branches and open/update a PR targeting `main`.
- **Semantic Commit Name Convention**: All git commits MUST strictly use the Semantic Commit / Conventional Commits format (`feat:`, `fix:`, `docs:`, `refactor:`, `test:`, `chore:`, `ci:`, etc.) with an optional scope and a clear imperative description (e.g., `feat(protocol): add GF 115.02 login packets`, `fix(crypto): set expanded_key[0] to 128 in Pike cipher`, `docs(handoff): record first live handshake`).
- **Contributors & Branch Protection**: Force pushes (`git push --force`) are strictly prohibited on `main`. Owner `saitatter` works and pushes directly on `main` (no separate PRs required); other contributors must contribute via feature branches and Pull Requests (PRs).
- **Never Overwrite or Lose Progress**: Always rebase cleanly, verify `dotnet build` and `dotnet test`, and never perform destructive resets. Keep documentation in English and keep all evidence updated.

## Known gaps

- `C_CHECK_VERSION` and `C_LOGIN_ARBITER` live decryption with the verified Pike cipher is queued for the next live test.
- `DataCenter_Final_EUR.dat` reader is not implemented yet.
- Character persistence (SQLite) and world entry (`S_LOGIN`, `S_LOAD_TOPO`, `S_SPAWN_ME`) are not implemented yet.

Update status/protocol/roadmap when milestones are actually verified. Gameplay requires observed character/map control and persistent state, not a splash screen or server list.
