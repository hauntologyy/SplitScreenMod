using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// Crime scenes / evidence scanner with two players (Arkham Origins).
//
// What is known (2026-12-06 logs, Coventry Tower case file):
//  * The game keeps ONE crime-scene system (RGameInfo.mCrimeSceneInvestigation) with ONE player controller; with two
//    players it ends up on P2 at load. It is kept on P1 here (csi_keep_p1).
//  * P2's Deathstroke has its own forensics device and scanner and could start scanning at the same time as P1, which the
//    crime scene does not support. 2026-12-15 (user): P2-P4 keep the evidence scanner as any character
//    (p2_evidence_scanner = true; "batman" = only while playing Batman, false = P1 only). Refused players cannot enter scan mode or
//    start a scanner, and crime-scene areas ignore their pawn. Detective vision is untouched. Only one player scans at a
//    time: the system, the overlay and the scan helpers below belong to P1, and to a Batman P2-P4 while they scan.
//  * The short films played during a scan put every player's view on the film's camera (RCameraActor). The game gives the
//    scanning player's view back, but not the others' (2026-12-13 log: P2 left on RCameraActor_0/_1 for 90 s).
//    ScanCameraGuard keeps the players who aren't scanning on their own character (csi_camera_guard).
//  * Single player vs split screen (same scene): in single player P1's reconstruction scanner starts its timeline
//    (mIsTimelineActive = true) and projects the evidence onto the screen every frame; in split screen the timeline never
//    starts and the evidence is never projected, so there is no reticle and nothing to scan. The cause is not found yet;
//    the 2 s "SCAN STATE" line logs the scanner and timeline state of both players while anyone scans.
//
// Earlier diagnostic hooks (evidence projection, cursor test, HUD draws, per-frame ticks) were removed: hooks that pass
// values back to the game (out parameters, struct returns, interfaces) are not safe here, and one of them failed outright.
[Script]
public sealed class CrimeSceneGuard : Script
{
    private static long s_nextCheck;
    private static long s_nextDump;
    private static int s_fixes;
    private static int s_logs;
    private static int s_dumps;

    private static bool Opt(string key, bool def)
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

    private static bool KeepP1() => Opt("csi_keep_p1", true);

    // p2_evidence_scanner: true (default) = any character, "batman" = only while that player is Batman, false = P1 only.
    private static bool CharacterMayScan(int i)
    {
        var mode = "true";
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            if (opts != null && opts.TryGetValue("p2_evidence_scanner", out var v))
            {
                mode = Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)?.Trim().ToLowerInvariant() ?? mode;
            }
        }
        catch
        {
            // default
        }
        if (mode == "true" || mode == "false")
        {
            return mode == "true";
        }
        // Batman's pawn is exactly this class; Deathstroke, Robin, Ninja Bruce, Joker... have their own.
        var pawn = Player(i)?.Pawn;
        return pawn != null && pawn.IsValid && pawn.Class.Name.ToString() == "RPawnPlayerBm";
    }

    // ---- who is scanning. The last player to enter scan mode; P1 when nobody has.
    private static int s_scanner;
    private static long s_enteredAt = -100000;
    private static long s_scanSeenAt = -100000;

    private static bool InScan(int i)
    {
        try
        {
            var pc = Player(i);
            if (pc == null)
            {
                return false;
            }
            if (i == s_scanner && Environment.TickCount64 - s_enteredAt < 1500)
            {
                return true; // scan mode is still starting
            }
            var dev = pc.CurrentForensicsDevice;
            if (dev != null && dev.IsValid && dev.bInScanMode)
            {
                return true;
            }
            var ps = (pc.Pawn as RPawnPlayer)?.PhotoScanner;
            return ps != null && ps.IsValid && ps.bIsActive;
        }
        catch
        {
            return false;
        }
    }

    // The player the crime-scene system and the scan helpers work for.
    private static RPlayerController? Subject()
        => s_scanner > 0 && CharacterMayScan(s_scanner) && InScan(s_scanner) ? Player(s_scanner) : Player(0);

    private static int IndexOf(string who) => who.Length == 2 && who[0] == 'P' ? who[1] - '1' : -1;

    private static readonly long[] s_filmReleasedAt = new long[4];
    private static readonly int[] s_filmReleases = new int[4];
    private static readonly long[] s_filmHoldUntil = new long[4];
    private static int s_filmLogs;

    // The scanning player is meant to see the films (reconstruct, playback). The game gave P1's view back after each one, but
    // only P1 has been seen scanning to the end, so P2-P4 could be left on the film after their own scan.
    // Whoever scans: still on a film camera 2 s after the scanner left reconstruct/playback, or 1 s after scan mode ended =
    // stuck, view back on their character.
    private static long s_ownFilmSince;

    private static void ReleaseScannerFromFilm(long now)
    {
        var pc = Player(s_scanner);
        if (pc?.Pawn is not { } pawn || pc.bCinematicMode || pc.PlayerCamera?.ViewTarget.Target is not RCameraActor film)
        {
            s_ownFilmSince = 0;
            return;
        }
        s_scanSeenAt = now; // keep checking until their view is back
        var scanning = InScan(s_scanner);
        var state = (pc.Pawn as RPawnPlayer)?.PhotoScanner?.mScanningState.ToString();
        if (scanning && state is "SCAN_Reconstruct" or "SCAN_Playback")
        {
            s_ownFilmSince = 0;
            return;
        }
        if (s_ownFilmSince == 0)
        {
            s_ownFilmSince = now;
            return;
        }
        if (now - s_ownFilmSince < (scanning ? 2000 : 1000))
        {
            return;
        }
        s_ownFilmSince = 0;
        pc.SetViewTarget(pawn);
        if (s_filmLogs++ < 200)
        {
            Log($"scan camera: P{s_scanner + 1}'s own scan left their view on {film.Name} (scanner {state}, scan mode {scanning}); back on their character");
        }
    }

    // The reconstruction (MSeqAct_CaseFileControl) belongs to one player. If it still holds another player than the one
    // scanning, hand it over, so the scrubbing and the films follow the player who is scanning.
    private static long s_nextReconstruction;

    private static void GiveReconstructionToScanner(long now)
    {
        if (now < s_nextReconstruction || !InScan(s_scanner) || Player(s_scanner) is not { } pc)
        {
            return;
        }
        s_nextReconstruction = now + 1000;
        foreach (var c in Game.FindObjects<MSeqAct_CaseFileControl>())
        {
            if (c == null || !c.IsValid || c.mPlayerController is not { } had || ReferenceEquals(had, pc) || IndexOf(Who(had)) < 0)
            {
                continue;
            }
            c.mPlayerController = pc;
            Log($"reconstruction {c.Name} belonged to {Who(had)}; given to {Who(pc)}, who is scanning (now {Who(c.mPlayerController)})");
        }
    }

    private static void ScanCameraGuard(long now)
    {
        try
        {
            if (!TwoPlayers() || !Opt("csi_camera_guard", true))
            {
                return;
            }
            if (InScan(s_scanner))
            {
                s_scanSeenAt = now;
            }
            if (now - s_scanSeenAt > 15000)
            {
                return;
            }
            ReleaseScannerFromFilm(now);
            GiveReconstructionToScanner(now);
            var filmOfScanner = Player(s_scanner)?.PlayerCamera?.ViewTarget.Target as RCameraActor;
            for (var i = 0; i < 4; i++)
            {
                var pc = Player(i);
                if (i == s_scanner || pc?.Pawn is not { } pawn || pc.bCinematicMode
                    || pc.PlayerCamera?.ViewTarget.Target is not RCameraActor film)
                {
                    continue;
                }
                if (s_filmHoldUntil[i] != 0)
                {
                    // The game kept putting it back: wait until the scanning player's film is over.
                    if (now < s_filmHoldUntil[i] || ReferenceEquals(film, filmOfScanner))
                    {
                        s_scanSeenAt = now;
                        continue;
                    }
                    s_filmHoldUntil[i] = 0;
                    s_filmReleases[i] = 0;
                }
                s_filmReleases[i] = now - s_filmReleasedAt[i] < 250 ? s_filmReleases[i] + 1 : 1;
                s_filmReleasedAt[i] = now;
                pc.SetViewTarget(pawn);
                if (s_filmReleases[i] >= 8)
                {
                    s_filmHoldUntil[i] = now + 1000;
                    s_scanSeenAt = now;
                }
                if (s_filmLogs < 200 && (s_filmReleases[i] == 1 || s_filmReleases[i] >= 8))
                {
                    s_filmLogs++;
                    Log(s_filmReleases[i] == 1
                        ? $"scan camera: P{i + 1}'s view was put on {film.Name} during P{s_scanner + 1}'s scan; back on their character (now {(pc.PlayerCamera?.ViewTarget.Target as GameObject)?.Name})"
                        : $"scan camera: the game keeps putting P{i + 1}'s view on {film.Name}; letting it run and giving the view back when the film is over");
                }
            }
        }
        catch (Exception e)
        {
            if (s_filmLogs++ < ModLog.Cap(10))
            {
                Log($"scan camera guard failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private static void Log(string msg)
    {
        if (s_logs < 3000)
        {
            s_logs++;
            ModLog.Write("CrimeScene: " + msg);
        }
    }

    private static RPlayerController? Player(int i)
    {
        var engine = Game.GetEngine();
        return engine.GamePlayers.Count > i ? engine.GamePlayers[i]?.Actor as RPlayerController : null;
    }

    private static bool TwoPlayers() => Player(1) != null;

    private static string Who(Controller? pc)
    {
        if (pc == null)
        {
            return "none";
        }
        for (var i = 0; i < 4; i++)
        {
            var p = Player(i);
            if (p == null)
            {
                break;
            }
            if (ReferenceEquals(p, pc))
            {
                return $"P{i + 1}";
            }
        }
        return $"other({pc.Name})";
    }

    private static string WhoOwnsPawn(Actor? a)
    {
        for (var i = 0; i < 4; i++)
        {
            var p = Player(i);
            if (p == null)
            {
                break;
            }
            if (a != null && ReferenceEquals(p.Pawn, a))
            {
                return $"P{i + 1}";
            }
        }
        return a == null ? "none" : $"other({a.Name})";
    }

    // Extra players are refused the scanner unless their character may scan, and while another player is scanning.
    private static bool RefuseScan(string who, out string why)
    {
        why = "";
        if (!TwoPlayers())
        {
            return false;
        }
        if (who == "P1")
        {
            // P1 always has a scanner, but waits while P2-P4 finish a scan
            for (var o = 1; o < 4; o++)
            {
                if (InScan(o))
                {
                    why = $"P{o + 1} is scanning";
                    return true;
                }
            }
            return false;
        }
        var i = IndexOf(who);
        if (i < 0)
        {
            why = "not a player";
            return true;
        }
        if (!CharacterMayScan(i))
        {
            why = "this player has no evidence scanner (p2_evidence_scanner)";
            return true;
        }
        for (var o = 0; o < 4; o++)
        {
            if (o != i && InScan(o))
            {
                why = $"P{o + 1} is scanning";
                return true;
            }
        }
        return false;
    }

    // Crime-scene areas: the same, for players' pawns and controllers only. Only entering: leaving is never refused.
    private static bool RefuseScene(string who, out string why)
    {
        why = "";
        return IndexOf(who) >= 0 && RefuseScan(who, out why);
    }

    private static string StateOf(StateObject? o)
    {
        try
        {
            return o == null || !o.IsValid ? "-" : o.GetStateName().ToString();
        }
        catch
        {
            return "?";
        }
    }

    // ---- FIX: P1's missing investigate HUD extension in split screen ----------------------------------------------------
    // 2026-12-06 split-screen log: P1's HUD movie had InvestigateMovie=null while P1 was scanning (single player has it), so
    // the scanner overlay (READY / frame / reticle) never appears and the reconstruction timeline never starts (no scan
    // progress). The extension's name and movie path are compressed inside the packages, so they are learned at run time:
    // whenever P1's HUD has a working investigate extension (single player), its name/path are saved to
    // Debug\investigate_extension.txt in the mod folder. In split screen, when P1 is scanning without one, the mod creates it
    // on P1's HUD from the saved values (like the mod builds P2's other HUD extensions). [options] csi_create_investigate = true
    private static long s_nextInv;
    private static bool s_invSaved;
    private static string? s_invName;
    private static string? s_invPath;
    private static bool s_triedThisScan;
    private static int s_invLogs;

    private static long s_nextCreate;
    private static int s_creates;
    private static string? s_lastHud;
    private static bool s_replayedThisScan;

    // Investigate extensions the mod built by hand; the game does not close these, so the mod does when scan mode ends.
    private static readonly List<RHudExtensionInvestigate> s_ourExts = new();

    private static void CloseOurExtensions(string why)
    {
        if (s_ourExts.Count == 0)
        {
            return;
        }
        var closed = 0;
        foreach (var ext in s_ourExts)
        {
            try
            {
                if (ext != null && ext.IsValid)
                {
                    for (var i = 0; i < 4; i++)
                    {
                        var hud = Player(i)?.HudMovieNew;
                        if (hud != null && hud.IsValid && ReferenceEquals(hud.InvestigateMovie, ext))
                        {
                            hud.InvestigateMovie = null;
                        }
                    }
                    ext.Close();
                    closed++;
                }
            }
            catch (Exception e)
            {
                Log($"  closing a mod-built investigate extension failed: {e.GetType().Name}: {e.Message}");
            }
        }
        s_ourExts.Clear();
        Log($"closed {closed} mod-built investigate extension(s) ({why})");
    }

    private static string MoveOf(RPlayerController? pc)
    {
        try
        {
            var m = (pc?.Pawn as RPawnPlayer)?.CurrentSpecialMove;
            return m != null && m.IsValid ? m.Class.Name.ToString() : "none";
        }
        catch
        {
            return "?";
        }
    }

    // Calls the game makes on the investigate extension when scan mode starts (read off the working single-player state:
    // timeline clip cached). Plain calls, no hooks.
    private static void ReplayScanStart(RHudExtensionInvestigate ext)
    {
        try
        {
            ext.ShowTimeline();
            Log("  replayed ShowTimeline()");
        }
        catch (Exception e)
        {
            Log($"  ShowTimeline failed: {e.GetType().Name}: {e.Message}");
        }
        try
        {
            var tl = ext.GetTimeLine();
            Log($"  GetTimeLine() -> {(tl == null ? "null" : "clip found")}; cached={(ext.mcTimeLineCached == null ? "null" : "set")}");
        }
        catch (Exception e)
        {
            Log($"  GetTimeLine failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // Why the overlay was missing and stayed on DETECTED (2026-12-15, read from the game's script and the HUD movie):
    // RPlayerController.StartInvestigateMovie returns at once for a split-screen player. Otherwise it creates the overlay,
    // then calls HudMovieNew.SetInvestigateModeAuto() and CurrentForensicsDevice.SetInvestigateMovieInfo(), which sends the
    // device's filter mode to the movie (SwitchToMode). Only filter mode DPPE_CaseFile turns the movie's bScannerMode on, and
    // its StartScanning does nothing without it: no SCANNING text, no bar, and no progress, because that animation is what
    // reports the percentage to the game. The overlay built here got neither call. It gets both now, and the mode again
    // whenever it changes. P2-P4's copy may also never be flagged ready, so that is done too. Calling a clip that isn't
    // loaded can crash the game, so false = not there yet, ask again on the next check.
    private static nint s_readyExt;
    private static int s_sentMode = -1;

    private static bool OverlayReady(RPlayerController pc, RHudExtensionInvestigate ext)
    {
        var movie = ext.HostMovie as BmSDK.GFxUI.GFxMoviePlayer;
        var root = ext.LocalRootStringPath.ToString();
        if (movie == null || string.IsNullOrEmpty(root) || movie.GetVariableObject(GameText.Of(root), null) == null)
        {
            return false;
        }
        var first = s_readyExt != ext.Ptr;
        if (first)
        {
            s_readyExt = ext.Ptr;
            s_sentMode = -1;
            var was = ext.IsReadyToCallFunctions();
            if (!was)
            {
                ext.bReadyToCallFunctions = true;
            }
            pc.HudMovieNew?.SetInvestigateModeAuto();
            Log($"{Who(pc)}'s scanner overlay is loaded (flagged ready by the game: {was})");
        }
        var dev = pc.CurrentForensicsDevice;
        if (dev == null || !dev.IsValid)
        {
            return true;
        }
        var mode = (int)dev.CurrentFilterMode;
        if (mode != s_sentMode)
        {
            s_sentMode = mode;
            dev.SetInvestigateMovieInfo();
            Log($"{Who(pc)}'s scanner overlay switched to {dev.CurrentFilterMode} by {dev.Class.Name} (DPPE_CaseFile = scanner mode)");
        }
        return true;
    }
    private static string? InvFile()
    {
        try
        {
            var dir = global::Etkramer.SplitScreen.SplitScreen.Instance?.Mod?.DirectoryPath;
            return dir == null ? null : System.IO.Path.Combine(dir, "Debug", "investigate_extension.txt");
        }
        catch
        {
            return null;
        }
    }

    private static void LoadInv()
    {
        if (s_invName != null)
        {
            return;
        }
        try
        {
            var f = InvFile();
            if (f != null && System.IO.File.Exists(f))
            {
                var parts = System.IO.File.ReadAllText(f).Trim().Split('|');
                if (parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0)
                {
                    s_invName = parts[0];
                    s_invPath = parts[1];
                    s_invSaved = true;
                }
            }
        }
        catch
        {
            // none saved
        }
    }

    private static void InvestigateCheck(long now)
    {
        if (now < s_nextInv)
        {
            return;
        }
        s_nextInv = now + 250;
        try
        {
            var p1 = Subject(); // P1, or the Batman P2-P4 who is scanning
            if (p1 == null || p1.HudMovieNew is not { } hud || !hud.IsValid)
            {
                return;
            }
            if (hud.Name != s_lastHud)
            {
                s_lastHud = hud.Name;
                s_creates = 0;
                s_nextCreate = 0;
            }
            var inv = hud.InvestigateMovie;
            if (inv != null && inv.IsValid)
            {
                // split screen: scanning with the extension present but its timeline clip not wired -> replay scan start once
                if (TwoPlayers() && Opt("csi_create_investigate", true))
                {
                    var d = p1.CurrentForensicsDevice;
                    var scanningNow = d != null && d.IsValid && d.bInScanMode;
                    if (!scanningNow)
                    {
                        s_replayedThisScan = false;
                        // 13:18 test: an extension the mod built stayed on screen after scan mode ended. Close it.
                        if (s_ourExts.Count > 0)
                        {
                            CloseOurExtensions("scan mode ended");
                            return;
                        }
                    }
                    else if (!OverlayReady(p1, inv))
                    {
                        return; // still loading
                    }
                    else if (!s_replayedThisScan && inv.mcTimeLineCached == null)
                    {
                        s_replayedThisScan = true;
                        Log($"{Who(p1)} is scanning but the investigate timeline clip is not wired; replaying the scan-start calls");
                        ReplayScanStart(inv);
                    }
                }
                // learn/save the working extension's name and path
                var n = inv.ExtensionName.ToString();
                var p = inv.ExtensionPath.ToString();
                if (!s_invSaved && n.Length > 0 && p.Length > 0)
                {
                    s_invName = n;
                    s_invPath = p;
                    s_invSaved = true;
                    try
                    {
                        var f = InvFile();
                        if (f != null)
                        {
                            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(f)!);
                            System.IO.File.WriteAllText(f, $"{n}|{p}");
                        }
                    }
                    catch
                    {
                        // keep in memory only
                    }
                    Log($"learned P1 investigate extension: name='{n}' path='{p}'");
                }
                return;
            }

            // Round 2 (13:12 log): created mid-scan, the extension showed the overlay and DETECTED but its timeline clip stayed
            // null (single player: set), so the scan never progressed. The game wires that clip up when scan mode starts, so
            // the extension is now created BEFORE scanning: as soon as P1's HUD is ready in split screen (at most once a second,
            // 5 failed tries in a row; the count resets whenever the extension is present, because the game removes it every time scan mode ends). If it still has to be created mid-scan, the game's scan-start calls are replayed.
            if (!TwoPlayers() || !Opt("csi_create_investigate", true) || !hud.bCommonElementsInitialised)
            {
                return;
            }
            var dev = p1.CurrentForensicsDevice;
            var scanning = dev != null && dev.IsValid && dev.bInScanMode;
            if (!scanning)
            {
                s_creates = 0; // every scan gets its own tries
                s_replayedThisScan = false;
                // 13:18 test: building it before scanning left the overlay on screen at all times. Only while P1 scans.
                if (s_ourExts.Count > 0)
                {
                    CloseOurExtensions("scan mode ended");
                }
                return;
            }
            if (now < s_nextCreate || s_creates >= 5)
            {
                return;
            }
            s_nextCreate = now + 1000;

            // First let the game build it its own way.
            s_creates++;
            try
            {
                p1.StartInvestigateMovie();
                var made = hud.InvestigateMovie;
                Log($"{Who(p1)} scanning with no investigate extension: called StartInvestigateMovie() (#{s_creates}) -> {(made != null && made.IsValid ? "created by the game" : "still none")}");
                if (made != null && made.IsValid)
                {
                    Log($"  {Who(p1)} HUD now: {HudSlots(p1)}");
                    return;
                }
            }
            catch (Exception e)
            {
                Log($"  StartInvestigateMovie failed: {e.GetType().Name}: {e.Message}");
            }

            LoadInv();
            if (s_invName == null || s_invPath == null)
            {
                if (scanning && !s_triedThisScan)
                {
                    s_triedThisScan = true;
                    Log("P1 is scanning with no investigate HUD extension, and its name/path are not known yet: do one evidence scan in single player first so the mod can learn them");
                }
                return;
            }

            Log($"  building it by hand instead (name='{s_invName}' path='{s_invPath}')");
            var ext = new RHudExtensionInvestigate(p1);
            ext.Init(p1, s_invName, s_invPath);
            s_ourExts.Add(ext);
            var after = hud.InvestigateMovie;
            if (after == null || !after.IsValid)
            {
                try
                {
                    hud.InvestigateMovie = ext;
                    Log("  Init did not register it on the HUD; assigned InvestigateMovie directly");
                }
                catch (Exception e)
                {
                    Log($"  could not assign InvestigateMovie: {e.GetType().Name}: {e.Message}");
                }
            }
            if (OverlayReady(p1, ext))
            {
                ReplayScanStart(ext);
            }
            Log($"  {Who(p1)} HUD now: {HudSlots(p1)}");
        }
        catch (Exception e)
        {
            if (s_invLogs++ < ModLog.Cap(10))
            {
                Log($"investigate check failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    // Escape hatch: a stuck scan leaves P1 in scan mode (first-person view, no way out). NumPad 5 (unbound in the game) forces
    // P1 out: stops the reconstruction scanner, exits the device's scan mode, clears the controller's scan flag and turns
    // detective/investigate mode off. [options] csi_unstick_key = "NumPad5"
    public override void OnKeyDown(Keys key)
    {
        try
        {
            var want = Keys.NumPad5;
            try
            {
                var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
                if (opts != null && opts.TryGetValue("csi_unstick_key", out var v)
                    && System.Enum.TryParse<Keys>(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture), true, out var parsed))
                {
                    want = parsed;
                }
            }
            catch
            {
                // keep NumPad5
            }
            if (key == want)
            {
                Unstick();
            }
        }
        catch (Exception e)
        {
            Log($"unstick key failed: {e.GetType().Name}: {e.Message}");
        }
        base.OnKeyDown(key);
    }

    private static void Unstick()
    {
        var p1 = Subject();
        if (p1 == null)
        {
            return;
        }
        Log($"UNSTICK pressed: {Who(p1)} state {StateOf(p1)}, forcing {Who(p1)} out of scan mode");
        void Step(string what, Action a)
        {
            try
            {
                a();
                Log($"  {what}: ok");
            }
            catch (Exception e)
            {
                Log($"  {what}: {e.GetType().Name}: {e.Message}");
            }
        }
        var pawn = p1.Pawn as RPawnPlayer;
        var ps = pawn?.PhotoScanner;
        if (ps != null && ps.IsValid && ps.bIsActive)
        {
            Step("scanner StopScanning", () => ps.StopScanning());
            Step("scanner Deactivate", () => ps.Deactivate());
        }
        var dev = p1.CurrentForensicsDevice;
        if (dev != null && dev.IsValid && dev.bInScanMode)
        {
            Step("device ExitScanMode", () => dev.ExitScanMode());
        }
        Step("bExitScanModeRequested = true", () => p1.bExitScanModeRequested = true);
        Step("SetScanModeActive(false)", () => p1.SetScanModeActive(false));
        Step("ForceOffInvestigate", () => p1.ForceOffInvestigate());
        // 13:18 log: all of the above ran but P1 stayed in controller state SpecialMove (first-person lock). The scan view is
        // a pawn special move; end it the game's own way.
        var move = pawn?.CurrentSpecialMove;
        if (move != null && move.IsValid)
        {
            string end = "?";
            try
            {
                end = move.GetEndControllerState().ToString();
            }
            catch
            {
                // name only
            }
            Log($"  P1 special move {move.Class.Name} (ends in state '{end}')");
            Step("special move FinishSpecialMove", () => move.FinishSpecialMove());
        }
        else
        {
            Log("  P1 has no current special move");
        }
        CloseOurExtensions("unstick");
        Log($"  P1 state now {StateOf(p1)}, move={MoveOf(p1)}");
    }

    public override void OnTick()
    {
        var now = Environment.TickCount64;
        ScanCameraGuard(now);
        InvestigateCheck(now);
        ScannerTickAssist(now);
        InputTrace(now);
        ScanAssist(now);
        if (now < s_nextCheck)
        {
            return;
        }
        s_nextCheck = now + 1000;
        DumpScanState(now);

        try
        {
            var p1 = Subject(); // P1, or the Batman P2-P4 who is scanning
            if (p1 == null || !TwoPlayers() || !KeepP1())
            {
                return;
            }
            if (Game.GetGameInfo() is not RGameInfo gi || gi.mCrimeSceneInvestigation is not { } csi || !csi.IsValid)
            {
                return;
            }
            var cur = csi.mPlayerController;
            if (!ReferenceEquals(cur, p1))
            {
                s_fixes++;
                Log($"system controller was {Who(cur)}; set to {Who(p1)} (fix #{s_fixes})");
                csi.SetPlayerController(p1);
            }
        }
        catch (Exception e)
        {
            Log($"check failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // Split screen scans reach SCAN_SimpleScan but the percentage never moves (13:17-13:18 logs). If the reconstruction
    // scanner's own per-frame update is not being run for P1 (its TimeRunning stops advancing while a scan is active),
    // run it from here. Only in split screen, only while it is stalled. [options] csi_tick_scanner = true
    private static float s_lastTimeRunning = -1;
    private static long s_lastTimeRunningChange;
    private static long s_lastAssist;
    private static bool s_assisting;

    private static void ScannerTickAssist(long now)
    {
        try
        {
            var p1 = Subject();
            var ps = (p1?.Pawn as RPawnPlayer)?.PhotoScanner;
            if (p1 == null || ps == null || !ps.IsValid || !ps.bIsActive || !ps.mIsScanActive || !TwoPlayers() || !Opt("csi_tick_scanner", true))
            {
                if (s_assisting)
                {
                    s_assisting = false;
                    Log("scanner tick assist off (scan over)");
                }
                s_lastTimeRunning = -1;
                s_lastAssist = 0;
                return;
            }
            var tr = ps.TimeRunning;
            if (tr != s_lastTimeRunning)
            {
                // moved since our last look (or our last update): the game is running it itself
                var wasAssisting = s_assisting;
                s_lastTimeRunning = tr;
                s_lastTimeRunningChange = now;
                s_lastAssist = 0;
                s_assisting = false;
                if (wasAssisting)
                {
                    Log("scanner tick assist off (the game is updating the scanner again)");
                }
                return;
            }
            if (!s_assisting)
            {
                if (now - s_lastTimeRunningChange < 500)
                {
                    return;
                }
                s_assisting = true;
                Log($"{Who(p1)}'s scanner is active but not being updated (TimeRunning stuck at {tr:0.00}); updating it from the mod each frame");
            }
            var dt = s_lastAssist == 0 ? 0.016f : Math.Clamp((now - s_lastAssist) / 1000f, 0.001f, 0.1f);
            s_lastAssist = now;
            ps.PlayerTick(dt);
            s_lastTimeRunning = ps.TimeRunning;
        }
        catch (Exception e)
        {
            if (s_invLogs++ < ModLog.Cap(10))
            {
                Log($"scanner tick assist failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    // 13:22 log: during a split-screen scan P1's scanner ticks (TimeRunning advances) but never sees input (mHadInput=False,
    // FramesStopped climbing). Read-only: every 100 ms while P1 is in scan mode, log both players' input values whenever
    // they change, to see where P1's "hold to scan" goes.
    private static long s_nextInput;
    private static string? s_lastInput;
    private static int s_inputLogs;

    private static string InputOf(RPlayerController? pc)
    {
        if (pc?.PlayerInput is not RPlayerInput pi || !pi.IsValid)
        {
            return "none";
        }
        static string F(float v) => Math.Abs(v) < 0.05f ? "0" : v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        var lp = pc.Player as LocalPlayer;
        return $"ctl={(lp != null ? lp.ControllerId : -1)} pad={pi.bUsingGamepad} fwd={F(pi.aForward)} str={F(pi.aStrafe)} baseY={F(pi.aBaseY)} turn={F(pi.aTurn)} look={F(pi.aLookUp)} " +
               $"LY={F(pi.RawLeftY)} LX={F(pi.RawLeftX)} RY={F(pi.RawRightY)} RX={F(pi.RawRightX)} RT={F(pi.aRightTrigger)}/{F(pi.aRightAnalogTrigger)} LT={F(pi.aLeftTrigger)}/{F(pi.aLeftAnalogTrigger)} " +
               $"LB={pi.aLeftShoulder} RB={pi.aRightShoulder} A={pi.bRunButton} X={pi.aQuickStrike} B={pi.aStunSlamButton} Y={pi.aTakedownButton} grap={pi.aGrappleButton} gadget={pi.bReadyGadgetButton} forensic={pi.bForensicsButton} crouch={pi.bCrouchButton}";
    }

    // Read-only: what the scan's progress depends on (scanner power, the device's scan timer, the evidence target).
    private static string PowerOf(RPlayerController p1)
    {
        var sb = new System.Text.StringBuilder();
        var ps = (p1.Pawn as RPawnPlayer)?.PhotoScanner;
        var dev = p1.CurrentForensicsDevice;
        try
        {
            sb.Append($"power={ps?.GetScannerPower():0.00}");
        }
        catch (Exception e)
        {
            sb.Append($"power=err({e.GetType().Name})");
        }
        try
        {
            sb.Append($" devPower={dev?.CurrentScannerPower:0.00} devTimer={dev?.ScanTimer:0.00} scanReq={dev?.bScanRequested}");
        }
        catch (Exception e)
        {
            sb.Append($" dev=err({e.GetType().Name})");
        }
        try
        {
            sb.Append($" target={(ps?.EvidenceBeingScanned != null ? "set" : "null")} last={(ps?.EvidenceLast != null ? "set" : "null")}");
        }
        catch (Exception e)
        {
            sb.Append($" target=err({e.GetType().Name})");
        }
        return sb.ToString();
    }

    // Fallback: if P1 holds A in SCAN_SimpleScan and the game's percentage does not move, drive it from the mod (scanner and
    // the HUD bar) and finish the scan through the scanner's own completion calls. Progress is kept if A is let go and held
    // again; it resets when scan mode ends. Split screen only. [options] csi_scan_assist = true
    private static long s_assistLastTick;
    private static long s_assistHeldMs;
    private static bool s_gameDrives; // the game's own scan animation is reporting progress for this hold
    private static int s_assistBasePct = -1;
    private static bool s_assistOn;
    private static bool s_assistDone;
    private static int s_assistLogs;

    private static void ShowPct(RPlayerController p1, RPhotoScanner ps, int pct)
    {
        void Try(string what, Action a)
        {
            try
            {
                a();
            }
            catch (Exception e)
            {
                if (s_assistLogs++ < ModLog.Cap(8))
                {
                    Log($"  scan assist {what} failed: {e.GetType().Name}: {e.Message}");
                }
            }
        }
        Try("scanner percentage", () => ps.ScannerPercentageUpdate(pct));
        Try("scanner bar", () => ps.SetScannerPercentageComplete(pct));
        var hud = p1.HudMovieNew;
        if (hud != null && hud.IsValid)
        {
            Try("HUD percentage", () => hud.ScannerPercentageUpdate(pct));
            var inv = hud.InvestigateMovie;
            if (inv != null && inv.IsValid && OverlayReady(p1, inv))
            {
                Try("HUD bar", () => inv.SetScannerPercentageComplete(pct));
            }
        }
    }

    private static void ScanAssist(long now)
    {
        try
        {
            var p1 = Subject();
            var ps = (p1?.Pawn as RPawnPlayer)?.PhotoScanner;
            if (p1 == null || ps == null || !ps.IsValid || !ps.bIsActive || !TwoPlayers() || !Opt("csi_scan_assist", true))
            {
                if (s_assistOn || s_assistHeldMs > 0)
                {
                    Log("scan assist: reset (scan mode ended)");
                }
                s_assistOn = false;
                s_assistDone = false;
                s_gameDrives = false;
                s_assistHeldMs = 0;
                s_assistBasePct = -1;
                s_assistLastTick = 0;
                return;
            }
            var holding = ps.mScanningState.ToString() == "SCAN_SimpleScan";
            var dt = s_assistLastTick == 0 ? 0 : Math.Min(100, now - s_assistLastTick);
            s_assistLastTick = now;
            if (!holding)
            {
                s_gameDrives = false;
                if (!s_assistOn)
                {
                    s_assistHeldMs = 0;
                    s_assistBasePct = -1; // the percentage of the last scan stays, so each hold is measured from its own start
                }
                if (ps.mScanningState.ToString() == "SCAN_Ready" && s_assistDone)
                {
                    s_assistDone = false; // ready for the next piece of evidence
                    s_assistHeldMs = 0;
                    s_assistOn = false;
                    s_assistBasePct = -1;
                }
                return;
            }
            if (s_assistDone || s_gameDrives)
            {
                return;
            }
            if (s_assistBasePct < 0)
            {
                s_assistBasePct = ps.CompletionPercentage;
            }
            s_assistHeldMs += dt;
            if (!s_assistOn)
            {
                // give the game 0.6 s of holding to make progress on its own
                if (ps.CompletionPercentage != s_assistBasePct)
                {
                    s_gameDrives = true;
                    Log($"{Who(p1)}'s scan is progressing on its own ({s_assistBasePct}% -> {ps.CompletionPercentage}%); the mod's scan bar stays off");
                    return;
                }
                if (s_assistHeldMs < 600)
                {
                    return;
                }
                s_assistOn = true;
                s_assistHeldMs = 0;
                Log($"scan assist: {Who(p1)} holding A, game progress stuck at {ps.CompletionPercentage}% ({PowerOf(p1)}); driving it from the mod");
            }
            // about 2.5 s of holding for a full scan
            var pct = (int)Math.Min(100, s_assistHeldMs / 25);
            ShowPct(p1, ps, pct);
            if (pct < 100)
            {
                return;
            }
            s_assistDone = true;
            Log($"scan assist: 100%, completing the scan (before: state={ps.mScanningState} pct={ps.CompletionPercentage} {PowerOf(p1)})");
            void Step(string what, Action a)
            {
                try
                {
                    a();
                    Log($"  {what}: ok -> state={ps.mScanningState} pct={ps.CompletionPercentage} processing={ps.bIsProcessing}");
                }
                catch (Exception e)
                {
                    Log($"  {what}: {e.GetType().Name}: {e.Message}");
                }
            }
            Step("SetEvidenceScanned", () => ps.SetEvidenceScanned());
            Step("ScanComplete", () => ps.ScanComplete());
            var hud = p1.HudMovieNew;
            if (hud != null && hud.IsValid)
            {
                Step("HUD ScannerScanComplete", () => hud.ScannerScanComplete());
            }
        }
        catch (Exception e)
        {
            if (s_assistLogs++ < ModLog.Cap(8))
            {
                Log($"scan assist failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private static void InputTrace(long now)
    {
        if (now < s_nextInput || s_inputLogs >= 600)
        {
            return;
        }
        s_nextInput = now + 100;
        try
        {
            var p1 = Player(0);
            var dev = p1?.CurrentForensicsDevice;
            if (p1 == null || dev == null || !dev.IsValid || !dev.bInScanMode || !TwoPlayers())
            {
                s_lastInput = null;
                return;
            }
            var ps = (p1.Pawn as RPawnPlayer)?.PhotoScanner;
            var sig = $"P1[{InputOf(p1)}] P2[{InputOf(Player(1))}]";
            if (sig == s_lastInput)
            {
                return;
            }
            s_lastInput = sig;
            s_inputLogs++;
            Log($"INPUT {sig} | scanner hadInput={ps?.mHadInput} state={ps?.mScanningState} pct={ps?.CompletionPercentage} stopped={ps?.FramesStopped} {PowerOf(p1)}");
        }
        catch (Exception e)
        {
            if (s_inputLogs++ < ModLog.Cap(600))
            {
                Log($"input trace failed: {e.GetType().Name}: {e.Message}");
                s_inputLogs = 600;
            }
        }
    }

    // Read-only snapshot every 2 s while anyone is scanning.
    private static void DumpScanState(long now)
    {
        if (now < s_nextDump || s_dumps >= 150)
        {
            return;
        }
        try
        {
            var busy = false;
            var sb = new System.Text.StringBuilder();
            for (var i = 0; i < 4; i++)
            {
                var pc = Player(i);
                if (pc == null)
                {
                    continue;
                }
                var dev = pc.CurrentForensicsDevice;
                var ps = (pc.Pawn as RPawnPlayer)?.PhotoScanner;
                var devOk = dev != null && dev.IsValid;
                var psOk = ps != null && ps.IsValid;
                if ((devOk && dev!.bInScanMode) || (psOk && ps!.bIsActive))
                {
                    busy = true;
                }
                sb.Append($" | P{i + 1} pc={StateOf(pc)}");
                sb.Append(devOk ? $" inScan={dev!.bInScanMode} devRPC={Who(dev.RPC)}" : " dev=none");
                sb.Append(psOk
                    ? $" photo active={ps!.bIsActive} timeline={ps.mIsTimelineActive} scanActive={ps.mIsScanActive} state={ps.mScanningState} processing={ps.bIsProcessing} pct={ps.CompletionPercentage:0.##} hadInput={ps.mHadInput} timeRunning={ps.TimeRunning:0.0} sinceScan={ps.TimeSinceLastScan:0.0} stopped={ps.FramesStopped} locked={ps.bLockScanning} paused={ps.bPaused} endCalled={ps.bEndScanCalled} cursorVis={ps.mScannerCursorVisible} evidence={ps.EvidenceArray?.Count} camera={ps.mSelectedCamera} photoRPC={Who(ps.RPC)}"
                    : " photo=none");
                sb.Append($" move={MoveOf(pc)}");
                sb.Append(HudSlots(pc));
            }
            if (!busy)
            {
                return;
            }
            s_nextDump = now + 2000;
            s_dumps++;
            Log($"SCAN STATE players={(TwoPlayers() ? 2 : 1)}{sb}");
        }
        catch (Exception e)
        {
            Log($"dump failed: {e.GetType().Name}: {e.Message}");
            s_nextDump = now + 5000;
        }
    }

    // Read-only: which scanner-related HUD extensions this player's HUD movie holds. In single player the reconstruction
    // timeline (RHudExtensionInvestigate.ShowTimeline / GetTimeLine) starts within a second; in split screen it never does.
    private static object? Prop(object? o, string name)
    {
        try
        {
            return o?.GetType().GetProperty(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)?.GetValue(o);
        }
        catch
        {
            return null;
        }
    }

    private static string Slot(object? hud, string name)
    {
        var v = Prop(hud, name);
        if (v == null)
        {
            return $"{name}=null";
        }
        if (v is GameObject g)
        {
            if (!g.IsValid)
            {
                return $"{name}=dead";
            }
            var mov = Prop(v, "MovieInfo") as GameObject;
            var extra = "";
            if (name == "InvestigateMovie")
            {
                extra = $" timelineMc={(Prop(v, "mcTimeLineCached") == null ? "null" : "set")} display={Prop(v, "CurrentDisplayType")} contents='{Prop(v, "LoadedContentsTypeString")}'";
            }
            return $"{name}={g.Name}(movie={mov?.Name}{extra})";
        }
        return $"{name}={v}";
    }

    private static string HudSlots(RPlayerController pc)
    {
        try
        {
            var hud = Prop(pc, "HudMovieNew");
            if (hud is not GameObject h || !h.IsValid)
            {
                return " hud=none";
            }
            return $" hud={h.Name}[{Slot(hud, "InvestigateMovie")}, {Slot(hud, "ScannerMovie")}, {Slot(hud, "CrimeSceneMovie")}, {Slot(hud, "ExtraMovie")}]";
        }
        catch (Exception e)
        {
            return $" hud=err:{e.GetType().Name}";
        }
    }

    [Redirect(typeof(MCrimeSceneInvestigationSystem), nameof(MCrimeSceneInvestigationSystem.SetPlayerController))]
    private static void SetPlayerControllerRedirect(MCrimeSceneInvestigationSystem self, RPlayerController pc)
    {
        var use = pc;
        try
        {
            var p1 = Subject();
            if (KeepP1() && p1 != null && pc != null && !ReferenceEquals(pc, p1) && TwoPlayers())
            {
                Log($"SetPlayerController({Who(pc)}) -> using {Who(p1)} instead");
                use = p1;
            }
        }
        catch
        {
            // pass through unchanged
        }
        self.SetPlayerController(use!);
    }

    // A Batman P2-P4 starts scanning: the one crime-scene system has to be theirs before scan mode starts. The check in
    // OnTick gives it back to P1 once they stop.
    private static void GiveSystemTo(RPlayerController? pc)
    {
        try
        {
            if (pc != null && TwoPlayers() && KeepP1() && Game.GetGameInfo() is RGameInfo gi
                && gi.mCrimeSceneInvestigation is { } csi && csi.IsValid && !ReferenceEquals(csi.mPlayerController, pc))
            {
                csi.SetPlayerController(pc);
                Log($"system controller given to {Who(pc)} for their scan (now {Who(csi.mPlayerController)})");
            }
        }
        catch (Exception e)
        {
            Log($"giving the system to {Who(pc)} failed: {e.GetType().Name}: {e.Message}");
        }
    }

    [Redirect(typeof(RForensicsDevice), nameof(RForensicsDevice.EnterScanMode), IncludeOverrides = true)]
    private static void EnterScanModeRedirect(RForensicsDevice self)
    {
        var who = Who(self.RPC);
        var why = "";
        if (who != "P1" && RefuseScan(who, out why))
        {
            Log($"EnterScanMode for {who} REFUSED: {why}");
            return;
        }
        Log($"EnterScanMode for {who}");
        var index = IndexOf(who);
        if (index >= 0)
        {
            s_scanner = index;
            s_enteredAt = s_scanSeenAt = Environment.TickCount64;
            if (index > 0)
            {
                GiveSystemTo(Player(index));
            }
        }
        self.EnterScanMode();
    }

    [Redirect(typeof(RPhotoScanner), nameof(RPhotoScanner.Activate), IncludeOverrides = true)]
    private static void PhotoScannerActivateRedirect(RPhotoScanner self, RPlayerController pc)
    {
        var who = Who(pc);
        var why = "";
        if (who != "P1" && RefuseScan(who, out why))
        {
            Log($"PhotoScanner.Activate for {who} REFUSED: {why}");
            return;
        }
        self.Activate(pc);
        Log($"PhotoScanner.Activate {self.Name} for {who} -> active={self.bIsActive} timeline={self.mIsTimelineActive} cursorVis={self.mScannerCursorVisible} evidence={self.EvidenceArray?.Count}");
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.SwitchToScanMode), IncludeOverrides = true)]
    private static void SwitchToScanModeRedirect(RPlayerController self)
    {
        if (RefuseScan(Who(self), out var why))
        {
            Log($"SwitchToScanMode for {Who(self)} REFUSED: {why}");
            return;
        }
        self.SwitchToScanMode();
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.SetScanModeActive), IncludeOverrides = true)]
    private static void SetScanModeActiveRedirect(RPlayerController self, bool active)
    {
        if (active && RefuseScan(Who(self), out var why))
        {
            Log($"SetScanModeActive(true) for {Who(self)} REFUSED: {why}");
            return;
        }
        self.SetScanModeActive(active);
    }

    [Redirect(typeof(RCrimeSceneBase), nameof(RCrimeSceneBase.Touch), IncludeOverrides = true)]
    private static void CrimeSceneTouchRedirect(RCrimeSceneBase self, Actor other, PrimitiveComponent comp, System.Numerics.Vector3 hitLoc, System.Numerics.Vector3 hitNormal)
    {
        if (RefuseScene(WhoOwnsPawn(other), out var why))
        {
            Log($"{self.Name}: Touch by {WhoOwnsPawn(other)} ignored: {why}");
            return;
        }
        self.Touch(other, comp, hitLoc, hitNormal);
    }

    [Redirect(typeof(RCrimeSceneBase), nameof(RCrimeSceneBase.UnTouch), IncludeOverrides = true)]
    private static void CrimeSceneUnTouchRedirect(RCrimeSceneBase self, Actor other)
    {
        self.UnTouch(other);
    }

    [Redirect(typeof(RCrimeSceneBase), nameof(RCrimeSceneBase.SetIsInCrimeScene), IncludeOverrides = true)]
    private static void SetIsInCrimeSceneRedirect(RCrimeSceneBase self, RPlayerController pc, bool inScene)
    {
        if (inScene && RefuseScene(Who(pc), out var why))
        {
            Log($"{self.Name}: SetIsInCrimeScene({Who(pc)}, {inScene}) ignored: {why}");
            return;
        }
        self.SetIsInCrimeScene(pc, inScene);
    }

    [Redirect(typeof(RCrimeSceneBase), nameof(RCrimeSceneBase.LockCrimeScene), IncludeOverrides = true)]
    private static void LockCrimeSceneRedirect(RCrimeSceneBase self, RPlayerController pc)
    {
        self.LockCrimeScene(pc);
        if (s_locking || !TwoPlayers())
        {
            return;
        }
        // The case is closed. The level script that closes it (MSeqAct_StartCaseFile) only tells the first player, so a P2 who
        // finished the scan would never be asked to leave scan mode. Tell everyone (does nothing for players outside the area).
        s_locking = true;
        try
        {
            for (var i = 0; i < 4; i++)
            {
                if (Player(i) is { Pawn: not null } other && !ReferenceEquals(other, pc))
                {
                    self.LockCrimeScene(other);
                }
            }
            Log($"{self.Name}: closed for {Who(pc)} and every other player (last scan by P{s_scanner + 1})");
        }
        catch (Exception e)
        {
            Log($"{self.Name}: closing it for every player failed: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            s_locking = false;
        }
    }

    private static bool s_locking;
}