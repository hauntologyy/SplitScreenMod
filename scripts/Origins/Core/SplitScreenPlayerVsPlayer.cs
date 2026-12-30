// Players can punch and kick each other (2026-12-13, user: as in the Asylum co-op mod). A hit staggers the other player
// (the game's own hit reaction, RCombatMove_BatmanHit) and, by default, does no damage.
// The game's strikes can only target enemies, so the hit is added on top:
//  - A strike is spotted from OnTick: the pawn's CombatMove becomes an RCombatMove_BatmanStrike, or the same move starts
//    a new strike animation (a combo).
//  - The game's own FindStrikeTarget is asked whether an enemy is in reach. Enemies always come first; only when there is
//    none, and another player is right in front (within 350 units, 60 degrees either side, about the same height), is
//    that player hit, at the strike's contact time.
//  - The hit goes through the victim's DamagedBy with RDmgType_Strike, the way an enemy's punch reaches a player. Health
//    and armour are put back straight after unless players_hit_damage is above 0.
// Ported from Arkham City 2026-12-13 (confirmed there; not yet tested in Origins). Dead ends: TakeDamage from another player is ignored outright, Stunned() only shakes the
// camera, a FindStrikeTarget redirect never fired, and TimeSinceLastStrikeRequest doesn't reset on a strike.
// mod.toml: players_can_hit_each_other = false turns it off; players_hit_damage = health taken per hit (0 = stagger only).
// Lines start with "PvP:".
using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen;

[Script]
public sealed class SplitScreenPlayerVsPlayer : Script
{
    private const float Reach = 350f;
    private const float MinFacingDot = 0.5f; // 60 degrees either side
    private const long DefaultLandDelayMs = 250;
    private const long PerTargetCooldownMs = 300;
    private static int s_logs;

    private sealed record PendingHit(Pawn Attacker, Pawn Target, long At, string Who);

    private static readonly List<PendingHit> s_pending = new();
    private static readonly Dictionary<IntPtr, long> s_lastHit = new();
    private static readonly Dictionary<int, (IntPtr Move, IntPtr Anim)> s_lastStrike = new();

    private static void Log(string s)
    {
        if (s_logs++ < 100)
        {
            ModLog.Write("PvP: " + s);
        }
    }

    private static object? Option(string key)
    {
        try
        {
            return SplitScreen.Instance.Options.TryGetValue(key, out var v) ? v : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool On
    {
        get
        {
            try
            {
                var v = Option("players_can_hit_each_other");
                return Game.GetEngine().GamePlayers.Count > 1 && (v == null || Convert.ToBoolean(v));
            }
            catch
            {
                return false;
            }
        }
    }

    private static int Damage
    {
        get
        {
            try
            {
                var v = Option("players_hit_damage");
                return v == null ? 0 : Math.Max(0, Convert.ToInt32(v)); // 0 (default) = stagger only, no damage
            }
            catch
            {
                return 0;
            }
        }
    }

    // "P2" etc. for a player's pawn, "" for anything else.
    private static string PlayerOf(Pawn? p)
    {
        if (p == null)
        {
            return "";
        }
        var gp = Game.GetEngine().GamePlayers;
        for (var i = 0; i < gp.Count; i++)
        {
            if (gp[i]?.Actor?.Pawn?.Ptr == p.Ptr)
            {
                return $"P{i + 1}";
            }
        }
        return "";
    }

    private static bool CanBeHit(Pawn me, Pawn target) =>
        target.Ptr != me.Ptr && target.Health > 0 && PlayerOf(target).Length > 0
        && (target.Controller is not PlayerController pc || !pc.bCinematicMode);

    public override void OnTick()
    {
        if (On)
        {
            WatchStrikes();
        }
        if (s_pending.Count > 0)
        {
            LandHits();
        }
    }

    private static void WatchStrikes()
    {
        var gp = Game.GetEngine().GamePlayers;
        for (var i = 0; i < gp.Count; i++)
        {
            try
            {
                if (gp[i]?.Actor is not RPlayerControllerCombat pc || pc.Pawn is not RPawnPlayerCombat me
                    || me.CombatMove is not RCombatMove_BatmanStrike move)
                {
                    s_lastStrike.Remove(i); // not striking: the next strike always counts, even with the same animation
                    continue;
                }
                var key = (move.Ptr, move.StrikeAnimSequence?.Ptr ?? IntPtr.Zero);
                if (s_lastStrike.TryGetValue(i, out var last) && last == key)
                {
                    continue; // the same strike as last tick
                }
                s_lastStrike[i] = key;
                if (pc.bCinematicMode)
                {
                    continue;
                }
                var dir = me.Rotation.ToDirection();
                if (pc.FindStrikeTarget(dir, move.StrikeDmgType ?? pc.GetQuickStrikeDamageType()) != null)
                {
                    continue; // an enemy is in reach: the game's own strike handles it
                }
                var contact = move.StrikeContactTime;
                QueueHitOnOtherPlayer(me, dir, contact > 0.05f && contact < 1f ? (long)(contact * 1000) : DefaultLandDelayMs);
            }
            catch (Exception e)
            {
                Log($"P{i + 1} strike check failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private static void QueueHitOnOtherPlayer(Pawn me, Vector3 facing, long delayMs)
    {
        var dir = new Vector3(facing.X, facing.Y, 0);
        if (dir.LengthSquared() < 0.01f)
        {
            return;
        }
        dir = Vector3.Normalize(dir);
        Pawn? best = null;
        var bestDist = Reach;
        var gp = Game.GetEngine().GamePlayers;
        for (var i = 0; i < gp.Count; i++)
        {
            if (gp[i]?.Actor?.Pawn is not Pawn other || !CanBeHit(me, other))
            {
                continue;
            }
            var to = other.Location - me.Location;
            var flat = new Vector3(to.X, to.Y, 0);
            var dist = flat.Length();
            if (dist > bestDist || dist < 1f || MathF.Abs(to.Z) > 150f || Vector3.Dot(flat / dist, dir) < MinFacingDot)
            {
                continue;
            }
            best = other;
            bestDist = dist;
        }
        var now = Environment.TickCount64;
        if (best != null && (!s_lastHit.TryGetValue(best.Ptr, out var lastHit) || now - lastHit >= PerTargetCooldownMs))
        {
            s_lastHit[best.Ptr] = now;
            s_pending.Add(new PendingHit(me, best, now + delayMs, $"{PlayerOf(me)} -> {PlayerOf(best)}"));
        }
    }

    private static void LandHits()
    {
        var now = Environment.TickCount64;
        for (var i = s_pending.Count - 1; i >= 0; i--)
        {
            var h = s_pending[i];
            if (now < h.At)
            {
                continue;
            }
            s_pending.RemoveAt(i);
            try
            {
                var target = h.Target;
                var attacker = h.Attacker;
                if (!target.IsValid || !attacker.IsValid || !CanBeHit(attacker, target)
                    || Vector3.Distance(attacker.Location, target.Location) > Reach * 1.5f
                    || target is not RPawnPlayerCombat victim || attacker is not RPawnCombat attackerCombat)
                {
                    continue; // moved away or can't be hit now
                }

                var health = target.Health;
                int[]? armour = null;
                if (target is RPawnPlayer ap)
                {
                    var lv = ap.CurrentArmourLevels;
                    armour = new int[lv.Count];
                    for (var k = 0; k < armour.Length; k++)
                    {
                        armour[k] = lv[k];
                    }
                }

                var push = target.Location - attacker.Location;
                push.Z = 0;
                var damage = Damage;
                var info = new RPawnCombat.FDamageInfo();
                info.Attacker = attackerCombat;
                info.DamageType = Class.FindByManagedType(typeof(RDmgType_Strike));
                info.DamageAmount = Math.Max(1, damage);
                info.Impulse = push.LengthSquared() > 1 ? Vector3.Normalize(push) * 20000f : default;
                info.DamageOrigin = attacker.Location;
                info.bCanBeBlocked = false;
                victim.DamagedBy(info);

                if (damage == 0 && target.IsValid)
                {
                    // Stagger only: put back what the hit took.
                    target.Health = health;
                    if (armour != null && target is RPawnPlayer rp)
                    {
                        for (var k = 0; k < armour.Length; k++)
                        {
                            if (rp.CurrentArmourLevels[k] != armour[k])
                            {
                                rp.SetArmourCurrent((RPawnPlayer.EArmourType)k, armour[k]);
                            }
                        }
                    }
                }
                Log($"{h.Who}: hit (damage {damage})");
            }
            catch (Exception e)
            {
                Log($"{h.Who}: hit failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }
}
