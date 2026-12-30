using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// Evidence scans and evidence trails for every player (2026-12-19; user: every player gets an evidence scanner, and a
// scan finished by one is finished for everyone). Read from the game's own script; nothing here depends on the level.
//
// Scans: a finished scan is one global flag (REvidenceLog.SetEvidenceScanned: "<crime scene>_<evidence>"), so it already
// counts for the story whoever did it. But each player keeps their own count (NumEvidenceInCrimeSceneCollected), and
// RPlayerController.RefreshCrimeSceneCompletion, which recounts from the flags, only runs for the player who scanned. The
// others in the scene kept the old count: their HUD stayed behind and the scene never counted as finished for them. Every
// recount now runs for every other player standing in a crime scene. Option evidence_share (default true).
//
// Trails (MForensicDnaSplatTrail): which trail is active and which marks were found are global too. What went wrong:
//  * Each player's device sets how visible the same marks are (SetEvidenceLevelsForFilterMode). One player far away or
//    leaving detective mode hid the marks another was following. Other characters than Batman never showed them at all
//    (bIsBatman). Now one level is worked out for all players: the nearest player in detective mode decides.
//  * Finding a mark happens in RForensicsDevice.DrawHUD and needs the detective overlay (HudMovieNew.InvestigateMovie),
//    which the game never opens in split screen (StartInvestigateMovie returns for IsSplitscreenPlayer). So no player,
//    P1 included, could find marks. The same test is made here for every player without that overlay.
// Option evidence_trails_all_players (default true). Logged as "Evidence:".
//
// Only void functions with plain arguments are hooked (out/struct/interface hooks broke scanning before).
[Script]
public sealed class SplitScreenEvidenceShare : Script
{
    private const float ShowFull = 3600f, ShowNone = 4400f; // the game's own distances
    private const float FindRange = 1900f, FindNewRange = 800f;

    private static bool s_sharing;
    private static bool s_applying;
    private static long s_nextApply;
    private static long s_nextFind;
    private static int s_logs;
    private static readonly HashSet<string> s_once = new();
    private static readonly int[] s_collected = { -1, -1, -1, -1 };
    private static readonly string[] s_following = { "", "", "", "" };

    private static void Log(string msg)
    {
        if (s_logs++ < ModLog.Cap(200))
        {
            ModLog.Write("Evidence: " + msg);
        }
    }

    private static void LogOnce(string key, string msg)
    {
        if (s_once.Add(key))
        {
            Log(msg);
        }
    }

    private static bool Opt(string key)
    {
        try
        {
            var o = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            return o == null || !o.TryGetValue(key, out var v) || Convert.ToBoolean(v);
        }
        catch
        {
            return true;
        }
    }

    private static int Count()
    {
        try
        {
            return Math.Min(Game.GetEngine().GamePlayers.Count, 4);
        }
        catch
        {
            return 0;
        }
    }

    private static RPlayerController? Player(int i)
    {
        var ps = Game.GetEngine().GamePlayers;
        return i < ps.Count && ps[i]?.Actor is RPlayerController { IsValid: true } pc ? pc : null;
    }

    private static int IndexOf(RPlayerController pc)
    {
        for (var i = 0; i < Count(); i++)
        {
            if (Player(i) is { } p && p.Ptr == pc.Ptr)
            {
                return i;
            }
        }
        return -1;
    }

    // ---- the game's own detective overlay for every player ----
    // RPlayerController.StartInvestigateMovie stops here for split-screen players (bytes read from BmGame.upk):
    //   0BD 07 C9 00 1C <function> 4A 16   if IsSplitscreenPlayer()
    //   0C7 04 0B                          return
    //   0C9 07 52 01                       if no overlay yet: create it ...
    // The return becomes two "do nothing" bytes, so every player takes the single-player path and the game opens, switches
    // and closes the overlay itself. It finds trail marks itself then too, and the hand-built overlay in CrimeSceneGuard and
    // FindMark below only step in when the overlay is missing. Only this copy in memory changes, never a game file, and only
    // if all the bytes around it match. Option evidence_native_overlay (default true); turning it off puts the return back.
    private const string OverlayFunction = "BmGame.RPlayerController.StartInvestigateMovie";
    private static bool s_overlayGaveUp;
    private static long s_nextOverlay;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MemInfo
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public nint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern nint VirtualQuery(nint address, out MemInfo info, nint length);

    private static bool Writable(nint p, int len)
    {
        if (p == 0 || VirtualQuery(p, out var mi, System.Runtime.InteropServices.Marshal.SizeOf<MemInfo>()) == 0)
        {
            return false;
        }
        return mi.State == 0x1000 && (mi.Protect & (0x04 | 0x40)) != 0 && (mi.Protect & 0x100) == 0
               && (long)p + len <= (long)mi.BaseAddress + (long)mi.RegionSize;
    }

    private static void NativeOverlay(long now)
    {
        if (s_overlayGaveUp || now < s_nextOverlay)
        {
            return;
        }
        s_nextOverlay = now + 5000;
        try
        {
            var fn = GameObject.StaticFindObjectChecked<Function>(Function.StaticClass(), null, OverlayFunction, true);
            if (fn == null)
            {
                return; // not loaded yet
            }
            if (!Writable(fn.Ptr + 0x44, 8))
            {
                s_overlayGaveUp = true;
                Log("game's own overlay: function data can't be read; left alone");
                return;
            }
            var code = System.Runtime.InteropServices.Marshal.ReadIntPtr(fn.Ptr + 0x44);
            var size = System.Runtime.InteropServices.Marshal.ReadInt32(fn.Ptr + 0x48) & 0xFFFF;
            if (size != 0x19B || !Writable(code, size))
            {
                s_overlayGaveUp = true;
                Log($"game's own overlay: unexpected function size {size}; left alone");
                return;
            }
            byte At(int o) => System.Runtime.InteropServices.Marshal.ReadByte(code + o);
            var around = At(0xBD) == 0x07 && At(0xBE) == 0xC9 && At(0xBF) == 0x00 && At(0xC0) == 0x1C && At(0xC5) == 0x4A
                         && At(0xC6) == 0x16 && At(0xC8) == 0x0B && At(0xC9) == 0x07 && At(0xCA) == 0x52 && At(0xCB) == 0x01;
            var cur = At(0xC7);
            if (!around || (cur != 0x04 && cur != 0x0B))
            {
                s_overlayGaveUp = true;
                Log("game's own overlay: the function's code is not the expected one; left alone");
                return;
            }
            var want = Opt("evidence_native_overlay") ? (byte)0x0B : (byte)0x04;
            if (cur != want)
            {
                System.Runtime.InteropServices.Marshal.WriteByte(code + 0xC7, want);
                Log(want == 0x0B
                    ? "game's own overlay: split-screen check removed, every player gets the detective overlay from the game"
                    : "game's own overlay: split-screen check put back");
            }
        }
        catch (Exception e)
        {
            s_overlayGaveUp = true;
            Log($"game's own overlay failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // The level action that dims the scanner falls back to P1 when it has no player. Give it the player who is scanning.
    [Redirect(typeof(MSeqAct_SetCaseFileScannerVisibility), nameof(MSeqAct_SetCaseFileScannerVisibility.Activated))]
    private static void ScannerVisibilityRedirect(MSeqAct_SetCaseFileScannerVisibility self)
    {
        try
        {
            for (var i = 0; Count() >= 2 && i < Count(); i++)
            {
                if (Player(i) is { CurrentForensicsDevice: { bInScanMode: true } } pc)
                {
                    self.RPC = pc;
                    break;
                }
            }
        }
        catch (Exception e)
        {
            LogOnce("dim", $"scanner visibility failed: {e.GetType().Name}: {e.Message}");
        }
        self.Activated();
    }
    // ---- finished scans ----
    [Redirect(typeof(RPlayerController), nameof(RPlayerController.RefreshCrimeSceneCompletion))]
    private static void RefreshRedirect(RPlayerController self)
    {
        self.RefreshCrimeSceneCompletion();
        if (s_sharing || Count() < 2 || !Opt("evidence_share"))
        {
            return;
        }
        s_sharing = true;
        try
        {
            var from = IndexOf(self);
            if (from < 0 || self.mCurrentCrimeSceneVolume == null)
            {
                return;
            }
            var got = self.NumEvidenceInCrimeSceneCollected;
            var more = got > s_collected[from] && s_collected[from] >= 0;
            s_collected[from] = got;
            var done = "";
            for (var i = 0; i < Count(); i++)
            {
                if (i == from || Player(i) is not { } other || other.mCurrentCrimeSceneVolume == null ||
                    other.Pawn is not RPawnPlayer { PhotoScanner: not null, EvidenceLog: not null })
                {
                    continue;
                }
                other.RefreshCrimeSceneCompletion();
                s_collected[i] = other.NumEvidenceInCrimeSceneCollected;
                done += $" P{i + 1} {other.NumEvidenceInCrimeSceneCollected}/{other.NumEvidenceInCrimeSceneTotal};";
            }
            if (more)
            {
                Log($"P{from + 1} scanned evidence, {got}/{self.NumEvidenceInCrimeSceneTotal} in the scene; recounted for{(done == "" ? " nobody else (no other player in the scene; the scan is stored for everyone)" : done)}");
            }
        }
        catch (Exception e)
        {
            LogOnce("refresh", $"sharing a scan failed: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            s_sharing = false;
        }
    }

    // A player whose evidence log has no controller can't store a scan (every lookup in it goes through the controller).
    private static void CheckLog(int i, RPlayerController pc)
    {
        if (pc.Pawn is not RPawnPlayer pawn || !pawn.IsValid)
        {
            return;
        }
        if (pawn.EvidenceLog is not { } log)
        {
            LogOnce($"nolog:{pawn.Ptr}", $"P{i + 1} ({pawn.Class.Name}) has no evidence log: their scans can't be stored");
            return;
        }
        if (log.Controller == null)
        {
            log.SetOwner(pc);
            Log($"P{i + 1}'s evidence log had no player; given to P{i + 1}");
        }
    }

    // ---- trails: how visible ----
    private static bool InDetective(RPlayerController pc, out RForensicsDevice dev)
    {
        dev = pc.CurrentForensicsDevice;
        return dev != null && dev.IsValid && dev.bIsInFilterMode && !dev.bInScanMode && !dev.bFilterShutdownRequested
               && !dev.bFilterLockMode && pc.Pawn is { IsValid: true };
    }

    private static List<MForensicDnaSplatTrail> Trails(RForensicsDevice dev)
    {
        var list = new List<MForensicDnaSplatTrail>();
        if (dev.ForensicTrailList?.ActorList is not { } marks)
        {
            return list;
        }
        for (var k = 0; k < marks.Count; k++)
        {
            if (marks[k]?.Owner is MForensicDnaSplatTrail { IsValid: true } t)
            {
                list.Add(t);
            }
        }
        return list;
    }

    private static bool Active(RForensicsDevice dev, MForensicDnaSplatTrail t, Dictionary<string, bool> seen)
    {
        var name = t.EvidenceName.ToString() ?? "";
        if (!seen.TryGetValue(name, out var on))
        {
            on = dev.IsEvidenceTrailActive(t);
            seen[name] = on;
        }
        return on;
    }

    [Redirect(typeof(RForensicsDevice), nameof(RForensicsDevice.SetEvidenceLevelsForFilterMode), IncludeOverrides = true)]
    private static void LevelsRedirect(RForensicsDevice self, bool isOn)
    {
        if (s_applying || Count() < 2 || !Opt("evidence_trails_all_players") || !SplitScreenWorldGate.Settled)
        {
            self.SetEvidenceLevelsForFilterMode(isOn);
            return;
        }
        var now = Environment.TickCount64;
        if (isOn && now < s_nextApply)
        {
            return; // every player's device asks every frame; 20 times a second is plenty for all of them together
        }
        s_nextApply = now + 50;
        s_applying = true;
        try
        {
            var viewers = new List<Vector3>();
            for (var i = 0; i < Count(); i++)
            {
                // isOn false: this player is just leaving detective mode, the game clears the flag after this call
                if (Player(i) is { } pc && InDetective(pc, out var dev) && (isOn || dev.Ptr != self.Ptr))
                {
                    viewers.Add(pc.Pawn.Location);
                }
            }
            var active = new Dictionary<string, bool>();
            foreach (var t in Trails(self))
            {
                if (!Active(self, t, active))
                {
                    continue; // the game leaves inactive trails alone here too
                }
                var near = float.MaxValue;
                foreach (var v in viewers)
                {
                    near = MathF.Min(near, Vector3.Distance(v, t.Location));
                }
                var level = near >= ShowNone ? 0f : near <= ShowFull ? 1f : 1f - (near - ShowFull) / (ShowNone - ShowFull);
                t.show(level, level > 0f ? 2 : 0);
            }
        }
        catch (Exception e)
        {
            LogOnce("levels", $"showing trails failed: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            s_applying = false;
        }
    }

    // ---- trails: finding marks ----
    public override void OnTick()
    {
        base.OnTick();
        var now = Environment.TickCount64;
        NativeOverlay(now);
        if (now < s_nextFind)
        {
            return;
        }
        s_nextFind = now + 150;
        try
        {
            if (Count() < 2 || !SplitScreenWorldGate.Settled || global::Etkramer.SplitScreen.SplitScreen.InFrontend)
            {
                return;
            }
            for (var i = 0; i < Count(); i++)
            {
                if (Player(i) is not { } pc || pc.bCinematicMode)
                {
                    continue;
                }
                CheckLog(i, pc);
                // with the overlay up the game does this itself
                if (Opt("evidence_trails_all_players") && InDetective(pc, out var dev) && pc.HudMovieNew is { } hud && hud.InvestigateMovie == null)
                {
                    FindMark(i, pc, dev);
                }
            }
        }
        catch (Exception e)
        {
            LogOnce("find", $"finding trail marks failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // RForensicsDevice.DrawHUD's test: an active trail's mark within 1900 units (800 if not found yet), in plain sight, and
    // near the middle of the view (within 0.22 of the pane's size from its centre; done here with the view angle).
    private static void FindMark(int i, RPlayerController pc, RForensicsDevice dev)
    {
        if (pc.PlayerCamera is not { } cam || pc.ForensicsInvestigator is not { } inv)
        {
            return;
        }
        var pov = cam.CameraCache.POV;
        const float deg = MathF.PI / 180f; // BmSDK rotators are in degrees
        float yaw = pov.Rotation.Yaw * deg, pitch = pov.Rotation.Pitch * deg;
        var forward = new Vector3(MathF.Cos(pitch) * MathF.Cos(yaw), MathF.Cos(pitch) * MathF.Sin(yaw), MathF.Sin(pitch));
        var limit = 2f * MathF.Sqrt(0.05f) * MathF.Tan(Math.Clamp(pov.FOV, 20f, 140f) * 0.5f * deg);

        MForensicDnaSplatTrail? best = null;
        var bestOff = limit;
        var active = new Dictionary<string, bool>();
        foreach (var t in Trails(dev))
        {
            var at = t.Location;
            if (Vector3.Distance(pc.Pawn.Location, at) >= (t.bRevealed ? FindRange : FindNewRange))
            {
                continue;
            }
            var to = at - pov.Location;
            var ahead = Vector3.Dot(to, forward);
            if (ahead <= 1f)
            {
                continue;
            }
            var off = (to - forward * ahead).Length() / ahead;
            if (off >= bestOff || !Active(dev, t, active) || !inv.CanSeeItemTest(pc.Pawn, t, pov.Location, at, true, true))
            {
                continue;
            }
            bestOff = off;
            best = t;
        }
        if (best == null)
        {
            return;
        }
        var name = best.EvidenceName.ToString() ?? "";
        if (!best.bRevealed)
        {
            best.SetMovieScanned(); // stored by the game for every player
            dev.AddScannedItemToMap(new FString(name), best.Location);
            Log($"P{i + 1} found a mark of trail '{name}' ({best.Name}); it counts for every player");
        }
        else if (s_following[i] != name)
        {
            Log($"P{i + 1} is following trail '{name}'");
        }
        s_following[i] = name;
        // The "trail" note on the HUD. Only on a HUD that already has the alert piece: building one for P2-P4 the game's way
        // is not known to be safe. The game shows it for Batman only.
        if (pc.HudMovieNew?.AlertsMovie != null)
        {
            pc.SetCurrentEvidenceTrail(GameObject.GetLocalised(best.LocalizedName));
        }
    }
}
