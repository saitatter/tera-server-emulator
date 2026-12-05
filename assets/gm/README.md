# GM command catalog

`commands.tsv` lists every keyword of the historical server's GM console (548 commands) and the commands the emulator adds. The `tera-assets` crate embeds it; the server, the launcher's GM page and `tera-codegen progress` read it from there.

| Column | Meaning |
| --- | --- |
| `command` | Keyword without the `!` prefix |
| `source` | `tw` for a historical console keyword, `emu` for an emulator addition |
| `category` | Category ID from `categories.tsv` |
| `scope` | `out` for diagnostics, anti-cheat and billing commands the emulator will not implement |
| `params` | `name:int:min:max:default` or `name:text:::default`, separated by `;`. A `?` after the name marks an optional parameter. Only implemented commands list their parameters |
| `usage` | Argument syntax from the historical GM command reference (189 commands documented); empty when the reference does not cover the command |
| `summary` | One-line description, taken from the reference where it documents the command |

`tera_assets::gm::IMPLEMENTED` lists the commands the server runs. Type them in game chat with the emulator prefix (`!level 70`) or the historical one (`/@level 70`), or send them from the launcher's **GM Commands** page. Switches such as `nodie`, `invincible` and `nocool` take `on` or `off` (toggle without it); both run inside the target character's session. Commands act on the issuing or selected character. Historical variants that take a character name are reached by choosing that character as the launcher target.

The descriptions are original. They name the behaviour of each command, not the historical implementation.
