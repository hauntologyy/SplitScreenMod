// 2026-12-15 (user: "remove the splitscreen cam for those specific cutscenes that call both cameras to look at the same
// thing similar to what was done with tracking cam"): the level's cutscenes put every player on the same camera actor
// (RCinematicCameraActor), so the split showed the same picture twice. While every player looks through the same one, P1's
// view is shown full screen; the split comes back when they no longer do.
// In-game shots (RInGameCinematicCam: doors, interrogations) belong to one player each and keep the split.
// Option cutscene_single_view (default true). Logged as "CutsceneView: ...".
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

[Script]
public sealed class SplitScreenCutsceneView : Script
{
    // A cut to another camera can reach the players a frame apart; the split only comes back after this long.
    private const int EndDelayMs = 150;
    private static long s_notSharedSince;
    private static bool s_failed;

    private static bool On
    {
        get
        {
            try
            {
                return !SplitScreen.Instance.Options.TryGetValue("cutscene_single_view", out var v) || Convert.ToBoolean(v);
            }
            catch
            {
                return true;
            }
        }
    }

    // The cutscene camera every player is looking through, or null.
    private static RCinematicCameraActor? SharedCamera()
    {
        var players = Game.GetEngine().GamePlayers;
        if (players.Count < 2)
        {
            return null;
        }
        RCinematicCameraActor? shared = null;
        for (var i = 0; i < players.Count; i++)
        {
            if (players[i]?.Actor is not PlayerController pc || !pc.IsValid || pc.PlayerCamera is not { } cam || !cam.IsValid
                || cam.ViewTarget.Target is not RCinematicCameraActor target || !target.IsValid)
            {
                return null;
            }
            if (shared != null && shared.Ptr != target.Ptr)
            {
                return null;
            }
            shared = target;
        }
        return shared;
    }

    public override void OnTick()
    {
        // SplitScreenCutsceneIsolation has the full-screen view on for P1's cutscene and ends it itself.
        if (SplitScreenCutsceneIsolation.Active)
        {
            s_notSharedSince = 0;
            return;
        }
        RCinematicCameraActor? camera = null;
        try
        {
            if (!SplitScreen.InFrontend && On)
            {
                camera = SharedCamera();
            }
        }
        catch (Exception e)
        {
            if (!s_failed)
            {
                s_failed = true;
                ModLog.Write($"CutsceneView: camera check failed: {e.GetType().Name}: {e.Message}");
            }
        }

        if (camera != null)
        {
            s_notSharedSince = 0;
            if (!SplitScreen.CutsceneView)
            {
                SplitScreen.SetCutsceneView(true, $"every player is on {camera.Name}");
            }
            return;
        }
        if (!SplitScreen.CutsceneView)
        {
            return;
        }
        var now = Environment.TickCount64;
        if (s_notSharedSince == 0)
        {
            s_notSharedSince = now;
        }
        if (now - s_notSharedSince >= EndDelayMs)
        {
            s_notSharedSince = 0;
            SplitScreen.SetCutsceneView(false, "players are no longer on one cutscene camera");
        }
    }
}
