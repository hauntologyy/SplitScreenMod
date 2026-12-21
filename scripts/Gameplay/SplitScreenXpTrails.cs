using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.Gameplay;

// XP trails (2026-12-17; user: "can you look at the xp trails"). The flying trail after a knockout (dollar bills when
// P1 is Deathstroke, the XP flock otherwise) is an RXPSequence crowd. Bytecode read in game:
// MExperienceSystem.SpawnXPSequence spawns it at mPlayerController.CombatPawn (always P1's pawn), picks its look from
// P1's character (GetXpSequenceClass), and RXPSequence.ActivateXPSequence aims it at WorldInfo.Game.GetPlayerPawn()
// (P1 again), with its attractor on P1's camera. So in split-screen every player's knockouts send a trail from P1 to
// P1's camera, which shows across other panes. In Origins it is purely visual: RXPSequence.AddUnbankedXP adds nothing;
// XP comes from MExperienceSystem.AwardXP / AwardMiscXP, which are untouched. With 2+ players the trail is skipped.
// Option xp_trails (default false = no trails in split-screen). Logged once as "XpTrails:".
[Script]
public sealed class SplitScreenXpTrails : Script
{
    private static bool s_logged;

    private static bool TrailsWanted()
    {
        try
        {
            var o = SplitScreen.Instance?.Options;
            if (o != null && o.TryGetValue("xp_trails", out var v))
            {
                return Convert.ToBoolean(v);
            }
        }
        catch
        {
            // default
        }
        return false;
    }

    [Redirect(typeof(MExperienceSystem), nameof(MExperienceSystem.SpawnXPSequence))]
    private static void SpawnXPSequence(MExperienceSystem self, int xpAwarded, Actor xpTarget, RGameInfo.EGameAction type, float batMultiplier)
    {
        bool skip;
        try
        {
            skip = Game.GetEngine().GamePlayers.Count >= 2 && !TrailsWanted();
        }
        catch
        {
            skip = false;
        }
        if (!skip)
        {
            self.SpawnXPSequence(xpAwarded, xpTarget, type, batMultiplier);
            return;
        }
        if (!s_logged)
        {
            s_logged = true;
            ModLog.Write($"XpTrails: skipped the XP trail for {xpAwarded} XP ({type}); it always flies from P1 to P1's camera. XP itself is awarded elsewhere and unaffected (xp_trails = false)");
        }
    }
}
