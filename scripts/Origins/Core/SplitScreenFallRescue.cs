using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// Fall rescue. The game streams the city around P1; far from P1 the buildings can still be drawn while their collision is
// already unloaded, so P2 drops straight through the "solid" ground into the water below. This moves P2 (any player but P1)
// next to P1 when:
//   - P2 ends up in water (swimming, or inside an under-water volume) while P1 is not, or
//   - P2 is falling (not gliding) for at least 1 s and has dropped more than p2_fall_rescue_drop units (default 1500) below
//     the last place P2 stood, while far from P1 (more than p2_fall_rescue_distance units, default 3000; P1's own area is
//     always loaded, so a fall near P1 is a real fall).
// Only in the open world (map OpenWorld, user 2026-12-12: not indoors or in the Mad Hatter's Wonderland): interiors are maps
// of their own.
// P2 is put where P1 last stood on solid ground (so not mid-air if P1 is gliding), but only if that spot is still near P1
// (p2_fall_rescue_ground_range, default 1500): 2026-12-12, P1 grappling and gliding across the city never landed, so the
// "last ground" was 7000-12000 units behind P1, already unloaded, and P2 fell through again moments after each rescue.
// Otherwise P2 is put right beside P1 where P1 is now (always loaded). Option p2_fall_rescue = true.
// Logged as "FallRescue:"; P2's physics changes (walking / falling / swimming, with height and distance to P1) are logged
// too while far from P1, to tune the numbers.
[Script]
public sealed class SplitScreenFallRescue : Script
{
    private sealed class Track
    {
        public IntPtr Pawn;
        public bool HaveSafe;
        public Vector3 Safe;
        public long FallingSince;
        public long CooldownUntil;
        public string LastState = "";
    }

    private static readonly Track[] s_track = { new(), new(), new(), new() };
    private static long s_next;
    private static int s_logs;
    private static int s_stateLogs;

    private static void Log(string msg)
    {
        if (s_logs++ < ModLog.Cap(200))
        {
            ModLog.Write("FallRescue: " + msg);
        }
    }

    private static object? OptRaw(string key)
    {
        try
        {
            var opts = SplitScreen.Instance?.Options;
            if (opts != null && opts.TryGetValue(key, out var v))
            {
                return v;
            }
        }
        catch
        {
            // default
        }
        return null;
    }

    private static bool On => OptRaw("p2_fall_rescue") is not { } v || Convert.ToBoolean(v);

    private static float Num(string key, float def)
    {
        try
        {
            return OptRaw(key) is { } v ? Convert.ToSingle(v, System.Globalization.CultureInfo.InvariantCulture) : def;
        }
        catch
        {
            return def;
        }
    }

    private static string State(Pawn p, out bool walking, out bool falling, out bool inWater)
    {
        var phys = p.Physics.ToString();
        var gliding = p is RPawnPlayer rp && rp.bGliding;
        var underWater = p is RPawnPlayer rp2 && rp2.UnderWaterVolume != null;
        walking = phys.Contains("Walking") || phys.Contains("Spider") || phys.Contains("Ladder");
        inWater = underWater || phys.Contains("Swimming");
        falling = phys.Contains("Falling") && !gliding;
        return phys + (gliding ? "+gliding" : "") + (underWater ? "+underwater" : "");
    }

    public override void OnTick()
    {
        base.OnTick();
        try
        {
            var now = Environment.TickCount64;
            if (now < s_next)
            {
                return;
            }
            s_next = now + 250;
            Check(now);
        }
        catch (Exception e)
        {
            Log($"failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private static void Check(long now)
    {
        if (!On)
        {
            return;
        }
        var info = Game.GetGameInfo();
        var engine = Game.GetEngine();
        if (info == null || info.IsFrontend() || engine.GamePlayers.Count < 2 || !SplitScreenWorldGate.InOpenWorld)
        {
            return;
        }

        var p1 = engine.GamePlayers[0]?.Actor?.Pawn;
        if (p1 == null || !p1.IsValid)
        {
            return;
        }
        var t1 = s_track[0];
        if (t1.Pawn != p1.Ptr)
        {
            t1.Pawn = p1.Ptr;
            t1.HaveSafe = false;
        }
        State(p1, out var p1Walking, out _, out var p1InWater);
        if (p1Walking && !p1InWater)
        {
            t1.Safe = p1.Location;
            t1.HaveSafe = true;
        }

        var drop = Num("p2_fall_rescue_drop", 1500f);
        var far = Num("p2_fall_rescue_distance", 3000f);

        for (var i = 1; i < engine.GamePlayers.Count && i < s_track.Length; i++)
        {
            var p = engine.GamePlayers[i]?.Actor?.Pawn;
            var t = s_track[i];
            if (p == null || !p.IsValid || p.Health <= 0)
            {
                t.Pawn = IntPtr.Zero;
                continue;
            }
            if (t.Pawn != p.Ptr)
            {
                t.Pawn = p.Ptr;
                t.HaveSafe = false;
                t.FallingSince = 0;
                t.LastState = "";
            }

            var loc = p.Location;
            var state = State(p, out var walking, out var falling, out var inWater);
            var dist = Vector3.Distance(loc, p1.Location);

            if (state != t.LastState)
            {
                if (dist > far && s_stateLogs++ < ModLog.Cap(300))
                {
                    ModLog.Write($"FallRescue: P{i + 1} {t.LastState} -> {state} at {Fmt(loc)}, {dist:0} from P1" +
                                 (t.HaveSafe ? $", {t.Safe.Z - loc.Z:0} below last ground" : ""));
                }
                t.LastState = state;
            }

            if (walking && !inWater)
            {
                t.Safe = loc;
                t.HaveSafe = true;
            }
            t.FallingSince = falling ? (t.FallingSince == 0 ? now : t.FallingSince) : 0;

            if (now < t.CooldownUntil)
            {
                continue;
            }
            if (SplitScreenFireflyEnd.RideBusy(i))
            {
                continue; // riding Firefly (or just thrown off at the end of the ride): the game moves this player
            }

            string? reason = null;
            if (inWater && !p1InWater)
            {
                reason = $"in water ({state})";
            }
            else if (falling && t.HaveSafe && now - t.FallingSince >= 1000 && t.Safe.Z - loc.Z > drop && dist > far)
            {
                reason = $"fell {t.Safe.Z - loc.Z:0} units below where it stood (falling {(now - t.FallingSince) / 1000.0:0.0} s)";
            }
            if (reason == null)
            {
                continue;
            }

            var groundRange = Num("p2_fall_rescue_ground_range", 1500f);
            var target = t1.HaveSafe && Vector3.Distance(t1.Safe, p1.Location) <= groundRange ? t1.Safe : p1.Location;
            var mover = Game.GetPlayerPawn(i);
            if (mover == null)
            {
                continue;
            }
            mover.SetLocationIgnoringCollision(new Vector3(target.X + 90f, target.Y, target.Z + 40f) + SplitScreenWorldGate.Spread(i));
            mover.Velocity = default;
            t.CooldownUntil = now + 4000;
            t.FallingSince = 0;
            t.HaveSafe = false;
            Log($"P{i + 1} {reason} at {Fmt(loc)}, {dist:0} from P1 -> moved next to P1 at {Fmt(target)}" +
                (target == p1.Location ? " (P1's current spot: no recent ground near P1)" : " (P1's last ground)"));
        }
    }

    private static string Fmt(Vector3 v) => $"({v.X:0},{v.Y:0},{v.Z:0})";
}
