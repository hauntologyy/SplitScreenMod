// Firefly's ending in split screen (2026-12-11).
// User's log: at Firefly's last hit point both players grappled onto him. P1's grapple ran the ending (hang on, pull
// down, end cutscene); P2's left P2 far behind both of them, and 6.5 s into the end cutscene the game killed P2 at full
// health (P2 hp 98, no damage). The game counted it as losing the fight ("Death_Firefly" game over) and reloaded the
// checkpoint. If only P1 grapples, the scene plays out with nobody dying. The user wants either player, or both, to be
// able to grapple and have the ending work.
//
// 1. Death guard (option guard_scripted_deaths, default true): a P2+ death while that player still has health (a script
//    kill, not damage) is refused and logged with its cause. Real deaths from damage are untouched. P1 is never touched.
// 2. Every player death is logged with its cause ("DeathGuard:"), since god mode's logging went with it.
// 3. A refused player is brought back next to P1 once no cutscene is playing for either (SetLocation, re-checked).
// 4. Firefly's grapple, hang-on and pull-down moves, his grapple point and end cutscene trigger are logged per player
//    ("FireflyEnd:") so a P2-only grapple can be compared with P1's.
using System.Numerics;
using System.Reflection;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

[Script]
public sealed class SplitScreenFireflyEnd : Script
{
    private static int s_logs;
    private static readonly long[] s_bringBackFrom = new long[4];
    private static readonly int[] s_bringBackTries = new int[4];
    private static long s_next;

    private static void Log(string s)
    {
        if (s_logs++ < ModLog.Cap(300))
        {
            ModLog.Write(s);
        }
    }

    private static bool Opt(string name, bool def = true)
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

    private static PlayerController? Pc(int i)
    {
        var e = Game.GetEngine();
        var pc = i >= 0 && i < e.GamePlayers.Count ? e.GamePlayers[i]?.Actor as PlayerController : null;
        return pc != null && pc.IsValid ? pc : null;
    }

    private static Pawn? PawnOf(int i)
    {
        var p = Pc(i)?.Pawn;
        return p != null && p.IsValid ? p : null;
    }

    private static int IndexOf(GameObject? o)
    {
        if (o == null)
        {
            return -1;
        }
        for (var i = 0; i < 4; i++)
        {
            if (PawnOf(i) is { } p && ReferenceEquals(p, o))
            {
                return i;
            }
        }
        return -1;
    }

    private static string Where(Pawn? p) => p == null ? "none" : $"{p.Location} hp {p.Health}";

    private static string Players()
    {
        var s = "";
        for (var i = 0; i < 4; i++)
        {
            if (PawnOf(i) is { } p)
            {
                s += $" | P{i + 1} at {p.Location}, hp {p.Health}, physics {p.Physics}{(Pc(i)?.bCinematicMode == true ? ", cinematic" : "")}";
            }
        }
        return s;
    }

    // ---------------------------------------------------------------- 1 + 2: deaths

    [Redirect(typeof(RPawnPlayer), nameof(RPawnPlayer.Died), IncludeOverrides = true)]
    private static bool PlayerDied(RPawnPlayer self, Controller killer, Class type, Vector3 at)
    {
        var i = IndexOf(self);
        var cause = type?.Name.ToString() ?? "?";
        if (i > 0 && self.Health > 0 && Opt("guard_scripted_deaths"))
        {
            Log($"DeathGuard: P{i + 1} would have died with {self.Health} health left ({cause}, killer {killer?.Name.ToString() ?? "none"}): a script kill, refused{Players()}");
            s_bringBackFrom[i] = Environment.TickCount64 + 1000;
            s_bringBackTries[i] = 40;
            return false;
        }
        Log($"DeathGuard: P{(i >= 0 ? (i + 1).ToString() : "?")} died ({cause}, health {self.Health}, killer {killer?.Name.ToString() ?? "none"}){Players()}");
        var died = self.Died(killer, type, at);
        if (died && i > 0)
        {
            SplitScreenSharedGameOver.PlayerDied(i, cause); // 2026-12-21: a P2-P4 death ends the fight for everyone
        }
        return died;
    }

    // ---------------------------------------------------------------- 3: bring a refused player back

    public override void OnTick()
    {
        CopyGrapplePose();
        CheckPose();
        Restarts();
        if (s_riders.Count > 0)
        {
            PollRides();
        }
        var now = Environment.TickCount64;
        if (now < s_next)
        {
            return;
        }
        s_next = now + 500;
        for (var i = 1; i < 4; i++)
        {
            if (s_bringBackTries[i] <= 0 || now < s_bringBackFrom[i])
            {
                continue;
            }
            try
            {
                if (PawnOf(i) is not { } p || PawnOf(0) is not { } p1)
                {
                    s_bringBackTries[i] = 0;
                    continue;
                }
                if (Pc(0)?.bCinematicMode == true || Pc(i)?.bCinematicMode == true)
                {
                    continue; // wait for the cutscene to end (doesn't use up a try)
                }
                s_bringBackTries[i]--;
                var d = Vector3.Distance(p.Location, p1.Location);
                if (d <= 1500f)
                {
                    Log($"DeathGuard: P{i + 1} is {d / 100f:0.0} m from P1 after the cutscene; left where they are");
                    s_bringBackTries[i] = 0;
                    continue;
                }
                var to = p1.Location + new Vector3(80f * i, 0f, 0f);
                if (p.Physics == Actor.EPhysics.PHYS_None || p.Physics == Actor.EPhysics.PHYS_Interpolating)
                {
                    p.SetPhysics(Actor.EPhysics.PHYS_Falling, false);
                }
                p.SetLocation(to);
                if (Vector3.Distance(p.Location, to) > 50f)
                {
                    p.Location = to;
                }
                Log($"DeathGuard: moved P{i + 1} next to P1 after the cutscene (was {d / 100f:0} m away)");
                s_bringBackFrom[i] = now + 500; // check it held on the next tick
            }
            catch (Exception e)
            {
                Log($"DeathGuard: bringing P{i + 1} back failed: {e.GetType().Name}: {e.Message}");
                s_bringBackTries[i] = 0;
            }
        }
    }

    // ---------------------------------------------------------------- 4: Firefly's ending moves

    private static string MoveWho(RSpecialMoveInstance m)
    {
        try
        {
            var i = IndexOf(m.Player);
            return $"P{(i >= 0 ? (i + 1).ToString() : "?")} at {m.Player?.Location}";
        }
        catch
        {
            return "?";
        }
    }

    private static string FireflyAt(MPawnVillainFirefly? f) =>
        f == null ? "no Firefly" : $"Firefly at {f.Location} hp {f.Health}, his player P{IndexOf(f.PlayerPawn) + 1}";

    [Redirect(typeof(MSpecialMoveInstance_GrappleFirefly), nameof(MSpecialMoveInstance_GrappleFirefly.TriggerSpecialMove))]
    private static void GrappleStart(MSpecialMoveInstance_GrappleFirefly self, RPawnPlayer.FEnvironmentSpecialMoveLocator loc)
    {
        Log($"FireflyEnd: grapple onto Firefly starts ({MoveWho(self)}; {FireflyAt(self.Firefly as MPawnVillainFirefly)}){Players()}");
        self.TriggerSpecialMove(loc);
        // 2026-12-11 (user): at the start of Firefly's last phase the game puts P1 (only) into this move: the grapple pose
        // with its own looping camera anim, about 8 s until Firefly offers the grapple point. With firefly_p2_grapple_pose
        // (default true) every other player is put into the same move on the next frame, beside that player and facing the
        // same way (checked again 0.6 s later).
        if (!s_copyingGrapple && Opt("firefly_p2_grapple_pose"))
        {
            var from = IndexOf(self.Player);
            try
            {
                if (self.Config is RSpecialMoveConfig cfg)
                {
                    s_grappleCfg = cfg;
                    s_grappleLoc = loc;
                    s_grappleFrom = from;
                    s_grappleCopyAt = Environment.TickCount64;
                }
            }
            catch (Exception e)
            {
                Log($"FireflyEnd: grapple pose: reading the move failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private static bool s_copyingGrapple;
    private static RSpecialMoveConfig? s_grappleCfg;
    private static RPawnPlayer.FEnvironmentSpecialMoveLocator s_grappleLoc;
    private static int s_grappleFrom = -1;
    private static long s_grappleCopyAt;

    private static readonly (long At, float Yaw)[] s_poseCheck = new (long, float)[4];

    // 0.6 s after the pose starts: if the move turned the player away from the leader's facing, turn them back once.
    private static void CheckPose()
    {
        for (var i = 0; i < 4; i++)
        {
            var (at, yaw) = s_poseCheck[i];
            if (at == 0 || Environment.TickCount64 < at)
            {
                continue;
            }
            s_poseCheck[i] = (0, 0);
            try
            {
                if (PawnOf(i) is not { } p)
                {
                    continue;
                }
                var diff = MathF.Abs(((p.Rotation.Yaw - yaw) % 360f + 540f) % 360f - 180f);
                if (diff > 20f)
                {
                    var r = p.Rotation;
                    r.Yaw = yaw;
                    p.SetRotation(r);
                    Pc(i)?.SetRotation(r);
                    Log($"FireflyEnd: grapple pose: P{i + 1} was facing {diff:0} degrees off; turned back (now yaw {p.Rotation.Yaw:0}, wanted {yaw:0})");
                }
                else
                {
                    Log($"FireflyEnd: grapple pose: P{i + 1} faces the right way ({diff:0} degrees off), at {p.Location}");
                }
            }
            catch (Exception e)
            {
                Log($"FireflyEnd: grapple pose: checking P{i + 1}'s facing failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private static void CopyGrapplePose()
    {
        if (s_grappleCopyAt == 0 || Environment.TickCount64 - s_grappleCopyAt < 1)
        {
            return;
        }
        s_grappleCopyAt = 0;
        var cfg = s_grappleCfg;
        s_grappleCfg = null;
        if (cfg == null)
        {
            return;
        }
        for (var i = 0; i < 4; i++)
        {
            if (i == s_grappleFrom || PawnOf(i) is not RPawnPlayer pawn || pawn.Health <= 0)
            {
                continue;
            }
            try
            {
                var loc = s_grappleLoc;
                var before = pawn.CurrentSpecialMove?.GetType().Name ?? "none";
                var was = pawn.Location;
                // Stand beside the player who got the move (1.5 m to their side per player), facing the same way, so the
                // pose aims at Firefly too (user, 2026-12-11).
                var spot = pawn.Location;
                var face = pawn.Rotation;
                if (PawnOf(s_grappleFrom) is { } lead)
                {
                    face = lead.Rotation;
                    var yaw = lead.Rotation.Yaw * MathF.PI / 180f;
                    var side = new Vector3(-MathF.Sin(yaw), MathF.Cos(yaw), 0f) * (150f * i);
                    spot = lead.Location + side;
                    pawn.SetLocation(spot);
                    if (Vector3.Distance(pawn.Location, spot) > 50f)
                    {
                        pawn.Location = spot;
                    }
                }
                pawn.SetRotation(face);
                Pc(i)?.SetRotation(face);
                loc.Location = pawn.Location;
                s_copyingGrapple = true;
                try
                {
                    pawn.TriggerSpecialMove(cfg, loc, false);
                }
                finally
                {
                    s_copyingGrapple = false;
                }
                pawn.SetRotation(face);
                Pc(i)?.SetRotation(face);
                s_poseCheck[i] = (Environment.TickCount64 + 600, face.Yaw);
                Log($"FireflyEnd: grapple pose: P{i + 1} put into P{s_grappleFrom + 1}'s move {cfg.Name} (was in {before}, now in {pawn.CurrentSpecialMove?.GetType().Name ?? "none"}); moved from {was} to {pawn.Location}, facing yaw {face.Yaw:0} like P{s_grappleFrom + 1}");
            }
            catch (Exception e)
            {
                Log($"FireflyEnd: grapple pose: P{i + 1} failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    // ---- One hang at a time (2026-12-11, user): when both players grapple, both hang on Firefly. P2's ride started far
    // behind and ran on into the end cutscene: P2 had to keep pressing counter (Y) all through it or die on a missed
    // scripted counter, and winning it played the end cutscenes a second time, delayed. Now the first player to WIN the
    // ride ends it for everyone: the other rides are ended at once (no second cutscene, no counters to keep pressing), and
    // a later win or loss is ignored. A loss while another player is still riding ends only that player's ride (no game
    // over); a loss by the last rider is the game's normal game over. Option firefly_one_rider (default true).
    private static readonly Dictionary<int, MSpecialMoveInstance_HangOnFireFly> s_riders = new();
    private static readonly long[] s_rideStart = new long[4];
    private static readonly long[] s_rideEnd = new long[4];
    private static readonly string[] s_rideState = new string[4];

    // True while player i rides Firefly, and for 6 s after (the game throws the rider off and lands them itself).
    // Follow and FallRescue leave such a player alone (2026-12-11: Follow teleported P2 2 s into P2's ride).
    public static bool RideBusy(int i) =>
        i >= 0 && i < 4 && (s_riders.ContainsKey(i) || (s_rideEnd[i] > 0 && Environment.TickCount64 - s_rideEnd[i] < 6000));

    private static string RideTime(int i) =>
        i >= 0 && i < 4 && s_rideStart[i] > 0 ? $"{(Environment.TickCount64 - s_rideStart[i]) / 1000.0:0.00} s into P{i + 1}'s ride" : "no ride";

    // The ride's counters and state, read each tick and logged when they change (StateTime is shown, not compared).
    private static string RideFields(MSpecialMoveInstance_HangOnFireFly m) =>
        $"canCounter {m.CanCounterFireFly}, input {m.InputCounterFireFly}, first {m.bIsFirstCounter}, second {m.bIsSecondCounter}, " +
        $"fail {m.PlayFailCounter}, fireballs {m.CountFireBall}/{m.NumberFireBall}";

    private static void PollRides()
    {
        foreach (var (i, m) in new List<KeyValuePair<int, MSpecialMoveInstance_HangOnFireFly>>(s_riders).Select(kv => (kv.Key, kv.Value)))
        {
            try
            {
                if (m == null || !m.IsValid)
                {
                    continue;
                }
                var st = RideFields(m);
                if (st == s_rideState[i])
                {
                    continue;
                }
                s_rideState[i] = st;
                var other = "";
                foreach (var k in s_riders.Keys)
                {
                    if (k != i) other += $"; other rider {RideTime(k)}";
                }
                Log($"FireflyEnd: ride P{i + 1} {RideTime(i)} (StateTime {m.StateTime:0.00}): {st}; at {m.Player?.Location}{other}");
            }
            catch (Exception e)
            {
                Log($"FireflyEnd: reading P{i + 1}'s ride failed: {e.GetType().Name}: {e.Message}");
                s_rideState[i] = "failed";
            }
        }
    }

    private static void Ev(MSpecialMoveInstance_HangOnFireFly m, string what)
    {
        var i = RiderIndex(m);
        string extra;
        try
        {
            extra = $"StateTime {m.StateTime:0.00}, {RideFields(m)}, at {m.Player?.Location}, {FireflyAt(m.Firefly as MPawnVillainFirefly)}";
        }
        catch
        {
            extra = "?";
        }
        var other = "";
        foreach (var k in s_riders.Keys)
        {
            if (k != i) other += $"; other rider {RideTime(k)}";
        }
        var ended = s_ended.Contains(m.Ptr) ? " [ride was ended]" : "";
        Log($"FireflyEnd: ride P{(i >= 0 ? (i + 1).ToString() : "?")}{ended} {what} at {RideTime(i)} ({extra}){other}");
    }

    [Redirect(typeof(MSpecialMoveInstance_HangOnFireFly), nameof(MSpecialMoveInstance_HangOnFireFly.CanCounterFFStart))]
    private static void CounterStart(MSpecialMoveInstance_HangOnFireFly self) { Ev(self, "counter window OPENS"); self.CanCounterFFStart(); }

    [Redirect(typeof(MSpecialMoveInstance_HangOnFireFly), nameof(MSpecialMoveInstance_HangOnFireFly.CanCounterFFStop))]
    private static void CounterStop(MSpecialMoveInstance_HangOnFireFly self) { Ev(self, "counter window closes"); self.CanCounterFFStop(); }

    [Redirect(typeof(MSpecialMoveInstance_HangOnFireFly), nameof(MSpecialMoveInstance_HangOnFireFly.BeginSlowMotion))]
    private static void SloStart(MSpecialMoveInstance_HangOnFireFly self) { Ev(self, "slow motion starts"); self.BeginSlowMotion(); }

    [Redirect(typeof(MSpecialMoveInstance_HangOnFireFly), nameof(MSpecialMoveInstance_HangOnFireFly.EndSlowMotion))]
    private static void SloStop(MSpecialMoveInstance_HangOnFireFly self) { Ev(self, "slow motion ends"); self.EndSlowMotion(); }

    [Redirect(typeof(MSpecialMoveInstance_HangOnFireFly), nameof(MSpecialMoveInstance_HangOnFireFly.AttachGrenadeToBM))]
    private static void GrenBM(MSpecialMoveInstance_HangOnFireFly self) { Ev(self, "grenade attached to the rider"); self.AttachGrenadeToBM(); }

    [Redirect(typeof(MSpecialMoveInstance_HangOnFireFly), nameof(MSpecialMoveInstance_HangOnFireFly.AttachGrenadeToJetpack))]
    private static void GrenJet(MSpecialMoveInstance_HangOnFireFly self) { Ev(self, "grenade attached to the jetpack"); self.AttachGrenadeToJetpack(); }

    [Redirect(typeof(MSpecialMoveInstance_HangOnFireFly), nameof(MSpecialMoveInstance_HangOnFireFly.GrenadeExplode))]
    private static void GrenBoom(MSpecialMoveInstance_HangOnFireFly self) { Ev(self, "grenade explodes"); self.GrenadeExplode(); }

    [Redirect(typeof(MSpecialMoveInstance_HangOnFireFly), nameof(MSpecialMoveInstance_HangOnFireFly.LastChanceForGrappling))]
    private static void LastChance(MSpecialMoveInstance_HangOnFireFly self) { Ev(self, "last chance for grappling"); self.LastChanceForGrappling(); }

    [Redirect(typeof(MSpecialMoveInstance_HangOnFireFly), nameof(MSpecialMoveInstance_HangOnFireFly.CreateHangingRope))]
    private static void RopeOn(MSpecialMoveInstance_HangOnFireFly self) { Ev(self, "rope created"); self.CreateHangingRope(); }

    [Redirect(typeof(MSpecialMoveInstance_HangOnFireFly), nameof(MSpecialMoveInstance_HangOnFireFly.DestroyHangingRope))]
    private static void RopeOff(MSpecialMoveInstance_HangOnFireFly self) { Ev(self, "rope destroyed"); self.DestroyHangingRope(); }

    [Redirect(typeof(MSpecialMoveInstance_HangOnFireFly), nameof(MSpecialMoveInstance_HangOnFireFly.GoCameraAnim))]
    private static void CamAnim(MSpecialMoveInstance_HangOnFireFly self, Vector3 loc, Rotator rot, FName anim, bool a, float b, float c)
    {
        Ev(self, $"camera anim {anim} at {loc}");
        self.GoCameraAnim(loc, rot, anim, a, b, c);
    }
    // ---- Matching the rides (2026-12-11 log, both players grappling within 0.02 s):
    // the FIRST rider to start gets the full ride (about 21 s: a first counter at ~9.9 s, then the second counter at ~15.4 s,
    // grenade, win), the SECOND starts with bIsFirstCounter already set and skips straight to the second counter (win at
    // ~10.2 s). Firefly flies the second rider's (short) path, so the first rider is left far behind him, and their counter
    // prompts come ~11.7 s apart. With firefly_sync_rides (default true), when a rider starts within 1.5 s of another, the
    // first rider's ride is restarted (see Restarts) so both get the same ride. Each player still presses their own counter.
    private static int s_lead = -1;       // the first rider of this ending
    private static readonly int[] s_syncTo = { -1, -1, -1, -1 };
    private static readonly HashSet<IntPtr> s_ended = new();
    private static int s_winRepeats;

    private static bool SyncOn => Opt("firefly_sync_rides");

    // 2026-12-11 21:17 log: copying the flags changed nothing. The path is picked when the ride starts: the first rider got
    // rider anim 43 / Firefly anim 15 (full ride), the second, 0.05 s later, rider anim 5 / Firefly anim 16 (the short
    // ride, which Firefly then flies). So instead the FIRST rider's ride is restarted right after the second one starts:
    // finished on the next frame and started again on the frame after, with the same move and grapple point. Started
    // while Firefly is already flying, it should get the same short ride as the second rider, so both ride together.
    // ---- Long path for both riders (2026-12-11, user: the short path is a glitch; single player never has it).
    // The logged "transition ids" are only handles (per-pawn and per-Firefly counters: P2's long ride got 5 in one run and
    // its short ride 5 in another), so copying them meant nothing. What marks the short ride is that it comes back from its
    // start with bIsFirstCounter already set: the game starts a second rider as if the first counter were done, because
    // Firefly is already being ridden. So Firefly's own state (every bool/int/byte/enum field the game's classes give his
    // pawn and his fight behaviour) is read just before and just after the first rider's start. When a second rider starts
    // within 1.5 s, the fields that first start changed are put back for the moment of the second start, then returned to
    // what they were. If the second ride still comes back short, the first rider's ride is restarted instead (both short,
    // but together, as before). Option firefly_long_path (default true).
    private static MPawnVillainFirefly? s_firefly;
    private static List<(object O, PropertyInfo P, object? V)> s_snapBefore = new();
    private static List<(object O, PropertyInfo P, object? V)> s_firstChanged = new();

    private static bool LongPath => Opt("firefly_long_path");

    // Firefly's state frame words from just before the first rider's start (frame +0x08 Node, +0x20 StateNode)
    private static nint s_ffNodeBefore, s_ffStateBefore;
    private static bool s_longOk; // this ending's second rider got the full ride
    private static Dictionary<nint, string>? s_stateNames;

    // 2026-12-17: calling GetStateName/GotoState through ProcessEvent does not work in Origins (always None), so the
    // state is read from the object's state frame (Rocksteady's StateObject.StateFrame), found with the debug "sframe"
    // command: +0x08 the current node, +0x0C the object itself, +0x20 the current state (e.g. MPawnVillainFirefly:InAir).
    private static nint FrameOf(GameObject o)
    {
        if (o is not StateObject so)
        {
            return 0;
        }
        var frame = so.StateFrame;
        // sanity check: the frame must point back at the object
        return frame != 0 && System.Runtime.InteropServices.Marshal.ReadIntPtr(frame + 0x0C) == o.Ptr ? frame : 0;
    }

    private static string StateName(nint state)
    {
        if (state == 0)
        {
            return "None";
        }
        s_stateNames ??= Game.FindObjects<Field>().Where(f => f.Class.Name.ToString() == "State").GroupBy(f => f.Ptr).ToDictionary(g => g.Key, g => g.First().Name.ToString());
        return s_stateNames.TryGetValue(state, out var n) ? n : $"?{state:X}";
    }

    private static string SafeState(GameObject o)
    {
        try
        {
            var frame = FrameOf(o);
            return frame == 0 ? "? (no state frame)" : StateName(System.Runtime.InteropServices.Marshal.ReadIntPtr(frame + 0x20));
        }
        catch (Exception e)
        {
            return $"? ({e.GetType().Name})";
        }
    }

    private static MPawnVillainFirefly? FindFirefly()
    {
        if (s_firefly != null && s_firefly.IsValid)
        {
            return s_firefly;
        }
        foreach (var ff in Game.FindObjects<MPawnVillainFirefly>())
        {
            if (ff != null && ff.IsValid && !ff.ToString().Contains("Default__"))
            {
                return s_firefly = ff;
            }
        }
        return null;
    }

    private static List<(object O, PropertyInfo P, object? V)> Snap(MPawnVillainFirefly? ff)
    {
        var list = new List<(object O, PropertyInfo P, object? V)>();
        if (ff == null)
        {
            return list;
        }
        object? beh = null;
        try
        {
            beh = ff.GetFireflyBehaviour();
        }
        catch
        {
            // pawn only
        }
        foreach (var o in new object?[] { ff, beh })
        {
            if (o == null)
            {
                continue;
            }
            foreach (var p in o.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var pt = p.PropertyType;
                var ns = p.DeclaringType?.Namespace;
                // 21:29 run: no bool/int/byte/enum field changed, so structs (transition ids, vectors) and object
                // references (PlayerPawn, hang point, current move...) are read too, from every SDK class.
                if (!p.CanRead || !p.CanWrite || p.GetIndexParameters().Length > 0 || ns == null || !ns.StartsWith("BmSDK.") ||
                    !(pt.IsPrimitive || pt.IsEnum || (pt.IsValueType && !pt.IsGenericType) || typeof(GameObject).IsAssignableFrom(pt)))
                {
                    continue;
                }
                try
                {
                    list.Add((o, p, p.GetValue(o)));
                }
                catch
                {
                    // unreadable field
                }
            }
        }
        return list;
    }

    private static string Short(object? v)
    {
        var s = v switch { null => "none", GameObject g => g.Name.ToString(), _ => v.ToString() ?? "?" };
        return s.Length > 80 ? s.Substring(0, 80) + "..." : s;
    }

    private static void NoteFirstStart()
    {
        s_firstChanged = new();
        var names = new List<string>();
        foreach (var (o, p, v) in s_snapBefore)
        {
            object? now;
            try
            {
                now = p.GetValue(o);
            }
            catch
            {
                continue;
            }
            if (!Equals(now, v))
            {
                s_firstChanged.Add((o, p, v));
                names.Add($"{o.GetType().Name}.{p.Name} {Short(v)} -> {Short(now)}");
            }
        }
        Log($"FireflyEnd: long path: the first rider's start changed {s_firstChanged.Count} of Firefly's {s_snapBefore.Count} fields: {string.Join(", ", names.Take(80))}");
    }
    private static readonly int[] s_restartStage = new int[4]; // 1: finish the ride, 2: start it again
    private static readonly RSpecialMoveConfig?[] s_restartCfg = new RSpecialMoveConfig?[4];
    private static readonly RPawnPlayer.FEnvironmentSpecialMoveLocator[] s_restartLoc = new RPawnPlayer.FEnvironmentSpecialMoveLocator[4];
    private static readonly bool[] s_restarting = new bool[4];

    private static void Restarts()
    {
        for (var i = 0; i < 4; i++)
        {
            var stage = s_restartStage[i];
            if (stage == 0)
            {
                continue;
            }
            try
            {
                if (stage == 1)
                {
                    if (!s_riders.TryGetValue(i, out var m) || m == null || !m.IsValid)
                    {
                        Log($"FireflyEnd: sync: P{i + 1}'s ride is already over; not restarted");
                        s_restartStage[i] = 0;
                        continue;
                    }
                    s_restartCfg[i] = m.Config as RSpecialMoveConfig;
                    s_restartLoc[i] = m.CurrentMoveLocator;
                    Log($"FireflyEnd: sync: restarting P{i + 1}'s ride ({Ids(m)}, move {s_restartCfg[i]?.Name.ToString() ?? "none"}): finishing it");
                    s_restarting[i] = true;
                    m.FinishSpecialMove();
                    s_restartStage[i] = 2;
                    continue;
                }
                s_restartStage[i] = 0;
                var pawn = PawnOf(i) as RPawnPlayer;
                if (pawn == null || s_restartCfg[i] == null)
                {
                    Log($"FireflyEnd: sync: P{i + 1} has no pawn or move to restart");
                    continue;
                }
                pawn.TriggerSpecialMove(s_restartCfg[i]!, s_restartLoc[i], false);
                Log($"FireflyEnd: sync: asked to start P{i + 1}'s ride again{(s_riders.TryGetValue(i, out var r) ? $" ({Ids(r)})" : " (no ride started)")}");
            }
            catch (Exception e)
            {
                Log($"FireflyEnd: sync: restarting P{i + 1}'s ride failed at step {stage}: {e.GetType().Name}: {e.Message}");
                s_restartStage[i] = 0;
            }
            finally
            {
                if (s_restartStage[i] == 0)
                {
                    s_restarting[i] = false;
                }
            }
        }
    }
    private static string Ids(MSpecialMoveInstance_HangOnFireFly m)
    {
        try
        {
            return $"first {m.bIsFirstCounter}, second {m.bIsSecondCounter}, rider anim {m.BatmanTransitionId}, Firefly anim {m.FireFlyTransitionId}, ref {m.RefPosition}";
        }
        catch
        {
            return "?";
        }
    }

    private static int s_wonBy = -1; // the first player to win the ride this ending
    private static long s_wonAt;

    private static bool OneRider => Opt("firefly_one_rider");

    private static int RiderIndex(MSpecialMoveInstance_HangOnFireFly m)
    {
        try
        {
            return IndexOf(m.Player);
        }
        catch
        {
            return -1;
        }
    }

    private static void Forget(MSpecialMoveInstance_HangOnFireFly m)
    {
        var i = RiderIndex(m);
        if (i >= 0 && s_riders.TryGetValue(i, out var r) && ReferenceEquals(r, m))
        {
            s_riders.Remove(i);
            s_rideEnd[i] = Environment.TickCount64;
        }
        if (s_riders.Count == 0 && s_wonBy >= 0 && Environment.TickCount64 - s_wonAt > 60000)
        {
            s_wonBy = -1;
        }
    }

    private static void EndRide(int i, string why)
    {
        if (!s_riders.TryGetValue(i, out var m))
        {
            return;
        }
        s_riders.Remove(i);
        s_rideEnd[i] = Environment.TickCount64;
        try
        {
            Log($"FireflyEnd: ending P{i + 1}'s ride: {why}");
            s_ended.Add(m.Ptr);
            // 2026-12-11: CancelSpecialMove(null) did not stop the ride (its counters, grenade and win came 15 s later).
            m.FinishSpecialMove();
        }
        catch (Exception e)
        {
            Log($"FireflyEnd: ending P{i + 1}'s ride failed: {e.GetType().Name}: {e.Message}");
        }
        if (i > 0)
        {
            s_bringBackFrom[i] = Environment.TickCount64 + 1000;
            s_bringBackTries[i] = 40;
        }
    }

    [Redirect(typeof(MSpecialMoveInstance_HangOnFireFly), nameof(MSpecialMoveInstance_HangOnFireFly.TriggerSpecialMove))]
    private static void HangStart(MSpecialMoveInstance_HangOnFireFly self, RPawnPlayer.FEnvironmentSpecialMoveLocator loc)
    {
        var i = RiderIndex(self);
        var isFirst = s_riders.Count == 0 && !(i >= 0 && s_restarting[i]);
        if (i >= 0)
        {
            if (s_riders.Count == 0)
            {
                s_wonBy = -1; // a new ending (or a retry after a game over)
                s_lead = i;
                s_winRepeats = 0;
            }
            s_syncTo[i] = -1;
            if (s_restarting[i])
            {
                s_lead = i;
            }
            else if (SyncOn && s_lead >= 0 && s_lead != i && s_riders.ContainsKey(s_lead) &&
                Environment.TickCount64 - s_rideStart[s_lead] < 1500)
            {
                s_syncTo[i] = s_lead;
            }
            s_ended.Remove(self.Ptr);
            s_riders[i] = self;
            s_rideStart[i] = Environment.TickCount64;
            s_rideEnd[i] = 0;
            s_rideState[i] = "";
        }
        Log($"FireflyEnd: hang on Firefly starts ({MoveWho(self)}; {s_riders.Count} riding{(i >= 0 && s_syncTo[i] >= 0 ? $", kept in step with P{s_syncTo[i] + 1}" : "")}; before: {Ids(self)})");

        // 2026-12-17 (bytecode of MSpecialMoveInstance_HangOnFireFly.TriggerSpecialMove, read in game):
        //     if (!Firefly.IsInState('RollerCoaster')) { Firefly.GotoState('RollerCoaster'); GotoState('Path1'); }
        //     else GotoState('SecondChanceGrappling');
        // So a second rider gets the short "second chance" ride only because Firefly is already in RollerCoaster. With
        // firefly_long_path, Firefly's state from before the first rider's start is noted, and just before a synced second
        // rider's start (or the lead's restart) Firefly's state frame is pointed back at that state, so the ride's own
        // code runs its normal GotoState('RollerCoaster') (his flight starts over) and puts the rider on Path1, the full
        // ride. Only Firefly's two state words are touched, and only when the frame checks out and reads RollerCoaster.
        if (isFirst && LongPath)
        {
            var ff = FindFirefly();
            var frame = ff != null ? FrameOf(ff) : 0;
            s_ffNodeBefore = frame != 0 ? System.Runtime.InteropServices.Marshal.ReadIntPtr(frame + 0x08) : 0;
            s_ffStateBefore = frame != 0 ? System.Runtime.InteropServices.Marshal.ReadIntPtr(frame + 0x20) : 0;
            s_longOk = false;
            Log($"FireflyEnd: long path: Firefly's state before the first ride: {(frame != 0 ? StateName(s_ffStateBefore) : "? (no state frame)")}");
        }
        // a lead's restart only puts Firefly back when the second rider really got the full ride (s_longOk); otherwise the
        // old fallback stands: the lead restarts onto the same short ride as the second rider
        else if (i >= 0 && LongPath && (s_syncTo[i] >= 0 || (s_restarting[i] && s_longOk)) && s_ffStateBefore != 0)
        {
            var ff = FindFirefly();
            var frame = ff != null ? FrameOf(ff) : 0;
            var now = frame != 0 ? System.Runtime.InteropServices.Marshal.ReadIntPtr(frame + 0x20) : 0;
            if (frame != 0 && StateName(now) == "RollerCoaster" && StateName(s_ffStateBefore) != "RollerCoaster")
            {
                try
                {
                    System.Runtime.InteropServices.Marshal.WriteIntPtr(frame + 0x08, s_ffNodeBefore);
                    System.Runtime.InteropServices.Marshal.WriteIntPtr(frame + 0x20, s_ffStateBefore);
                    Log($"FireflyEnd: long path: Firefly's state pointed back from RollerCoaster to {SafeState(ff!)} for P{i + 1}'s start");
                }
                catch (Exception e)
                {
                    Log($"FireflyEnd: long path: putting Firefly back failed: {e.GetType().Name}: {e.Message}");
                }
            }
            else
            {
                Log($"FireflyEnd: long path: Firefly left as he is for P{i + 1}'s start (state {(frame != 0 ? StateName(now) : "? (no state frame)")})");
            }
        }
        self.TriggerSpecialMove(loc);
        if (i >= 0 && LongPath)
        {
            var ff = FindFirefly();
            Log($"FireflyEnd: long path: after P{i + 1}'s start: rider state {SafeState(self)}, Firefly state {(ff != null ? SafeState(ff) : "?")}");
        }

        if (i >= 0)
        {
            Log($"FireflyEnd: P{i + 1}'s ride after its start: {Ids(self)}");
            var lead = s_syncTo[i];
            if (lead >= 0)
            {
                bool shortRide;
                try
                {
                    shortRide = self.bIsFirstCounter;
                }
                catch
                {
                    shortRide = true;
                }
                if (LongPath && !shortRide)
                {
                    // Firefly's flight started over with this rider; a lead more than 0.2 s ahead is restarted too
                    // (its restart puts Firefly back the same way, so it also gets the full ride)
                    s_longOk = true;
                    // 2026-12-17 (user: up to 4 players): every rider already on (not just the lead) who started more
                    // than 0.2 s before this one is restarted, since this start set Firefly's flight back to its beginning
                    var gap = s_rideStart[i] - s_rideStart[lead];
                    var restarted = new List<string>();
                    foreach (var k in s_riders.Keys)
                    {
                        if (k != i && !s_restarting[k] && s_restartStage[k] == 0 && s_rideStart[i] - s_rideStart[k] > 200)
                        {
                            s_restartStage[k] = 1;
                            restarted.Add($"P{k + 1}");
                        }
                    }
                    Log($"FireflyEnd: long path: P{i + 1} got the full ride, like P{lead + 1} ({gap} ms later){(restarted.Count > 0 ? $"; restarting {string.Join(", ", restarted)} to keep everyone together" : "")}");
                }
                else
                {
                    Log($"FireflyEnd: long path: P{i + 1} got the short ride{(LongPath ? "" : " (firefly_long_path is off)")}; restarting P{lead + 1}'s ride so both ride together");
                    if (s_restartStage[lead] == 0)
                    {
                        s_restartStage[lead] = 1; // next frame
                    }
                }
            }
        }
    }
    [Redirect(typeof(MSpecialMoveInstance_HangOnFireFly), nameof(MSpecialMoveInstance_HangOnFireFly.FinishSpecialMove))]
    private static void HangFinish(MSpecialMoveInstance_HangOnFireFly self)
    {
        Log($"FireflyEnd: hang on Firefly finished ({MoveWho(self)})");
        Forget(self);
        self.FinishSpecialMove();
    }

    [Redirect(typeof(MSpecialMoveInstance_HangOnFireFly), nameof(MSpecialMoveInstance_HangOnFireFly.CancelSpecialMove))]
    private static void HangCancel(MSpecialMoveInstance_HangOnFireFly self, RSpecialMoveConfig next)
    {
        Log($"FireflyEnd: hang on Firefly cancelled for {next?.Name.ToString() ?? "none"} ({MoveWho(self)})");
        Forget(self);
        self.CancelSpecialMove(next);
    }

    [Redirect(typeof(MSpecialMoveInstance_HangOnFireFly), nameof(MSpecialMoveInstance_HangOnFireFly.LoseRollerCoaster))]
    private static void HangLose(MSpecialMoveInstance_HangOnFireFly self)
    {
        var i = RiderIndex(self);
        Log($"FireflyEnd: hang on Firefly lost ({MoveWho(self)})");
        if (OneRider && i >= 0 && (s_wonBy >= 0 || s_riders.Count > 1))
        {
            EndRide(i, s_wonBy >= 0 ? $"P{s_wonBy + 1} already won (ignored)" : "another player is still riding (no game over)");
            return;
        }
        self.LoseRollerCoaster();
    }

    [Redirect(typeof(MSpecialMoveInstance_HangOnFireFly), nameof(MSpecialMoveInstance_HangOnFireFly.WinRollerCoaster))]
    private static void HangWin(MSpecialMoveInstance_HangOnFireFly self)
    {
        var i = RiderIndex(self);
        if (OneRider && (s_ended.Contains(self.Ptr) || (i >= 0 && s_wonBy >= 0 && s_wonBy != i)))
        {
            // 2026-12-11: a blocked win is asked again every frame (215 times in 1.4 s), so it is finished, once, and the
            // repeats are only counted.
            if (s_winRepeats++ == 0)
            {
                Log($"FireflyEnd: hang on Firefly won ({MoveWho(self)}) after P{s_wonBy + 1} already won: ignored (no second end cutscene), ride finished");
                s_ended.Add(self.Ptr);
                s_riders.Remove(i);
                try
                {
                    self.FinishSpecialMove();
                }
                catch (Exception e)
                {
                    Log($"FireflyEnd: finishing the ignored ride failed: {e.GetType().Name}: {e.Message}");
                }
            }
            else if (s_winRepeats == 2 || s_winRepeats % 100 == 0)
            {
                Log($"FireflyEnd: ignored win asked again ({s_winRepeats} times)");
            }
            return;
        }
        Log($"FireflyEnd: hang on Firefly won ({MoveWho(self)})");
        s_wonBy = i;
        s_wonAt = Environment.TickCount64;
        self.WinRollerCoaster();
        if (OneRider && i >= 0)
        {
            foreach (var k in new List<int>(s_riders.Keys))
            {
                if (k != i) EndRide(k, $"P{i + 1} won the ride; the end cutscenes are P{i + 1}'s");
            }
        }
    }
    [Redirect(typeof(MSpecialMoveInstance_PullDownFirefly), nameof(MSpecialMoveInstance_PullDownFirefly.TriggerSpecialMove))]
    private static void PullStart(MSpecialMoveInstance_PullDownFirefly self, RPawnPlayer.FEnvironmentSpecialMoveLocator loc)
    {
        Log($"FireflyEnd: pull down Firefly starts ({MoveWho(self)}; {FireflyAt(self.Firefly as MPawnVillainFirefly)})");
        self.TriggerSpecialMove(loc);
    }

    [Redirect(typeof(MSpecialMoveInstance_PullDownFirefly), nameof(MSpecialMoveInstance_PullDownFirefly.FinishSpecialMove))]
    private static void PullFinish(MSpecialMoveInstance_PullDownFirefly self)
    {
        Log($"FireflyEnd: pull down Firefly finished ({MoveWho(self)})");
        self.FinishSpecialMove();
    }

    [Redirect(typeof(MSpecialMoveInstance_PullDownFirefly), nameof(MSpecialMoveInstance_PullDownFirefly.CancelSpecialMove))]
    private static void PullCancel(MSpecialMoveInstance_PullDownFirefly self, RSpecialMoveConfig next)
    {
        Log($"FireflyEnd: pull down Firefly cancelled for {next?.Name.ToString() ?? "none"} ({MoveWho(self)})");
        self.CancelSpecialMove(next);
    }

    [Redirect(typeof(MPawnVillainFirefly), nameof(MPawnVillainFirefly.SetupPlayerGrapplePoint))]
    private static void GrapplePoint(MPawnVillainFirefly self)
    {
        Log($"FireflyEnd: Firefly sets up the player's grapple point ({FireflyAt(self)}){Players()}");
        self.SetupPlayerGrapplePoint();
        if (LongPath)
        {
            // build the state-name table now (a second before anyone can grab), not at the moment of the grab
            try
            {
                Log($"FireflyEnd: long path: Firefly's state now {SafeState(self)}");
            }
            catch
            {
                // logging only
            }
        }
    }
}
