// 2026-12-11: the boss health bar is only on P1's HUD, and each HUD is drawn only inside its own pane, so the part of
// the bar that runs over P2's half was cut off. This puts a copy of the bar on P2's HUD and sends it every update P1's
// gets (health, armour, venom, shakes, show/hide). SplitScreenHudLayout then places P2's copy one pane-width over
// from P1's, so on the whole screen both sit in the same spot: each pane shows its own part and they join at the
// middle into one bar. P2 gets no boss bar of their own (user, 2026-12-11).
// Same method as the City mod's bank HUD copy: P2's copy is never flagged ready by the game, so it is flagged here once
// its clip has loaded, then the last updates are replayed onto it. Option boss_bar_span (default true). Logged as
// "BossBarSpan: ...".
// 2026-12-11: every boss bar gets the same treatment (user: Deathstroke's and the other Bane fights' bars must behave
// exactly like Titan's). The game has four boss bar classes, none a subclass of another: RHudExtensionBossHud (general),
// MHudExtensionBane, MHudExtensionDeathstroke and MHudExtensionFirefly. Each one's updates are mirrored, the copy is
// made of the same class, and SplitScreenHudLayout places them all with the one "boss" entry in hud_layout.txt.
// If the game gives P2 a boss bar of its own, it is hidden: P2 sees the joined bar instead.
using System;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;

namespace Etkramer.SplitScreen.Rendering;

[Script]
public sealed class SplitScreenBossBarSpan : Script
{
    private static RHudExtension? s_copy;
    private static readonly System.Collections.Generic.HashSet<IntPtr> s_hiddenP2Own = new();
    private static IntPtr s_p1Ptr;
    private static bool s_replayed;
    private static bool s_readyForced;
    private static long s_createdAt;
    private static long s_next;
    private static int s_failures;
    private static int s_logs;

    // Last update of each kind sent to P1's bar, replayed onto the copy once it is ready.
    private static float? s_init, s_health, s_armour, s_venom;
    private static bool? s_lockOn;
    private static bool s_hiddenBar;

    // Debug channel "bossspan noshift": P2's copy is placed like P1's in P2's own pane (not lined up), to see if it draws.
    internal static bool NoShift;

    // [options] boss_bar_link: true = P2's copy follows P1's bar (lined up across the middle); false = each player's bar is
    // placed on its own with the HUD keys (2026-12-11: off for now, the locked bars did not line up and looked too short).
    internal static bool Linked
    {
        get
        {
            try
            {
                return !SplitScreen.Instance.Options.TryGetValue("boss_bar_link", out var v) || Convert.ToBoolean(v);
            }
            catch
            {
                return true;
            }
        }
    }

    internal static bool Enabled
    {
        get
        {
            try
            {
                // 2026-12-12: two players only (3-4 players: every player keeps the game's own boss bar)
                return Rendering.SplitScreenHudMode.CoOp && (!SplitScreen.Instance.Options.TryGetValue("boss_bar_span", out var v) || Convert.ToBoolean(v));
            }
            catch
            {
                return true;
            }
        }
    }

    private static void Log(string s)
    {
        if (s_logs++ < ModLog.Cap(100))
        {
            ModLog.Write("BossBarSpan: " + s);
        }
    }

    private static RPlayerController? Player(int i)
    {
        try
        {
            var engine = Game.GetEngine();
            return engine.GamePlayers.Count > i ? engine.GamePlayers[i]?.Actor as RPlayerController : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsBossBar(RHudExtension e) =>
        e is RHudExtensionBossHud || e is MHudExtensionBane || e is MHudExtensionDeathstroke || e is MHudExtensionFirefly;

    private static RHudExtension NewLike(RHudExtension p1Bar, RPlayerController p2) => p1Bar switch
    {
        MHudExtensionBane => new MHudExtensionBane(p2),
        MHudExtensionDeathstroke => new MHudExtensionDeathstroke(p2),
        MHudExtensionFirefly => new MHudExtensionFirefly(p2),
        _ => new RHudExtensionBossHud(p2),
    };

    // The same update on whichever boss bar class this is (functions a class lacks are skipped).
    private static void Init(RHudExtension e, float v)
    {
        switch (e)
        {
            case RHudExtensionBossHud b: b.InitHealthBar(v); break;
            case MHudExtensionBane m: m.InitHealthBar(v); break;
            case MHudExtensionDeathstroke d: d.InitHealthBar(v); break;
            case MHudExtensionFirefly f: f.InitHealthBar(v); break;
        }
    }

    private static void Health(RHudExtension e, float v)
    {
        switch (e)
        {
            case RHudExtensionBossHud b: b.SetBossHealthNoShake(v); break;
            case MHudExtensionBane m: m.SetBossHealthNoShake(v); break;
            case MHudExtensionDeathstroke d: d.SetBossHealthNoShake(v); break;
            case MHudExtensionFirefly f: f.SetBossHealthNoShake(v); break;
        }
    }

    private static void Shake(RHudExtension e, int a, float v)
    {
        switch (e)
        {
            case RHudExtensionBossHud b: b.ShakeBossHealthBar(a, v); break;
            case MHudExtensionBane m: m.ShakeBossHealthBar(a, v); break;
            case MHudExtensionDeathstroke d: d.ShakeBossHealthBar(a, v); break;
            case MHudExtensionFirefly f: f.ShakeBossHealthBar(a, v); break;
        }
    }

    // Debug channel "bosshp <health> [shake amount]" (2026-12-21): set P1's real boss bar the way the game's own
    // script does, so the copy's animation can be watched. The redirects pass it on to P2's copy as in a fight.
    internal static string DebugHealth(float v, int shake)
    {
        RHudExtension? bar = null;
        foreach (var e in Game.FindObjects<RHudExtension>())
        {
            if (e.IsValid && !e.IsClassDefaultObject && e is RHudExtensionBossHud or MHudExtensionBane or MHudExtensionDeathstroke or MHudExtensionFirefly && IsP1(e)
                && Player(0) is { } p1pc && IsOpen(p1pc, e))
            {
                bar = e;
            }
        }
        if (bar == null) return "P1 has no boss bar (needs two players)";
        var before = s_health;
        if (shake > 0) Shake(bar, shake, v); else Health(bar, v);
        return $"P1 {bar.GetType().Name} '{bar.Name}': health {before?.ToString() ?? "?"} -> {v}{(shake > 0 ? $" (shake {shake})" : "")}; copy got it: {(s_health == v ? "yes" : "NO")}";
    }

    // reads one Flash value from P1's bar and P2's copy, e.g. "bossvar Load.HealthBar._currentframe"
    internal static string DebugVar(string rel)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var e in Game.FindObjects<RHudExtension>())
        {
            if (!e.IsValid || e.IsClassDefaultObject || e is not (RHudExtensionBossHud or MHudExtensionBane or MHudExtensionDeathstroke or MHudExtensionFirefly)) continue;
            if (e.HostMovie is not BmSDK.GFxUI.GFxMoviePlayer m || !m.IsValid || !m.bMovieIsOpen) continue;
            var who = s_copy != null && e.Ptr == s_copy.Ptr ? "P2 copy" : IsP1(e) ? "P1" : "other";
            var path = e.LocalRootStringPath + "." + rel;
            sb.Append($"{who}: {m.GetVariableString(GameText.Of(path))} | ");
        }
        return sb.Length > 0 ? sb.ToString() : "no open boss bar";
    }

    // 2026-12-21: "bossinst [max]" looks for Flash's automatic names (instanceN) of the unnamed clips under each open
    // bar's Master.HealthBar0, three levels deep, and prints any text found (the boss name field sits there unnamed).
    internal static string DebugInstances(string arg)
    {
        var max = int.TryParse(arg.Trim(), out var mx) ? mx : 3000;
        var sb = new System.Text.StringBuilder();
        foreach (var e in Game.FindObjects<RHudExtension>())
        {
            if (!e.IsValid || e.IsClassDefaultObject || e is not (RHudExtensionBossHud or MHudExtensionBane or MHudExtensionDeathstroke or MHudExtensionFirefly)) continue;
            if (e.HostMovie is not BmSDK.GFxUI.GFxMoviePlayer m || !m.IsValid || !m.bMovieIsOpen) continue;
            var start = e.LocalRootStringPath + ".Master.HealthBar0";
            sb.Append($"[{e.RPC?.Name} {e.ExtensionPath} root {e.LocalRootStringPath}] ");
            var level = new List<string> { start };
            for (var depth = 0; depth < 3 && level.Count > 0; depth++)
            {
                var next = new List<string>();
                foreach (var p in level)
                {
                    for (var n = 0; n <= max; n++)
                    {
                        var c = $"{p}.instance{n}";
                        var x = m.GetVariableString(GameText.Of(c + "._x")).TakeText();
                        if (string.IsNullOrEmpty(x) || x == "undefined") continue;
                        var t = m.GetVariableString(GameText.Of(c + ".text")).TakeText();
                        sb.Append($"{c[(e.LocalRootStringPath.ToString().Length + 1)..]} x={x} y={m.GetVariableString(GameText.Of(c + "._y"))} w={m.GetVariableString(GameText.Of(c + "._width"))} xs={m.GetVariableString(GameText.Of(c + "._xscale"))} tw={m.GetVariableString(GameText.Of(c + ".textWidth"))}{(string.IsNullOrEmpty(t) || t == "undefined" ? "" : $" text='{t}'")}; ");
                        next.Add(c);
                    }
                }
                level = next;
            }
            sb.Append(" | ");
        }
        return sb.Length > 0 ? sb.ToString() : "no open boss bar";
    }

    private static void ShakeGeneric(RHudExtension e)
    {
        switch (e)
        {
            case RHudExtensionBossHud b: b.ShakeBossHealthBarGeneric(); break;
            case MHudExtensionBane m: m.ShakeBossHealthBarGeneric(); break;
            case MHudExtensionDeathstroke d: d.ShakeBossHealthBarGeneric(); break;
            case MHudExtensionFirefly f: f.ShakeBossHealthBarGeneric(); break;
        }
    }

    private static void HideBar(RHudExtension e)
    {
        switch (e)
        {
            case MHudExtensionBane m: m.HideHealthBar(); break;
            case MHudExtensionDeathstroke d: d.HideHealthBar(); break;
            case MHudExtensionFirefly f: f.HideHealthBar(); break;
        }
    }

    private static bool IsP1(RHudExtension self)
    {
        var p1 = Player(0);
        return p1 != null && self.RPC != null && self.RPC.Ptr == p1.Ptr && Player(1) != null
               && (s_copy == null || self.Ptr != s_copy.Ptr);
    }

    private static RHudExtension? Ready()
    {
        var c = s_copy;
        if (s_inCut || c == null || !s_replayed || InCutscene() || !c.IsValid)
        {
            return null;
        }
        try
        {
            return c.bReadyToCallFunctions && Safe(c) ? c : null;
        }
        catch
        {
            return null;
        }
    }

    // 2026-12-13: the game crashed (native access violation, not catchable) 0.2 s after P2's Titan wall break: the
    // every-2 s health resend called SetBossHealthNoShake on P2's copy while the wall-break cutscene was starting.
    // Calls on the copy now wait while any player is in a cutscene, and need the copy's movie open and its clip present.
    // A health update skipped here is sent again by the 2 s resend afterwards.
    private static bool s_pausedLogged;

    private static bool Safe(RHudExtension c)
    {
        for (int i = 0; i < 4; i++)
        {
            if (Player(i) is { } pc && pc.IsValid && pc.bCinematicMode)
            {
                if (!s_pausedLogged) { s_pausedLogged = true; Log($"calls on P2's copy paused: P{i + 1} is in a cutscene"); }
                return false;
            }
        }
        if (c.HostMovie is not BmSDK.GFxUI.GFxMoviePlayer m || !m.IsValid || !m.bMovieIsOpen || m.pMovie == 0)
        {
            if (!s_pausedLogged) { s_pausedLogged = true; Log("calls on P2's copy paused: its movie is not open"); }
            return false;
        }
        var root = c.LocalRootStringPath.ToString();
        if (string.IsNullOrEmpty(root) || m.GetVariableObject(GameText.Of(root), null) == null)
        {
            if (!s_pausedLogged) { s_pausedLogged = true; Log($"calls on P2's copy paused: its clip {root} is gone"); }
            return false;
        }
        if (s_pausedLogged) { s_pausedLogged = false; Log("calls on P2's copy resumed"); }
        return true;
    }

    private static void Mirror(string what, Action<RHudExtension> call)
    {
        MirrorMp(what, call);
        if (Ready() is not { } c)
        {
            return;
        }
        s_mirroring = true;
        try
        {
            call(c);
        }
        catch (Exception e)
        {
            Log($"{what} on P2's copy failed: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            s_mirroring = false;
        }
    }

    // ---- 3-4 players (2026-12-21; user: "p2 and p3 must have the same universal flags to turn on boss HUD if p1 has since
    // boss HUD is currently missing on extra players", "player 2 and 3 should share the boss bar in the regular 16:9
    // location for 3player"). The game starts a boss bar for P1 only (sometimes one other player gets one). Whenever P1 has
    // a boss bar, every other player gets one too, at the game's own spot in their own pane (SplitScreenHudLayout leaves
    // it unplaced): a player who already has the game's own bar of that class keeps it, anyone else gets a copy of P1's,
    // made, flagged ready and replayed like the 2-player copy. Every update P1's bar gets is sent to all of them (the
    // game's own bars too: they are not always sent the updates P1's gets). Option boss_bar_multiplayer (default true).
    // Logged "BossBarSpan: mp ...".
    private sealed class MpBar
    {
        public RHudExtension Bar = null!;
        public bool Own;        // the game's own bar for that player (never closed by the mod)
        public long Created;
        public bool Replayed;
        public bool ReadyForced;
        public long NextResend;
        public bool? Shown;
    }

    private static readonly MpBar?[] s_mp = new MpBar?[4];
    private static IntPtr s_mpP1Ptr;
    private static int s_mpFailures;

    internal static bool MpEnabled
    {
        get
        {
            try
            {
                return Rendering.SplitScreenHudMode.Multiplayer
                       && (!SplitScreen.Instance.Options.TryGetValue("boss_bar_multiplayer", out var v) || Convert.ToBoolean(v));
            }
            catch
            {
                return true;
            }
        }
    }

    internal static bool IsMpCopy(RHudExtension e)
    {
        foreach (var m in s_mp)
        {
            if (m != null && !m.Own && m.Bar.Ptr == e.Ptr)
            {
                return true;
            }
        }
        return false;
    }

    private static bool MpReady(MpBar m)
    {
        if (s_inCut || !m.Replayed || InCutscene() || !m.Bar.IsValid)
        {
            return false;
        }
        try
        {
            return m.Bar.bReadyToCallFunctions && Safe(m.Bar);
        }
        catch
        {
            return false;
        }
    }

    private static void MirrorMp(string what, Action<RHudExtension> call)
    {
        for (var j = 1; j < s_mp.Length; j++)
        {
            if (s_mp[j] is not { } m || !MpReady(m))
            {
                continue;
            }
            s_mirroring = true;
            try
            {
                call(m.Bar);
            }
            catch (Exception e)
            {
                Log($"mp: {what} on P{j + 1}'s bar failed: {e.GetType().Name}: {e.Message}");
            }
            finally
            {
                s_mirroring = false;
            }
        }
    }

    private static void MpDrop(string why, bool close)
    {
        var any = false;
        if (s_mpP1Ptr != IntPtr.Zero)
        {
            // 2026-12-21 (seen in game): the health remembered from one bar (70) was replayed onto the next fight's copies.
            // A bar that went away takes its remembered updates with it.
            s_init = s_health = s_armour = s_venom = null;
            s_baneSteps.Clear();
            s_lockOn = null;
            s_hiddenBar = false;
        }
        for (var j = 1; j < s_mp.Length; j++)
        {
            if (s_mp[j] is not { } m)
            {
                continue;
            }
            s_mp[j] = null;
            any = true;
            if (!close || m.Own)
            {
                continue;
            }
            s_modClosing = true;
            try
            {
                if (m.Bar.IsValid) m.Bar.Close();
            }
            catch
            {
            }
            finally
            {
                s_modClosing = false;
            }
        }
        s_mpP1Ptr = IntPtr.Zero;
        if (any) Log($"mp: other players' boss bars dropped: {why}");
    }

    private static RHudExtension? Slot(RPlayerController pc, RHudExtension like)
    {
        if (pc.HudMovieNew is not { } hud || !hud.IsValid)
        {
            return null;
        }
        return like switch
        {
            MHudExtensionBane => hud.BaneHudMovie,
            MHudExtensionDeathstroke => hud.DeathstrokeHudMovie,
            MHudExtensionFirefly => hud.FireflyHudMovie,
            _ => hud.BossHudMovie,
        };
    }

    private static void MpTick(long now, RPlayerController p1)
    {
        RHudExtension? p1Bar = null;
        foreach (var e in Game.FindObjects<RHudExtension>())
        {
            if (e.IsValid && !e.IsClassDefaultObject && IsBossBar(e) && e.RPC != null && e.RPC.Ptr == p1.Ptr && e.HostMovie != null && IsOpen(p1, e))
            {
                p1Bar = e;
            }
        }
        if (p1Bar == null)
        {
            MpDrop("P1's boss bar is gone", close: true);
            return;
        }
        if (s_mpP1Ptr != p1Bar.Ptr)
        {
            MpDrop("P1's boss bar was rebuilt", close: true);
            s_mpP1Ptr = p1Bar.Ptr;
            s_mpFailures = 0;
        }
        var count = Game.GetEngine().GamePlayers.Count;
        for (var j = 1; j < s_mp.Length; j++)
        {
            var pj = j < count ? Player(j) : null;
            var m = s_mp[j];
            if (pj == null || !pj.IsValid || pj.bDeleteMe || pj.HudMovieNew is not { } hud || !hud.IsValid || !hud.bMovieIsOpen)
            {
                if (m != null)
                {
                    s_mp[j] = null; // the player (and their HUD with the bar) is gone: nothing to close
                    Log($"mp: P{j + 1} is gone; their boss bar forgotten");
                }
                continue;
            }
            // the game's own bar of the same class for this player, if it has one open
            var own = Slot(pj, p1Bar);
            if (own != null && (!own.IsValid || own.IsClassDefaultObject || own.GetType() != p1Bar.GetType() || (m != null && !m.Own && own.Ptr == m.Bar.Ptr)))
            {
                own = null;
            }
            if (own != null && (m == null || !m.Own || m.Bar.Ptr != own.Ptr))
            {
                if (m != null && !m.Own)
                {
                    s_modClosing = true;
                    try { if (m.Bar.IsValid) m.Bar.Close(); } catch { } finally { s_modClosing = false; }
                }
                s_mp[j] = m = new MpBar { Bar = own, Own = true, Created = now, ReadyForced = true };
                Log($"mp: P{j + 1} has the game's own {own.GetType().Name} '{own.ExtensionPath}'; it gets P1's updates");
            }
            if (m != null && m.Own && (own == null || own.Ptr != m.Bar.Ptr))
            {
                s_mp[j] = m = null; // the game's own bar went away: P{j+1} gets a copy below
            }
            if (m == null || !m.Bar.IsValid)
            {
                if (s_mpFailures >= 6)
                {
                    continue;
                }
                s_modClosing = true;
                try
                {
                    var copy = NewLike(p1Bar, pj);
                    copy.PlayerSideIndex = pj.HudMovieSide;
                    copy.Init(pj, p1Bar.ExtensionName, p1Bar.ExtensionPath);
                    s_mp[j] = new MpBar { Bar = copy, Created = now };
                    Log($"mp: made P{j + 1}'s copy of P1's {p1Bar.GetType().Name} '{p1Bar.ExtensionName}' ({p1Bar.ExtensionPath})");
                }
                catch (Exception e)
                {
                    s_mpFailures++;
                    Log($"mp: making P{j + 1}'s copy failed: {e.GetType().Name}: {e.Message}");
                }
                finally
                {
                    s_modClosing = false;
                }
                continue;
            }
            // a copy loads its clip but is never flagged ready by the game; flag it once the clip is there
            if (!m.Replayed && !m.Bar.bReadyToCallFunctions && now - m.Created > 1500)
            {
                var movie = m.Bar.HostMovie as BmSDK.GFxUI.GFxMoviePlayer;
                var root = m.Bar.LocalRootStringPath.ToString();
                if (movie != null && movie.IsValid && movie.bMovieIsOpen && !string.IsNullOrEmpty(root) && movie.GetVariableObject(GameText.Of(root), null) != null)
                {
                    m.Bar.bReadyToCallFunctions = true;
                    m.ReadyForced = true;
                    Log($"mp: P{j + 1}'s copy loaded at {root}; flagged ready");
                }
                else
                {
                    m.Created = now;
                }
            }
            if (!m.Bar.bReadyToCallFunctions || !Safe(m.Bar))
            {
                continue;
            }
            if (!m.Replayed)
            {
                m.Replayed = true;
                m.NextResend = now + 1000;
                var c = m.Bar;
                s_mirroring = true;
                try
                {
                    if (!m.Own)
                    {
                        Init(c, s_init ?? 100f);
                    }
                    if (s_health is { } h) Health(c, h);
                    if (s_armour is { } a && c is RHudExtensionBossHud ba) ba.SetBossArmour(a);
                    if (s_venom is { } v && c is MHudExtensionBane bv) bv.SetBossVenomNoShake(v);
                    if (!m.Own)
                    {
                        foreach (var step in s_baneSteps.ToArray())
                        {
                            BaneStep(c, step);
                        }
                    }
                    if (s_lockOn is { } l && c is RHudExtensionBossHud bl) bl.ShowLockingOnState(l);
                    c.show();
                    if (s_hiddenBar) HideBar(c);
                    else if (j == 1 && Safe(p1Bar))
                    {
                        // as in 2 players: some bars (Copperhead's) stay hidden on P1 until the boss is first hurt, while the
                        // copies start shown (seen 2026-12-21: P2 and P3 had Copperhead's bar, P1 none); P1's is shown with them
                        p1Bar.show();
                    }
                    if (!m.Own && c.HostMovie is BmSDK.GFxUI.GFxMoviePlayer hm)
                    {
                        var path = c.LocalRootStringPath.ToString();
                        var cut = path.LastIndexOf('.');
                        hm.SetVariableBool(GameText.Of(path + "._visible"), true);
                        if (cut > 0) hm.SetVariableBool(GameText.Of(path.Substring(0, cut) + "._visible"), true);
                        hm.SetVariableNumber(GameText.Of(path + "._alpha"), 100);
                    }
                    Log($"mp: P{j + 1}'s {(m.Own ? "own bar" : "copy")} is up (health {s_health?.ToString("0.##") ?? "?"}, init {s_init?.ToString("0.##") ?? "100"})");
                }
                catch (Exception e)
                {
                    Log($"mp: replaying onto P{j + 1}'s bar failed: {e.GetType().Name}: {e.Message}");
                }
                finally
                {
                    s_mirroring = false;
                }
                continue;
            }
            // follow whether P1's clip is shown (copies only; the game shows and hides its own bars)
            if (!m.Own && p1Bar.HostMovie is BmSDK.GFxUI.GFxMoviePlayer pm && m.Bar.HostMovie is BmSDK.GFxUI.GFxMoviePlayer cm)
            {
                try
                {
                    var pr = p1Bar.LocalRootStringPath.ToString();
                    var cr = m.Bar.LocalRootStringPath.ToString();
                    if (!string.IsNullOrEmpty(pr) && !string.IsNullOrEmpty(cr))
                    {
                        var pp = pr.LastIndexOf('.') > 0 ? pr.Substring(0, pr.LastIndexOf('.')) : pr;
                        var shown = pm.GetVariableBool(GameText.Of(pr + "._visible")) && pm.GetVariableNumber(GameText.Of(pr + "._alpha")) > 0 && pm.GetVariableBool(GameText.Of(pp + "._visible"));
                        if (m.Shown != shown)
                        {
                            m.Shown = shown;
                            cm.SetVariableBool(GameText.Of(cr + "._visible"), shown);
                            Log($"mp: P{j + 1}'s copy {(shown ? "shown" : "hidden")}: P1's bar is {(shown ? "shown" : "not shown")}");
                        }
                    }
                }
                catch (Exception e)
                {
                    Log($"mp: following P1's bar failed: {e.GetType().Name}: {e.Message}");
                }
            }
            // health again every 2 s (an update a bar missed is fixed within 2 s); not while Bane is on venom
            if (now >= m.NextResend)
            {
                m.NextResend = now + 2000;
                if (s_health is { } h3 && !(s_venom is { } vv && vv > 0f))
                {
                    s_mirroring = true;
                    try { Health(m.Bar, h3); } catch { } finally { s_mirroring = false; }
                }
            }
        }
    }

    // True while the mod itself is sending a call to the copy or to P1's bar.
    private static bool s_mirroring;
    private static MHudExtensionBane? s_p1Bane;

    // 2026-12-11: the game sometimes sends Bane's bar updates to P2's HUD instead of P1's (venom 100 reached only P2's copy,
    // so only P2's half showed the venom look). A call the game makes on the copy is forwarded to P1's bar, which then
    // mirrors it as usual.
    private static bool ForwardToP1(MHudExtensionBane self, string what, Action<MHudExtensionBane> call)
    {
        if (s_mirroring || s_copy == null || self.Ptr != s_copy.Ptr || s_inCut)
        {
            return false;
        }
        var p1 = s_p1Bane;
        if (p1 == null || !p1.IsValid)
        {
            Log($"Bane call on P2's copy from the game ({what}); no P1 bar to forward it to");
            return false;
        }
        Log($"Bane call on P2's copy from the game ({what}); forwarded to P1's bar");
        call(p1);
        return true;
    }


    public override void OnTick()
    {
        var now = Environment.TickCount64;
        if (now < s_next)
        {
            return;
        }
        s_next = now + 250;
        try
        {
            Tick(now);
        }
        catch (Exception e)
        {
            // 2026-12-11: 81 of these in a row (20:08:06-26, wall break to showdown) with no clue where; the first of a
            // run now logs where it came from, the rest are counted.
            if (s_tickFails++ == 0) Log($"tick failed: {e.GetType().Name}: {e.Message} at {e.StackTrace?.Replace(Environment.NewLine, " | ")}");
            return;
        }
        if (s_tickFails > 1)
        {
            Log($"tick failed {s_tickFails} times in a row, then recovered");
        }
        s_tickFails = 0;
    }

    private static int s_tickFails;


    // 2026-12-13 11:05: a second crash after P2's Titan wall break, 0.4 s after the pause above started. Even reading a
    // boss bar's HostMovie read freed memory: the cutscene frees the HUD movies while the bar objects still point at
    // them. So during any cutscene the whole tick is skipped (no boss bar object is touched). 1 s after it ends, P2's
    // copy is made afresh (the old one is never touched again); the remembered health, venom and steps are kept and
    // replayed onto the new copy.
    private static bool s_inCut;
    private static long s_cutEndAt;

    // Boss bars may only be read while this is true (see above).
    internal static bool Touchable => !s_inCut && !InCutscene();

    private static bool InCutscene()
    {
        for (int i = 0; i < 4; i++)
        {
            if (Player(i) is { } pc && pc.IsValid && pc.bCinematicMode)
            {
                return true;
            }
        }
        return false;
    }

    private static void Tick(long now)
    {
        if (InCutscene())
        {
            if (!s_inCut)
            {
                s_inCut = true;
                Log("cutscene: boss bars left alone until it ends");
            }
            s_cutEndAt = 0;
            return;
        }
        if (s_inCut)
        {
            if (s_cutEndAt == 0)
            {
                s_cutEndAt = now + 1000;
            }
            if (now < s_cutEndAt)
            {
                return;
            }
            s_inCut = false;
            var had = s_copy != null;
            s_copy = null;
            s_replayed = false;
            s_readyForced = false;
            s_resendAt.Clear();
            s_hiddenP2Own.Clear();
            s_copyShown = null;
            s_p1Ptr = IntPtr.Zero;
            s_compareAt = 0;
            // 3-4 players: the other players' bars are forgotten the same way (not closed: they may be freed) and made again.
            // P1's bar pointer is kept, so the remembered health stays for the same fight.
            for (var j = 0; j < s_mp.Length; j++) s_mp[j] = null;
            Log($"cutscene over{(had ? ": P2's copy will be made afresh (health " + (s_health?.ToString("0.##") ?? "?") + " kept)" : "")}");
        }

        var p1 = Player(0);
        var p2 = Player(1);
        ClosePending(p1);
        if (!MpEnabled || p1 == null || !Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled)
        {
            if (s_mpP1Ptr != IntPtr.Zero || Array.Exists(s_mp, m => m != null))
            {
                // left 3-4 player mode or the map changed: copies of players still here are closed, the rest forgotten
                for (var j = 1; j < s_mp.Length; j++)
                {
                    if (s_mp[j] is { } m && !m.Own && (Player(j) is not { } pj || !pj.IsValid || pj.bDeleteMe || pj.HudMovieNew == null || !Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled))
                    {
                        s_mp[j] = null;
                    }
                }
                MpDrop(!Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled ? "the map changed" : "not 3-4 players", close: true);
            }
        }
        else if (Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled)
        {
            MpTick(now, p1);
        }
        if (!Rendering.SplitScreenHudMode.CoOp && (s_copy != null || s_hiddenP2Own.Count > 0))
        {
            // left two-player mode: close P2's copy and show P2's own boss bar again
            var hidden = new System.Collections.Generic.HashSet<IntPtr>(s_hiddenP2Own);
            // 2026-12-21 crash (coreclr access violation in MHudExtensionDeathstroke.Close from here): going to the main
            // menu during Lady Shiva's fight, the game destroyed P2's controller first, taking P2's HUD and the copy
            // with it; closing the copy then touched freed memory. Only close it while P2 is still there (3 players).
            if (p2 == null || !p2.IsValid || p2.bDeleteMe || p2.HudMovieNew == null)
            {
                s_hiddenP2Own.Clear();
                Drop("no longer two players (P2 is gone; the copy went with P2's HUD)", close: false);
                return;
            }
            Drop("no longer two players", close: true);
            foreach (var e in Game.FindObjects<RHudExtension>())
            {
                if (e.IsValid && hidden.Contains(e.Ptr))
                {
                    try
                    {
                        e.show();
                        Log($"showed P2's own {e.GetType().Name} again (not two players)");
                    }
                    catch (Exception ex)
                    {
                        Log($"showing P2's own boss bar failed: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }
            return;
        }
        if (!Enabled || p1 == null || p2 == null || s_failures >= 3 || !Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled)
        {
            if (s_copy != null && (p2 == null || !Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled))
            {
                Drop("the map changed or P2 left", close: false);
            }
            if (!Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled)
            {
                s_failures = 0; // a new map gets fresh tries
            }
            return;
        }

        RHudExtension? p1Bar = null;
        foreach (var e in Game.FindObjects<RHudExtension>())
        {
            if (!e.IsValid || e.IsClassDefaultObject || !IsBossBar(e) || e.RPC == null || e.HostMovie == null)
            {
                continue;
            }
            if (e.RPC.Ptr == p1.Ptr)
            {
                if (IsOpen(p1, e))
                {
                    p1Bar = e;
                }
            }
            else if (e.RPC.Ptr == p2.Ptr && (s_copy == null || e.Ptr != s_copy.Ptr) && s_hiddenP2Own.Add(e.Ptr))
            {
                // the game's own boss bar for P2: P2 sees the joined bar instead
                try
                {
                    s_modClosing = true; // the mod's own hide: not mirrored (GameBossVisibility)
                    try
                    {
                        e.Hide();
                    }
                    finally
                    {
                        s_modClosing = false;
                    }
                    Log($"hid P2's own {e.GetType().Name} '{e.ExtensionName}' (P2 sees the joined bar)");
                }
                catch (Exception ex)
                {
                    Log($"hiding P2's own boss bar failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        if (p1Bar == null)
        {
            if (s_copy != null)
            {
                Drop("P1's boss bar is gone", close: true);
            }
            return;
        }
        if (s_p1Ptr != p1Bar.Ptr)
        {
            if (s_copy != null)
            {
                Drop("P1's boss bar was rebuilt", close: true);
            }
            s_p1Ptr = p1Bar.Ptr;
        }

        if (s_copy == null || !s_copy.IsValid)
        {
            if (p2.HudMovieNew == null)
            {
                return;
            }
            s_modClosing = true; // starting a bar can close the one it replaces
            try
            {
                RHudExtension copy = NewLike(p1Bar, p2);
                copy.Init(p2, p1Bar.ExtensionName, p1Bar.ExtensionPath);
                s_copy = copy;
                s_replayed = false;
                s_readyForced = false;
                s_createdAt = now;
                Log($"made P2's copy of P1's {p1Bar.GetType().Name} '{p1Bar.ExtensionName}' ({p1Bar.ExtensionPath})");
            }
            catch (Exception e)
            {
                s_failures++;
                Log($"making P2's copy failed: {e.GetType().Name}: {e.Message}");
            }
            finally
            {
                s_modClosing = false;
            }
            return;
        }

        // The copy loads its clip but is never flagged ready; once the clip is there, flag it.
        if (!s_replayed && !s_readyForced && !s_copy.bReadyToCallFunctions && now - s_createdAt > 1500)
        {
            var movie = s_copy.HostMovie as BmSDK.GFxUI.GFxMoviePlayer;
            var root = s_copy.LocalRootStringPath.ToString();
            if (movie != null && !string.IsNullOrEmpty(root) && movie.GetVariableObject(GameText.Of(root), null) != null)
            {
                s_copy.bReadyToCallFunctions = true;
                s_readyForced = true;
                Log($"P2's copy loaded at {root}; flagged ready");
            }
            else
            {
                s_createdAt = now; // try again in 1.5 s
            }
        }

        // nothing touches the copy while a cutscene runs or its movie or clip is gone (see Safe)
        if (s_copy.bReadyToCallFunctions && !Safe(s_copy))
        {
            return;
        }

        Compare(now, p1Bar);
        FollowP1Shown(p1Bar);

        if (!s_replayed && s_copy.bReadyToCallFunctions)
        {
            s_replayed = true;
            var c = s_copy;
            s_mirroring = true;
            try
            {
                // 2026-12-11: P1's InitHealthBar never came through a script call (the bar was started by the level's
                // script), so the copy was never started and stayed hidden. Health is sent as a percentage (11 of 110
                // hp came through as 10), so start the copy full.
                var init = s_init ?? 100f;
                Init(c, init);
                if (s_health is { } h) Health(c, h);
                if (s_armour is { } a && c is RHudExtensionBossHud ba) ba.SetBossArmour(a);
                if (s_venom is { } v && c is MHudExtensionBane bv) bv.SetBossVenomNoShake(v);
                foreach (var step in s_baneSteps.ToArray())
                {
                    BaneStep(c, step);
                }
                if (s_lockOn is { } l && c is RHudExtensionBossHud bl) bl.ShowLockingOnState(l);
                c.show();
                if (s_hiddenBar) HideBar(c);
                // 2026-12-15 (user: "set it so p1 mirrors that behavior so they both pop up at the same time"): the game
                // keeps some bars (Copperhead's) hidden until the boss is first hurt, but P2's copy starts shown. P1's bar
                // is shown along with it. Its health is left alone.
                else if (Safe(p1Bar))
                {
                    p1Bar.show();
                    Log("P1's bar shown together with P2's copy");
                }
                if (c.HostMovie is BmSDK.GFxUI.GFxMoviePlayer hm)
                {
                    // P2's HUD is built by the mod, so the slot the clip loads into may be left hidden.
                    var path = c.LocalRootStringPath.ToString();
                    var cut = path.LastIndexOf('.');
                    hm.SetVariableBool(GameText.Of(path + "._visible"), true);
                    if (cut > 0) hm.SetVariableBool(GameText.Of(path.Substring(0, cut) + "._visible"), true);
                    hm.SetVariableNumber(GameText.Of(path + "._alpha"), 100);
                }
                Log($"P2's copy is up (health {s_health?.ToString() ?? "?"}, init {(s_init?.ToString() ?? "none seen, sent 100")})");
                s_compareAt = Environment.TickCount64 + 2000;
                s_resendAt = new Queue<long>(new[] { now + 1000, now + 3000 });
            }
            catch (Exception e)
            {
                Log($"replaying onto P2's copy failed: {e.GetType().Name}: {e.Message}");
            }
            finally
            {
                s_mirroring = false;
            }
        }

        // 2026-12-11: the copy ignored the health sent the moment it came up (its clip was still starting), so it showed
        // full while P1's half showed Bane's 60% - P1's half looked off centre until the first strike sent health again.
        // The remembered health and venom are sent again 1 s and 3 s after the copy is up.
        // After those two, every 2 s for the rest of the fight (an update the copy misses is then fixed within 2 s; sending
        // the same value again is harmless - the game does it too). Logged only for the first two.
        if (s_replayed && s_resendAt.Count == 0 && now >= s_nextResend)
        {
            s_nextResend = now + 2000;
            s_quiet = true;
            try
            {
                // health only: re-sending venom restarts the venom animation on P2's half every time (user, 2026-12-11).
                // And not while Bane is on venom: a health value after the venom one turned the venom look off (the
                // game always sends venom after health).
                if (s_health is { } h3 && !(s_venom is { } vv && vv > 0f))
                {
                    Mirror("health again", c => Health(c, h3));
                }
            }
            finally
            {
                s_quiet = false;
            }
        }

        if (s_replayed && s_resendAt.Count > 0 && now >= s_resendAt.Peek())
        {
            s_resendAt.Dequeue();
            s_nextResend = now + 2000;
            if (s_health is { } h2)
            {
                Mirror("health again", c => Health(c, h2));
            }
            if (s_venom is { } v2)
            {
                Mirror("venom again", c => (c as MHudExtensionBane)?.SetBossVenomNoShake(v2));
            }
            Log($"sent P1's health {s_health?.ToString("0.##") ?? "?"} and venom {s_venom?.ToString("0.##") ?? "none"} to P2's copy again");
        }
    }

    private static Queue<long> s_resendAt = new();
    private static long s_nextResend;
    private static bool s_quiet; // the every-2 s resends stay out of the "Bane call" log

    // 2026-12-11: in P2's Titan showdown the game kept P1's bar object but its clip was not shown (Load vis=False,
    // alpha 0), while P2's copy stayed up, and stayed on screen after the fight. The copy now shows only while P1's
    // clip is shown.
    private static bool? s_copyShown;

    private static void FollowP1Shown(RHudExtension p1Bar)
    {
        if (s_copy == null || !s_replayed || p1Bar.HostMovie is not BmSDK.GFxUI.GFxMoviePlayer pm || s_copy.HostMovie is not BmSDK.GFxUI.GFxMoviePlayer cm)
        {
            return;
        }
        try
        {
            var pr = p1Bar.LocalRootStringPath.ToString();
            var cr = s_copy.LocalRootStringPath.ToString();
            if (string.IsNullOrEmpty(pr) || string.IsNullOrEmpty(cr))
            {
                return;
            }
            var pp = pr.LastIndexOf('.') > 0 ? pr.Substring(0, pr.LastIndexOf('.')) : pr;
            var shown = pm.GetVariableBool(GameText.Of(pr + "._visible")) && pm.GetVariableNumber(GameText.Of(pr + "._alpha")) > 0 && pm.GetVariableBool(GameText.Of(pp + "._visible"));
            if (s_copyShown == shown)
            {
                return;
            }
            s_copyShown = shown;
            cm.SetVariableBool(GameText.Of(cr + "._visible"), shown);
            Log($"P2's copy {(shown ? "shown" : "hidden")}: P1's bar is {(shown ? "shown" : "not shown")}");
        }
        catch (Exception e)
        {
            Log($"following P1's bar failed: {e.GetType().Name}: {e.Message}");
        }
    }
    // Two seconds after the copy is up, log both bars' Flash state side by side, so a difference shows.
    private static long s_compareAt;
    private static int s_compares;

    private static void Compare(long now, RHudExtension p1Bar)
    {
        if (s_compareAt == 0 || now < s_compareAt || s_copy == null)
        {
            return;
        }
        s_compareAt = s_compares++ < ModLog.Cap(3) ? now + 10000 : 0;
        foreach (var (who, e) in new[] { ("P1", p1Bar), ("P2", s_copy) })
        {
            try
            {
                if (e.HostMovie is not BmSDK.GFxUI.GFxMoviePlayer hm)
                {
                    Log($"{who}: no host movie");
                    continue;
                }
                var root = e.LocalRootStringPath.ToString();
                var parent = root.LastIndexOf('.') > 0 ? root.Substring(0, root.LastIndexOf('.')) : root;
                var sb = new System.Text.StringBuilder($"{who} {root}: ready={e.bReadyToCallFunctions}");
                foreach (var p in new[] { parent, root })
                {
                    sb.Append($" | {p.Substring(p.LastIndexOf('.') + 1)}: vis={hm.GetVariableBool(GameText.Of(p + "._visible"))} alpha={hm.GetVariableNumber(GameText.Of(p + "._alpha"))} x={hm.GetVariableNumber(GameText.Of(p + "._x"))} y={hm.GetVariableNumber(GameText.Of(p + "._y"))} xs={hm.GetVariableNumber(GameText.Of(p + "._xscale"))} w={hm.GetVariableNumber(GameText.Of(p + "._width"))} h={hm.GetVariableNumber(GameText.Of(p + "._height"))} frame={hm.GetVariableNumber(GameText.Of(p + "._currentframe"))}/{hm.GetVariableNumber(GameText.Of(p + "._totalframes"))}");
                }
                Log(sb.ToString());
            }
            catch (Exception ex)
            {
                Log($"{who}: comparing failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static void Drop(string why, bool close)
    {
        var c = s_copy;
        s_copy = null;
        s_replayed = false;
        s_init = s_health = s_armour = s_venom = null;
        s_baneSteps.Clear();
        s_resendAt.Clear();
        s_lockOn = null;
        s_hiddenBar = false;
        s_hiddenP2Own.Clear();
        s_copyShown = null;
        Log($"P2's copy dropped: {why}");
        if (!close)
        {
            return;
        }
        s_modClosing = true;
        try
        {
            if (c != null && c.IsValid)
            {
                c.Close();
            }
        }
        catch
        {
        }
        finally
        {
            s_modClosing = false;
        }
    }

    // ---- P1's bar: remember each update and send it to the copy too (same for every boss bar class) ----

    private static void OnInit(RHudExtension self, float v)
    {
        if (IsP1(self)) { s_init = v; s_hiddenBar = false; Mirror("init", c => Init(c, v)); }
    }

    private static void OnHealth(RHudExtension self, float v)
    {
        if (IsP1(self)) { s_health = v; Mirror("health", c => Health(c, v)); }
    }

    private static void OnShake(RHudExtension self, int a, float v)
    {
        if (IsP1(self)) { s_health = v; Mirror("shake", c => Shake(c, a, v)); }
    }

    private static void OnShakeGeneric(RHudExtension self)
    {
        if (IsP1(self)) Mirror("shake", ShakeGeneric);
    }

    private static void OnHide(RHudExtension self)
    {
        if (IsP1(self)) { s_hiddenBar = true; Mirror("hide", HideBar); }
    }

    private static void OnClose(bool wasP1)
    {
        if (wasP1 && s_copy != null) Drop("P1's boss bar closed", close: true);
        if (wasP1 && s_mpP1Ptr != IntPtr.Zero) MpDrop("P1's boss bar closed", close: true);
    }

    // 2026-12-15 (user: "boss hud also stays on for the player who doesn't finish the boss themselves"): the boss closes the
    // bar of the player he is fighting (MPawnBossBaneTitan.CloseHUD: PC.HudMovieNew.BaneHudMovie.Close()). When that is
    // P2-P4, only their bar closed; P1's stayed up and P2 got a new copy of it. A close the game makes on another player's
    // bar now closes P1's too. It waits for a cutscene to end (no boss bar may be touched during one, see s_inCut) and is
    // forgotten on a map change (Croc's fight goes straight to a movie and another map).
    private static bool s_modClosing; // the mod itself is closing or replacing a bar
    private static string? s_closeP1Why;
    private static IntPtr s_closeP1Ptr; // P1's bar when it was asked for (0 = not known); a newer bar is left alone

    private static bool IsOtherPlayers(RHudExtension self)
    {
        if (s_modClosing || self.RPC == null)
        {
            return false;
        }
        for (var i = 1; i < 4; i++)
        {
            if (Player(i) is { } pc && pc.Ptr == self.RPC.Ptr)
            {
                return true;
            }
        }
        return false;
    }

    private static void OnOtherClosed(RHudExtension self)
    {
        RequestCloseP1($"the game closed another player's {self.GetType().Name}");
        if (s_copy != null && s_copy.Ptr == self.Ptr)
        {
            Drop("the game closed it", close: false);
        }
        for (var j = 1; j < s_mp.Length; j++)
        {
            if (s_mp[j] is { } m && m.Bar.Ptr == self.Ptr)
            {
                s_mp[j] = null; // closed by the game: not closed again
            }
        }
    }

    // The fight is over, whoever finished it: P1's bar must go too. Does nothing if it already closed.
    internal static void RequestCloseP1(string why)
    {
        if (s_closeP1Why == null)
        {
            s_closeP1Why = why;
            s_closeP1Ptr = s_p1Ptr;
            Log($"P1's boss bar will be closed: {why}");
        }
    }

    private static void ClosePending(RPlayerController? p1)
    {
        if (s_closeP1Why == null)
        {
            return;
        }
        if (!Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled || Etkramer.SplitScreen.SplitScreen.InFrontend)
        {
            s_closeP1Why = null;
            Log("closing P1's boss bar forgotten: the map changed");
            return;
        }
        if (p1?.HudMovieNew is not { } hud || !hud.IsValid || !hud.bMovieIsOpen || hud.pMovie == 0)
        {
            return;
        }
        s_closeP1Why = null;
        var closed = 0;
        foreach (var bar in new RHudExtension?[] { hud.BossHudMovie, hud.BaneHudMovie, hud.DeathstrokeHudMovie, hud.FireflyHudMovie })
        {
            if (bar == null || !bar.IsValid || (s_closeP1Ptr != IntPtr.Zero && bar.Ptr != s_closeP1Ptr))
            {
                continue;
            }
            try
            {
                switch (bar)
                {
                    case RHudExtensionBossHud b: b.Close(); break;
                    case MHudExtensionBane b: b.Close(); break;
                    case MHudExtensionDeathstroke b: b.Close(); break;
                    case MHudExtensionFirefly b: b.Close(); break;
                }
                closed++;
                Log($"closed P1's {bar.GetType().Name}");
            }
            catch (Exception e)
            {
                Log($"closing P1's boss bar failed: {e.GetType().Name}: {e.Message}");
            }
        }
        if (closed == 0)
        {
            Log("P1 had no boss bar left to close");
        }
    }

    // A closed bar object lives on until the game cleans it up; only the one in the HUD's own slot is really up.
    private static bool IsOpen(RPlayerController pc, RHudExtension e)
    {
        if (pc.HudMovieNew is not { } hud)
        {
            return false;
        }
        RHudExtension? slot = e switch
        {
            MHudExtensionBane => hud.BaneHudMovie,
            MHudExtensionDeathstroke => hud.DeathstrokeHudMovie,
            MHudExtensionFirefly => hud.FireflyHudMovie,
            _ => hud.BossHudMovie,
        };
        return slot != null && slot.Ptr == e.Ptr;
    }

    // ---- Bane's bar phases (2026-12-11): his bar animates between normal and venom phases with its own calls, which the
    // copy never got, so P2's half stayed in the old phase (stale venom look, P1's half sliding off centre and back while
    // P2's did not). Each one P1's bar gets is sent to the copy too, and remembered for a copy made later.
    // 2026-12-14 (user: in the Deathstroke fight P2 had no boss bar, "leaving the appearance incomplete"): Deathstroke's and
    // Firefly's bars have the same phase calls as Bane's, but only Bane's were mirrored, so P2's copy of those stayed in
    // its first phase. Every boss bar class's phase calls are now mirrored the same way.
    private static readonly List<string> s_baneSteps = new();

    private static void BaneStep(RHudExtension c, string step)
    {
        if (step.StartsWith("params:", StringComparison.Ordinal))
        {
            var p = new FString(step.Substring(7));
            switch (c)
            {
                case MHudExtensionBane b: b.SetFlashParameters(p); break;
                case MHudExtensionDeathstroke d: d.SetFlashParameters(p); break;
                case MHudExtensionFirefly f: f.SetFlashParameters(p); break;
            }
            return;
        }
        switch (c)
        {
            case MHudExtensionBane b:
                switch (step)
                {
                    case "AdvanceState": b.AdvanceState(); break;
                    case "GoToFreeToEnd": b.GoToFreeToEnd(); break;
                    case "GoToFreeToPred1": b.GoToFreeToPred1(); break;
                    case "GoToPredToFree1": b.GoToPredToFree1(); break;
                    case "GoToPredToFree2": b.GoToPredToFree2(); break;
                }
                break;
            case MHudExtensionDeathstroke d:
                switch (step)
                {
                    case "AdvanceState": d.AdvanceState(); break;
                    case "GoToFreeToEnd": d.GoToFreeToEnd(); break;
                    case "GoToFreeToPred1": d.GoToFreeToPred1(); break;
                    case "GoToPredToFree1": d.GoToPredToFree1(); break;
                    case "GoToPredToFree2": d.GoToPredToFree2(); break;
                }
                break;
            case MHudExtensionFirefly f:
                switch (step)
                {
                    case "AdvanceState": f.AdvanceState(); break;
                    case "GoToFreeToEnd": f.GoToFreeToEnd(); break;
                    case "GoToFreeToPred1": f.GoToFreeToPred1(); break;
                    case "GoToPredToFree1": f.GoToPredToFree1(); break;
                    case "GoToPredToFree2": f.GoToPredToFree2(); break;
                }
                break;
        }
    }

    private static void OnBaneStep(RHudExtension self, string step)
    {
        if (!IsP1(self))
        {
            return;
        }
        if (s_baneSteps.Count < 50)
        {
            s_baneSteps.Add(step);
        }
        Log($"{self.GetType().Name} phase: {step} on P1's bar{(Ready() != null ? ", sent to P2's copy" : " (copy not up yet; kept for it)")}");
        Mirror("phase " + step, c => BaneStep(c, step));
    }

    // 2026-12-14: once P1's bar got HideHealthBar, every copy made later (one after each cutscene) was hidden again, even
    // when the game had shown P1's bar again since. The game showing P1's bar clears that and shows the copy too.
    [Redirect(typeof(RHudExtension), nameof(RHudExtension.show))]
    private static void ExtShow(RHudExtension self)
    {
        // 2026-12-17: also SplitScreenHudMirror's hook (one redirect per function): the piece is shown on every other
        // player's HUD too
        SplitScreenHudMirror.Enter();
        try
        {
            self.show();
            SplitScreenHudMirror.CopyPiece(self, true);
        }
        finally
        {
            SplitScreenHudMirror.Exit();
        }
        try
        {
            if (!s_mirroring && IsBossBar(self) && IsP1(self) && s_hiddenBar)
            {
                s_hiddenBar = false;
                Log($"P1's {self.GetType().Name} shown again by the game");
                Mirror("show", c => c.show());
            }
        }
        catch
        {
        }
        if (IsBossBar(self))
        {
            GameBossVisibility(self, true, false);
        }
    }

    // ---- Boss bar show / hide on every player (2026-12-17; user: "if ANY hud elements from EITHER player get hidden or
    // shown the OTHER player should simply mirror", noting Bane's bar appearing for one player during beatdowns).
    // Boss scripts show and hide the bar of the player the boss is busy with (a beatdown, a takedown, a scripted
    // animation), which can be any player. A show or hide the game makes on any player's boss bar is now made on every
    // other player's bar of that class:
    //  - 2 players (span on): P2 sees the copy of P1's bar, so a call on P2's own bar or the copy is made on P1's bar,
    //    and P1's bar passes it on to the copy as before. P2's own bar is kept hidden (re-hidden if the game shows it).
    //  - 3-4 players: every player has the game's own bar; the call is made on each other player's open bar.
    // Nothing is touched during a cutscene (boss bars may be freed then). Hide = HideHealthBar on Bane/Deathstroke/Firefly
    // bars (their own hide), Hide() otherwise. Part of hud_mirror. Logged "BossBarSpan: mirror ...".
    private static bool s_crossing;

    internal static void GameBossVisibility(RHudExtension self, bool show, bool viaHide)
    {
        if (s_crossing || s_mirroring || s_modClosing || !Touchable || !SplitScreenHudMirror.MirrorOn)
        {
            return;
        }
        try
        {
            var count = Game.GetEngine().GamePlayers.Count;
            if (count < 2 || self.RPC == null)
            {
                return;
            }
            var isCopy = s_copy != null && self.Ptr == s_copy.Ptr;
            var source = -1;
            for (var i = 0; i < count; i++)
            {
                if (Player(i) is { } pc && pc.Ptr == self.RPC.Ptr)
                {
                    source = i;
                }
            }
            if (isCopy)
            {
                source = 1;
            }
            if (source < 0)
            {
                return;
            }
            var span = Enabled && count == 2;
            if (span && source == 0 && viaHide)
            {
                // P1's bar hidden with the plain Hide (the class hide already reaches the copy through OnHide)
                Mirror("hide", c => c.Hide());
            }
            if (span && source == 0)
            {
                if (show)
                {
                    Mirror("show", c => c.show());
                }
                return; // P2 sees the copy, which follows P1's bar
            }
            s_crossing = true;
            var done = "";
            try
            {
                if (span && source == 1 && !isCopy && show)
                {
                    // P2's own bar: P2 sees the joined bar instead, so it goes back down
                    s_modClosing = true;
                    try
                    {
                        self.Hide();
                    }
                    finally
                    {
                        s_modClosing = false;
                    }
                    done += " P2's own bar kept hidden;";
                }
                for (var j = 0; j < count; j++)
                {
                    if (j == source || (span && j != 0))
                    {
                        continue;
                    }
                    if (Player(j) is not { } pc || pc.HudMovieNew is not { } hud || !hud.IsValid || !hud.bMovieIsOpen || hud.pMovie == 0)
                    {
                        done += $" P{j + 1} no HUD;";
                        continue;
                    }
                    RHudExtension? twin = self switch
                    {
                        MHudExtensionBane => hud.BaneHudMovie,
                        MHudExtensionDeathstroke => hud.DeathstrokeHudMovie,
                        MHudExtensionFirefly => hud.FireflyHudMovie,
                        _ => hud.BossHudMovie,
                    };
                    if (twin == null || !twin.IsValid || (s_copy != null && twin.Ptr == s_copy.Ptr))
                    {
                        done += $" P{j + 1} has no {self.GetType().Name};";
                        continue;
                    }
                    if (show)
                    {
                        twin.show();
                    }
                    else if (viaHide || twin is RHudExtensionBossHud)
                    {
                        twin.Hide();
                    }
                    else
                    {
                        HideBar(twin);
                    }
                    done += $" P{j + 1} ok;";
                }
            }
            finally
            {
                s_crossing = false;
            }
            // P1's bar was set above without s_mirroring, so its own hooks carry it on to P2's copy; the copy is also
            // set directly in case P1's bar was already in that state
            if (span && source == 1)
            {
                if (show)
                {
                    s_hiddenBar = false;
                    Mirror("show", c => c.show());
                }
                else
                {
                    Mirror("hide", c => { if (viaHide) c.Hide(); else HideBar(c); });
                }
            }
            Log($"mirror: P{source + 1}'s {(isCopy ? "copy of the " : "")}{self.GetType().Name} {(show ? "shown" : "hidden")} by the game ->{done}");
        }
        catch (Exception e)
        {
            s_crossing = false;
            Log($"mirror failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // Deathstroke's and Firefly's bar phases (same as Bane's below)
    [Redirect(typeof(MHudExtensionDeathstroke), nameof(MHudExtensionDeathstroke.AdvanceState))]
    private static void DsAdvance(MHudExtensionDeathstroke self) { self.AdvanceState(); OnBaneStep(self, "AdvanceState"); }

    [Redirect(typeof(MHudExtensionDeathstroke), nameof(MHudExtensionDeathstroke.GoToFreeToEnd))]
    private static void DsFreeToEnd(MHudExtensionDeathstroke self) { self.GoToFreeToEnd(); OnBaneStep(self, "GoToFreeToEnd"); }

    [Redirect(typeof(MHudExtensionDeathstroke), nameof(MHudExtensionDeathstroke.GoToFreeToPred1))]
    private static void DsFreeToPred1(MHudExtensionDeathstroke self) { self.GoToFreeToPred1(); OnBaneStep(self, "GoToFreeToPred1"); }

    [Redirect(typeof(MHudExtensionDeathstroke), nameof(MHudExtensionDeathstroke.GoToPredToFree1))]
    private static void DsPredToFree1(MHudExtensionDeathstroke self) { self.GoToPredToFree1(); OnBaneStep(self, "GoToPredToFree1"); }

    [Redirect(typeof(MHudExtensionDeathstroke), nameof(MHudExtensionDeathstroke.GoToPredToFree2))]
    private static void DsPredToFree2(MHudExtensionDeathstroke self) { self.GoToPredToFree2(); OnBaneStep(self, "GoToPredToFree2"); }

    [Redirect(typeof(MHudExtensionDeathstroke), nameof(MHudExtensionDeathstroke.SetFlashParameters))]
    private static void DsParams(MHudExtensionDeathstroke self, FString p) { self.SetFlashParameters(p); OnBaneStep(self, "params:" + p); }

    [Redirect(typeof(MHudExtensionFirefly), nameof(MHudExtensionFirefly.AdvanceState))]
    private static void FfAdvance(MHudExtensionFirefly self) { self.AdvanceState(); OnBaneStep(self, "AdvanceState"); }

    [Redirect(typeof(MHudExtensionFirefly), nameof(MHudExtensionFirefly.GoToFreeToEnd))]
    private static void FfFreeToEnd(MHudExtensionFirefly self) { self.GoToFreeToEnd(); OnBaneStep(self, "GoToFreeToEnd"); }

    [Redirect(typeof(MHudExtensionFirefly), nameof(MHudExtensionFirefly.GoToFreeToPred1))]
    private static void FfFreeToPred1(MHudExtensionFirefly self) { self.GoToFreeToPred1(); OnBaneStep(self, "GoToFreeToPred1"); }

    [Redirect(typeof(MHudExtensionFirefly), nameof(MHudExtensionFirefly.GoToPredToFree1))]
    private static void FfPredToFree1(MHudExtensionFirefly self) { self.GoToPredToFree1(); OnBaneStep(self, "GoToPredToFree1"); }

    [Redirect(typeof(MHudExtensionFirefly), nameof(MHudExtensionFirefly.GoToPredToFree2))]
    private static void FfPredToFree2(MHudExtensionFirefly self) { self.GoToPredToFree2(); OnBaneStep(self, "GoToPredToFree2"); }

    [Redirect(typeof(MHudExtensionFirefly), nameof(MHudExtensionFirefly.SetFlashParameters))]
    private static void FfParams(MHudExtensionFirefly self, FString p) { self.SetFlashParameters(p); OnBaneStep(self, "params:" + p); }

    [Redirect(typeof(MHudExtensionBane), nameof(MHudExtensionBane.AdvanceState))]
    private static void BaneAdvance(MHudExtensionBane self) { self.AdvanceState(); OnBaneStep(self, "AdvanceState"); }

    [Redirect(typeof(MHudExtensionBane), nameof(MHudExtensionBane.GoToFreeToEnd))]
    private static void BaneFreeToEnd(MHudExtensionBane self) { self.GoToFreeToEnd(); OnBaneStep(self, "GoToFreeToEnd"); }

    [Redirect(typeof(MHudExtensionBane), nameof(MHudExtensionBane.GoToFreeToPred1))]
    private static void BaneFreeToPred1(MHudExtensionBane self) { self.GoToFreeToPred1(); OnBaneStep(self, "GoToFreeToPred1"); }

    [Redirect(typeof(MHudExtensionBane), nameof(MHudExtensionBane.GoToPredToFree1))]
    private static void BanePredToFree1(MHudExtensionBane self) { self.GoToPredToFree1(); OnBaneStep(self, "GoToPredToFree1"); }

    [Redirect(typeof(MHudExtensionBane), nameof(MHudExtensionBane.GoToPredToFree2))]
    private static void BanePredToFree2(MHudExtensionBane self) { self.GoToPredToFree2(); OnBaneStep(self, "GoToPredToFree2"); }

    [Redirect(typeof(MHudExtensionBane), nameof(MHudExtensionBane.SetFlashParameters))]
    private static void BaneParams(MHudExtensionBane self, FString p) { self.SetFlashParameters(p); OnBaneStep(self, "params:" + p); }

    // RHudExtensionBossHud (general boss bar)
    [Redirect(typeof(RHudExtensionBossHud), nameof(RHudExtensionBossHud.InitHealthBar))]
    private static void BossInit(RHudExtensionBossHud self, float v) { self.InitHealthBar(v); OnInit(self, v); }

    [Redirect(typeof(RHudExtensionBossHud), nameof(RHudExtensionBossHud.SetBossHealthNoShake))]
    private static void BossHealth(RHudExtensionBossHud self, float v) { self.SetBossHealthNoShake(v); OnHealth(self, v); }

    [Redirect(typeof(RHudExtensionBossHud), nameof(RHudExtensionBossHud.SetBossArmour))]
    private static void BossArmour(RHudExtensionBossHud self, float v)
    {
        self.SetBossArmour(v);
        if (IsP1(self)) { s_armour = v; Mirror("armour", c => (c as RHudExtensionBossHud)?.SetBossArmour(v)); }
    }

    [Redirect(typeof(RHudExtensionBossHud), nameof(RHudExtensionBossHud.ShakeBossHealthBar))]
    private static void BossShake(RHudExtensionBossHud self, int a, float v) { self.ShakeBossHealthBar(a, v); OnShake(self, a, v); }

    [Redirect(typeof(RHudExtensionBossHud), nameof(RHudExtensionBossHud.ShakeBossHealthBarGeneric))]
    private static void BossShakeGeneric(RHudExtensionBossHud self) { self.ShakeBossHealthBarGeneric(); OnShakeGeneric(self); }

    [Redirect(typeof(RHudExtensionBossHud), nameof(RHudExtensionBossHud.ShowLockingOnState))]
    private static void BossLockOn(RHudExtensionBossHud self, bool on)
    {
        self.ShowLockingOnState(on);
        if (IsP1(self)) { s_lockOn = on; Mirror("lock-on", c => (c as RHudExtensionBossHud)?.ShowLockingOnState(on)); }
    }

    [Redirect(typeof(RHudExtensionBossHud), nameof(RHudExtensionBossHud.Close))]
    private static void BossClose(RHudExtensionBossHud self) { var p1 = IsP1(self); var other = IsOtherPlayers(self); self.Close(); OnClose(p1); if (other) OnOtherClosed(self); }

    // MHudExtensionBane (Bane fights)
    [Redirect(typeof(MHudExtensionBane), nameof(MHudExtensionBane.InitHealthBar))]
    private static void BaneInit(MHudExtensionBane self, float v) { BaneCall(self, $"InitHealthBar {v:0.##}"); self.InitHealthBar(v); OnInit(self, v); }

    // Every call a Bane bar gets, in order, for P1's bar and P2's copy (2026-12-11: the venom look went to one half and not
    // the other; the bar's phases are not script calls, so they must follow from these values). "BossBarSpan: Bane call".
    private static int s_baneCallLogs;

    private static void BaneCall(MHudExtensionBane self, string what)
    {
        var who = s_copy != null && self.Ptr == s_copy.Ptr ? "P2's copy" : IsP1(self) ? "P1" : "other";
        if (who == "P1")
        {
            s_p1Bane = self;
        }
        // own cap (2026-12-14: these used up the shared 100-line cap in the Bane fights, so later fights logged nothing)
        if (!s_quiet && s_baneCallLogs++ < ModLog.Cap(500))
        {
            ModLog.Write($"BossBarSpan: Bane call {who}{(s_mirroring ? " (from the mod)" : "")}: {what}");
        }
    }

    [Redirect(typeof(MHudExtensionBane), nameof(MHudExtensionBane.SetBossHealthNoShake))]
    private static void BaneHealth(MHudExtensionBane self, float v) { BaneCall(self, $"SetBossHealthNoShake {v:0.##}"); if (ForwardToP1(self, $"health {v:0.##}", p => p.SetBossHealthNoShake(v))) return; self.SetBossHealthNoShake(v); OnHealth(self, v); }

    [Redirect(typeof(MHudExtensionBane), nameof(MHudExtensionBane.SetBossVenomNoShake))]
    private static void BaneVenom(MHudExtensionBane self, float v)
    {
        BaneCall(self, $"SetBossVenomNoShake {v:0.##}");
        if (ForwardToP1(self, $"venom {v:0.##}", p => p.SetBossVenomNoShake(v))) return;
        self.SetBossVenomNoShake(v);
        if (IsP1(self)) { s_venom = v; Mirror("venom", c => (c as MHudExtensionBane)?.SetBossVenomNoShake(v)); }
    }

    [Redirect(typeof(MHudExtensionBane), nameof(MHudExtensionBane.ShakeBossHealthBar))]
    private static void BaneShake(MHudExtensionBane self, int a, float v) { BaneCall(self, $"ShakeBossHealthBar {a} {v:0.##}"); if (ForwardToP1(self, $"shake {a} {v:0.##}", p => p.ShakeBossHealthBar(a, v))) return; self.ShakeBossHealthBar(a, v); OnShake(self, a, v); }

    [Redirect(typeof(MHudExtensionBane), nameof(MHudExtensionBane.ShakeBossHealthBarGeneric))]
    private static void BaneShakeGeneric(MHudExtensionBane self) { BaneCall(self, "ShakeBossHealthBarGeneric"); if (ForwardToP1(self, "shake", p => p.ShakeBossHealthBarGeneric())) return; self.ShakeBossHealthBarGeneric(); OnShakeGeneric(self); }

    [Redirect(typeof(MHudExtensionBane), nameof(MHudExtensionBane.HideHealthBar))]
    private static void BaneHide(MHudExtensionBane self) { self.HideHealthBar(); OnHide(self); GameBossVisibility(self, false, false); }

    [Redirect(typeof(MHudExtensionBane), nameof(MHudExtensionBane.Close))]
    private static void BaneClose(MHudExtensionBane self) { var p1 = IsP1(self); var other = IsOtherPlayers(self); self.Close(); OnClose(p1); if (other) OnOtherClosed(self); }

    // MHudExtensionDeathstroke (Deathstroke fight)
    [Redirect(typeof(MHudExtensionDeathstroke), nameof(MHudExtensionDeathstroke.InitHealthBar))]
    private static void DsInit(MHudExtensionDeathstroke self, float v) { self.InitHealthBar(v); OnInit(self, v); }

    [Redirect(typeof(MHudExtensionDeathstroke), nameof(MHudExtensionDeathstroke.SetBossHealthNoShake))]
    private static void DsHealth(MHudExtensionDeathstroke self, float v) { self.SetBossHealthNoShake(v); OnHealth(self, v); }

    [Redirect(typeof(MHudExtensionDeathstroke), nameof(MHudExtensionDeathstroke.ShakeBossHealthBar))]
    private static void DsShake(MHudExtensionDeathstroke self, int a, float v) { self.ShakeBossHealthBar(a, v); OnShake(self, a, v); }

    [Redirect(typeof(MHudExtensionDeathstroke), nameof(MHudExtensionDeathstroke.ShakeBossHealthBarGeneric))]
    private static void DsShakeGeneric(MHudExtensionDeathstroke self) { self.ShakeBossHealthBarGeneric(); OnShakeGeneric(self); }

    [Redirect(typeof(MHudExtensionDeathstroke), nameof(MHudExtensionDeathstroke.HideHealthBar))]
    private static void DsHide(MHudExtensionDeathstroke self) { self.HideHealthBar(); OnHide(self); GameBossVisibility(self, false, false); }

    [Redirect(typeof(MHudExtensionDeathstroke), nameof(MHudExtensionDeathstroke.Close))]
    private static void DsClose(MHudExtensionDeathstroke self) { var p1 = IsP1(self); var other = IsOtherPlayers(self); self.Close(); OnClose(p1); if (other) OnOtherClosed(self); }

    // MHudExtensionFirefly (Firefly fight)
    [Redirect(typeof(MHudExtensionFirefly), nameof(MHudExtensionFirefly.InitHealthBar))]
    private static void FfInit(MHudExtensionFirefly self, float v) { self.InitHealthBar(v); OnInit(self, v); }

    [Redirect(typeof(MHudExtensionFirefly), nameof(MHudExtensionFirefly.SetBossHealthNoShake))]
    private static void FfHealth(MHudExtensionFirefly self, float v) { self.SetBossHealthNoShake(v); OnHealth(self, v); }

    [Redirect(typeof(MHudExtensionFirefly), nameof(MHudExtensionFirefly.ShakeBossHealthBar))]
    private static void FfShake(MHudExtensionFirefly self, int a, float v) { self.ShakeBossHealthBar(a, v); OnShake(self, a, v); }

    [Redirect(typeof(MHudExtensionFirefly), nameof(MHudExtensionFirefly.ShakeBossHealthBarGeneric))]
    private static void FfShakeGeneric(MHudExtensionFirefly self) { self.ShakeBossHealthBarGeneric(); OnShakeGeneric(self); }

    [Redirect(typeof(MHudExtensionFirefly), nameof(MHudExtensionFirefly.HideHealthBar))]
    private static void FfHide(MHudExtensionFirefly self) { self.HideHealthBar(); OnHide(self); GameBossVisibility(self, false, false); }

    [Redirect(typeof(MHudExtensionFirefly), nameof(MHudExtensionFirefly.Close))]
    private static void FfClose(MHudExtensionFirefly self) { var p1 = IsP1(self); var other = IsOtherPlayers(self); self.Close(); OnClose(p1); if (other) OnOtherClosed(self); }
}