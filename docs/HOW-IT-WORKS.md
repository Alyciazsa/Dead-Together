# How the mod works

## The idea

Both PCs run the whole game. Player 2 gets a copy of the host's save when joining and again at the start of every trip, so
both start from the same world. After that only changes are sent, about 30 small messages per second.

**Who decides what**

| What | Who decides |
|---|---|
| Moves, health and bag of a survivor | the PC of the player who controls that survivor |
| Zombies, boxes, doors, events on a map | the PC that **leads** the map: the host when both are there, otherwise the player who is there alone |
| Jobs, day, store, story in the shelter | the host |
| Votes, trades | both |

The other PC shows a **copy** of the survivor (in the code: `puppet`). It gets the same buttons as the real one and does the
moves with the game's own animations. `Walk.cs` keeps it at the right place.

Zombies think only on the PC that leads. The other PC gets what they decided (buttons, path, emote, alert level, the way to
attack) and the game's own characters play it.

## Files in `src`

| File | Job |
|---|---|
| `CoopMod.cs` | start of the mod, settings, the old two players on one PC mode (F8) |
| `Online.cs` | the connection, the shelter, the main loop, the list of incoming messages |
| `Net\Protocol.cs` | all messages with their numbers and content; `Version` must be the same on both PCs |
| `Net\TcpLink.cs`, `Net\SteamStream.cs` | the line between the PCs, over TCP or Steam |
| `Menu.cs`, `Steam.cs`, `SteamApi.cs` | Co-op in the main menu, Steam lobby and invites |
| `Browser.cs`, `Lobbies.cs`, `Widgets.cs`, `Flags.cs` | "Find a game": the list, opening a game (open, passcode, password), the windows in the game's style, the flags |
| `data\flags.bin` | 250 country flags in one file, made from the pictures of flagcdn.com (`w40.zip`, free to use); two letters and the picture for each |
| `Map.cs`, `MapInfo.cs`, `Packing.cs`, `Ready.cs` | map table, map cards, packing, Ready |
| `Trip.cs`, `Runs.cs`, `Home.cs` | start and end of a trip, one or two maps, joining a map later, coming home |
| `Moves.cs`, `Walk.cs`, `Hands.cs`, `Flying.cs` | the other survivor: moves, place, what it holds, what it throws |
| `Npcs.cs`, `Habits.cs` | zombies and other people |
| `Damage.cs`, `Fight.cs`, `Death.cs`, `Choice.cs` | hits, grabs and finishing moves, death, the question after a death |
| `Things.cs`, `Spots.cs`, `Knowledge.cs`, `Searched.cs` | doors and objects, places that start events, what somebody found out |
| `Bags.cs`, `Loot.cs`, `Taking.cs`, `Trade.cs` | bags, boxes, who gets a loose item, trading |
| `Decide.cs`, `Leaving.cs`, `Talk.cs`, `Barks.cs` | story events and votes, evicting and skills, talks with strangers and recruiting, speech bubbles |
| `Tags.cs`, `Prompt.cs`, `Shake.cs` | pin, name, portrait, health; the Space button; shakes of the screen |
| `OtherMods.cs`, `StandIns.cs` | compares the mods of both PCs; the host sends all survivors, items and traits it knows, player 2's game gets a stand-in for each one it doesn't know |
| `Clips.cs`, `Clothes.cs`, `Noises.cs` | moves, clothes, noises and pushes that come from other mods |
| `ModScan.cs`, `ModTap.cs` | reads the code of every other mod: where it changes the running game, how that reaches the other PC (the list `watched`), and lets only the PC that leads do what steers zombies and helpers |
| `ModEvents.cs`, `Layouts.cs`, `MapCheck.cs`, `Poses.cs` | shelter events of a mod, loot that a mod puts on a map, comparing the things of a map, a body that a mod bends by itself |
| `Downed.cs`, `Healing.cs`, `FriendlyFire.cs`, `Crowd.cs` | down and up again, medicine and food and slow healing, bullets and bombs that hurt the other player, more zombies |
| `Chat.cs`, `Pause.cs`, `Settings.cs` | the text chat, one pause for both, the settings behind F10 |
| `Third.cs` | what the AI Friend mod asks and tells (it finds these functions by name): who is down, helping, giving medicine, things by id |
| `SelfCheck.cs` | the list of parts, what each needs from the game, and turning a part off |

## Things that are easy to get wrong

- **Never hook a method that does nothing.** The game shares one piece of code between all empty methods (and other short
  ones that are the same). A hook on one hits all of them. Known: `PlayableCharacterManager.IsSelectedCharacter`,
  `WeaponScreenShakeComponent.OnWeaponActionStoppedInternal`.
- **Never hook a method that returns a `UniTask`.** The game crashes.
- A hook that never runs: the game calls another copy of the code. Hook the next method up or down (`CharacterScreenShaker.OnDamage`
  never runs, `GenerateImpulseForCauses` does).
- A hook goes through `Hook(...)` and `Target(...)`, inside the `Patch...` function of its part (`SelfCheck.cs`), so that a missing function
  turns off only that part. Only what co-op can't do without belongs in `HookNeeded`.
- A survivor's stamina and equipment slots are not in the save, the game fills them in from the survivor's data before the shelter loads.
  A stand-in comes later, so `StandIns.cs` calls `PopulateSurvivorModel` for it. Without that player 2 hangs on the loading screen.
- The game shows a text only by its key. Unknown keys get a `#` in front, so a new name needs an entry in `m_baseLocSet.m_stringTable`.
- Clothes: only the kind of the clothing is compared. Each PC may have a number of its own for the same thing.
- What comes for a map while this PC still loads it must be kept (`earlyMail` in `Trip.cs`), otherwise it is lost and the maps differ for the
  whole trip. A new kind of message about a map belongs into `IsEarly`. If the host is the slower one, player 2 waits (`WaitsForHost`).
- A mod that rolls its own dice gives each PC another result. Never sync the mod's function, tell the result of the PC that leads.
- Player 2 must never save.
- Do not write into the shared `MelonPreferences.cfg`; the mod has its own `ITDCoop.cfg`.
- Do not replace the DLL while the game runs.
- `m_npcStatuses` gets a new zombie a moment after the zombie itself is there.
- Ids of things in a map are the same on both PCs, except for boxes and bodies that the game makes while loading. Those are
  matched by name and place (`ThingId`).
- What a survivor holds is not in the save; `Hands.cs` sends it.
- The game does not move the body of somebody who stands still. A correction in `Walk.cs` therefore has to start from the motor's own place
  (`_transientPosition`), not from the place on the screen. Otherwise it adds up in every frame and comes out as a jump with the first step.
- How fast somebody walks is in the attributes of the character, and the walk animation divides by it. Two people with different attributes
  need different animations for the same speed, otherwise the feet slide.
- A text object of the game (SmartText) loses its script when the game leaves its scene. Never keep one as a template.
- A room is in the public list only while the host is in the shelter and the second place is free (`Lobbies.cs`).
