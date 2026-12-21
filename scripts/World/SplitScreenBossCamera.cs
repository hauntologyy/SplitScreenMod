using BmSDK;
using BmSDK.BmScript;

namespace Etkramer.SplitScreen.World;

// Deathstroke's fight steers P1's camera on its own (MBMBehaviour_DeathStroke.UpdateCamera: the "side cam" that swings the
// view left and right to keep Deathstroke in frame, and constant look-at). It only ever drives P1's camera, and in a split
// screen it makes P1's half hard to read; P2 already plays the fight with the normal camera. With boss_side_camera = false
// (default) and 2+ players, the behaviour's camera steering is skipped, so P1 also keeps the normal camera. His move
// cameras (counters, beatdown) are a different thing and still play. Single player is untouched.
[Script]
public sealed class SplitScreenBossCamera : Script
{
    private static bool s_logged;

    private static bool Block()
    {
        try
        {
            if (Game.GetEngine().GamePlayers.Count < 2)
            {
                return false;
            }
            return !(SplitScreen.Instance.Options.TryGetValue("boss_side_camera", out var v) && Convert.ToBoolean(v));
        }
        catch
        {
            return false;
        }
    }

    private static void Note(MBMBehaviour_DeathStroke self, string what)
    {
        s_activeUntil = Environment.TickCount64 + 3000;
        if (!s_logged)
        {
            s_logged = true;
            ModLog.Write($"BossCamera: Deathstroke's fight camera ({what}) skipped for split screen; P1 keeps the normal camera (boss_side_camera = false)");
        }
        try
        {
            self.bForceSideCam = false;
            self.bConstantCamLook = false;
            self.bConstantCamLookYaw = false;
        }
        catch
        {
            // optional
        }
    }

    public override void OnEnterGame()
    {
        base.OnEnterGame();
        s_logged = false;
        s_activeUntil = 0;
        Array.Clear(s_sideLogs);
    }

    // With the behaviour's camera code skipped, nothing turns P1's camera's side-camera mode off again, and that mode is
    // what kept P1 framed on the left of their pane (2026-12-10: the centring worked for P2, not P1). So while Deathstroke's
    // camera is being skipped (and 3 s after), any player's camera found in side-camera mode is put back to the normal one,
    // which the centring fix (NativeCenter) already centres.
    // 2026-12-10: P1 still stood on the left of their pane in the Deathstroke fight with no side-camera mode logged, while
    // P2 was centred. So the camera's live state is logged whenever it changes (combat camera, side camera, which side,
    // the current sit offsets), and a sideways (Y) sit offset the fight leaves on a camera is zeroed, as the centring fix
    // (NativeCenter) does for the normal states. Option boss_camera_center = true.
    private static readonly string[] s_lastCamState = new string[4];
    private static int s_camLogs;

    private static void CenterOffsets(BmSDK.BmGame.R3rdPersonCamera cam, int i)
    {
        var min = cam.StateFreeCameraSitOffsetMin;
        var max = cam.StateFreeCameraSitOffsetMax;
        var state = $"combat={cam.bIsCombatCamera} side={cam.bIsInSideCamera} right={cam.CamIsOnRightSide} sitMin={min} sitMax={max} pull={cam.StateFreeCameraPullOffset}";
        if (state != s_lastCamState[i] && s_camLogs++ < ModLog.Cap(60))
        {
            s_lastCamState[i] = state;
            ModLog.Write($"BossCamera: P{i + 1} camera {state}");
        }
        var changed = false;
        if (CenterOn() && (min.Y != 0f || max.Y != 0f))
        {
            min.Y = 0f;
            max.Y = 0f;
            changed = true;
        }
        // 2026-12-10: P2 was zoomed out further than P1 in the Deathstroke fight. The log showed P1's combat camera at
        // sitMin X -175 / sitMax X -300 while P2 had -300 for both. So the near end is pulled back to the far one, for
        // every player, while the fight camera is being skipped. Option boss_camera_zoom_out = true.
        if (ZoomOutOn() && min.X > max.X)
        {
            min.X = max.X;
            changed = true;
        }
        if (changed)
        {
            cam.StateFreeCameraSitOffsetMin = min;
            cam.StateFreeCameraSitOffsetMax = max;
        }
    }

    private static bool ZoomOutOn()
    {
        try
        {
            return !SplitScreen.Instance.Options.TryGetValue("boss_camera_zoom_out", out var v) || Convert.ToBoolean(v);
        }
        catch
        {
            return true;
        }
    }

    private static bool CenterOn()
    {
        try
        {
            return !SplitScreen.Instance.Options.TryGetValue("boss_camera_center", out var v) || Convert.ToBoolean(v);
        }
        catch
        {
            return true;
        }
    }

    private static long s_activeUntil;
    private static readonly int[] s_sideLogs = new int[4];

    public override void OnTick()
    {
        base.OnTick();
        if (Environment.TickCount64 > s_activeUntil)
        {
            return;
        }
        try
        {
            var e = Game.GetEngine();
            for (var i = 0; i < e.GamePlayers.Count && i < 4; i++)
            {
                if (e.GamePlayers[i]?.Actor?.PlayerCamera is not BmSDK.BmGame.R3rdPersonCamera cam || !cam.IsValid)
                {
                    continue;
                }
                CenterOffsets(cam, i);
                if (!cam.bIsInSideCamera)
                {
                    continue;
                }
                var right = cam.CamIsOnRightSide;
                cam.bIsInSideCamera = false;
                cam.bSideCamInCollision = false;
                if (s_sideLogs[i]++ < 5)
                {
                    ModLog.Write($"BossCamera: P{i + 1}'s camera was in Deathstroke's side-camera mode (on the {(right ? "right" : "left")}); put back to the normal centred camera");
                }
            }
        }
        catch (Exception ex)
        {
            if (s_sideLogs[3]++ < 3)
            {
                ModLog.Write($"BossCamera: side-camera reset failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    [Redirect(typeof(MBMBehaviour_DeathStroke), nameof(MBMBehaviour_DeathStroke.UpdateCamera), IncludeOverrides = true)]
    private static void UpdateCamera(MBMBehaviour_DeathStroke self, float dt)
    {
        if (Block())
        {
            Note(self, "UpdateCamera");
            return;
        }
        self.UpdateCamera(dt);
    }

    [Redirect(typeof(MBMBehaviour_DeathStroke), nameof(MBMBehaviour_DeathStroke.TryEnableSideCam), IncludeOverrides = true)]
    private static bool TryEnableSideCam(MBMBehaviour_DeathStroke self)
    {
        if (Block())
        {
            Note(self, "side cam");
            return false;
        }
        return self.TryEnableSideCam();
    }
}
