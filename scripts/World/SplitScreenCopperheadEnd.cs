using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// Copperhead's finish (2026-12-15, user: P2 fought her to the end but got no strike input; P1's press finished it from
// another arena). Once she is worn down the level starts a staged "press strike" move
// (MSeqAct_CSA_MultiTargetSpecialMove -> MSpecialMoveInstance_CSA_MultiStageAttacks) on one player, always P1. She is
// snapped to that player and only their Attack press counts.
//   1. The move is given to the player who last struck her (within 60 s), else to the nearest living player.
//   2. While it runs on P2+, that player's strike button (pad X) is also read by the mod: in earlier fights the game took
//      only P2's first press in a move like this. After 15 s any player's strike button counts, so it can't get stuck.
// Logged as "CopperheadEnd:". Option: copperhead_end_any_player = true
[Script]
public sealed class SplitScreenCopperheadEnd : Script
{
    private const ushort PadX = 0x4000;
    private static readonly long[] s_struck = new long[4];
    private static readonly bool[] s_held = new bool[4];
    private static MSpecialMoveInstance_CSA_MultiStageAttacks? s_move;
    private static int s_who, s_index;
    private static long s_since;
    private static int s_logs;

    static SplitScreenCopperheadEnd()
    {
        SplitScreenBossFocus.StrikeAmount += OnStrike;
    }

    private static void Log(string msg)
    {
        if (s_logs++ < ModLog.Cap(100))
        {
            ModLog.Write("CopperheadEnd: " + msg);
        }
    }

    private static bool On
    {
        get
        {
            try
            {
                return !SplitScreen.Instance.Options.TryGetValue("copperhead_end_any_player", out var v) || Convert.ToBoolean(v);
            }
            catch
            {
                return true;
            }
        }
    }

    private static RPlayerController? Pc(int i)
    {
        var players = Game.GetEngine().GamePlayers;
        var pc = i >= 0 && i < players.Count && i < 4 ? players[i]?.Actor as RPlayerController : null;
        return pc != null && pc.IsValid ? pc : null;
    }

    private static RPawnPlayer? Living(int i)
    {
        var p = Pc(i)?.Pawn as RPawnPlayer;
        return p != null && p.IsValid && p.Health > 0 ? p : null;
    }

    public override void OnEnterGame()
    {
        base.OnEnterGame();
        s_move = null;
        Array.Clear(s_struck);
    }

    private static void OnStrike(RCombatMove_BatmanStrike strike, RPawnCombat target, float amount)
    {
        if (target is not MPawnVillainCopperheadBoss)
        {
            return;
        }
        for (var i = 0; i < 4; i++)
        {
            if (Living(i) is { } p && ReferenceEquals(p, strike.Owner))
            {
                s_struck[i] = Environment.TickCount64;
            }
        }
    }

    private static int Pick(Actor boss)
    {
        var now = Environment.TickCount64;
        int last = -1, near = -1;
        var best = float.MaxValue;
        for (var i = 0; i < 4; i++)
        {
            if (Living(i) is not { } p)
            {
                continue;
            }
            if (s_struck[i] > 0 && now - s_struck[i] < 60000 && (last < 0 || s_struck[i] > s_struck[last]))
            {
                last = i;
            }
            var d = Vector3.Distance(p.Location, boss.Location);
            if (d < best)
            {
                best = d;
                near = i;
            }
        }
        return last >= 0 ? last : near;
    }

    [Redirect(typeof(MSeqAct_CSA_MultiTargetSpecialMove), nameof(MSeqAct_CSA_MultiTargetSpecialMove.Activated))]
    private static void FinishStart(MSeqAct_CSA_MultiTargetSpecialMove self)
    {
        var who = -1;
        var from = default(Vector3);
        try
        {
            if (On && Game.GetEngine().GamePlayers.Count >= 2 && self.Target is MPawnVillainCopperheadBoss boss && boss.IsValid)
            {
                who = Pick(boss);
                if (who >= 0 && Pc(who) is { } pc && Living(who) is { } pawn)
                {
                    var was = -1;
                    for (var i = 0; i < 4; i++)
                    {
                        if (Pc(i) is { } x && ReferenceEquals(x, self.TargetPlayer)) was = i;
                    }
                    from = pawn.Location;
                    self.TargetPlayer = pc;
                    Log($"final strikes: the game chose P{was + 1}, given to P{who + 1} at {from} (Copperhead at {boss.Location})");
                }
            }
        }
        catch (Exception e)
        {
            Log($"choosing the player failed: {e.GetType().Name}: {e.Message}");
        }

        self.Activated();

        try
        {
            if (who < 0 || Living(who) is not { } p)
            {
                return;
            }
            if (p.CurrentSpecialMove is not MSpecialMoveInstance_CSA_MultiStageAttacks move)
            {
                Log($"P{who + 1} has no final-strike move after the start (has {p.CurrentSpecialMove?.Class?.Name.ToString() ?? "none"})");
                return;
            }
            // The move plays where the player stands; if starting it threw P2+ somewhere else, put them back.
            if (who > 0 && Vector3.Distance(p.Location, from) > 500f)
            {
                Log($"P{who + 1} was moved to {p.Location} by the start, put back at {from}");
                p.SetLocation(from);
                move.AnimReferenceLoc = from;
            }
            s_move = move;
            s_who = who;
            s_index = move.Index;
            s_since = Environment.TickCount64;
            Array.Fill(s_held, true); // a button already held must be let go first
            Log($"P{who + 1}'s final-strike move started");
        }
        catch (Exception e)
        {
            Log($"after the start: {e.GetType().Name}: {e.Message}");
        }
    }

    public override void OnTick()
    {
        base.OnTick();
        var m = s_move;
        if (m == null)
        {
            return;
        }
        try
        {
            var ms = Environment.TickCount64 - s_since;
            if (!m.IsValid || ms > 120000 || !ReferenceEquals((Pc(s_who)?.Pawn as RPawnPlayer)?.CurrentSpecialMove, m))
            {
                Log($"P{s_who + 1}'s final-strike move ended after {ms / 1000f:0.0} s");
                s_move = null;
                return;
            }
            if (m.Index != s_index)
            {
                s_index = m.Index;
                Log($"stage {s_index} at {ms / 1000f:0.0} s");
            }
            if (s_who == 0)
            {
                return; // P1's own presses already reach it
            }
            var players = Game.GetEngine().GamePlayers;
            for (var i = 0; i < players.Count && i < 4; i++)
            {
                var down = players[i] is { } lp && Gameplay.SplitScreenMenuInput.PadButtons(lp.ControllerId, out var b) && (b & PadX) != 0;
                if (down && !s_held[i] && (i == s_who || ms > 15000))
                {
                    m.AttackPressed = true;
                    Log($"P{i + 1} pressed strike at {ms / 1000f:0.0} s (stage {m.Index})");
                }
                s_held[i] = down;
            }
        }
        catch (Exception e)
        {
            Log($"stopped: {e.GetType().Name}: {e.Message}");
            s_move = null;
        }
    }
}