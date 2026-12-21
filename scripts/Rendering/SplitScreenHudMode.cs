using BmSDK;

namespace Etkramer.SplitScreen.Rendering;

// Play modes (user 2026-12-12): two players is CO-OP, three or more is MULTIPLAYER.
// - Co-op: the mod's HUD changes apply (placements from hud_layout.txt, moved health bar and gadget wheel, P2's boss bar
//   copy, always-on health bars, XP copies, P2's gadget strip, hidden location banner).
// - Multiplayer: the screen is four 16:9 panes and every HUD piece stays where the game puts it; every player (P2-P4) gets
//   their own HUD (SplitScreenHUD), fitted into their pane.
// - One player: nothing is changed.
// When the mode leaves co-op, the scripts that moved clips put them back where the game had them: Restoring is true for
// 8 s after that, and they write each clip's original place back. Logged as "HudMode:".
[Script]
public sealed class SplitScreenHudMode : Script
{
    private static int s_last = -1;
    private static long s_restoreUntil;

    private static int Count()
    {
        try
        {
            return Game.GetEngine().GamePlayers.Count;
        }
        catch
        {
            return 0;
        }
    }

    // Exactly two players: co-op, the mod's HUD changes apply.
    public static bool CoOp => Count() == 2;

    // Three or more players: multiplayer, the game's own HUD layout in every pane.
    public static bool Multiplayer => Count() >= 3;

    // Four players (2026-12-17, user: start the 4-player HUD): the game's 2x2 split; its own HUD layout
    // (hud_layout_4player.txt), separate from the finished 3-player one.
    public static bool FourPlayer => Count() >= 4;

    public static string Name(int players) => players >= 3 ? "multiplayer" : players == 2 ? "co-op" : "single player";

    // Just left co-op: put moved HUD clips back where the game had them.
    public static bool Restoring => Environment.TickCount64 < s_restoreUntil;

    public override void OnTick()
    {
        var n = Count();
        if (n != s_last)
        {
            if (s_last == 2)
            {
                s_restoreUntil = Environment.TickCount64 + 8000;
            }
            if (s_last >= 0)
            {
                ModLog.Write($"HudMode: {s_last} -> {n} players: {Name(n)}{(n == 2 ? " (co-op HUD changes on)" : s_last == 2 ? " (HUD back to the game's own layout)" : "")}");
            }
            s_last = n;
        }
        base.OnTick();
    }
}