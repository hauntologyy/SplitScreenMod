using BmSDK.BmGame;

namespace Etkramer.SplitScreen.World;

// In co-op, one player steering the remote batarang slowed the game down for everyone, so this removed the slow motion.
// 2026-12-11: it removed ALL slow motion in co-op, including the slow-down in Titan Bane's scripted showdown that gives
// P1 time to react, so P1 died there every time (Death_Bane3). It now only removes slow motion while a remote
// (controllable) batarang is in flight; every other slow motion plays as in single player. Logged as "SlowMo: ...".
[ScriptComponent(AutoAttach = true)]
public sealed class RemoveSlowMoComponent : ScriptComponent<RGameInfo>
{
    private static bool s_remote;
    private static long s_nextCheck;
    private static int s_logs;

    private static void Log(string s)
    {
        if (s_logs++ < ModLog.Cap(60))
        {
            ModLog.Write("SlowMo: " + s);
        }
    }

    // True while any player's remote batarang is flying (checked at most 10 times a second).
    private static bool RemoteBatarangFlying()
    {
        var now = Environment.TickCount64;
        if (now < s_nextCheck)
        {
            return s_remote;
        }
        s_nextCheck = now + 100;
        var flying = false;
        try
        {
            foreach (var b in Game.FindObjects<RBatarangProjectile>())
            {
                if (b.IsValid && !b.IsClassDefaultObject && (b is RBatarangProjectile_Controllable || b.RCBatarang))
                {
                    flying = true;
                    break;
                }
            }
        }
        catch
        {
            flying = false;
        }
        if (flying != s_remote)
        {
            Log(flying ? "remote batarang flying: game speed held at normal" : "remote batarang done: slow motion allowed again");
        }
        s_remote = flying;
        return flying;
    }

    /// <summary>
    /// The game's own speed changes: blocked only while a remote batarang is flying in co-op.
    /// </summary>
    [ComponentRedirect(nameof(RGameInfo.SetGameSpeed))]
    public void SetGameSpeed(float dt)
    {
        if (GameState.IsMultiplayer() && RemoteBatarangFlying())
        {
            return;
        }
        Owner.SetGameSpeed(dt);
    }

    /// <summary>
    /// The remote batarang may also set time dilation directly; while one flies in co-op, normal speed is forced each
    /// tick. When it lands, speed is put back to normal once so no leftover slow-down sticks.
    /// </summary>
    private bool m_wasForcing;

    public override void OnTick()
    {
        if (GameState.IsMultiplayer() && RemoteBatarangFlying())
        {
            Owner.GameSpeed = 1.0f;
            Owner.WorldInfo.TimeDilation = 1.0f;
            m_wasForcing = true;
        }
        else if (m_wasForcing)
        {
            m_wasForcing = false;
            Owner.GameSpeed = 1.0f;
            Owner.WorldInfo.TimeDilation = 1.0f;
        }
    }
}
