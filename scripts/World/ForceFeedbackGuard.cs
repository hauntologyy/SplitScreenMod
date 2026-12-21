using BmSDK;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// Crash fix: with two players, tearing down the player controllers (P2 dying -> game over -> checkpoint reload, or fast travel
// out of the Batcave) crashed in PlayerController.Destroyed -> ClientPlayForceFeedbackWaveform. The native rumble code reads
// the vibration setting through the engine's game viewport and first local player, and by then part of that chain is
// gone (access violation reading 0xCC at BatmanOrigins.exe+0x2CF409). The rumble call made while a controller is being
// destroyed is skipped: that controller is going away, so there is nothing to rumble.
[ScriptComponent(AutoAttach = true)]
public sealed class ForceFeedbackGuardComponent : ScriptComponent<PlayerController>
{
    private bool _destroying;
    private static int s_logs;

    [ComponentRedirect(nameof(PlayerController.Destroyed))]
    public void Destroyed()
    {
        _destroying = true;
        try
        {
            Owner.Destroyed();
        }
        finally
        {
            _destroying = false;
        }
    }

    [ComponentRedirect(nameof(PlayerController.ClientPlayForceFeedbackWaveform))]
    public void ClientPlayForceFeedbackWaveform(ForceFeedbackWaveform FFWaveform, Actor FFWaveformInstigator)
    {
        if (_destroying)
        {
            if (s_logs < 20)
            {
                s_logs++;
                ModLog.Write($"ForceFeedbackGuard: skipped rumble call on {Owner.Name} while it is destroyed");
            }
            return;
        }
        Owner.ClientPlayForceFeedbackWaveform(FFWaveform, FFWaveformInstigator);
    }
}
