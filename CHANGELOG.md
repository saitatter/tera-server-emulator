# Changelog

All notable changes to the TERA emulator. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow [Semantic Versioning](https://semver.org/). Releases stay alpha (`0.x.y-alpha.N`) until the roadmap's playable milestone.

## [0.1.0-alpha.1] - 2026-12-05

First packaged alpha for the Gameforge EU `115.02` x64 client. It needs your own client installation; no game files are included.

### Added
- Installer (per user, no administrator rights) and portable package, with self-update from GitHub Releases in the launcher.
- First start builds the server's game data from your client's `DataCenter_Final_EUR.dat` (about 20 seconds) and rebuilds it when an update changes the catalog format.
- Login, lobby and character creation, world entry, movement, chat and multiple clients on one PC or a LAN.
- Combat with class skills, skill chains, projectiles, NPC AI, loot, death and revive.
- Quests with NPC menus, conversations, offers, turn-ins, branches, gathering, work objects, movies and teleports; the Stepstone Isle opening chain.
- Inventory, equipment, potions, merchants, bank, parcels, crests, enchanting, achievements and titles.
- GM commands (`!command` or `/@command`) and a GM console in the launcher.

### Known limitations
- Many quest task kinds the client data strips (escort, dungeon events, conditions) are not modelled; some quests outside Stepstone Isle stall.
- Adventure coins do not regenerate; nothing spends them yet.
- The launcher's News tab shows the Git history only in a source checkout.

[0.1.0-alpha.1]: https://github.com/saitatter/tera-server-emulator/releases/tag/v0.1.0-alpha.1
