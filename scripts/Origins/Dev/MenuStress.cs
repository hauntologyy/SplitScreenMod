using System.Linq;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using Etkramer.SplitScreen.Characters;

namespace Etkramer.SplitScreen.World;

// DEV: presses random buttons (and Back, and double presses) in the multiplayer menus, then lets them settle and compares the
// words on screen with what the buttons do, and the number of players with the count picked. Never starts a game: use it on an
// empty save slot (debug channel: newslot <1-4>, then stress <seconds> [seed]). Results: Logs\Menu-stress.txt
[Script]
public sealed class MenuStress : Script
{
    private static long s_until, s_next, s_lastMenu;
    private static Random s_random = new();
    private static int s_presses, s_checks, s_bad, s_left, s_waits;

    internal static string Start(int seconds, int seed)
    {
        s_random = new Random(seed);
        s_presses = s_checks = s_bad = 0;
        s_left = 6;
        s_lastMenu = s_next = Environment.TickCount64;
        s_until = s_next + seconds * 1000L;
        Log($"start: {seconds} s, seed {seed}");
        return $"pressing for {seconds} s";
    }

    private static void Log(string text) => System.IO.File.AppendAllText(
        System.IO.Path.Combine(global::Etkramer.SplitScreen.SplitScreen.Instance.Mod.DirectoryPath, "Logs", "Menu-stress.txt"), $"[{DateTime.Now:HH:mm:ss.fff}] {text}\n");

    private static T? Open<T>() where T : RGFxMovieUI =>
        Game.FindObjects<T>().FirstOrDefault(m => m.IsValid && !m.IsClassDefaultObject && m.bMovieIsOpen);

    public override void OnTick()
    {
        base.OnTick();
        var now = Environment.TickCount64;
        if (s_until == 0 || now < s_next) return;
        if (!(Game.GetGameInfo()?.IsFrontend() ?? false))
        {
            Log("STOPPED: a game started");
            s_until = 0;
            return;
        }
        try
        {
            if (s_left-- > 0)
            {
                Press();
                s_next = now + (s_left == 0 ? 2500 : s_random.Next(4) == 0 ? 0 : s_random.Next(30, 1300));
                return;
            }
            Check(now);
            if (s_waits == 0)
            {
                s_left = s_random.Next(2, 9);
                s_next = now + 50;
            }
        }
        catch (Exception e)
        {
            Log($"BAD: {e.GetType().Name}: {e.Message}");
            s_bad++;
            s_next = now + 500;
        }
        if (s_until != 0 && now > s_until && s_left > 0)
        {
            Log($"DONE: {s_presses} presses, {s_checks} checks, {s_bad} bad");
            s_until = 0;
        }
    }

    private static void Press()
    {
        s_presses++;
        var back = s_random.Next(3) == 0;
        if (Open<RGFxMovieUI_DifficultySelect>() is { } difficulty)
        {
            Log("  difficulty: back");
            difficulty.OnBack();
        }
        else if (Open<RGFxMovieUI_RiddlerModeSelect>() is { } mode)
        {
            Log("  mode select: back");
            mode.OnBack();
        }
        else if (Open<RGFxMovieUI_RiddlerCharacterSelect>() is { } select)
        {
            var id = s_random.Next(4);
            Log($"  character select: {(back ? "back" : $"pick {id}")}");
            if (back) select.TransitionBack(new FString("BackFromRiddlerCharacterSelect"), false);
            else select.OnClicked(id);
        }
        else if (SplitScreenCharacterSelect.StoryOnScreen is { } story)
        {
            var id = new[] { 1, 3, 5, 10 }[s_random.Next(SplitScreenCharacterSelect.Mode == "count" ? 3 : 4)];
            if (!back && SplitScreenCharacterSelect.Mode == "normal") back = true; // never the plain single-player game
            Log($"  {SplitScreenCharacterSelect.Mode} story menu: {(back ? "back" : $"button {id}")}");
            if (back) story.OnBack();
            else story.OnClicked(id);
        }
        else if (Open<RGFxMovieUI_MainMenu>() is { } main)
        {
            var id = s_random.Next(5) == 0 ? 5 : 9500; // 9500 = SPLITSCREEN; never 2, ONLINE starts the online game
            Log($"  main menu: {(id == 9500 ? "splitscreen" : "story")}");
            main.OnClicked(id);
        }
        else
        {
            Log("  nothing open");
        }
    }

    private static void Check(long now)
    {
        var players = Game.GetEngine().GamePlayers.Count;
        var mode = SplitScreenCharacterSelect.Mode;
        var story = SplitScreenCharacterSelect.StoryOnScreen;
        var others = new RGFxMovieUI?[] { Open<RGFxMovieUI_MainMenu>(), Open<RGFxMovieUI_RiddlerCharacterSelect>(), Open<RGFxMovieUI_DifficultySelect>(), Open<RGFxMovieUI_RiddlerModeSelect>() }
            .Where(m => m != null).Select(m => m!.GetType().Name.Replace("RGFxMovieUI_", "") + (m.bInTransition ? "*" : "")).ToList();
        if (story == null && others.Count == 0 && s_waits++ < 5)
        {
            s_left = 0; // the character select takes 3-4 s to load: look again
            s_next = now + 1000;
            return;
        }
        s_waits = 0;
        s_checks++;
        var rows = story != null ? SplitScreenCharacterSelect.ScreenRows() : new List<string>();
        var wrong = new List<string>();
        if (story != null)
        {
            var counts = rows.Count(r => r.EndsWith(" PLAYERS", StringComparison.Ordinal));
            if (rows.Count == 0) wrong.Add("no rows on the story menu");
            if (mode == "count" && (counts != rows.Count || counts != 3)) wrong.Add("the player-count menu shows other words");
            if (mode != "count" && counts > 0) wrong.Add("the story menu shows player counts");
        }
        else if (others.Count == 0)
        {
            wrong.Add("no menu open");
        }
        if (story != null && others.Count > 0 || others.Count > 1) wrong.Add("two menus open at once");
        if (SplitScreenCharacterSelect.LastWanted > 0 && players != SplitScreenCharacterSelect.LastWanted) wrong.Add($"{players} players, {SplitScreenCharacterSelect.LastWanted} picked");
        var pads = Game.GetEngine().GamePlayers.Select(p => p?.ControllerId ?? -1).ToList();
        if (others.Any(o => o.StartsWith("RiddlerCharacterSelect"))) pads.Sort(); // there the mod lends the picking player's pad to the menu
        if (!pads.SequenceEqual(Enumerable.Range(0, players))) wrong.Add($"controllers {string.Join(",", pads)}");
        if (Game.GetEngine().GamePlayers.Select(p => p?.Actor).Where(a => a != null && a.IsValid && !a.bDeleteMe).Distinct().Count() != players) wrong.Add("a player has no controller object");
        if (!SplitScreenCharacterSelect.Settled) wrong.Add("still changing over");
        if (wrong.Count > 0) s_bad++;
        Log($"{(wrong.Count > 0 ? "BAD: " + string.Join("; ", wrong) : "ok")} | mode {mode}, {players}P, open: {(story != null ? $"story{(story.bInTransition ? "*" : "")} " : "")}{string.Join(" ", others)} | {string.Join(" / ", rows)}");
    }
}
