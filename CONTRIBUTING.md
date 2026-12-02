# Contributing to tera-server-emulator

Thank you for your interest in contributing to **tera-server-emulator**.

## License & Clean-Room Policy

- All contributions are licensed under the **GNU Affero General Public License v3.0 (AGPL-3.0)** (see [LICENSE](LICENSE)).
- Every source file should carry the header `// SPDX-License-Identifier: AGPL-3.0-only`.
- Do **not** commit copyrighted game files (`TERA.exe`, `DataCenter_Final_*.dat`, `.gpk`/`.pak` assets, decrypted dumps, or proprietary server binaries).

## Commit Convention

All commits must follow **Conventional Commits** (`type(scope): imperative summary`):

- `feat(protocol): ...` — new protocol packets, handlers, or gameplay systems
- `fix(crypto): ...` — bug fixes
- `refactor(server): ...` — structural improvements without behavior changes
- `test(protocol): ...` — unit or headless integration tests
- `docs(handoff): ...` — documentation and session handoff updates
- `chore(build): ...` — build, tooling, or repository maintenance

## Workflow

1. Format Rust changes with `cargo fmt --all` and `cargo style --fix`. The workspace style tool adds blank lines around functions, methods, and type declarations. CI runs both checks and Clippy.
2. Run `cargo test --workspace --locked` and `cargo clippy --workspace --all-targets --locked -- -D warnings`. Verify changes against the .NET 9 baseline with `dotnet build` and `dotnet test`.
3. Keep all documentation and code comments in English.
4. Repository owner (`saitatter`) commits directly on `main`. External contributors should open Pull Requests targeting `main`. Force pushes to `main` are prohibited.
