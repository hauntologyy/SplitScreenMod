// P2's camera follows P1's level cameras (2026-12-11, user: on Firefly's level P2's camera doesn't adjust with P1's).
// Camera log from the Firefly fight:
//   - The fight camera is a named camera P1's controller is switched to (OverrideAllCamera: FireFlyCam, FireFlyCam2,
//     HarpoonPull); P2's stayed None, so P2 kept the normal combat camera. Every 0.25 s each other player's
//     OverrideAllCamera / OverrideWalkCamera is set to P1's; when P1's goes back to None, the ones copied go back too.
//   - The level's scripted look-ats (the "zoom" onto the grapple points: RSeqAct_CameraLookAt, look at an emitter, forced,
//     with zoom) are given to P1 only. Each one is run again for every other player, right after P1's.
// Option camera_follow_p1 (default true). Cutscene cameras are left alone (they are already shared).
// Also: tracking cameras use every player's position (camera_tracking_all_players), and Firefly's attack camera is shown
// on every player's view (camera_firefly_attack_for_all); see below.
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

[Script]
public sealed class SplitScreenCameraMirror : Script
{
    private static int s_logs;
    private static long s_next;
    private static readonly bool[] s_copiedAll = new bool[4];
    private static readonly bool[] s_copiedWalk = new bool[4];
    private static bool s_replaying;

    private static void Log(string s)
    {
        if (s_logs++ < ModLog.Cap(200))
        {
            ModLog.Write("CamFollow: " + s);
        }
    }

    private static bool On
    {
        get
        {
            try
            {
                return !SplitScreen.Instance.Options.TryGetValue("camera_follow_p1", out var v) || Convert.ToBoolean(v);
            }
            catch
            {
                return true;
            }
        }
    }

    private static RPlayerController? Pc(int i)
    {
        var e = Game.GetEngine();
        var pc = i >= 0 && i < e.GamePlayers.Count ? e.GamePlayers[i]?.Actor as RPlayerController : null;
        return pc != null && pc.IsValid ? pc : null;
    }

    private static bool IsNone(FName n)
    {
        var s = n.ToString();
        return string.IsNullOrEmpty(s) || s == "None";
    }

    public override void OnTick()
    {
        TrackingTick();
        var now = Environment.TickCount64;
        if (now < s_next)
        {
            return;
        }
        s_next = now + 250;
        if (!On || Pc(0) is not { } p1)
        {
            return;
        }
        for (var i = 1; i < 4; i++)
        {
            if (Pc(i) is not { } pc)
            {
                continue;
            }
            try
            {
                Copy(p1, pc, i, all: true);
                Copy(p1, pc, i, all: false);
            }
            catch (Exception e)
            {
                Log($"copying P1's camera to P{i + 1} failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private static void Copy(RPlayerController p1, RPlayerController pc, int i, bool all)
    {
        var want = all ? p1.OverrideAllCamera : p1.OverrideWalkCamera;
        var have = all ? pc.OverrideAllCamera : pc.OverrideWalkCamera;
        var copied = all ? s_copiedAll : s_copiedWalk;
        var what = all ? "override camera" : "walk camera";
        if (want.ToString() == have.ToString())
        {
            return;
        }
        if (IsNone(want))
        {
            if (!copied[i])
            {
                return; // P2's own camera, not one copied from P1
            }
            copied[i] = false;
        }
        else
        {
            copied[i] = true;
        }
        if (all)
        {
            pc.OverrideAllCamera = want;
        }
        else
        {
            pc.OverrideWalkCamera = want;
        }
        var now = all ? pc.OverrideAllCamera : pc.OverrideWalkCamera;
        Log($"P{i + 1} {what} {have} -> {want} (like P1){(now.ToString() == want.ToString() ? "" : $", but it reads {now}")}");
    }

    // The level's scripted look-at (also logged here, since this script owns the hook).
    [Redirect(typeof(RSeqAct_CameraLookAt), nameof(RSeqAct_CameraLookAt.Activated))]
    private static void SeqLookAt(RSeqAct_CameraLookAt self)
    {
        var target = self.Player;
        if (!s_replaying)
        {
            Log($"level script {self.Name}: camera look-at {(self.LookAt as GameObject)?.Name.ToString() ?? "none"} for {(target as GameObject)?.Name.ToString() ?? "none"}, {self.Duration:0.0} s, zoom {self.bForceZoom}, cinematic {self.bForceCinematicMode}");
        }
        self.Activated();
        if (s_replaying || !On || Pc(0) is not { } p1)
        {
            return;
        }
        if (!ReferenceEquals(target, p1))
        {
            return;
        }
        for (var i = 1; i < 4; i++)
        {
            if (Pc(i) is not { } pc || pc.bCinematicMode)
            {
                continue;
            }
            s_replaying = true;
            try
            {
                self.Player = pc;
                self.Activated();
                Log($"level script {self.Name}: look-at run again for P{i + 1}");
            }
            catch (Exception e)
            {
                Log($"level script {self.Name}: running it for P{i + 1} failed: {e.GetType().Name}: {e.Message}");
            }
            finally
            {
                self.Player = target;
                s_replaying = false;
            }
        }
    }

    // ---- Tracking cameras (the level's forced perspectives). 2026-12-11 log: on Firefly's level three of them ran
    // (RSeqAct_SetTrackingCamera_4, _1, _0: a camera moved along a path by how far the player is along it), all with
    // "use all players' positions" off, so the path follows P1 alone and P2's view often has neither character in it.
    // With camera_tracking_all_players (default true, 2+ players) that switch is turned on before the camera starts.
    [Redirect(typeof(RSeqAct_SetTrackingCamera), nameof(RSeqAct_SetTrackingCamera.Activated))]
    private static void TrackingOn(RSeqAct_SetTrackingCamera self)
    {
        var all = self.bUseAllPlayerPositions;
        if (!all && Game.GetEngine().GamePlayers.Count > 1 && Opt("camera_tracking_all_players"))
        {
            self.bUseAllPlayerPositions = true;
        }
        Log($"level script {self.Name}: tracking camera on ({self.NumPathPoints} path points); all players' positions {all} -> {self.bUseAllPlayerPositions}");
        self.Activated();
        // One wide view while it runs (camera_tracking_single_view, default true, 2-4 players): the tracking camera is set
        // on P1's view and frames every player, so P1's view is shown full screen until it ends.
        var players = Game.GetEngine().GamePlayers.Count;
        if (players >= 2 && players <= 4 && Opt("camera_tracking_single_view"))
        {
            s_tracking.Add(self.Ptr);
            s_trackingEndAt = 0;
            s_trackingSince = Environment.TickCount64;
            Etkramer.SplitScreen.SplitScreen.SetSharedView(true, $"tracking camera {self.Name}");
        }
    }

    [Redirect(typeof(RSeqAct_SetTrackingCamera), nameof(RSeqAct_SetTrackingCamera.Deactivated))]
    private static void TrackingOff(RSeqAct_SetTrackingCamera self)
    {
        Log($"level script {self.Name}: tracking camera off (for {(self.RPC as GameObject)?.Name.ToString() ?? "none"})");
        self.Deactivated();
        if (s_tracking.Remove(self.Ptr) && s_tracking.Count == 0)
        {
            s_trackingEndAt = Environment.TickCount64 + 400; // back to split a moment later, unless another one starts
        }
    }

    // ---- Firefly's attack/stun camera (MFireFlyStunCam): a camera actor the game puts on P1's view for about 2.5 s when
    // Firefly attacks or is stunned. While it runs, every other player's camera is put on the same camera actor too, and
    // back on their own character when it ends.
    private static readonly bool[] s_onStunCam = new bool[4];

    [Redirect(typeof(MFireFlyStunCam), nameof(MFireFlyStunCam.StartCam))]
    private static void StunCamStart(MFireFlyStunCam self, Actor target, MFireFlyStunCam.FSpecialCamConfig cfg)
    {
        self.StartCam(target, cfg);
        Log($"Firefly's attack camera {self.Name} starts on {(self.RPC as GameObject)?.Name.ToString() ?? "none"}'s view");
        if (!On || !Opt("camera_firefly_attack_for_all"))
        {
            return;
        }
        for (var i = 1; i < 4; i++)
        {
            if (Pc(i) is not { } pc || ReferenceEquals(pc, self.RPC) || pc.bCinematicMode || pc.PlayerCamera is not R3rdPersonCamera cam)
            {
                continue;
            }
            try
            {
                cam.SetCameraTarget(self);
                s_onStunCam[i] = true;
                Log($"P{i + 1}'s camera put on Firefly's attack camera too");
            }
            catch (Exception e)
            {
                Log($"P{i + 1}: attack camera failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    [Redirect(typeof(MFireFlyStunCam), nameof(MFireFlyStunCam.EndCam))]
    private static void StunCamEnd(MFireFlyStunCam self)
    {
        self.EndCam();
        for (var i = 1; i < 4; i++)
        {
            if (!s_onStunCam[i])
            {
                continue;
            }
            s_onStunCam[i] = false;
            try
            {
                if (Pc(i)?.PlayerCamera is R3rdPersonCamera cam)
                {
                    cam.RevertCameraTarget(0.3f, false, false);
                    Log($"P{i + 1}'s camera back on its character after Firefly's attack camera");
                }
            }
            catch (Exception e)
            {
                Log($"P{i + 1}: leaving the attack camera failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private static readonly HashSet<IntPtr> s_tracking = new();
    private static long s_trackingEndAt;
    private static long s_trackingSince;
    private static long s_notCinematicSince;

    // Called every tick: ends the shared view 0.4 s after the last tracking camera stops, or if P1's view has left the
    // tracking camera for over 1 s without the script saying so (a map change, a cutscene that ended it).
    private static void TrackingTick()
    {
        if (!Etkramer.SplitScreen.SplitScreen.SharedView || Etkramer.SplitScreen.SplitScreen.InFrontend)
        {
            return;
        }
        var now = Environment.TickCount64;
        if (s_trackingEndAt > 0 && now >= s_trackingEndAt)
        {
            s_trackingEndAt = 0;
            Etkramer.SplitScreen.SplitScreen.SetSharedView(false, "tracking camera ended");
            return;
        }
        try
        {
            var target = Pc(0)?.PlayerCamera?.ViewTarget.Target;
            var onTracking = target is RCinematicCameraActor;
            if (onTracking || now - s_trackingSince < 1500)
            {
                s_notCinematicSince = 0;
                return;
            }
            if (s_notCinematicSince == 0)
            {
                s_notCinematicSince = now;
            }
            else if (now - s_notCinematicSince > 1000)
            {
                s_notCinematicSince = 0;
                s_tracking.Clear();
                Etkramer.SplitScreen.SplitScreen.SetSharedView(false, $"P1's view left the tracking camera (now on {(target as GameObject)?.Name.ToString() ?? "none"})");
            }
        }
        catch
        {
            // checked again next tick
        }
    }

    private static bool Opt(string name)
    {
        try
        {
            return !SplitScreen.Instance.Options.TryGetValue(name, out var v) || Convert.ToBoolean(v);
        }
        catch
        {
            return true;
        }
    }
}