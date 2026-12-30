using System.Linq;
using System.Text.RegularExpressions;
using BmSDK;
using BmSDK.BmGame;

namespace Etkramer.SplitScreen.Rendering;

// 2026-12-26 (user: "find out what can be done with regent"): indoors the game's drawing thread is the limit with 3-4 views.
// Turning its "Reflections" setting off gave the Regent Hotel 71 -> 85 fps with 3 players and 56 -> 66 with 4; nothing else
// tried came close. With reflections_off_from_players or more players in a level they are switched off, and back on with fewer
// players or on the main menu. The game saves its settings when it closes, so quitting in a 3-4 player level stores them as off
// (seen 2026-12-26): reflections_off_by_mod.txt remembers that it was the mod, and the next start turns them back on. If they
// are off without that note, the player chose it and the mod leaves them alone.
// [options] reflections_off_from_players = 3   (0 = never)
[Script]
public sealed class SplitScreenReflections : Script
{
    private static bool s_off;          // switched off by the mod
    private static bool? s_wanted;      // on in the player's own settings
    private static long s_next;
    private static string s_map = "";
    private static int s_fails;

    private static int From()
    {
        try
        {
            return SplitScreen.Instance.Options.TryGetValue("reflections_off_from_players", out var v) ? Convert.ToInt32(v) : 3;
        }
        catch
        {
            return 3;
        }
    }

    private static string Note => System.IO.Path.Combine(SplitScreen.Instance.Mod.DirectoryPath, "reflections_off_by_mod.txt");

    private static bool WantedByPlayer()
    {
        if (s_wanted is { } w)
        {
            return w;
        }
        s_wanted = true;
        try
        {
            // <game>\SinglePlayer\BMGame\Mods\<this mod>  ->  <game>\SinglePlayer\BMGame\Config\BmEngine.ini
            var ini = System.IO.Path.Combine(SplitScreen.Instance.Mod.DirectoryPath, "..", "..", "Config", "BmEngine.ini");
            var part = Regex.Match(System.IO.File.ReadAllText(ini), @"^\[SystemSettings\](.*?)^\[", RegexOptions.Multiline | RegexOptions.Singleline);
            s_wanted = !Regex.IsMatch(part.Groups[1].Value, @"^\s*Reflections\s*=\s*False", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (s_wanted.Value)
            {
                System.IO.File.Delete(Note); // saved as on: nothing left to undo
            }
            else if (System.IO.File.Exists(Note))
            {
                s_wanted = true;
                s_off = true; // still off from last time: the next check turns them on
            }
        }
        catch
        {
            // unreadable: the game's default is on
        }
        return s_wanted.Value;
    }

    public override void OnTick()
    {
        base.OnTick();
        var now = Environment.TickCount64;
        if (now < s_next)
        {
            return;
        }
        s_next = now + 1000;
        try
        {
            var from = From();
            var players = Game.GetEngine().GamePlayers;
            if (Game.GetGameInfo() is not { } info || players.Count == 0 || players[0]?.Actor is not RPlayerController pc)
            {
                return;
            }
            var wanted = WantedByPlayer(); // first: it can find them still off from last time
            var off = from > 0 && players.Count >= Math.Max(from, 2) && !info.IsFrontend();
            var map = World.SplitScreenWorldGate.Generation.ToString();
            if (off == s_off && (!off || map == s_map)) // said again after a map change, in case the load put it back
            {
                return;
            }
            if (!wanted)
            {
                return;
            }
            if (off)
            {
                System.IO.File.WriteAllText(Note, "Reflections were switched off by reflections_off_from_players; the mod turns them back on.");
            }
            pc.ConsoleCommand($"scale set Reflections {(off ? "False" : "True")}");
            s_off = off;
            s_map = map;
            ModLog.Write($"Reflections: {(off ? "off" : "on")} ({players.Count} players)");
        }
        catch (Exception e)
        {
            if (s_fails++ < 5)
            {
                ModLog.Write($"Reflections: failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }
}
