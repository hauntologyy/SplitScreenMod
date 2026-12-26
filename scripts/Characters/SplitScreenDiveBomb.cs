// 2026-12-24 (user: "add a can dive bomb flag for robin in this mod similar to what's been done for Arkham City", then
// "for any characters who can glide because I don't want to interfere with the Robin mod"): in Origins each character's
// movement abilities sit in its player config (RPawnPlayerCombat.PlayerConfig.SpecialMovementFlags). Robin from the
// RobinMod DLC has bCanCapeGlide on but bCanDiveBoost off, so he glides but cannot dive bomb.
//
// Every 2 s, for every player (P1-P4) whose character can cape glide, dive bomb is switched on if it is off. Characters
// that cannot glide are never touched. Only the loaded config in memory is changed: no file of this mod, the game or the
// RobinMod DLC is edited, nothing is saved, and the game reloads its own values on the next map load (where this runs
// again). Active only with 2+ players, so single player stays as the game (and the Robin mod) set it up.
// Option glide_dive_bomb (default true).
//
// 2026-12-24 (user: "also enable grapple accelerator for anyone who can glide"): the grapnel boost (bCanGrappleBoost, same
// flags) is switched on the same way. Unlike City it is not held back until Batman earns it: every gliding character has it.
using BmSDK;
using BmSDK.BmGame;

namespace Etkramer.SplitScreen.Characters;

[Script]
public sealed class SplitScreenDiveBomb : Script
{
    private static long s_next;
    private static int s_logs;
    private static bool s_failed;

    private static bool Enabled
    {
        get
        {
            try
            {
                return !SplitScreen.Instance.Options.TryGetValue("glide_dive_bomb", out var v) || Convert.ToBoolean(v);
            }
            catch
            {
                return true;
            }
        }
    }

    public override void OnTick()
    {
        base.OnTick();

        var now = Environment.TickCount64;
        if (s_failed || now < s_next)
        {
            return;
        }
        s_next = now + 2000;

        try
        {
            var players = Game.GetEngine().GamePlayers;
            var info = Game.GetGameInfo();
            if (players.Count < 2 || info == null || info.IsFrontend() || !Enabled)
            {
                return;
            }

            for (var i = 0; i < players.Count && i < 4; i++)
            {
                if (players[i]?.Actor?.Pawn is not RPawnPlayerCombat pawn || !pawn.IsValid)
                {
                    continue;
                }
                var cfg = pawn.PlayerConfig;
                if (cfg == null || !cfg.IsValid)
                {
                    continue;
                }

                ref var moves = ref cfg.SpecialMovementFlags;
                if (!moves.bCanCapeGlide || (moves.bCanDiveBoost && moves.bCanGrappleBoost))
                {
                    continue;
                }

                var before = $"dive {moves.bCanDiveBoost}, grapnel boost {moves.bCanGrappleBoost}";
                moves.bCanDiveBoost = true;
                moves.bCanGrappleBoost = true; // 2026-12-24 (user: "also enable grapple accelerator for anyone who can glide")
                if (s_logs++ < 40)
                {
                    ModLog.Write($"DiveBomb: P{i + 1} {pawn.GetType().Name} can glide: {before} -> dive {cfg.SpecialMovementFlags.bCanDiveBoost}, grapnel boost {cfg.SpecialMovementFlags.bCanGrappleBoost} (config {cfg.Name})");
                }
            }
        }
        catch (Exception e)
        {
            s_failed = true;
            ModLog.Write($"DiveBomb disabled after error: {e.GetType().Name}: {e.Message}");
        }
    }
}
