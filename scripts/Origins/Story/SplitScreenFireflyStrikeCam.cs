// The knockout camera of the Firefly fight's finishing strike: only P1's camera was released from looking at him, also when
// P2-P4 did the move. Story-specific (the Firefly fight), so it is kept apart from the general list it came from
// (Origins/Core/SplitScreenPlayerHooks.cs, knockout cameras 1-5), whose ReleaseLook it uses. Turned off with the same
// options: player_hooks = false, or "FireflyStrikeCam" in player_hooks_off.
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;

namespace Etkramer.SplitScreen.World;

[Script]
public sealed class SplitScreenFireflyStrikeCam : Script
{
    [Redirect(typeof(MBMFinishMove_FireflyStrikeCam), nameof(MBMFinishMove_FireflyStrikeCam.OnDeactivate))]
    private static void FireflyStrike(MBMFinishMove_FireflyStrikeCam self) =>
        SplitScreenPlayerHooks.ReleaseLook("FireflyStrikeCam", self.Cutscene as RBMDeathCutscene, () => self.OnDeactivate());
}
