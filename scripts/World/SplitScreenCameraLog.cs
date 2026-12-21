// Camera log (dev aid, 2026-12-11). User: on Firefly's level P2's camera doesn't follow P1's forced and combat cameras,
// and the level's forced cameras often frame neither character. Before changing anything this logs, per player ("Cam:"):
//   - each player's camera state every 0.5 s when it changes: what it looks at (view target), combat camera, look-at,
//     locked, FOV override, zoom, cinematic mode;
//   - the camera calls the game makes on a player's camera (look at an actor or a point, combat camera on/off, zoom,
//     view target changes, lock), and on which player's camera;
//   - the level's camera scripts (Kismet): force combat camera, camera look-at, override walk camera, tracking camera,
//     and camera focus volumes, with the player they were given;
//   - Firefly's own cameras (attack, custom, stun, his stun camera actor), the combat camera being forced or suppressed
//     per player, camera configs switched, multi-target and override cameras;
//   - while Firefly is alive, every 2 s, P1's and P2's cameras side by side (distance and height from their character,
//     pitch, field of view, what they look at), so the fight camera P2 doesn't get shows up as a difference.
// Repeated identical calls are counted, not logged each time. Not for release builds.
using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

[Script]
public sealed class SplitScreenCameraLog : Script
{
    private static int s_logs;
    private static long s_next;
    private static readonly string[] s_state = new string[4];
    private static long s_nextCompare;
    private static readonly Dictionary<string, (string Msg, long At, int Count)> s_last = new();

    private static void Log(string s)
    {
        if (s_logs++ < ModLog.Cap(600))
        {
            ModLog.Write("Cam: " + s);
        }
    }

    // Same call with the same text within 3 s: counted; the count is written when something else comes.
    private static void Call(string key, string msg)
    {
        var now = Environment.TickCount64;
        if (s_last.TryGetValue(key, out var l) && l.Msg == msg && now - l.At < 3000)
        {
            s_last[key] = (msg, now, l.Count + 1);
            return;
        }
        if (s_last.TryGetValue(key, out l) && l.Count > 0)
        {
            Log($"({l.Msg}) repeated {l.Count} more times");
        }
        s_last[key] = (msg, now, 0);
        Log(msg);
    }

    private static PlayerController? Pc(int i)
    {
        var e = Game.GetEngine();
        var pc = i >= 0 && i < e.GamePlayers.Count ? e.GamePlayers[i]?.Actor as PlayerController : null;
        return pc != null && pc.IsValid ? pc : null;
    }

    private static int IndexOfPc(GameObject? o)
    {
        if (o == null)
        {
            return -1;
        }
        for (var i = 0; i < 4; i++)
        {
            if (Pc(i) is { } pc && ReferenceEquals(pc, o))
            {
                return i;
            }
        }
        return -1;
    }

    private static int IndexOfAny(GameObject? o)
    {
        if (o == null)
        {
            return -1;
        }
        for (var i = 0; i < 4; i++)
        {
            if (Pc(i) is { } pc && (ReferenceEquals(pc, o) || ReferenceEquals(pc.Pawn, o)))
            {
                return i;
            }
        }
        return -1;
    }

    private static string Who(Camera? cam)
    {
        try
        {
            var i = IndexOfPc(cam?.PCOwner);
            return i >= 0 ? $"P{i + 1}" : $"camera of {cam?.PCOwner?.Name.ToString() ?? "nobody"}";
        }
        catch
        {
            return "?";
        }
    }

    private static string P(GameObject? o)
    {
        var i = IndexOfAny(o);
        return i >= 0 ? $"P{i + 1}" : o == null ? "none" : o.Name.ToString();
    }

    private static string Name(GameObject? o) => o == null ? "none" : o.Name.ToString();

    // ---------------------------------------------------------------- state per player

    public override void OnTick()
    {
        var now = Environment.TickCount64;
        if (now < s_next)
        {
            return;
        }
        s_next = now + 500;
        if (now >= s_nextCompare)
        {
            s_nextCompare = now + 2000;
            Compare();
        }
        for (var i = 0; i < 4; i++)
        {
            try
            {
                var pc = Pc(i);
                if (pc?.PlayerCamera is not R3rdPersonCamera cam || !cam.IsValid)
                {
                    continue;
                }
                var target = cam.ViewTarget.Target;
                var st = $"looks at {(ReferenceEquals(target, pc.Pawn) ? "own character" : $"{Name(target)} ({target?.GetType().Name ?? "-"})")}" +
                         $", combat cam {cam.bIsCombatCamera}, look-at {cam.LookAtType}, locked {cam.CameraLocked}" +
                         $", FOV override {cam.bOverrideCameraFOV}, zoom {cam.bForceZoom}, cinematic {pc.bCinematicMode}" +
                         (pc is RPlayerController rpc
                             ? $", multi-target {(rpc.MultiTargetCamera is { } mt && mt.IsValid ? mt.bActive.ToString() : "none")}" +
                               $", override walk {rpc.OverrideWalkCamera}, override all {rpc.OverrideAllCamera}" +
                               $", special-move cam {Name(rpc.SpecialMoveCamera as GameObject)}"
                             : "");
                if (st != s_state[i])
                {
                    s_state[i] = st;
                    Log($"P{i + 1} camera: {st} (camera at {cam.Location}, character at {pc.Pawn?.Location})");
                }
            }
            catch (Exception e)
            {
                if (s_state[i] != "failed")
                {
                    s_state[i] = "failed";
                    Log($"P{i + 1} camera: reading failed: {e.GetType().Name}: {e.Message}");
                }
            }
        }
    }

    private static void Compare()
    {
        MPawnVillainFirefly? ff = null;
        try
        {
            foreach (var f in Game.FindObjects<MPawnVillainFirefly>())
            {
                if (f != null && f.IsValid && !f.ToString().Contains("Default__") && f.Health > 0)
                {
                    ff = f;
                    break;
                }
            }
        }
        catch
        {
            return;
        }
        if (ff == null || Pc(1) == null)
        {
            return;
        }
        var s = $"Firefly fight cameras (Firefly at {ff.Location}, hp {ff.Health}, his player {P(ff.PlayerPawn)}):";
        for (var i = 0; i < 4; i++)
        {
            try
            {
                var pc = Pc(i);
                if (pc?.PlayerCamera is not R3rdPersonCamera cam || pc.Pawn is not { } pawn)
                {
                    continue;
                }
                var off = cam.Location - pawn.Location;
                var flat = MathF.Sqrt(off.X * off.X + off.Y * off.Y);
                var target = cam.ViewTarget.Target;
                s += $" | P{i + 1}: {flat / 100f:0.0} m back, {off.Z / 100f:0.0} m up, pitch {cam.Rotation.Pitch:0}, FOV {cam.CameraCache.POV.FOV:0}" +
                     $", sees Firefly {(Vector3.Distance(cam.Location, ff.Location) / 100f):0} m away, looks at {(ReferenceEquals(target, pawn) ? "own character" : Name(target))}" +
                     $", combat cam {cam.bIsCombatCamera}, look-at {cam.LookAtType}";
            }
            catch (Exception e)
            {
                s += $" | P{i + 1}: {e.GetType().Name}";
            }
        }
        Log(s);
    }

    // ---------------------------------------------------------------- calls on a player's camera

    [Redirect(typeof(R3rdPersonCamera), nameof(R3rdPersonCamera.SetFreeCameraConfig))]
    private static void SetConfig(R3rdPersonCamera self, R3rdPersonCamera.FFreeCameraConfig cfg)
    {
        var c = cfg.ToString() ?? "";
        Call($"SetConfig{Who(self)}", $"{Who(self)} camera config set: {(c.Length > 200 ? c.Substring(0, 200) + "..." : c)}");
        self.SetFreeCameraConfig(cfg);
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.ForceCombatCamera))]
    private static void PcForceCombat(RPlayerController self)
    {
        Call($"PcForceCombat{P(self)}", $"{P(self)} combat camera forced");
        self.ForceCombatCamera();
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.SuppressCombatCamera))]
    private static void PcSuppressCombat(RPlayerController self)
    {
        Call($"PcSuppressCombat{P(self)}", $"{P(self)} combat camera suppressed");
        self.SuppressCombatCamera();
    }

    // MFireFlyStunCam.StartCam/EndCam are hooked (and logged) in SplitScreenCameraMirror.
}
