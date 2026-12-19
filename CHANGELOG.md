# Changelog

## 1.0.0.8

### Added

- Team base rows (`GC Team Bases A, B, C` map tag): starting teammates are dealt bases side by side.

### Changed

- Works with the Unity 6 game update and the 2026-12-18 bugfix patch.

### Fixed

- An ally's ground vehicles no longer capture your buildings.
- A captured or dealt building is no longer targeted by its new owner's allies or by its new owner's launchers and ships.

## 1.0.0.7

### Added

- Starting teammates spawn at each other's airbases and share GC's pings.
- Allies show as friendly on the map and HUD.
- Overflow (`!overflow <millions|off>`, GC's OVERFLOW toggle): funds over a threshold go to your poorest allies.
- Your own faction and your allies show in their own colours (map, kill feed), and spawn-map airbases wear their owner's colour.

### Changed

- Once war is declared, radar sharing and teammate spawning stop at once, before the fighting starts.

### Fixed

- GC Factions Settings page resizes properly when rows are shown or hidden.

## 1.0.0.6

### Added

- Diplomacy (GC Factions Settings, off by default), with treaties the other side must sign: Treaty of Alliance (no fighting, no capturing, shared victory), Non-Aggression Pact for 5 to 30 minutes that cannot be broken, and Declaration of War on an ally. Any treaty can carry a tribute.
- With Ground Control RTS: treaties are documents. Write on them, draw anywhere on the page, sign with the mouse; the other side reads them and signs or tears them up.
- Give funds to another faction at once: the `$` button on its row in the DIPLOMACY window (with Ground Control RTS), or `!give <faction> <millions>`.
- Chat commands for the same: `!ally`, `!pact`, `!decline`, `!war`, `!give`, `!diplo`.
- Allies share vision: a contact one ally spots is tracked by every ally.
- A minute before a non-aggression pact runs out, everyone is told in chat.
- Starting Alliances: pick a team for each faction before the match; the list follows the Factions count.

## 1.0.0.5

### Added

- Random Bases (GC Factions Settings page): the map's airbases are dealt out to the factions at random, each base's neighbours and units going with it.

### Fixed

- The base deal waits until every base, carriers included, is in before dealing.

## 1.0.0.4

### Added

- Up to ten factions in one match, set with the Factions slider in Customize Mission or the mission editor.
- Every added faction has its own funds, warheads, supplies, colours and emblem, and shows on the faction select screen and the scoreboard. Each emblem is a flag in a broken ring, with the faction's symbol cut through it, and each faction's card on the select screen shows its own picture with the flag over it.
- A faction with no base is given a free one, and a map never gets more factions than it has bases, carriers included.
- The mission editor's base and unit faction lists offer every added faction.
- The faction settings tab lists every added faction, and its "Both" choice is now "All", so each faction's funds, warheads and supplies can be set on its own.
- The match goes on until one faction is left standing.
- The base game's AI of an added faction goes for the nearest base it does not hold, as a main faction's does for its mission objectives.
- The players of a knocked-out faction become spectators once they are out of the cockpit, and are told so in chat.
- A guest without the mod is told in chat that it only sees Boscali and Primeva, and where to get the mod.
- A GC Factions Settings page in Customize Mission with the faction count and a Unit Cap (the same setting as GC RTS's, shared between the factions; without GC RTS it holds the stock AI). With GC RTS installed its button sits beside GC's.
- Enemy factions show in their own colour in the kill feed, like on the map.
- The game's AI aircraft limit is shared between the factions, so a big multi-faction match stays playable.
