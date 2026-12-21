using System.Reflection;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.GFxUI;

namespace Etkramer.SplitScreen.Rendering;

// Arkham Origins port: moves every player's health bar and combo counter into the upper-left box of their pane.
// The health module's root clip "HealthAndXPMaster" holds the health bar, the combo counter ("Combo"), the critical-strike text and the XP
// bonus counters, so moving that one clip keeps them together. Both players get the same shift. The shift is in HUD stage
// units (1280x720), so it scales with the pane. The level-up clip is a separate root clip and is not touched.
// The combo counter ("Combo" inside HealthAndXPMaster) is then moved on its own into the right-hand box of the pane, and the
// Shock Gloves energy indicator (Batman only, otherwise cut off by the left edge) is moved right so it is fully visible.
// Hidden options (HUD stage units, + = right / down): health_offset_x (130), health_offset_y (-72), combo_offset_x (890),
// combo_offset_y (45), shock_offset_x (90), shock_offset_y (0).
[Script]
public sealed class SplitScreenHealthHud : Script
{
    private static readonly Dictionary<(IntPtr, string), (float X, float Y)> s_orig = new();
    private static readonly HashSet<IntPtr> s_logged = new();
    private static readonly List<RHudExtensionHealth> s_exts = new();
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

    public override void OnTick()
    {
        try
        {
            var now = Environment.TickCount64;
            if (now >= s_nextRun && (SplitScreenHudMode.CoOp || SplitScreenHudMode.Multiplayer || SplitScreenHudMode.Restoring))
            {
                s_nextRun = now + 250;
                Apply(now);
            }
        }
        catch (Exception e)
        {
            if (s_logged.Add(IntPtr.Zero))
            {
                ModLog.Write($"HealthHud: failed: {(e.InnerException ?? e).GetType().Name}: {(e.InnerException ?? e).Message}");
            }
        }

        base.OnTick();
    }

    private static void Shift(object clip, IntPtr key, string tag, float dx, float dy, string label)
    {
        var di = Call(clip, "GetDisplayInfo");
        if (di == null)
        {
            return;
        }
        var x = Convert.ToSingle(Get(di, "X"));
        var y = Convert.ToSingle(Get(di, "Y"));
        if (!s_orig.TryGetValue((key, tag), out var o))
        {
            o = (x, y);
            s_orig[(key, tag)] = o;
            ModLog.Write($"HealthHud: {label} at X={x} Y={y}; shifting by ({dx},{dy})");
        }

        var tx = o.X + dx;
        var ty = o.Y + dy;
        if (Math.Abs(x - tx) < 0.05f && Math.Abs(y - ty) < 0.05f)
        {
            return;
        }
        Set(di, "X", tx);
        Set(di, "Y", ty);
        Set(di, "hasX", true);
        Set(di, "hasY", true);
        Call(clip, "SetDisplayInfo", di);
    }

    // Batman's Shock Gloves energy indicator is its own HUD extension, drawn against the left edge of the pane (half cut off).
    private static void ApplyShockGloves()
    {
        foreach (var player in Game.GetEngine().GamePlayers)
        {
            var hud = (player.Actor as RPlayerController)?.HudMovieNew;
            if (hud == null)
            {
                continue;
            }
            var sg = Get(hud, "ShockGlovesEnergyMovie");
            if (sg == null)
            {
                continue;
            }
            var key = (IntPtr)(Get(sg, "Ptr") ?? IntPtr.Zero);
            var root = Get(sg, "LocalRootCached");
            if (root == null)
            {
                if (s_logged.Add(key))
                {
                    ModLog.Write($"HealthHud: ShockGlovesEnergyMovie is {sg.GetType().Name} and has no LocalRootCached; not moved");
                }
                continue;
            }
            var two = SplitScreenHudMode.CoOp;
            if (!two && !SplitScreenHudMode.Restoring)
            {
                continue; // multiplayer: left to the game (see Apply)
            }
            Shift(root, key, "shock", two ? Opt("shock_offset_x", 90f) : 0f, two ? Opt("shock_offset_y", 0f) : 0f, $"ShockGlovesEnergyMovie ({sg.GetType().Name}) root");
        }
    }

    // ---- option health_always_shown (user 2026-12-11 as a test; 2026-12-12 made a release feature, default on): in split
    // screen (two players) every player's health bar stays up instead of fading out outside combat. The game's own hide
    // goes through SetVisibilityPrivate(false); that is turned into true, and a bar that is down anyway is asked up with
    // ShowHealthBar(true). With one player the game's own fading is left alone.
    private static bool s_keepLogged;

    private static bool AlwaysShown()
    {
        try
        {
            if (!SplitScreenHudMode.CoOp && !SplitScreenHudMode.Multiplayer)
            {
                return false; // 2026-12-12: any split screen (also 3-4 players, user: for placing P1's display)
            }
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            // 2026-12-17: off by default (user: remove the always-on health; the bars now mirror each other instead,
            // SplitScreenHudMirror.HealthVisible)
            return opts != null && opts.TryGetValue("health_always_shown", out var v) && Convert.ToBoolean(v);
        }
        catch
        {
            return false;
        }
    }

    [Redirect(typeof(RHudExtensionHealth), nameof(RHudExtensionHealth.SetVisibilityPrivate))]
    private static void SetVisibilityRedirect(RHudExtensionHealth self, bool visible)
    {
        self.SetVisibilityPrivate(AlwaysShown() || SplitScreenHudMirror.HealthVisible(self, visible));
    }

    // ---- test option combo_always_shown (user 2026-12-11, for placing the combo meter): while the game has no combo going
    // for that player (its last number under 2), the meter is sent combo_test_number (default 8) every second so it stays up.
    // Real combos show as usual. The game's own SetCombo calls are logged ("HealthHud: update ... SetCombo").
    private static readonly Dictionary<IntPtr, int> s_gameCombo = new();
    private static readonly Dictionary<IntPtr, long> s_nextComboPush = new();
    private static bool s_pushingCombo;

    private static bool ComboAlwaysShown()
    {
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            return opts != null && opts.TryGetValue("combo_always_shown", out var v) && Convert.ToBoolean(v);
        }
        catch
        {
            return false;
        }
    }

    [Redirect(typeof(RHudExtensionHealth), nameof(RHudExtensionHealth.SetCombo))]
    private static void SetComboRedirect(RHudExtensionHealth self, int n, bool b)
    {
        if (!s_pushingCombo)
        {
            s_gameCombo[self.Ptr] = n;
            Upd(self, "SetCombo", $"{n} {b}");
        }
        self.SetCombo(n, b);
    }

    // ---- option hud_force_shown (user 2026-12-17, for placing the 4-player HUD): on every player's HUD the LEVEL UP prompt,
    // the combo meter (as combo_always_shown) and the critical strike text are kept up. LEVEL UP: ShowLevelUp(true) whenever
    // it is down, with its sound off. Critical strike: ShowCritical() again every critical_test_interval ms (default 1500;
    // it plays and fades on its own). Turn off when placing is done.
    private static readonly Dictionary<IntPtr, long> s_nextCritical = new();
    private static readonly HashSet<IntPtr> s_forceLogged = new();

    private static bool ForceShown()
    {
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            return opts != null && opts.TryGetValue("hud_force_shown", out var v) && Convert.ToBoolean(v);
        }
        catch
        {
            return false;
        }
    }

    private static void KeepLevelUpAndCritical(RHudExtensionHealth ext, long now)
    {
        if (!ForceShown() || !Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled)
        {
            return;
        }
        try
        {
            if (!ext.bLevelUpVisible || !ext.bLevelUpActuallyDisplayed)
            {
                var quiet = ext.bSurpressLevelupSound;
                ext.bSurpressLevelupSound = true;
                ext.ShowLevelUpTrigger(true);
                ext.ShowLevelUp(true);
                ext.bSurpressLevelupSound = quiet;
            }
            if (!s_nextCritical.TryGetValue(ext.Ptr, out var t) || now >= t)
            {
                s_nextCritical[ext.Ptr] = now + (long)Opt("critical_test_interval", 1500f);
                ext.ShowCritical();
            }
            if (s_forceLogged.Add(ext.Ptr))
            {
                ModLog.Write($"HealthHud: hud_force_shown: LEVEL UP, combo and critical strike kept up on side {Get(ext, "PlayerSideIndex")}");
            }
        }
        catch (Exception e)
        {
            if (s_forceLogged.Add(IntPtr.Zero))
            {
                ModLog.Write($"HealthHud: forcing LEVEL UP / critical failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private static void KeepCombo(RHudExtensionHealth ext, long now)
    {
        if (!ComboAlwaysShown() && !ForceShown())
        {
            return;
        }
        if (s_gameCombo.TryGetValue(ext.Ptr, out var g) && g >= 2)
        {
            return; // a real combo is showing
        }
        if (s_nextComboPush.TryGetValue(ext.Ptr, out var t) && now < t)
        {
            return;
        }
        s_nextComboPush[ext.Ptr] = now + 1000;
        s_pushingCombo = true;
        try
        {
            ext.SetCombo((int)Opt("combo_test_number", 8f), false);
        }
        catch (Exception e)
        {
            UpdLog($"forcing the combo meter failed ({e.GetType().Name}: {e.Message})");
        }
        finally
        {
            s_pushingCombo = false;
        }
    }

    // ---- level up prompt search (user 2026-12-12: WallClimb is probably the XP shown after a fight, not LEVEL UP).
    // ShowLevelUp / ShowLevelUpTrigger are logged, and at that moment and 1 s later a wide list of likely clip names is
    // tried under the HUD root and HealthAndXPMaster; every one that exists is logged with its visibility, place and
    // text ("HealthHud: level up probe ..."). WallClimb's text is logged too.
    private static readonly Dictionary<IntPtr, long> s_probeAt = new();
    private static int s_probeLogs;

    private static readonly string[] s_probeNames =
    {
        "LevelUp", "LevelUP", "levelUp", "Levelup", "LevelUpMC", "LevelUp_MC", "LevelUpMaster", "LevelUpHolder", "LevelUpPrompt",
        "LevelUpText", "LevelUpTrigger", "LevelUpReminder", "LevelUpIndicator", "LevelUpIcon", "LevelUpBanner", "LevelUpAnim",
        "LevelUpButton", "LevelUpNotify", "LevelUpNotification", "UpgradeAvailable", "Upgrade", "Upgrades", "UpgradePrompt",
        "UpgradeReminder", "UpgradeIcon", "WayneTech", "WayneTechPrompt", "Prompt", "Prompts", "ButtonPrompt", "Trigger",
        "XP", "XPBar", "XPMaster", "XPMeter", "XPText", "XPAward", "XPAwards", "XPPopup", "Level", "LevelText", "LevelNum",
        "Rank", "Points", "Experience", "ExperienceBar", "Notify", "Notification", "Reminder", "Icon", "Button", "Title",
        "Alert", "Message", "Info", "Bar", "Main", "Content", "Holder", "Container", "mc", "Anim",
    };

    [Redirect(typeof(RHudExtensionHealth), nameof(RHudExtensionHealth.ShowLevelUp))]
    private static void ShowLevelUpRedirect(RHudExtensionHealth self, bool show)
    {
        // 2026-12-17: with hud_force_shown the game's own hide (it called ShowLevelUp(False) right after every forced show,
        // 2000 times a run, so the prompt never stayed up) is turned into a show, and nothing is logged
        if (ForceShown())
        {
            self.ShowLevelUp(true);
            return;
        }
        self.ShowLevelUp(show);
        LevelUpCalled(self, $"ShowLevelUp({show})", show);
    }

    [Redirect(typeof(RHudExtensionHealth), nameof(RHudExtensionHealth.ShowLevelUpTrigger))]
    private static void ShowLevelUpTriggerRedirect(RHudExtensionHealth self, bool show)
    {
        if (ForceShown())
        {
            self.ShowLevelUpTrigger(true);
            return;
        }
        self.ShowLevelUpTrigger(show);
        LevelUpCalled(self, $"ShowLevelUpTrigger({show})", show);
    }

    private static void LevelUpCalled(RHudExtensionHealth self, string what, bool show)
    {
        try
        {
            if (s_probeLogs < ModLog.Cap(400))
            {
                ModLog.Write($"HealthHud: level up: {what} on side {Get(self, "PlayerSideIndex")}");
            }
            if (show)
            {
                ProbeLevelUp(self, "at the call");
                s_probeAt[self.Ptr] = Environment.TickCount64 + 1000;
            }
        }
        catch (Exception e)
        {
            ModLog.Write($"HealthHud: level up probe failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private static void ProbeLevelUpLater(RHudExtensionHealth ext, long now)
    {
        if (s_probeAt.TryGetValue(ext.Ptr, out var t) && now >= t)
        {
            s_probeAt.Remove(ext.Ptr);
            ProbeLevelUp(ext, "1 s later");
        }
    }

    private static string ClipText(BmSDK.GFxUI.GFxObject g)
    {
        foreach (var path in new[] { "", "Title.Label", "Label", "Text", "Title", "Title.Text", "txt", "Value" })
        {
            try
            {
                var o = g;
                foreach (var n in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
                {
                    o = o?.GetObject(new FString(n), null);
                }
                if (o == null)
                {
                    continue;
                }
                foreach (var prop in new[] { "text", "htmlText" })
                {
                    var s = o.GetString(new FString(prop)).ToString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        return $"{(path.Length > 0 ? path + "." : "")}{prop}=\"{s}\"";
                    }
                }
            }
            catch
            {
            }
        }
        return "no text";
    }

    private static void ProbeLevelUp(RHudExtensionHealth ext, string when)
    {
        if (s_probeLogs >= ModLog.Cap(400) || Get(ext, "LocalRootCached") is not BmSDK.GFxUI.GFxObject root)
        {
            return;
        }
        var parents = new List<(string Name, BmSDK.GFxUI.GFxObject Clip)> { ("root", root) };
        try
        {
            if (root.GetObject(new FString("HealthAndXPMaster"), null) is { } m)
            {
                parents.Add(("HealthAndXPMaster", m));
                if (m.GetObject(new FString("WallClimb"), null) is { } wc)
                {
                    s_probeLogs++;
                    ModLog.Write($"HealthHud: level up probe ({when}, side {Get(ext, "PlayerSideIndex")}): WallClimb visible {wc.GetBool(new FString("_visible"))} alpha {wc.GetFloat(new FString("_alpha")):0}, {ClipText(wc)}");
                }
            }
        }
        catch
        {
        }
        foreach (var (pn, p) in parents)
        {
            foreach (var n in s_probeNames)
            {
                try
                {
                    if (p.GetObject(new FString(n), null) is not { } c)
                    {
                        continue;
                    }
                    s_probeLogs++;
                    ModLog.Write($"HealthHud: level up probe ({when}, side {Get(ext, "PlayerSideIndex")}): {pn}.{n} visible {c.GetBool(new FString("_visible"))} alpha {c.GetFloat(new FString("_alpha")):0}"
                        + $" at {c.GetFloat(new FString("_x")):0.0},{c.GetFloat(new FString("_y")):0.0} size {c.GetFloat(new FString("_width")):0}x{c.GetFloat(new FString("_height")):0}, {ClipText(c)}");
                }
                catch
                {
                }
            }
        }
    }

    private static void KeepShown(RHudExtensionHealth ext)
    {
        if (!AlwaysShown())
        {
            return;
        }
        try
        {
            if (!ext.bCurrentlyVisible)
            {
                if (++s_reShows % 20 == 1)
                {
                    UpdLog($"health_always_shown re-showed a bar ({s_reShows} times so far; P{Who(ext)})");
                }
                ext.ShowHealthBar(true);
                if (!s_keepLogged)
                {
                    s_keepLogged = true;
                    ModLog.Write("HealthHud: health_always_shown is on; health bars kept up");
                }
            }
        }
        catch (Exception e)
        {
            if (!s_keepLogged)
            {
                s_keepLogged = true;
                ModLog.Write($"HealthHud: keeping the health bar up failed ({e.GetType().Name}: {e.Message})");
            }
        }
    }

    // ---- what the game sends the health HUD (2026-12-11: "health bar seems to not have adjusted after hits"), logged as
    // "HealthHud: update ..." when a value changes, to see whether hits reach each player's bar.
    private static int s_reShows;
    private static int s_updLogs;
    private static readonly Dictionary<string, string> s_lastUpd = new();

    private static void UpdLog(string s)
    {
        if (s_updLogs++ < ModLog.Cap(150))
        {
            ModLog.Write("HealthHud: update " + s);
        }
    }

    private static int Who(RHudExtensionHealth e)
    {
        try
        {
            var ps = Game.GetEngine().GamePlayers;
            for (var i = 0; i < ps.Count; i++)
            {
                if (e.RPC != null && ps[i]?.Actor != null && ps[i].Actor.Ptr == e.RPC.Ptr)
                {
                    return i + 1;
                }
            }
        }
        catch { }
        return 0;
    }

    private static void Upd(RHudExtensionHealth e, string what, string value)
    {
        var k = $"{Who(e)}:{what}";
        if (s_lastUpd.TryGetValue(k, out var v) && v == value)
        {
            return;
        }
        s_lastUpd[k] = value;
        UpdLog($"P{Who(e)} {what} {value} (shown {e.bCurrentlyVisible})");
    }

    [Redirect(typeof(RHudExtensionHealth), nameof(RHudExtensionHealth.SetHealthBar))]
    private static void SetHealthBarRedirect(RHudExtensionHealth self, int a, int b)
    {
        Upd(self, "SetHealthBar", $"{a}/{b}");
        self.SetHealthBar(a, b);
    }

    [Redirect(typeof(RHudExtensionHealth), nameof(RHudExtensionHealth.SetHealthBarScaled))]
    private static void SetHealthBarScaledRedirect(RHudExtensionHealth self, int a, int b)
    {
        Upd(self, "SetHealthBarScaled", $"{a}/{b}");
        self.SetHealthBarScaled(a, b);
    }

    [Redirect(typeof(RHudExtensionHealth), nameof(RHudExtensionHealth.SetHealthBarCurrent))]
    private static void SetHealthBarCurrentRedirect(RHudExtensionHealth self, int a, int b)
    {
        Upd(self, "SetHealthBarCurrent", $"{a}/{b}");
        self.SetHealthBarCurrent(a, b);
    }

    [Redirect(typeof(RHudExtensionHealth), nameof(RHudExtensionHealth.SetArmourLevel))]
    private static void SetArmourRedirect(RHudExtensionHealth self, int a, int b, int c)
    {
        Upd(self, "SetArmourLevel", $"{a},{b},{c}");
        self.SetArmourLevel(a, b, c);
    }

    [Redirect(typeof(RHudExtensionHealth), nameof(RHudExtensionHealth.ShowHealthBar))]
    private static void ShowHealthBarRedirect(RHudExtensionHealth self, bool on)
    {
        Upd(self, "ShowHealthBar", on.ToString());
        self.ShowHealthBar(on);
    }

    // ---- pieces inside P2's health clip (user 2026-12-11: flip only the health bar, leave everything else). There is no
    // way to list a clip's children here, so likely names are tried and every hit is logged once with its place and text.
    private static readonly HashSet<IntPtr> s_pieceLogged = new();

    // ---- XP display on both HUDs (user 2026-12-12: the XP after a fight does not show for P1). The XP is shared by
    // the mod, but the game shows it only on the HUD of the player who earned it. These calls are logged
    // ("HealthHud: xp ...") and, with option xp_hud_both (default true), repeated on the other player's health HUD.
    // QueueXPData carries a Flash object of that HUD's own movie, so it is only logged.
    private static bool s_xpCopying;
    private static int s_xpLogs;

    private static bool XpBoth()
    {
        try
        {
            if (!SplitScreenHudMode.CoOp && !SplitScreenHudMode.Multiplayer)
            {
                return false; // 2026-12-12: any split screen (every player's XP bar follows the shared XP)
            }
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            return opts == null || !opts.TryGetValue("xp_hud_both", out var v) || Convert.ToBoolean(v);
        }
        catch
        {
            return true;
        }
    }

    private static void XpCall(RHudExtensionHealth self, string what, Action<RHudExtensionHealth> again)
    {
        if (s_xpCopying)
        {
            return;
        }
        var copied = "";
        if (XpBoth())
        {
            foreach (var other in Game.FindObjects<RHudExtensionHealth>())
            {
                if (other == null || !other.IsValid || other.Ptr == self.Ptr || other.RPC == null || Who(other) == Who(self)) // every other player's HUD (was: P1 <-> P2 only)
                {
                    continue;
                }
                s_xpCopying = true;
                try
                {
                    again(other);
                    copied = $", repeated on P{Who(other)}'s HUD";
                }
                catch (Exception e)
                {
                    copied = $", repeating on P{Who(other)}'s HUD failed ({e.GetType().Name})";
                }
                finally
                {
                    s_xpCopying = false;
                }
                break;
            }
        }
        if (s_xpLogs++ < ModLog.Cap(200))
        {
            ModLog.Write($"HealthHud: xp P{Who(self)} {what}{copied}");
        }
    }

    [Redirect(typeof(RHudExtensionHealth), nameof(RHudExtensionHealth.QueueXPMessage))]
    private static void QueueXPMessageRedirect(RHudExtensionHealth self, FString a, FString b, float t)
    {
        self.QueueXPMessage(a, b, t);
        XpCall(self, $"QueueXPMessage(\"{a}\", \"{b}\", {t:0.##})", o => o.QueueXPMessage(a, b, t));
    }

    [Redirect(typeof(RHudExtensionHealth), nameof(RHudExtensionHealth.ShowWallClimbBonus))]
    private static void ShowWallClimbBonusRedirect(RHudExtensionHealth self, FString a, FString b)
    {
        self.ShowWallClimbBonus(a, b);
        XpCall(self, $"ShowWallClimbBonus(\"{a}\", \"{b}\")", o => o.ShowWallClimbBonus(a, b));
    }

    [Redirect(typeof(RHudExtensionHealth), nameof(RHudExtensionHealth.ShowTwoStringBonus))]
    private static void ShowTwoStringBonusRedirect(RHudExtensionHealth self, FString a, FString b)
    {
        self.ShowTwoStringBonus(a, b);
        XpCall(self, $"ShowTwoStringBonus(\"{a}\", \"{b}\")", o => o.ShowTwoStringBonus(a, b));
    }

    // ---- test option xp_always_shown (user 2026-12-12, for placing the HUD): in split screen every player's XP bar stays
    // up: the game's own hide (ShowXPBar(false)) is turned into a show, and each health HUD is asked to show it once.
    private static readonly HashSet<IntPtr> s_xpPushed = new();

    private static bool XpAlwaysShown()
    {
        try
        {
            if (Game.GetEngine().GamePlayers.Count < 2)
            {
                return false;
            }
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            return opts != null && opts.TryGetValue("xp_always_shown", out var v) && Convert.ToBoolean(v);
        }
        catch
        {
            return false;
        }
    }

    private static void KeepXp(RHudExtensionHealth ext)
    {
        if (!XpAlwaysShown() || !s_xpPushed.Add(ext.Ptr))
        {
            return;
        }
        s_xpCopying = true; // not repeated on the other HUDs: each HUD gets its own push
        try
        {
            ext.ShowXPBar(true);
            UpdLog($"xp_always_shown: XP bar shown on P{Who(ext)}'s HUD");
        }
        catch (Exception e)
        {
            UpdLog($"xp_always_shown: showing the XP bar failed ({e.GetType().Name}: {e.Message})");
        }
        finally
        {
            s_xpCopying = false;
        }
    }

    [Redirect(typeof(RHudExtensionHealth), nameof(RHudExtensionHealth.ShowXPBar))]
    private static void ShowXPBarRedirect(RHudExtensionHealth self, bool show)
    {
        show = show || XpAlwaysShown();
        self.ShowXPBar(show);
        XpCall(self, $"ShowXPBar({show})", o => o.ShowXPBar(show));
    }

    [Redirect(typeof(RHudExtensionHealth), nameof(RHudExtensionHealth.SetXPBar))]
    private static void SetXPBarRedirect(RHudExtensionHealth self, int a, int b, int c, int d)
    {
        self.SetXPBar(a, b, c, d);
        XpCall(self, $"SetXPBar({a}, {b}, {c}, {d})", o => o.SetXPBar(a, b, c, d));
    }

    [Redirect(typeof(RHudExtensionHealth), nameof(RHudExtensionHealth.QueueXPData))]
    private static void QueueXPDataRedirect(RHudExtensionHealth self, BmSDK.GFxUI.GFxObject data)
    {
        self.QueueXPData(data);
        if (!s_xpCopying && s_xpLogs++ < ModLog.Cap(200))
        {
            ModLog.Write($"HealthHud: xp P{Who(self)} QueueXPData (not repeated: Flash data of this HUD)");
        }
    }

    private static bool IsP2(RHudExtensionHealth ext)
    {
        try
        {
            var ps = Game.GetEngine().GamePlayers;
            return ps.Count > 1 && ext.RPC != null && ps[1]?.Actor != null && ext.RPC.Ptr == ps[1].Actor.Ptr;
        }
        catch
        {
            return false;
        }
    }

    private static readonly string[] s_pieceNames =
    {
        "Health", "HealthBar", "HealthBarMC", "HealthBarMaster", "HealthMaster", "HealthMeter", "Bar", "Bars", "Meter", "Armour",
        "ArmourBar", "Armor", "Poison", "PoisonBar", "Fill", "FillBar", "BG", "Background", "Back", "Damage", "DamageBar", "Segments",
        "XP", "XPBar", "XPBarMC", "XPMaster", "XPText", "XPMeter", "Level", "LevelText", "LevelNum", "LevelNumber", "LevelUp", "Rank",
        "Name", "NameText", "CharacterName", "PlayerName", "Critical", "CriticalText", "Crit", "Bonus", "BonusText", "Bonuses",
        "TwoStringBonus", "WallClimb", "Loot", "LootBar", "Text", "TextField", "txt", "Label", "Title", "Value", "Number", "Count",
        "Score", "Combo", "ComboText", "ComboNumber", "Multiplier", "Tokens", "Challenge", "Icon", "Portrait", "Frame", "Holder",
        "Content", "Master", "Container", "Anim", "mc", "Main", "Load", "Clip", "Inner",
    };

    private static void LogPieces(GFxObject parent, string path, int depth)
    {
        var found = 0;
        foreach (var n in s_pieceNames)
        {
            GFxObject? c = null;
            try
            {
                c = parent.GetObject(new FString(n), null);
            }
            catch
            {
                // not there
            }
            if (c == null)
            {
                continue;
            }
            found++;
            string text = "";
            float x = 0, y = 0, wd = 0, h = 0, xs = 0;
            bool vis = false;
            try { text = c.GetString(new FString("text")).ToString() ?? ""; } catch { }
            try
            {
                x = c.GetFloat(new FString("_x"));
                y = c.GetFloat(new FString("_y"));
                wd = c.GetFloat(new FString("_width"));
                h = c.GetFloat(new FString("_height"));
                xs = c.GetFloat(new FString("_xscale"));
                vis = c.GetBool(new FString("_visible"));
            }
            catch { }
            ModLog.Write($"HealthHud: P2 piece {path}.{n}: x {x:0.0} y {y:0.0} w {wd:0.0} h {h:0.0} xscale {xs:0.0} visible {vis}{(text.Length > 0 ? $" text '{text}'" : "")}");
            if (depth < 2 && n != "Combo")
            {
                LogPieces(c, path + "." + n, depth + 1);
            }
        }
        if (depth == 0 && found == 0)
        {
            ModLog.Write($"HealthHud: P2 piece search found nothing under {path}");
        }
    }

    private static void Apply(long now)
    {
        if (!Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled)
        {
            s_exts.Clear();
            s_nextFind = 0;
            s_xpPushed.Clear(); // new map: new HUDs
            return;
        }

        if (now >= s_nextFind || s_exts.Count == 0)
        {
            s_nextFind = now + 1000;
            s_exts.Clear();
            foreach (var e in Game.FindObjects<RHudExtensionHealth>())
            {
                if (e.IsValid)
                {
                    s_exts.Add(e);
                }
            }
        }

        // 2026-12-12: with 3-4 players (or one) the shift is zero, which puts the clip back where the game had it
        var two = SplitScreenHudMode.CoOp;
        var dx = two ? Opt("health_offset_x", 130f) : 0f;
        var dy = two ? Opt("health_offset_y", -72f) : 0f;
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
            KeepShown(ext);
            KeepCombo(ext, now);
            KeepLevelUpAndCritical(ext, now);
            KeepXp(ext);
            ProbeLevelUpLater(ext, now);

            var clip = Child(root, "HealthAndXPMaster");
            if (clip == null)
            {
                if (s_logged.Add(ext.Ptr))
                {
                    ModLog.Write($"HealthHud: HealthAndXPMaster not found on health extension (side {Get(ext, "PlayerSideIndex")})");
                }
                continue;
            }

            // 2026-12-12: in multiplayer the clip is left to the game (a zero shift pinned it wherever it was first seen,
            // e.g. mid slide-in at X=76 instead of -69.1); only co-op moves it, or puts co-op's move back.
            if (two || SplitScreenHudMode.Restoring)
            {
                Shift(clip, ext.Ptr, "health", dx, dy, $"side {Get(ext, "PlayerSideIndex")} HealthAndXPMaster");
            }
            if (IsP2(ext) && clip is GFxObject gclip && s_pieceLogged.Add(ext.Ptr))
            {
                ModLog.Write($"HealthHud: P2 health clip pieces (HealthAndXPMaster width {gclip.GetFloat(new FString("_width")):0.0}, x {gclip.GetFloat(new FString("_x")):0.0}):");
                LogPieces(gclip, "HealthAndXPMaster", 0);
            }

            // the combo counter is a child of the health clip; its coordinates are relative to it, so this adds to the health shift
            // 2026-12-11: the combo meter is now placed by SplitScreenHudLayout (piece "combo", HUD keys), starting from
            // combo_offset_x / combo_offset_y; only its absence is reported here.
            var combo = Child(clip, "Combo");
            if (combo == null && s_logged.Add(ext.Ptr))
            {
                ModLog.Write($"HealthHud: Combo clip not found under HealthAndXPMaster (side {Get(ext, "PlayerSideIndex")})");
            }
        }

        ApplyShockGloves();
    }
}
