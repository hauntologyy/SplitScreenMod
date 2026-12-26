// 2026-12-24 (user: "adding guards for combat for if one player is hitting an enemy like doing a special takedown or in the
// middle of a strike or counter animation the other player doesn't get automatically targeted to them").
//
// Every player attack (strike, counter, beatdown, combo takedown, floor takedown...) is an RCombatMove_BatmanAttack in the
// attacker's RPawnCombat.CombatMove, and it records the enemy it is on in .Target. The game's auto-targeting only asks
// "is this enemy a valid strike target for me", so P2 could pick the thug P1 is in the middle of hitting, countering or
// taking down, and be pulled into that animation.
//
// An enemy counts as busy for a player when another player's current attack move targets it (.Target), or when the enemy
// shares that move (paired counters / takedowns are one actor on both pawns); evades excluded. Two hooks, the only ones of
// the strike path that run through script (2026-12-24 test: the IsValidTargetForStrike_* / IsValid*ForStrike checks are
// called natively and never reach a redirect):
//  - RCombatMove.CanBeTargettedByPlayer (and every override): the game's own "may a player target the enemy in this move"
//    gate, written for one Batman. A player attack move now refuses every player but its owner.
//  - RPawnPlayerCombat.SpawnStrike: the natively picked target. A busy one is swapped for the nearest other enemy the game
//    accepts (its own validity checks, called from here), preferring enemies in front; none -> strike with no target.
//    Tested 2026-12-24 (Cargo Ship, P2 Deathstroke): P2 on Thug_1, P1's strike moved to Thug_2, every time.
// Single player and enemies nobody else is on are left alone. Option busy_target_guard (default true). Call counts are
// logged every 30 s while used.
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

[Script]
public sealed class SplitScreenBusyTargetGuard : Script
{
    private static int s_logs;
    private static long s_nextReport;
    private static readonly int[] s_calls = new int[6];
    private static readonly int[] s_refused = new int[6];
    private static readonly string[] s_names = { "Cheap", "Expensive", "Close", "Facing", "SpawnStrike", "MoveCheck" };
    private static bool? s_enabled;

    private static void Log(string msg)
    {
        if (s_logs++ < ModLog.Cap(200))
        {
            ModLog.Write($"BusyTarget: {msg}");
        }
    }

    private static bool Enabled
    {
        get
        {
            if (s_enabled is { } e)
            {
                return e;
            }
            try
            {
                s_enabled = !SplitScreen.Instance.Options.TryGetValue("busy_target_guard", out var v) || Convert.ToBoolean(v);
            }
            catch
            {
                s_enabled = true;
            }
            return s_enabled.Value;
        }
    }

    public override void OnEnterGame()
    {
        base.OnEnterGame();
        s_enabled = null;
    }

    public override void OnTick()
    {
        base.OnTick();
        var now = Environment.TickCount64;
        if (now < s_nextReport)
        {
            return;
        }
        s_nextReport = now + 30000;
        if (s_calls.Sum() == 0)
        {
            return;
        }
        var parts = new List<string>();
        for (var k = 0; k < s_calls.Length; k++)
        {
            parts.Add($"{s_names[k]} {s_calls[k]}/{s_refused[k]}");
        }
        Log($"calls/refused in the last 30 s: {string.Join(", ", parts)}");
        Array.Clear(s_calls);
        Array.Clear(s_refused);
    }

    private static int IndexOfPawn(Pawn? pawn)
    {
        if (pawn == null)
        {
            return -1;
        }
        var players = Game.GetEngine().GamePlayers;
        for (var i = 0; i < players.Count; i++)
        {
            var p = players[i]?.Actor?.Pawn;
            if (p != null && p.Ptr == pawn.Ptr)
            {
                return i;
            }
        }
        return -1;
    }

    // The other player (index) whose current attack move is on this enemy, or -1.
    internal static int BusyWith(RPawnCombat asker, RPawnCombat? enemy)
    {
        if (enemy == null || !enemy.IsValid || enemy is RPawnPlayer)
        {
            return -1;
        }
        var players = Game.GetEngine().GamePlayers;
        if (players.Count < 2)
        {
            return -1;
        }
        for (var j = 0; j < players.Count; j++)
        {
            if (players[j]?.Actor?.Pawn is not RPawnPlayerCombat other || !other.IsValid || other.Ptr == asker.Ptr)
            {
                continue;
            }
            if (other.CombatMove is not RCombatMove_BatmanAttack atk || !atk.IsValid || atk is RCombatMove_BatmanEvade)
            {
                continue;
            }
            var t = atk.Target;
            if (t != null && t.Ptr == enemy.Ptr)
            {
                return j;
            }
            // Paired moves (counters, takedowns) are one actor shared by both pawns: the enemy's CombatMove is the player's.
            var em = enemy.CombatMove;
            if (em != null && em.Ptr == atk.Ptr)
            {
                return j;
            }
        }
        return -1;
    }

    // True = turn this enemy down for this player.
    private static bool Refuse(int hook, RPawnPlayerCombat self, RPawnCombat? enemy)
    {
        s_calls[hook]++;
        if (!Enabled)
        {
            return false;
        }
        try
        {
            var j = BusyWith(self, enemy);
            if (j < 0)
            {
                return false;
            }
            s_refused[hook]++;
            var i = IndexOfPawn(self);
            var move = (Game.GetEngine().GamePlayers[j]?.Actor?.Pawn as RPawnCombat)?.CombatMove;
            Log($"[{s_names[hook]}] P{i + 1} can't target {enemy!.Name}: P{j + 1} is on it ({move?.Class.Name})");
            return true;
        }
        catch (Exception e)
        {
            Log($"check failed, guard off: {e.GetType().Name}: {e.Message}");
            s_enabled = false;
            return false;
        }
    }

    // The game's own per-move gate: while an enemy is in a combat move (a player's counter, combo / floor takedown, aerial
    // attack, group stun...), that move decides whether a player may target the enemy. Written for one Batman, so it never
    // asks which player is asking: a player attack move owned by someone else now says no to everyone but its owner.
    [Redirect(typeof(RCombatMove), nameof(RCombatMove.CanBeTargettedByPlayer), IncludeOverrides = true)]
    private static bool MoveCheck(RCombatMove self, RPawnCombat TestPawn, Class DamageType)
    {
        var r = self.CanBeTargettedByPlayer(TestPawn, DamageType);
        s_calls[5]++;
        if (!r || !Enabled)
        {
            return r;
        }
        try
        {
            if (self is RCombatMove_BatmanAttack atk && atk is not RCombatMove_BatmanEvade && TestPawn is RPawnPlayer
                && atk.Batman is { } owner && owner.IsValid && owner.Ptr != TestPawn.Ptr && IndexOfPawn(owner) >= 0
                && Game.GetEngine().GamePlayers.Count >= 2)
            {
                s_refused[5]++;
                Log($"[MoveCheck] P{IndexOfPawn(TestPawn) + 1} can't target an enemy in P{IndexOfPawn(owner) + 1}'s {self.Class.Name}");
                return false;
            }
        }
        catch (Exception e)
        {
            Log($"move check failed, guard off: {e.GetType().Name}: {e.Message}");
            s_enabled = false;
        }
        return r;
    }

    // The strike target is picked natively, then handed to SpawnStrike. A busy target is swapped for the nearest other enemy
    // the game itself accepts for this strike (IsValidTargetForStrike_Cheap / _Expensive, called from here), preferring
    // enemies in front; with none, the strike goes out with no target (handing it back untargeted makes the game pick the
    // busy enemy again).
    [Redirect(typeof(RPawnPlayerCombat), nameof(RPawnPlayerCombat.SpawnStrike), IncludeOverrides = true)]
    private static void SpawnStrike(RPawnPlayerCombat self, Class StrikeClass, Class dmgType, bool bSetTarget, RPawnVillain TargetPawn, float TimeInitiatedByPlayer)
    {
        if (bSetTarget && TargetPawn != null && Refuse(4, self, TargetPawn))
        {
            RPawnVillain? alt = null;
            try
            {
                alt = Replacement(self, TargetPawn, dmgType);
            }
            catch (Exception e)
            {
                Log($"replacement search failed: {e.GetType().Name}: {e.Message}");
            }
            Log($"  -> {(alt != null ? $"strikes {alt.Name} instead" : "no other enemy in reach: strike with no target")}");
            self.SpawnStrike(StrikeClass, dmgType, true, alt!, TimeInitiatedByPlayer);
            return;
        }
        self.SpawnStrike(StrikeClass, dmgType, bSetTarget, TargetPawn!, TimeInitiatedByPlayer);
    }

    private const float ReachRange = 900f;

    private static RPawnVillain? Replacement(RPawnPlayerCombat self, RPawnVillain busy, Class dmgType)
    {
        var at = self.Location;
        var yaw = self.Rotation.Yaw * MathF.PI / 180f; // BmSDK rotators are in degrees
        var facing = new System.Numerics.Vector3(MathF.Cos(yaw), MathF.Sin(yaw), 0f);
        RPawnVillain? best = null;
        var bestScore = float.MaxValue;
        foreach (var v in Game.FindObjects<RPawnVillain>())
        {
            if (!v.IsValid || v.IsClassDefaultObject || v.bDeleteMe || v.Health <= 0 || v.Ptr == busy.Ptr)
            {
                continue;
            }
            var to = v.Location - at;
            to.Z = 0f;
            var dist = to.Length();
            if (dist > ReachRange || dist < 1f || BusyWith(self, v) >= 0)
            {
                continue;
            }
            if (!self.IsValidTargetForStrike_Cheap(v, dmgType) || !self.IsValidTargetForStrike_Expensive(v, dmgType))
            {
                continue;
            }
            var dot = System.Numerics.Vector3.Dot(facing, to / dist); // 1 = straight ahead, -1 = behind
            var score = dist * (2.2f - dot);
            if (score < bestScore)
            {
                bestScore = score;
                best = v;
            }
        }
        return best;
    }
}