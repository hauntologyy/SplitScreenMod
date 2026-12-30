using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using Etkramer.SplitScreen.World;

namespace Etkramer.SplitScreen.Characters;

// Robin's zip kick claw also works on what Batman pulls with the Batclaw: vent grates, pull points, rafts and pickups that
// can be fetched with it. It stays the zip kick on enemies.
//
// RRobinBatClaw is an RHarpoonGun (the Batclaw's class) and Robin already has the grate-opening move; only two of its
// functions are cut down to enemies. UpdateTarget looks for villains only, and StartPullMove ends in the "missed" move for
// anything else. Both keep Robin's version for enemies and use the Batclaw's for puzzle objects.
//
// CheckAutoTarget is not hooked although that is where the game filters targets: it has out parameters, and hooks on those
// have broken game logic before. The puzzle objects are looked for here instead, and the Batclaw's own UpdateHarpoonTarget
// decides whether one can be pulled and where the claw lands.
//
// Ported from the City mod 2026-12-24 (there: lock-on confirmed). Deathstroke's and Ninja Bruce's claws need none of this:
// theirs keep the Batclaw's own targeting and pulling. Pull points' move: SplitScreenStoryGadgets.LendPullMove.
//
// [options] robin_claw_puzzles = true
internal static unsafe class SplitScreenZipClaw
{
    private const float AimDegrees = 15f;
    private const float QuickDegrees = 20f; // the Batclaw's own angle for quick shots at objects
    private const long RescanMs = 2000;

    // The SDK's methods are virtual, so calling the Batclaw's version on Robin's claw would come back to Robin's.
    private static readonly delegate*<RHarpoonGun, bool, bool> BaseUpdateHarpoonTarget =
        (delegate*<RHarpoonGun, bool, bool>)Base(nameof(RHarpoonGun.UpdateHarpoonTarget));
    private static readonly delegate*<RHarpoonGun, void> BaseStartPullMove =
        (delegate*<RHarpoonGun, void>)Base(nameof(RHarpoonGun.StartPullMove));

    private static readonly List<Actor> s_puzzles = new();
    private static long s_nextScan;
    private static int s_gen = -1;
    private static int s_logs;
    private static bool s_ran;
    private static int s_count = -1;
    private static string s_lastMiss = "";
    private static readonly HashSet<string> s_missing = new();

    private static IntPtr Base(string method) => typeof(RHarpoonGun).GetMethod(method)!.MethodHandle.GetFunctionPointer();

    private static bool Enabled => SplitScreenStoryGadgets.Option("robin_claw_puzzles", "true") != "false";

    private static void Log(string msg)
    {
        if (s_logs++ < 150)
        {
            ModLog.Write($"ZipClaw: {msg}");
        }
    }

    internal static void UpdateTarget(RRobinBatClaw self)
    {
        self.UpdateTarget();
        // MustAutoTarget = the quick shot. Like the Batclaw's, it takes objects too, except in a fight.
        var quick = self.MustAutoTarget;
        if (!s_ran)
        {
            s_ran = true;
            Log("targeting runs");
        }
        if (self.HarpoonTarget != null || !Enabled)
        {
            return;
        }

        try
        {
            if (quick && self.GetPC() is { } pc && pc.IsInCombat())
            {
                return;
            }
            FindPuzzleTarget(self, quick);
        }
        catch (Exception e)
        {
            self.HarpoonTarget = null;
            Log($"targeting failed: {e.GetType().Name}: {e.Message}");
        }
    }

    internal static void StartPullMove(RRobinBatClaw self)
    {
        var target = self.HarpoonTarget;
        if (target == null || target is RPawn || !Enabled)
        {
            self.StartPullMove();
            return;
        }

        if (target is RHarpoonTriggerBase && self.HarpoonDragTriggerMove == null)
        {
            Log($"no pull move for {target.Name}; it is let go");
            self.HarpoonTarget = null;
            self.StartPullMove();
            return;
        }

        Log($"pulling {target.Name} ({target.GetType().Name})");
        BaseStartPullMove(self);
    }

    private static void FindPuzzleTarget(RRobinBatClaw claw, bool quick)
    {
        if (claw.Owner is not RPawnPlayer owner)
        {
            return;
        }

        Rescan();
        // From the camera, along the middle of this player's own view. The gadget's GetAutoTargetOrigin was used first and
        // refused trophies the player was aiming at (2026-12-24).
        if (owner.Controller is not RPlayerController { PlayerCamera: { } camera })
        {
            return;
        }
        var eye = camera.CameraCache.POV.Location;
        // ToDirection, not own maths: Rotator.Yaw and Pitch are in degrees, not Unreal's units. Read as units, the claw looked
        // in one fixed direction wherever Robin aimed (2026-12-24).
        var aim = camera.CameraCache.POV.Rotation.ToDirection();
        var chest = owner.Location + new Vector3(0f, 0f, 50f);

        // nearest to the middle of the view first
        var minDot = MathF.Cos((quick ? QuickDegrees : AimDegrees) * MathF.PI / 180f);
        var inView = new List<(float Dot, Actor Actor)>();
        foreach (var actor in s_puzzles)
        {
            if (!actor.IsValid || actor.bDeleteMe)
            {
                continue;
            }
            // loose first check on the actor's own position; the exact one below uses the spot the claw would hit
            var to = actor.Location - eye;
            var distance = to.Length();
            if (distance < 1f || distance > claw.HarpoonRange + 1000f)
            {
                continue;
            }
            var dot = Vector3.Dot(to / distance, aim);
            if (dot > 0.8f)
            {
                inView.Add((dot, actor));
            }
        }

        var miss = "";
        foreach (var (_, actor) in inView.OrderByDescending(x => x.Dot).Take(6))
        {
            claw.HarpoonTarget = actor;
            var why = "the Batclaw's rules refuse it";
            if (Ready(actor, claw) && BaseUpdateHarpoonTarget(claw, false))
            {
                var spot = claw.HarpoonTargetPos[0];
                var to = spot - eye;
                var distance = to.Length();
                var dot = distance > 1f ? Vector3.Dot(to / distance, aim) : 0f;
                var reach = (spot - chest).Length();
                if (reach > claw.HarpoonRange)
                {
                    why = $"too far ({reach:0} of {claw.HarpoonRange:0})";
                }
                else if (dot < minDot)
                {
                    why = $"not in the middle of the view ({MathF.Acos(Math.Clamp(dot, -1f, 1f)) * 180f / MathF.PI:0} degrees off, {reach:0} away)";
                }
                // stop short of the target, which would block the line itself
                else if (!Clear(owner, eye, spot) && !Clear(owner, chest, spot))
                {
                    why = "something is in the way";
                }
                else
                {
                    if (s_lastMiss != actor.Name.ToString())
                    {
                        s_lastMiss = actor.Name.ToString();
                        Log($"aiming at {actor.Name} ({actor.GetType().Name}), {(quick ? "quick shot" : "aimed")}");
                    }
                    return;
                }
            }
            miss = miss.Length > 0 ? miss : $"{actor.Name} ({actor.GetType().Name}): {why.Split('(')[0].Trim()}|{why}";
            claw.HarpoonTarget = null;
        }

        // said once per object and reason, so a test log shows why a target was refused
        if (miss.Length > 0 && s_lastMiss != miss.Split('|')[0])
        {
            s_lastMiss = miss.Split('|')[0];
            Log($"no target; nearest is {miss.Split('|')[0].Split(": ")[0]}: {miss.Split('|')[1]}");
        }

        // nothing: clear the positions the failed tries left behind
        BaseUpdateHarpoonTarget(claw, false);
    }

    private static bool Clear(RPawnPlayer owner, Vector3 from, Vector3 spot)
    {
        var to = spot - from;
        var distance = MathF.Max(1f, to.Length());
        return owner.FastTrace(spot - to / distance * MathF.Min(40f, distance * 0.5f), from, default, false);
    }

    // A class no loaded level uses may not exist yet.
    private static void Find<T>(Func<T, bool> wanted) where T : Actor
    {
        try
        {
            s_puzzles.AddRange(Game.FindObjects<T>().Where(a => a.IsValid && wanted(a)));
        }
        catch (Exception e)
        {
            if (s_missing.Add(typeof(T).Name))
            {
                Log($"no {typeof(T).Name} here: {e.GetType().Name}");
            }
        }
    }

    // Origins: grates, pipe covers, breakable walls and pull-down objects say themselves whether they can be pulled now.
    private static bool Ready(Actor actor, RHarpoonGun claw)
    {
        switch (actor)
        {
            case RRemoveableGrate grate: return grate.IsHarpoonable(claw);
            case RBatclawPipeCover cover: return cover.IsHarpoonable(claw);
            case MPullAndBreakActor pull: return pull.IsHarpoonable(claw);
            case MBreakableWallHarpoonTrigger wall: return wall.IsHarpoonable(claw);
            default: return true;
        }
    }

    // Runs only while Robin aims the claw.
    private static void Rescan()
    {
        var now = Environment.TickCount64;
        if (now < s_nextScan && s_gen == SplitScreenWorldGate.Generation)
        {
            return;
        }
        s_nextScan = now + RescanMs;
        s_gen = SplitScreenWorldGate.Generation;
        s_puzzles.Clear();
        Find<RRemoveableGrate>(_ => true);
        Find<RBatclawPipeCoverBase>(_ => true);
        Find<RHarpoonTriggerBase>(t => !t.bDeleteing);
        Find<RFloatingRaft>(_ => true);
        Find<RPickupBase>(p => p.bCanBeHarpooned);
        Find<MPullAndBreakActorBase>(_ => true);
        if (s_count != s_puzzles.Count)
        {
            s_count = s_puzzles.Count;
            Log($"{s_count} objects nearby or loaded can be pulled, {s_puzzles.Count(a => a is RPickup_Riddler)} of them Riddler trophies");
        }
    }
}

// The claw's class only loads with Robin's character package, so it is hooked on each claw as it appears (as RegenWristDart
// does for Nightwing's darts) instead of once at start-up.
[ScriptComponent(AutoAttach = true)]
sealed class ZipClawComponent : ScriptComponent<RRobinBatClaw>
{
    [ComponentRedirect(nameof(RRobinBatClaw.UpdateTarget))]
    void UpdateTarget() => SplitScreenZipClaw.UpdateTarget(Owner);

    [ComponentRedirect(nameof(RRobinBatClaw.StartPullMove))]
    void StartPullMove() => SplitScreenZipClaw.StartPullMove(Owner);
}
