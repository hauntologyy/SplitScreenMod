# Split-Screen Mod (Arkham Origins)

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
4. Start the game and choose MULTIPLAYER on the main menu to add P2. A second controller is needed for P2.

## Choosing P2's character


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

## Crime scenes
Only P1 is doing these at the moment, giving every player working evidence scanners is a possibility but for the moment this is what works.

## Troubleshooting
- Logging is off by default. Set `mod_log = true` in `mod.toml` to turn it on. The log is `Logs\SplitScreenMod-log.txt` inside this mod's folder. Each game session starts with a `===== session` line, and a log over 5 MB is moved to `SplitScreenMod-log.old.txt`. Send it when reporting a problem.

## 📄 License

MIT License. See `LICENSE.md`.
