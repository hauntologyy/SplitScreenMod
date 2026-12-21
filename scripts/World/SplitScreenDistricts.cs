using System.Numerics;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// 2026-12-21 (user): load the city around P2-P4 too. The game loads full districts only around P1: in old logs, with P1 and
// P2 in different districts, the loaded one was P1's 103 times out of 104. P2 then stands on far-away scenery without
// collision and falls through it.
//
// Each district a P2-P4 stands in (or is flying towards) is asked for with the game's own RGameRI.AddStreamingLevelRequest,
// the call P1's neighbouring districts go through. Read in the exe (image base 0x400000):
//   - add    0xD2FA30: appends an entry (district, originator) to RGameRI.StreamingLevels; no check for doubles, so ask once.
//   - remove 0xD2C990: drops the entry with that district AND originator; unloads only if no other entry has the district.
//   - 0xD2BC10 ("TRIPPED EMERGENCY LOADING"): a not yet loaded entry counts as 0 units away when it has no borders, which
//     forces a blocking load. So the edges of the district's box are always passed.
// Originator: the map's WorldInfo, for all extra players together (it outlives any player's controller); which players need
// what is kept here.
//
// The guard: once P2's district is loaded its volume exists too, and P2 touching it would make it the game's current district
// (RLevelVolume.Touch -> EnteredLevelVolume), taking P1's away; P2 leaving P1's volume starts a search and a blocking load.
// So the script half of Touch/UnTouch is skipped for P2-P4, with the volume's own bIgnoreTouchUntouch switch.
//
// [options] district_streaming = true, district_streaming_max = 2 (districts loaded only for P2-P4, at once),
//           district_streaming_min_free_mb = 400 (ask for nothing new below this much free address space)
// Log: "Districts:".
[Script]
public sealed class SplitScreenDistricts : Script
{
    private const long PollMs = 400;
    private const long KeepMs = 6000;          // how long a district is kept after the last player left it
    private const long HeartbeatMs = 10000;
    private const float LookAheadSpeed = 700f; // faster than running: gliding, grappling, diving
    private const float LookAheadSeconds = 2.5f;

    private sealed class Held
    {
        public required string Name;
        public bool Road;
        public string For = "";
        public long AskedAt;
        public long NeededAt;
        public bool Loaded;
        public bool Visible;
        public bool SlowLogged;
    }

    private static readonly Dictionary<string, Held> s_held = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, TArray<RGameRI.FBorderInfo>> s_borders = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] s_lastDistrict = ["", "", "", ""];
    private static IntPtr s_world;
    private static long s_next;
    private static long s_nextBeat;
    private static long s_nextRefusal;
    private static long s_backOffUntil;
    private static string s_lastRefusal = "";
    private static int s_logs;
    private static int s_fails;
    private static int s_guardLogs;

    private static void Log(string msg)
    {
        if (s_logs++ < ModLog.Cap(400))
        {
            ModLog.Write("Districts: " + msg);
        }
    }

    private static object? OptRaw(string key)
    {
        try
        {
            var opts = SplitScreen.Instance?.Options;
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

    private static bool On
    {
        get
        {
            try
            {
                return OptRaw("district_streaming") is not { } v || Convert.ToBoolean(v);
            }
            catch
            {
                return true;
            }
        }
    }

    private static int Num(string key, int def)
    {
        try
        {
            return OptRaw(key) is { } v ? Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture) : def;
        }
        catch
        {
            return def;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtended;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    // address space the 32-bit game still has, in MB (-1: unknown)
    private static int FreeMb()
    {
        var m = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref m) ? (int)(m.AvailVirtual / (1024 * 1024)) : -1;
    }

    private static string Fmt(Vector3 v) => $"({v.X:0},{v.Y:0},{v.Z:0})";

    private static RGameRI? Gri() => Game.GetWorldInfo()?.GRI as RGameRI;

    // ---- the guard ----

    private static int ExtraPlayer(Actor? other)
    {
        if (other == null)
        {
            return -1;
        }
        var players = Game.GetEngine().GamePlayers;
        for (var i = 1; i < players.Count; i++)
        {
            if (players[i]?.Actor?.Pawn is { } pawn && pawn.Ptr == other.Ptr)
            {
                return i;
            }
        }
        return -1;
    }

    private static bool Guarded(RLevelVolume volume, Actor? other, string what)
    {
        try
        {
            if (!On || !SplitScreenWorldGate.InOpenWorld || !volume.bUsedByLevelVisibilityVolume || volume.bIgnoreTouchUntouch)
            {
                return false;
            }
            var i = ExtraPlayer(other);
            if (i < 0)
            {
                return false;
            }
            if (s_guardLogs++ < ModLog.Cap(60))
            {
                ModLog.Write($"Districts: P{i + 1} {what} {volume.Level}: kept from switching the game's district " +
                             $"(current {Gri()?.CurrentLevel}, P1's)");
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    [Redirect(typeof(RLevelVolume), nameof(RLevelVolume.Touch), AllowSubtypes = true)]
    private static void TouchRedirect(RLevelVolume self, Actor other, PrimitiveComponent comp, Vector3 hitLocation, Vector3 hitNormal)
    {
        if (!Guarded(self, other, "entered"))
        {
            self.Touch(other, comp, hitLocation, hitNormal);
            return;
        }
        self.bIgnoreTouchUntouch = true;
        try
        {
            self.Touch(other, comp, hitLocation, hitNormal);
        }
        finally
        {
            self.bIgnoreTouchUntouch = false;
        }
    }

    [Redirect(typeof(RLevelVolume), nameof(RLevelVolume.UnTouch), AllowSubtypes = true)]
    private static void UnTouchRedirect(RLevelVolume self, Actor other)
    {
        if (!Guarded(self, other, "left"))
        {
            self.UnTouch(other);
            return;
        }
        self.bIgnoreTouchUntouch = true;
        try
        {
            self.UnTouch(other);
        }
        finally
        {
            self.bIgnoreTouchUntouch = false;
        }
    }

    // ---- which district is a place in ----

    // Best guess first. A loaded volume settles it; a box whose loaded volume does not hold the place is out.
    private static List<string> DistrictsAt(Vector3 p, Dictionary<string, RLevelVolume> volumes)
    {
        var boxes = new List<SplitScreenDistrictBounds.District>();
        foreach (var d in SplitScreenDistrictBounds.All)
        {
            if (d.IsRoad || !d.Holds(p) || boxes.Any(b => b.Package == d.Package))
            {
                continue;
            }
            if (volumes.TryGetValue(d.Package, out var volume))
            {
                if (volume.EncompassesPoint(p))
                {
                    return [d.Package];
                }
                continue;
            }
            boxes.Add(d);
        }
        return boxes.OrderBy(b => b.FromCentre(p)).Take(2).Select(b => b.Package).ToList();
    }

    private static IEnumerable<string> RoadsAt(Vector3 p) =>
        SplitScreenDistrictBounds.All
            .Where(d => d.IsRoad && d.HoldsXY(p, 300f) && p.Z > d.Min.Z - 1500f && p.Z < d.Max.Z + 3000f)
            .OrderBy(d => d.FromCentre(p)).Take(2).Select(d => d.Package);

    // ---- asking and letting go ----

    private static TArray<RGameRI.FBorderInfo> Borders(string name)
    {
        if (s_borders.TryGetValue(name, out var known))
        {
            return known;
        }
        var edges = new List<RGameRI.FBorderInfo>();
        foreach (var d in SplitScreenDistrictBounds.All.Where(d => d.Package == name))
        {
            Vector2 a = new(d.Min.X, d.Min.Y), b = new(d.Max.X, d.Min.Y), c = new(d.Max.X, d.Max.Y), e = new(d.Min.X, d.Max.Y);
            foreach (var (from, to) in new[] { (a, b), (b, c), (c, e), (e, a) })
            {
                edges.Add(new RGameRI.FBorderInfo { EdgeStart = from, EdgeEnd = to });
            }
        }
        return s_borders[name] = new TArray<RGameRI.FBorderInfo>(edges.ToArray());
    }

    private static void Ask(RGameRI gri, WorldInfo world, string name, bool road, string who, Vector3 at, long now, int free)
    {
        // recorded first: if the call fails half way it is not repeated every poll
        s_held[name] = new Held { Name = name, Road = road, For = who, AskedAt = now, NeededAt = now };
        gri.AddStreamingLevelRequest(new FName(name), world, false, at, Borders(name), 0f);
        Log($"asked for {name}{(road ? " (road)" : "")} for {who} at {Fmt(at)}; game's district {gri.CurrentLevel}, " +
            $"{free} MB address space free");
    }

    private static void LetGo(RGameRI gri, WorldInfo world, Held h, string why)
    {
        s_held.Remove(h.Name);
        // P1's own district isn't in the request list, so the game would unload it under P1: then only drop our entry
        var p1s = IsCurrent(gri, h.Name);
        gri.RemoveStreamingLevelRequest(new FName(h.Name), world, !p1s);
        Log($"let go of {h.Name}: {why}{(p1s ? " (stays: it is P1's district now)" : "")}");
    }

    private static bool IsCurrent(RGameRI gri, string name) =>
        Same(gri.CurrentLevel.ToString(), name) || Same(gri.NextLevel.ToString(), name);

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public override void OnTick()
    {
        base.OnTick();
        var now = Environment.TickCount64;
        if (now < s_next)
        {
            return;
        }
        s_next = now + PollMs;
        if (now < s_backOffUntil)
        {
            return;
        }
        try
        {
            Poll(now);
        }
        catch (Exception e)
        {
            s_backOffUntil = now + 10000;
            if (s_fails++ < 20)
            {
                ModLog.Write($"Districts: failed, trying again in 10 s: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private static void Poll(long now)
    {
        var world = Game.GetWorldInfo();
        if (world == null || !world.IsValid || world.GRI is not RGameRI gri || !gri.IsValid)
        {
            return;
        }
        if (world.Ptr != s_world)
        {
            // a new map: the game has emptied its list with the old one
            if (s_held.Count > 0)
            {
                Log($"new map: forgot {string.Join(", ", s_held.Keys)}");
            }
            s_world = world.Ptr;
            s_held.Clear();
            Array.Fill(s_lastDistrict, "");
        }
        // Going indoors keeps the same WorldInfo (the game swaps the maps inside it), so the check above misses it. Let go of
        // what the game didn't clear itself, or city districts would stay asked for inside an interior.
        if (!SplitScreenWorldGate.InOpenWorld && s_held.Count > 0)
        {
            var left = gri.StreamingLevels;
            var still = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < left.Count; i++)
            {
                if (left[i].Originator is { } who && who.Ptr == world.Ptr)
                {
                    still.Add(left[i].Level.ToString());
                }
            }
            foreach (var h in s_held.Values.Where(h => still.Contains(h.Name)).ToList())
            {
                LetGo(gri, world, h, "left the open world");
            }
            if (s_held.Count > 0)
            {
                Log($"left the open world: the game had already dropped {string.Join(", ", s_held.Keys)}");
            }
            s_held.Clear();
            Array.Fill(s_lastDistrict, "");
        }
        if (!SplitScreenWorldGate.InOpenWorld || !SplitScreenWorldGate.Settled)
        {
            return;
        }

        var players = Game.GetEngine().GamePlayers;
        if (!On || players.Count < 2 || Game.GetGameInfo() is not { } info || info.IsFrontend())
        {
            foreach (var h in s_held.Values.ToList())
            {
                LetGo(gri, world, h, !On ? "switched off" : "no extra players");
            }
            return;
        }

        // the game's list now: which districts others hold, and how far ours are
        var others = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ours = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = gri.StreamingLevels;
        for (var i = 0; i < list.Count; i++)
        {
            var entry = list[i];
            (entry.Originator is { } who && who.Ptr == world.Ptr ? ours : others).Add(entry.Level.ToString());
        }
        foreach (var h in s_held.Values.ToList())
        {
            if (!ours.Contains(h.Name))
            {
                // e.g. the game cleared its list for a transition; ask again if it is still needed
                s_held.Remove(h.Name);
                Log($"{h.Name} is gone from the game's list (cleared by the game)");
                continue;
            }
            Progress(gri, h, now);
        }

        var volumes = new Dictionary<string, RLevelVolume>(StringComparer.OrdinalIgnoreCase);
        var all = gri.LevelVolumeList;
        for (var i = 0; i < all.Count; i++)
        {
            if (all[i] is { IsValid: true, TreatAsRoad: false, bUsedByLevelVisibilityVolume: true } v)
            {
                volumes[v.Level.ToString()] = v;
            }
        }

        // needed places, most important first: where everybody is, second guesses, where they are flying to, roads
        var current = new List<(string Name, string Who, Vector3 At)>();
        var second = new List<(string Name, string Who, Vector3 At)>();
        var ahead = new List<(string Name, string Who, Vector3 At)>();
        var roads = new List<(string Name, string Who, Vector3 At)>();
        var p1 = players[0]?.Actor?.Pawn;
        var beat = now >= s_nextBeat;
        var lines = new List<string>();
        for (var i = 1; i < players.Count && i < s_lastDistrict.Length; i++)
        {
            if (players[i]?.Actor?.Pawn is not { IsValid: true } pawn || pawn.Health <= 0)
            {
                continue;
            }
            var who = $"P{i + 1}";
            var at = pawn.Location;
            var here = DistrictsAt(at, volumes);
            if (here.Count > 0)
            {
                current.Add((here[0], who, at));
            }
            if (here.Count > 1)
            {
                second.Add((here[1], who + " (second guess)", at));
            }
            var speed = pawn.Velocity;
            if (new Vector2(speed.X, speed.Y).Length() > LookAheadSpeed)
            {
                var to = at + new Vector3(speed.X, speed.Y, 0f) * LookAheadSeconds;
                foreach (var name in DistrictsAt(to, volumes).Take(1).Where(n => !here.Contains(n)))
                {
                    ahead.Add((name, who + " (heading there)", to));
                }
            }
            roads.AddRange(RoadsAt(at).Select(r => (r, who, at)));

            var label = here.Count == 0 ? "no known district" : string.Join(" or ", here);
            var far = p1 is { IsValid: true } ? Vector3.Distance(p1.Location, at) : 0f;
            if (label != s_lastDistrict[i] || beat)
            {
                var shown = here.Count > 0 && gri.IsLevelVisible(new FName(here[0]), true);
                var line = $"{who} in {label} at {Fmt(at)} {pawn.Physics} on {pawn.Base?.GetPathName(null)}, {far:0} from P1; " +
                           $"district {(shown ? "fully loaded" : "NOT loaded")}";
                if (label != s_lastDistrict[i])
                {
                    Log(line);
                }
                else if (far > 2500f || s_held.Count > 0)
                {
                    lines.Add(line);
                }
                s_lastDistrict[i] = label;
            }
        }

        var free = FreeMb();
        if (beat)
        {
            s_nextBeat = now + HeartbeatMs;
            if (lines.Count > 0 && ModLog.Extended)
            {
                Log($"status: game's district {gri.CurrentLevel}, held [{string.Join(", ", s_held.Values.Select(State))}], " +
                    $"{free} MB free; {string.Join("; ", lines)}");
            }
        }

        // while the game moves everybody (doors, fast travel, loads) only keep what is held
        if (gri.LevelStreamingLocked || gri.IsInLevelTransition())
        {
            return;
        }

        var max = Math.Max(0, Num("district_streaming_max", 2));
        var minFree = Num("district_streaming_min_free_mb", 400);
        var own = s_held.Values.Count(h => !h.Road && !others.Contains(h.Name));
        foreach (var (name, who, at) in current.Concat(second).Concat(ahead))
        {
            if (s_held.TryGetValue(name, out var held))
            {
                held.NeededAt = now;
                held.For = who;
                continue;
            }
            if (IsCurrent(gri, name))
            {
                continue; // P1's own: loaded anyway
            }
            // a district P1's area already loads costs nothing: hold it so it stays when P1 moves on
            var extra = !others.Contains(name);
            if (extra && own >= max)
            {
                // make room: something nobody stands in any more goes first
                if (s_held.Values.Where(h => !h.Road && !others.Contains(h.Name) && now - h.NeededAt > PollMs * 2)
                        .MinBy(h => h.NeededAt) is { } oldest && current.Any(c => c.Name == name))
                {
                    LetGo(gri, world, oldest, $"making room for {name}");
                    own--;
                }
                else
                {
                    Refuse(now, $"{name} for {who} not loaded: already {own} extra (district_streaming_max = {max})");
                    continue;
                }
            }
            if (extra && free >= 0 && free < minFree)
            {
                Refuse(now, $"{name} for {who} not loaded: only {free} MB address space free (district_streaming_min_free_mb = {minFree})");
                continue;
            }
            Ask(gri, world, name, false, who, at, now, free);
            own += extra ? 1 : 0;
        }
        foreach (var (name, who, at) in roads)
        {
            if (s_held.TryGetValue(name, out var held))
            {
                held.NeededAt = now;
                held.For = who;
            }
            else if (!IsCurrent(gri, name) && (free < 0 || free >= minFree))
            {
                Ask(gri, world, name, true, who, at, now, free);
            }
        }

        foreach (var h in s_held.Values.ToList())
        {
            if (now - h.NeededAt > KeepMs)
            {
                LetGo(gri, world, h, $"nobody needed it for {KeepMs / 1000} s");
            }
        }
    }

    private static string State(Held h) => $"{h.Name}:{(h.Visible ? "shown" : h.Loaded ? "loaded" : "loading")}";

    private static void Progress(RGameRI gri, Held h, long now)
    {
        var name = new FName(h.Name);
        if (!h.Loaded && gri.IsLevelLoaded(name, true))
        {
            h.Loaded = true;
            Log($"{h.Name} loaded {(now - h.AskedAt) / 1000.0:0.0} s after asking, {FreeMb()} MB free");
        }
        var visible = gri.IsLevelVisible(name, true);
        if (visible != h.Visible)
        {
            h.Visible = visible;
            Log(visible
                ? $"{h.Name} solid and shown {(now - h.AskedAt) / 1000.0:0.0} s after asking (for {h.For})"
                : $"{h.Name} is no longer shown although it is held");
        }
        if (!visible && !h.SlowLogged && now - h.AskedAt > 15000)
        {
            h.SlowLogged = true;
            Log($"{h.Name} still not shown after 15 s (loaded: {h.Loaded}, loading: {gri.IsLevelLoading(name)})");
        }
    }

    private static void Refuse(long now, string msg)
    {
        if (msg == s_lastRefusal && now < s_nextRefusal)
        {
            return;
        }
        s_lastRefusal = msg;
        s_nextRefusal = now + 10000;
        Log(msg);
    }
}
