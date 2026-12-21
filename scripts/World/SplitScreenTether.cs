using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// Tether (2026-12-12, user: "magnetise P2 to P1 for characters that cannot glide"). Some characters (e.g. Deathstroke) have
// no cape glide, so while P1 glides and grapples across the city they drop to the street, or through unloaded ground. When
// such a player (any player but P1) is falling (not gliding or grappling) more than p2_tether_start units (default 800)
// from P1, they are pulled through the air towards a point 50 units below P1: their velocity is set every tick, faster than P1
// while far, matching P1's own velocity once close, so they trail P1 while P1 stays in the air. It ends when they land,
// swim, glide or grapple. If they get stuck (against a wall) while still far, they are put below P1 (beside P1 if P1 is on the ground).
// P1 working as a grapple point was looked at and not used: grapple points (RGrapplePoint) are fixed ledge edges registered
// when the level loads, and the grapple move climbs onto that ledge.
// Only in the open world (map OpenWorld, user 2026-12-12: not indoors or in the Mad Hatter's Wonderland).
// Options: p2_tether = true; p2_tether_everyone = false (also pull players who can glide but don't); p2_tether_start = 800;
// p2_tether_speed = 4500 (most units/s). Logged as "Tether:".
// Dropping out (user 2026-12-12): P2 presses p2_tether_drop_button (default "B"; A, B, X, Y, LB, RB, Back, LS, RS, Up,
// Down, Left, Right) on their own pad to let go; they then fall normally and aren't pulled again until they have landed.
// Looking around (right stick) never ends the pull: only P2's velocity is set, their camera input is left alone.
[Script]
public sealed class SplitScreenTether : Script
{
    private sealed class Track
    {
        public IntPtr Pawn;
        public bool Active;
        public long FallingSince;
        public long StuckCheckAt;
        public Vector3 StuckCheckFrom;
        public bool GlideLogged;
        public bool ButtonWasDown;
        public bool Dropped; // let go with the drop button: no pull again until landed
    }

    private static ushort DropMask()
    {
        var name = (OptRaw("p2_tether_drop_button") as string ?? "B").Trim().ToUpperInvariant();
        return name switch
        {
            "A" => 0x1000, "X" => 0x4000, "Y" => 0x8000, "LB" => 0x0100, "RB" => 0x0200, "BACK" => 0x0020,
            "LS" => 0x0040, "RS" => 0x0080, "UP" => 0x0001, "DOWN" => 0x0002, "LEFT" => 0x0004, "RIGHT" => 0x0008,
            _ => 0x2000, // B
        };
    }

    // Whether player i's drop button is down on their own pad (P2 is on a controller; no pad = never).
    private static bool DropHeld(int i, ushort mask)
    {
        try
        {
            return Game.GetEngine().GamePlayers[i] is LocalPlayer lp
                   && Gameplay.SplitScreenMenuInput.PadButtons(lp.ControllerId, out var b) && (b & mask) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static readonly Track[] s_track = { new(), new(), new(), new() };
    private static int s_logs;
    private static long s_nextSlow;

    private static void Log(string msg)
    {
        if (s_logs++ < ModLog.Cap(150))
        {
            ModLog.Write("Tether: " + msg);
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

    private static bool Flag(string key, bool def)
    {
        try
        {
            return OptRaw(key) is { } v ? Convert.ToBoolean(v) : def;
        }
        catch
        {
            return def;
        }
    }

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

    private static bool Airborne(Pawn p) => p.Physics.ToString().Contains("Falling");

    private static bool Gliding(Pawn p) => p is RPawnPlayer rp && rp.bGliding;

    private static bool Grappling(Pawn p) => p is RPawnPlayer rp && rp.IsGrappling;

    private static bool CanGlide(Pawn p, Track t, int i)
    {
        if (p is not RPawnPlayer rp)
        {
            return false;
        }
        bool a, b;
        try
        {
            a = rp.CanCapeGlide(false);
            b = rp.CanCapeGlide(true);
        }
        catch
        {
            return true; // unknown: leave them alone
        }
        if (!t.GlideLogged)
        {
            t.GlideLogged = true;
            Log($"P{i + 1} ({p.GetType().Name}) CanCapeGlide(false)={a} CanCapeGlide(true)={b}");
        }
        return a || b;
    }

    public override void OnTick()
    {
        base.OnTick();
        try
        {
            Tick(Environment.TickCount64);
        }
        catch (Exception e)
        {
            Log($"failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private static void Tick(long now)
    {
        if (!Flag("p2_tether", true))
        {
            return;
        }
        var info = Game.GetGameInfo();
        var engine = Game.GetEngine();
        if (info == null || info.IsFrontend() || engine.GamePlayers.Count < 2 || !SplitScreenWorldGate.Settled
            || !SplitScreenWorldGate.InOpenWorld)
        {
            return;
        }
        var p1 = engine.GamePlayers[0]?.Actor?.Pawn;
        if (p1 == null || !p1.IsValid || p1.Health <= 0)
        {
            return;
        }
        // the start checks (CanCapeGlide) run 4 times a second; an active pull is steered every tick
        var slow = now >= s_nextSlow;
        if (slow)
        {
            s_nextSlow = now + 250;
        }
        var start = Num("p2_tether_start", 800f);
        var maxSpeed = Num("p2_tether_speed", 4500f);
        var everyone = Flag("p2_tether_everyone", false) || SplitScreenFollow.FastTravelWindow; // 2026-12-12: after a fast travel everyone is pulled down with P1

        for (var i = 1; i < engine.GamePlayers.Count && i < s_track.Length; i++)
        {
            var t = s_track[i];
            var p = engine.GamePlayers[i]?.Actor?.Pawn;
            if (p == null || !p.IsValid || p.Health <= 0 || SplitScreenFireflyEnd.RideBusy(i))
            {
                t.Active = false;
                t.Pawn = IntPtr.Zero;
                continue;
            }
            if (t.Pawn != p.Ptr)
            {
                t.Pawn = p.Ptr;
                t.Active = false;
                t.FallingSince = 0;
                t.GlideLogged = false;
                t.Dropped = false;
            }

            var free = Airborne(p) && !Gliding(p) && !Grappling(p);
            var dist = Vector3.Distance(p.Location, p1.Location);
            // 2026-12-13 (user): P2 jumped off a high point 862 from P1 while P1 stood on the ground, was pulled across to
            // 263 from P1 and then held in the air there (riding along with P1's zero speed) until they pressed B.
            // With P1 on the ground the pull isn't needed: P2 just falls and lands. So no pull starts then (except
            // after a fast travel), and a running pull ends once P2 is close to a grounded P1.
            var p1Grounded = !Airborne(p1) && !Gliding(p1) && !Grappling(p1) && !p1.Physics.ToString().Contains("Flying");
            if (!free)
            {
                t.Dropped = false; // landed (or gliding / grappling): the pull may start again on the next fall
            }

            // drop button, on press (not when already held as the pull starts)
            var down = DropHeld(i, DropMask());
            var pressed = down && !t.ButtonWasDown;
            t.ButtonWasDown = down;
            if (t.Active && pressed)
            {
                t.Active = false;
                t.Dropped = true;
                t.FallingSince = 0;
                Log($"P{i + 1} let go (drop button), {dist:0} from P1: pull ended until they land");
                continue;
            }

            if (!t.Active)
            {
                t.FallingSince = free ? (t.FallingSince == 0 ? now : t.FallingSince) : 0;
                if (!slow || !free || t.Dropped || dist <= start || now - t.FallingSince < 300 || (!everyone && CanGlide(p, t, i))
                    || (p1Grounded && !SplitScreenFollow.FastTravelWindow))
                {
                    continue;
                }
                t.Active = true;
                t.StuckCheckAt = now + 1000;
                t.StuckCheckFrom = p.Location;
                Log($"P{i + 1} falling {dist:0} from P1 and {(SplitScreenFollow.FastTravelWindow ? "just fast travelled" : "can't glide")}: pulled towards P1");
            }
            else if (!free)
            {
                t.Active = false;
                t.FallingSince = 0;
                Log($"P{i + 1} landed or took over ({p.Physics}{(Gliding(p) ? ", gliding" : "")}{(Grappling(p) ? ", grappling" : "")}), {dist:0} from P1: pull ended");
                continue;
            }

            if (Game.GetPlayerPawn(i) is not { } mover)
            {
                continue;
            }

            // aim 50 units straight below P1 (user 2026-12-12; was behind, then left, then 250 below). With P1 on the ground that point is
            // under the floor, so P2 just comes down onto the ground at P1's feet and the pull ends on landing.
            var v1 = p1.Velocity;
            var target = p1.Location + new Vector3(0f, 0f, -50f) + SplitScreenWorldGate.Spread(i);
            var to = target - p.Location;
            var d = to.Length();

            // stuck against something while still far: put them at the spot
            if (now >= t.StuckCheckAt)
            {
                var moved = Vector3.Distance(p.Location, t.StuckCheckFrom);
                if (moved < 150f && d > 1000f)
                {
                    var p1Air = Airborne(p1) || p1.Physics.ToString().Contains("Flying");
                    var place = p1Air ? target : p1.Location + new Vector3(90f, 0f, 40f) + SplitScreenWorldGate.Spread(i);
                    mover.SetLocationIgnoringCollision(place);
                    mover.Velocity = v1;
                    Log($"P{i + 1} stuck (moved {moved:0} in 1 s, {d:0} from the spot): put {(p1Air ? "below" : "beside")} P1");
                }
                t.StuckCheckAt = now + 1000;
                t.StuckCheckFrom = p.Location;
                continue;
            }

            if (d < 300f && p1Grounded)
            {
                t.Active = false;
                t.FallingSince = 0;
                Log($"P{i + 1} reached P1, who is on the ground ({dist:0} away): pull ended, falling the rest normally");
                continue;
            }
            if (d < 300f)
            {
                mover.Velocity = v1; // close: ride along with P1
                continue;
            }
            var speed = Math.Clamp(Math.Max(v1.Length() * 1.15f, 900f + d * 0.9f), 900f, maxSpeed);
            mover.Velocity = Vector3.Normalize(to) * speed;
        }
    }
}
