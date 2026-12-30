// DEV-ONLY (2026-12-26, user: "add logging by area/level and anything that might help like frame time"). Leave out of releases.
// Measures every frame and writes to this mod's Logs folder, one line per stay in an area (map + room + menu + players + views):
//   Perf.csv          frames, fps, frame time (average, median, 95th, 99th percentile, worst), hitches, time spent in this mod's
//                     scripts and in other mods' scripts, .NET memory allocated per frame, collections, process memory, free address space
//   Perf-scripts.csv  the same stays split by script: ms per frame, worst single call, share of the frame, KB allocated per frame
//   Perf-hitches.txt  frames over perf_log_hitch_ms, with the scripts that took the most time in that frame
// How scripts are timed: each script in BmSDK's list is wrapped in TimedScript, which passes every call on and times it. Work done
// inside [Redirect] functions is part of the game's own time here, not the script's.
// Frame time includes waiting for vsync: with vsync on nothing shows as faster than the screen (start with -novsync to see past it).
// [options] perf_log = false   perf_log_hitch_ms = 50   perf_log_segment_s = 60
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Framework;

namespace Etkramer.SplitScreen.World;

[Script]
public sealed class PerfLog : Script
{
    private sealed class Cost
    {
        public string Name = "";
        public bool Ours;
        public long Frame, FrameBytes;                 // this frame
        public long Total, Max, Bytes;                 // this stay (ticks, bytes)
    }

    private sealed class TimedScript : Script
    {
        private readonly Script _inner;
        private readonly Cost _cost;

        public TimedScript(Script inner, Cost cost)
        {
            _inner = inner;
            _cost = cost;
        }

        internal Script Inner => _inner;

        private void Time(Action call)
        {
            var bytes = GC.GetAllocatedBytesForCurrentThread();
            var t = Stopwatch.GetTimestamp();
            try
            {
                call();
            }
            finally
            {
                var d = Stopwatch.GetTimestamp() - t;
                _cost.Frame += d;
                _cost.FrameBytes += GC.GetAllocatedBytesForCurrentThread() - bytes;
                if (d > _cost.Max) _cost.Max = d;
            }
        }

        public override void Main() => _inner.Main();
        public override void OnEnterMenu() => _inner.OnEnterMenu();
        public override void OnEnterGame() => _inner.OnEnterGame();
        public override void OnTick() => Time(_inner.OnTick);
        public override void OnEngineTick() => Time(_inner.OnEngineTick);
        public override void OnDraw(BmSDK.Engine.Canvas canvas) => Time(() => _inner.OnDraw(canvas));
        public override void OnKeyDown(Keys key) => _inner.OnKeyDown(key);
        public override void OnUnload() => _inner.OnUnload();
        public override void OnLoad() => _inner.OnLoad();
        public override void OnOptionChanged(string name) => _inner.OnOptionChanged(name);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemStatus
    {
        public uint Length, Load;
        public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemStatus status);

    // Set by PerfMenuTest while it measures one screen; part of the area's name. "" = normal play.
    internal static string Label = "";

    private static readonly List<Cost> s_costs = [];
    // the mod's own work in the viewport tick, the part that keeps running in menus
    private static readonly Cost s_menuCost = new() { Name = "SplitScreenMenuInput (viewport tick)", Ours = true };
    private static readonly List<float> s_frames = new(8192);
    private static readonly double s_ms = 1000.0 / Stopwatch.Frequency;
    private static bool? s_on;
    private static bool s_wrapped;
    private static long s_last, s_nextKey, s_stayFrom, s_modTicks, s_otherTicks, s_bytes;
    private static int s_gc0, s_gc2, s_hitches, s_fails;
    private static string s_key = "", s_dir = "", s_session = "";
    private static float s_hitchMs = 50f, s_segmentS = 60f;

    private static float OptF(string key, float def)
    {
        try
        {
            return SplitScreen.Instance.Options.TryGetValue(key, out var v) ? Convert.ToSingle(v, CultureInfo.InvariantCulture) : def;
        }
        catch
        {
            return def;
        }
    }

    private static bool On()
    {
        if (s_on is { } on)
        {
            return on;
        }
        if (SplitScreen.Instance?.Mod == null)
        {
            return false; // options not loaded yet
        }
        try
        {
            s_on = SplitScreen.Instance.Options.TryGetValue("perf_log", out var v) && Convert.ToBoolean(v);
            if (s_on == true)
            {
                s_hitchMs = OptF("perf_log_hitch_ms", 50f);
                s_segmentS = Math.Max(5f, OptF("perf_log_segment_s", 60f));
                s_session = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                s_dir = System.IO.Path.Combine(SplitScreen.Instance.Mod.DirectoryPath, "Logs");
                System.IO.Directory.CreateDirectory(s_dir);
            }
        }
        catch
        {
            s_on = false;
        }
        return s_on == true;
    }

    internal static void Append(string file, string text, string header = "")
    {
        try
        {
            if (s_dir.Length == 0) return;
            var path = System.IO.Path.Combine(s_dir, file);
            if (header.Length > 0 && !System.IO.File.Exists(path)) text = header + Environment.NewLine + text;
            System.IO.File.AppendAllText(path, text);
        }
        catch
        {
            // never let logging break the game
        }
    }

    public override void OnEngineTick() // every frame, also while a menu pauses the game (OnTick stops then)
    {
        base.OnEngineTick();
        if (!On())
        {
            return;
        }
        try
        {
            if (!s_wrapped)
            {
                s_wrapped = true;
                Wrap();
            }
            Frame();
        }
        catch (Exception e)
        {
            if (s_fails++ < 10) Append("Perf-hitches.txt", $"[{DateTime.Now:HH:mm:ss.fff}] PerfLog failed: {e}{Environment.NewLine}");
        }
    }

    public override void OnUnload()
    {
        base.OnUnload();
        // take the wrappers out of other mods' lists again: this script's code is being unloaded
        try
        {
            foreach (var list in Lists())
            {
                var span = CollectionsMarshal.AsSpan(list);
                for (var i = 0; i < span.Length; i++)
                {
                    if (span[i] is TimedScript t) span[i] = t.Inner;
                }
            }
        }
        catch
        {
            // leave them
        }
    }

    // ------------------------------------------------------------------ wrapping

    private static List<List<Script>> Lists()
    {
        var lists = new List<List<Script>>();
        var field = typeof(Script).Assembly.GetType("BmSDK.Framework.ScriptManager")?
            .GetField("s_loadedMods", BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Public);
        if (field?.GetValue(null) is System.Collections.IDictionary mods)
        {
            foreach (var mod in mods.Values)
            {
                if (mod?.GetType().GetProperty("Scripts")?.GetValue(mod) is List<Script> list) lists.Add(list);
            }
        }
        return lists;
    }

    // Written through a span so BmSDK can be going through the same lists right now (List's own setter would stop its loop).
    private static void Wrap()
    {
        var modProp = typeof(Script).GetProperty("Mod");
        s_costs.Add(s_menuCost);
        var n = 0;
        foreach (var list in Lists())
        {
            var span = CollectionsMarshal.AsSpan(list);
            for (var i = 0; i < span.Length; i++)
            {
                var s = span[i];
                if (s is TimedScript || s is PerfLog || s.GetType().Name == "TimedScript") continue;
                var ours = ReferenceEquals(s.GetType().Assembly, typeof(PerfLog).Assembly);
                var cost = new Cost { Name = (ours ? "" : (s.Mod?.Name ?? "?") + ": ") + System.IO.Path.GetFileNameWithoutExtension(s.Name), Ours = ours };
                var timed = new TimedScript(s, cost) { Name = s.Name };
                modProp?.SetValue(timed, s.Mod);
                span[i] = timed;
                s_costs.Add(cost);
                n++;
            }
        }
        Append("Perf-hitches.txt", $"{Environment.NewLine}===== session {s_session}: timing {n} scripts, frames over {s_hitchMs:0} ms are listed ====={Environment.NewLine}");
    }

    // ------------------------------------------------------------------ one frame

    private static void Frame()
    {
        var now = Stopwatch.GetTimestamp();
        if (s_last == 0)
        {
            s_last = now;
            return;
        }
        var ms = (float)((now - s_last) * s_ms);
        s_last = now;

        s_menuCost.Frame += Gameplay.SplitScreenMenuInput.ViewportTicks;
        Gameplay.SplitScreenMenuInput.ViewportTicks = 0;
        if (s_menuCost.Frame > s_menuCost.Max) s_menuCost.Max = s_menuCost.Frame;

        long ours = 0, other = 0, bytes = 0;
        foreach (var c in s_costs)
        {
            if (c.Ours) ours += c.Frame; else other += c.Frame;
            bytes += c.FrameBytes;
            c.Total += c.Frame;
            c.Bytes += c.FrameBytes;
        }
        if (ms > s_hitchMs)
        {
            s_hitches++;
            if (s_hitches <= 40)
            {
                var top = s_costs.Where(c => c.Frame * s_ms > 0.3).OrderByDescending(c => c.Frame).Take(5).Select(c => $"{c.Name} {c.Frame * s_ms:0.0}");
                Append("Perf-hitches.txt", FormattableString.Invariant(
                    $"[{DateTime.Now:HH:mm:ss.fff}] {ms:0} ms (this mod {ours * s_ms:0.0}, other mods {other * s_ms:0.0}) in {s_key} | {string.Join(", ", top)}{Environment.NewLine}"));
            }
        }
        s_frames.Add(ms);
        s_modTicks += ours;
        s_otherTicks += other;
        s_bytes += bytes;
        foreach (var c in s_costs)
        {
            c.Frame = 0;
            c.FrameBytes = 0;
        }

        // The area is read once a second: these calls return game strings the SDK never frees.
        var wall = Environment.TickCount64;
        if (s_key.Length == 0 || wall >= s_nextKey || (Label.Length > 0) != s_key.StartsWith("test:", StringComparison.Ordinal))
        {
            s_nextKey = wall + 1000;
            var key = Key();
            if (key != s_key || wall - s_stayFrom > s_segmentS * 1000f)
            {
                Flush();
                s_key = key;
                s_stayFrom = wall;
            }
        }
    }

    // Called by the menu test so each screen starts and ends exactly on its own line.
    internal static void Cut()
    {
        if (!On()) return;
        Flush();
        s_key = Key();
        s_stayFrom = Environment.TickCount64;
        s_nextKey = s_stayFrom + 1000;
    }

    private static string Safe(Func<string?> f)
    {
        try { return f() ?? ""; } catch { return ""; }
    }

    private static string Key()
    {
        var players = Game.GetEngine().GamePlayers;
        var pc = players.Count > 0 ? players[0]?.Actor as RPlayerController : null;
        var map = Safe(() => Game.GetWorldInfo()?.GetMapName(false).TakeText());
        var front = Safe(() => (Game.GetGameInfo()?.IsFrontend() ?? false) ? "1" : "") == "1";
        var room = front ? "" : Safe(() => pc?.GetRoomName().ToString());
        var state = front ? "main menu" : Safe(() => pc?.PauseMenuMovie is { } m && m.bMovieIsOpen ? "pause menu" : pc?.BatComMovie is { } b && b.bMovieIsOpen ? "map / upgrades" : "");
        if (state.Length == 0) state = SplitScreenWorldGate.Settled ? "play" : "loading";
        var views = SplitScreen.SingleView ? 1 : players.Count;
        return $"{(Label.Length > 0 ? "test: " + Label : "area")}|{map}|{room}|{state}|{players.Count}|{views}";
    }

    private static string Csv(string s) => s.IndexOfAny([',', '"']) >= 0 ? "\"" + s.Replace("\"", "'") + "\"" : s;

    private static void Flush()
    {
        var n = s_frames.Count;
        if (n >= 30 && s_key.Length > 0)
        {
            var total = 0.0;
            foreach (var f in s_frames) total += f;
            var sorted = s_frames.ToArray();
            Array.Sort(sorted);
            float P(double p) => sorted[Math.Min(n - 1, (int)(n * p))];
            var worst = Math.Max(1, n / 100);
            var low = 1000.0 / sorted.Skip(n - worst).Average();
            var mem = new MemStatus { Length = (uint)Marshal.SizeOf<MemStatus>() };
            GlobalMemoryStatusEx(ref mem);
            using var proc = Process.GetCurrentProcess();
            var where = string.Join(",", s_key.Split('|').Select(Csv));
            var time = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            Append("Perf.csv", FormattableString.Invariant(
                $"{s_session},{time},{where},{total / 1000:0.0},{n},{n * 1000.0 / total:0.0},{low:0.0},{total / n:0.00},{P(0.5):0.00},{P(0.95):0.00},{P(0.99):0.00},{sorted[n - 1]:0.0},{s_hitches},{s_modTicks * s_ms / n:0.000},{s_otherTicks * s_ms / n:0.000},{s_bytes / 1024.0 / n:0.0},{GC.CollectionCount(0) - s_gc0},{GC.CollectionCount(2) - s_gc2},{proc.PrivateMemorySize64 >> 20},{mem.AvailVirtual >> 20}") + Environment.NewLine,
                "session,time,kind,map,room,state,players,views,seconds,frames,fps,fps 1% low,avg ms,median ms,p95 ms,p99 ms,worst ms,hitches,split-screen mod ms,other mods ms,KB allocated per frame,GCs,full GCs,process MB,free address space MB");
            var sb = new StringBuilder();
            foreach (var c in s_costs.Where(c => c.Total * s_ms / n >= 0.002 || c.Max * s_ms >= 2).OrderByDescending(c => c.Total))
            {
                sb.AppendLine(FormattableString.Invariant(
                    $"{s_session},{time},{where},{Csv(c.Name)},{c.Total * s_ms / n:0.000},{c.Max * s_ms:0.00},{c.Total * s_ms / total * 100:0.0},{c.Bytes / 1024.0 / n:0.00}"));
            }
            Append("Perf-scripts.csv", sb.ToString(),
                "session,time,kind,map,room,state,players,views,script,ms per frame,worst call ms,% of frame,KB per frame");
        }
        s_frames.Clear();
        s_modTicks = s_otherTicks = s_bytes = 0;
        s_hitches = 0;
        s_gc0 = GC.CollectionCount(0);
        s_gc2 = GC.CollectionCount(2);
        foreach (var c in s_costs) c.Total = c.Max = c.Bytes = 0;
        s_last = Stopwatch.GetTimestamp(); // writing the files isn't part of the next frame
    }
}
