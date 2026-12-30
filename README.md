# Dead Together

![Dead Together](docs/banner.jpg)

Online co-op for **2 players** in *Into the Dead: Our Darkest Days*. Two players, one shelter: each controls one
survivor, on the same map or on two different ones.

| | |
|---|---|
| Version | 2.0.2 ([changelog](CHANGELOG.md)) |
| Game version | 0.20.1 |
| Download | [Nexus Mods](https://www.nexusmods.com/intothedeadourdarkestdays/mods/71) |
| Mod loader | MelonLoader 0.7.5 with the .NET 6 Desktop Runtime x64 |
| Network | Steam connection, or direct TCP on port 7777 |

## Features

**Joining**
- Co-op entry in the main menu, in the game's own style: Host, Join by IP address and port, Join a Steam friend
- Steam invite from the pause menu, and the Join button in the Steam friends list
- The host plays on an own save; player 2 gets a copy for the session and never saves anything
- Player 2 can leave and join again in the middle of a day

**On a trip**
- Same map together, or each player on an own map; both start at the same moment
- Own survivor, own bag, own camera, own loot screen, own packing screen
- Two survivors can go out from day 1 (only in co-op)
- Late game: each player sends several survivors and plays them one after another
- When a player leaves a map: send the survivor home, or walk into the other player's map
- Joining a map later shows it as it is now: the living and the dead, opened doors, broken things, finished events
- When a survivor dies the host picks: continue (the body can be looted, the dead player watches) or restart
- Trading: stand next to each other and hold T
- Both players can talk to strangers and recruit them; a loose item goes to the one who was first

**The same world on both PCs**
- Zombies: place, walk, look, emotes, alert level, way of attacking, stagger, counter blows, health, death
- Fights: blows, guns, grabs with the button game, finishing moves, stealth kills, shoves, thrown things, explosions
- A hit, a shove or a kill by the friend frees a survivor who is held by a zombie
- Zombies that come out during a trip, and places that start an event when a survivor walks in
- Doors, boxes, locks, barricades, lights, searched icon, loot, what somebody found out, the person who can be recruited
- All moves of the other survivor: crouch, vault, climb, dodge, barge, cover, stairs, peek, search
- Speech bubbles

**In the shelter**
- Both walk around; only the host gives out jobs, never to the survivor player 2 controls
- Player 2 can switch to any free survivor, watch, go to bed, wake the own survivor again
- Story events: the player it is about decides, everything else is a vote with a 5 second countdown
- Ready check: player 2 holds R before the host can start the next phase
- Skill points: player 2 for the survivor they control, the host for everybody
- Needs, health, skills, dogs, evicting, moving to another shelter

**With other mods and after game updates**
- Mod check when player 2 joins: both read which mod is missing or has another version on the other PC
- Scan at the start: reads what every other mod changes in the running game and keeps it the same on both PCs by itself: zombies and
  helpers it steers, its shelter events, its loot, bodies it bends. The log lists for each mod what is not synced
- Stand-in for a survivor of a mod that player 2 doesn't have
- New moves and new clothes (experimental) of other mods are shown on both PCs, if both have that mod
- Self-check: what no longer fits the game is turned off by itself, with its name on the screen

**On the screen**
- A turning pin above both survivors (host green, player 2 blue)
- Steam name, portrait and health of the friend at the bottom left
- Shakes of the screen belong to the player they happen to

**Since 2.0**
- Going down instead of dying: the other player holds E to help you up
- Healing on a trip with medicine and food
- "Find a game": a list of open games, with a passcode or password if you want
- Text chat, one pause for both, more zombies (1x to 3x), friendly fire (off by default)
- Survivor quests for two, achievements for both players
- Thai, and a `Translation.txt` for other languages

## Install

1. Install the [.NET 6 Desktop Runtime x64](https://dotnet.microsoft.com/download/dotnet/6.0) and [MelonLoader 0.7.5](https://github.com/LavaGang/MelonLoader/releases/tag/v0.7.5). Start the game once and close it.
2. Put `ITDCoop.dll` into the `Mods` folder of the game.
3. **Both PCs need the same version of the mod and of the game.** 2.0.2 can play with 2.0.1 and 2.0.0.

## Keys

| Key | What it does |
|---|---|
| T (hold) | ask the other player to trade |
| R (hold) | player 2: Ready / take it back |
| Space | while watching: play the survivor named at the bottom of the screen |
| F10 | the settings in tabs (Coop, and Companion with the AI Friend mod): all keys and numbers, Host or Stop |
| E (hold) | on a trip: help up a survivor who is down |
| H (hold) | on a trip: use the medicine or food from the third box on the other survivor next to you, or on yours |
| Enter | write to the other player |
| F11 | join or leave |

Settings: F10 in the game, they are kept in `UserData\ITDCoop.cfg` in the game folder.

## Build it yourself

You need:
- the .NET SDK (any version that can build `net6.0`) and the [.NET 6 runtime](https://dotnet.microsoft.com/download/dotnet/6.0) 6.0.36
- the game with [MelonLoader 0.7.5](https://github.com/LavaGang/MelonLoader/releases/tag/v0.7.5), started once. The first start creates `MelonLoader\Il2CppAssemblies`, which the project needs

If your game is not in Steam's standard folder, make a file `Local.props` next to `Directory.Build.props`:

```xml
<Project>
  <PropertyGroup>
    <GameDir>D:\SteamLibrary\steamapps\common\Into the Dead Our Darkest Days</GameDir>
  </PropertyGroup>
</Project>
```

Then:

```
dotnet build src/ITDCoop.csproj -c Release -o build
```

Close the game and copy `build\ITDCoop.dll` into its `Mods` folder.

This repository has no files of the game. The test tools are not part of it.

## Folders

| Folder | What |
|---|---|
| `src` | the mod. `src/Net` is the network part without any game code |
| `shared` | parts that the [AI Friend](https://www.nexusmods.com/intothedeadourdarkestdays/mods/73) mod uses too |
| `docs` | [how it works](docs/HOW-IT-WORKS.md) |

Country flags: [flagcdn.com](https://flagcdn.com).

## Good to know

- Make a backup of your save before you try the mod. Saves are in Steam's folder: `userdata\<your number>\2239710\remote`
- A bug? Copy `MelonLoader\Latest.log` before you start the game again, and write which map it was and what you did

A fan-made mod, not made or supported by PikPok.

## License

[MIT](LICENSE) for the code of this mod. The game, its name and the pictures of it in the banner belong to its makers. The country flags are from flagcdn.com.
