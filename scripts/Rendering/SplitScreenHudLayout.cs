// In-game HUD placement, ported from the City mod's bank-HUD keys (2026-12-11). While a placeable HUD piece is on
// screen, keys the game leaves unbound move it, per player, and the result is saved in hud_layout.txt beside mod.toml:
//   F9 = next piece (only those on screen now)   ; = switch player (P1 / P2) (not F10: BmSDK's menu key)
//   ,  /  = left / right     [  '  = up / down     numpad +  numpad - = bigger / smaller
//   F6 = next saved position from hud_presets.txt ("<preset> <piece> <player> <x> <y> <scale>"; F5 is quick save, F8 post-fx)
//   , / move left/right one screen pixel per press;  every move is one screen pixel per press; numpad * = fine size steps (0.02) or normal (0.05)     - = put this piece back where the game had it
// Pieces so far: "boss" = the boss health bar (the HUD's BossHudMovie; only P1's HUD has one in co-op: neither
// player could see all of it on 2026-12-11); "health" = the player's health bar only (the clip HealthAndXPMaster.Health of the
// health HUD: the combo counter and bonus text beside it stay put; it moves and sizes about its own corner). P2's health bar
// is mirrored (option p2_health_flip, default true). More can be added to Pieces below.
// Offsets are HUD stage units (1280x720, + = right / down); size shrinks/grows about the top centre of the stage.
// Each change is logged ("HudLayout: ..."). The debug command "hud_layout" reports every piece; "hud_layout <piece>
// <player 1-4> <x> <y> <scale>" sets one. mod.toml hud_layout_keys = false turns the keys off (the saved layout still
// applies).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using BmSDK;
using BmSDK.BmGame;

namespace Etkramer.SplitScreen.Rendering;

[Script]
public sealed class SplitScreenHudLayout : Script
{
    private sealed class Place
    {
        public float X, Y, S = 1f;
    }

    // name -> how to find that piece's HUD extension on a player's HUD movie
    // Found among the live HUD extensions (RHudExtension) by the player's controller (RPC). 2026-12-11: the HUD's
    // BossHudMovie field was empty during the Titan fight, so the boss bar is found by class instead
    // (RHudExtensionBossHud, MHudExtensionBane / Deathstroke / Firefly).
    // Child: path of the clip to move under the extension's root ("" = the root itself). Child pieces move and size about
    // their own corner; root pieces size about the top centre of the stage.
    private static readonly (string Name, string Label, Func<RHudExtension, bool> Is, string Child)[] Pieces =
    {
        ("boss", "boss health bar", e => e is RHudExtensionBossHud || e.GetType().Name is "MHudExtensionBane" or "MHudExtensionDeathstroke" or "MHudExtensionFirefly", ""),
        ("health", "health bar", e => e is RHudExtensionHealth, "HealthAndXPMaster.Health"),
        // 2026-12-11 (user: the combo meter is not shown in split screen): placed like the others; until moved it sits
        // where SplitScreenHealthHud used to put it (combo_offset_x 890 / combo_offset_y 45 from the game's spot).
        ("combo", "combo meter", e => e is RHudExtensionHealth, "HealthAndXPMaster.Combo"),
        // the "LEVEL UP" prompt: clip "levelUpPrompt" in the health module's Flash file (found 2026-12-12 by unpacking
        // BmGame.upk; names are case-sensitive). WallClimb is the XP bonus banner. Whole-path alternatives after ";",
        // one-name alternatives after "|"; the one found is logged.
        ("levelup", "level up prompt", e => e is RHudExtensionHealth,
            "levelUpPrompt;HealthAndXPMaster.levelUpPrompt;HealthAndXPMaster.Health.levelUpPrompt;HealthAndXPMaster.XPBar.levelUpPrompt;levelup;HealthAndXPMaster.levelup"),
        // the compass: Targets module, clip Contents.Compass (as SplitScreenCompass found it; the AlertMovie "Compass" is
        // the audio surveillance one). Starts at compass_offset_y (default -195), where SplitScreenCompass used to put it.
        ("compass", "compass", e => e is RHudExtensionTargets, "Contents.Compass"),
        // the location banner shown on entering an area or spawning: RoomName module (RHudExtensionRoomName), clip
        // "mRoomName" (with RoomText / InfoText) per its Flash file (unpacked 2026-12-12); alternatives after ";".
        ("room", "location name", e => e is RHudExtensionRoomName, "mRoomName;RoomName;RoomText"),
        // 2026-12-12 (user: move the gadget wheels for each player): the wheel's "GrandMaster" clip, as the game hands it out
        // (RHudExtensionGadgets.GetGrandMaster, the call SplitScreenGadgetWheel uses). Multiplayer only: in co-op
        // SplitScreenGadgetWheel places the wheels (gadget_wheel_* options) and the two would fight.
        ("wheel", "gadget wheel", e => e is RHudExtensionGadgets, "@GetGrandMaster"),
        // 2026-12-12 (user: move the gadget name text on its own, as a second option to the whole wheel): every gadget slot
        // (Gadget_1..14 in the wheel's GadgetSelectV2F movie) has its own "GadgetName" label; all of them get the same offset,
        // added on top of wherever the wheel's own code puts them (it animates slots), see GadgetNames(). Multiplayer only.
        ("gadgetname", "gadget name", e => e is RHudExtensionGadgets, "@GetGrandMaster"), // placed by GadgetNames() (see there)
        // 2026-12-17 (user: move tools for each CRITICAL STRIKE): the critical strike text, clip "CriticalStrike" inside
        // HealthAndXPMaster (found in the health module's Flash strings: placed beside levelup, Health, Combo, XPbonus,
        // WallClimb). Moves and sizes about its own corner like the other child pieces.
        ("critical", "critical strike", e => e is RHudExtensionHealth, "HealthAndXPMaster.CriticalStrike"),
    };

    // Pieces the movement keys work on. The others keep their saved places but are not picked by F9.
    // 2026-12-12 (user): the gadget wheel and, as a second option (F9), its gadget name labels (before: { "combo" },
    // earlier { "health", "levelup", "compass" })
    private static readonly HashSet<string> s_editable = new() { "compass", "wheel", "gadgetname" }; // 2026-12-13 (user): the compass, the gadget wheel and the gadget name text + box, for 2 players (to copy the spots to the City mod); before: only P3's gadget name text
    // 2026-12-12 (user: "lock the move tool to move only p3's text box"): the keys only edit this player (index; -1 = any)
    private const int LockedPlayer = -1; // 2026-12-13: any player again (was 2 = P3 only)
    private static bool Editable(int k) => (Four ? s_editable4 : s_editable).Contains(Pieces[k].Name); // 2026-12-13: wheel and gadget name in co-op too
    // 4 players (user 2026-12-17): health bars, gadget wheels, LEVEL UP and critical strike placed (built in / saved).
    // The tool now locks P1 with P3 (left panes) and P2 with P4 (right panes); ; switches side.
    //  - "critical": the critical strike text, up / down only.
    //  - "combo": the combo meter, every key (sideways, up / down, size, reset).
    private static readonly HashSet<string> s_editable4 = new() { "critical", "combo" };
    private static readonly int[] s_topPlayers = { 0, 1 };
    private static int s_critSide; // 0 = left (P1 + P3), 1 = right (P2 + P4)
    private static int[] CritPair => s_critSide == 0 ? new[] { 0, 2 } : new[] { 1, 3 };
    // Locked pieces: P1's placement drives every player. Compass: same height and size, sideways mirrored (moving one way
    // pulls both apart or together). Level up (user 2026-12-12): both together, up/down and size only - sideways keys do
    // nothing; P2 keeps its mirrored spot plus its saved sideways fix ("levelup 2" in hud_layout.txt).
    private static bool Locked(string piece) => piece is "compass" or "levelup" or "room";
    private static bool NoSideways(string piece) => false; // 2026-12-12: level up moves sideways again (mirrored, like the compass)
    // 2026-12-12 (user: allow switching P1 / P2 again for both): P2's level up and compass = mirror of P1's + P2's own
    // saved fix. With ; on P1 the keys move both up/down and size, sideways only P1; on P2 they move P2 only.
    private static bool P2Only(string piece) => piece is "levelup" or "compass" or "room";
    private static bool MirrorX(string piece) => piece is "levelup" or "compass";
    private static readonly HashSet<string> s_clipFoundLogged = new();

    private static bool FlipP2Health
    {
        get
        {
            try
            {
                return !SplitScreen.Instance.Options.TryGetValue("p2_health_flip", out var v) || Convert.ToBoolean(v);
            }
            catch
            {
                return true;
            }
        }
    }

    private static string? s_comboMirrorLog;
    private static bool MirrorCombo => OptB("p2_combo_mirror", true);
    // The flipped health bar is for the right-hand small pane: P3 with 3 players; P2 and P4 with 4 (2026-12-17).
    private static bool FlipP3Health => OptB("multiplayer_p3_health_flip", true);
    private static bool RightPane(int i) => SplitScreenHudMode.FourPlayer ? i is 1 or 3 : i == 2;
    // 3 players: P3's whole HUD (health bar, combo meter, level up, compass) mirrors P2's (user 2026-12-12)
    private static bool MirrorP3 => !SplitScreenHudMode.FourPlayer && OptB("multiplayer_p3_mirror", true);
    private static bool FlipP2Combo => OptB("p2_combo_flip", false);

    private static bool OptB(string key, bool def)
    {
        try
        {
            return SplitScreen.Instance.Options.TryGetValue(key, out var v) ? Convert.ToBoolean(v) : def;
        }
        catch
        {
            return def;
        }
    }

    // The clip a piece moves: the extension's root, or a child under it (walked one name at a time).
    private static object? Clip(int piece, RHudExtension ext)
    {
        foreach (var alt in Pieces[piece].Child.Split(';'))
        {
            if (ClipAt(piece, ext, alt) is { } o)
            {
                return o;
            }
        }
        if (Pieces[piece].Child.Contains(';') && s_clipFoundLogged.Add($"missing:{Pieces[piece].Name}:{ext.GetType().Name}"))
        {
            Log($"{Pieces[piece].Label}: none of {Pieces[piece].Child.Replace(";", ", ")} found under {ext.GetType().Name} '{ext.ExtensionName}'");
        }
        return null;
    }

    private static object? ClipAt(int piece, RHudExtension ext, string child)
    {
        if (child.StartsWith('@'))
        {
            // a clip the extension hands out through one of its own functions (e.g. "@GetGrandMaster")
            // "@Func.Child.Path": the function's clip, then children under it
            try
            {
                var parts = child[1..].Split('.', 2);
                var got = Call(ext, parts[0]);
                return parts.Length > 1 ? Child(got as BmSDK.GFxUI.GFxObject, parts[1]) : got;
            }
            catch
            {
                return null;
            }
        }
        var o = Top(ext);
        var path = "";
        foreach (var seg in child.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (o is not BmSDK.GFxUI.GFxObject g)
            {
                return null;
            }
            object? next = null;
            foreach (var n in seg.Split('|'))
            {
                try
                {
                    next = g.GetObject(N(n), null);
                }
                catch
                {
                    next = null;
                }
                if (next != null)
                {
                    path += (path.Length > 0 ? "." : "") + n;
                    break;
                }
            }
            if (next == null)
            {
                return null;
            }
            o = next;
        }
        if ((Pieces[piece].Child.Contains('|') || Pieces[piece].Child.Contains(';')) && s_clipFoundLogged.Add($"{Pieces[piece].Name}:{ext.GetType().Name}"))
        {
            string text;
            try
            {
                text = (o as BmSDK.GFxUI.GFxObject)?.GetObject(N("Title"), null)?.GetObject(N("Label"), null)?.GetString(N("text")).TakeText() ?? "(no Title.Label)";
            }
            catch
            {
                text = "(not readable)";
            }
            Log($"{Pieces[piece].Label}: found as {path} under {ext.GetType().Name} '{ext.ExtensionName}', text \"{text}\"");
        }
        return o;
    }

    private static readonly Dictionary<string, float> s_width = new();

    // ---- gadget name labels (piece "gadgetname") ----------------------------------------------------------------------
    // The labels sit inside the wheel's slots: <GrandMaster>[.<holder>].Gadget_<n>.GadgetName. The holder clip isn't known
    // (the Flash file names "GadgetSelect_GrandMASTER"), so these are tried in order and the first that finds Gadget_1 is
    // used and logged. Every label keeps its own base spot (where the game last put it); the player's offset is added on top,
    // and a label the game moves (a slot animating to a new state) gets a new base, logged per slot.
    // 2026-12-12 run: none of the first guesses held Gadget_1. The Flash file also names GadgetSetPC / GadgetSet1 / GadgetSet2
    // (likely the PC and pad sets of slots) and the D-pad clips, so those are tried too, alone and under the other holders.
    private static readonly string[] s_holderTops = { "", "Load", "GadgetSelect_GrandMASTER", "GadgetSelect_GrandMaster", "GrandMASTER", "Contents" };
    private static readonly string[] s_holderSets = { "", "GadgetSetPC", "GadgetSet1", "GadgetSet2", "GadgetSelect_mXBox_DPad", "GadgetSelect_mPS3_DPad", "Gadgets", "Wheel", "Master" };
    private static IEnumerable<string> NameHolders()
    {
        foreach (var top in s_holderTops)
        {
            foreach (var set in s_holderSets)
            {
                yield return string.Join(".", new[] { top, set }.Where(x => x.Length > 0));
            }
        }
    }
    private static readonly string[] s_nameHolders = NameHolders().Distinct().ToArray();
    private const int GadgetSlots = 14;
    private static readonly Dictionary<IntPtr, List<string>> s_nameHolder = new(); // per wheel: every holder with labels (empty = none)

    // Names seen in the wheel's Flash file; the probe walks them three levels deep under the wheel and logs every one that
    // exists, so a miss still shows the real tree.
    private static readonly string[] s_probeNames =
    {
        "Load", "GadgetSelect_GrandMASTER", "GadgetSelect_GrandMaster", "GrandMASTER", "GrandMaster", "ModuleMaster", "GadgetSelect",
        "GadgetSetPC", "GadgetSet1", "GadgetSet2", "GadgetSelect_mXBox_DPad", "GadgetSelect_mPS3_DPad", "Gadget", "Gadget_0", "Gadget_1",
        "Gadget_2", "GadgetName", "NameText", "Highlight", "gadget_bg", "gadget_movie", "gadgetmovie", "the_gadget", "Contents", "Icons",
        "Cooldown", "Outro", "Wheel", "DPad", "Master",
    };

    private static void Probe(BmSDK.GFxUI.GFxObject g, string path, int depth, List<string> found)
    {
        if (depth > 3 || found.Count > 60)
        {
            return;
        }
        foreach (var n in s_probeNames)
        {
            var c = Child(g, n);
            if (c == null)
            {
                continue;
            }
            var p = path.Length > 0 ? path + "." + n : n;
            found.Add(p);
            Probe(c, p, depth + 1, found);
        }
    }
    private static readonly Dictionary<(IntPtr, int), (float BX, float BY, float BXS, float BYS, float LX, float LY, float LXS, float LYS)> s_nameBase = new();
    private static int s_nameLogs;

    private static void NameLog(string msg)
    {
        if (s_nameLogs++ < ModLog.Cap(400))
        {
            Log("gadget names: " + msg);
        }
    }

    private static BmSDK.GFxUI.GFxObject? Child(BmSDK.GFxUI.GFxObject? g, string path)
    {
        foreach (var seg in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (g == null)
            {
                return null;
            }
            try
            {
                g = g.GetObject(N(seg), null);
            }
            catch
            {
                return null;
            }
        }
        return g;
    }

    // 2026-12-12 run: "GadgetName" under the wheel gave garbage display info (X -2E-26, scale 6E-39) and moving it did
    // nothing, so it is probably not a clip (an ActionScript variable of the wheel's class). These candidates are checked
    // once per wheel and logged (_target, _name, _x/_y, text); the first with a real _target is moved with _x/_y/_xscale/
    // _yscale, keeping the game's own spot as the base (a new base, logged, if the game moves it).
    // 2026-12-13 probe run: the wheel is GrandMaster.SetMaster with GadgetSet1 / GadgetSet2 / GadgetSetPC (the icons),
    // Dpad_anim, IntroFlash and TitleGraphics (x 182.8, y -103.5, above the icons): the gadget name title.
    private static readonly string[] s_nameCandidates =
        { "SetMaster.TitleGraphics", "NameText", "GadgetName.NameText", "GadgetName", "Load.NameText", "Load.GadgetName", "Load.GadgetName.NameText", "Gadget.GadgetName", "Gadget.NameText" };
    private static readonly Dictionary<IntPtr, string?> s_namePath = new();

    // 2026-12-26 (leak + speed): every new FString is memory the game never gives back, so each member name is made once and kept.
    private static FString N(string name) => GameText.Of(name);

    private static string Str(BmSDK.GFxUI.GFxObject g, string m)
    {
        try { return g.GetString(N(m)).TakeText() ?? ""; } catch { return "?"; }
    }

    private static float Num(BmSDK.GFxUI.GFxObject g, string m)
    {
        try { return g.GetFloat(N(m)); } catch { return float.NaN; }
    }

    // 2026-12-13 run: "GadgetName" is a function of the wheel, not a clip. DEV probe: every identifier in the wheel's Flash
    // file (gadget_probe_names.txt beside mod.toml, from GadgetSelectV2F) is tried as a child name under the wheel, three
    // levels deep; every one that is a real display object (has a _target) is logged with its place and text. The first
    // one whose text changes with the gadget is the name box; until it's known, a text field holding letters is picked.
    // 2026-12-13 (user: "go through and check names"): the all-at-once probe crashed the game on load: GetObject on some
    // member (not a clip) is an access violation nothing can catch. Now, a few dozen names per frame, for the locked
    // player only:
    //  1. the member is read as text first (safe: a function reads "[type Function]"); only one that reads like a clip
    //     path ("_level0....") or an object is opened with GetObject;
    //  2. the name is written to gadget_probe_current.txt before it is opened and the file removed after. If the game
    //     crashes, the file is still there next start and that name goes into gadget_probe_skip.txt, never tried again;
    //  3. every display object found (it has a _target) is logged with its place and text, and searched three deep.
    // The pick: a text field with "Name"/"Text" in its name holding letters; else nothing (read the log).
    private sealed class ProbeState
    {
        public string[] Names = Array.Empty<string>();
        public readonly List<(string Path, int Depth)> Queue = new() { ("", 0) };
        public int Q, N, Found;
        public string? Pick;
        public bool Done;
    }
    private static readonly Dictionary<IntPtr, ProbeState> s_probes = new();
    private static readonly HashSet<string> s_probedTargets = new();
    private static HashSet<string>? s_probeSkip;

    private static string ModFile(string name) =>
        FilePath == null ? "" : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(FilePath)!, name);

    private static HashSet<string> ProbeSkip()
    {
        if (s_probeSkip != null)
        {
            return s_probeSkip;
        }
        s_probeSkip = new HashSet<string>();
        try
        {
            var skip = ModFile("gadget_probe_skip.txt");
            var cur = ModFile("gadget_probe_current.txt");
            if (System.IO.File.Exists(cur))
            {
                var bad = System.IO.File.ReadAllText(cur).Trim();
                if (bad.Length > 0)
                {
                    System.IO.File.AppendAllLines(skip, new[] { bad });
                    NameLog($"probe: the last run crashed opening '{bad}'; it is skipped from now on (gadget_probe_skip.txt)");
                }
                System.IO.File.Delete(cur);
            }
            if (System.IO.File.Exists(skip))
            {
                foreach (var l in System.IO.File.ReadAllLines(skip))
                {
                    if (l.Trim().Length > 0) s_probeSkip.Add(l.Trim());
                }
            }
        }
        catch
        {
        }
        return s_probeSkip;
    }

    // One slice of the probe; returns true when finished (state.Pick holds the path, or null).
    private static bool ProbeStep(BmSDK.GFxUI.GFxObject gm, IntPtr wheel, int i)
    {
        if (!s_probes.TryGetValue(wheel, out var st))
        {
            st = new ProbeState();
            try
            {
                var file = ModFile("gadget_probe_names.txt");
                st.Names = System.IO.File.Exists(file) ? System.IO.File.ReadAllLines(file).Where(l => l.Trim().Length > 0).ToArray() : Array.Empty<string>();
            }
            catch
            {
            }
            s_probes[wheel] = st;
            NameLog($"P{i + 1} probe: checking {st.Names.Length} names under the wheel, a few per frame");
        }
        if (st.Done)
        {
            return true;
        }
        var skip = ProbeSkip();
        var cur = ModFile("gadget_probe_current.txt");
        for (var budget = 0; budget < 40; budget++)
        {
            if (st.Q >= st.Queue.Count || st.Found >= 150)
            {
                st.Done = true;
                NameLog($"P{i + 1} probe: done, {st.Found} display objects; picked {st.Pick ?? "nothing"}");
                return true;
            }
            var (ppath, depth) = st.Queue[st.Q];
            if (st.N >= st.Names.Length || depth >= 3)
            {
                st.Q++;
                st.N = 0;
                continue;
            }
            var n = st.Names[st.N++];
            var cp = ppath.Length > 0 ? ppath + "." + n : n;
            if (skip.Contains(cp))
            {
                continue;
            }
            var parent = ppath.Length > 0 ? Child(gm, ppath) : gm;
            if (parent == null)
            {
                st.Q++;
                st.N = 0;
                continue;
            }
            var asText = Str(parent, n);
            if (!(asText.StartsWith("_level") || asText.StartsWith("/") || asText == "[object Object]"))
            {
                continue; // undefined, a function, a number or a string: not opened
            }
            BmSDK.GFxUI.GFxObject? c;
            try
            {
                System.IO.File.WriteAllText(cur, cp);
                try { c = parent.GetObject(N(n), null); } catch { c = null; }
                System.IO.File.Delete(cur);
            }
            catch
            {
                c = null;
            }
            if (c == null)
            {
                continue;
            }
            var target = Str(c, "_target");
            if (target.Length == 0 || target == "?" || target == "undefined" || !s_probedTargets.Add($"{i}:{target}"))
            {
                continue;
            }
            st.Found++;
            var text = Str(c, "text");
            NameLog($"P{i + 1} probe: {cp} (\"{asText}\") _target \"{target}\" _x {Num(c, "_x"):0.0} _y {Num(c, "_y"):0.0} _xscale {Num(c, "_xscale"):0} _visible {Str(c, "_visible")} text \"{text}\"");
            if (st.Pick == null && text.Length > 1 && text != "undefined" && text.Any(char.IsLetter)
                && (n.Contains("Name", StringComparison.OrdinalIgnoreCase) || n.Contains("Text", StringComparison.OrdinalIgnoreCase)))
            {
                st.Pick = cp;
            }
            st.Queue.Add((cp, depth + 1));
        }
        return false;
    }
    // 2026-12-26 (speed): the labels used to be looked up and read in full 5 times a second, about 300 game calls and 100 new
    // game objects per player each time. Now each label's clip is kept, and one GetDisplayInfo per label shows whether the game
    // moved it; only a label that changed goes through the full read and move below. Everything is looked up again every 10 s,
    // and whenever the wheel's clip, its HUD movie or the player's placement changes.
    private sealed class LabelCache
    {
        public IntPtr Gm, Movie;
        public long Until;
        public float X, Y, S;
        public readonly Dictionary<int, (BmSDK.GFxUI.GFxObject Clip, float X, float Y, float XS, float YS)> Clips = new();
    }

    private static readonly Dictionary<IntPtr, LabelCache> s_labels = new();
    private static readonly HashSet<IntPtr> s_namesMoved = new(); // wheels whose labels were ever placed away from the game's spot
    private static bool s_labelCacheOffLogged;

    private static bool Near(float a, float b) => Math.Abs(a - b) <= 0.05f; // false for NaN

    // True when the label is still exactly where it was last left.
    private static bool LabelUnchanged(LabelCache cache, int slot)
    {
        if (!cache.Clips.TryGetValue(slot, out var c))
        {
            return false;
        }
        if (c.Clip.IsValid)
        {
            var di = c.Clip.GetDisplayInfo();
            if (Near(di.X, c.X) && Near(di.Y, c.Y) && Near(di.XScale, c.XS) && Near(di.YScale, c.YS))
            {
                return true;
            }
        }
        cache.Clips.Remove(slot);
        return false;
    }

    // Keeps a label's clip for the quick check, only when its display info agrees with the _x / _y / scales just read.
    private static void RememberLabel(LabelCache cache, int slot, BmSDK.GFxUI.GFxObject clip, float x, float y, float xs, float ys)
    {
        var di = clip.GetDisplayInfo();
        if (Near(di.X, x) && Near(di.Y, y) && Near(di.XScale, xs) && Near(di.YScale, ys))
        {
            cache.Clips[slot] = (clip, di.X, di.Y, di.XScale, di.YScale);
        }
        else if (!s_labelCacheOffLogged)
        {
            s_labelCacheOffLogged = true;
            NameLog($"label {slot}: display info {di.X:0.00},{di.Y:0.00} {di.XScale:0.0}/{di.YScale:0.0} differs from {x:0.00},{y:0.00} {xs:0.0}/{ys:0.0}; read in full each time");
        }
    }

    private static void GadgetNames(int k, int i, long now, bool restore)
    {
        if (Find(k, i) is not RHudExtensionGadgets ext)
        {
            return;
        }
        var wheel = ext.Ptr;
        var at = restore ? new Place { X = 0f, Y = 0f, S = 1f } : At("gadgetname", i);
        if (at.X == 0f && at.Y == 0f && at.S == 1f && !s_namesMoved.Contains(wheel) && !OptB("gadget_name_probe", false))
        {
            s_seenAt["gadgetname"] = now;
            return; // the game's own spot, and never moved from it: nothing to place
        }
        s_namesMoved.Add(wheel);
        if (ext.GetGrandMaster() is not { } gm)
        {
            return;
        }
        var movie = ext.HostMovie?.Ptr ?? IntPtr.Zero;
        if (!s_labels.TryGetValue(wheel, out var cache))
        {
            s_labels[wheel] = cache = new LabelCache();
        }
        if (cache.Gm != gm.Ptr || cache.Movie != movie || now >= cache.Until || cache.X != at.X || cache.Y != at.Y || cache.S != at.S)
        {
            cache.Clips.Clear();
            cache.Gm = gm.Ptr;
            cache.Movie = movie;
            cache.Until = now + 10000;
            (cache.X, cache.Y, cache.S) = (at.X, at.Y, at.S);
        }
        if (!s_namePath.TryGetValue(wheel, out var path))
        {
            path = null;
            if (!s_probes.ContainsKey(wheel))
            NameLog($"P{i + 1}: wheel _target \"{Str(gm, "_target")}\", GadgetName as text \"{Str(gm, "GadgetName")}\"");
            foreach (var c in s_probes.ContainsKey(wheel) ? Array.Empty<string>() : s_nameCandidates)
            {
                var o = Child(gm, c);
                if (o == null)
                {
                    continue;
                }
                var target = Str(o, "_target");
                string text;
                try { text = o.GetText().ToString() ?? ""; } catch { text = "?"; }
                NameLog($"P{i + 1}: {c}: _target \"{target}\" _name \"{Str(o, "_name")}\" _x {Num(o, "_x")} _y {Num(o, "_y")} _xscale {Num(o, "_xscale")} text \"{text}\" (.text \"{Str(o, "text")}\")");
                if (path == null && target.StartsWith("/") || path == null && target.StartsWith("_level"))
                {
                    path = c;
                }
            }
            // 2026-12-13: the probe crashed the game on load (access violation inside GFxObject.GetObject on one of the
            // names, which no try/catch can stop), so it stays off unless gadget_name_probe = true.
            if (path == null && OptB("gadget_name_probe", false) && i == Math.Max(0, LockedPlayer))
            {
                if (!ProbeStep(gm, wheel, i))
                {
                    return; // still checking names; carry on next frame
                }
                path = s_probes[wheel].Pick;
            }
            s_namePath[wheel] = path;
            NameLog($"P{i + 1}: moving {(path ?? "nothing (no candidate is a display object)")}");
        }
        if (path != null && LabelUnchanged(cache, 0))
        {
            s_seenAt["gadgetname"] = now;
            MoveSlotNames(gm, wheel, i, at, cache);
            return;
        }
        if (path == null || Child(gm, path) is not { } label)
        {
            return;
        }
        s_seenAt["gadgetname"] = now;
        float cx = Num(label, "_x"), cy = Num(label, "_y"), cxs = Num(label, "_xscale"), cys = Num(label, "_yscale");
        if (float.IsNaN(cx) || float.IsNaN(cy))
        {
            return;
        }
        var key = (wheel, 0);
        if (!s_nameBase.TryGetValue(key, out var b))
        {
            b = (cx, cy, cxs, cys, cx, cy, cxs, cys);
            NameLog($"P{i + 1} name text base _x {cx:0.0} _y {cy:0.0} scale {cxs:0}/{cys:0}");
        }
        else if (Math.Abs(cx - b.LX) > 0.05f || Math.Abs(cy - b.LY) > 0.05f || Math.Abs(cxs - b.LXS) > 0.05f || Math.Abs(cys - b.LYS) > 0.05f)
        {
            NameLog($"P{i + 1} name text moved by the game: _x {cx:0.0} _y {cy:0.0} scale {cxs:0}/{cys:0} (was {b.BX:0.0},{b.BY:0.0})");
            b = (cx, cy, cxs, cys, cx, cy, cxs, cys);
        }
        var tx = b.BX + at.X;
        var ty = b.BY + at.Y;
        var txs = b.BXS * at.S;
        var tys = b.BYS * at.S;
        try
        {
            if (Math.Abs(cx - tx) >= 0.05f) label.SetFloat(N("_x"), tx);
            if (Math.Abs(cy - ty) >= 0.05f) label.SetFloat(N("_y"), ty);
            if (Math.Abs(cxs - txs) >= 0.05f) label.SetFloat(N("_xscale"), txs);
            if (Math.Abs(cys - tys) >= 0.05f) label.SetFloat(N("_yscale"), tys);
        }
        catch (Exception e)
        {
            NameLog($"P{i + 1} name text move failed: {e.Message}");
        }
        float ex = Num(label, "_x"), ey = Num(label, "_y"), exs = Num(label, "_xscale"), eys = Num(label, "_yscale");
        s_nameBase[key] = (b.BX, b.BY, b.BXS, b.BYS, ex, ey, exs, eys);
        RememberLabel(cache, 0, label, ex, ey, exs, eys);
        MoveSlotNames(gm, wheel, i, at, cache);
    }
    // 2026-12-14 (user: "only the text box moves, I need text box + text"): TitleGraphics is the box; the name text is each
    // gadget slot's own GadgetName label (SetMaster.GadgetSet1/GadgetSet2 Gadget_1..8, GadgetSetPC Gadget_1..6 and 9..14, as in
    // the City wheel movie). Each label gets the same offset and size as the box, from its own spot; the wheel's code animates
    // the labels, so a label the game moved gets a new base. Only clips with a real _target are touched.
    private static readonly string[] s_slotNames = BuildSlotNames();
    private static readonly Dictionary<IntPtr, List<int>> s_slotOk = new();

    private static string[] BuildSlotNames()
    {
        var l = new List<string>();
        foreach (var set in new[] { "GadgetSet1", "GadgetSet2" })
        {
            for (var n = 1; n <= 8; n++) l.Add($"SetMaster.{set}.Gadget_{n}");
        }
        foreach (var n in new[] { 1, 2, 3, 4, 5, 6, 9, 10, 11, 12, 13, 14 })
        {
            l.Add($"SetMaster.GadgetSetPC.Gadget_{n}");
        }
        return l.ToArray();
    }

    private static void MoveSlotNames(BmSDK.GFxUI.GFxObject gm, IntPtr wheel, int i, Place at, LabelCache cache)
    {
        if (!s_slotOk.TryGetValue(wheel, out var ok))
        {
            ok = new List<int>();
            for (var s = 0; s < s_slotNames.Length; s++)
            {
                var slot = Child(gm, s_slotNames[s]);
                if (slot == null || !Str(slot, "_target").StartsWith("/"))
                {
                    continue;
                }
                var lbl = Child(slot, "GadgetName");
                if (lbl != null && Str(lbl, "_target").StartsWith("/"))
                {
                    ok.Add(s);
                }
            }
            s_slotOk[wheel] = ok;
            NameLog($"P{i + 1}: {ok.Count} slot name labels found (moved with the box)");
        }
        foreach (var s in ok)
        {
            if (LabelUnchanged(cache, 1 + s))
            {
                continue;
            }
            var lbl = Child(gm, s_slotNames[s] + ".GadgetName");
            if (lbl == null)
            {
                continue;
            }
            float cx = Num(lbl, "_x"), cy = Num(lbl, "_y"), cxs = Num(lbl, "_xscale"), cys = Num(lbl, "_yscale");
            if (float.IsNaN(cx) || float.IsNaN(cy))
            {
                continue;
            }
            var key = (wheel, 1 + s);
            if (!s_nameBase.TryGetValue(key, out var b)
                || Math.Abs(cx - b.LX) > 0.05f || Math.Abs(cy - b.LY) > 0.05f || Math.Abs(cxs - b.LXS) > 0.05f || Math.Abs(cys - b.LYS) > 0.05f)
            {
                b = (cx, cy, cxs, cys, cx, cy, cxs, cys); // first sight, or the game moved it: its spot now is the base
            }
            float tx = b.BX + at.X, ty = b.BY + at.Y, txs = b.BXS * at.S, tys = b.BYS * at.S;
            try
            {
                if (Math.Abs(cx - tx) >= 0.05f) lbl.SetFloat(N("_x"), tx);
                if (Math.Abs(cy - ty) >= 0.05f) lbl.SetFloat(N("_y"), ty);
                if (Math.Abs(cxs - txs) >= 0.05f) lbl.SetFloat(N("_xscale"), txs);
                if (Math.Abs(cys - tys) >= 0.05f) lbl.SetFloat(N("_yscale"), tys);
            }
            catch (Exception e)
            {
                NameLog($"P{i + 1} slot name move failed: {e.Message}");
                return;
            }
            float ex = Num(lbl, "_x"), ey = Num(lbl, "_y"), exs = Num(lbl, "_xscale"), eys = Num(lbl, "_yscale");
            s_nameBase[key] = (b.BX, b.BY, b.BXS, b.BYS, ex, ey, exs, eys);
            RememberLabel(cache, 1 + s, lbl, ex, ey, exs, eys);
        }
    }

    // 2026-12-12 (user: P3's layout moved after going back in): HealthAndXPMaster slides in when the HUD appears, so its X
    // read mid-animation (76 instead of -69.1) moved the mirror line between runs. The line now uses the master's settled
    // X: the last value seen unchanged on 3 checks in a row (NaN until then).
    private static readonly Dictionary<IntPtr, (float Last, int Same, float Settled)> s_masterX = new();

    private static float SettledX(IntPtr key, float x)
    {
        s_masterX.TryGetValue(key, out var s);
        if (s.Same == 0 && s.Last == 0f && s.Settled == 0f)
        {
            s = (x, 1, float.NaN);
        }
        else if (Math.Abs(x - s.Last) < 0.05f)
        {
            s.Same++;
        }
        else
        {
            s = (x, 1, s.Settled);
        }
        if (s.Same >= 3 && (float.IsNaN(s.Settled) || Math.Abs(s.Settled - x) >= 0.05f))
        {
            if (!float.IsNaN(s.Settled) || s_logged.Add($"settled:{key}"))
            {
                Log($"health HUD 0x{(long)key:x}: HealthAndXPMaster settled at X={x:0.0} (mirror line)");
            }
            s.Settled = x;
        }
        s_masterX[key] = s;
        return s.Settled;
    }

    // Stage x 640 in the health clip's parent (HealthAndXPMaster) coordinates: stage = rootX + rs * (masterX + ms * local).
    private static float? MirrorCentre(RHudExtension ext)
    {
        var root = Top(ext);
        if (root is not BmSDK.GFxUI.GFxObject g)
        {
            return null;
        }
        BmSDK.GFxUI.GFxObject? master;
        try
        {
            master = g.GetObject(N("HealthAndXPMaster"), null);
        }
        catch
        {
            return null;
        }
        var rdi = Call(root, "GetDisplayInfo");
        var mdi = master == null ? null : Call(master, "GetDisplayInfo");
        if (rdi == null || mdi == null)
        {
            return null;
        }
        var rx = F(rdi, "X");
        var rs = F(rdi, "XScale") / 100f;
        var mx = SettledX(ext.Ptr, F(mdi, "X"));
        var ms = F(mdi, "XScale") / 100f;
        if (float.IsNaN(mx))
        {
            return null; // still moving (slide-in): wait
        }
        if (float.IsNaN(rx) || float.IsNaN(mx) || Math.Abs(rs) < 0.01f || Math.Abs(ms) < 0.01f || float.IsNaN(rs) || float.IsNaN(ms))
        {
            return null;
        }
        return ((640f - rx) / rs - mx) / ms;
    }

    private static readonly List<RHudExtension> s_exts = new();
    private static long s_nextFind;
    private static readonly HashSet<string> s_classesLogged = new();

    private static void Refresh(long now)
    {
        if (now < s_nextFind && s_exts.Count > 0)
        {
            return;
        }
        s_nextFind = now + 1000;
        s_exts.Clear();
        foreach (var e in Game.FindObjects<RHudExtension>())
        {
            if (e.IsValid && !e.IsClassDefaultObject)
            {
                s_exts.Add(e);
                var who = PlayerOf(e);
                if (s_classesLogged.Add($"{e.GetType().Name}:{who}"))
                {
                    Log($"HUD extension {e.GetType().Name} '{e.ExtensionName}' on P{who + 1} (path {e.ExtensionPath})");
                }
            }
        }
    }

    private static int PlayerOf(RHudExtension e)
    {
        var engine = Game.GetEngine();
        for (var i = 0; i < engine.GamePlayers.Count; i++)
        {
            if (e.RPC != null && engine.GamePlayers[i]?.Actor?.Ptr == e.RPC.Ptr)
            {
                return i;
            }
        }
        return -1;
    }

    // 2026-12-21 (3 players, seen in game): after one boss bar closed and another opened, the closed one was found first and
    // the open one was never placed (_x 0). A boss bar is open when it is the one in its player's HUD slot for its class.
    private static bool BossInSlot(RHudExtension e)
    {
        try
        {
            if (e.RPC is not RPlayerController pc || pc.HudMovieNew is not { } hud || !hud.IsValid)
            {
                return true;
            }
            RHudExtension? slot = e.GetType().Name switch
            {
                "MHudExtensionBane" => hud.BaneHudMovie,
                "MHudExtensionDeathstroke" => hud.DeathstrokeHudMovie,
                "MHudExtensionFirefly" => hud.FireflyHudMovie,
                _ => hud.BossHudMovie,
            };
            return slot == null || slot.Ptr == e.Ptr;
        }
        catch
        {
            return true;
        }
    }

    private static RHudExtension? Find(int piece, int player)
    {
        foreach (var e in s_exts)
        {
            if (Pieces[piece].Name == "boss" && Mp && e.IsValid && e is RHudExtension be && !BossInSlot(be))
            {
                continue; // 3-4 players: a closed boss bar lingers until cleaned up; only the open one is placed
            }
            if (e.IsValid && Pieces[piece].Is(e) && PlayerOf(e) == player
                && (!(Pieces[piece].Child.Contains('|') || Pieces[piece].Child.Contains(';')) || Clip(piece, e) != null))
            {
                return e;
            }
        }
        return null;
    }

    // Two layouts (2026-12-12, user: adjust P1's display in multiplayer): co-op (2 players, hud_layout.txt, the placements
    // made so far) and multiplayer (3-4 players, hud_layout_multiplayer.txt). In multiplayer every piece starts at the
    // game's own spot and each player's pieces are placed on their own (nothing locked or mirrored); the co-op file is
    // never touched there. Presets likewise: hud_presets.txt / hud_presets_multiplayer.txt.
    private static readonly Dictionary<(string, int), Place> s_layoutCoop = new();
    private static readonly Dictionary<(string, int), Place> s_layoutMp = new();
    // 2026-12-17 (user: start the 4-player HUD): 4 players get their own layout (hud_layout_4player.txt and
    // hud_presets_4player.txt), starting from the game's own spots, so the finished 3-player layout is never used or
    // changed in the 2x2 split. The 3-player-only extras (P3's flipped health bar, P3 mirroring P2) are off there.
    private static readonly Dictionary<(string, int), Place> s_layout4 = new();
    private static readonly HashSet<string> s_loadedFiles = new();
    private static bool Mp => SplitScreenHudMode.Multiplayer;
    private static bool Four => SplitScreenHudMode.FourPlayer;
    private static Dictionary<(string, int), Place> s_layout => Four ? s_layout4 : Mp ? s_layoutMp : s_layoutCoop;
    private static string LayoutFile => Four ? "hud_layout_4player.txt" : Mp ? "hud_layout_multiplayer.txt" : "hud_layout.txt";
    private static string PresetFile => Four ? "hud_presets_4player.txt" : Mp ? "hud_presets_multiplayer.txt" : "hud_presets.txt";
    private static readonly Dictionary<IntPtr, (float X, float Y, float XS, float YS)> s_orig = new();
    private static readonly Dictionary<string, long> s_seenAt = new();
    private static readonly HashSet<string> s_logged = new();
    private static long s_next;
    private static int s_logs;
    private static int s_piece;
    private static int s_player;
    private static bool s_fine;
    private static bool s_bigMove; // End (or numpad /): moves are 50 px instead of 1 (user 2026-12-11)
    private static float MoveStep() => PixelX() * (s_bigMove ? 50f : 1f);

    private static void Log(string s)
    {
        if (s_logs++ < ModLog.Cap(200))
        {
            ModLog.Write("HudLayout: " + s);
        }
    }

    private static bool KeysOn
    {
        get
        {
            try
            {
                return SplitScreen.Instance.Options.TryGetValue("hud_layout_keys", out var v) && Convert.ToBoolean(v); // 2026-12-13 (user: "remove the move tool"): off unless turned on
            }
            catch
            {
                return true;
            }
        }
    }

    private static string? FilePath
    {
        get
        {
            try { return System.IO.Path.Combine(SplitScreen.Instance.Mod.DirectoryPath, LayoutFile); }
            catch { return null; }
        }
    }

    // 2026-12-13: co-op wheel nudge for SplitScreenGadgetWheel: this player's "wheel" line (x, y in stage units, size factor)
    public static (float X, float Y, float S) CoopWheel(int player)
    {
        if (Mp)
        {
            return (0f, 0f, 1f);
        }
        var w = At("wheel", Math.Max(0, player));
        return (w.X, w.Y, w.S);
    }

    private static Place At(string piece, int player)
    {
        if (!s_layout.TryGetValue((piece, player), out var p))
        {
            p = new Place();
            if (Mp)
            {
                // multiplayer: the game's own spot until placed
            }
            else if (piece == "combo")
            {
                p.X = OptF("combo_offset_x", 890f);
                p.Y = OptF("combo_offset_y", 45f);
            }
            else if (piece == "compass" && player == 0)
            {
                p.Y = OptF("compass_offset_y", -195f);
            }
            s_layout[(piece, player)] = p;
        }
        return p;
    }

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

    // Combo meter state (user 2026-12-11: not shown in split screen): each player's combo clip, logged when its visibility,
    // alpha or frame changes, with where it sits on the HUD stage ("HudLayout: combo ...").
    private static readonly Dictionary<int, string> s_comboState = new();
    private static int s_comboLogs;

    private static void LogCombo(int player, object clip, object root)
    {
        if (!ModLog.Enabled || clip is not BmSDK.GFxUI.GFxObject c || s_comboLogs >= ModLog.Cap(60))
        {
            return;
        }
        try
        {
            var vis = c.GetBool(N("_visible"));
            var alpha = c.GetFloat(N("_alpha"));
            var frame = c.GetFloat(N("_currentframe"));
            var x = c.GetFloat(N("_x"));
            var y = c.GetFloat(N("_y"));
            var w = c.GetFloat(N("_width"));
            var h = c.GetFloat(N("_height"));
            var state = $"visible {vis} alpha {alpha:0}"; // frames left out: the meter animates constantly
            if (s_comboState.TryGetValue(player, out var was) && was == state)
            {
                return;
            }
            s_comboState[player] = state;
            // stage position: root + HealthAndXPMaster + combo (scales ignored besides the master's)
            float mx = 0, my = 0, rx = 0, ry = 0;
            if (root is BmSDK.GFxUI.GFxObject r)
            {
                rx = r.GetFloat(N("_x"));
                ry = r.GetFloat(N("_y"));
                var m = r.GetObject(N("HealthAndXPMaster"), null);
                if (m != null)
                {
                    mx = m.GetFloat(N("_x"));
                    my = m.GetFloat(N("_y"));
                }
            }
            s_comboLogs++;
            Log($"combo P{player + 1}: {state}, frame {frame:0}; at {x:0},{y:0} in HealthAndXPMaster (about stage {rx + mx + x:0},{ry + my + y:0}; stage is 1280x720), size {w:0}x{h:0}");
        }
        catch (Exception e)
        {
            s_comboLogs++;
            Log($"combo P{player + 1}: state not readable ({e.GetType().Name})");
        }
    }

    // hud_layout.txt: one line per piece and player: "<piece> <player 1-4> <x> <y> <scale>"
    // The definitive 3-player HUD (2026-12-12, user: "this is the definitive 3 player hud for any player who installs and
    // uses this mod"): built in, so every install starts with it even without hud_layout_multiplayer.txt; a saved file
    // (the player's own moves) is read on top and wins. P4 is not set (vanilla spots) until a 4-player layout is picked.
    private static readonly string[] s_mpDefaults =
    {
        "health 1 -745 -31 1.5", "combo 1 -480 -54 1.45", "levelup 1 -1205 -10 1.15", /* 2026-12-17 (user): up 3: was -7 */ "compass 1 -4 -76 1.8",
        "health 2 -68 602 1.2", "combo 2 -150 -32 1.55", /* 2026-12-17 (user): City 3P spot, City meter starts 18 lower: was -50 */ "levelup 2 -547 690 1.1", "compass 2 -6 -50 0.9",
        "health 3 795 598 1.2", "combo 3 1013 -30 1.65", /* 2026-12-17 (user): City 3P spot: was -48 */ "levelup 3 525 686 1.1", "compass 3 46 -50 0.9",
        "wheel 1 -755 75 1", "wheel 2 -101 28 0.8", "wheel 3 969 20 0.8", // 2026-12-12 (user): every player's gadget wheel
        "gadgetname 3 -169 0 1", // 2026-12-13 (user: P3's HUD finished for the 3-player view)
        // 2026-12-21: P1's boss bar in the top-right corner of the wide top pane, level with the health bar and as far from the
        // right edge as the health bar is from the left (measured on Lady Shiva's bar; other movies follow, see MpP1BossShift).
        // P2 and P3 keep the game's own spot in their 16:9 panes (no entry).
        "boss 1 757 -12 1",
    };

    // The 4-player HUD (2x2 split; P1 top left, P2 top right, P3 bottom left, P4 bottom right). Started 2026-12-17 (user:
    // the 3-player bottom panes are already small 16:9 panes like the 4-player ones, so start from them): left-column
    // players (P1, P3) start with 3-player P2's values (bottom-left pane), right-column players (P2, P4) with 3-player P3's
    // (bottom-right pane, health bar flipped). Placements are per pane, so the top row uses the same values.
    // FINAL (2026-12-17, user: "it looks good, lock it down as the 4player hud"): this is the built-in 4-player HUD every
    // install starts with, identical to the user's hud_layout_4player.txt of that day. Do not move these placements.
    private static readonly string[] s_4pDefaults = Seed4p();

    private static string[] Seed4p()
    {
        var left = new[] { "health -68 602 1.2", "combo -150 -50 1.55", "levelup -547 690 1.1", "compass -6 -50 0.9", "wheel -101 28 0.8" };
        var right = new[] { "health 795 598 1.2", "combo 1013 -48 1.65", "levelup 525 686 1.1", "compass 46 -50 0.9", "wheel 969 20 0.8", "gadgetname -169 0 1" };
        var lines = new List<string>();
        foreach (var (player, set) in new[] { (1, left), (3, left), (2, right), (4, right) })
        {
            foreach (var l in set)
            {
                var p = l.Split(' ');
                lines.Add($"{p[0]} {player} {p[1]} {p[2]} {p[3]}");
            }
        }
        // 2026-12-17 (user: "save healthbar positioning"): the top panes' health bars, raised to the top of P1's and P2's
        // panes with the 4-player move tool (P1 and P2 moved together)
        lines.Add("health 1 -68 -35 1.2");
        lines.Add("health 2 795 -39 1.2");
        // 2026-12-17 (user: "save the level up"): the top panes' LEVEL UP prompts, raised with the move tool (P1 + P2 together)
        lines.Add("levelup 1 -547 -19 1.1");
        lines.Add("levelup 2 525 -23 1.1");
        // 2026-12-17 (user: "save the critical strike positions"): placed by side, P1 + P3 left, P2 + P4 right
        lines.Add("critical 1 -160 -33 1");
        lines.Add("critical 2 740 -40 1");
        // 2026-12-17 (user: "4player layout is finished"): the bottom panes' critical strikes and combo meters (P3 + P4)
        lines.Add("critical 3 -160 484 1");
        lines.Add("critical 4 740 477 1");
        lines.Add("combo 3 -150 -32 1.55"); // 2026-12-17 (user): top corner of the pane like 3-player P2 (was 107 502 1.45)
        lines.Add("combo 4 1013 -30 1.65"); // 2026-12-17 (user): top corner of the pane like 3-player P3 (was 747 509 1.65)
        // 2026-12-17 (user: "save the positions, the upper panes (p1 and p2) are now finished"): the top combo meters
        lines.Add("combo 1 107 -6 1.45");
        lines.Add("combo 2 747 1 1.65");
        // the top panes' gadget wheels, as saved in the user's final hud_layout_4player.txt
        lines.Add("wheel 1 -101 112 0.8");
        lines.Add("wheel 2 969 104 0.8");
        return lines.ToArray();
    }

    private static void ApplyLines(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 5 || p[0].StartsWith('#'))
            {
                continue;
            }
            var at = At(p[0], int.Parse(p[1], CultureInfo.InvariantCulture) - 1);
            at.X = float.Parse(p[2], CultureInfo.InvariantCulture);
            at.Y = float.Parse(p[3], CultureInfo.InvariantCulture);
            at.S = float.Parse(p[4], CultureInfo.InvariantCulture);
        }
    }

    private static void Load()
    {
        var path = FilePath;
        if (path == null || !s_loadedFiles.Add(path))
        {
            return;
        }
        try
        {
            if (Four)
            {
                ApplyLines(s_4pDefaults);
            }
            else if (Mp)
            {
                ApplyLines(s_mpDefaults);
            }
            if (!System.IO.File.Exists(path))
            {
                if (Mp)
                {
                    Log($"no {System.IO.Path.GetFileName(path)}: using the built-in {(Four ? "4" : "3")}-player layout: {Describe()}");
                }
                return;
            }
            ApplyLines(System.IO.File.ReadAllLines(path));
            Log($"loaded {System.IO.Path.GetFileName(path)}: {Describe()}");
        }
        catch (Exception e)
        {
            Log($"could not read hud_layout.txt: {e.Message}");
        }
    }

    private static void Save()
    {
        try
        {
            var path = FilePath;
            if (path == null)
            {
                return;
            }
            var lines = new List<string> { "# <piece> <player> <x> <y> <scale>  (written by the in-game HUD keys; delete to go back to the game's spots)" };
            foreach (var kv in s_layout)
            {
                lines.Add(string.Format(CultureInfo.InvariantCulture, "{0} {1} {2} {3} {4}", kv.Key.Item1, kv.Key.Item2 + 1, kv.Value.X, kv.Value.Y, kv.Value.S));
            }
            System.IO.File.WriteAllLines(path, lines);
        }
        catch (Exception e)
        {
            Log($"could not write hud_layout.txt: {e.Message}");
        }
    }

    internal static string Describe()
    {
        var parts = new List<string>();
        foreach (var kv in s_layout)
        {
            parts.Add(string.Format(CultureInfo.InvariantCulture, "{0} P{1} {2},{3} x{4:0.##}", kv.Key.Item1, kv.Key.Item2 + 1, kv.Value.X, kv.Value.Y, kv.Value.S));
        }
        return parts.Count == 0 ? "nothing moved" : string.Join("; ", parts);
    }

    // Debug channel: "hud_layout" reports; "hud_layout <piece> <player> <x> <y> <scale>" sets one.
    internal static string Command(string arg)
    {
        Load();
        if (arg.Length > 0)
        {
            var a = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var at = At(a[0], int.Parse(a[1], CultureInfo.InvariantCulture) - 1);
            at.X = float.Parse(a[2], CultureInfo.InvariantCulture);
            at.Y = float.Parse(a[3], CultureInfo.InvariantCulture);
            at.S = a.Length > 4 ? float.Parse(a[4], CultureInfo.InvariantCulture) : at.S;
            Save();
        }
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"layout: {Describe()}");
        sb.AppendLine($"editing: {Pieces[s_piece].Name} for P{s_player + 1} ({(s_fine ? "fine" : "normal")} size steps, {(s_bigMove ? "50" : "1")} px moves)");
        var engine = Game.GetEngine();
        var vp = new Vector2();
        Game.GetGameViewportClient().GetViewportSize(out vp);
        for (var i = 0; i < engine.GamePlayers.Count; i++)
        {
            var lp = engine.GamePlayers[i];
            Refresh(Environment.TickCount64);
            for (var k = 0; k < Pieces.Length; k++)
            {
                var piece = Pieces[k];
                var ext = Find(k, i);
                var top = ext == null ? null : Clip(k, ext);
                var di = top == null ? null : Call(top, "GetDisplayInfo");
                sb.AppendLine(ext == null
                    ? $"P{i + 1} {piece.Name}: none on this HUD"
                    : $"P{i + 1} {piece.Name}: {ext.GetType().Name} X={F(di, "X")} Y={F(di, "Y")} scale={F(di, "XScale")}/{F(di, "YScale")} (pane {lp?.Size.X * vp.X:0}x{lp?.Size.Y * vp.Y:0})");
            }
        }
        return sb.ToString();
    }

    private static object? Call(object o, string method, params object[] args)
    {
        foreach (var m in o.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (m.Name == method && m.GetParameters().Length == args.Length)
            {
                return m.Invoke(o, args);
            }
        }
        return null;
    }

    private static object? Get(object? o, string name)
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

    private static float F(object? o, string name)
    {
        try { return Convert.ToSingle(Get(o, name)); }
        catch { return float.NaN; }
    }

    private static void Set(object o, string name, object value)
    {
        var p = o.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        if (p != null && p.CanWrite)
        {
            p.SetValue(o, Convert.ChangeType(value, p.PropertyType));
            return;
        }
        var f = o.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance);
        f?.SetValue(o, Convert.ChangeType(value, f.FieldType));
    }

    private static object? Top(object ext) => Get(ext, "LocalRootCached") ?? Call(ext, "GetLocalMovieRoot");

    // each player's health bar as last placed (HealthAndXPMaster coordinates; Xs < 0 = flipped), for the critical strike
    private static readonly Dictionary<int, (float X, float Y, float Xs)> s_healthAt = new();

    // ---- 4-player compass centring (user 2026-12-17: "p1 - p3 and p2 - p4 have the compass on the horizontal middle of
    // their sides"; "the middle of the screen is either counted as the full 16:9 or the offset presented by split screen
    // panes"). Each player's middle is the centre of what their HUD movie actually shows (GetVisibleFrameRect, in stage
    // units; 640 when the stage fills the pane exactly). The compass clip's place on that stage goes through the module
    // root and "Contents". Every player's compass is put at the same distance from their own middle as the reference
    // player's (option compass_centre_ref, default P3, the bottom-left pane whose compass was centred by hand in the
    // 3-player HUD), at that player's saved "compass" x. Sizes and heights stay as saved. Logged once per HUD.
    private static readonly Dictionary<int, (float Rx, float Rs, float Cx, float Cs, float Ox, float Mid)> s_compassFrame = new();

    private static bool CompassCentring => Four && OptB("compass_centre_4p", true);

    private static float VisibleMiddle(int player)
    {
        try
        {
            if (Game.GetEngine().GamePlayers[player]?.Actor is RPlayerController pc && pc.HudMovieNew is { } m && m.IsValid)
            {
                m.GetVisibleFrameRect(out var x0, out _, out var x1, out _);
                if (x1 > x0 + 1f)
                {
                    return (x0 + x1) / 2f;
                }
            }
        }
        catch
        {
        }
        return 640f;
    }

    // Records the chain for player i's compass (root and Contents placement, the clip's own unmoved x, the visible middle).
    private static void NoteCompassFrame(int i, RHudExtension ext, float ox)
    {
        try
        {
            if (Top(ext) is not BmSDK.GFxUI.GFxObject root)
            {
                return;
            }
            var contents = root.GetObject(N("Contents"), null);
            var rdi = Call(root, "GetDisplayInfo");
            var cdi = contents == null ? null : Call(contents, "GetDisplayInfo");
            if (rdi == null || cdi == null)
            {
                return;
            }
            var f = (F(rdi, "X"), F(rdi, "XScale") / 100f, F(cdi, "X"), F(cdi, "XScale") / 100f, ox, VisibleMiddle(i));
            if (float.IsNaN(f.Item1) || float.IsNaN(f.Item3) || Math.Abs(f.Item2) < 0.01f || Math.Abs(f.Item4) < 0.01f)
            {
                return;
            }
            if (!s_compassFrame.TryGetValue(i, out var old) || Math.Abs(old.Rx - f.Item1) > 0.5f || Math.Abs(old.Cx - f.Item3) > 0.5f
                || Math.Abs(old.Mid - f.Item6) > 0.5f)
            {
                Log(string.Format(CultureInfo.InvariantCulture,
                    "P{0} compass frame: module root x {1:0.0} scale {2:0.00}, Contents x {3:0.0} scale {4:0.00}, compass x {5:0.0}, pane middle {6:0.0}",
                    i + 1, f.Item1, f.Item2, f.Item3, f.Item4, f.Item5, f.Item6));
            }
            s_compassFrame[i] = f;
        }
        catch
        {
        }
    }

    // Player i's compass x (an offset like the saved one) that puts it as far from i's middle as the reference player's is
    // from theirs. Null until both frames are known.
    private static float? CentredCompassX(int i)
    {
        var refPlayer = Math.Clamp((int)OptF("compass_centre_ref", 3f) - 1, 0, 3);
        if (!s_compassFrame.TryGetValue(i, out var f) || !s_compassFrame.TryGetValue(refPlayer, out var r))
        {
            return null;
        }
        var refX = At("compass", refPlayer).X;
        var refStage = r.Rx + r.Rs * (r.Cx + r.Cs * (r.Ox + refX)) - r.Mid; // reference compass, from its middle
        var x = ((f.Mid + refStage - f.Rx) / f.Rs - f.Cx) / f.Cs - f.Ox;
        return float.IsNaN(x) ? null : x;
    }

    // ---- test option room_name_always_shown (user 2026-12-12, for placing the location name): every player's location
    // banner is shown (ShowRoomName with the current room's name) and held on its "Hold" frame so it does not fade;
    // shown again if it goes. Logged as "HudLayout: location name ...". Must ship off.
    private static long s_nextRoomShow;
    private static int s_roomLogs;
    private static readonly HashSet<IntPtr> s_roomShown = new();

    private static void KeepRoomName(long now)
    {
        if (!OptB("room_name_always_shown", false) || Game.GetGameInfo().IsFrontend())
        {
            return;
        }
        try
        {
            var reshow = now >= s_nextRoomShow;
            var k = Array.FindIndex(Pieces, p => p.Name == "room");
            foreach (var e in Game.FindObjects<RHudExtensionRoomName>())
            {
                if (e == null || !e.IsValid || e.RPC == null)
                {
                    continue;
                }
                // 2026-12-12: holding a banner that was never shown left "undefined" on it, so each banner is shown once
                // with a name (its own room's, else P1's) before it is held
                if (s_roomShown.Add(e.Ptr))
                {
                    var n0 = "";
                    try
                    {
                        n0 = e.CachedRoomName.ToString();
                    }
                    catch
                    {
                    }
                    if (string.IsNullOrWhiteSpace(n0))
                    {
                        n0 = "LOCATION NAME";
                    }
                    e.ShowRoomName(new FString(n0));
                    if (s_roomLogs++ < 20)
                    {
                        Log($"location name: shown \"{n0}\" on P{PlayerOf(e) + 1}'s HUD before holding it (room_name_always_shown)");
                    }
                    continue; // hold it from the next tick, once the banner has its text
                }
                if (k >= 0 && Clip(k, e) is BmSDK.GFxUI.GFxObject clip)
                {
                    try
                    {
                        clip.GotoAndStop(N("Hold"));
                        clip.SetBool(N("_visible"), true);
                        clip.SetFloat(N("_alpha"), 100f);
                    }
                    catch
                    {
                    }
                    continue;
                }
                if (!reshow)
                {
                    continue;
                }
                var name = "";
                try
                {
                    name = e.CachedRoomName.ToString();
                }
                catch
                {
                }
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = "LOCATION NAME";
                }
                e.ShowRoomName(new FString(name));
                if (s_roomLogs++ < 20)
                {
                    Log($"location name: shown \"{name}\" on P{PlayerOf(e) + 1}'s HUD (room_name_always_shown)");
                }
            }
            if (reshow)
            {
                s_nextRoomShow = now + 3000;
            }
        }
        catch (Exception ex)
        {
            if (s_roomLogs++ < 20)
            {
                Log($"location name: keeping it shown failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    public override void OnTick()
    {
        var now = Environment.TickCount64;
        if (now < s_next)
        {
            return;
        }
        s_next = now + 200;
        KeepRoomName(now);
        try
        {
            // 2026-12-12: placements only with exactly two players; leaving two-player puts every piece back (see SplitScreenHudMode)
            var mp = Mp; // multiplayer: its own layout, every piece placed per player, nothing mirrored or linked
            var restore = !SplitScreenHudMode.CoOp && !mp;
            var plain = restore || mp;
            if (!Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled || Game.GetEngine().GamePlayers.Count < 2 || (restore && !SplitScreenHudMode.Restoring))
            {
                return;
            }
            Load();
            var engine = Game.GetEngine();
            Refresh(now);
            for (var i = 0; i < engine.GamePlayers.Count; i++)
            {
                for (var k = 0; k < Pieces.Length; k++)
                {
                    var piece = Pieces[k];
                    if (piece.Name == "wheel" && !mp)
                    {
                        // co-op: SplitScreenGadgetWheel places the wheels and adds this player's "wheel" line on top (CoopWheel)
                        if (Find(k, i) != null)
                        {
                            s_seenAt["wheel"] = now;
                        }
                        continue;
                    }
                    if (piece.Name == "gadgetname")
                    {
                        GadgetNames(k, i, now, restore);
                        continue;
                    }

                    var ext = Find(k, i);
                    var top = ext == null ? null : Clip(k, ext);
                    var di = top == null ? null : Call(top, "GetDisplayInfo");
                    if (top == null || di == null)
                    {
                        continue;
                    }
                    s_seenAt[piece.Name] = now;
                    if (piece.Name == "combo")
                    {
                        LogCombo(i, top, Top(ext!)!);
                    }
                    var key = (IntPtr)(Get(ext, "Ptr") ?? IntPtr.Zero);
                    if (mp && piece.Name == "boss" && ext is RHudExtension bkx && bkx.HostMovie != null)
                    {
                        // 2026-12-21 (seen in Bane's fight, 3 players): the fight script made new bar objects for every player
                        // in the same clip; the new P1 object read the clip's already-moved spot as its own and was moved
                        // again, off screen (x 1498). In 3-4 players a boss bar's original spot is kept per HUD clip.
                        key = (IntPtr)(bkx.HostMovie.Ptr.ToInt64() + ((long)(bkx.LocalRootStringPath.ToString().GetHashCode() & 0xFFFF) << 8));
                    }
                    var wkey = $"{piece.Name}:{key}";
                    if (!s_orig.TryGetValue(key + k, out var o))
                    {
                        o = (F(di, "X"), F(di, "Y"), F(di, "XScale"), F(di, "YScale"));
                        s_orig[key + k] = o;
                        try
                        {
                            s_width[wkey] = top is BmSDK.GFxUI.GFxObject g ? g.GetFloat(N("_width")) : 0f;
                        }
                        catch
                        {
                            s_width[wkey] = 0f;
                        }
                        if (s_logged.Add($"{piece.Name}:{i}:{key}"))
                        {
                            Log($"P{i + 1} {piece.Label} ({ext!.GetType().Name}) found at X={o.X} Y={o.Y} scale={o.XS}/{o.YS}");
                        }
                    }
                    if (mp && piece.Name == "boss")
                    {
                        // 2026-12-21 (Bane's fight, 3 players): his bar's intro animates the clip, and its spot was read mid-way
                        // (P2's at scale 0, P1's at scale 160 above the screen), then held there. A boss bar clip always loads
                        // at 0,0 and full size, so in 3-4 players that is its starting spot.
                        o = (0f, 0f, 100f, 100f);
                    }
                    if (mp && piece.Name == "wheel")
                    {
                        // 2026-12-24 (user: wheels half off the panes): when P3 joins a two-player game the wheels were read where
                        // SplitScreenGadgetWheel had put them for two players, and placed from there. The game always loads a wheel
                        // at this spot and size (every run in the log), so that is the starting spot.
                        o = (220.45f, 521.05f, 169.9997f, 169.9997f);
                    }
                    var at = At(piece.Name, Locked(piece.Name) ? 0 : i);
                    if (restore)
                    {
                        at = new Place { X = 0f, Y = 0f, S = 1f }; // the game's own place and size
                    }
                    else if (mp)
                    {
                        at = At(piece.Name, i); // multiplayer: each player's own placement (unplaced = the game's spot)
                        if (piece.Name == "compass" && CompassCentring && ext != null)
                        {
                            NoteCompassFrame(i, ext, o.X);
                            if (CentredCompassX(i) is { } cx)
                            {
                                if (s_logged.Add($"compass-centred:{i}:{key}"))
                                {
                                    Log(string.Format(CultureInfo.InvariantCulture, "P{0} compass centred on its pane: x {1:0.0} (saved {2:0.0})", i + 1, cx, at.X));
                                }
                                at = new Place { X = cx, Y = at.Y, S = at.S };
                            }
                        }
                        if (i == 2 && MirrorP3 && MirrorX(piece.Name))
                        {
                            // 2026-12-12 (user: P3's HUD mirrors P2's, same height and size, on the right): the level up prompt and
                            // compass are centred on the stage, so mirroring P2's sideways offset mirrors them. P3's own moves nudge.
                            var p2m = At(piece.Name, 1);
                            at = new Place { X = -p2m.X + at.X, Y = p2m.Y + at.Y, S = p2m.S * at.S };
                        }
                    }
                    else if (i > 0 && P2Only(piece.Name))
                    {
                        var p1l = At(piece.Name, 0);
                        var own = At(piece.Name, i);
                        // 2026-12-12 (user): sideways no longer tied to P1 - P2's X is its own; height and size still follow P1
                        at = new Place { X = own.X, Y = p1l.Y + own.Y, S = p1l.S * own.S };
                    }
                    else if (i > 0 && MirrorX(piece.Name))
                    {
                        at = new Place { X = -at.X, Y = at.Y, S = at.S };
                    }
                    if (!plain && piece.Name == "boss" && i > 0 && SplitScreenBossBarSpan.Enabled && SplitScreenBossBarSpan.Linked && Linked(i) is { } link)
                    {
                        // P2's copy of the boss bar sits where P1's is on the whole screen (see SplitScreenBossBarSpan)
                        var p1at = At("boss", 0);
                        // P2's own keys (F10 to P2) nudge the copy on top of where it follows P1's bar
                        var own = at;
                        var lx = SplitScreenBossBarSpan.NoShift ? 0f : link.X;
                        var ly = SplitScreenBossBarSpan.NoShift ? 0f : link.Y;
                        at = new Place { X = p1at.X + lx + own.X, Y = p1at.Y + ly + own.Y, S = p1at.S * own.S };
                    }
                    if (!plain && piece.Name == "boss" && ext is RHudExtension bossExt && SplitScreenBossBarSpan.Enabled)
                    {
                        at = new Place { X = at.X + UnshiftedBossBar(bossExt, i, at.S), Y = at.Y, S = at.S };
                    }
                    else if (mp && !restore && !SplitScreenHudMode.FourPlayer && piece.Name == "boss" && i == 0 && ext is RHudExtension mpBoss)
                    {
                        var mpdx = MpP1BossShift(mpBoss, at.S, out var mpdy);
                        at = new Place { X = at.X + mpdx, Y = at.Y + mpdy, S = at.S };
                    }
                    else if (mp && !restore && piece.Name == "boss" && (i > 0 || SplitScreenHudMode.FourPlayer) && ext is RHudExtension mpOther && IsDeathstrokeOwnMovie(mpOther)) // 2026-12-21: every 4-player pane too (all 16:9; his bar sat 75 px in from the others)
                    {
                        // 2026-12-21 (3 players): Deathstroke's own movie skips the game's wide-screen move, so in P2's and P3's
                        // 16:9 panes his bar sat 75 px left of every other boss bar's spot; it gets that move here
                        var move = OptF("multiplayer_boss_deathstroke_move_pane", 141f) * at.S;
                        if (s_logged.Add($"mpdsother:{mpOther.Ptr}"))
                        {
                            Log($"P{i + 1} Deathstroke's bar (3-4 players): moved by {move:0.0} to the other boss bars' spot");
                        }
                        at = new Place { X = at.X + move, Y = at.Y, S = at.S };
                    }
                    float tx, ty, txs, tys;
                    if (piece.Child.Length > 0)
                    {
                        // child clip: moved by the offset, sized about its own corner
                        tx = o.X + at.X;
                        ty = o.Y + at.Y;
                        txs = o.XS * at.S;
                        tys = o.YS * at.S;
                        if (!plain && piece.Name == "health" && i > 0 && FlipP2Health && MirrorCentre(ext!) is { } c)
                        {
                            // Exact mirror of P1's bar about the HUD's centre line (stage x 640): on one side-by-side display
                            // P2's bar is as far from the right edge as P1's is from the left. P1's placement is mirrored;
                            // P2's own placement (keys while editing P2) is a nudge on top, with + still moving it right.
                            var p1 = At("health", 0);
                            tx = 2f * c - (o.X + p1.X) + at.X;
                            ty = o.Y + p1.Y + at.Y;
                            txs = -(o.XS * p1.S * at.S);
                            tys = o.YS * p1.S * at.S;
                            if (s_logged.Add($"mirror:{key}"))
                            {
                                Log($"P{i + 1} health bar mirrored about local x {c:0.0} (stage 640): x {tx:0.0}, scale {txs:0.0}");
                            }
                        }
                        else if (mp && piece.Name == "combo" && i == 2 && MirrorP3 && MirrorCentre(ext!) is { } c3c)
                        {
                            // P3's combo meter: P2's mirrored like co-op mirrors P1's (the meter is anchored at its centre, so the
                            // anchor is mirrored), at P2's height and size; P3's own placement is a nudge on top
                            // 2026-12-12 (screenshot: P3's "x8" sat at the far right edge, cut off): the number is drawn about
                            // multiplayer_p3_combo_text_offset (118) local units right of the clip's anchor, so the anchor alone
                            // mirrored puts it twice that too far right; it is moved back by that, at P2's combo size.
                            var p2c = At("combo", 1);
                            var textOff = OptF("multiplayer_p3_combo_text_offset", 118f) * p2c.S * at.S; // measured on screen at the meter's own size
                            tx = 2f * c3c - (o.X + p2c.X) - 2f * textOff + at.X;
                            ty = o.Y + p2c.Y + at.Y;
                            txs = o.XS * p2c.S * at.S;
                            tys = o.YS * p2c.S * at.S;
                        }
                        else if (mp && piece.Name == "health" && RightPane(i) && FlipP3Health)
                        {
                            // 2026-12-12 (user: "keep it flipped but don't mirror with p2"): P3's bar is a mirror image placed by
                            // P3's own keys like any other piece. The flip turns it about its left edge, so it is moved right by
                            // its own width to stay where it was; nothing is read from P2 or from the moving parent clips.
                            // 2026-12-12 (user: P3's health bar would not show): the clip's measured _width changed every
                            // run (376, 953, 766: read while the bar animates), pushing the bar off the right edge (x 1707
                            // and 1931 on a 1280 stage). Fixed at the width of the run the layout was placed in (375.9), so
                            // the saved spot lands the same every time. Option multiplayer_p3_health_flip_width.
                            var w = OptF("multiplayer_p3_health_flip_width", 375.9f);
                            tx = o.X + at.X + w * at.S;
                            ty = o.Y + at.Y;
                            txs = -(o.XS * at.S);
                            tys = o.YS * at.S;
                            if (s_logged.Add($"flip3:{key}"))
                            {
                                Log($"P3 health bar flipped in place (width {w:0.0}): x {tx:0.0}, scale {txs:0.0}");
                            }
                        }
                        else if (!plain && piece.Name == "combo" && i > 0 && MirrorCombo && MirrorCentre(ext!) is { } cc)
                        {
                            // 2026-12-12 (user: P2's combo meter should mirror P1's like the health bar, same height and
                            // size): P2's meter is as far from the right edge as P1's is from the left, at P1's height and
                            // size. The digits are not flipped (p2_combo_flip = true flips the whole meter like the
                            // health bar). P2's own placement is a nudge on top.
                            var p1 = At("combo", 0);
                            
                            ty = o.Y + p1.Y + at.Y;
                            tys = o.YS * p1.S * at.S;
                            if (FlipP2Combo)
                            {
                                tx = 2f * cc - (o.X + p1.X) + at.X;
                                txs = -(o.XS * p1.S * at.S);
                            }
                            else
                            {
                                tx = 2f * cc - (o.X + p1.X) + at.X; // 2026-12-12: the meter is anchored at its centre (it pulses about it; its width swings 254-1535 as it animates), so the anchor alone is mirrored
                                txs = o.XS * p1.S * at.S;
                            }
                            var line = $"P2 combo meter mirrored about local x {cc:0.0} (stage 640): at {tx:0.0},{ty:0.0} scale {txs:0.0}/{tys:0.0}"
                                + $" (P1's at {o.X + p1.X:0.0},{o.Y + p1.Y:0.0} scale {o.XS * p1.S:0.0}/{o.YS * p1.S:0.0}; P2 nudge {at.X:0},{at.Y:0} x{at.S:0.##})";
                            if (s_comboMirrorLog != line)
                            {
                                s_comboMirrorLog = line;
                                Log(line);
                            }
                        }
                    }
                    else
                    {
                        tx = 640f + (o.X - 640f) * at.S + at.X;
                        ty = o.Y * at.S + at.Y;
                        txs = o.XS * at.S;
                        tys = o.YS * at.S;
                    }
                    if (piece.Name == "health")
                    {
                        s_healthAt[i] = (tx, ty, txs);
                    }
                    // 2026-12-17 (user, City 3-player screenshot: "move combo positions for p2 and p3 to match this spot instead
                    // for origins 3player"): the 3-player bottom panes (P2, P3) keep their own saved combo spot (top outer
                    // corner of the pane); only co-op and 3-player P1 put the meter beside the critical strike text
                    else if (piece.Name == "combo" && !restore && !Four && !(Mp && i > 0) && OptB("critical_follow_health", true) && OptB("combo_follow_critical", true)
                        && s_healthAt.TryGetValue(i, out var hbc) && Math.Abs(hbc.Xs) > 1f)
                    {
                        // 2026-12-17 (user, 2 players: "match the combo so its also off to the side of each critical strike text
                        // matching the screenshots"): the combo meter beside the critical strike text as in the 4-player view:
                        // right of it on a left HUD (bar not flipped, "Critical Strike x8"), left of it on a right HUD (flipped
                        // bar, "x8 Critical Strike"). The critical strike's spot is worked out the same way as below; the 4P
                        // spacing from the text (combo anchored at its centre) and the 4P meter size (left 1.45, right 1.65)
                        // grow with the bar (kc). The saved co-op "combo" lines are not used while this is on.
                        var kc = Math.Abs(hbc.Xs) / 100f / 1.2f;
                        var flipped = hbc.Xs < 0f;
                        var critX = hbc.X + (flipped ? -282.83f : 131.25f) * kc;
                        var belowc = !(Mp && i > 0); // 2026-12-17 (user: 3 players too): P1's top pane below the bar, P2 / P3's bottom panes above it
                        var critY = hbc.Y + (belowc ? (flipped ? 82.15f : 85.15f) : (flipped ? -37.85f : -34.85f)) * kc;
                        tx = critX + (flipped ? -49.55f : 210.45f) * kc;
                        ty = critY + (belowc ? (flipped ? 42.6f : 28.6f) : (flipped ? 33.6f : 19.6f)) * kc; // 4P top / bottom panes
                        txs = o.XS * (flipped ? 1.65f : 1.45f) * kc;
                        tys = o.YS * (flipped ? 1.65f : 1.45f) * kc;
                        if (s_logged.Add($"combo-follow:{i}:{key}:{(int)hbc.X}:{(int)hbc.Y}:{(int)hbc.Xs}"))
                        {
                            Log(string.Format(CultureInfo.InvariantCulture, "P{0} combo meter beside the critical strike ({1}): placed at {2:0.0},{3:0.0} scale {4:0.0}",
                                i + 1, flipped ? "left of it" : "right of it", tx, ty, txs));
                        }
                    }
                    else if (piece.Name == "critical" && !restore && !Four && OptB("critical_follow_health", true)
                        && s_healthAt.TryGetValue(i, out var hb) && Math.Abs(hb.Xs) > 1f)
                    {
                        // 2026-12-17 (user: the critical strike text must "follow 4p EXACTLY in size and positioning": directly
                        // BELOW the health bar on a top HUD (co-op P1 and P2, 3-player P1), directly ABOVE it on a bottom HUD
                        // (3-player P2 and P3)). Placed from where the health bar is this tick, with the user's finished
                        // 4-player spacing (4P: bar at 1.2, text at 1.0): left side (bar not flipped) from the bar's left end,
                        // right side (flipped bar) from its right end; spacing and size grow with the bar (kc = bar size / 1.2).
                        // The player's own "critical" line nudges it.
                        var kc = Math.Abs(hb.Xs) / 100f / 1.2f;
                        var flipped = hb.Xs < 0f;
                        var below = !(Mp && i > 0);
                        var dx = flipped ? -282.83f : 131.25f;
                        var dy = below ? (flipped ? 82.15f : 85.15f) : (flipped ? -37.85f : -34.85f);
                        tx = hb.X + dx * kc + at.X;
                        ty = hb.Y + dy * kc + at.Y;
                        txs = o.XS * kc * at.S;
                        tys = o.YS * kc * at.S;
                        if (s_logged.Add($"crit-follow:{i}:{key}:{(int)hb.X}:{(int)hb.Y}:{(int)hb.Xs}"))
                        {
                            Log(string.Format(CultureInfo.InvariantCulture,
                                "P{0} critical strike {1} the health bar (bar at {2:0.0},{3:0.0} scale {4:0.0}, {5}): placed at {6:0.0},{7:0.0} scale {8:0.0}",
                                i + 1, below ? "below" : "above", hb.X, hb.Y, hb.Xs, flipped ? "flipped" : "not flipped", tx, ty, txs));
                        }
                    }
                    // 2026-12-21 (user: "do the same thing for p3 (bottom right pane) in 3player and ensure its mirrored on the
                    // left side of their screen"): 3-player P3's bottom-right pane is the same size as a 4-player pane, so it
                    // gets the same mirror (options multiplayer_boss_3p_mirror / multiplayer_boss_3p_mirror_centre)
                    var mirror3 = Mp && !Four && i == 2 && OptB("multiplayer_boss_3p_mirror", true);
                    if (!restore && piece.Name == "boss" && (mirror3 || (Four && RightPane(i) && OptB("multiplayer_boss_4p_mirror", true))))
                    {
                        // 2026-12-21 (user: "move 4player boss on the right sides so they mirror slightly on their left side so
                        // on a 16:9 they appear closely flipped and mirrored"): the right-column panes (P2, P4) get a mirror
                        // image of the left panes' bar, about their own pane's centre line: it sits as far from
                        // the pane's left edge as P1's / P3's is from their right edge, and it is flipped like their health bar.
                        // measured 2026-12-21 (two runs, centre 640 and 539, fitted): the mirror line that matches the left panes' gap is stage x 512
                        var mc = mirror3 ? OptF("multiplayer_boss_3p_mirror_centre", 512f) : OptF("multiplayer_boss_4p_mirror_centre", 512f);
                        var bossPath = ext is RHudExtension bpx ? bpx.ExtensionPath.ToString() : "";
                        var bossMovie = bossPath.Contains('.') ? bossPath[(bossPath.LastIndexOf('.') + 1)..] : bossPath;
                        if (Mp4NoFlip(bossMovie) is { } shift)
                        {
                            // 2026-12-21 (4 players, Firefly): his bar carries a "FIREFLY" name label, which read backwards once
                            // flipped; such bars are moved to the mirrored spot unflipped. shift = the move in stage units that
                            // puts the strip as far from the pane's left edge as the left panes' is from their right edge.
                            tx += shift * at.S;
                        }
                        else
                        {
                            tx = 2f * mc - tx;
                            txs = -txs;
                            // 2026-12-21 (user: "they will all have name text try looking further even inside flash clips for
                            // individual names so they can be flipped accordingly"): the boss's name text is flipped back
                            // inside the mirrored bar so it reads normally
                            if (ext is RHudExtension nameExt && OptB("multiplayer_boss_4p_name_unflip", true))
                            {
                                BossNameUnflip(nameExt, i, true);
                            }
                        }
                        if (s_logged.Add($"boss4pmirror:{i}:{key}"))
                        {
                            Log(string.Format(CultureInfo.InvariantCulture, "P{0} boss bar ({1} players) mirrored about stage x {2:0.0}: x {3:0.0}, scale {4:0.0}", i + 1, Four ? 4 : 3, mc, tx, txs));
                        }
                    }
                    else if (Mp && !restore && piece.Name == "boss" && s_holdBossNames && ext is RHudExtension holdExt)
                    {
                        BossNameUnflip(holdExt, i, false); // debug hold: freeze the left panes' names too, unflipped
                    }
                    if (Math.Abs(F(di, "X") - tx) < 0.05f && Math.Abs(F(di, "Y") - ty) < 0.05f && Math.Abs(F(di, "XScale") - txs) < 0.05f && Math.Abs(F(di, "YScale") - tys) < 0.05f)
                    {
                        continue;
                    }
                    Set(di, "X", tx);
                    Set(di, "Y", ty);
                    Set(di, "XScale", txs);
                    Set(di, "YScale", tys);
                    foreach (var h in new[] { "hasX", "hasY", "hasXScale", "hasYScale" })
                    {
                        Set(di, h, true);
                    }
                    Call(top, "SetDisplayInfo", di);
                }
            }
        }
        catch (Exception e)
        {
            Log($"failed: {(e.InnerException ?? e).GetType().Name}: {(e.InnerException ?? e).Message}");
            s_next = now + 5000;
        }
    }

    // 2026-12-15 (user: Deathstroke's bar "is either not shown or off screen" for P2): every boss bar movie asks the HUD to
    // move it right for wide screens (AddAdjustMovie(Master.HealthBar0)), except Deathstroke's. The layout was
    // lined up on Bane's moved bar, so Deathstroke's sat too far left: P2's copy ended about 66 units left of their pane.
    // (Copperhead's was first listed here too, by mistake: moved twice, P1's bar went off the right edge of their pane.)
    // Read from the movies (unscaled units): the bar's middle is at 841.5 for Bane, 828 for Deathstroke, 903 for Copperhead.
    // The HUD's move is 145 units at 16:9. P1's bar gets it again after the layout has sized it, so there it is not scaled;
    // P2's copy gets it before being sized, so there it is scaled with the bar.
    private const float BaneBarMiddle = 841.5f;

    // 2026-12-15 (user: Copperhead's bar "mismatched on p1 too short"): the HUD moves a bar once, by 145 units at 16:9. If
    // the layout sized the bar before that, the move counts once; if after (the bar was already up when the HUD scripts
    // started, as after a checkpoint restart), it is enlarged with the bar. The layout was lined up with P1's moved after
    // sizing and P2's before, so a bar that went the other way is put back where it would have been. Measured from
    // HealthBar0, which sits at x 6 in Master in all of these movies until it is moved.
    private static readonly Dictionary<IntPtr, float> s_wideFix = new();
    private static readonly Dictionary<IntPtr, long> s_wideNext = new();

    private static float WideMoveFix(RHudExtension ext, int i, float scale, float move)
    {
        s_wideFix.TryGetValue(ext.Ptr, out var fix);
        var now = Environment.TickCount64;
        if (move <= 0f || scale < 1.05f || !SplitScreenBossBarSpan.Touchable || (s_wideNext.TryGetValue(ext.Ptr, out var next) && now < next))
        {
            return fix;
        }
        s_wideNext[ext.Ptr] = now + 500;
        try
        {
            if (ext.HostMovie is not BmSDK.GFxUI.GFxMoviePlayer hm || !hm.IsValid || !hm.bMovieIsOpen || hm.pMovie == 0)
            {
                return fix;
            }
            var bar = ext.LocalRootStringPath + ".Master.HealthBar0";
            if (hm.GetVariableObject(GameText.Of(bar), null) == null)
            {
                return fix;
            }
            var moved = (hm.GetVariableNumber(GameText.Of(bar + "._x")) - 6f) * scale;
            if (moved < move * 0.5f)
            {
                return fix; // not moved yet
            }
            var enlarged = moved > move * (1f + scale) / 2f;
            fix = i == 0 ? (enlarged ? -move * (scale - 1f) : 0f) : (enlarged ? 0f : move * (scale - 1f));
            s_wideFix[ext.Ptr] = fix;
            if (s_logged.Add($"widefix:{ext.Ptr}:{i}:{enlarged}"))
            {
                Log($"P{i + 1} '{ext.ExtensionPath}': the game moved this bar {moved:0.0} units (one move is {move:0.0}, enlarged with the bar: {enlarged}); corrected by {fix:0.0}");
            }
        }
        catch (Exception e)
        {
            if (s_logged.Add($"widefixfail:{ext.Ptr}"))
            {
                Log($"P{i + 1} boss bar: measuring its move failed: {e.GetType().Name}: {e.Message}");
            }
        }
        return fix;
    }
    // 2026-12-21 (user: line the side-mission boss bars up with the middle of the screen, 2 players only). The middle of each movie's
    // health strip (the coloured part, at full health), read from the movie files in unscaled units: Bane 840.2, Killer Croc 840.2,
    // Copperhead 902.7, Firefly 826.9. Deadshot, Lady Shiva, Anarky, Bird and Black Mask share one bar template
    // (strip 716.8..939, 222.3 wide): middle 827.9. Electrocutioner's own design: strip 718.1..935.8, middle 826.9.
    // BaneBarMiddle (841.5) was read a little differently, so each bar is placed by its distance from Bane's strip
    // (840.2), not by its raw middle. All of these movies ask for the wide-screen move (AddAdjustMovie), so only the
    // middle is corrected here. The generic strip sits 13.9 units lower than Bane's, which doesn't affect the join
    // across the panes: it's the same in both halves, as with Copperhead (14.9 lower).
    private const float BaneStripMiddle = 840.2f;
    private static readonly (string Movie, float Strip)[] s_sideBossStrips =
    {
        ("Boss_Deadshot", 827.9f),
        ("Boss_Shiva", 827.9f),
        ("Boss_Anarky", 827.9f),
        ("Boss_Bird", 827.9f),
        ("Boss_BlackMask", 827.9f),
        ("Boss_Electrocutioner", 826.9f),
        ("Boss_FireFly", 826.9f), // 2026-12-21 (user: "do it"): Firefly's strip measures like Electrocutioner's
    };

    private static float? SideBossMiddle(string path)
    {
        foreach (var (movie, strip) in s_sideBossStrips)
        {
            if (path.Contains(movie, StringComparison.OrdinalIgnoreCase))
            {
                return BaneBarMiddle - (BaneStripMiddle - strip);
            }
        }
        return null;
    }

    // 2026-12-21 (user: 3 players, P1's boss bar "tightly in the corner like p1's health bar", "same height as p1 health bar",
    // "an ultra wide like placement in the far corner for p1's extended camera"): P1's bar is placed by the "boss 1" entry
    // (s_mpDefaults), which was lined up on Lady Shiva's bar. Each boss movie draws its strip at its own spot, so every other
    // movie is moved by its strip's distance from Shiva's, keeping each bar's right end in the same corner. Strip right ends
    // (unscaled units, read from the movies): Deadshot/Shiva/Anarky/Bird/Black Mask template 939, Electrocutioner 935.8;
    // the others are their middle plus half the template's width (111.15). Deathstroke's own movie skips the game's
    // wide-screen move, so it is also moved by that. Option multiplayer_boss_<movie>_dx adds a per-movie nudge.
    private const float MpShivaStripRight = 939f;

    // 4 players, right-column panes: boss bar movies with a name label are moved instead of flipped (text stays readable).
    // Value = the move in stage units (measured on screen: 1 stage unit moves the bar 0.53 px of a 728 px pane; Firefly's
    // strip sits at 551..671 px on a left pane, so it moves 728 - 551 - 671 = -494 px). Option multiplayer_boss_4p_noflip_<movie>.
    private static float? Mp4NoFlip(string movie)
    {
        // 2026-12-21: no bar is left unflipped by default any more: every bar's name text is flipped back on its own
        // (BossNameUnflip). Firefly's unflipped move, if ever wanted again: multiplayer_boss_4p_noflip_Boss_FireFly = -926
        var v = OptF($"multiplayer_boss_4p_noflip_{movie}", float.NaN);
        return float.IsNaN(v) ? null : v;
    }

    // 2026-12-21: every boss bar movie (BM2HUD.Boss_*, read from the game's packages) carries its name in a text field
    // three unnamed clips down: Master.HealthBar0.(name holder at y -27 / -45).(clip).(text field). Flash names unnamed
    // clips instanceN at run time, with numbers that differ per movie, so the field is found by searching those names
    // (the holder sits above the bar, y < -5; its child and the field are numbered close to it). Once found, the field
    // is flipped about the middle of its letters, so inside the mirrored bar the name reads normally and stays in the
    // mirrored spot. Searched again if the clip goes away (the bar's intro re-places it).
    private sealed class BossName
    {
        public string Path = "";
        public float OrigX;
        public long NextSearch;
        public int Cursor;
        public int High;
        public string Done = "";
    }

    private static readonly Dictionary<IntPtr, BossName> s_bossNames = new();

    // debug "bossnamehold on|off" (testing only): names found are frozen on screen, on every pane, for screenshots
    internal static bool s_holdBossNames;

    private sealed class Finally(Action a) : IDisposable
    {
        public void Dispose() => a();
    }

    private static void BossNameUnflip(RHudExtension e, int i, bool on)
    {
        try
        {
            if (e.HostMovie is not BmSDK.GFxUI.GFxMoviePlayer m || !m.IsValid || !m.bMovieIsOpen)
            {
                return;
            }
            if (!s_bossNames.TryGetValue(e.Ptr, out var bn))
            {
                s_bossNames[e.Ptr] = bn = new BossName();
            }
            string V(string p) => m.GetVariableString(GameText.Of(p)).TakeText();
            bool Has(string p) => V(p + "._x") is { Length: > 0 } s && s != "undefined";
            static float N(string s) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : float.NaN;
            if (bn.Path.Length == 0 || !Has(bn.Path))
            {
                bn.Path = "";
                bn.Done = "";
                var now = Environment.TickCount64;
                if (!(on || s_holdBossNames) || now < bn.NextSearch)
                {
                    return;
                }
                // a slice of 400 names per call (the numbers grow as the HUD makes clips), so no single tick pays for it
                var bar = e.LocalRootStringPath + ".Master.HealthBar0";
                // the name only shows for a moment as the bar comes in, so the search wraps just past the highest clip
                // number seen under the bar (the holder is numbered after the bar's other clips) to come round quickly
                var from = bn.Cursor;
                bn.Cursor = from + 400 >= Math.Max(800, bn.High + 400) ? 0 : from + 400;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                using var timing = new Finally(() =>
                {
                    if (s_logged.Add($"bossname-slice:{i}"))
                    {
                        Log($"P{i + 1} boss name search: one slice of 400 names took {sw.Elapsed.TotalMilliseconds:0.00} ms");
                    }
                });
                for (var a = from; a < from + 400 && bn.Path.Length == 0; a++)
                {
                    var holder = $"{bar}.instance{a}";
                    var hy = N(V(holder + "._y"));
                    if (float.IsNaN(hy))
                    {
                        continue;
                    }
                    bn.High = Math.Max(bn.High, a);
                    if (!(hy < -5f) || !(N(V(holder + "._width")) > 1f))
                    {
                        continue;
                    }
                    for (var b = Math.Max(0, a - 60); b < a + 60 && bn.Path.Length == 0; b++)
                    {
                        var clip = $"{holder}.instance{b}";
                        if (!Has(clip))
                        {
                            continue;
                        }
                        for (var c = Math.Max(0, b - 60); c < b + 60; c++)
                        {
                            var field = $"{clip}.instance{c}";
                            if (V(field + ".text") is { Length: > 0 } t && t != "undefined" && Has(field))
                            {
                                bn.Path = field;
                                bn.OrigX = N(V(field + "._x"));
                                if (s_holdBossNames)
                                {
                                    // debug "bossnamehold": stop the name's clip so the name stays up for a screenshot
                                    m.GetVariableObject(GameText.Of(holder), null)?.Invoke(GameText.Of("stop"), new TArray<BmSDK.GFxUI.GFxMoviePlayer.FASValue>(0));
                                    m.GetVariableObject(GameText.Of(clip), null)?.Invoke(GameText.Of("stop"), new TArray<BmSDK.GFxUI.GFxMoviePlayer.FASValue>(0));
                                }
                                Log($"P{i + 1} boss name text found at {field[(e.LocalRootStringPath.ToString().Length + 1)..]} ('{t}', x {bn.OrigX:0.0})");
                                break;
                            }
                        }
                    }
                }
                if (bn.Path.Length == 0)
                {
                    return;
                }
            }
            var xs = N(V(bn.Path + "._xscale"));
            if (!on)
            {
                if (xs < 0f)
                {
                    m.SetVariableNumber(GameText.Of(bn.Path + "._xscale"), -xs);
                    m.SetVariableNumber(GameText.Of(bn.Path + "._x"), bn.OrigX);
                }
                bn.Done = "";
                return;
            }
            // the letters' middle in the field: right-aligned (all the boss names) W - 2 - textWidth / 2; left 2 + tw / 2;
            // centred W / 2 (2 px Flash gutter). Flipped about it: _x = original _x + 2 * middle.
            var w = N(V(bn.Path + "._width"));
            var tw = N(V(bn.Path + ".textWidth"));
            var html = V(bn.Path + ".htmlText").ToUpperInvariant();
            if (float.IsNaN(w) || float.IsNaN(tw))
            {
                return;
            }
            var mid = html.Contains("ALIGN=\"LEFT\"") ? 2f + tw / 2f : html.Contains("ALIGN=\"CENTER\"") ? w / 2f : w - 2f - tw / 2f;
            var nx = bn.OrigX + 2f * mid;
            var state = $"{nx:0.0}";
            if (bn.Done == state && xs < 0f)
            {
                return;
            }
            m.SetVariableNumber(GameText.Of(bn.Path + "._xscale"), -Math.Abs(float.IsNaN(xs) ? 100f : xs));
            m.SetVariableNumber(GameText.Of(bn.Path + "._x"), nx);
            bn.Done = state;
            Log(string.Format(CultureInfo.InvariantCulture, "P{0} boss name text flipped back (field width {1:0.0}, letters {2:0.0}, {3}): x {4:0.0} -> {5:0.0}",
                i + 1, w, tw, html.Contains("ALIGN=\"LEFT\"") ? "left" : html.Contains("ALIGN=\"CENTER\"") ? "centred" : "right-aligned", bn.OrigX, nx));
        }
        catch (Exception ex)
        {
            if (s_logged.Add($"bossname-fail:{i}"))
            {
                Log($"P{i + 1} boss name flip failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static readonly Dictionary<IntPtr, (long At, float Value)> s_shortfall = new();

    // How much less wide-screen move P1's bar got than another player's copy of it (0 if unknown). Read twice a second.
    private static float MoveShortfall(RHudExtension p1Bar)
    {
        var now = Environment.TickCount64;
        if (s_shortfall.TryGetValue(p1Bar.Ptr, out var c) && now - c.At < 500)
        {
            return c.Value;
        }
        var value = c.Value;
        try
        {
            if (p1Bar.HostMovie is BmSDK.GFxUI.GFxMoviePlayer pm && pm.IsValid && pm.bMovieIsOpen && pm.pMovie != 0)
            {
                var path = p1Bar.ExtensionPath.ToString();
                foreach (var e in s_exts)
                {
                    if (!e.IsValid || e is not RHudExtension o || o.Ptr == p1Bar.Ptr || PlayerOf(o) <= 0 || o.GetType() != p1Bar.GetType()
                        || o.ExtensionPath.ToString() != path || !BossInSlot(o)
                        || o.HostMovie is not BmSDK.GFxUI.GFxMoviePlayer om || !om.IsValid || !om.bMovieIsOpen || om.pMovie == 0)
                    {
                        continue;
                    }
                    var mine = pm.GetVariableNumber(GameText.Of(p1Bar.LocalRootStringPath + ".Master.HealthBar0._x"));
                    var theirs = om.GetVariableNumber(GameText.Of(o.LocalRootStringPath + ".Master.HealthBar0._x"));
                    // only once the game has moved both (a bar not yet moved reads its unmoved spot)
                    value = theirs > 50f && mine > 50f ? Math.Max(0f, theirs - mine) : value;
                    if (value > 0.5f && s_logged.Add($"shortfall:{p1Bar.Ptr}:{(int)value}"))
                    {
                        Log($"P1 boss bar '{path}': the game's wide-screen move inside it is {value:0.0} units short of P{PlayerOf(o) + 1}'s ({mine:0.0} against {theirs:0.0}); made up");
                    }
                    break;
                }
            }
        }
        catch
        {
        }
        s_shortfall[p1Bar.Ptr] = (now, value);
        return value;
    }

    // Deathstroke's own bar (DeathstrokeHUD.HUD), not the side-mission movies that also use his bar class (Shiva, Deadshot)
    private static bool IsDeathstrokeOwnMovie(RHudExtension ext) =>
        ext.GetType().Name == "MHudExtensionDeathstroke" && SideBossMiddle(ext.ExtensionPath.ToString()) == null;

    // Measured in game with 3 players (2026-12-21), from each movie's strip in P2's pane against Shiva's: "right" is the strip's
    // right end, "low" how much lower than Shiva's strip it is drawn (negative = higher), both in unscaled units.
    private static float MpP1BossShift(RHudExtension ext, float scale, out float dy)
    {
        var path = ext.ExtensionPath.ToString();
        float right;
        var low = 0f;
        var missing = false;
        if (path.Contains("Boss_FireFly", StringComparison.OrdinalIgnoreCase))
        {
            right = MpShivaStripRight + 2f; // strip 1 px right of Shiva's in P2's pane, drawn 7 px (12.5 units) higher
            low = -12.5f;
        }
        else if (path.Contains("Boss_Electrocutioner", StringComparison.OrdinalIgnoreCase))
        {
            right = 935.8f;
        }
        else if (SideBossMiddle(path) != null)
        {
            right = 939f;
        }
        else if (path.Contains("Boss_Copperhead", StringComparison.OrdinalIgnoreCase))
        {
            // measured in game (3 players): her bar's right end is 32 units right of Shiva's, not her strip middle + 111
            right = MpShivaStripRight + 32f;
        }
        else if (IsDeathstrokeOwnMovie(ext))
        {
            // measured on P1's pane: 76 px (141 units) left of Shiva's (the wide-screen move it skips), 2 px lower
            right = MpShivaStripRight;
            low = 4f;
            missing = true;
        }
        else if (path.Contains("Boss_Bane", StringComparison.OrdinalIgnoreCase) || path.Contains("Boss_KillerCroc", StringComparison.OrdinalIgnoreCase))
        {
            // measured on P1's pane: 3 units right of Shiva's, 7 px (13 units) higher; Killer Croc's measured the same
            right = MpShivaStripRight + 3f;
            low = -13f;
        }
        else
        {
            right = BaneStripMiddle + 111.15f; // Killer Croc and any other
        }
        var movie = path.Substring(path.LastIndexOf('.') + 1);
        var nudge = OptF($"multiplayer_boss_{movie}_dx", 0f);
        var dx = (MpShivaStripRight - right) * scale + nudge;
        if (missing)
        {
            dx += OptF("multiplayer_boss_deathstroke_move", 141f) * scale;
        }
        // 2026-12-21 (Firefly, 3 players): the game's wide-screen move inside the bar (Master.HealthBar0._x) was 54 units
        // smaller on P1's bar one time than another (96.55 against 150.9), putting it 29 px short of the corner. The copies
        // in the 16:9 panes always get the full move, which is what the spots above were measured with, so any shortfall
        // on P1's bar is made up here.
        if (!missing)
        {
            dx += MoveShortfall(ext) * scale;
        }
        dy = -low * scale + OptF($"multiplayer_boss_{movie}_dy", 0f);
        if (s_logged.Add($"mpboss:{ext.Ptr}"))
        {
            Log($"P1 boss bar '{path}' (3-4 players): moved by {dx:0.0}, {dy:0.0} so it sits where Shiva's does");
        }
        return dx;
    }

    private static float UnshiftedBossBar(RHudExtension ext, int i, float scale)
    {
        var vp = new Vector2();
        Game.GetGameViewportClient().GetViewportSize(out vp);
        var move = vp.Y > 0f && vp.X / vp.Y > 1.4f ? (vp.X - vp.Y / 0.75f) / 2f * 0.85f / (vp.Y / 768f) : 0f;
        float middle;
        var missing = false; // the movie never asks for the wide-screen move
        var sideMiddle = SideBossMiddle(ext.ExtensionPath.ToString());
        // 2026-12-21 (seen in game): Lady Shiva's real bar is an MHudExtensionDeathstroke named 'ShivaHUD' with the
        // BM2HUD.Boss_Shiva movie. That movie asks for the wide-screen move, so only Deathstroke's own movie counts as missing it.
        if (sideMiddle is { } side)
        {
            middle = side; // side-mission bars (whatever class carries them): they ask for the move, so only centred here
        }
        else if (ext.GetType().Name == "MHudExtensionDeathstroke")
        {
            middle = 828f;
            missing = true;
        }
        else if (ext.ExtensionPath.ToString().Contains("Boss_Copperhead", StringComparison.OrdinalIgnoreCase))
        {
            middle = 903f; // her movie does ask for the move (checked again 2026-12-15): only centred here
        }
        else
        {
            return WideMoveFix(ext, i, scale, move);
        }
        var dx = (!missing ? 0f : i == 0 ? move : move * scale) + (BaneBarMiddle - middle) * scale;
        if (s_logged.Add($"unshifted:{ext.Ptr}:{i}"))
        {
            Log($"P{i + 1} {ext.GetType().Name} '{ext.ExtensionPath}': moved by {dx:0.0} to line up with the other boss bars (wide-screen move added: {missing})");
        }
        return missing ? dx : dx + WideMoveFix(ext, i, scale, move);
    }

    // Stage-unit shift that puts something on player i's HUD at the same screen spot as on P1's. Each HUD movie is
    // fitted into its pane at the same scale (show-all, top-aligned), so the shift is the panes' screen distance in
    // stage units: side by side panes give X = -1280.
    private static (float X, float Y)? Linked(int i)
    {
        var engine = Game.GetEngine();
        if (engine.GamePlayers.Count <= i || engine.GamePlayers[0] is not { } a || engine.GamePlayers[i] is not { } b)
        {
            return null;
        }
        var vp = new Vector2();
        Game.GetGameViewportClient().GetViewportSize(out vp);
        var w = a.Size.X * vp.X;
        var h = a.Size.Y * vp.Y;
        var s = MathF.Min(w / 1280f, h / 720f);
        if (s <= 0f)
        {
            return null;
        }
        return ((a.Origin.X - b.Origin.X) * vp.X / s, (a.Origin.Y - b.Origin.Y) * vp.Y / s);
    }

    // Stage units that make one screen pixel across: the HUD stage is fitted into the pane at s = min(w/1280, h/720)
    // pixels per unit, so one pixel is 1/s units (about 1.33 at 1920x1080 side by side).
    private static float PixelX()
    {
        try
        {
            var engine = Game.GetEngine();
            if (engine.GamePlayers.Count > 0 && engine.GamePlayers[0] is { } a)
            {
                var vp = new Vector2();
                Game.GetGameViewportClient().GetViewportSize(out vp);
                var s = MathF.Min(a.Size.X * vp.X / 1280f, a.Size.Y * vp.Y / 720f);
                if (s > 0f)
                {
                    return 1f / s;
                }
            }
        }
        catch
        {
        }
        return 1f;
    }

    private static bool OnScreen(int piece) =>
        s_seenAt.TryGetValue(Pieces[piece].Name, out var t) && Environment.TickCount64 - t < 2000;

    public override void OnKeyDown(Keys key)
    {
        try
        {
            if (KeysOn && (SplitScreenHudMode.CoOp || SplitScreenHudMode.Multiplayer))
            {
                // Only while some placeable piece the keys work on is on screen; stay on one that is.
                var any = false;
                for (var k = 0; k < Pieces.Length; k++)
                {
                    any |= Editable(k) && OnScreen(k);
                }
                if (any)
                {
                    if (!Editable(s_piece) || !OnScreen(s_piece))
                    {
                        for (var k = 0; k < Pieces.Length; k++)
                        {
                            if (Editable(k) && OnScreen(k)) { s_piece = k; break; }
                        }
                    }
                    HandleKey(key);
                }
            }
        }
        catch (Exception e)
        {
            Log($"key failed: {e.GetType().Name}: {e.Message}");
        }
        base.OnKeyDown(key);
    }

    // ---- saved positions (hud_presets.txt beside mod.toml), read fresh on each press so edits to the file count
    private static int s_preset = -1;

    private static void NextPreset()
    {
        try
        {
            var path = FilePath == null ? null : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(FilePath)!, PresetFile);
            if (path == null || !System.IO.File.Exists(path))
            {
                Log("no hud_presets.txt to switch positions from");
                return;
            }
            var names = new List<string>();
            var rows = new List<string[]>();
            foreach (var line in System.IO.File.ReadAllLines(path))
            {
                var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length < 6 || p[0].StartsWith('#'))
                {
                    continue;
                }
                rows.Add(p);
                if (!names.Contains(p[0]))
                {
                    names.Add(p[0]);
                }
            }
            if (names.Count == 0)
            {
                Log("hud_presets.txt has no saved positions");
                return;
            }
            s_preset = (s_preset + 1) % names.Count;
            var name = names[s_preset];
            foreach (var p in rows)
            {
                if (p[0] != name)
                {
                    continue;
                }
                var at = At(p[1], int.Parse(p[2], CultureInfo.InvariantCulture) - 1);
                at.X = float.Parse(p[3], CultureInfo.InvariantCulture);
                at.Y = float.Parse(p[4], CultureInfo.InvariantCulture);
                at.S = float.Parse(p[5], CultureInfo.InvariantCulture);
            }
            Save();
            Log($"saved position '{name}' ({s_preset + 1} of {names.Count}): {Describe()}");
        }
        catch (Exception e)
        {
            Log($"switching to a saved position failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private static void HandleKey(Keys key)
    {
        if (LockedPlayer >= 0)
        {
            s_player = LockedPlayer;
        }
        var piece = Pieces[s_piece];
        if (Four)
        {
            HandleKeyFour(key, piece.Name, piece.Label);
            return;
        }
        // locked pieces: one placement (P1's) moves every player's copy (user 2026-12-12: the level up prompt is already
        // centred on both HUDs, move both together)
        var at = At(piece.Name, Mp || P2Only(piece.Name) ? s_player : Locked(piece.Name) ? 0 : s_player);
        var noSide = NoSideways(piece.Name) && s_player == 0;
        var sstep = s_fine ? 0.02f : 0.05f;
        switch (key)
        {
            case Keys.F6:
                NextPreset();
                return;
            case Keys.F9:
                for (var k = 1; k <= Pieces.Length; k++)
                {
                    var n = (s_piece + k) % Pieces.Length;
                    if (Editable(n) && OnScreen(n)) { s_piece = n; break; }
                }
                Log($"now placing the {Pieces[s_piece].Label} for P{s_player + 1}");
                return;
            case Keys.OemSemicolon: // ; (not F10: that opens the BmSDK menu)
                if (!Mp && Locked(piece.Name) && !P2Only(piece.Name))
                {
                    Log($"the {piece.Label} moves for both players together");
                    return;
                }
                s_player = LockedPlayer >= 0 ? LockedPlayer : (s_player + 1) % Math.Max(2, Game.GetEngine().GamePlayers.Count);
                Log($"now placing the {piece.Label} for P{s_player + 1}");
                return;
            case Keys.End: // 2026-12-14 (user): End is the one step key (no numpad / or * on the user's keyboard): small = 1 pixel
                           // moves and 0.02 size steps, big = 50 pixel moves and 0.05 size steps
                s_bigMove = !s_bigMove;
                s_fine = !s_bigMove;
                Log($"steps {(s_bigMove ? "big (50 pixels, size 0.05)" : "small (1 pixel, size 0.02)")}");
                return;
            // left / right: one screen pixel per press (2026-12-11, for lining the two boss bars up exactly)
            case Keys.Oemcomma when !noSide: at.X -= MoveStep(); break;
            case Keys.OemQuestion when !noSide: at.X += MoveStep(); break;
            case Keys.Oemcomma:
            case Keys.OemQuestion:
                Log($"the {piece.Label} does not move sideways");
                return;
            // up / down: one screen pixel per press, always (user 2026-12-11: "every step pixel steps").
            // Down is ] (2026-12-12; ' opens the game's console)
            case Keys.OemOpenBrackets: at.Y -= MoveStep(); break;
            case Keys.OemCloseBrackets: at.Y += MoveStep(); break;
            case Keys.Add: at.S = MathF.Min(3f, at.S + sstep); break;
            case Keys.Subtract: at.S = MathF.Max(0.1f, at.S - sstep); break;
            case Keys.OemMinus: at.X = 0f; at.Y = 0f; at.S = 1f; break;
            default: return;
        }
        Save();
        Log(string.Format(CultureInfo.InvariantCulture, "P{0} {1} now {2},{3} x{4:0.##}", s_player + 1, piece.Label, at.X, at.Y, at.S));
    }

    // 4 players: F9 = next piece (LEVEL UP / critical strike); End = small / big steps; F6 = saved positions.
    // LEVEL UP: [ and ] move it up / down on P1's and P2's HUDs together. Critical strike: see HandleCriticalFour.
    private static void HandleKeyFour(Keys key, string name, string label)
    {
        if (name is "critical" or "combo" && key is not (Keys.F6 or Keys.F9 or Keys.End))
        {
            HandleCriticalFour(key, name, label);
            return;
        }
        float dy;
        switch (key)
        {
            case Keys.F6:
                NextPreset();
                return;
            case Keys.F9:
                for (var k = 1; k <= Pieces.Length; k++)
                {
                    var n = (s_piece + k) % Pieces.Length;
                    if (Editable(n) && OnScreen(n)) { s_piece = n; break; }
                }
                Log(Pieces[s_piece].Name is "critical" or "combo"
                    ? (OptB("hud_4p_bottom_tool", true)
                        ? $"now placing the {Pieces[s_piece].Label}s for P3 and P4 (bottom) together"
                        : $"now placing the {Pieces[s_piece].Label}s for {(s_critSide == 0 ? "P1 and P3 (left)" : "P2 and P4 (right)")} together (; switches side)")
                    : $"now placing the {Pieces[s_piece].Label}s for P1 and P2 together (up / down)");
                return;
            case Keys.End:
                s_bigMove = !s_bigMove;
                s_fine = !s_bigMove;
                Log($"steps {(s_bigMove ? "big (50 pixels)" : "small (1 pixel)")}");
                return;
            case Keys.OemOpenBrackets: dy = -MoveStep(); break;
            case Keys.OemCloseBrackets: dy = MoveStep(); break;
            case Keys.Oemcomma:
            case Keys.OemQuestion:
            case Keys.Add:
            case Keys.Subtract:
            case Keys.OemMinus:
            case Keys.OemSemicolon:
                Log($"4 players: the {label}s move up and down only, for P1 and P2 together");
                return;
            default:
                return;
        }
        var parts = new List<string>();
        foreach (var p in s_topPlayers)
        {
            var at = At(name, p);
            at.Y += dy;
            parts.Add(string.Format(CultureInfo.InvariantCulture, "P{0} {1},{2}", p + 1, at.X, at.Y));
        }
        Save();
        Log($"{label}s: {string.Join("; ", parts)}");
    }

    // Critical strike with 4 players: ; switches between the left side (P1 + P3) and the right side (P2 + P4); , / move it
    // sideways, [ ] up / down, numpad + - size, - (minus) back to the game's spot; every change goes to both players of
    // that side. Each side's two players keep one shared placement (the first one's values are written to both).
    private static void HandleCriticalFour(Keys key, string name, string label)
    {
        if (OptB("hud_4p_bottom_tool", true))
        {
            HandleBottomFour(key, name, label);
            return;
        }
        var pair = CritPair;
        var lead = At(name, pair[0]);
        var sstep = s_fine ? 0.02f : 0.05f;
        // 2026-12-17 (user: "we need just the critical strike up and down"): sideways, size and reset only for the combo meter
        if (name == "critical" && key is Keys.Oemcomma or Keys.OemQuestion or Keys.Add or Keys.Subtract or Keys.OemMinus)
        {
            Log("4 players: the critical strikes move up and down only");
            return;
        }
        switch (key)
        {
            case Keys.OemSemicolon:
                s_critSide = 1 - s_critSide;
                Log($"now placing the {label}s for {(s_critSide == 0 ? "P1 and P3 (left)" : "P2 and P4 (right)")}");
                return;
            case Keys.Oemcomma: lead.X -= MoveStep(); break;
            case Keys.OemQuestion: lead.X += MoveStep(); break;
            case Keys.OemOpenBrackets: lead.Y -= MoveStep(); break;
            case Keys.OemCloseBrackets: lead.Y += MoveStep(); break;
            case Keys.Add: lead.S = MathF.Min(3f, lead.S + sstep); break;
            case Keys.Subtract: lead.S = MathF.Max(0.1f, lead.S - sstep); break;
            case Keys.OemMinus: lead.X = 0f; lead.Y = 0f; lead.S = 1f; break;
            default: return;
        }
        var other = At(name, pair[1]);
        other.X = lead.X;
        other.Y = lead.Y;
        other.S = lead.S;
        Save();
        Log(string.Format(CultureInfo.InvariantCulture, "{0}s P{1} + P{2}: {3},{4} x{5:0.##}", label, pair[0] + 1, pair[1] + 1, lead.X, lead.Y, lead.S));
    }

    // 2026-12-17 (user: "the upper panes (p1 and p2) are now finished and I now need to sync bottom (p3 and p4's) combat
    // strikes and combo meter"): P3 and P4 (the bottom panes) move together; P1 and P2 are left alone. Each keeps its own
    // spot and the step is added to both (their x values are in different frames, left vs right pane).
    //  - critical strike: [ ] up / down only.
    //  - combo meter: [ ] up / down and numpad + - size together; , / move them sideways mirrored (both outwards / both
    //    inwards: , = P3 left + P4 right, / = P3 right + P4 left), so the two stay symmetrical; - (minus) = the game's spot.
    private static void HandleBottomFour(Keys key, string name, string label)
    {
        var p3 = At(name, 2);
        var p4 = At(name, 3);
        var step = MoveStep();
        var sstep = s_fine ? 0.02f : 0.05f;
        if (name == "critical" && key is not (Keys.OemOpenBrackets or Keys.OemCloseBrackets))
        {
            Log("4 players: the bottom critical strikes move up and down only ([ and ])");
            return;
        }
        switch (key)
        {
            case Keys.OemSemicolon:
                Log("4 players: the tool moves P3 and P4 together (the top panes are finished)");
                return;
            case Keys.OemOpenBrackets: p3.Y -= step; p4.Y -= step; break;
            case Keys.OemCloseBrackets: p3.Y += step; p4.Y += step; break;
            case Keys.Oemcomma: p3.X -= step; p4.X += step; break;
            case Keys.OemQuestion: p3.X += step; p4.X -= step; break;
            case Keys.Add: p3.S = MathF.Min(3f, p3.S + sstep); p4.S = MathF.Min(3f, p4.S + sstep); break;
            case Keys.Subtract: p3.S = MathF.Max(0.1f, p3.S - sstep); p4.S = MathF.Max(0.1f, p4.S - sstep); break;
            case Keys.OemMinus: p3.X = p3.Y = p4.X = p4.Y = 0f; p3.S = p4.S = 1f; break;
            default: return;
        }
        Save();
        Log(string.Format(CultureInfo.InvariantCulture, "{0}s P3 + P4: P3 {1},{2} x{3:0.##}; P4 {4},{5} x{6:0.##}",
            label, p3.X, p3.Y, p3.S, p4.X, p4.Y, p4.S));
    }
}
