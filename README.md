# Split-Screen Mod for Arkham Origins, rebuilt on the repo

A separate build of the Origins split-screen mod. Its base is the upstream repo
([etkramer/SplitScreenMod](https://github.com/etkramer/SplitScreenMod), commit `26cb41d`, 2026-12-29), and everything
written for Origins sits in its own folders.

**Not tested in game.** It compiles against Origins' BmSDK with 0 errors. Do not load it together with
`SplitScreenMod-AO`: both hook the same game functions. To try it, move `SplitScreenMod-AO` out of
`SinglePlayer\BMGame\Mods` and put this folder there.

## Layout

| Folder | What is in it |
|---|---|
| `scripts\` (all but `Origins\`) | The repo's tree, file for file. A file is either active or parked. |
| `scripts\Origins\Core` | Origins' own general fixes, and the Origins versions of repo scripts that need game addresses |
| `scripts\Origins\Menu` | Co-op menu, character select and pick, pads and menu input, removing a player |
| `scripts\Origins\Shared` | Shared gadgets, upgrades, health, evidence scans, XP trails |
| `scripts\Origins\Hud` | The extra players' HUD and every HUD placement script |
| `scripts\Origins\Story` | Scripts tied to one boss or story section |
| `scripts\Origins\Dev` | Logs, probes and test drivers; leave out of a release |

## Repo files

Every change to a repo file is marked `AO:` in the file.

**Active, unchanged:** `Native\GameBuild.cs`, `Native\PInvoke.cs`, `Gameplay\SplitScreenChallenges.cs`,
`Gameplay\SplitScreenCombatTargeting.cs`, `Gameplay\SplitScreenInvert.cs`, `Rendering\SplitScreenInvestigation.cs`,
`SlowMo\RemoveFinisherCameras.cs`, `World\SplitScreenCameraRescue.cs`.

**Active, ported:** `SplitScreen.cs` (three hooks into `Origins\Core\SplitScreen.Origins.cs`), `SplitScreenConfig.cs`,
`GameState.cs`, `Gameplay\SplitScreenCombat.cs`, `Gameplay\SplitScreenCombatGrouping.cs`,
`Gameplay\SplitScreenPredator.cs`, `Gameplay\SplitScreenSequencer.cs`, `World\SplitScreenDoors.cs`.

**Parked:** the other 24 files. Each starts with `// AO: PARKED`, the reason, and the Origins script that does its job.
The repo's code is kept under `#if SPLITSCREEN_CITY`, unchanged, so the file still matches the repo and a later repo
update can be merged over it.

## Options

`mod.toml` is the Origins mod's, with two repo names added: `2p_horizontal_layout` (was `layout_horizontal`) and
`first_controller_plays_p2` (no effect yet: its script is parked).
