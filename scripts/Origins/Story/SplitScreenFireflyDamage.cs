// Firefly's attacks hit every player (2026-12-11, user: "p2 doesn't get dealt damage from firefly blasts like batman does").
// Firefly, his fight behaviour and his attack actors each keep one player reference (PlayerPawn / Player), always P1, and
// their hit checks only look at that one. So each hit check is run again for every other player, with those references
// pointed at that player for the moment of the check, then put back:
//   - fireballs (MFireflyProjectileFlameTrail.Touch): when a fireball touches P2+, the touch is run as if that player were
//     Firefly's player;
//   - exploding projectiles and grenades (DamagePlayersInRange): run again for each other player;
//   - the lane charge / fire wall (MFireflyLaneChargeTrail.CheckHitPlayer): run again for each other player.
// Every check logs the players' health before and after ("FireflyDmg:"), so a check that does nothing shows up too.
// Option firefly_hits_all_players (default true).
using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

[Script]
public sealed class SplitScreenFireflyDamage : Script
{
    private static int s_logs;
    private static bool s_replaying;

    private static void Log(string s)
    {
        if (s_logs++ < ModLog.Cap(300))
        {
            ModLog.Write("FireflyDmg: " + s);
        }
    }

    private static bool On
    {
        get
        {
            try
            {
                return Game.GetEngine().GamePlayers.Count > 1 &&
                       (!SplitScreen.Instance.Options.TryGetValue("firefly_hits_all_players", out var v) || Convert.ToBoolean(v));
            }
            catch
            {
                return false;
            }
        }
    }

    private static RPawnPlayer? PawnOf(int i)
    {
        var e = Game.GetEngine();
        var p = i >= 0 && i < e.GamePlayers.Count ? e.GamePlayers[i]?.Actor?.Pawn as RPawnPlayer : null;
        return p != null && p.IsValid && p.Health > 0 ? p : null;
    }

    private static int IndexOf(GameObject? o)
    {
        for (var i = 0; i < 4; i++)
        {
            if (o != null && PawnOf(i) is { } p && ReferenceEquals(p, o))
            {
                return i;
            }
        }
        return -1;
    }

    private static MPawnVillainFirefly? Firefly()
    {
        foreach (var f in Game.FindObjects<MPawnVillainFirefly>())
        {
            if (f != null && f.IsValid && !f.ToString().Contains("Default__"))
            {
                return f;
            }
        }
        return null;
    }

    private static string Hp()
    {
        var s = "";
        for (var i = 0; i < 4; i++)
        {
            if (PawnOf(i) is { } p)
            {
                s += $"{(s.Length > 0 ? ", " : "")}P{i + 1} {p.Health}";
            }
        }
        return s;
    }

    // Runs `check` with Firefly's (and his behaviour's, and `trail`'s) player reference pointed at player i.
    private static void AsPlayer(int i, MFireflyLaneChargeTrail? lane, Action check)
    {
        var pawn = PawnOf(i);
        var ff = Firefly();
        if (pawn == null || ff == null)
        {
            return;
        }
        MBMBehaviour_BossFirefly? beh = null;
        try
        {
            beh = ff.GetFireflyBehaviour();
        }
        catch
        {
            // pawn only
        }
        var ffWas = ff.PlayerPawn;
        var behWas = beh?.PlayerPawn;
        var laneWas = lane?.Player;
        s_replaying = true;
        try
        {
            ff.PlayerPawn = pawn;
            if (beh != null)
            {
                beh.PlayerPawn = pawn;
            }
            if (lane != null)
            {
                lane.Player = pawn;
            }
            check();
        }
        finally
        {
            ff.PlayerPawn = ffWas;
            if (beh != null)
            {
                beh.PlayerPawn = behWas;
            }
            if (lane != null)
            {
                lane.Player = laneWas;
            }
            s_replaying = false;
        }
    }

    private static void ForOthers(string what, MFireflyLaneChargeTrail? lane, Action check)
    {
        for (var i = 1; i < 4; i++)
        {
            if (PawnOf(i) == null)
            {
                continue;
            }
            var before = Hp();
            try
            {
                AsPlayer(i, lane, check);
            }
            catch (Exception e)
            {
                Log($"{what} for P{i + 1} failed: {e.GetType().Name}: {e.Message}");
                continue;
            }
            var after = Hp();
            if (after != before)
            {
                Log($"{what} run again for P{i + 1}: health {before} -> {after}");
            }
        }
    }

    // ---------------------------------------------------------------- fireballs

    [Redirect(typeof(MFireflyProjectileFlameTrail), nameof(MFireflyProjectileFlameTrail.Touch))]
    private static void FireballTouch(MFireflyProjectileFlameTrail self, Actor other, PrimitiveComponent comp, Vector3 at, Vector3 normal)
    {
        var i = IndexOf(other);
        if (i <= 0 || s_replaying || !On)
        {
            if (i == 0)
            {
                var b = Hp();
                self.Touch(other, comp, at, normal);
                var a = Hp();
                if (a != b)
                {
                    Log($"fireball {self.Name} hit P1: health {b} -> {a}");
                }
                return;
            }
            self.Touch(other, comp, at, normal);
            return;
        }
        var before = Hp();
        AsPlayer(i, null, () => self.Touch(other, comp, at, normal));
        Log($"fireball {self.Name} touched P{i + 1}, run as Firefly's player: health {before} -> {Hp()}");
    }

    [Redirect(typeof(MFireflyProjectileFlameTrail), nameof(MFireflyProjectileFlameTrail.Explode))]
    private static void FireballExplode(MFireflyProjectileFlameTrail self, Vector3 at, Vector3 normal)
    {
        var before = Hp();
        var dist = "";
        for (var i = 0; i < 4; i++)
        {
            if (PawnOf(i) is { } p)
            {
                dist += $" P{i + 1} {Vector3.Distance(p.Location, at) / 100f:0.0} m";
            }
        }
        self.Explode(at, normal);
        Log($"fireball {self.Name} exploded (blast radius {self.BlastRadiusOuter / 100f:0.0} m, flame wall {self.bIsFlameWall}):{dist}; health {before} -> {Hp()}");
    }

    // ---------------------------------------------------------------- exploding projectiles and grenades

    [Redirect(typeof(MFireflyProjectileExploding), nameof(MFireflyProjectileExploding.DamagePlayersInRange))]
    private static void ExplodingDamage(MFireflyProjectileExploding self)
    {
        var before = Hp();
        self.DamagePlayersInRange();
        Log($"exploding projectile {self.Name} damaged players in range: health {before} -> {Hp()}");
        if (!s_replaying && On)
        {
            ForOthers($"exploding projectile {self.Name}", null, () => self.DamagePlayersInRange());
        }
    }

    [Redirect(typeof(MProjectile_FireflyGrenade), nameof(MProjectile_FireflyGrenade.DamagePlayersInRange))]
    private static void GrenadeDamage(MProjectile_FireflyGrenade self)
    {
        var before = Hp();
        self.DamagePlayersInRange();
        Log($"grenade {self.Name} damaged players in range: health {before} -> {Hp()}");
        if (!s_replaying && On)
        {
            ForOthers($"grenade {self.Name}", null, () => self.DamagePlayersInRange());
        }
    }

    // ---------------------------------------------------------------- lane charge / fire wall

    [Redirect(typeof(MFireflyLaneChargeTrail), nameof(MFireflyLaneChargeTrail.CheckHitPlayer))]
    private static void LaneCheck(MFireflyLaneChargeTrail self)
    {
        var before = Hp();
        self.CheckHitPlayer();
        var after = Hp();
        if (after != before)
        {
            Log($"lane charge {self.Name} hit Firefly's player: health {before} -> {after}");
        }
        if (!s_replaying && On)
        {
            ForOthers($"lane charge {self.Name}", self, () => self.CheckHitPlayer());
        }
    }

    [Redirect(typeof(MFireflyLaneChargeTrail), nameof(MFireflyLaneChargeTrail.HitPlayer))]
    private static void LaneHit(MFireflyLaneChargeTrail self, Vector3 at)
    {
        Log($"lane charge {self.Name} hits {(self.Player as GameObject)?.Name.ToString() ?? "none"} at {at}{(s_replaying ? " (run again for another player)" : "")}");
        self.HitPlayer(at);
    }

    // Firefly's own hit notice (logged only, to see which attacks report a hit).
    [Redirect(typeof(MPawnVillainFirefly), nameof(MPawnVillainFirefly.NotifyHitPlayer))]
    private static void NotifyHit(MPawnVillainFirefly self, Vector3 at, bool big)
    {
        Log($"Firefly hit his player {(self.PlayerPawn as GameObject)?.Name.ToString() ?? "none"} (big {big}){(s_replaying ? " (run again for another player)" : "")}");
        self.NotifyHitPlayer(at, big);
    }
}
