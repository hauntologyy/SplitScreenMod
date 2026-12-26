using System.Linq;
using BmSDK;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.Characters;

// 2026-12-26: taking a player out (the menu's player count going down, the O key) closed the game: destroying the player's
// controller "kills" the pawn it still holds, and that (PlayerController.PawnDied) crashes natively. So the pawn is taken off
// the controller and destroyed first; then there is nothing left to kill.
internal static class PlayerRemoval
{
    // Removes the last player, never P1. False if nothing was removed.
    internal static bool RemoveLast()
    {
        var players = Game.GetEngine().GamePlayers;
        if (players.Count < 2 || players[players.Count - 1] is not LocalPlayer last)
        {
            return false;
        }
        var number = players.Count;
        var pc = last.Actor;
        var pawn = pc?.Pawn;
        if (pc != null && pawn != null)
        {
            pc.UnPossess();
            pc.Pawn = null;
            if (pawn.IsValid && !pawn.bDeleteMe)
            {
                pawn.Destroy();
            }
        }
        var ok = Game.GetGameViewportClient().RemovePlayer(last);
        ModLog.Write($"PlayerRemoval: P{number} {(ok ? "removed" : "could not be removed")}; players now {Game.GetEngine().GamePlayers.Count}");
        return ok;
    }
}
