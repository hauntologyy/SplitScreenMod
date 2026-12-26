using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// Trace for the 2-player crash on restart (death -> Continue, "Restart from checkpoint", loading a save). Needs mod_log = true.
// Every line starts with "Restart:" and carries a snapshot of the map and of each player's controller and pawn, so the last
// lines in Logs\SplitScreenMod-log.txt before a crash show which step the game was in and what state P2 was in:
//  - the game's own restart / continue / game-over / reload / load-save functions, logged as "<step> begin" and "<step> end".
//    A "begin" with no "end" is the step the game crashed inside.
//  - each player controller's pawn dying, being possessed / unpossessed, and controllers and player pawns being destroyed.
//  - once a tick: any change in the map, the player count or a player's controller or pawn ("state:" lines).
// For a minute after any of these, the spawn hooks in SplitScreen.cs (MovePlayerHere / SetPlayerLocation) log every call
// instead of only their first 30 of the session (InWindow).
// It only reads and logs: each hook runs the game's own function unchanged.
[Script]
public sealed class RestartLog : Script
{
    private const long WindowMs = 60_000;
    private static long s_windowEnd;
    private static string s_lastState = "";
    private static long s_nextCheck;
    private static int s_fails;
    private static readonly Dictionary<string, int> s_depth = new();

    // True for a minute after a restart, continue, death, game over or load.
    public static bool InWindow => Environment.TickCount64 < s_windowEnd;

    private static void Log(string msg) => ModLog.Write("Restart: " + msg);

    // ------------------------------------------------------------------ state watcher

    public override void OnTick()
    {
        try
        {
            var now = Environment.TickCount64;
            if (now >= s_nextCheck && ModLog.Enabled)
            {
                s_nextCheck = now + 250;
                var key = StateKey();
                if (key != s_lastState)
                {
                    s_lastState = key;
                    Log($"state: {Snapshot()}");
                }
            }
        }
        catch (Exception e)
        {
            if (s_fails++ < ModLog.Cap(5))
            {
                Log($"state check failed: {e.GetType().Name}: {e.Message}");
            }
        }
        base.OnTick();
    }

    // What counts as a change: map, player count, and which controller / pawn each player has (not positions).
    private static string StateKey()
    {
        var parts = new List<string> { MapName() };
        var engine = Game.GetEngine();
        parts.Add(engine.GamePlayers.Count.ToString());
        for (var i = 0; i < engine.GamePlayers.Count; i++)
        {
            var pc = engine.GamePlayers[i]?.Actor;
            if (pc == null || !pc.IsValid)
            {
                parts.Add("nopc");
                continue;
            }
            var pawn = pc.Pawn;
            parts.Add($"{pc.Name}/{(pawn != null && pawn.IsValid ? pawn.Name.ToString() : "nopawn")}");
        }
        return string.Join("|", parts);
    }

    // ------------------------------------------------------------------ snapshot

    public static string Snapshot()
    {
        var parts = new List<string> { $"map='{MapName()}'" };
        try
        {
            var engine = Game.GetEngine();
            parts.Add($"players={engine.GamePlayers.Count}");
            for (var i = 0; i < engine.GamePlayers.Count; i++)
            {
                parts.Add($"P{i + 1}[{DescribePlayer(i)}]");
            }
        }
        catch (Exception e)
        {
            parts.Add($"players=? ({e.GetType().Name})");
        }
        return string.Join("  ", parts);
    }

    private static string DescribePlayer(int i)
    {
        try
        {
            var lp = Game.GetEngine().GamePlayers[i];
            if (lp == null)
            {
                return "no LocalPlayer";
            }
            var pc = lp.Actor;
            if (pc == null || !pc.IsValid)
            {
                return "pc=none";
            }
            var s = $"pc={pc.Name}";
            if (pc.bDeleteMe)
            {
                s += "(deleting)";
            }
            if (pc.bCinematicMode)
            {
                s += " cinematic";
            }
            var pawn = pc.Pawn;
            if (pawn == null || !pawn.IsValid)
            {
                return s + " pawn=none";
            }
            s += $" pawn={pawn.Name}{(pawn.bDeleteMe ? "(deleting)" : "")} hp={pawn.Health} at {Pos(pawn.Location)}";
            var ctrl = pawn.Controller;
            if (ctrl == null || !ctrl.IsValid)
            {
                s += " pawnController=none";
            }
            else if (!ReferenceEquals(ctrl, pc))
            {
                s += $" pawnController={ctrl.Name}";
            }
            return s;
        }
        catch (Exception e)
        {
            return $"error {e.GetType().Name}: {e.Message}";
        }
    }

    private static string MapName()
    {
        try
        {
            return Game.GetWorldInfo()?.GetMapName(true).TakeText() ?? "none";
        }
        catch
        {
            return "?";
        }
    }

    private static string Pos(Vector3 v) => $"({v.X:0},{v.Y:0},{v.Z:0})";

    // P1 / P2 for a player's controller, else the object's name.
    private static string Who(GameObject obj)
    {
        try
        {
            if (obj == null)
            {
                return "null";
            }
            var engine = Game.GetEngine();
            for (var i = 0; i < engine.GamePlayers.Count; i++)
            {
                var pc = engine.GamePlayers[i]?.Actor;
                if (ReferenceEquals(pc, obj) || (pc != null && ReferenceEquals(pc.Pawn, obj)))
                {
                    return $"P{i + 1}({obj.Name})";
                }
            }
            return $"other({obj.Name})";
        }
        catch
        {
            return "?";
        }
    }

    // ------------------------------------------------------------------ hook helper

    // Logs "<what> begin" with a snapshot, runs the game's function, logs "<what> end". With IncludeOverrides a subclass
    // override calling its parent reaches the hook again; only the outermost call is logged.
    private static void Trace(GameObject self, string what, Action original, string args = "", bool snapshot = true)
    {
        s_depth.TryGetValue(what, out var depth);
        var outer = depth == 0;
        if (outer)
        {
            try
            {
                s_windowEnd = Environment.TickCount64 + WindowMs;
                Log($"{what} begin: {Who(self)}{(args.Length > 0 ? " " + args : "")}{(snapshot ? " | " + Snapshot() : "")}");
            }
            catch
            {
                // logging only
            }
        }

        s_depth[what] = depth + 1;
        try
        {
            original();
        }
        catch (Exception e)
        {
            Log($"{what} threw {e.GetType().Name}: {e.Message}");
            throw;
        }
        finally
        {
            s_depth[what] = depth;
        }

        if (outer)
        {
            try
            {
                Log($"{what} end{(snapshot ? " | " + Snapshot() : "")}");
            }
            catch
            {
                // logging only
            }
        }
    }

    private static T Trace<T>(GameObject self, string what, Func<T> original, string args = "")
    {
        var result = default(T)!;
        Trace(self, what, () => { result = original(); }, args, true); // statement lambda: must bind to the Action overload
        return result;
    }

    // ------------------------------------------------------------------ player controller

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.FE_Restart), IncludeOverrides = true)]
    private static void FE_RestartRedirect(RPlayerController self) =>
        Trace(self, "PC.FE_Restart", () => self.FE_Restart());

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.FE_BeginRestart), IncludeOverrides = true)]
    private static void FE_BeginRestartRedirect(RPlayerController self) =>
        Trace(self, "PC.FE_BeginRestart", () => self.FE_BeginRestart());

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.FE_FadedOutRestart), IncludeOverrides = true)]
    private static void FE_FadedOutRestartRedirect(RPlayerController self) =>
        Trace(self, "PC.FE_FadedOutRestart", () => self.FE_FadedOutRestart());

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.FE_Continue), IncludeOverrides = true)]
    private static void FE_ContinueRedirect(RPlayerController self) =>
        Trace(self, "PC.FE_Continue", () => self.FE_Continue());

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.FE_GameOverContinue), IncludeOverrides = true)]
    private static void FE_GameOverContinueRedirect(RPlayerController self) =>
        Trace(self, "PC.FE_GameOverContinue", () => self.FE_GameOverContinue());

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.Game_Restart), IncludeOverrides = true)]
    private static void PcGame_RestartRedirect(RPlayerController self) =>
        Trace(self, "PC.Game_Restart", () => self.Game_Restart());

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.ReloadGame), IncludeOverrides = true)]
    private static void ReloadGameRedirect(RPlayerController self) =>
        Trace(self, "PC.ReloadGame", () => self.ReloadGame());

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.GameOver), IncludeOverrides = true)]
    private static void PcGameOverRedirect(RPlayerController self, FString reason) =>
        Trace(self, "PC.GameOver", () => self.GameOver(reason), $"reason='{reason}'");

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.PawnDied), IncludeOverrides = true)]
    private static void PawnDiedRedirect(RPlayerController self, Pawn p) =>
        Trace(self, "PC.PawnDied", () => self.PawnDied(p), $"pawn={(p == null ? "null" : p.Name.ToString())}");

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.Live_LoadSavedGame), IncludeOverrides = true)]
    private static int Live_LoadSavedGameRedirect(RPlayerController self, int slot) =>
        Trace(self, "PC.Live_LoadSavedGame", () => self.Live_LoadSavedGame(slot), $"slot={slot}");

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.Live_LoadSavedGameFast), IncludeOverrides = true)]
    private static int Live_LoadSavedGameFastRedirect(RPlayerController self, int slot) =>
        Trace(self, "PC.Live_LoadSavedGameFast", () => self.Live_LoadSavedGameFast(slot), $"slot={slot}");

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.OnLevelChange), IncludeOverrides = true)]
    private static void PcOnLevelChangeRedirect(RPlayerController self) =>
        Trace(self, "PC.OnLevelChange", () => self.OnLevelChange());

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.Possess), IncludeOverrides = true)]
    private static void PossessRedirect(RPlayerController self, Pawn p, bool vehicleTransition) =>
        Trace(self, "PC.Possess", () => self.Possess(p, vehicleTransition), $"pawn={(p == null ? "null" : p.Name.ToString())}");

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.UnPossess), IncludeOverrides = true)]
    private static void UnPossessRedirect(RPlayerController self) =>
        Trace(self, "PC.UnPossess", () => self.UnPossess());

    // No snapshot: the controller is being torn down.
    [Redirect(typeof(RPlayerController), nameof(RPlayerController.Destroyed), IncludeOverrides = true)]
    private static void PcDestroyedRedirect(RPlayerController self) =>
        Trace(self, "PC.Destroyed", () => self.Destroyed(), snapshot: false);

    // ------------------------------------------------------------------ game info

    [Redirect(typeof(RGameInfo), nameof(RGameInfo.Game_Restart), IncludeOverrides = true)]
    private static void GiGame_RestartRedirect(RGameInfo self) =>
        Trace(self, "Game.Game_Restart", () => self.Game_Restart());

    [Redirect(typeof(RGameInfo), nameof(RGameInfo.Game_Continue), IncludeOverrides = true)]
    private static void GiGame_ContinueRedirect(RGameInfo self) =>
        Trace(self, "Game.Game_Continue", () => self.Game_Continue());

    [Redirect(typeof(RGameInfo), nameof(RGameInfo.GameOver), IncludeOverrides = true)]
    private static void GiGameOverRedirect(RGameInfo self, float delay, bool b) =>
        Trace(self, "Game.GameOver", () => self.GameOver(delay, b), $"delay={delay} flag={b}");

    [Redirect(typeof(RGameInfo), nameof(RGameInfo.PlayerDied), IncludeOverrides = true)]
    private static void PlayerDiedRedirect(RGameInfo self, RPlayerController pc) =>
        Trace(self, "Game.PlayerDied", () => self.PlayerDied(pc), $"player={Who(pc)}");

    [Redirect(typeof(RGameInfo), nameof(RGameInfo.OnLevelChange), IncludeOverrides = true)]
    private static void GiOnLevelChangeRedirect(RGameInfo self) =>
        Trace(self, "Game.OnLevelChange", () => self.OnLevelChange());

    [Redirect(typeof(RGameRI), nameof(RGameRI.RestartGameFromCheckpoint), IncludeOverrides = true)]
    private static void RestartGameFromCheckpointRedirect(RGameRI self) =>
        Trace(self, "GRI.RestartGameFromCheckpoint", () => self.RestartGameFromCheckpoint());

    // ------------------------------------------------------------------ player pawns

    [Redirect(typeof(RPawnPlayer), nameof(RPawnPlayer.PossessedBy), IncludeOverrides = true)]
    private static void PossessedByRedirect(RPawnPlayer self, Controller c, bool vehicleTransition) =>
        Trace(self, "Pawn.PossessedBy", () => self.PossessedBy(c, vehicleTransition), $"by={Who(c)}", snapshot: false);

    // No snapshot: the pawn is being torn down.
    [Redirect(typeof(RPawnPlayer), nameof(RPawnPlayer.Destroyed), IncludeOverrides = true)]
    private static void PawnDestroyedRedirect(RPawnPlayer self) =>
        Trace(self, "Pawn.Destroyed", () => self.Destroyed(), snapshot: false);
}
