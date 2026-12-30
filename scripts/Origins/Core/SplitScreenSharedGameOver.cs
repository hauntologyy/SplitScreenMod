// 2026-12-21 (user: "ensure if p2-4 dies the game over screen is called for every player so that they don't die and wait
// for p1 to finish"): in the game only P1's death ends the fight. RGameInfo.PlayerDied for P1 calls GameOver(2, true): the
// death cameras, then RPlayerController.GameOver(reason) (death screen, "Continue" reloads the checkpoint). A P2-P4 death
// only ran PlayerDied: that player lost their pawn and watched a death camera until P1 finished or died.
//
// Now a real P2-P4 death (health at 0 or below: the death guard in SplitScreenFireflyEnd still refuses scripted kills of
// a player with health left) asks for the same game over P1's death gets, for everyone. It is called on the next tick,
// outside the game's death code, once per death, and not while a game over is already on its way.
// Option shared_game_over (default true).
using BmSDK;
using BmSDK.BmGame;

namespace Etkramer.SplitScreen.World;

[Script]
public sealed class SplitScreenSharedGameOver : Script
{
    private static int s_pendingPlayer = -1;
    private static string s_pendingCause = "";
    private static long s_quietUntil;

    private static bool Opt(string name, bool def = true)
    {
        try
        {
            return SplitScreen.Instance.Options.TryGetValue(name, out var v) ? Convert.ToBoolean(v) : def;
        }
        catch
        {
            return def;
        }
    }

    // Called by the death guard after a P2-P4 pawn really died (index 1-3).
    internal static void PlayerDied(int i, string cause)
    {
        if (i <= 0 || !Opt("shared_game_over") || Environment.TickCount64 < s_quietUntil)
        {
            return;
        }
        // 2026-12-24: a player leaving (co-op menu, a level change through the main menu, debug remove) is a DmgType_Suicided
        // death of their pawn as the controller is destroyed. That is not a death: a game over then, mid-transition, closed the game.
        if (cause.Contains("Suicided", StringComparison.OrdinalIgnoreCase))
        {
            ModLog.Write($"SharedGameOver: P{i + 1} left the game ({cause}): no game over");
            return;
        }
        s_pendingPlayer = i;
        s_pendingCause = cause;
    }

    public override void OnTick()
    {
        if (s_pendingPlayer < 0)
        {
            return;
        }
        var i = s_pendingPlayer;
        s_pendingPlayer = -1;
        try
        {
            if (Game.GetGameInfo() is not RGameInfo gi || gi.IsFrontend())
            {
                return;
            }
            var engine = Game.GetEngine();
            // the player is gone by now (removed rather than killed): nothing to end
            if (i >= engine.GamePlayers.Count)
            {
                ModLog.Write($"SharedGameOver: P{i + 1} is no longer in the game ({s_pendingCause}): no game over");
                return;
            }
            var p1 = engine.GamePlayers.Count > 0 ? engine.GamePlayers[0]?.Actor : null;
            // P1 already dead: the game's own game over is on its way
            if (p1?.Pawn is not { } p1Pawn || !p1Pawn.IsValid || p1Pawn.Health <= 0)
            {
                ModLog.Write($"SharedGameOver: P{i + 1} died ({s_pendingCause}); P1 is already down, the game's own game over follows");
                return;
            }
            s_quietUntil = Environment.TickCount64 + 15000; // the reload re-creates every player; one game over per death
            ModLog.Write($"SharedGameOver: P{i + 1} died ({s_pendingCause}): game over for every player, as when P1 dies (GameOver 2 s)");
            gi.GameOver(2f, true);
        }
        catch (Exception e)
        {
            ModLog.Write($"SharedGameOver: failed: {e.GetType().Name}: {e.Message}");
        }
    }
}
