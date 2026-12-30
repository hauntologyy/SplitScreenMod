using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// F5 in game: save now, using the game's own autosave (RGameRI.AutoSaveAtNearestStartPoint), for debugging. Ported from the
// Arkham City mod. The save is placed at the nearest spawn point, so loading it puts you there rather than exactly where you
// stood. Refused in the menus, during cutscenes and while a save is already being written. Logged as "QuickSave:".
[Script]
public sealed class QuickSave : Script
{
    private const Keys SaveKey = Keys.F5;
    private static long s_lastSave;

    public override void OnKeyDown(Keys key)
    {
        if (key == SaveKey)
        {
            TrySave();
        }
        base.OnKeyDown(key);
    }

    private static void TrySave()
    {
        try
        {
            var gameInfo = Game.GetGameInfo();
            if (gameInfo == null || gameInfo.IsFrontend())
            {
                return; // menus: nothing to save
            }

            var now = Environment.TickCount64;
            if (now - s_lastSave < 5000)
            {
                ModLog.Write("QuickSave: ignored (pressed again within 5 s)");
                return;
            }

            if (gameInfo is RGameInfo rgi && rgi.GetIsSaveInProgress())
            {
                ModLog.Write("QuickSave: refused, a save is already in progress");
                return;
            }

            var engine = Game.GetEngine();
            for (var i = 0; i < engine.GamePlayers.Count && i < 4; i++)
            {
                if (engine.GamePlayers[i]?.Actor is PlayerController pc && pc.bCinematicMode)
                {
                    ModLog.Write("QuickSave: refused during a cutscene");
                    return;
                }
            }

            var gri = Game.GetGameRI();
            if (gri == null)
            {
                ModLog.Write("QuickSave: refused, no game state (RGameRI) found");
                return;
            }

            s_lastSave = now;
            gri.AutoSaveAtNearestStartPoint();
            ModLog.Write("QuickSave: autosave at nearest start point requested");
        }
        catch (Exception e)
        {
            ModLog.Write($"QuickSave: failed: {e.GetType().Name}: {e.Message}");
        }
    }
}
