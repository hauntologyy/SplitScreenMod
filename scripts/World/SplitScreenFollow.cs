using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// Fast travel (and some respawns) move P1 across the map without going through the hooks that carry P2 along, leaving P2 far
// away. When P1 itself jumps further than follow_p2_jump units (default 8000) between two checks, and 2 s later P2 is still more
// than 2000 units away, P2 is moved next to P1. Ordinary movement, gliding or splitting up never triggers it.
// [options] follow_p2 = true   follow_p2_jump = 8000
//
// Every Batwing fast travel (2026-12-12, user: "can tethering turn on after every fast travel"). The jump rule above missed
// short trips: a destination about 6000 units away (under follow_p2_jump) left P2 and P3 standing where they were, about
// 6600 units from P1. Now, 0.5 s after any Batwing arrival in the open world, every other player is moved beside P1 at the
// spawn height (each to their own spot), so the tether pulls them down with P1 just like on a far trip. For 20 s after an
// arrival the tether also pulls players who could glide (FastTravelWindow). Trips into or out of the Batcave load a new map
// and are left alone (the map isn't settled at arrival). [options] fast_travel_bring_all = true
[Script]
public sealed class SplitScreenFollow : Script
{
    private static long s_ftMoveAt;
    private static long s_ftArrivedAt;

    // The last Batwing arrival (also read by the dev logger FastTravelLog).
    public static MLevelTransitionBatwingBase? LastArrival { get; private set; }
    public static long LastArrivalAt { get; private set; }

    // True for 20 s after a Batwing arrival in the open world: the tether then pulls every player, gliders included.
    public static bool FastTravelWindow => s_ftArrivedAt > 0 && Environment.TickCount64 - s_ftArrivedAt < 20000;

    [Redirect(typeof(MLevelTransitionBatwingBase), nameof(MLevelTransitionBatwingBase.MovePlayerHere))]
    private static void BatwingArrive(MLevelTransitionBatwingBase self)
    {
        self.MovePlayerHere();
        try
        {
            var now = Environment.TickCount64;
            LastArrival = self;
            LastArrivalAt = now;
            if (Flag("fast_travel_bring_all", true) && Game.GetEngine().GamePlayers.Count >= 2 &&
                SplitScreenWorldGate.InOpenWorld && SplitScreenWorldGate.Settled)
            {
                // the game calls this a few times per arrival: the move happens once, 0.5 s after the first
                if (now - s_ftArrivedAt > 3000)
                {
                    s_ftMoveAt = now + 500;
                }
                s_ftArrivedAt = now;
            }
        }
        catch (Exception e)
        {
            if (s_logs++ < ModLog.Cap(20))
            {
                ModLog.Write($"Follow: fast travel arrival failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private static void BringAll(long now)
    {
        s_ftMoveAt = 0;
        var engine = Game.GetEngine();
        var p1 = engine.GamePlayers[0]?.Actor?.Pawn;
        if (p1 == null || !p1.IsValid)
        {
            return;
        }
        var target = p1.Location;
        var key = Convert.ToString(LastArrival?.TransitionName) ?? "?";
        for (var i = 1; i < engine.GamePlayers.Count && i < 4; i++)
        {
            var pi = engine.GamePlayers[i]?.Actor?.Pawn != null ? Game.GetPlayerPawn(i) : null;
            if (pi == null || !pi.IsValid || pi.Health <= 0)
            {
                continue;
            }
            var dist = Vector3.Distance(target, pi.Location);
            pi.SetLocationIgnoringCollision(new Vector3(target.X + 90f, target.Y, target.Z + 20f) + SplitScreenWorldGate.Spread(i));
            pi.Velocity = default;
            if (s_logs++ < ModLog.Cap(60))
            {
                ModLog.Write($"Follow: fast travel to '{key}': P{i + 1} was {dist:0} units from P1 -> moved next to P1 at {target} (tether on for the descent)");
            }
        }
        // P1's own jump was this trip: don't act on it again
        s_pendingSince = 0;
        s_last = target;
        s_cooldownUntil = now + 5000;
    }
    private static long s_nextCheck;
    private static long s_pendingSince;
    private static bool s_haveLast;
    private static Vector3 s_last;
    private static long s_cooldownUntil;
    private static int s_logs;

    private static float Opt(string key, float def)
    {
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            if (opts != null && opts.TryGetValue(key, out var v))
            {
                return Convert.ToSingle(v, System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        catch
        {
            // default
        }
        return def;
    }

    private static bool Flag(string key, bool def)
    {
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            if (opts != null && opts.TryGetValue(key, out var v))
            {
                return Convert.ToBoolean(v);
            }
        }
        catch
        {
            // default
        }
        return def;
    }

    public override void OnTick()
    {
        try
        {
            var now = Environment.TickCount64;
            if (s_ftMoveAt > 0 && now >= s_ftMoveAt)
            {
                BringAll(now);
            }
            if (now >= s_nextCheck)
            {
                s_nextCheck = now + 500;
                Check(now);
            }
        }
        catch (Exception e)
        {
            if (s_logs++ < ModLog.Cap(5))
            {
                ModLog.Write($"Follow: failed: {e.GetType().Name}: {e.Message}");
            }
        }

        base.OnTick();
    }

    private static void Check(long now)
    {
        if (!Flag("follow_p2", true) || now < s_cooldownUntil)
        {
            return;
        }

        var engine = Game.GetEngine();
        if (engine.GamePlayers.Count < 2)
        {
            s_haveLast = false;
            return;
        }

        var p1 = engine.GamePlayers[0]?.Actor?.Pawn;
        if (p1 == null || !p1.IsValid)
        {
            s_haveLast = false;
            return;
        }

        // Only react to P1 itself jumping (fast travel / respawn), never to P2 simply being far away: players are allowed to
        // split up, and a distance rule would drag P2 back during normal play.
        var loc = p1.Location;
        if (!s_haveLast)
        {
            s_last = loc;
            s_haveLast = true;
            return;
        }
        // A player riding Firefly (his ending) moves far and fast: not a fast travel, and P2 must not be pulled out of a ride.
        var riding = false;
        for (var r = 0; r < engine.GamePlayers.Count && r < 4; r++)
        {
            riding |= SplitScreenFireflyEnd.RideBusy(r);
        }
        if (riding)
        {
            s_last = loc;
            s_pendingSince = 0;
            return;
        }
        var jumped = Vector3.Distance(loc, s_last) > Opt("follow_p2_jump", 8000f);
        s_last = loc;
        if (jumped)
        {
            s_pendingSince = now;
        }
        if (s_pendingSince == 0)
        {
            return;
        }

        // Give the load / respawn time to finish (pawns mid-teleport), then act once.
        if (now - s_pendingSince < 2000)
        {
            return;
        }
        s_pendingSince = 0;

        // 2026-12-12: every player (P2-P4) left far behind is brought along, each to their own spot beside P1
        var target = p1.Location;
        for (var i = 1; i < engine.GamePlayers.Count && i < 4; i++)
        {
            var pi = engine.GamePlayers[i]?.Actor?.Pawn != null ? Game.GetPlayerPawn(i) : null;
            if (pi == null || !pi.IsValid)
            {
                continue;
            }
            var dist = Vector3.Distance(p1.Location, pi.Location);
            if (dist < 2000f)
            {
                continue;
            }
            pi.SetLocationIgnoringCollision(new Vector3(target.X + 90f, target.Y, target.Z + 20f) + SplitScreenWorldGate.Spread(i));
            pi.Velocity = default;
            s_cooldownUntil = now + 5000;
            if (s_logs++ < ModLog.Cap(20))
            {
                ModLog.Write($"Follow: P{i + 1} was {dist:0} units from P1 -> moved next to P1 at {target}");
            }
        }
    }
}
