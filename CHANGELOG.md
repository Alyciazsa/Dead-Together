# History

Dates are Thailand time. "Protocol" is the number both PCs compare when joining.

## 2.0.2 (protocol 40)

Plays together with 2.0.1 and 2.0.0. The fix needs 2.0.2 on both PCs.

**Fixed**
- Garden, rain collector and distillery in your shelter: when work started there, player 2 still saw it as only planned for one more phase. Now both of you see at once that it has started.
- With some other mods, player 2 could get an error in the log while a map was loading.

## 2.0.1 (protocol 40)

Plays together with 2.0.0.

**Fixed**
- From the second trip on, the sign over somebody who is down could show a white box instead of the first aid kit.

## 2.0.0 (protocol 40; called 1.3 while it was made)

Both PCs need it.

**New**
- Going down instead of dying: a survivor at 0 health lies on the ground with twice the full health as temporary health, which drops 1 per second
  (hits take from it too). The other player holds E next to them for 3 seconds. They get up with 30 to 60 % health and an injury that needs an item
  at the shelter. The faster the help, the lighter the injury. Both down, or nobody else on the map: dead as before. The screen looks like the
  game's death screen while you are down.
- A third box next to the two weapon boxes, for medicine and food. Hold H for 5 seconds: on the other player next to you, or on yourself.
  When it is used up, the next one from the bag moves in.
- Healing kits heal half at once and half at the next phase. Going home or joining the other player counts as that phase, for healing only.
- Food heals on a trip, the most filling food 40 health, 1 per second. Without food you heal 1 health every 3 seconds, 30 health cost 1 hunger.
  It stops at 4 hunger, and whoever comes home with an empty hunger bar has 1 left to be able to eat.
- Text chat: Enter, type, Enter. In a box at the bottom right and as a bubble over the survivor for 4 seconds (slider and auto-hide on F10). The last 100 messages can be read again with the mouse wheel.
- Server list ("Find a game"): room name, Steam name of the host, survivors, day, ping, country with flag, room type. Lowest ping on top, sorting by
  every column, search for room or Steam name, filters "Hide locked", "Ping under 100" and by country.
- A game is private until the host opens it with Esc, "Open to public". Open: in the list, the host is asked about everybody. Passcode: not in the
  list, found by typing the 4 digits into the search. Password: in the list with a lock. The right digits let somebody in without a question.
  The digits never leave the host's PC, the lobby only holds a check value for a passcode room. After 4 wrong tries somebody has to wait.
- A room is in the list only while the host is in the shelter, the host is told so. Whoever was in the game before keeps it at the top of their list, waits during a trip and gets in when the host is home.
- Whoever joins from the list chooses a character first.
- At full health no medicine is used, food still works while somebody is hungry.
- More zombies when two play, 1x to 3x, at most 40 more on a map. They are not saved. An extra one wears other clothes of the same kind where the game has some.
- A page with all keys and numbers. The host's numbers count for both.
- Places for the follower mod: both players and the follower can help and heal each other.
- Pause: with both players on one map or in the shelter, the pause menu or F10 of either one stops the game for both. On two maps only the own one.
  Alone on a map, the question at its edge stops the game until it is answered.
- Friendly fire, off by default: guns and explosions can hurt the other player, melee weapons never.
- The settings are a window on F10 with the pages Coop and Companion (the second one only with the follower mod).
- The temporary health of whoever is down stands above them and on their card, for the one who still stands.
- Survivor quests for two: the quest belongs to the player who plays its survivor on that map. That player does the steps, says the lines and
  makes the choices, the other one sees the same places, talks and scenes. With the quest's survivor at home, on another map or only along as a
  follower, nothing of the quest is there. The quests of both players' survivors can run on one map.
- From the first scene of a quest on, the other player's survivor comes along by itself and that player watches with the same cameras. The control
  is back as soon as there is a fight, when the quest has nothing more to do on that map, when its player leaves, or after 60 seconds without a next step.
- The main quest that leads to an ending stays on the screen for both players. A survivor's own quest comes below it, only for the player who controls that survivor.
- Achievements count for both players: what one of you unlocks while playing together, and what is added to the long-term counts (places, survivors, endings, survivor quests).
- Whoever a quest puts on a map as a figure and who is really there with the other player is there only once: the real one stands in the talk.
- Spectate in the pause menu and in the bed of the shelter: watch, and take a character again with Space.
- The survivors in the shelter stand and walk at the same places on both PCs.
- The main menu shows the version, a click on it opens the mod's page.
- Thai for everything of the mod, and Translation.txt for every other language.

**Fixed**
- A survivor or a companion that was behind on the other PC could go on climbing in the air, stay stuck at the edge of a ledge or fall through the floor.
- Numbers changed in the F10 popup are shown on the page of Mod Menu too, with the right ends, and numbers changed there while hosting reach player 2.
- A trader's prices are the host's on both PCs (they were rolled on each PC). `src/Prices.cs`, message 102.
- A newcomer has the same health, needs and traits on both PCs. `Luck.cs`, NewcomerPrefix.
- Player 2 keeps their survivor when the game shows a newcomer (that switch looked like the player's own key). The card at the bottom shows the
  own survivor again too. `Tags.cs`, OwnCard.
- No pause menu in the middle of a quest talk (the talk window got stuck behind it). `Scenes.cs`, TalkPausePrefix.
- No co-op lines over the pictures of an ending. The name of the other player hides with its row in the survivor list.

- Somebody who stood still on the other PC could jump up to 1.5 m ahead with the first step and shuffle back: a correction of 2 cm was added again in every picture.
- Player 2 could stay on the loading picture for good when they went to watch the host's map: zombies of the host came in while the game was still making its own.
- A survivor who only turned on the spot didn't turn on the other PC.
- A line of a survivor was said by both survivors.
- After a talk the other player couldn't talk to the same person for 3 minutes.
- Player 2 got a black screen that never ended when a new day started with an event card.
- A conversation could close too early for the player who only watches, or its answers could stay on the screen.
- Some people of a survivor quest were missing on the other PC, or only one of you could talk to them.
- A talk of a survivor quest inside the shelter did not count when player 2 played that survivor.
- A new place that a quest of player 2 opened on the map could stay closed for the host.
- Somebody player 2 talked to could walk off in the middle of the talk.
- When somebody from a quest died on one PC, they were still alive on the other one.
- Steps and talks of an escape plan did not reach the other player until both were home.
- The ending of an escape plan could show for one player only, the other one was left on the map.
- Player 2's long-term achievement counts started over every day.
- The cards after an attack on the shelter show the same faces on both PCs.
- The blue picture after F11 in the main menu.
- After a game in co-op the own game works again without a restart. Leaving through the menu ends the co-op game.
- The pull towards the place on the other PC grows with the distance while somebody walks. Feet slid 22 to 31 cm per metre, now 10 to 14, as on the own PC.
- 2026-12-28: the friend's figure no longer takes a ladder it only passes (Walk.CatchUp: jump/climb only within 2.2 m of the place, climb up only above 1.6 m or when it stands below)

## 1.2.0 (25 December 2026, protocol 32)

Both PCs need this one, it can't join a game with an older version. Not for the Nexus page yet, that one stays about the game without other mods.

**New: other mods are found and kept the same by themselves.** Nothing here is made for one named mod.
- At the start the mod reads the code of every other mod and lists where it changes the running game. The log says for each mod how many of
  these places are the same on both PCs, and names the ones that are not. A mod that only adds items, survivors or looks has nothing to sync.
- Where a mod steers zombies or helpers, only the PC that leads the map lets it. The other PC is told the result, so nothing happens twice.
- Events a mod adds to the shelter by chance: the host decides which ones come, player 2 gets the same.
- Loot a mod puts into boxes or on the ground by chance: the PC that leads tells what lies on the map before it appears, the other one takes it over.
- A body that a mod bends by itself, such as a standing peek, is shown on the other PC.
- Once per trip both PCs compare which things the map has. What only one PC has is written into the log.

**Can't be synced:** menus and private data of a mod, its own save files, a mod that only one player has, and functions that a game update
gave another name (those are found by name; the self-check says which part is off).

**Fixed**
- Everything that 1.0.1 fixes.
- With different loaders on the two PCs, the mod check named the MelonLoader fix as a missing mod.

## 1.0.1 (25 December 2026, protocol 29)

Only for the Nexus page, made from 1.0.0. Can play together with 1.0.0, but only a PC with 1.0.1 has the fix. Not in 1.1.0; 1.2.0 has it too.

**Fixed**
- When one PC loaded a map faster than the other, what its player did in those seconds was lost on the slower PC: a box that was emptied still
  looked full there, a door that was hit was undamaged, and the bag of the faster player looked empty. The slower PC now keeps these messages
  while it loads and does all of it when it arrives.
- If the host is the slower one, player 2 waits until the host is on the map, and a message says so.

## 1.1.0 (25 December 2026, protocol 31)

Both PCs need this one, it can't join a game with 1.0.0. It replaces the build of 25 December 11:12 (protocol 30), which was never uploaded.

**New**
- Mod check: when player 2 joins, both players read which mods the other PC doesn't have, or has in another version. The full list is in the log.
- Moves that another mod plays past the game's own system are shown on the other PC, at home and on a trip, if both have that mod.
- Takedowns, noises and pushes of another mod count on both PCs: a takedown that a mod picks is the same one on both, zombies hear
  player 2's whistle, and a zombie that player 2 pushes away with a kicked door is pushed on the host's PC too.
- Experimental: clothes from other mods are shown on both PCs, whoever puts them on, if both have that mod.
- Self-check: at the start the mod looks up everything it uses of the game. If an update removed something, only that feature is off and its
  name is shown. If something important is missing, co-op stays off with a message.

**Fixed**
- Player 2 was stuck on the loading screen when the host's shelter had a survivor of a mod that player 2 doesn't have. Player 2's game now makes
  a stand-in: a normal survivor with the right name, health and traits, only in memory. The same goes for items and traits.
- From the second trip on, a move that is played past the game's own system could be missing on the other PC.
- A harmless error in the log about a shake of the screen while the way home loads.

## 1.0.0, build for the upload (25 December 2026, 04:02, protocol 29)

Replaces the build of 24 December 23:13, which was never uploaded. Both PCs need this one.

**New**
- Player 2 can spend skill points, only for the survivor they control. The host's game saves it and both PCs show the same. When both
  players pick a skill for the same survivor at the same moment, the host's pick counts.
- Player 2 can talk to strangers and recruit them. What the talk starts (doors that open, things that move) happens on both PCs.
  Only one player at a time can talk to the same person.

**Fixed**
- While one player talked to somebody, the camera of the other one could jump there too.
- A loose item that both players grab at the same moment goes to only one of them. The other reads "The other player was faster."
- Single things that are taken as a whole, such as the guitar in Hardwick's Trailer, stayed there for the friend after one player took them.
- With a controller or the arrow keys, the marker in the trade window jumped to the friend's bag when the friend added an item.
- When half a day passed without a trip, player 2 stayed on the old half day, with the old barricade, and could wake up as another survivor.
- After the ending of an escape plan player 2 could get stuck on a black loading screen.
- After a trip the shared store could show more of an item on player 2's PC than on the host's.
- The chandelier in Old Ballard fell only on the PC of the player who shot it down, and the zombie under it died only there.

## 1.0.0, final build for Nexus (24 December 2026, 23:13, protocol 28)

**New**
- The log says which PC is the host, how player 2 joined, the game build, the protocol, the map and the day. IP addresses, Steam names and
  Steam ids stay out of the mod's own lines, so players can post the file.
- What a map does by chance is the same on both PCs: which of several objects stands there, which event happens, when steam comes out of a pipe.
- The mod is called **Dead Together** (before: Darkest Days Together, in the log ITD Co-op). The file is still `ITDCoop.dll`.
- Joining a map later now also brings the state of all events there. Before, events that were already over could start a
  second time for the player who came later.
- Zombies that come out during a trip appear on both PCs (before only on the host's).
- Places that start an event when a survivor walks in start on both PCs, whoever walks in.
- The person who can be recruited on a map is the same on both PCs (each PC picked one by chance).
- A blow or a shove by the friend frees a survivor who is held by a zombie.
- Portrait of the friend during a trip, next to name and health.
- Spacebar takes a survivor while watching (was F9), with a button at the bottom of the screen like the game's own.

**Fixed**
- The screen of one player shook when the other one was hit.
- The shake of a killing blow was felt by both players. Now only the one who strikes feels it.
- From the second trip on, hits of the host did not arrive on player 2's PC, so a zombie the host killed could stay standing there.
  A zombie that player 2's PC still has although it is dead on the other one now falls there too.
- Zombies missing on one PC on Mitchum Powell Plaza and some other maps.
- A chair that blocks a door and is taken away by one player stayed there for the other (35 maps have such chairs).
- Steam vents and other dangers with a rhythm ran apart on the two PCs. They are now kept in step.
- The name card stayed wrong after player 2 died.
- Zombies that fight back while they stagger, their counter blows, the way they attack and where they look were different on player 2's PC.
- Place of zombie and survivor during a grab and right after it (was up to 2 m apart).
- Zombies near player 2 can notice player 2 the same way as the host (alert level).

**Changed**
- The pin above the head is 40% smaller.

**Known, not fixed** (fixed in the next build)
- With a controller or the arrow keys, the marker in the trade window jumps to the friend's bag when the friend adds an item.
  Cause: the game selects a slot again when the lists are drawn anew. The mouse is not affected.

## 1.0.0 (24 December 2026, 13:33, protocol 26)

- Trading: hold T next to the other player
- Votes on story events; the player an event is about decides alone
- Speech bubbles, thrown things (brick, bottle, bombs, alarm clock, grenade), barging doors, dodge, sprint attack
- Locks and things a survivor finds out are shared
- Evicting, skills, needs, dogs, moving to another shelter
- Nexus page text, 16 pictures, showcase video

## 0.7.1 (24 December 2026, 07:57, protocol 20)

- Map card numbers and packing screen for player 2
- Crouch, turn, peek, dodge and search moves; searched icon; box contents change live
- Normal loading screen instead of a look at the main menu
- The other survivor walks smoothly
- Rejoin where you left, with the same bag
- Player 2 holds R = Ready before the host can go on

## 0.7.0 (23 December 2026, 21:50, protocol 19)

- Join over Steam: lobby, invites, friends list
- Co-op in the main menu
- Several survivors per player on one trip; join the other map, or send home
- Question to the host when a survivor dies: continue or restart
- Pin above the head, name and health at the bottom left

## 0.5 to 0.6 (23 December 2026)

- Same map: zombies, doors, loot, damage, grabs, finishing moves on both PCs
- Two different maps at the same time
- At least two survivors can go out in co-op
- Banners disappear after 10 seconds, port 7777

## 0.3 to 0.4 (23 December 2026)

- Join by IP, both walk in the shelter, eat, sleep, watch
- First trips together, vaulting and climbing with the real moves

## 0.1 to 0.2 (23 December 2026)

- Two players on one PC (F8), first network connection
