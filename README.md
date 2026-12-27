# Split-Screen Mod for Batman Arkham Origins

<img width="910" height="512" alt="image2" src="20261227161238_1.jpg" />

##  About
Adds up to 4 player splitscreen to Batman: Arkham Origins. Ported from the Arkham City split-screen mod and built for the Arkham Origins BmSDK mod.

##  Warning
This is a work in progress. The story has been tested a few times, there are some rough fixes throughout the story but every story boss but copperhead has been tested and works with either player.

##  NOTICE
This mod was made for the unofficial BmSDK port found here https://github.com/Minty1804/BmSDK-AO
##  Getting started
1. Install BmSDK for Arkham Origins.
2. Extract this .zip into `\Batman Arkham Origins\SinglePlayer\BMGame\Mods` (create the Mods folder if BmSDK hasn't already). Nothing else in the game folder is changed.
3. Your `Mods` folder should now have a `SplitScreenMod-AO` folder inside it.
4. Start the game and choose SPLITSCREEN on the main menu to add P2. A second controller is needed for P2.

## Controls
Keyboard (in game):
- O: Remove a player
- T: Teleport all players to P1 (if you get stuck)
- Y: Teleport all players to P2 (if you get stuck)
- V: Toggle ghost (if you get stuck)
- F8: Switch post-processing off / on for both players
- PageUp / PageDown / Home: widen / narrow / reset the field of view
- NumPad5: Unstick the evidence scanner if a crime scene freezes

P2 controller gadgets are not currently the native controls but work the same, if you can't double tap to a gadget try holding in the direction.

##  Boss fights
Origins' bosses are designed specifically around one player, this mod tries to change that so that multiplayer can be a seamless experience where anyone can fight and anyone can finish the fight.

##  Falling through the city
The city has pretty bad LOD ranges compared to Arkham City and if your extra players choose someone without a cape they won't be able to get around at the same speeds, at the players expense any player who is caught too far away in the open world without a cape will get sent over and tethered to p1 when they glide.

## General Changes
Since XP is finite and I haven't looked into extending it currently every player shares P1's upgrades including health, armor and combat moves if you're Batman.

Critical Strikes are turned on by default for everyone, since they're usually gained in a side mission that's untested for splitscreen.

If P2, P3 or P4 dies, every player gets the game over and the checkpoint reloads, the same as when P1 dies, so nobody is left waiting for P1 to finish. Set `shared_game_over = false` in `mod.toml` to turn this off.

## New in V1.0
- Shared game over when any player dies (see above).
- 3 and 4 player HUD layouts, including boss bars for every player (mirrored on the right-hand panes).
- Experimental, not yet tested in play (each can be turned off in `mod.toml`):
  - `cutscene_isolation`: story cutscenes fill the screen for P1, and P2-P4 are hidden until they end.
  - `district_streaming`: the open world also loads the city around P2-P4, so they don't fall through far-away buildings.
  - `evidence_share`, `evidence_trails_all_players`, `evidence_native_overlay`: crime scene evidence is shared by every player.
  - `player_hooks`: some game moments that always used P1 now use the player who is acting.

## Crime scenes
Tested in two player with success, any character should be able to do these but currently it's one at a time and some visuals depend on P1 having their detective mode on.

## Troubleshooting
- Logging is off by default. Set `mod_log = true` in `mod.toml` to turn it on. The log is `Logs\SplitScreenMod-log.txt` inside this mod's folder. Each game session starts with a `===== session` line, and a log over 5 MB is moved to `SplitScreenMod-log.old.txt`. Send it when reporting a problem.

##  License

MIT License. See `LICENSE.md`.
