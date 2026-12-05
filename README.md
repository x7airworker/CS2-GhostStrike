# GhostStrike for CS2

A CS2 port of [kinsi55/CSGO-GhostStrike](https://github.com/kinsi55/CSGO-GhostStrike) (SourceMod, CS:GO) for **CounterStrikeSharp v1.0.381**.

When the round starts, Counter-Terrorists are invisible and inaudible to Terrorists, but they can't attack. After a delay, a random Terrorist gets the bomb and can plant it anywhere on the map. Once it's planted, the CTs become visible and can fight, and the rest of the round plays like normal Counter-Strike.

## License

The original is © 2016 Kinsi (Kinsi55) and licensed under the **GNU GPL v3**. This port is a derivative work and uses the same license (see `LICENSE`). If you distribute the binary, you must also provide the source code.

## Requirements

- Metamod:Source 2.x
- CounterStrikeSharp v1.0.381 (with runtime). This version targets **.NET 10**.

## Installation

Download the **GhostStrike** artifact from the latest successful [Actions](../../actions) run. Extract it to `game/csgo/addons/counterstrikesharp/plugins/GhostStrike/`, then change the map or run `css_plugins load GhostStrike`.

When the mode is enabled, the plugin sets `mp_plant_c4_anywhere 1`, `mp_give_player_c4 0`, `mp_c4timer` and `sv_disable_immunity_alpha 1`, then restarts the game. Other configs (e.g. MatchZy) can override these settings.

## Command

`css_ghoststrike <0|1>` toggles the mode. It requires `@css/root`.

## ConVars

| ConVar | Default | Description |
|---|---|---|
| `ghoststrike_enable` | 1 | Enable or disable the mode |
| `ghoststrike_autodisable` | 0 | Disable the mode when the match ends |
| `ghoststrike_block_invisible_damage` | 0 | Block damage dealt to invisible CTs |
| `ghoststrike_allow_trolling` | 1 | Let CTs reveal themselves by holding R |
| `ghoststrike_c4timer` | 60 | Value written to `mp_c4timer` |
| `ghoststrike_show_bomb_guidelines` | 1 | Draw lines from the CTs to the planted bomb |
| `ghoststrike_bomb_delay` | 30 | Seconds after freeze time until a Terrorist gets the bomb |
| `ghoststrike_full_noblock` | 0 | Full noblock instead of pushaway collisions |
| `ghoststrike_plant_block_radius` | 350 | Minimum distance to previous plant spots (0 = off) |
| `ghoststrike_ct_hp_bonus` | 15 | CT HP bonus factor per Terrorist above 5 (0 = off) |

## Differences from the original

- **Sounds:** CS2 can't filter footsteps on their own, so *all* sounds from invisible CTs are hidden from Terrorists.
- **Not ported:** forced plant on round timeout (`ghoststrike_timeover_forceplant`), the animated plant-block sphere, and the chi/es/fr translations.
- **Bomb guidelines** are visible to all players, not just to each CT.
- **Bots** see everything server-side. Before the plant, the plugin sets `bot_ignore_players 1` so bots ignore human players, and Terrorist bots can't shoot. CT bots stay visible to Terrorist bots.

The plugin hasn't been tested on a live server yet.

## Building

```
dotnet build -c Release
```

This requires the .NET 10 SDK. GitHub Actions builds the plugin on every push.
