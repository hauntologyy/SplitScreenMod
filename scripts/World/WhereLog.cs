using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// Location log for finding the places where P2 may need an automatic teleport (interiors, loads, cutscene exits).
// Press T (keyboard) at any spot to write a "Where:" line to BmSDK.log with:
//   map, room name and area name the game shows, both players' positions and distance, the volume and base each
//   player stands in, and the streamed levels that are visible right now (interior levels are listed first, "Int").
// It also logs one line by itself whenever the map, P1's room or the set of visible interior levels changes, so a
// play session leaves a trail of every area entered. It only reads; it never moves anyone.
// [options] where_log_key = "T"   where_log_auto = true
[Script]
public sealed class WhereLog : Script
{
    private static Keys? s_key;
    private static int s_presses;
    private static int s_fails;
    private static long s_nextAuto;
    private static string s_lastAutoKey = "";

    // positions from the most recent tick: T is also the "teleport everyone to P1" key, and this keeps the logged
    // positions from before that teleport
    private static Vector3? s_p1;
    private static Vector3? s_p2;

    private static object Opt(string key)
    {
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            if (opts != null && opts.TryGetValue(key, out var v))
            {
                return v;
            }
        }
        catch
        {
            // default
        }
        return null;
    }

    private static Keys LogKey()
    {
        if (s_key is { } k)
        {
            return k;
        }
        var key = Keys.T;
        if (Opt("where_log_key") is { } v
            && System.Enum.TryParse<Keys>(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture), true, out var parsed))
        {
            key = parsed;
        }
        s_key = key;
        ModLog.Write($"Where: location log key is {key}");
        return key;
    }

    private static bool AutoOn()
    {
        try
        {
            return Opt("where_log_auto") is not { } v || Convert.ToBoolean(v);
        }
        catch
        {
            return true;
        }
    }

    public override void OnKeyDown(Keys key)
    {
        if (key == LogKey())
        {
            try
            {
                s_presses++;
                ModLog.Write($"Where: [T #{s_presses}] {Describe(full: true)}");
            }
            catch (Exception e)
            {
                ModLog.Write($"Where: press #{s_presses} failed: {e.GetType().Name}: {e.Message}");
            }
        }
        base.OnKeyDown(key);
    }

    public override void OnTick()
    {
        try
        {
            s_p1 = Player(0)?.Location;
            s_p2 = Player(1)?.Location;

            var now = Environment.TickCount64;
            if (now >= s_nextAuto)
            {
                s_nextAuto = now + 1000;
                if (AutoOn())
                {
                    var key = $"{Map()}|{Room(0)}|{string.Join(",", VisibleLevels().Where(IsInterior))}";
                    if (key != s_lastAutoKey && Game.GetPlayerPawn(0) != null)
                    {
                        s_lastAutoKey = key;
                        ModLog.Write($"Where: [area change] {Describe(full: false)}");
                    }
                }
            }
        }
        catch (Exception e)
        {
            if (s_fails++ < ModLog.Cap(5))
            {
                ModLog.Write($"Where: auto log failed: {e.GetType().Name}: {e.Message}");
            }
        }
        base.OnTick();
    }

    // ------------------------------------------------------------------ description

    private static string Describe(bool full)
    {
        var parts = new List<string>
        {
            $"map='{Map()}'",
            $"room='{Room(0)}'",
            $"area='{Area()}'",
        };

        var p1 = Player(0);
        var p2 = Player(1);
        var l1 = s_p1 ?? p1?.Location;
        var l2 = s_p2 ?? p2?.Location;
        parts.Add($"P1={Pos(l1)}");
        parts.Add($"P2={Pos(l2)}");
        if (l1 != null && l2 != null)
        {
            parts.Add($"dist={Vector3.Distance(l1.Value, l2.Value):0}");
            var r2 = Room(1);
            if (r2 != Room(0))
            {
                parts.Add($"P2room='{r2}'");
            }
        }

        if (full)
        {
            parts.Add($"P1in={Inside(p1)}");
            if (p2 != null)
            {
                parts.Add($"P2in={Inside(p2)}");
            }
        }

        var visible = VisibleLevels().ToList();
        var interiors = visible.Where(IsInterior).ToList();
        parts.Add($"interiors=[{string.Join(", ", interiors)}]");
        if (full)
        {
            var others = visible.Where(l => !IsInterior(l)).ToList();
            parts.Add($"levels({visible.Count})=[{string.Join(", ", others.Take(40))}{(others.Count > 40 ? ", ..." : "")}]");
        }
        return string.Join("  ", parts);
    }

    private static Pawn Player(int i)
    {
        try
        {
            var engine = Game.GetEngine();
            if (i >= engine.GamePlayers.Count)
            {
                return null;
            }
            var p = engine.GamePlayers[i]?.Actor?.Pawn;
            return p != null && p.IsValid ? p : null;
        }
        catch
        {
            return null;
        }
    }

    private static string Pos(Vector3? p) => p is not { } v ? "none" : $"({v.X:0},{v.Y:0},{v.Z:0})";

    private static string Map()
    {
        try
        {
            return Game.GetWorldInfo()?.GetMapName(true).ToString() ?? "";
        }
        catch
        {
            return "?";
        }
    }

    private static string Room(int i)
    {
        try
        {
            var engine = Game.GetEngine();
            if (i >= engine.GamePlayers.Count)
            {
                return "";
            }
            if (engine.GamePlayers[i]?.Actor is RPlayerController pc && pc.IsValid)
            {
                var r = pc.GetRoomName().ToString();
                return string.IsNullOrEmpty(r) ? pc.LastRoomNameShown.ToString() : r;
            }
        }
        catch
        {
            // ignore
        }
        return "";
    }

    private static string Area()
    {
        try
        {
            if (Game.GetWorldInfo()?.GRI is RGameRI gri && gri.IsValid)
            {
                return gri.GetCurrentAreaName().ToString();
            }
        }
        catch
        {
            // ignore
        }
        return "";
    }

    // The physics volume (e.g. a named interior volume) and the actor the player stands on.
    private static string Inside(Pawn p)
    {
        if (p == null)
        {
            return "none";
        }
        string vol = "", bas = "";
        try
        {
            vol = p.PhysicsVolume is { IsValid: true } v ? v.GetPathName(null) : "";
        }
        catch
        {
            // ignore
        }
        try
        {
            bas = p.Base is { IsValid: true } b ? b.GetPathName(null) : "";
        }
        catch
        {
            // ignore
        }
        return $"vol:{vol} base:{bas}";
    }

    private static IEnumerable<string> VisibleLevels()
    {
        var list = new List<string>();
        try
        {
            var levels = Game.GetWorldInfo()?.StreamingLevels;
            if (levels != null)
            {
                for (var i = 0; i < levels.Count; i++)
                {
                    var l = levels[i];
                    if (l != null && l.IsValid && l.bIsVisible)
                    {
                        list.Add(l.PackageName.ToString());
                    }
                }
            }
        }
        catch
        {
            // keep what was read
        }
        return list.OrderBy(n => n);
    }

    private static bool IsInterior(string level) =>
        level.Contains("Int", StringComparison.OrdinalIgnoreCase) && !level.Contains("Interact", StringComparison.OrdinalIgnoreCase);
}
