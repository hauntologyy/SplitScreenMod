using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using EAspectRatioAxisConstraint = BmSDK.GameObject.EAspectRatioAxisConstraint;
using ESplitScreenType = BmSDK.Engine.GameViewportClient.ESplitScreenType;

namespace Etkramer.SplitScreen;

[Script]
public class SplitScreen : Script
{
    public static SplitScreen Instance { get; private set; } = null!;

    public TomlTable Options => (TomlTable)Mod.Config["options"];
    public bool UseHorizontalLayout => Convert.ToBoolean(Options["layout_horizontal"]);
    public bool UseLetterboxing => Convert.ToBoolean(Options["letterboxing"]);

    // Which axis keeps the game's FOV in fullscreen panes. Missing/unknown value -> "x".
    public EAspectRatioAxisConstraint FovAxis =>
        (Options.TryGetValue("fov_axis", out var v) ? Convert.ToString(v)?.Trim().ToLowerInvariant() : "x") switch
        {
            "y" => EAspectRatioAxisConstraint.AspectRatio_MaintainYFOV,
            "major" => EAspectRatioAxisConstraint.AspectRatio_MajorAxisFOV,
            _ => EAspectRatioAxisConstraint.AspectRatio_MaintainXFOV,
        };

    public SplitScreen()
    {
        Instance ??= this;
    }

    // One full-screen view for P1 instead of two panes on the frontend (main menu, character select...), so the menus look like
    // single player; the split view comes back once a map is loaded. P2 stays joined; their pane just has zero size.
    public static bool InFrontend { get; private set; }
    public static bool SingleView => InFrontend || SharedView || CutsceneView;

    // One full-screen view while every player looks through the same cutscene camera (2026-12-15, see
    // SplitScreenCutsceneView). Kept apart from SharedView so a tracking camera ending can't split the screen mid-cutscene.
    public static bool CutsceneView { get; private set; }

    public static void SetCutsceneView(bool on, string why)
    {
        if (on == CutsceneView)
        {
            return;
        }
        CutsceneView = on;
        ModLog.Write(on ? $"CutsceneView: one full-screen view ({why})" : $"CutsceneView: over ({why})");
        Relayout();
    }

    // One full-screen view (P1's) for a moment in game, e.g. while the level's tracking camera shows both players from a
    // set path (2026-12-11, user: "bring back one single wide view with both players when in that perspective").
    // 2 players only (the 2-player layout is the one customised below).
    public static bool SharedView { get; private set; }
    public static string SharedViewWhy { get; private set; } = "";

    public static void SetSharedView(bool on, string why)
    {
        if (on == SharedView)
        {
            return;
        }
        SharedView = on;
        SharedViewWhy = on ? why : "";
        ModLog.Write(on ? $"SplitScreen: one shared full-screen view ({why})" : $"SplitScreen: split view again ({why})");
        Relayout();
    }

    private static string SingleWhy => InFrontend ? "frontend" : CutsceneView ? "cutscene" : SharedViewWhy;

    private static void Relayout()
    {
        try
        {
            var vp = Game.GetGameViewportClient();
            vp.UpdateActiveSplitscreenType();
            vp.LayoutPlayers();
        }
        catch (Exception e)
        {
            ModLog.Write($"SplitScreen: relayout failed: {e.GetType().Name}: {e.Message}");
        }
    }

    public override void OnTick()
    {
        base.OnTick();

        try
        {
            GhostTick();
        }
        catch (Exception e)
        {
            s_manualGhost = false;
            ModLog.Write($"Ghost: stopped: {e.GetType().Name}: {e.Message}");
        }

        bool frontend;
        try
        {
            frontend = Game.GetGameInfo()?.IsFrontend() ?? false;
        }
        catch
        {
            return;
        }
        if (frontend == InFrontend)
        {
            return;
        }

        InFrontend = frontend;
        ModLog.Write(frontend ? "SplitScreen: frontend - single full-screen view" : "SplitScreen: in game - split view");
        try
        {
            var vp = Game.GetGameViewportClient();
            vp.UpdateActiveSplitscreenType();
            vp.LayoutPlayers();
        }
        catch (Exception e)
        {
            ModLog.Write($"SplitScreen: relayout failed: {e.GetType().Name}: {e.Message}");
        }
    }

    public override void Main()
    {
        // Allow up to 4 players
        Game.GetGameInfo().MaxPlayers = 4;
        RGameInfo.DefaultObject.MaxPlayers = 4;

        ModLog.Write(
            $"SplitScreen: ARKHAM ORIGINS port v2 loaded (letterboxing={UseLetterboxing}, layout_horizontal={UseHorizontalLayout}, fov_axis={FovAxis})"
        );
    }

    // The original "press G in the menu to add P2" key. Off: P2 joins through the main menu's CO-OP button
    // (SplitScreenCharacterSelect). Set true to bring the key back.
    private const bool GKeyJoinEnabled = false;

    // Debug actions based on key press.
    public override void OnKeyDown(Keys key)
    {
        if (Game.GetGameInfo().IsFrontend())
        {
            if (key == Keys.G && GKeyJoinEnabled)
            {
                var engine = Game.GetEngine();

                var gameViewport = Game.GetGameViewportClient();
                var error = new FString();
                var newPlayer = gameViewport.CreatePlayer(
                    engine.GamePlayers.Count,
                    out error,
                    true
                );

                Debug.Log(
                    $"CreatePlayer: newPlayer={(newPlayer == null ? "null" : "ok")}, error='{error}', playerCount={engine.GamePlayers.Count}"
                );
            }
            else if (key == Keys.O)
            {
                var engine = Game.GetEngine();

                if (engine.GamePlayers.Count < 2)
                {
                    Debug.LogWarning("No players currently active to remove");
                    return;
                }

                // Remove the most recently added player, never P1
                var gameViewport = Game.GetGameViewportClient();
                gameViewport.RemovePlayer(engine.GamePlayers[engine.GamePlayers.Count - 1]);
            }
        }
        else
        {
            if (key == Keys.L)
            {
                // Diagnostic: which characters/pawns exist right now (helps pick valid names for mod.toml).
                try
                {
                    Characters.SplitScreenCharacter.LogSlots(Game.GetGameRI(), "L key");
                    var eng = Game.GetEngine();
                    for (var i = 0; i < eng.GamePlayers.Count; i++)
                    {
                        var pawn = eng.GamePlayers[i]?.Actor?.Pawn;
                        ModLog.Write($"Players: P{i + 1} pawn={(pawn == null ? "null" : pawn.GetType().Name)} at {pawn?.Location}");
                    }
                }
                catch (Exception e)
                {
                    ModLog.Write($"L key failed: {e.GetType().Name}: {e.Message}");
                }
            }
            else if (key == Keys.T)
            {
                TeleportAllTo(0, logged: ShiftHeld());
            }
            else if (key == Keys.Y)
            {
                TeleportAllTo(1, logged: ShiftHeld());
            }
            else if (key == Keys.V)
            {
                ToggleGhost();
            }
        }
    }

    // V: ghost (fly through walls) on and off for P1. Game.GetCheatManager() came back empty in co-op (2026-12-11:
    // "OnKeyDown threw NullReferenceException"), so the cheat manager is taken from P1's controller, made if missing.
    private static void ToggleGhost()
    {
        try
        {
            var pc = Game.GetEngine().GamePlayers.Count > 0 ? Game.GetEngine().GamePlayers[0]?.Actor as PlayerController : null;
            if (pc == null)
            {
                ModLog.Write("Ghost: no P1 controller");
                return;
            }
            // 2026-12-11: no cheat manager in co-op, so ghost was done by hand like the engine's Ghost cheat (collision
            // off, PHYS_Flying, PlayerFlying state). 2026-12-13 (user): that changed his movement but he couldn't fly
            // or pass walls: Batman's own movement code puts his physics back and moves him with collision every
            // frame. So the mod now flies him itself (GhostTick): physics off, collision off, and his position moved
            // each frame from P1's input along the camera's view.
            ManualGhost(pc);
        }
        catch (Exception e)
        {
            ModLog.Write($"Ghost: failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private static bool s_manualGhost;
    private static (bool Actors, bool Block, bool World) s_ghostWas;

    private static void ManualGhost(PlayerController pc)
    {
        var pawn = pc.Pawn;
        if (pawn == null)
        {
            ModLog.Write("Ghost: P1 has no pawn");
            return;
        }
        if (!s_manualGhost)
        {
            s_ghostWas = (pawn.bCollideActors, pawn.bBlockActors, pawn.bCollideWorld);
            s_ghostPawn = pawn;
            s_ghostLast = Environment.TickCount64;
            s_ghostPos = pawn.Location;
            s_manualGhost = true;
            GhostHold(pawn);
            ModLog.Write("Ghost: on for P1 (the mod flies him: left stick / WASD move along the camera, RT / Space up, LT / Ctrl down, " +
                         "hold A or Shift for 4x speed; no collision)");
        }
        else
        {
            s_manualGhost = false;
            s_ghostPawn = null;
            pawn.bCollideWorld = s_ghostWas.World;
            pawn.SetCollision(s_ghostWas.Actors, s_ghostWas.Block, false);
            pawn.Velocity = Vector3.Zero;
            pawn.SetPhysics(Actor.EPhysics.PHYS_Falling, false);
            pc.bCheatFlying = false;
            ModLog.Write($"Ghost: off for P1 (falling from {pawn.Location})");
        }
    }

    private static Pawn? s_ghostPawn;
    private static long s_ghostLast;
    private static Vector3 s_ghostPos;
    private const float GhostSpeed = 900f; // units per second (about 9 m/s), 4x with A / Shift

    // Physics and collision off; Batman's movement code turns them back on every frame, so this runs every tick.
    private static void GhostHold(Pawn pawn)
    {
        if (pawn.Physics != Actor.EPhysics.PHYS_None)
        {
            pawn.SetPhysics(Actor.EPhysics.PHYS_None, false);
        }
        if (pawn.bCollideActors || pawn.bBlockActors)
        {
            pawn.SetCollision(false, false, false);
        }
        pawn.bCollideWorld = false;
        pawn.Velocity = Vector3.Zero;
        pawn.Acceleration = Vector3.Zero;
    }

    // Each tick while ghosting: hold P1 where the mod put him (so the game's own movement can't drag him) and move
    // him by P1's input along the camera's view.
    private static void GhostTick()
    {
        if (!s_manualGhost)
        {
            return;
        }
        var pawn = s_ghostPawn;
        var engine = Game.GetEngine();
        var pc = engine.GamePlayers.Count > 0 ? engine.GamePlayers[0]?.Actor : null;
        if (pawn == null || !pawn.IsValid || pc == null || !ReferenceEquals(pc.Pawn, pawn))
        {
            s_manualGhost = false;
            s_ghostPawn = null;
            ModLog.Write("Ghost: off (P1's pawn changed or is gone)");
            return;
        }
        var now = Environment.TickCount64;
        var dt = Math.Clamp((now - s_ghostLast) / 1000f, 0f, 0.1f);
        s_ghostLast = now;

        GhostHold(pawn);

        // input: P1's pad (left stick, triggers, A for speed) plus the keyboard
        float fwd = 0, side = 0, up = 0;
        var fast = false;
        var padId = engine.GamePlayers[0]?.ControllerId ?? 0;
        if (Gameplay.SplitScreenMenuInput.PadSticks(padId, out var lx, out var ly, out var lt, out var rt))
        {
            fwd += ly;
            side += lx;
            up += rt - lt;
            fast |= Gameplay.SplitScreenMenuInput.PadButtons(padId, out var b) && (b & 0x1000) != 0;
        }
        bool K(Keys k) => BmSDK.Framework.Keyboard.IsDown(k);
        if (K(Keys.W)) fwd += 1;
        if (K(Keys.S)) fwd -= 1;
        if (K(Keys.D)) side += 1;
        if (K(Keys.A)) side -= 1;
        if (K(Keys.Space)) up += 1;
        if (K(Keys.ControlKey) || K(Keys.LControlKey)) up -= 1;
        fast |= ShiftHeld();

        // camera view: forward follows the camera's yaw and pitch, so looking up and pushing forward climbs
        var loc = s_ghostPos;
        if (fwd != 0 || side != 0 || up != 0)
        {
            var rot = default(Rotator);
            if (pc.PlayerCamera is { } cam)
            {
                cam.GetCameraViewPoint(out _, out rot);
            }
            var yaw = rot.Yaw * MathF.PI / 180f;   // BmSDK rotators are in degrees
            var pitch = rot.Pitch * MathF.PI / 180f;
            var forward = new Vector3(MathF.Cos(yaw) * MathF.Cos(pitch), MathF.Sin(yaw) * MathF.Cos(pitch), MathF.Sin(pitch));
            var right = new Vector3(-MathF.Sin(yaw), MathF.Cos(yaw), 0f);
            var move = forward * fwd + right * side + Vector3.UnitZ * up;
            if (move.Length() > 1f) move = Vector3.Normalize(move);
            loc += move * GhostSpeed * (fast ? 4f : 1f) * dt;
            s_ghostPos = loc;
        }
        if (Vector3.Distance(pawn.Location, loc) > 1f)
        {
            pawn.SetLocation(loc);
        }
    }

    private static bool ShiftHeld() =>
        BmSDK.Framework.Keyboard.IsDown(Keys.ShiftKey)
        || BmSDK.Framework.Keyboard.IsDown(Keys.LShiftKey)
        || BmSDK.Framework.Keyboard.IsDown(Keys.RShiftKey);

    private static int s_teleports;

    // T / Y: teleport every player to P1 / P2 (regular). Shift+T / Shift+Y: the same teleport, logged - a "Teleport:" report
    // with every player's controller, pawn, health and position before and after, written to Logs\SplitScreenMod-log.txt even
    // when mod_log = false. A player whose pawn is missing (dead, respawning, mid-load) is skipped instead of crashing.
    private static void TeleportAllTo(int target, bool logged)
    {
        var label = $"#{++s_teleports} {(logged ? "Shift+" : "")}{(target == 0 ? "T" : "Y")} -> P{target + 1}";
        try
        {
            var engine = Game.GetEngine();
            if (target >= engine.GamePlayers.Count)
            {
                if (logged)
                {
                    ModLog.Force($"Teleport[{label}]: no P{target + 1} to teleport to | {World.RestartLog.Snapshot()}");
                }
                else
                {
                    Debug.LogWarning("No other players to teleport");
                }
                return;
            }

            var dest = engine.GamePlayers[target]?.Actor?.Pawn;
            if (dest == null || !dest.IsValid)
            {
                var msg = $"Teleport[{label}]: P{target + 1} has no pawn right now; nothing moved";
                if (logged)
                {
                    ModLog.Force($"{msg} | {World.RestartLog.Snapshot()}");
                }
                else
                {
                    ModLog.Write(msg);
                }
                return;
            }

            if (logged)
            {
                ModLog.Force($"Teleport[{label}]: before | {World.RestartLog.Snapshot()}");
            }

            var loc = dest.Location;
            var rot = dest.Rotation;
            var moved = 0;
            var skipped = 0;
            for (var i = 0; i < engine.GamePlayers.Count; i++)
            {
                if (i == target)
                {
                    continue;
                }
                var pawn = engine.GamePlayers[i]?.Actor?.Pawn;
                if (pawn == null || !pawn.IsValid)
                {
                    skipped++;
                    continue;
                }
                pawn.Location = loc;
                pawn.Rotation = rot;
                moved++;
            }

            if (logged)
            {
                ModLog.Force(
                    $"Teleport[{label}]: moved={moved} skipped(no pawn)={skipped} to ({loc.X:0},{loc.Y:0},{loc.Z:0}) | after | {World.RestartLog.Snapshot()}"
                );
            }
        }
        catch (Exception e)
        {
            var msg = $"Teleport[{label}]: failed: {e.GetType().Name}: {e.Message}";
            if (logged)
            {
                ModLog.Force(msg);
            }
            else
            {
                ModLog.Write(msg);
            }
        }
    }

    // Ensure correct split type is used
    [Redirect(typeof(GameViewportClient), nameof(GameViewportClient.UpdateActiveSplitscreenType))]
    public static void UpdateActiveSplitscreenTypeRedirect(GameViewportClient self)
    {
        var engine = Game.GetEngine();

        var splitType = engine.GamePlayers.Count switch
        {
            1 => ESplitScreenType.eSST_NONE,
            2 when SingleView => ESplitScreenType.eSST_NONE,
            2 => Instance.UseHorizontalLayout
                ? ESplitScreenType.eSST_2P_HORIZONTAL
                : ESplitScreenType.eSST_2P_VERTICAL,
            3 => ESplitScreenType.eSST_3P_FAVOR_TOP,
            4 => ESplitScreenType.eSST_4P,
            _ => self.DesiredSplitscreenType,
        };

        self.ActiveSplitscreenType = splitType;
    }

    [Redirect(typeof(GameViewportClient), nameof(GameViewportClient.LayoutPlayers))]
    public static void LayoutPlayersRedirect(GameViewportClient self)
    {
        // Run original
        self.LayoutPlayers();

        var engine = Game.GetEngine();

        // 3-4 players: the engine's own split, except in the menus (2026-12-12, user: the split showed on the main menu and
        // the character select after picking the player count) and while a shared view is on (tracking camera): then P1 gets
        // the whole screen and every other player no pane, as with 2 players.
        if (engine.GamePlayers.Count >= 3 && SingleView)
        {
            for (var i = 0; i < engine.GamePlayers.Count && i < 4; i++)
            {
                var s = engine.GamePlayers[i];
                s.Origin.X = 0f;
                s.Origin.Y = 0f;
                s.Size.X = i == 0 ? 1f : 0f;
                s.Size.Y = i == 0 ? 1f : 0f;
            }
            LogLayout(self, $"solo P1 of {engine.GamePlayers.Count} ({SingleWhy})");
            return;
        }

        // 4 players (2026-12-17, user: set all the sizes before launching): four equal 16:9 quarters, written out so each is
        // exactly the size of the 3-player bottom panes the 4-player HUD is seeded from. P1 top left, P2 top right, P3 bottom
        // left, P4 bottom right (the engine's own eSST_4P order). Each pane's view takes its aspect from its size
        // (SplitScreenAspect / SplitScreenRendering), and a 16:9 pane gets no wide-FOV change, as the 3-player bottom panes.
        if (engine.GamePlayers.Count >= 4)
        {
            for (var i = 0; i < 4; i++)
            {
                var s = engine.GamePlayers[i];
                s.Origin.X = i % 2 == 0 ? 0f : 0.5f;
                s.Origin.Y = i < 2 ? 0f : 0.5f;
                s.Size.X = 0.5f;
                s.Size.Y = 0.5f;
            }
            LogLayout(self, "4 players: 2x2 quarters");
            return;
        }

        // Only 2-player layouts are customised below (3P uses the engine default).
        if (engine.GamePlayers.Count != 2)
        {
            return;
        }

        // Frontend menus: P1 gets the whole screen, P2 gets no pane at all.
        if (SingleView)
        {
            var s1 = engine.GamePlayers[0];
            var s2 = engine.GamePlayers[1];
            s1.Origin.X = 0f;
            s1.Origin.Y = 0f;
            s1.Size.X = 1f;
            s1.Size.Y = 1f;
            s2.Origin.X = 0f;
            s2.Origin.Y = 0f;
            s2.Size.X = 0f;
            s2.Size.Y = 0f;
            LogLayout(self, $"solo P1 ({SingleWhy})");
            return;
        }

        // NOTE: UE3 naming - "HORIZONTAL" means the dividing line is horizontal (P1 on top,
        // P2 on the bottom); "VERTICAL" means the dividing line is vertical (side by side).
        var isStacked = self.ActiveSplitscreenType == ESplitScreenType.eSST_2P_HORIZONTAL;
        var isSideBySide = self.ActiveSplitscreenType == ESplitScreenType.eSST_2P_VERTICAL;
        if (!isStacked && !isSideBySide)
        {
            return;
        }

        var p1 = engine.GamePlayers[0];
        var p2 = engine.GamePlayers[1];

        if (Instance.UseLetterboxing)
        {
            // Legacy behaviour: shrink each pane to a centred 16:9 box (black bars around it).
            if (isStacked)
            {
                p1.Size.X = 0.5f;
                p1.Origin.X = 0.25f;
                p2.Size.X = 0.5f;
                p2.Origin.X = 0.25f;
            }
            else
            {
                p1.Size.Y = 0.5f;
                p1.Origin.Y = 0.25f;
                p2.Size.Y = 0.5f;
                p2.Origin.Y = 0.25f;
            }
            LogLayout(self, "letterboxed");
            return;
        }

        // Fill the whole screen. The geometry is written out explicitly (rather than trusting
        // whatever the original LayoutPlayers left behind) so each pane is guaranteed to cover
        // its entire half of the screen - e.g. two 8:9 panes on a 16:9 display, like LEGO Batman.
        if (isSideBySide)
        {
            p1.Origin.X = 0f;
            p1.Origin.Y = 0f;
            p1.Size.X = 0.5f;
            p1.Size.Y = 1f;

            p2.Origin.X = 0.5f;
            p2.Origin.Y = 0f;
            p2.Size.X = 0.5f;
            p2.Size.Y = 1f;
        }
        else
        {
            p1.Origin.X = 0f;
            p1.Origin.Y = 0f;
            p1.Size.X = 1f;
            p1.Size.Y = 0.5f;

            p2.Origin.X = 0f;
            p2.Origin.Y = 0.5f;
            p2.Size.X = 1f;
            p2.Size.Y = 0.5f;
        }

        // Panes are 8:9 (or 16:4.5 when stacked), so the projection has to decide which axis keeps the
        // game's FOV. MaintainYFOV keeps the vertical FOV and crops the sides, which gives a zoomed-in,
        // tall-and-narrow image. LEGO-style panes keep the horizontal FOV instead and show more above
        // and below, so the default is MaintainXFOV. Change with [options] fov_axis = "x" | "y" | "major".
        var axis = Instance.FovAxis;
        p1.AspectRatioAxisConstraint = axis;
        p2.AspectRatioAxisConstraint = axis;

        LogLayout(self, "fullscreen");
    }

    // Debug helper: logs the final per-player viewport rectangles, but only when they change.
    private static string s_lastLayoutLog = "";

    private static void LogLayout(GameViewportClient self, string mode)
    {
        var engine = Game.GetEngine();
        var msg = $"LayoutPlayers[{mode}]: type={self.ActiveSplitscreenType}";
        for (var i = 0; i < engine.GamePlayers.Count && i < 4; i++)
        {
            var a = engine.GamePlayers[i];
            msg += $" P{i + 1} origin=({a.Origin.X:0.###},{a.Origin.Y:0.###}) size=({a.Size.X:0.###},{a.Size.Y:0.###})";
        }

        if (msg != s_lastLayoutLog)
        {
            s_lastLayoutLog = msg;
            ModLog.Write(msg);
        }
    }

    // Force IsMultiplayer() to return false - fixes the level-up screen and possibly other bugs
    [Redirect(typeof(RGameRI), nameof(RGameRI.IsMultiplayer))]
    private static bool IsMultiplayerRedirect(RGameRI self) => false;

    // Ensure players aren't spawned in the void
    [Redirect(typeof(RPlayerStartInLevel), nameof(RPlayerStartInLevel.MovePlayerHere))]
    private static void MovePlayerHereRedirect(RPlayerStartInLevel self)
    {
        // Call base for P1
        self.MovePlayerHere();

        // Manually move all other players. On a map load P2's pawn often does not exist yet; an exception out of this hook kills the
        // game, so a missing pawn is skipped (and logged) instead of dereferenced.
        try
        {
            var engine = Game.GetEngine();
            var moved = 0;
            var missing = 0;
            for (var i = 1; i < engine.GamePlayers.Count; i++)
            {
                var pawn = engine.GamePlayers[i]?.Actor?.Pawn != null ? Game.GetPlayerPawn(i) : null;
                if (pawn == null || !pawn.IsValid)
                {
                    missing++;
                    continue;
                }
                pawn.SetLocationIgnoringCollision(self.Location);
                pawn.SetRotation(self.Rotation);
                pawn.Velocity = default;
                moved++;
            }
            if (s_setLocLogs++ < ModLog.Cap(30) || World.RestartLog.InWindow)
            {
                ModLog.Write($"MovePlayerHere: start at {self.Location} players={engine.GamePlayers.Count} moved={moved} missingPawn={missing}");
            }
        }
        catch (Exception e)
        {
            if (s_setLocLogs++ < ModLog.Cap(30) || World.RestartLog.InWindow)
            {
                ModLog.Write($"MovePlayerHere: failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    // Ensure players aren't spawned in the void
    [Redirect(typeof(RLevelTransition), nameof(RLevelTransition.SetPlayerLocation))]
    private static void SetPlayerLocationRedirect(
        RLevelTransition self,
        RPlayerController PC,
        Vector3 Pos,
        Rotator Rot,
        bool TellPlayerHesMoved,
        bool bForSavingOnly
    )
    {
        // Call base for P1
        self.SetPlayerLocation(PC, Pos, Rot, TellPlayerHesMoved, bForSavingOnly);

        // Same as the City mod: P2 is moved on every call, save-only ones included. Interior doors only make the save-only
        // call (the game moves P1 through the door itself), so skipping those left P2 behind the closed door.

        // Manually move all other players. During a death / respawn / fast travel a pawn can be null or not valid yet, and an
        // exception thrown out of this hook takes the whole game down, so every access is guarded.
        try
        {
            var engine = Game.GetEngine();
            var moved = 0;
            var missing = 0;
            for (var i = 1; i < engine.GamePlayers.Count; i++)
            {
                var pawn = engine.GamePlayers[i]?.Actor?.Pawn != null ? Game.GetPlayerPawn(i) : null;
                if (pawn == null || !pawn.IsValid)
                {
                    missing++;
                    continue;
                }
                pawn.SetLocationIgnoringCollision(Pos);
                pawn.SetRotation(Rot);
                pawn.Velocity = default;
                moved++;
            }
            if (s_setLocLogs++ < ModLog.Cap(30) || World.RestartLog.InWindow)
            {
                ModLog.Write($"SetPlayerLocation: pos={Pos} saveOnly={bForSavingOnly} players={engine.GamePlayers.Count} moved={moved} missingPawn={missing}");
            }
        }
        catch (Exception e)
        {
            if (s_setLocLogs++ < ModLog.Cap(30) || World.RestartLog.InWindow)
            {
                ModLog.Write($"SetPlayerLocation: failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private static int s_setLocLogs;

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.SetSaveLocation))]
    private static void SetSaveLocationRedirect(RPlayerController self, Vector3 Loc, Rotator Rot)
    {
        self.SetSaveLocation(Loc, Rot);

        var engine = Game.GetEngine();
        foreach (var player in engine.GamePlayers)
        {
            if (player?.Actor is not RPlayerController pc || ReferenceEquals(pc, self))
            {
                continue;
            }

            pc.SaveGameLocation = self.SaveGameLocation;
            pc.SaveGameRotation = self.SaveGameRotation;
            pc.SaveGameSetTime = self.SaveGameSetTime;
        }
    }

    // Fix local player checks for 3P/4P (resolves challenge map spawn issues)
    [Redirect(typeof(RPlayerController), nameof(RPlayerController.IsPrimaryLocalPlayer))]
    private static bool IsPrimaryLocalPlayerRedirect(RPlayerController self)
    {
        if (!self.IsLocalPlayerController())
        {
            return false;
        }

        var splitIndex = 0;
        if (self.IsSplitscreenPlayer(out splitIndex))
        {
            return splitIndex == 0;
        }

        return true;
    }
}
