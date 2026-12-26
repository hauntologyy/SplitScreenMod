// DEV-ONLY (2026-12-26, user: "run through performance testing on the game menus", "see if you can run it from onentermenu",
// "strictly needs split screen on"). Starts by itself when the main menu first appears and drives PerfLog through:
//   the main menu with each player count joined, then for each level: play, each pause screen and the map.
// Nothing is measured unless the wanted number of players is really in; in a level the split view must also be on, else the step
// is logged as SKIPPED. Progress: Logs\Perf-test.txt. Leave out of releases.
// [options] perf_menu_test = false   perf_menu_test_mode = "menus" or "experiments" (PerfExperiments.cs)   perf_menu_test_players = "2,3,4"   perf_menu_test_levels = "Regent Hotel; Open World - Old Gotham"
//           perf_menu_test_screens = ""  extra OpenPauseMovie screen names, separated by ;   perf_menu_test_seconds = 12
using System.Collections.Generic;
using System.Linq;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Framework;

namespace Etkramer.SplitScreen.World;

[Script]
public sealed class PerfMenuTest : Script
{
    private static IEnumerator<int>? s_run;   // each step returns how many ms to wait
    private static long s_wakeAt;
    private static bool s_started;
    private static bool s_byTest; // the test itself is opening or closing a menu

    private static string Opt(string key, string def)
    {
        try
        {
            return SplitScreen.Instance.Options.TryGetValue(key, out var v) ? (Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? def).Trim() : def;
        }
        catch
        {
            return def;
        }
    }

    private static string[] List(string key, string def) => Opt(key, def).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static void Log(string s) => PerfLog.Append("Perf-test.txt", $"[{DateTime.Now:HH:mm:ss.fff}] {s}{Environment.NewLine}");

    public override void OnEnterMenu()
    {
        base.OnEnterMenu();
        if (s_started || !Opt("perf_menu_test", "false").Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        s_started = true;
        s_run = Run().GetEnumerator();
        s_wakeAt = Environment.TickCount64 + 8000; // let the front end finish setting up
    }

    public override void OnEngineTick() // OnTick stops while a menu pauses the game
    {
        base.OnEngineTick();
        if (s_started)
        {
            try { PerfExperiments.Watch(MenuOpen, s_byTest); } catch { }
        }
        if (s_run == null || Environment.TickCount64 < s_wakeAt)
        {
            return;
        }
        try
        {
            if (s_run.MoveNext())
            {
                s_wakeAt = Environment.TickCount64 + s_run.Current;
                return;
            }
            Log("DONE");
        }
        catch (Exception e)
        {
            Log($"STOPPED: {e}");
        }
        PerfLog.Label = "";
        s_run = null;
    }

    private static int Players => Game.GetEngine().GamePlayers.Count;
    private static RPlayerController? P1 => Players > 0 ? Game.GetEngine().GamePlayers[0]?.Actor as RPlayerController : null;
    private static bool PauseOpen => P1?.PauseMenuMovie is { } m && m.bMovieIsOpen;
    private static bool BackOpen => P1?.BatComMovie is { } b && b.bMovieIsOpen; // map, upgrades, database: one movie with tabs
    private static bool MenuOpen => PauseOpen || BackOpen;
    private static bool Frontend => Game.GetGameInfo()?.IsFrontend() ?? true;

    private static void Add(int want)
    {
        for (var guard = 0; Players < want && guard < 3; guard++)
        {
            var id = 0;
            while (Game.GetEngine().GamePlayers.Any(p => p != null && p.ControllerId == id)) id++;
            var added = Game.GetGameViewportClient().CreatePlayer(id, out var error, true);
            Log($"added a player on controller {id}: {(added == null ? $"failed '{error}'" : "ok")}; players now {Players}");
            if (!Frontend) AutoStart.GatherAgain();
            if (added == null) return;
        }
    }

    private static IEnumerable<int> Measure(string what, int players, bool menu)
    {
        var seconds = int.TryParse(Opt("perf_menu_test_seconds", "12"), out var n) ? Math.Clamp(n, 3, 120) : 12;
        string? why = Players != players ? $"{Players} players in, wanted {players}"
            : !Frontend && SplitScreen.SingleView ? "one full-screen view, not split"
            : menu && !MenuOpen ? "the menu didn't open"
            : !menu && !Frontend && MenuOpen ? "a menu is still open" : null;
        if (why != null)
        {
            Log($"SKIPPED {what} {players}P: {why}");
            yield break;
        }
        var screen = "";
        try { screen = P1?.FE_GetActiveScreenName().ToString() ?? ""; } catch { }
        PerfLog.Label = what;
        PerfLog.Cut();
        Log($"measuring {what} {players}P for {seconds} s (screen '{screen}')");
        yield return seconds * 1000;
        PerfLog.Cut();
        PerfLog.Label = "";
        PerfLog.Cut();
    }

    // perf_menu_test_players = "2,3,4": which player counts to measure
    private static List<int> Counts() => Opt("perf_menu_test_players", "2,3,4").Split(',')
        .Select(s => int.TryParse(s.Trim(), out var v) ? v : 0).Where(v => v is >= 2 and <= 4).Distinct().OrderBy(v => v).ToList();

    // Players are only ever added, never removed: RemovePlayer crashes the game (native, inside PawnDied), in a level
    // (2026-12-21) and on the main menu (2026-12-26). So the player counts run from the lowest up.
    private static IEnumerable<int> Run()
    {
        foreach (var n in Counts())
        {
            if (!Frontend)
            {
                Log("back to the main menu");
                Game.GetGameInfo().Game_ExitToFrontend();
                var left = Environment.TickCount64 + 60000;
                while (!Frontend && Environment.TickCount64 < left) yield return 500;
                yield return 8000;
            }
            Add(n);
            yield return 4000;
            foreach (var w in Measure("main menu", n, false)) yield return w;
            foreach (var level in List("perf_menu_test_levels", "Regent Hotel; Open World - Old Gotham"))
            {
                foreach (var w in Level(level, n)) yield return w;
            }
        }
    }

    private static IEnumerable<int> Experiments(string level, int n)
    {
        var seconds = int.TryParse(Opt("perf_menu_test_seconds", "12"), out var v) ? Math.Clamp(v, 3, 120) : 12;
        foreach (var e in PerfExperiments.Chosen(Opt("perf_experiment_list", "")))
        {
            if (MenuOpen)
            {
                Log($"a menu was open before '{e.Name}'; closing it");
                if (PauseOpen) P1?.ClosePauseMovie(false, false);
                if (BackOpen) P1?.CloseBackScreen();
                yield return 3000;
            }
            e.On();
            yield return 1500;
            PerfLog.Label = $"{level}: {e.Name}";
            PerfLog.Cut();
            Log($"measuring {level}: {e.Name} {Players}P");
            yield return seconds * 1000;
            PerfLog.Cut();
            PerfLog.Label = "";
            PerfLog.Cut();
            e.Off();
            yield return 1000;
        }
    }

    private static IEnumerable<int> Level(string level, int n)
    {
        Log($"level '{level}': {AutoStart.Arm(level)}");
        yield return 5000;
        var until = Environment.TickCount64 + 90000;
        // from another level the menu comes first; wait until it has been left again and the map has settled
        while ((Frontend || P1?.Pawn == null || !SplitScreenWorldGate.Settled || !AutoStart.Arrived) && Environment.TickCount64 < until) yield return 500;
        if (Frontend || !AutoStart.Arrived)
        {
            Log($"level '{level}' didn't load in 90 s");
            yield break;
        }
        yield return 8000; // streaming finishes, players are put beside P1
        Add(n);
        yield return 4000;
        if (Opt("perf_menu_test_mode", "menus") == "experiments")
        {
            foreach (var w in Experiments(level, n)) yield return w;
            yield break;
        }
        foreach (var w in Measure($"{level} play", n, false)) yield return w;
        foreach (var screen in new[] { "" }.Concat(List("perf_menu_test_screens", "")))
        {
            s_byTest = true;
            P1?.OpenPauseMovie(new FString(screen), false);
            yield return 3000;
            foreach (var w in Measure($"{level} pause menu{(screen.Length > 0 ? " " + screen : "")}", n, true)) yield return w;
            if (PauseOpen) P1?.ClosePauseMovie(false, false);
            yield return 3000;
        }
        s_byTest = true;
        P1?.OpenLevelUpOrMap();
        yield return 4000;
        // the tab it opens on, then the next ones with RB, as a player would; stops when a tab comes round again
        var seen = new List<string>();
        for (var tab = 0; tab < 5 && BackOpen; tab++)
        {
            var name = "tab " + (tab + 1);
            try { name = P1!.BatComMovie.currentScreenName.ToString() ?? name; } catch { }
            if (seen.Contains(name)) break;
            seen.Add(name);
            foreach (var w in Measure($"{level} {name}", n, true)) yield return w;
            P1?.BatComMovie?.OnRB();
            yield return 4000;
        }
        if (seen.Count == 0) Log($"SKIPPED {level} map {n}P: it didn't open");
        if (BackOpen) P1?.CloseBackScreen();
        yield return 1500;
        if (BackOpen) P1?.BatComMovie?.OnBack();
        yield return 3000;
        s_byTest = false;
        foreach (var w in Measure($"{level} play after menus", n, false)) yield return w;
    }
}
