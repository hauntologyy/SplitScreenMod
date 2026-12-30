using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// A door that changes worlds plays its door animation through each player's in-game cinematic camera
// (RPlayerController.CinematicCamera). Afterwards only P1's view goes back to their pawn; P2's stays on the finished
// camera (bActive false), so P2's pane is stuck on the door shot. Found in Arkham Asylum 2026-12-09:
// CinematicCamera.Finished() doesn't fix it, SetViewTarget(pawn) does. So: a player 2+ whose view is still on a
// finished cinematic camera for a second, outside cinematic mode, gets their view put back on their pawn.
[Script]
public sealed class SplitScreenDoorCamera : Script
{
    private static readonly Dictionary<int, long> s_stuckSince = [];

    public override void OnTick()
    {
        base.OnTick();
        try
        {
            var engine = Game.GetEngine();
            var now = Environment.TickCount64;
            for (var i = 1; i < engine.GamePlayers.Count; i++)
            {
                var pc = engine.GamePlayers[i]?.Actor as RPlayerController;
                var cc = pc?.CinematicCamera;
                var stuck =
                    pc?.Pawn != null
                    && cc != null
                    && !cc.bActive
                    && !pc.bCinematicMode
                    && ReferenceEquals(pc.PlayerCamera?.ViewTarget.Target, cc);
                if (!stuck)
                {
                    s_stuckSince.Remove(i);
                    continue;
                }
                if (!s_stuckSince.TryGetValue(i, out var since))
                {
                    s_stuckSince[i] = now;
                    continue;
                }
                if (now - since >= 1000)
                {
                    s_stuckSince.Remove(i);
                    pc!.SetViewTarget(pc.Pawn);
                    ModLog.Write($"Doors: P{i + 1}'s view was left on finished {cc!.Name} ({cc.AnimSequence}); put back on their pawn");
                }
            }
        }
        catch (Exception e)
        {
            ModLog.Write($"Doors: camera check failed: {e.GetType().Name}: {e.Message}");
        }
    }
}
