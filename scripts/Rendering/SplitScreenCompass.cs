using System.Reflection;
using BmSDK;
using BmSDK.BmGame;

namespace Etkramer.SplitScreen.Rendering;

// Arkham Origins port: raises the compass of both players' HUDs (P1's own and P2's clone) to the upper box of the pane.
// The compass is part of the Targets HUD extension; its movie clip is looked up by name on the extension's root clip and
// every name tried / found is written to the log once, so a wrong guess shows up as "compass clip not found".
// Both players get the same shift, so the two compasses always match. The shift is in HUD stage units (1280x720), so it
// scales with the pane. Hidden option: compass_offset_y (default -195; more negative = higher).
[Script]
public sealed class SplitScreenCompass : Script
{
    private static readonly string[] Names =
    {
        "Compass", "compass",
    };

    private static readonly Dictionary<IntPtr, (string Name, float Y)> s_orig = new();
    private static readonly HashSet<IntPtr> s_logged = new();
    private static readonly List<RHudExtensionTargets> s_exts = new();
    private static long s_nextFind;
    private static long s_nextRun;

    private static float Opt(string key, float def)
    {
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            if (opts != null && opts.TryGetValue(key, out var v))
            {
                return Convert.ToSingle(v, System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        catch
        {
            // default
        }
        return def;
    }

    private static object Call(object o, string method, params object[] args)
    {
        foreach (var m in o.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (m.Name != method || m.GetParameters().Length != args.Length)
            {
                continue;
            }
            var ps = m.GetParameters();
            var conv = new object[args.Length];
            for (var i = 0; i < args.Length; i++)
            {
                conv[i] = args[i] is string s && ps[i].ParameterType.Name == "FString" ? Activator.CreateInstance(ps[i].ParameterType, s) : args[i];
            }
            return m.Invoke(o, conv);
        }
        return null;
    }

    private static object Get(object o, string name)
    {
        try
        {
            return o?.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(o)
                   ?? o?.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(o);
        }
        catch
        {
            return null;
        }
    }

    private static void Set(object o, string name, object value)
    {
        var t = o.GetType();
        var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        if (p != null && p.CanWrite)
        {
            p.SetValue(o, Convert.ChangeType(value, p.PropertyType));
            return;
        }
        t.GetField(name, BindingFlags.Public | BindingFlags.Instance)?.SetValue(o, Convert.ChangeType(value, t.GetField(name).FieldType));
    }

    // GFxObject.GetObject takes (FString path, Class type) in this SDK, so look the child up with whichever overload exists.
    private static object Child(object o, string name)
    {
        foreach (var method in new[] { "GetObject", "Get", "ActionScriptObject" })
        {
            foreach (var m in o.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                var ps = m.GetParameters();
                if (m.Name != method || ps.Length < 1 || ps.Length > 2 || ps[0].ParameterType.Name != "FString")
                {
                    continue;
                }
                try
                {
                    var args = new object[ps.Length];
                    args[0] = Activator.CreateInstance(ps[0].ParameterType, name);
                    var r = m.Invoke(o, args);
                    if (r != null && r.GetType().Name.StartsWith("GFx", StringComparison.Ordinal))
                    {
                        return r;
                    }
                }
                catch
                {
                    // try the next overload
                }
            }
        }
        return null;
    }

    // The Targets movie's own symbol names (read from the game's SWF) are Contents -> Compass (with BarMaster inside).
    private static object FindClip(RHudExtensionTargets ext, object root, out string found)
    {
        found = null;
        var bases = new List<(string, object)>();
        try
        {
            var c = Call(ext, "GetContents");
            if (c != null)
            {
                bases.Add(("GetContents()", c));
            }
        }
        catch
        {
            // not available
        }
        try
        {
            var c = Child(root, "Contents");
            if (c != null)
            {
                bases.Add(("root.Contents", c));
            }
        }
        catch
        {
            // not available
        }
        bases.Add(("root", root));

        foreach (var (label, bas) in bases)
        {
            foreach (var name in Names)
            {
                try
                {
                    var c = Child(bas, name);
                    if (c != null)
                    {
                        found = $"{label}.{name}";
                        return c;
                    }
                }
                catch
                {
                    // try the next name
                }
            }
        }
        return null;
    }

    public override void OnTick()
    {
        // 2026-12-12: the compass is now placed by SplitScreenHudLayout (piece "compass", HUD keys), starting from
        // compass_offset_y; this script no longer moves it.
        return;
#pragma warning disable CS0162
        try
        {
            var now = Environment.TickCount64;
            if (now >= s_nextRun && SplitScreenHudMode.CoOp)
            {
                s_nextRun = now + 250;
                Apply(now);
            }
        }
        catch (Exception e)
        {
            if (s_logged.Add(IntPtr.Zero))
            {
                ModLog.Write($"Compass: failed: {(e.InnerException ?? e).GetType().Name}: {(e.InnerException ?? e).Message}");
            }
        }

        base.OnTick();
    }

    private static void Apply(long now)
    {
        if (!Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled)
        {
            s_exts.Clear();
            s_nextFind = 0;
            return;
        }

        if (now >= s_nextFind || s_exts.Count == 0)
        {
            s_nextFind = now + 1000;
            s_exts.Clear();
            foreach (var e in Game.FindObjects<RHudExtensionTargets>())
            {
                if (e.IsValid)
                {
                    s_exts.Add(e);
                }
            }
        }

        var dy = Opt("compass_offset_y", -195f);
        foreach (var ext in s_exts)
        {
            if (!ext.IsValid)
            {
                continue;
            }
            var root = Get(ext, "LocalRootCached");
            if (root == null)
            {
                continue;
            }

            var clip = FindClip(ext, root, out var name);
            if (clip == null)
            {
                if (s_logged.Add(ext.Ptr))
                {
                    ModLog.Write($"Compass: clip not found on Targets extension (side {Get(ext, "PlayerSideIndex")}); tried GetContents()/root.Contents/root x {string.Join(", ", Names)}");
                }
                continue;
            }

            var di = Call(clip, "GetDisplayInfo");
            if (di == null)
            {
                continue;
            }
            var y = Convert.ToSingle(Get(di, "Y"));
            if (!s_orig.TryGetValue(ext.Ptr, out var o))
            {
                o = (name, y);
                s_orig[ext.Ptr] = o;
                ModLog.Write($"Compass: side {Get(ext, "PlayerSideIndex")} clip '{name}' at X={Get(di, "X")} Y={y}; shifting by {dy}");
            }

            var target = o.Y + dy;
            if (Math.Abs(y - target) < 0.05f)
            {
                continue;
            }
            Set(di, "Y", target);
            Set(di, "hasY", true);
            Call(clip, "SetDisplayInfo", di);
        }
    }
}
