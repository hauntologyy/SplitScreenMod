using System.Numerics;
using System.Reflection;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.Rendering;

// Arkham Origins port: shrinks the game's own gadget wheel (Scaleform "GrandMaster" clip of RHudExtensionGadgets) and
// pulls it toward the bottom-left corner of the screen, because at 170% it covers a lot of P1's pane in split screen.
// P2 has its own wheel (SplitScreenHUD clones P1's HUD for P2); it is placed in the bottom-left of P2's pane at the same
// on-screen size as P1's, whatever scale the two HUD movies are drawn at.
//
// [options] gadget_wheel_scale = 0.6   (1.0 = leave the game's size alone; 0.5-0.7 suits split screen)
//           gadget_wheel_corner = true (also move the wheel toward the bottom-left corner, scaling its distance from it)
//           gadget_wheel_offset_x / _y = extra nudge in HUD stage units (1280x720; +x right, +y down) after the above
// The values the game sets (X=220.45 Y=521.05 scale=170%) are remembered from the first frame, so the change is relative.
[Script]
public sealed class SplitScreenGadgetWheel : Script
{
    private const float StageH = 720f; // the HUD stage is 1280x720 (X=220, Y=521 sits bottom-left at 170%)
    private static bool s_have;
    private static float s_x, s_y, s_xs, s_ys;
    private static int s_logs;
    private static long s_nextFind;
    private static readonly List<RHudExtensionGadgets> s_exts = new();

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

    private static bool Flag(string key, bool def)
    {
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            if (opts != null && opts.TryGetValue(key, out var v))
            {
                return Convert.ToBoolean(v);
            }
        }
        catch
        {
            // default
        }
        return def;
    }

    // Reflection lookups (GetMethods / GetProperty / GetField) allocate and scan every time and this script runs every frame, so
    // each (type, member) is resolved once and kept.
    private static readonly Dictionary<(Type, string, int), MethodInfo?> s_methods = new();
    private static readonly Dictionary<(Type, string), (PropertyInfo? P, FieldInfo? F)> s_members = new();

    private static (PropertyInfo? P, FieldInfo? F) Member(Type t, string name)
    {
        if (!s_members.TryGetValue((t, name), out var m))
        {
            m = (t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance), t.GetField(name, BindingFlags.Public | BindingFlags.Instance));
            s_members[(t, name)] = m;
        }
        return m;
    }

    private static object Call(object o, string method, params object[] args)
    {
        var t = o.GetType();
        if (!s_methods.TryGetValue((t, method, args.Length), out var mi))
        {
            mi = null;
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name == method && m.GetParameters().Length == args.Length)
                {
                    mi = m;
                    break;
                }
            }
            s_methods[(t, method, args.Length)] = mi;
        }
        return mi?.Invoke(o, args);
    }

    private static void Set(object o, string name, object value)
    {
        var (p, f) = Member(o.GetType(), name);
        if (p != null && p.CanWrite)
        {
            p.SetValue(o, Convert.ChangeType(value, p.PropertyType));
            return;
        }
        f?.SetValue(o, Convert.ChangeType(value, f.FieldType));
    }

    private static float GetF(object o, string name)
    {
        var (p, f) = Member(o.GetType(), name);
        var v = p?.GetValue(o) ?? f?.GetValue(o);
        return Convert.ToSingle(v);
    }

    // P2's wheel only changes on level loads / respawns, so look it up twice a second instead of enumerating every frame.
    private static long s_p2ExtAt;
    private static IntPtr s_p2ExtCached;

    private static IntPtr P2GadgetExtPtrCached()
    {
        var now = Environment.TickCount64;
        if (now >= s_p2ExtAt)
        {
            s_p2ExtAt = now + 500;
            s_p2ExtCached = P2GadgetExtPtr();
        }
        return s_p2ExtCached;
    }


    // Stage->pixel mapping of a HUD movie placed in a rectangle: uniform scale (show-all) and centring offsets.
    private static (float S, float Ox, float Oy) Fit(float w, float h, bool top)
    {
        var s = Math.Min(w / 1280f, h / StageH);
        return (s, (w - 1280f * s) / 2f, top ? 0f : (h - StageH * s) / 2f);
    }

    private static IntPtr P2GadgetExtPtr()
    {
        try
        {
            var engine = Game.GetEngine();
            if (engine.GamePlayers.Count < 2 || engine.GamePlayers[1]?.Actor is not RPlayerController pc || pc.HudMovieNew == null)
            {
                return IntPtr.Zero;
            }
            var arr = pc.HudMovieNew.GetType().GetProperty("GadgetSelects")?.GetValue(pc.HudMovieNew) as System.Collections.IEnumerable;
            if (arr != null)
            {
                foreach (var item in arr)
                {
                    if (item is RHudExtensionGadgets g && g.IsValid)
                    {
                        return g.Ptr;
                    }
                }
            }
        }
        catch
        {
            // no P2 wheel
        }
        return IntPtr.Zero;
    }

    private static void PaneRects(out Vector2 screen, out (float X, float Y, float W, float H) p1Pane, out (float X, float Y, float W, float H) p2Pane)
    {
        var vp = new Vector2();
        Game.GetGameViewportClient().GetViewportSize(out vp);
        screen = vp;
        var engine = Game.GetEngine();
        var a = engine.GamePlayers[0];
        var b = engine.GamePlayers[1];
        p1Pane = (a.Origin.X * vp.X, a.Origin.Y * vp.Y, a.Size.X * vp.X, a.Size.Y * vp.Y);
        p2Pane = (b.Origin.X * vp.X, b.Origin.Y * vp.Y, b.Size.X * vp.X, b.Size.Y * vp.Y);
    }

    public override void OnTick()
    {
        try
        {
            Apply();
        }
        catch (Exception e)
        {
            if (s_logs++ < ModLog.Cap(3))
            {
                ModLog.Write($"GadgetWheel: failed: {(e.InnerException ?? e).GetType().Name}: {(e.InnerException ?? e).Message}");
            }
        }

        base.OnTick();
    }

    private static void Apply()
    {
        if (!Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled)
        {
            s_exts.Clear();
            s_nextFind = 0;
            s_p2ExtAt = 0;
            s_p2ExtCached = IntPtr.Zero;
            return;
        }

        var scale = Opt("gadget_wheel_scale", 0.44f);
        if (!SplitScreenHudMode.CoOp)
        {
            // 2026-12-12: two players only; put every wheel back to the game's own place and size
            if (SplitScreenHudMode.Restoring && s_have)
            {
                foreach (var found in Game.FindObjects<RHudExtensionGadgets>())
                {
                    if (found.IsValid && Call(found, "GetGrandMaster") is { } rgm && Call(rgm, "GetDisplayInfo") is { } rdi)
                    {
                        Set(rdi, "X", s_x);
                        Set(rdi, "Y", s_y);
                        Set(rdi, "XScale", s_xs);
                        Set(rdi, "YScale", s_ys);
                        foreach (var h in new[] { "hasX", "hasY", "hasXScale", "hasYScale" })
                        {
                            Set(rdi, h, true);
                        }
                        Call(rgm, "SetDisplayInfo", rdi);
                    }
                }
            }
            return;
        }
        if (scale >= 0.999f)
        {
            return;
        }

        // FindObjects scans every object in the game, so do it once a second at most and reuse the result between frames.
        var now = Environment.TickCount64;
        if (now >= s_nextFind || s_exts.Count == 0)
        {
            s_nextFind = now + 1000;
            s_exts.Clear();
            foreach (var found in Game.FindObjects<RHudExtensionGadgets>())
            {
                if (found.IsValid)
                {
                    s_exts.Add(found);
                }
            }
        }

        var p2Ext = P2GadgetExtPtrCached();

        foreach (var ext in s_exts)
        {
            if (!ext.IsValid)
            {
                continue;
            }
            var isP2 = p2Ext != IntPtr.Zero && ext.Ptr == p2Ext;

            var gm = Call(ext, "GetGrandMaster");
            if (gm == null)
            {
                continue;
            }

            var di = Call(gm, "GetDisplayInfo");
            if (di == null)
            {
                continue;
            }

            var cx = GetF(di, "X");
            var cy = GetF(di, "Y");
            var cxs = GetF(di, "XScale");
            var cys = GetF(di, "YScale");
            var f = scale;

            if (!s_have)
            {
                s_x = cx; s_y = cy; s_xs = cxs; s_ys = cys;
                s_have = true;
                ModLog.Write($"GadgetWheel: game wheel at X={cx} Y={cy} scale={cxs}/{cys}; applying scale {scale}");
            }

            // 2026-12-13: the move tool's "wheel" line for this player (F9 in co-op): size first, nudge after the clamps below
            var nudge = SplitScreenHudLayout.CoopWheel(isP2 ? 1 : 0);
            f *= nudge.S;
            var nx = s_x;
            var ny = s_y;
            if (Flag("gadget_wheel_corner", true))
            {
                nx = s_x * f;
                ny = StageH - (StageH - s_y) * f;
            }

            nx += Opt("gadget_wheel_offset_x", -10f);
            ny += Opt("gadget_wheel_offset_y", 41f);

            // Keep the wheel the size and place it has on a full 16:9 screen, whatever rectangle the movie is drawn in:
            // work out where it would sit on screen, then convert that to this movie's stage units.
            {
                PaneRects(out var screen, out var pane1, out var pane2);
                var reference = Fit(screen.X, screen.Y, false);
                var pushed = isP2 || Flag("hud_viewport_p1", true);
                (float X, float Y, float W, float H) full = (0f, 0f, screen.X, screen.Y);
                var rect = isP2 ? pane2 : (pushed ? pane1 : full);
                var m = Fit(rect.W, rect.H, pushed && SplitScreenHUD.TopAligned);
                var relX = reference.S * nx + reference.Ox;
                var relY = reference.S * ny + reference.Oy;
                nx = (relX - m.Ox) / m.S;
                ny = (relY - m.Oy) / m.S;
                f = scale * nudge.S * reference.S / m.S;
                // Nothing is drawn below the 1280x720 stage (a wheel placed at y~1280 stayed invisible when the dpad was pressed),
                // so keep it fully inside: the wheel is ~240 stage units tall at this size, centre at least that far above the bottom.
                // Keep the whole wheel on screen at the left: its left edge sits ~305 stage units left of the origin at 204% (measured from screenshots).
                var minX = 55f + 305f * (s_xs * f / 204f);
                nx = minX;
                var maxY = StageH - 245f * (s_xs * f / 204f);
                if (ny > maxY)
                {
                    ny = maxY;
                }
                nx += nudge.X;
                ny += nudge.Y;
                if (s_logs++ < ModLog.Cap(6))
                {
                    ModLog.Write($"GadgetWheel: P{(isP2 ? 2 : 1)} wheel -> stage ({nx:0.0},{ny:0.0}) scale {s_xs * f:0.0}% (pane {rect.W:0}x{rect.H:0}, fit {m.S:0.00}, offset {m.Ox:0},{m.Oy:0}, top-aligned {SplitScreenHUD.TopAligned})");
                }
            }

            var already = Math.Abs(cxs - s_xs * f) < 0.05f && Math.Abs(cx - nx) < 0.05f && Math.Abs(cy - ny) < 0.05f;
            if (already)
            {
                continue;
            }

            Set(di, "X", nx);
            Set(di, "Y", ny);
            Set(di, "XScale", s_xs * f);
            Set(di, "YScale", s_ys * f);
            foreach (var h in new[] { "hasX", "hasY", "hasXScale", "hasYScale" })
            {
                Set(di, h, true);
            }
            Call(gm, "SetDisplayInfo", di);
        }
    }
}
