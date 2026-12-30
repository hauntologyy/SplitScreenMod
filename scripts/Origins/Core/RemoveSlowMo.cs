using BmSDK.BmGame;

namespace Etkramer.SplitScreen.World;

// Slow motion in split-screen (2+ players). The game slows the whole world (GameInfo.SetGameSpeed / GameSpeed /
// WorldInfo.TimeDilation), so one player's slow motion slows everyone.
//
// History: the first version removed all slow motion in co-op; 2026-12-11 it was narrowed to remove it only while a remote
// batarang flies, because Titan Bane's scripted showdown needs its slow-down (P1 died there every time, Death_Bane3).
//
// 2026-12-24 (user: "ensuring slowdown effects work for remote batarang and all combat slowdown effects are turned off in
// split screen"): reversed. In split-screen the game runs at normal speed, except while
//  - a remote (controllable) batarang is flying: its slow-down plays as in single player (remote_batarang_slowmo),
//  - a boss showdown special move that is built around slow motion runs on any player (Titan Bane's showdown and remote
//    claw, Firefly's hang-on and pull-down: without it these become unwinnable),
//  - any player is in a cinematic (story cutscenes play at the speed they were made at).
// Everything else - counters, strikes, beatdowns, combo / group takedowns, finisher cameras, boss counter windows
// (Deathstroke, Shiva's martial artists, Croc...), batclaw slams - stays at normal speed (combat_slowmo_off). Blocked calls
// and forced resets are logged ("SlowMo: ...") with what each player is doing, so a slow-down that should have played can
// be found.
[ScriptComponent(AutoAttach = true)]
public sealed class RemoveSlowMoComponent : ScriptComponent<RGameInfo>
{
    private static bool s_remote;
    private static long s_nextCheck;
    private static int s_logs;
    private static string s_lastAllow = "";
    private static float s_lastBlocked = -1f;
    private static long s_lastBlockedAt;

    // One line per slow-down: the game repeats the request every frame and ramps the speed down step by step, so only the
    // first request after a second of quiet is logged.
    private static void LogBlocked(string what, float speed)
    {
        var now = Environment.TickCount64;
        if (now - s_lastBlockedAt > 1000)
        {
            Log($"{what} {speed:0.###} held at normal ({Doing()})");
        }
        s_lastBlocked = speed;
        s_lastBlockedAt = now;
    }

    private static void Log(string s)
    {
        if (s_logs++ < ModLog.Cap(120))
        {
            ModLog.Write("SlowMo: " + s);
        }
    }

    private static bool Opt(string name, bool def)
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
            Log(flying ? "remote batarang flying: its slow motion is allowed" : "remote batarang done");
        }
        s_remote = flying;
        return flying;
    }

    private static readonly string[] ShowdownMoves = { "BaneTitanShowdown", "HangOnFireFly", "PullDownFirefly" };

    // Why slow motion is allowed right now ("" = it is not).
    private static string AllowReason()
    {
        if (Opt("remote_batarang_slowmo", true) && RemoteBatarangFlying())
        {
            return "remote batarang";
        }
        var players = Game.GetEngine().GamePlayers;
        for (var i = 0; i < players.Count; i++)
        {
            var pc = players[i]?.Actor;
            if (pc == null || !pc.IsValid)
            {
                continue;
            }
            if (pc.bCinematicMode)
            {
                return $"P{i + 1} in a cinematic";
            }
            if (pc.Pawn is RPawnPlayer p && p.IsValid && p.CurrentSpecialMove is { } sm && sm.IsValid)
            {
                var n = sm.Class.Name.ToString();
                foreach (var s in ShowdownMoves)
                {
                    if (n.Contains(s, StringComparison.OrdinalIgnoreCase))
                    {
                        return $"P{i + 1} boss showdown {n}";
                    }
                }
            }
        }
        return "";
    }

    private static string Doing()
    {
        var parts = new List<string>();
        var players = Game.GetEngine().GamePlayers;
        for (var i = 0; i < players.Count; i++)
        {
            var p = players[i]?.Actor?.Pawn as RPawnPlayer;
            parts.Add($"P{i + 1} move {(p as RPawnCombat)?.CombatMove?.Class.Name.ToString() ?? "none"} special {p?.CurrentSpecialMove?.Class.Name.ToString() ?? "none"}");
        }
        return string.Join(", ", parts);
    }

    // True = hold normal speed now.
    private static bool Block()
    {
        if (!GameState.IsMultiplayer() || !Opt("combat_slowmo_off", true))
        {
            return false;
        }
        var why = AllowReason();
        if (why != s_lastAllow)
        {
            if (why.Length > 0)
            {
                Log($"slow motion allowed: {why}");
            }
            s_lastAllow = why;
        }
        return why.Length == 0;
    }

    /// <summary>
    /// The game's own speed changes: a slow-down is refused in split-screen unless one of the allowed cases is on.
    /// </summary>
    [ComponentRedirect(nameof(RGameInfo.SetGameSpeed))]
    public void SetGameSpeed(float dt)
    {
        if (dt < 0.999f)
        {
            try
            {
                if (Block())
                {
                    LogBlocked("blocked game speed", dt);
                    return;
                }
            }
            catch (Exception e)
            {
                Log($"check failed: {e.GetType().Name}: {e.Message}");
            }
        }
        Owner.SetGameSpeed(dt);
    }

    /// <summary>
    /// Slow-downs that set the speed values directly (not through SetGameSpeed) are put back to normal each tick.
    /// </summary>
    public override void OnTick()
    {
        try
        {
            var slow = Owner.GameSpeed < 0.999f || Owner.WorldInfo.TimeDilation < 0.999f;
            if (slow && Block())
            {
                LogBlocked("reset speed / dilation", Math.Min(Owner.GameSpeed, Owner.WorldInfo.TimeDilation));
                Owner.GameSpeed = 1.0f;
                Owner.WorldInfo.TimeDilation = 1.0f;
            }
        }
        catch
        {
        }
    }
}
