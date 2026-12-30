using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// Ported from the Asylum mod (2026-12-13; dev only, not in the release). Detailed log for one section of the game, to
// find what a scripted event is waiting for when it never fires in co-op, or fires for the wrong player (evidence
// scanner scenes, boss scripts). In Asylum it found what the Boles room was waiting for.
//
// While a streamed level whose name starts with one of section_log_levels is visible (or after the toggle key),
// it writes to Logs\SectionLog.txt:
//   Kismet   every Kismet event that fires (count, comment, sequence, who set it off: P1, P2 or another actor),
//            and events being enabled/disabled
//   Var      Kismet int/bool/float variables changing (kill counters and "room done" flags usually live here)
//   Latent   latent Kismet actions (waits, matinees, AI orders) starting and finishing
//   Enemy    enemies appearing, their health, who they target (P1/P2), deaths, and the count still standing
// Run the room once solo and once with P2 in: the first line that is in the solo log and missing from the
// co-op log is the event that does not fire. It only reads; it never changes the game.
// [options] section_log = true   section_log_levels = ""   section_log_key = "F7"  (no levels set: only while toggled on with the key,
// and then it watches everything loaded)
[Script]
public sealed class SectionLog : Script
{
    private const int PollMs = 250;
    private const int RescanMs = 3000;

    private static string? s_path;
    private static string[]? s_prefixes;
    private static Keys? s_key;
    private static bool s_forced;
    private static bool s_active;
    private static int s_fails;
    private static long s_nextPoll;
    private static long s_nextRescan;
    private static string s_levelKey = "";

    // tracked objects in the section's levels, rebuilt every RescanMs
    private static List<SequenceEvent> s_events = [];
    private static List<SequenceVariable> s_vars = [];
    private static List<SeqAct_Latent> s_latents = [];
    private static readonly Dictionary<nint, string> s_pkg = [];

    // last seen state, keyed by object pointer
    private static readonly Dictionary<nint, int> s_trigger = [];
    private static readonly Dictionary<nint, bool> s_enabled = [];
    private static readonly Dictionary<nint, string> s_varValue = [];
    private static readonly Dictionary<nint, bool> s_latentActive = [];
    private static readonly Dictionary<nint, EnemyState> s_enemies = [];
    private static int s_lastAlive = -1;

    private sealed class EnemyState
    {
        public string Name = "";
        public int Health;
        public string Target = "";
    }

    // ------------------------------------------------------------------ options

    private static object? Opt(string key)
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

    private static bool On()
    {
        try
        {
            return Opt("section_log") is { } v && Convert.ToBoolean(v);
        }
        catch
        {
            return false;
        }
    }

    private static string[] Prefixes()
    {
        if (s_prefixes != null)
        {
            return s_prefixes;
        }
        var raw = Opt("section_log_levels") is { } v ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "" : "";
        s_prefixes = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return s_prefixes;
    }

    private static Keys ToggleKey()
    {
        if (s_key is { } k)
        {
            return k;
        }
        var key = Keys.F7;
        if (Opt("section_log_key") is { } v
            && System.Enum.TryParse<Keys>(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture), true, out var parsed))
        {
            key = parsed;
        }
        s_key = key;
        return key;
    }

    private static bool Matches(string name) =>
        Prefixes().Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------ output

    private static void Write(string line)
    {
        if (s_path == null)
        {
            // the mod's Logs folder whether or not mod_log is on: section_log was asked for explicitly
            var dir = System.IO.Path.Combine(SplitScreen.Instance.Mod.DirectoryPath, "Logs");
            System.IO.Directory.CreateDirectory(dir);
            s_path = System.IO.Path.Combine(dir, "SectionLog.txt");
            var fi = new System.IO.FileInfo(s_path);
            if (fi.Exists && fi.Length > 20L * 1024 * 1024)
            {
                System.IO.File.Copy(s_path, System.IO.Path.ChangeExtension(s_path, ".old.txt"), true);
                System.IO.File.Delete(s_path);
            }
        }
        try
        {
            System.IO.File.AppendAllText(s_path, $"[{DateTime.Now:HH:mm:ss.fff}] {line}{Environment.NewLine}");
        }
        catch
        {
            // never let logging break the game
        }
    }

    // ------------------------------------------------------------------ script hooks

    public override void OnKeyDown(Keys key)
    {
        if (On() && key == ToggleKey())
        {
            s_forced = !s_forced;
            Write($"--- {key}: section logging {(s_forced ? "forced on" : "back to automatic (levels " + string.Join(",", Prefixes()) + ")")}");
            ModLog.Write($"SectionLog: {(s_forced ? "forced on" : "automatic")}");
            s_nextRescan = 0;
        }
        base.OnKeyDown(key);
    }

    public override void OnTick()
    {
        base.OnTick();
        var now = Environment.TickCount64;
        if (now < s_nextPoll || !On())
        {
            return;
        }
        s_nextPoll = now + PollMs;

        try
        {
            if (Game.GetGameInfo()?.IsFrontend() ?? false)
            {
                SetActive(false, "front end");
                return;
            }

            var matching = VisibleLevels().Where(Matches).OrderBy(n => n).ToList();
            var want = s_forced || matching.Count > 0;
            SetActive(want, want ? $"levels [{string.Join(", ", matching)}]" : "left the section");
            if (!s_active)
            {
                return;
            }

            var levelKey = string.Join("|", matching);
            if (now >= s_nextRescan || levelKey != s_levelKey)
            {
                if (levelKey != s_levelKey)
                {
                    Write($"--- section levels now [{string.Join(", ", matching)}]");
                    s_levelKey = levelKey;
                    s_pkg.Clear();
                }
                s_nextRescan = now + RescanMs;
                Rescan(matching);
            }

            PollEvents();
            PollVars();
            PollLatents();
            PollEnemies();
        }
        catch (Exception e)
        {
            if (s_fails++ < 10)
            {
                Write($"!!! poll failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private static void SetActive(bool active, string why)
    {
        if (active == s_active)
        {
            return;
        }
        s_active = active;
        if (active)
        {
            Write($"=== section logging ON ({why})  players={PlayerCount()}  map='{Map()}'  room='{Room()}'");
            ModLog.Write($"SectionLog: on ({why}), writing Logs\\SectionLog.txt");
        }
        else
        {
            Write($"=== section logging OFF ({why})");
            ModLog.Write($"SectionLog: off ({why})");
            s_events = [];
            s_vars = [];
            s_latents = [];
            s_trigger.Clear();
            s_enabled.Clear();
            s_varValue.Clear();
            s_latentActive.Clear();
            s_enemies.Clear();
            s_lastAlive = -1;
            s_levelKey = "";
        }
    }

    // ------------------------------------------------------------------ Kismet

    // Outermost package of an object (its level), cached per pointer.
    private static string Package(GameObject o)
    {
        if (s_pkg.TryGetValue(o.Ptr, out var p))
        {
            return p;
        }
        var path = o.GetPathName(null);
        var dot = path.IndexOf('.');
        p = dot < 0 ? path : path[..dot];
        s_pkg[o.Ptr] = p;
        return p;
    }

    private static bool InSection(GameObject o, HashSet<string> levels) =>
        o.IsValid && !o.IsClassDefaultObject && levels.Contains(Package(o));

    private static void Rescan(List<string> matching)
    {
        // forced on outside the section: watch everything that is loaded
        var levels = new HashSet<string>(matching, StringComparer.OrdinalIgnoreCase);
        var all = s_forced && levels.Count == 0;

        var events = Game.FindObjects<SequenceEvent>().Where(o => all ? o.IsValid && !o.IsClassDefaultObject : InSection(o, levels)).ToList();
        var vars = Game.FindObjects<SequenceVariable>()
            .Where(o => o is SeqVar_Int or SeqVar_Bool or SeqVar_Float)
            // random-number variables re-roll every frame and filled the log (half of 530 KB in 13 minutes)
            .Where(o => !o.Class.Name.ToString().Contains("Random", StringComparison.OrdinalIgnoreCase))
            .Where(o => all ? o.IsValid && !o.IsClassDefaultObject : InSection(o, levels)).ToList();
        var latents = Game.FindObjects<SeqAct_Latent>().Where(o => all ? o.IsValid && !o.IsClassDefaultObject : InSection(o, levels)).ToList();

        var first = s_events.Count == 0 && s_vars.Count == 0;
        if (first || events.Count != s_events.Count || vars.Count != s_vars.Count || latents.Count != s_latents.Count)
        {
            Write($"--- watching {events.Count} Kismet events, {vars.Count} variables, {latents.Count} latent actions");
        }

        // first sighting of an object only records its state, so the log shows changes, not the starting values
        foreach (var e in events)
        {
            if (!s_trigger.ContainsKey(e.Ptr))
            {
                s_trigger[e.Ptr] = e.TriggerCount;
                s_enabled[e.Ptr] = e.bEnabled;
            }
        }
        foreach (var v in vars)
        {
            if (!s_varValue.ContainsKey(v.Ptr))
            {
                s_varValue[v.Ptr] = VarValue(v);
            }
        }
        foreach (var l in latents)
        {
            if (!s_latentActive.ContainsKey(l.Ptr))
            {
                s_latentActive[l.Ptr] = l.bActive;
            }
        }

        s_events = events;
        s_vars = vars;
        s_latents = latents;
    }

    private static void PollEvents()
    {
        foreach (var e in s_events)
        {
            if (!e.IsValid)
            {
                continue;
            }
            var count = e.TriggerCount;
            if (s_trigger.TryGetValue(e.Ptr, out var was) && count != was)
            {
                Write($"Kismet: FIRED {Describe(e)}  count {was}->{count}  by={Who(e.Originator)}  instigator={Who(e.Instigator)}");
            }
            s_trigger[e.Ptr] = count;

            var en = e.bEnabled;
            if (s_enabled.TryGetValue(e.Ptr, out var wasEn) && en != wasEn)
            {
                Write($"Kismet: {(en ? "enabled" : "disabled")} {Describe(e)}");
            }
            s_enabled[e.Ptr] = en;
        }
    }

    private static void PollVars()
    {
        foreach (var v in s_vars)
        {
            if (!v.IsValid)
            {
                continue;
            }
            var val = VarValue(v);
            if (s_varValue.TryGetValue(v.Ptr, out var was) && val != was)
            {
                Write($"Var: {Describe(v)}  {was} -> {val}");
            }
            s_varValue[v.Ptr] = val;
        }
    }

    private static void PollLatents()
    {
        foreach (var l in s_latents)
        {
            if (!l.IsValid)
            {
                continue;
            }
            var act = l.bActive;
            if (s_latentActive.TryGetValue(l.Ptr, out var was) && act != was)
            {
                Write($"Latent: {(act ? "started " : "finished")} {Describe(l)}");
            }
            s_latentActive[l.Ptr] = act;
        }
    }

    private static string VarValue(SequenceVariable v) => v switch
    {
        SeqVar_Int i => i.IntValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
        SeqVar_Bool b => b.bValue != 0 ? "true" : "false",
        SeqVar_Float f => f.FloatValue.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
        _ => "?",
    };

    // Class, name, designer's name/comment and the sequence it sits in.
    private static string Describe(SequenceObject o)
    {
        var parts = new List<string> { $"{o.Class.Name} {o.Name}" };
        if (o is SequenceVariable sv)
        {
            var vn = Safe(() => sv.VarName.ToString());
            if (!string.IsNullOrEmpty(vn) && vn != "None")
            {
                parts.Add($"var='{vn}'");
            }
        }
        var comment = Safe(() => o.ObjComment.ToString());
        if (!string.IsNullOrWhiteSpace(comment))
        {
            parts.Add($"comment='{comment}'");
        }
        var seq = Safe(() => o.ParentSequence?.GetPathName(null));
        if (!string.IsNullOrEmpty(seq))
        {
            parts.Add($"in={seq}");
        }
        return string.Join("  ", parts);
    }

    private static string Safe(Func<string?> f)
    {
        try
        {
            return f() ?? "";
        }
        catch
        {
            return "";
        }
    }

    // ------------------------------------------------------------------ enemies

    private static void PollEnemies()
    {
        var seen = new HashSet<nint>();
        var alive = 0;
        foreach (var p in Game.FindObjects<RPawnVillain>())
        {
            if (!p.IsValid || p.IsClassDefaultObject || p.bDeleteMe)
            {
                continue;
            }
            seen.Add(p.Ptr);
            var hp = p.Health;
            if (hp > 0)
            {
                alive++;
            }
            var target = Safe(() => Who(p.Controller?.Enemy));

            if (!s_enemies.TryGetValue(p.Ptr, out var st))
            {
                st = new EnemyState { Name = p.Name.ToString(), Health = hp, Target = target };
                s_enemies[p.Ptr] = st;
                Write($"Enemy: {st.Name} ({p.Class.Name}) appeared  hp={hp}  at {Pos(p)}  target={target}  {DistToPlayers(p)}");
                continue;
            }
            if (hp != st.Health)
            {
                Write(hp <= 0 && st.Health > 0
                    ? $"Enemy: {st.Name} DOWN  (hp {st.Health}->{hp})  at {Pos(p)}"
                    : $"Enemy: {st.Name} hp {st.Health}->{hp}");
                st.Health = hp;
            }
            if (target != st.Target)
            {
                Write($"Enemy: {st.Name} target {st.Target} -> {target}");
                st.Target = target;
            }
        }

        foreach (var gone in s_enemies.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            Write($"Enemy: {s_enemies[gone].Name} removed from the world (last hp {s_enemies[gone].Health})");
            s_enemies.Remove(gone);
        }

        if (alive != s_lastAlive)
        {
            Write($"Enemy: {alive} standing, {s_enemies.Count} in the world  (players={PlayerCount()})");
            s_lastAlive = alive;
        }
    }

    // ------------------------------------------------------------------ helpers

    // "P1"/"P2" for a player's pawn or controller, else the actor's name.
    private static string Who(Actor? a)
    {
        if (a == null || !a.IsValid)
        {
            return "none";
        }
        try
        {
            var engine = Game.GetEngine();
            for (var i = 0; i < engine.GamePlayers.Count; i++)
            {
                var pc = engine.GamePlayers[i]?.Actor;
                if (pc != null && (ReferenceEquals(pc, a) || pc.Ptr == a.Ptr || (pc.Pawn != null && pc.Pawn.Ptr == a.Ptr)))
                {
                    return $"P{i + 1}";
                }
            }
        }
        catch
        {
            // fall through to the name
        }
        return a.Name.ToString();
    }

    private static string Pos(Actor a)
    {
        var v = a.Location;
        return $"({v.X:0},{v.Y:0},{v.Z:0})";
    }

    private static string DistToPlayers(Actor a)
    {
        try
        {
            var engine = Game.GetEngine();
            var parts = new List<string>();
            for (var i = 0; i < engine.GamePlayers.Count; i++)
            {
                var pawn = engine.GamePlayers[i]?.Actor?.Pawn;
                if (pawn != null && pawn.IsValid)
                {
                    parts.Add($"toP{i + 1}={System.Numerics.Vector3.Distance(pawn.Location, a.Location):0}");
                }
            }
            return string.Join(" ", parts);
        }
        catch
        {
            return "";
        }
    }

    private static int PlayerCount()
    {
        try
        {
            return Game.GetEngine().GamePlayers.Count;
        }
        catch
        {
            return 0;
        }
    }

    private static string Map() => Safe(() => Game.GetWorldInfo()?.GetMapName(true).TakeText());

    private static string Room() =>
        Safe(() => Game.GetEngine().GamePlayers[0]?.Actor is RPlayerController pc && pc.IsValid ? pc.GetRoomName().ToString() : "");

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
            var map = Game.GetWorldInfo()?.GetMapName(true).TakeText();
            if (!string.IsNullOrEmpty(map))
            {
                list.Add(map);
            }
        }
        catch
        {
            // keep what was read
        }
        return list;
    }
}
