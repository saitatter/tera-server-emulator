# Manual playtests

Only mark a box after observing that exact result in the desktop client. Edit the relevant page on GitHub and change `[ ]` to `[x]`. Include the build, class, server revision and evidence in the commit or linked issue. Leave untested, blocked and failing checks open. Clear a pass on regression.

Search by the English name displayed in the game. The [coverage report](coverage.md) shows how many source checks have names. Technical keys are hidden in Markdown comments. Entries without an identified label are excluded from the named totals. Some entries are candidates pending implementation. Use the first and last names below to find a page. Refresh counts from the workspace root with `cargo run --locked -p tera-datacenter --example manual -- --summary`. Omit `-- --summary` to include new cases from the local GF catalog, data/extracted-115/image.dat and world tables. Regeneration keeps previous cases and their marks. Change only the boxes on generated pages.

| Area | Passed | Total |
|---|---:|---:|
| [Achievements](Achievements/README.md) | 0 | 2029 |
| [Classes](Classes/README.md) | 0 | 117 |
| [Combat](Combat/README.md) | 0 | 18 |
| [Crafting](Crafting/README.md) | 0 | 218 |
| [Dungeon-zones](Dungeon-zones/README.md) | 0 | 1182 |
| [Encounter-phases](Encounter-phases/README.md) | 0 | 1849 |
| [Glyphs](Glyphs/README.md) | 0 | 1087 |
| [Inventory](Inventory/README.md) | 0 | 18 |
| [Item-use](Item-use/README.md) | 0 | 55520 |
| [Launcher](Launcher/README.md) | 0 | 8 |
| [NPCs](NPCs/README.md) | 0 | 16249 |
| [Party](Party/README.md) | 0 | 11 |
| [Quest-steps](Quest-steps/README.md) | 0 | 6962 |
| [Quests](Quests/README.md) | 0 | 7572 |
| [Regressions](Regressions/README.md) | 0 | 14 |
| [Session](Session/README.md) | 0 | 9 |
| [Skills-Archer](Skills-Archer/README.md) | 0 | 489 |
| [Skills-Berserker](Skills-Berserker/README.md) | 0 | 423 |
| [Skills-Brawler](Skills-Brawler/README.md) | 0 | 459 |
| [Skills-Common](Skills-Common/README.md) | 0 | 9 |
| [Skills-Gunner](Skills-Gunner/README.md) | 0 | 417 |
| [Skills-Lancer](Skills-Lancer/README.md) | 0 | 381 |
| [Skills-Mystic](Skills-Mystic/README.md) | 0 | 498 |
| [Skills-Ninja](Skills-Ninja/README.md) | 0 | 417 |
| [Skills-Priest](Skills-Priest/README.md) | 0 | 501 |
| [Skills-Reaper](Skills-Reaper/README.md) | 0 | 111 |
| [Skills-Slayer](Skills-Slayer/README.md) | 0 | 432 |
| [Skills-Sorcerer](Skills-Sorcerer/README.md) | 0 | 471 |
| [Skills-Valkyrie](Skills-Valkyrie/README.md) | 0 | 453 |
| [Skills-Warrior](Skills-Warrior/README.md) | 0 | 516 |
| [Social](Social/README.md) | 0 | 17 |
| [Travel](Travel/README.md) | 0 | 230 |
| [Work-objects](Work-objects/README.md) | 0 | 111 |
| **Total** | **0** | **98798** |
