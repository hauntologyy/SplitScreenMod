using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// Boss focus. Origins' boss fights keep one reference to "the player" and only ever fight that one: P1.
//   - Bane (MPawnBossBane_OZ, the Regent Hotel and Blackgate fights): Batman (the player's controller).
//   - Deathstroke (MPawnVillainDeathStroke): Batman (pawn), BatmanRPC (controller), and the same two on his fight
//     behaviour (MBMBehaviour_DeathStroke: Batman, BatmanPC).
//   - Killer Croc (MPawnVillainKillerCroc): BatmanRPC (controller). His HudPlayerController is left on P1 (see HUD).
//
// 1. Focus. When a player strikes the boss, or presses counter near it, the boss is pointed at that player: it attacks
//    that player, accepts that player's beatdowns and counters, and plays its move cameras on that player's view. The boss
//    stays with a player while that player keeps hitting it (1.5 s) so a beatdown in progress is never taken over; if the
//    focused player goes down or leaves, the boss goes back to the other player. Only references that already point at a
//    player are changed (a boss that hasn't started is left alone).
// 2. HUD. The boss health bar and Croc's beatdown prompt live on P1's HUD (P2's HUD has no boss bar). Health-bar updates
//    (UpdateHealthBar, ShakeHealthBar) are run with the boss pointed at P1 for the moment of the update, so the bar on P1's
//    HUD also moves when P2 does the damage.
// 3. Cameras. Before the boss is turned away from a player, its camera is stopped while it still points at that player
//    (StopCamera), and that player's camera anims are stopped and its view put back on its own character. And while a boss
//    is pointed at one player, a boss camera left running on the other player's view (a camera anim, or the view on
//    something other than that player's character, for over 3 s while that player isn't hitting the boss and no cutscene
//    is playing) is ended.
// 4. Log ("BossFocus:"): switches; counter presses near a boss (TryBossCounter / TryCounteringDeathstroke) per player
//    with the answer; Deathstroke's CounteringDeathstroke and both bosses' ShouldForceBeatDown answers when they change.
// Options: boss_focus = true, boss_camera_guard = true.
[Script]
public sealed class SplitScreenBossFocus : Script
{
    // Every strike's damage, for BossDamageLog (this script owns the GetDamageAmount hook so release builds have it too).
    public static event Action<RCombatMove_BatmanStrike, RPawnCombat, float>? StrikeAmount;

    private sealed class Boss
    {
        public RPawnCombat Pawn = null!;
        public int Focus; // player index the boss is pointed at
        public readonly long[] LastStrike = new long[4];
        public long LastSwitch;
        public bool StrikeSwitch; // the last switch was made by a strike (not a counter press)
        public long LockUntil; // Titan: no switching while a player's takedown plays out
        public int LockPlayer = -1;
    }

    // 2026-12-10: P2's Titan takedown started like P1's, then 2.9 s in the takedown-range rule turned him to P1 (standing
    // next to him) and the rest of the takedown and its beatdown played out for P1. A started takedown now locks him on
    // that player for 15 s (P1's took about 12.5 s from start to the last beatdown hit), unless that player goes down.
    private const long TitanTakedownLockMs = 15000;

    private static bool TitanLocked(Boss b) =>
        b.LockPlayer >= 0 && Environment.TickCount64 < b.LockUntil && PawnOf(b.LockPlayer) is { Health: > 0 };

    private static readonly List<Boss> s_bosses = new();
    private static readonly long[] s_camStuckSince = new long[4];
    private static int s_logs;
    private static long s_next;
    private static bool s_hudSwap;

    private static void Log(string msg)
    {
        if (s_logs++ < ModLog.Cap(400))
        {
            ModLog.Write("BossFocus: " + msg);
        }
    }

    private static bool Opt(string key)
    {
        try
        {
            return !SplitScreen.Instance.Options.TryGetValue(key, out var v) || Convert.ToBoolean(v);
        }
        catch
        {
            return true;
        }
    }

    private static bool Opt(string key, bool def)
    {
        try
        {
            return SplitScreen.Instance.Options.TryGetValue(key, out var v) ? Convert.ToBoolean(v) : def;
        }
        catch
        {
            return def;
        }
    }

    private static bool On => Opt("boss_focus");

    private static bool IsFocusBoss(GameObject? p) =>
        p is MPawnBossBane_OZBase || p is MPawnVillainDeathStrokeBase || p is MPawnVillainKillerCroc || p is MPawnBossBaneTitanBase;

    private static RPlayerController? Pc(int i)
    {
        var e = Game.GetEngine();
        var pc = i >= 0 && i < e.GamePlayers.Count ? e.GamePlayers[i]?.Actor as RPlayerController : null;
        return pc != null && pc.IsValid ? pc : null;
    }

    private static RPawnPlayer? PawnOf(int i)
    {
        var p = Pc(i)?.Pawn as RPawnPlayer;
        return p != null && p.IsValid ? p : null;
    }

    private static int IndexOfPawn(GameObject? o)
    {
        if (o == null)
        {
            return -1;
        }
        var e = Game.GetEngine();
        for (var i = 0; i < e.GamePlayers.Count; i++)
        {
            if (ReferenceEquals(e.GamePlayers[i]?.Actor?.Pawn, o))
            {
                return i;
            }
        }
        return -1;
    }

    private static int IndexOfPc(GameObject? o)
    {
        if (o == null)
        {
            return -1;
        }
        var e = Game.GetEngine();
        for (var i = 0; i < e.GamePlayers.Count; i++)
        {
            if (ReferenceEquals(e.GamePlayers[i]?.Actor, o))
            {
                return i;
            }
        }
        return -1;
    }

    public override void OnEnterGame()
    {
        base.OnEnterGame();
        s_bosses.Clear();
        s_answers.Clear();
        s_configured.Clear();
        s_force.Clear();
        s_bdCount.Clear();
    }

    // ------------------------------------------------------------------ who is fighting the boss: strikes

    [Redirect(typeof(RCombatMove_BatmanStrike), nameof(RCombatMove_BatmanStrike.GetDamageAmount), IncludeOverrides = true)]
    private static float GetDamageAmount(RCombatMove_BatmanStrike self, RPawnCombat target)
    {
        var r = self.GetDamageAmount(target);
        // 2026-12-15 (P2 killed Deathstroke at the end of a phase: 363 -> 357 -> -9643, softlock): a final blow is worth
        // 10000, and Deathstroke swaps that for the strike's normal damage, but only for the next hit he takes. Some
        // characters' strikes land a 0-damage pre-hit first (RCombatMove_BatmanStrike.StartPreImpact), which uses the swap
        // up, and the real hit then killed him. A final blow on these bosses is now worth the strike's normal damage.
        if (self.bFinalBlow && r >= 10000f && IsFocusBoss(target))
        {
            self.bFinalBlow = false;
            try
            {
                r = self.GetDamageAmount(target);
            }
            finally
            {
                self.bFinalBlow = true;
            }
            Log($"P{IndexOfPawn(self.Owner) + 1} final blow on {target.Name} (hp {target.Health}): damage 10000 -> {r}");
        }
        try
        {
            StrikeAmount?.Invoke(self, target, r);
        }
        catch
        {
            // logging only
        }
        try
        {
            if (On && IsFocusBoss(target) && IndexOfPawn(self.Owner) is var i && i >= 0)
            {
                Engage(target, i, self.Class?.Name.ToString() ?? "strike", true);
            }
        }
        catch (Exception e)
        {
            Log($"strike hook failed: {e.GetType().Name}: {e.Message}");
        }
        return r;
    }

    // ------------------------------------------------------------------ who is fighting the boss: counters

    // Counter pressed with a boss in range: turn the boss to this player first, so the counter is accepted and its
    // camera plays on this player's view.
    // The boss's counter window is only ever opened on P1's controller: P2's own counter press finds no target, but P1's
    // press performs the counter for whichever player the boss is pointed at. So when the boss is fighting P2 (or P3/P4)
    // and that player's own counter fails, the press is put through P1's controller (option boss_input_via_p1).
    private static bool s_delegating;

    private static Boss? FocusedOn(int i, float range)
    {
        if (PawnOf(i) is not { } pawn)
        {
            return null;
        }
        foreach (var b in s_bosses)
        {
            if (b.Focus == i && b.Pawn.IsValid && Vector3.Distance(b.Pawn.Location, pawn.Location) < range)
            {
                return b;
            }
        }
        return null;
    }

    private static bool ViaP1(int i, string what, Func<RPlayerControllerCombat, bool> call)
    {
        if (s_delegating || i <= 0 || !On || !Opt("boss_input_via_p1") || Pc(0) is not RPlayerControllerCombat p1)
        {
            return false;
        }
        var b = FocusedOn(i, 3000f);
        if (b == null)
        {
            return false;
        }
        s_delegating = true;
        try
        {
            var r = call(p1);
            Answer($"P{i + 1} {what} put through P1's controller ({b.Pawn.Name} fights P{i + 1})", r, true);
            return r;
        }
        catch (Exception e)
        {
            Log($"P{i + 1} {what} via P1 failed: {e.GetType().Name}: {e.Message}");
            return false;
        }
        finally
        {
            s_delegating = false;
        }
    }

    // Before a counter: turn the boss near this player to them (TryBossCounter's boss argument is usually null).
    private static void CounterEngage(RPlayerControllerCombat self, int i, RPawnVillain? boss)
    {
        if (s_delegating || !On || i < 0)
        {
            return;
        }
        try
        {
            var target = IsFocusBoss(boss) ? (RPawnCombat)boss! : Nearest<RPawnCombat>(self.Pawn, 1500f);
            if (target != null)
            {
                Engage(target, i, "counter", false);
            }
        }
        catch (Exception e)
        {
            Log($"counter hook failed: {e.GetType().Name}: {e.Message}");
        }
    }

    [Redirect(typeof(RPlayerControllerCombat), nameof(RPlayerControllerCombat.TryBossCounter), IncludeOverrides = true)]
    private static bool TryBossCounter(RPlayerControllerCombat self, RPawnVillain boss)
    {
        var i = IndexOfPc(self);
        CounterEngage(self, i, boss);
        var r = self.TryBossCounter(boss);
        if (s_delegating)
        {
            return r;
        }
        Answer($"P{i + 1} TryBossCounter({boss?.Name.ToString() ?? "null"})", r, true);
        if (!r)
        {
            r = ViaP1(i, "TryBossCounter", p1 => p1.TryBossCounter(boss));
        }
        return r;
    }

    [Redirect(typeof(RPlayerControllerCombat), nameof(RPlayerControllerCombat.TryCounteringDeathstroke), IncludeOverrides = true)]
    private static bool TryCounteringDeathstroke(RPlayerControllerCombat self, bool b)
    {
        var i = IndexOfPc(self);
        CounterEngage(self, i, Nearest<MPawnVillainDeathStrokeBase>(self.Pawn, 1500f) as RPawnVillain);
        var r = self.TryCounteringDeathstroke(b);
        if (s_delegating)
        {
            return r;
        }
        if (b || r)
        {
            Answer($"P{i + 1} TryCounteringDeathstroke({b})", r, true);
        }
        if (!r && b)
        {
            r = ViaP1(i, $"TryCounteringDeathstroke({b})", p1 => p1.TryCounteringDeathstroke(b));
        }
        return r;
    }

    [Redirect(typeof(RPlayerControllerCombat), nameof(RPlayerControllerCombat.TryBeatdownCounter), IncludeOverrides = true)]
    private static bool TryBeatdownCounter(RPlayerControllerCombat self, bool b, float f)
    {
        var i = IndexOfPc(self);
        var r = self.TryBeatdownCounter(b, f);
        if (s_delegating || !b || i <= 0 || FocusedOn(i, 3000f) == null)
        {
            return r;
        }
        Answer($"P{i + 1} TryBeatdownCounter", r, true);
        if (!r)
        {
            r = ViaP1(i, "TryBeatdownCounter", p1 => p1.TryBeatdownCounter(b, f));
        }
        return r;
    }

    // Log only, the beatdown move's own steps, per player, against a boss: P1's Deathstroke beatdown is a chain of strikes
    // that each deal damage; P2's starts the same way but then only lands ordinary hits with no damage until Deathstroke
    // kills P2. These lines show at which step P2's chain leaves P1's path. Capped at 60 lines per player and step.
    private static readonly Dictionary<string, int> s_bdCount = new();

    private static void Bd(RCombatMove_BatmanBeatdown self, string step)
    {
        try
        {
            var i = IndexOfPawn(self.Owner);
            if (i < 0 || FocusedOn(i, 3000f) is not { } b)
            {
                return;
            }
            var key = $"{i}:{step}";
            s_bdCount.TryGetValue(key, out var n);
            if (n >= 60)
            {
                return;
            }
            s_bdCount[key] = n + 1;
            var beh = "";
            if (b.Pawn is MPawnVillainDeathStrokeBase)
            {
                foreach (var x in Game.FindObjects<MBMBehaviour_DeathStroke>())
                {
                    if (x != null && x.IsValid && !x.ToString().Contains("Default__"))
                    {
                        beh = $"; behaviour IsInBeatdown {x.IsInBeatdown()}, hits required {x.GetBeatdownHitRequired()}, behaviour.Batman P{IndexOfPawn(x.Batman) + 1}";
                        break;
                    }
                }
            }
            Log($"beatdown P{i + 1} {step} on {b.Pawn.Name} (hp {b.Pawn.Health}){beh}");
        }
        catch
        {
            // logging only
        }
    }

    [Redirect(typeof(RCombatMove_BatmanBeatdown), nameof(RCombatMove_BatmanBeatdown.TriggerStrikeAttempted), IncludeOverrides = true)]
    private static void BdTrigger(RCombatMove_BatmanBeatdown self, bool b)
    {
        Bd(self, $"TriggerStrikeAttempted({b})");
        self.TriggerStrikeAttempted(b);
    }

    [Redirect(typeof(RCombatMove_BatmanBeatdown), nameof(RCombatMove_BatmanBeatdown.AllowNextStrike), IncludeOverrides = true)]
    private static void BdAllowNext(RCombatMove_BatmanBeatdown self)
    {
        Bd(self, "AllowNextStrike");
        self.AllowNextStrike();
        try
        {
            var i = IndexOfPawn(self.Owner);
            if (i > 0 && i < 4 && FocusedOn(i, 3000f) is { } b && Opt("boss_beatdown_assist"))
            {
                s_bdWindow[i] = (b, Environment.TickCount64);
            }
        }
        catch
        {
            // optional
        }
    }

    // Boss beatdown for P2+: after the first hit, P1's presses reach the game as TryStrike (the next beatdown hit), but
    // P2's never do (2026-12-10 log: no TriggerStrikeAttempted / TryStrike from P2 after the first hit, then Deathstroke
    // kills P2). So when the beatdown opens the next hit for P2 (AllowNextStrike), the mod asks for it on P2's controller,
    // retrying for up to 0.8 s as P1's mashing does; the beatdown then runs through. Option boss_beatdown_assist = true.
    private static readonly (Boss Boss, long At)?[] s_bdWindow = new (Boss, long)?[4];
    private static float s_strikeArg;
    private static int s_assistLogs;

    private static void AssistBeatdowns(long now)
    {
        for (var i = 1; i < 4; i++)
        {
            if (s_bdWindow[i] is not { } w)
            {
                continue;
            }
            if (now - w.At > 800 || Pc(i) is not RPlayerControllerCombat pc || w.Boss.Pawn is not RPawnVillain v || !v.IsValid)
            {
                s_bdWindow[i] = null;
                continue;
            }
            if (now - w.At < 40)
            {
                continue;
            }
            bool inBd, r = false;
            try
            {
                inBd = pc.IsInBeatdown(v);
                if (inBd)
                {
                    r = pc.TryStrike(s_strikeArg);
                }
            }
            catch (Exception e)
            {
                Log($"beatdown assist for P{i + 1} failed: {e.GetType().Name}: {e.Message}");
                s_bdWindow[i] = null;
                continue;
            }
            if (!inBd || r)
            {
                s_bdWindow[i] = null;
                w.Boss.LastStrike[i] = now;
            }
            if (s_assistLogs++ < ModLog.Cap(80) && (r || !inBd))
            {
                Log($"beatdown assist: P{i + 1} next hit on {v.Name} -> {(inBd ? r.ToString() : "beatdown over")}");
            }
        }
    }

    [Redirect(typeof(RCombatMove_BatmanBeatdown), nameof(RCombatMove_BatmanBeatdown.BeatdownHit), IncludeOverrides = true)]
    private static void BdHit(RCombatMove_BatmanBeatdown self)
    {
        Bd(self, "BeatdownHit");
        self.BeatdownHit();
    }

    [Redirect(typeof(RCombatMove_BatmanBeatdown), nameof(RCombatMove_BatmanBeatdown.StrikeContact), IncludeOverrides = true)]
    private static void BdContact(RCombatMove_BatmanBeatdown self, bool b)
    {
        Bd(self, $"StrikeContact({b})");
        self.StrikeContact(b);
    }

    [Redirect(typeof(RCombatMove_BatmanBeatdown), nameof(RCombatMove_BatmanBeatdown.CanNewAttackBeStarted), IncludeOverrides = true)]
    private static bool BdCanNew(RCombatMove_BatmanBeatdown self)
    {
        var r = self.CanNewAttackBeStarted();
        Bd(self, $"CanNewAttackBeStarted -> {r}");
        return r;
    }

    [Redirect(typeof(MBMBehaviour_DeathStroke), nameof(MBMBehaviour_DeathStroke.EndFinalBeatdown), IncludeOverrides = true)]
    private static void DsEndBeatdown(MBMBehaviour_DeathStroke self)
    {
        Log($"Deathstroke behaviour EndFinalBeatdown (behaviour.Batman P{IndexOfPawn(self.Batman) + 1})");
        self.EndFinalBeatdown();
    }

    // Log only: P2's strikes while a boss fighting them is open for its beatdown (to see why P2's beatdown stops short).
    [Redirect(typeof(RPlayerControllerCombat), nameof(RPlayerControllerCombat.TryStrike), IncludeOverrides = true)]
    private static bool TryStrike(RPlayerControllerCombat self, float f)
    {
        var r = self.TryStrike(f);
        if (r && IndexOfPc(self) == 0)
        {
            s_strikeArg = f; // the value P1's own presses use, for the P2 beatdown assist
        }
        try
        {
            var i = IndexOfPc(self);
            if (i >= 0 && FocusedOn(i, 3000f) is { } b && s_force.TryGetValue(b.Pawn.Ptr, out var force) && force)
            {
                var inBd = b.Pawn is RPawnVillain v && self.IsInBeatdown(v);
                Log($"P{i + 1} TryStrike during {b.Pawn.Name}'s beatdown opening -> {r} (IsInBeatdown {inBd})");
            }
        }
        catch
        {
            // logging only
        }
        return r;
    }

    // A registered boss of type T near the pawn (the boss joins the list on its first strike or counter).
    private static RPawnCombat? Nearest<T>(Pawn? pawn, float range) where T : class
    {
        if (pawn == null)
        {
            return null;
        }
        RPawnCombat? best = null;
        var bestD = range;
        foreach (var b in s_bosses)
        {
            if (b.Pawn is T && b.Pawn.IsValid)
            {
                var d = Vector3.Distance(b.Pawn.Location, pawn.Location);
                if (d < bestD)
                {
                    bestD = d;
                    best = b.Pawn;
                }
            }
        }
        if (best == null && (typeof(T) == typeof(MPawnVillainDeathStrokeBase) || typeof(T) == typeof(RPawnCombat)))
        {
            foreach (var ds in Game.FindObjects<MPawnVillainDeathStrokeBase>())
            {
                if (ds != null && ds.IsValid && !ds.ToString().Contains("Default__") && ds.Health > 0 &&
                    Vector3.Distance(ds.Location, pawn.Location) < range)
                {
                    return ds;
                }
            }
        }
        return best;
    }

    // ------------------------------------------------------------------ focus

    private static Boss Find(RPawnCombat pawn)
    {
        foreach (var b in s_bosses)
        {
            if (ReferenceEquals(b.Pawn, pawn))
            {
                return b;
            }
        }
        var nb = new Boss { Pawn = pawn, Focus = CurrentFocus(pawn) };
        s_bosses.Add(nb);
        Log($"{pawn.Name} ({pawn.GetType().Name}) joined; it is fighting {(nb.Focus >= 0 ? $"P{nb.Focus + 1}" : "nobody yet")}");
        return nb;
    }

    // ------------------------------------------------------------------ boss moves for every player
    // Each boss builds its special moves (boss counters, boss beatdown, ...) onto one player's pawn with
    // CreateBatmansBossWeaponConfig(pawn) - only Batman's. Without them P2's counters fail before the boss is even asked
    // and P2's beatdown is the generic one, which stops short of the boss. So every living player gets each boss's moves
    // (on the next tick, never in the middle of a strike); the game's own calls are logged too.
    private static readonly HashSet<(IntPtr Boss, IntPtr Pawn)> s_configured = new();
    private static bool s_creating;

    private static bool MovesOn => Opt("boss_moves_for_all");

    [Redirect(typeof(RPawnVillain), nameof(RPawnVillain.CreateBatmansBossWeaponConfig), IncludeOverrides = true)]
    private static void CreateBossConfig(RPawnVillain self, RPawnPlayerCombat player)
    {
        self.CreateBatmansBossWeaponConfig(player);
        if (s_creating)
        {
            return;
        }
        try
        {
            if (player != null)
            {
                s_configured.Add((self.Ptr, player.Ptr));
            }
            if (IsFocusBoss(self))
            {
                Log($"game gave {self.Name}'s boss moves to P{IndexOfPawn(player) + 1} ({player?.GetType().Name ?? "null"})");
                if (On && self is RPawnCombat rc)
                {
                    Find(rc); // the next tick gives them to the other players
                }
            }
        }
        catch
        {
            // logging only
        }
    }

    private static void GiveBossMoves(RPawnCombat boss)
    {
        if (!MovesOn || boss is not RPawnVillain villain)
        {
            return;
        }
        var e = Game.GetEngine();
        for (var i = 0; i < e.GamePlayers.Count && i < 4; i++)
        {
            if (PawnOf(i) is not RPawnPlayerCombat pawn || pawn.Health <= 0 || !s_configured.Add((boss.Ptr, pawn.Ptr)))
            {
                continue;
            }
            s_creating = true;
            try
            {
                villain.CreateBatmansBossWeaponConfig(pawn);
                Log($"gave {boss.Name}'s boss moves (counters, beatdown) to P{i + 1} ({pawn.GetType().Name})");
            }
            catch (Exception ex)
            {
                Log($"giving {boss.Name}'s boss moves to P{i + 1} failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                s_creating = false;
            }
        }
    }

    private static void Engage(RPawnCombat target, int i, string move, bool isStrike)
    {
        var b = Find(target);
        var now = Environment.TickCount64;
        if (isStrike)
        {
            b.LastStrike[i] = now;
        }
        if (b.Focus == i)
        {
            return;
        }
        // Titan Bane picks his target by sight (boss_titan_sight): a counter press near him doesn't turn him to that player
        // (2026-12-10: P1's counter press took him off P2, whom he had just spotted, and back to searching for P1).
        if (!isStrike && b.Pawn is MPawnBossBaneTitanBase && Opt("boss_titan_sight"))
        {
            return;
        }
        // Don't take the boss away from a player who is still hitting it (a beatdown in progress).
        if (b.Focus >= 0 && b.Focus < 4 && now - b.LastStrike[b.Focus] < 1500 && PawnOf(b.Focus) is { Health: > 0 })
        {
            return;
        }
        // A beatdown in progress is NOT protected beyond the 1.5 s above: the other player may break in on purpose (e.g. P1
        // taking over to save P2 from a game over). User decision 2026-12-10.
        b.StrikeSwitch = isStrike;
        PointAt(b, i, $"{(isStrike ? "hit" : "counter pressed")} by P{i + 1} ({move})");
    }

    // Which player the boss's own references point at now.
    private static int CurrentFocus(RPawnCombat boss)
    {
        switch (boss)
        {
            case MPawnBossBane_OZBase bane:
                return IndexOfPc(bane.Batman);
            case MPawnVillainDeathStrokeBase ds:
                return ds.Batman != null ? IndexOfPawn(ds.Batman) : IndexOfPc(ds.BatmanRPC);
            case MPawnVillainKillerCroc croc:
                return croc.BatmanRPC != null ? IndexOfPc(croc.BatmanRPC) : IndexOfPc(croc.HudPlayerController);
            case MPawnBossBaneTitanBase titan:
                return titan.PlayerPawn != null ? IndexOfPawn(titan.PlayerPawn) : IndexOfPc(titan.PC);
            default:
                return -1;
        }
    }

    // Point the boss's pawn references (not the behaviour) at pc/pawn; only references that point at a player now.
    private static void SetPawnRefs(RPawnCombat boss, RPlayerController pc, RPawnPlayer? pawn, List<string>? changed)
    {
        switch (boss)
        {
            case MPawnBossBane_OZBase bane:
                if (IndexOfPc(bane.Batman) >= 0 && !ReferenceEquals(bane.Batman, pc))
                {
                    bane.Batman = pc;
                    changed?.Add("Batman");
                }
                break;
            case MPawnVillainDeathStrokeBase ds:
                if (pawn != null && IndexOfPawn(ds.Batman) >= 0 && !ReferenceEquals(ds.Batman, pawn))
                {
                    ds.Batman = pawn;
                    changed?.Add("Batman");
                }
                if (IndexOfPc(ds.BatmanRPC) >= 0 && !ReferenceEquals(ds.BatmanRPC, pc))
                {
                    ds.BatmanRPC = pc;
                    changed?.Add("BatmanRPC");
                }
                break;
            case MPawnVillainKillerCroc croc:
                if (IndexOfPc(croc.BatmanRPC) >= 0 && !ReferenceEquals(croc.BatmanRPC, pc))
                {
                    croc.BatmanRPC = pc;
                    changed?.Add("BatmanRPC");
                }
                // HudPlayerController stays on P1: the boss health bar and beatdown prompt are on P1's HUD.
                if (IndexOfPc(croc.HudPlayerController) > 0 && Pc(0) is { } p1)
                {
                    croc.HudPlayerController = p1;
                    changed?.Add("HudPlayerController back to P1");
                }
                break;
            case MPawnBossBaneTitanBase titan:
                if (pawn != null && IndexOfPawn(titan.PlayerPawn) >= 0 && !ReferenceEquals(titan.PlayerPawn, pawn))
                {
                    titan.PlayerPawn = pawn;
                    changed?.Add("PlayerPawn");
                }
                if (IndexOfPc(titan.PC) >= 0 && !ReferenceEquals(titan.PC, pc))
                {
                    titan.PC = pc;
                    changed?.Add("PC");
                }
                break;
        }
    }

    private static void PointAt(Boss b, int i, string why)
    {
        if (i != b.LockPlayer && TitanLocked(b))
        {
            if (s_titanSwitchLogs++ < ModLog.Cap(200))
            {
                ModLog.Write($"BossFocus: {b.Pawn.Name} stays on P{b.LockPlayer + 1} during their takedown (not switching to P{i + 1}: {why})");
            }
            return;
        }
        var pc = Pc(i);
        var pawn = PawnOf(i);
        if (pc == null || pawn == null)
        {
            return;
        }

        // End the boss camera on the player the boss is turning away from, while it still points at them.
        var old = b.Focus;
        if (old >= 0 && old != i && Pc(old) is { } oldPc)
        {
            ResetView(oldPc, b.Pawn, "boss turning away");
        }

        var changed = new List<string>();
        SetPawnRefs(b.Pawn, pc, pawn, changed);
        if (b.Pawn is MPawnVillainDeathStrokeBase)
        {
            foreach (var beh in Game.FindObjects<MBMBehaviour_DeathStroke>())
            {
                if (beh == null || !beh.IsValid || beh.ToString().Contains("Default__"))
                {
                    continue;
                }
                if (IndexOfPawn(beh.Batman) >= 0 && !ReferenceEquals(beh.Batman, pawn))
                {
                    beh.Batman = pawn;
                    changed.Add("behaviour.Batman");
                }
                if (IndexOfPc(beh.BatmanPC) >= 0 && !ReferenceEquals(beh.BatmanPC, pc))
                {
                    beh.BatmanPC = pc;
                    changed.Add("behaviour.BatmanPC");
                }
            }
        }
        if (b.Pawn is MPawnBossBaneTitanBase)
        {
            foreach (var beh in Game.FindObjects<MBMBehaviour_BossBaneTitanBase>())
            {
                if (beh == null || !beh.IsValid || beh.ToString().Contains("Default__"))
                {
                    continue;
                }
                if (IndexOfPawn(beh.PlayerPawn) >= 0 && !ReferenceEquals(beh.PlayerPawn, pawn))
                {
                    beh.PlayerPawn = pawn;
                    changed.Add($"{beh.GetType().Name}.PlayerPawn");
                }
                if (IndexOfPc(beh.RPC) >= 0 && !ReferenceEquals(beh.RPC, pc))
                {
                    beh.RPC = pc;
                    changed.Add($"{beh.GetType().Name}.RPC");
                }
                // His fight camera / attack target (2026-12-10: he wouldn't attack P2 standing right in front of him).
                if (beh is MBMBehaviour_BossBaneTitanCombat combat && IndexOfPawn(combat.CurrentCameraTarget) >= 0
                    && !ReferenceEquals(combat.CurrentCameraTarget, pawn))
                {
                    combat.CurrentCameraTarget = pawn;
                    changed.Add("MBMBehaviour_BossBaneTitanCombat.CurrentCameraTarget");
                }
            }
        }
        try
        {
            // Titan: his AI enemy is set even when it is still empty (it may be what his attack checks use).
            if (b.Pawn.Controller is RBMAIController ai && !ReferenceEquals(ai.Enemy, pawn)
                && (IndexOfPawn(ai.Enemy) >= 0 || (ai.Enemy == null && b.Pawn is MPawnBossBaneTitanBase)))
            {
                ai.Enemy = pawn;
                changed.Add("AI enemy");
            }
        }
        catch
        {
            // optional
        }

        b.Focus = i;
        b.LastSwitch = Environment.TickCount64;
        var line = $"{b.Pawn.Name} now fights P{i + 1} (was {(old >= 0 ? $"P{old + 1}" : "nobody")}; {why}); changed: {(changed.Count > 0 ? string.Join(", ", changed) : "nothing (no player reference set yet)")}";
        if (b.Pawn is MPawnBossBaneTitanBase)
        {
            // Own cap: the shared boss log is often used up by earlier fights before Blackgate.
            if (s_titanSwitchLogs++ < ModLog.Cap(200))
            {
                ModLog.Write("BossFocus: " + line);
            }
        }
        else
        {
            Log(line);
        }
    }

    // Stop the boss's camera (if it points at this player) and this player's camera anims; view back on its character.
    private static void ResetView(RPlayerController pc, RPawnCombat? boss, string why)
    {
        var did = new List<string>();
        try
        {
            if (boss is MPawnBossBane_OZBase bane && ReferenceEquals(bane.Batman, pc))
            {
                bane.StopCamera();
                did.Add("boss camera stopped");
            }
            else if (boss is MPawnVillainDeathStrokeBase ds && ReferenceEquals(ds.BatmanRPC, pc))
            {
                ds.StopCamera();
                did.Add("boss camera stopped");
            }
            else if (boss is MPawnBossBaneTitan titan && ReferenceEquals(titan.PC, pc))
            {
                titan.StopCamera(0.3f);
                did.Add("boss camera stopped");
            }
        }
        catch (Exception e)
        {
            did.Add($"StopCamera failed ({e.GetType().Name})");
        }
        try
        {
            var cam = pc.PlayerCamera;
            if (cam != null && cam.ActiveAnims != null && cam.ActiveAnims.Count > 0)
            {
                cam.StopAllCameraAnims(true);
                did.Add("camera anims stopped");
            }
        }
        catch (Exception e)
        {
            did.Add($"StopAllCameraAnims failed ({e.GetType().Name})");
        }
        try
        {
            var own = pc.Pawn;
            if (own != null && pc.ViewTarget != null && !ReferenceEquals(pc.ViewTarget, own))
            {
                pc.SetViewTarget(own, default);
                did.Add($"view back on its character (was {pc.ViewTarget?.Name.ToString() ?? "?"})");
            }
        }
        catch (Exception e)
        {
            did.Add($"SetViewTarget failed ({e.GetType().Name})");
        }
        if (did.Count > 0)
        {
            Log($"P{IndexOfPc(pc) + 1} view reset ({why}): {string.Join(", ", did)}");
        }
    }

    // ------------------------------------------------------------------ HUD: health bar on P1's HUD

    private static void OnP1Hud(RPawnCombat boss, Action original)
    {
        if (s_hudSwap || !On || Pc(0) is not { } p1 || CurrentFocus(boss) <= 0)
        {
            original();
            return;
        }
        // Save, point at P1 for the update, put back.
        RPlayerController? baneB = null, dsRpc = null, crocRpc = null;
        RPawnPlayer? dsB = null, titanB = null;
        RPlayerController? titanPc = null;
        switch (boss)
        {
            case MPawnBossBane_OZBase bane: baneB = bane.Batman; break;
            case MPawnVillainDeathStrokeBase ds: dsB = ds.Batman; dsRpc = ds.BatmanRPC; break;
            case MPawnVillainKillerCroc croc: crocRpc = croc.BatmanRPC; break;
            case MPawnBossBaneTitanBase titan: titanB = titan.PlayerPawn; titanPc = titan.PC; break;
        }
        s_hudSwap = true;
        try
        {
            SetPawnRefs(boss, p1, PawnOf(0), null);
            original();
        }
        finally
        {
            switch (boss)
            {
                case MPawnBossBane_OZBase bane: bane.Batman = baneB; break;
                case MPawnVillainDeathStrokeBase ds: ds.Batman = dsB; ds.BatmanRPC = dsRpc; break;
                case MPawnVillainKillerCroc croc: croc.BatmanRPC = crocRpc; break;
                case MPawnBossBaneTitanBase titan: titan.PlayerPawn = titanB; titan.PC = titanPc; break;
            }
            s_hudSwap = false;
        }
    }

    [Redirect(typeof(MPawnBossBane_OZBase), nameof(MPawnBossBane_OZBase.UpdateHealthBar), IncludeOverrides = true)]
    private static void BaneHealthBar(MPawnBossBane_OZBase self) => OnP1Hud(self, () => self.UpdateHealthBar());

    [Redirect(typeof(MPawnVillainDeathStroke), nameof(MPawnVillainDeathStroke.UpdateHealthBar), IncludeOverrides = true)]
    private static void DeathstrokeHealthBar(MPawnVillainDeathStroke self) => OnP1Hud(self, () => self.UpdateHealthBar());

    [Redirect(typeof(MPawnVillainDeathStroke), nameof(MPawnVillainDeathStroke.ShakeHealthBar), IncludeOverrides = true)]
    private static void DeathstrokeShake(MPawnVillainDeathStroke self) => OnP1Hud(self, () => self.ShakeHealthBar());

    [Redirect(typeof(MPawnBossBaneTitanBase), nameof(MPawnBossBaneTitanBase.UpdateHealthBar), IncludeOverrides = true)]
    private static void TitanHealthBar(MPawnBossBaneTitanBase self) => OnP1Hud(self, () => self.UpdateHealthBar());

    [Redirect(typeof(MPawnBossBaneTitan), nameof(MPawnBossBaneTitan.ShakeHealthBar), IncludeOverrides = true)]
    private static void TitanShake(MPawnBossBaneTitan self) => OnP1Hud(self, () => self.ShakeHealthBar());

    // ------------------------------------------------------------------ log: answers that decide counters / beatdowns

    private static readonly Dictionary<string, bool> s_answers = new();
    private static readonly Dictionary<IntPtr, bool> s_force = new(); // boss -> ShouldForceBeatDown

    private static void Answer(string what, bool r, bool always)
    {
        try
        {
            if (always || !s_answers.TryGetValue(what, out var old) || old != r)
            {
                s_answers[what] = r;
                Log($"{what} -> {r}");
            }
        }
        catch
        {
            // logging only
        }
    }

    // 2026-12-24 (user: "P2 seems to be able to take Deathstroke out in combat with a combination of him being treated as a
    // regular enemy sometimes and with specific gadgets batman doesn't have that the game might not account for like zip
    // kick"). Deathstroke only blocks, dodges and counters the player he is fighting (Batman / BatmanRPC); a hit from anyone
    // else landed like a hit on a thug. And Robin's zip kick (RDmgType_ZipKick / ZipKickNear) is a move the fight was never
    // built for. With 2+ players his ModifyDamageAmount (damage type + amount only, no structs) now zeroes:
    //   - zip kick damage;
    //   - a hit from a player he isn't fighting, including the strike that turns him to that player (that strike landed
    //     before he could react). From then on he fights that player and their hits go through his own rules as for P1.
    // The attacker is the player whose current attack move is on him (shared paired move, or the move's Target). Gadget hits
    // with no player move on him are left alone. Option deathstroke_fair_damage (default true). Logged "BossFocus: DS ...".
    // Deathstroke's health at the last tick, to undo a zip kick's hit (applied before his zip-kicked reaction starts, and not
    // through ModifyDamageAmount: a direct TakeDamage with RDmgType_ZipKick skipped it in the 2026-12-24 test).
    private static readonly Dictionary<nint, int> s_dsHealth = new();

    // Robin's zip kick is a batclaw pull (RBMBehaviour_ZipKicked : RBMBehaviour_BatClawed). On Deathstroke with 2+ players
    // the pull is cancelled the moment it starts and the hit it did is given back, so it can't knock him down for free.
    [Redirect(typeof(RBMBehaviour_BatClawed), nameof(RBMBehaviour_BatClawed.Activated), IncludeOverrides = true)]
    private static void BatClawedActivated(RBMBehaviour_BatClawed self)
    {
        self.Activated();
        try
        {
            if (self is not RBMBehaviour_ZipKicked || (self.Villain ?? self.HostPawn) is not MPawnVillainDeathStrokeBase ds ||
                Game.GetEngine().GamePlayers.Count < 2 || !Opt("deathstroke_fair_damage", true))
            {
                return;
            }
            var hp = ds.Health;
            if (s_dsHealth.TryGetValue(ds.Ptr, out var was) && was > hp)
            {
                ds.Health = was;
            }
            self.CancelBatclawed();
            Log($"DS shrugged off a zip kick (hp {hp} -> {ds.Health})");
        }
        catch (Exception e)
        {
            Log($"DS zip kick check failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // Dev debug channel: point every live focus boss at player i ("dsfocus <n>").
    internal static string DebugFocus(int i)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var ds in Game.FindObjects<MPawnVillainDeathStrokeBase>())
        {
            if (ds.IsValid && !ds.IsClassDefaultObject && ds.Health > 0 && PawnOf(i) != null)
            {
                var b = Find(ds);
                b.StrikeSwitch = false;
                PointAt(b, i, "debug");
                sb.Append($"{ds.Name} now on P{CurrentFocus(ds) + 1}; ");
            }
        }
        return sb.Length > 0 ? sb.ToString() : "no live Deathstroke";
    }

    [Redirect(typeof(MPawnVillainDeathStroke), nameof(MPawnVillainDeathStroke.ModifyDamageAmount), IncludeOverrides = true)]
    private static void DeathstrokeModifyDamage(MPawnVillainDeathStroke self, Class dmgType, out float DmgAmount)
    {
        // the SDK wrapper reads the incoming amount from this slot before calling the game (IL checked 2026-12-24)
        self.ModifyDamageAmount(dmgType, out DmgAmount);
        try
        {
            if (DmgAmount <= 0f || Game.GetEngine().GamePlayers.Count < 2 || !Opt("deathstroke_fair_damage", true))
            {
                return;
            }
            var type = dmgType?.Name.ToString() ?? "";
            var attacker = -1;
            for (var i = 0; i < 4; i++)
            {
                if (PawnOf(i) is RPawnCombat p && p.IsValid && p.CombatMove is RCombatMove_BatmanAttack atk && atk.IsValid &&
                    ((atk.Target != null && atk.Target.Ptr == self.Ptr) || (self.CombatMove != null && self.CombatMove.Ptr == atk.Ptr)))
                {
                    attacker = i;
                    break;
                }
            }
            string? why = null;
            if (type.Contains("ZipKick", StringComparison.OrdinalIgnoreCase))
            {
                why = "zip kick isn't part of this fight";
            }
            else if (attacker >= 0)
            {
                var focus = CurrentFocus(self);
                var b = Find(self);
                if (focus != attacker)
                {
                    why = $"he is fighting P{focus + 1}, not P{attacker + 1}";
                }
                else if (b.StrikeSwitch && Environment.TickCount64 - b.LastSwitch < 400)
                {
                    why = $"this strike just turned him to P{attacker + 1}; he hadn't been fighting them";
                }
            }
            if (why != null)
            {
                Log($"DS refused {DmgAmount} damage ({type}, attacker {(attacker >= 0 ? $"P{attacker + 1} {PawnOf(attacker)?.CombatMove?.Class.Name}" : "?")}, hp {self.Health}): {why}");
                DmgAmount = 0f;
            }
        }
        catch (Exception e)
        {
            Log($"DS damage check failed: {e.GetType().Name}: {e.Message}");
        }
    }

    [Redirect(typeof(MPawnVillainDeathStrokeBase), nameof(MPawnVillainDeathStrokeBase.CounteringDeathstroke), IncludeOverrides = true)]
    private static bool CounteringDeathstroke(MPawnVillainDeathStrokeBase self)
    {
        var r = self.CounteringDeathstroke();
        Answer($"{self.Name} CounteringDeathstroke (fighting P{CurrentFocus(self) + 1})", r, false);
        return r;
    }

    [Redirect(typeof(MPawnVillainDeathStroke), nameof(MPawnVillainDeathStroke.ShouldForceBeatDown), IncludeOverrides = true)]
    private static bool DeathstrokeForceBeatDown(MPawnVillainDeathStroke self)
    {
        var r = self.ShouldForceBeatDown();
        s_force[self.Ptr] = r;
        Answer($"{self.Name} ShouldForceBeatDown (fighting P{CurrentFocus(self) + 1})", r, false);
        return r;
    }

    [Redirect(typeof(MPawnBossBane_OZ), nameof(MPawnBossBane_OZ.ShouldForceBeatDown), IncludeOverrides = true)]
    private static bool BaneForceBeatDown(MPawnBossBane_OZ self)
    {
        var r = self.ShouldForceBeatDown();
        s_force[self.Ptr] = r;
        Answer($"{self.Name} ShouldForceBeatDown (fighting P{CurrentFocus(self) + 1})", r, false);
        return r;
    }

    [Redirect(typeof(MPawnBossBane_OZBase), nameof(MPawnBossBane_OZBase.CanCounterBatmanAttack), IncludeOverrides = true)]
    private static bool BaneCanCounter(MPawnBossBane_OZBase self)
    {
        var r = self.CanCounterBatmanAttack();
        Answer($"{self.Name} CanCounterBatmanAttack (fighting P{CurrentFocus(self) + 1})", r, false);
        return r;
    }

    // ------------------------------------------------------------------ tick: focused player down; stuck cameras

    public override void OnTick()
    {
        base.OnTick();
        var now = Environment.TickCount64;
        try
        {
            foreach (var b in s_bosses)
            {
                if (b.Pawn is MPawnVillainDeathStrokeBase && b.Pawn.IsValid)
                {
                    s_dsHealth[b.Pawn.Ptr] = b.Pawn.Health;
                }
            }
        }
        catch
        {
            // optional
        }
        try
        {
            AssistBeatdowns(now);
            AssistTitanBeatdown(now);
            BringP1ToFinish(now);
            ForceThrow(now);
            CheckRemoteClaw(now);
            BossHeartbeat(now);
            WatchBane(now);
            Regroup(now);
        }
        catch
        {
            // optional
        }
        if (now < s_next)
        {
            return;
        }
        s_next = now + 250;
        if (On && now >= s_nextTitanScan && SplitScreenWorldGate.Settled)
        {
            // Titan Bane is a stealth boss: players rarely hit him, so he is found by a scan instead.
            s_nextTitanScan = now + 2000;
            try
            {
                foreach (var t in Game.FindObjects<MPawnBossBaneTitanBase>())
                {
                    if (t != null && t.IsValid && !t.ToString().Contains("Default__") && t.Health > 0 && CurrentFocus(t) >= 0)
                    {
                        Find(t);
                    }
                }
            }
            catch
            {
                // optional
            }
        }
        if (s_bosses.Count == 0)
        {
            return;
        }
        try
        {
            for (var k = s_bosses.Count - 1; k >= 0; k--)
            {
                var b = s_bosses[k];
                if (b.Pawn == null || !b.Pawn.IsValid || b.Pawn.Health <= 0)
                {
                    s_bosses.RemoveAt(k);
                    continue;
                }
                if (On)
                {
                    GiveBossMoves(b.Pawn);
                }
                if (!On || b.Focus < 0)
                {
                    continue;
                }
                var focused = PawnOf(b.Focus);
                if (focused == null || focused.Health <= 0)
                {
                    BackToOther(b);
                    continue;
                }
                if (b.Pawn is MPawnBossBaneTitanBase titanPawn)
                {
                    TitanKeepTarget(b, titanPawn);
                    if (Opt("boss_titan_sight"))
                    {
                        AlignTitanBehaviours(now);
                    }
                    TitanTakedownRange(b, titanPawn);
                    TitanNearest(b, now);
                }
                if (Opt("boss_camera_guard"))
                {
                    GuardCameras(b, now);
                }
            }
        }
        catch (Exception ex)
        {
            Log($"tick failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // Titan Bane hunts and sees only "the player", and his takedown prompt acts for that player. He is pointed at the player
    // who is clearly nearer (400 units), at most every 3 s, so P2 is seen and P2's takedown is P2's (2026-12-10: P2's
    // silent takedown made P1 do it, and he never noticed P2). Option boss_titan_nearest = true.
    private static long s_nextTitanScan;

    private static void TitanNearest(Boss b, long now)
    {
        // Off unless boss_titan_nearest = true is set (replaced by the sight-check switch, boss_titan_sight).
        if (!(SplitScreen.Instance?.Options is { } o && o.TryGetValue("boss_titan_nearest", out var nv) && Convert.ToBoolean(nv))
            || now - b.LastSwitch < 3000 || PawnOf(b.Focus) is not { } focused)
        {
            return;
        }
        var focusDist = Vector3.Distance(focused.Location, b.Pawn.Location);
        var e = Game.GetEngine();
        for (var i = 0; i < e.GamePlayers.Count && i < 4; i++)
        {
            if (i == b.Focus || PawnOf(i) is not { Health: > 0 } p)
            {
                continue;
            }
            var d = Vector3.Distance(p.Location, b.Pawn.Location);
            if (d + 400f < focusDist)
            {
                PointAt(b, i, $"P{i + 1} is nearer ({d:0} vs {focusDist:0})");
                return;
            }
        }
    }

    // 2026-12-10 (user): Titan Bane should hunt P1 first, then switch by his own sight checks, not by who is nearer (the
    // nearest rule flipped him between players as they moved). CanSeeBatman is his sight check for "the player": when it
    // fails for the player he hunts, it is run again with each other player in that role, and the first one he can see
    // becomes his target. While he can see his target he stays on them. Option boss_titan_sight = true (the old nearest
    // rule is boss_titan_nearest, now false by default).
    private static bool s_titanSightBusy;
    private static int s_titanSightLogs;

    [Redirect(typeof(MPawnBossBaneTitanBase), nameof(MPawnBossBaneTitanBase.CanSeeBatman), IncludeOverrides = true)]
    private static bool TitanCanSee(MPawnBossBaneTitanBase self, float range, bool flagA, bool flagB)
    {
        var seen = self.CanSeeBatman(range, flagA, flagB);
        if (seen || s_titanSightBusy || !On || !Opt("boss_titan_sight"))
        {
            return seen;
        }
        if (s_bosses.Find(x => ReferenceEquals(x.Pawn, self)) is { } locked && TitanLocked(locked))
        {
            return seen; // a takedown is playing out: don't look for another player
        }
        s_titanSightBusy = true;
        var savedPawn = self.PlayerPawn;
        var savedPc = self.PC;
        var restored = false;
        try
        {
            var focus = CurrentFocus(self);
            if (focus < 0)
            {
                return false;
            }
            // 2026-12-10: the sight check (seeing P2) and the takedown-range rule (P1 next to him, behind his back) flipped
            // him between players several times a second, resetting both boss cameras each time. The player inside his
            // takedown range keeps him; and no sight switch within 1.5 s of the last switch.
            var tb = s_bosses.Find(x => ReferenceEquals(x.Pawn, self));
            if (tb != null && Environment.TickCount64 - tb.LastSwitch < 1500)
            {
                return false;
            }
            if (PawnOf(focus) is { } fp && self.fTakedownRadius > 0f
                && Vector3.Distance(fp.Location, self.Location) <= self.fTakedownRadius)
            {
                return false;
            }
            var e = Game.GetEngine();
            for (var i = 0; i < e.GamePlayers.Count && i < 4; i++)
            {
                if (i == focus || PawnOf(i) is not { Health: > 0 } p || e.GamePlayers[i]?.Actor is not RPlayerController pc)
                {
                    continue;
                }
                self.PlayerPawn = p;
                self.PC = pc;
                var other = self.CanSeeBatman(range, flagA, flagB);
                self.PlayerPawn = savedPawn;
                self.PC = savedPc;
                if (!other)
                {
                    continue;
                }
                restored = true;
                var b = Find(self);
                PointAt(b, i, $"Titan's sight check sees P{i + 1}, not P{focus + 1}");
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            if (s_titanSightLogs++ < ModLog.Cap(20))
            {
                Log($"Titan sight check failed: {ex.GetType().Name}: {ex.Message}");
            }
            return seen;
        }
        finally
        {
            if (!restored)
            {
                self.PlayerPawn = savedPawn;
                self.PC = savedPc;
            }
            s_titanSightBusy = false;
        }
    }

    // 2026-12-10 (user): when Titan loses sight of the player he was chasing he should keep hunting that player (the last
    // one he spotted), not go back to P1. If the game points him back at another player by itself, he is put back on the
    // last spotted one. Logged as "Titan: game pointed him at Pn". Part of boss_titan_sight.
    private static int s_titanKeepLogs;
    private static int s_titanSwitchLogs;

    private static void TitanKeepTarget(Boss b, MPawnBossBaneTitanBase t)
    {
        if (!Opt("boss_titan_sight") || b.Focus < 0)
        {
            return;
        }
        var now = CurrentFocus(t);
        if (now < 0 || now == b.Focus)
        {
            return;
        }
        if (s_titanKeepLogs++ < ModLog.Cap(30))
        {
            ModLog.Write($"BossFocus: Titan: game pointed him at P{now + 1}; kept on the last player he spotted, P{b.Focus + 1}");
        }
        var keep = b.Focus;
        b.Focus = now; // so PointAt resets P{now}'s view and logs the change
        PointAt(b, keep, "last player he spotted");
    }

    // His takedown prompt and the takedown itself act for "the player". A player inside his takedown radius while the one
    // he hunts is outside it gets him, so the takedown is that player's own (2026-12-10: P2 couldn't do the Titan
    // takedowns). Option boss_titan_takedown_range = true.
    private static void TitanTakedownRange(Boss b, MPawnBossBaneTitanBase t)
    {
        if (!Opt("boss_titan_takedown_range") || PawnOf(b.Focus) is not { } focused)
        {
            return;
        }
        if (TitanLocked(b) || Environment.TickCount64 - b.LastSwitch < 1500)
        {
            return;
        }
        var radius = t.fTakedownRadius;
        if (radius <= 0f || Vector3.Distance(focused.Location, t.Location) <= radius)
        {
            return;
        }
        var e = Game.GetEngine();
        for (var i = 0; i < e.GamePlayers.Count && i < 4; i++)
        {
            if (i == b.Focus || PawnOf(i) is not { Health: > 0 } p)
            {
                continue;
            }
            var d = Vector3.Distance(p.Location, t.Location);
            if (d <= radius)
            {
                PointAt(b, i, $"P{i + 1} is in his takedown range ({d:0} <= {radius:0})");
                return;
            }
        }
    }

    // ---- Titan takedown / attack diagnostics: what the game asks, for which player (P1's working takedown vs P2's).
    private static readonly Dictionary<string, string> s_titanDiag = new();
    private static int s_titanDiagLogs;

    private static void TitanDiag(string key, string state)
    {
        if (s_titanDiag.TryGetValue(key, out var last) && last == state)
        {
            return;
        }
        s_titanDiag[key] = state;
        if (s_titanDiagLogs++ < ModLog.Cap(300))
        {
            ModLog.Write($"BossFocus: TitanDiag: {key}: {state}");
        }
    }

    private static string TitanTarget(MPawnBossBaneTitanBase t)
    {
        var f = CurrentFocus(t);
        return f >= 0 ? $"P{f + 1}" : "nobody";
    }

    [Redirect(typeof(MPawnBossBaneTitanBase), nameof(MPawnBossBaneTitanBase.ShouldTakedownPrompt), IncludeOverrides = true)]
    private static bool TitanShouldTakedownPrompt(MPawnBossBaneTitanBase self)
    {
        var r = self.ShouldTakedownPrompt();
        TitanDiag("ShouldTakedownPrompt", $"{r} (target {TitanTarget(self)})");
        return r;
    }

    [Redirect(typeof(MPawnBossBaneTitanBase), nameof(MPawnBossBaneTitanBase.IsVulnerableToTakedown), IncludeOverrides = true)]
    private static bool TitanVulnerableToTakedown(MPawnBossBaneTitanBase self, FString what)
    {
        var r = self.IsVulnerableToTakedown(what);
        TitanDiag($"IsVulnerableToTakedown({what})", $"{r} (target {TitanTarget(self)})");
        return r;
    }

    [Redirect(typeof(MPawnBossBaneTitan), nameof(MPawnBossBaneTitan.BeginTakeDown), IncludeOverrides = true)]
    private static void TitanBeginTakeDown(MPawnBossBaneTitan self)
    {
        ModLog.Write($"BossFocus: TitanDiag: BeginTakeDown (target {TitanTarget(self)})");
        InLockScope(self, "BeginTakeDown", self.BeginTakeDown);
    }

    [Redirect(typeof(MPawnBossBaneTitan), nameof(MPawnBossBaneTitan.BeginTrapTakedown), IncludeOverrides = true)]
    private static void TitanBeginTrapTakedown(MPawnBossBaneTitan self)
    {
        ModLog.Write($"BossFocus: TitanDiag: BeginTrapTakedown (target {TitanTarget(self)})");
        InLockScope(self, "BeginTrapTakedown", self.BeginTrapTakedown);
    }

    // Runs one of his takedown steps with the game's player lookups answering the player whose takedown it is.
    private static void InLockScope(MPawnBossBaneTitanBase self, string step, Action run)
    {
        var b = s_bosses.Find(x => ReferenceEquals(x.Pawn, self));
        var who = b != null && TitanLocked(b) ? b.LockPlayer : -1;
        if (who <= 0 || !On || !Opt("boss_titan_takedown_lock"))
        {
            run();
            return;
        }
        var outer = s_stageScope;
        s_stageScope = who;
        try
        {
            run();
        }
        finally
        {
            s_stageScope = outer;
        }
    }

    // 2026-12-11: P2's grate takedowns worked, but the grab from behind (he's ridden into walls, then the beatdown) teleported
    // P1 onto him, and P2's beatdown presses did nothing. The ride's own stage (GrabFromCrouch) overrides Begin, which the
    // base-class hook didn't catch; it gets its own hooks here. The beatdown move has its own controller (RPC), set to the
    // player whose takedown it is.
    [Redirect(typeof(MBaneTakeDownStage_GrabFromCrouch), nameof(MBaneTakeDownStage_GrabFromCrouch.Begin))]
    private static void GrabStageBegin(MBaneTakeDownStage_GrabFromCrouch self) => GrabStep(self, "Begin", self.Begin);

    [Redirect(typeof(MBaneTakeDownStage_GrabFromCrouch), nameof(MBaneTakeDownStage_GrabFromCrouch.End))]
    private static void GrabStageEnd(MBaneTakeDownStage_GrabFromCrouch self, bool a) => GrabStep(self, "End", () => self.End(a));

    // The grab stage is not a Bane stage (no AttackerPawn): its player is the lock player, or its owner's.
    private static void GrabStep(RStealthTakeDownStage s, string step, Action run)
    {
        var who = -1;
        foreach (var b in s_bosses)
        {
            if (TitanLocked(b)) { who = b.LockPlayer; break; }
        }
        if (who < 0)
        {
            var o = IndexOfPc(s.Owner);
            who = o >= 0 ? o : IndexOfPawn(s.Owner);
        }
        var outer = s_stageScope;
        if (who > 0 && On && Opt("boss_titan_takedown_lock")) s_stageScope = who;
        try
        {
            run();
        }
        finally
        {
            s_stageScope = outer;
        }
        if (s_stageLogs++ < ModLog.Cap(120))
        {
            ModLog.Write($"BossFocus: TitanStage: {s.GetType().Name}.{step} for P{who + 1} (owner {s.Owner?.Name.ToString() ?? "none"}, instigator P{IndexOfPawn(s.Instigator) + 1})");
        }
    }

    [Redirect(typeof(MSpecialMoveInstance_BaneBeatdownMove), nameof(MSpecialMoveInstance_BaneBeatdownMove.TriggerSpecialMove))]
    private static void BeatdownTrigger(MSpecialMoveInstance_BaneBeatdownMove self, RPawnPlayer.FEnvironmentSpecialMoveLocator loc)
    {
        FixBeatdownPc(self, "TriggerSpecialMove");
        var outer = s_stageScope;
        var who = BeatdownPlayer(self);
        SetBeatdownBane(self, who, "before TriggerSpecialMove");
        if (who > 0) s_stageScope = who;
        s_titanBdSince = Environment.TickCount64;
        try
        {
            self.TriggerSpecialMove(loc);
            FixBeatdownPc(self, "after TriggerSpecialMove");
            SetBeatdownBane(self, who, "after TriggerSpecialMove");
            BdLog(self, $"TriggerSpecialMove done (beatdown player P{who + 1})");
            if (IndexOfPc(self.RPC) > 0)
            {
                s_titanBd = self;
                s_titanBdSince = Environment.TickCount64;
                s_titanBdOpen = 0;
            }
        }
        finally
        {
            s_stageScope = outer;
        }
    }

    // 2026-12-11: P2's Titan beatdown took P2's first press (HandleAction(Attack) by P2) and then no more, like P2's
    // Deathstroke beatdown. So, as boss_beatdown_assist does there, while a P2+ Titan beatdown runs the mod sends the
    // next "Attack" each time the move allows a punch (after 0.12 s, about P1's mashing pace). The action name is the one
    // the game itself sent on the first press.
    private static MSpecialMoveInstance_BaneBeatdownMove? s_titanBd;
    private static long s_titanBdSince, s_titanBdOpen;
    private static FName s_attackAction;
    private static bool s_haveAttack, s_titanBdSending;

    private static void AssistTitanBeatdown(long now)
    {
        var m = s_titanBd;
        if (m == null)
        {
            return;
        }
        try
        {
            if (!m.IsValid || now - s_titanBdSince > 20000 || IndexOfPc(m.RPC) <= 0
                || (m.TotalPunchesToThrow > 0 && m.PunchCount >= m.TotalPunchesToThrow))
            {
                if (s_stageLogs++ < ModLog.Cap(120))
                {
                    ModLog.Write($"BossFocus: TitanStage: beatdown assist ended (punches {(m.IsValid ? $"{m.PunchCount}/{m.TotalPunchesToThrow}" : "move gone")})");
                }
                s_titanBd = null;
                return;
            }
            if (!s_haveAttack || !Opt("boss_beatdown_assist"))
            {
                return;
            }
            if (!m.IsPunchAllowed() || m.PunchCurrentlyActive)
            {
                s_titanBdOpen = 0;
                return;
            }
            if (s_titanBdOpen == 0)
            {
                s_titanBdOpen = now;
                return;
            }
            if (now - s_titanBdOpen < 120)
            {
                return;
            }
            s_titanBdOpen = 0;
            s_titanBdSending = true;
            try
            {
                m.HandleAction(s_attackAction);
            }
            finally
            {
                s_titanBdSending = false;
            }
        }
        catch (Exception e)
        {
            ModLog.Write($"BossFocus: TitanStage: beatdown assist failed: {e.GetType().Name}: {e.Message}");
            s_titanBd = null;
        }
    }

    [Redirect(typeof(MSpecialMoveInstance_BaneBeatdownMove), nameof(MSpecialMoveInstance_BaneBeatdownMove.HandleAction))]
    private static void BeatdownHandleAction(MSpecialMoveInstance_BaneBeatdownMove self, FName action)
    {
        FixBeatdownPc(self, $"HandleAction({action})");
        if (!s_titanBdSending && action.ToString() == "Attack")
        {
            s_attackAction = action;
            s_haveAttack = true;
        }
        if (IndexOfPc(self.RPC) > 0 && !ReferenceEquals(s_titanBd, self))
        {
            s_titanBd = self;
            s_titanBdSince = Environment.TickCount64;
            s_titanBdOpen = 0;
        }
        // 2026-12-11: P2's beatdown got an "Attack" 64 ms after it was triggered, before it had started (0/0 punches, no
        // punch allowed), and ended at once with Bane back on his feet. A P2+ press that early is held back (logged); the
        // assist sends the punches once the beatdown allows them. Option boss_titan_beatdown_guard (default true).
        if (!s_titanBdSending && IndexOfPc(self.RPC) > 0 && Opt("boss_titan_beatdown_guard")
            && self.TotalPunchesToThrow == 0 && !self.IsPunchAllowed()
            && Environment.TickCount64 - s_titanBdSince < 2000)
        {
            BdLog(self, $"held back P{IndexOfPc(self.RPC) + 1}'s early HandleAction({action}) (the beatdown hasn't started)");
            return;
        }
        BdLog(self, $"HandleAction({action}) {(s_titanBdSending ? "sent by assist" : "from the game")} - before");
        self.HandleAction(action);
        BdLog(self, $"HandleAction({action}) - after");
    }

    private static int BeatdownPlayer(MSpecialMoveInstance_BaneBeatdownMove m)
    {
        if (m.BanePawn is { } bane && s_bosses.Find(x => ReferenceEquals(x.Pawn, bane)) is { } b && TitanLocked(b))
        {
            return b.LockPlayer;
        }
        // 2026-12-11: at TriggerSpecialMove the move has no BanePawn yet; the locked Titan's player is the beatdown's.
        foreach (var x in s_bosses)
        {
            if (x.Pawn is MPawnBossBaneTitanBase && TitanLocked(x))
            {
                return x.LockPlayer;
            }
        }
        var p = IndexOfPawn(m.Player);
        return p >= 0 ? p : IndexOfPc(m.PlayerController);
    }

    // 2026-12-11 log: P1's beatdown starts with its BanePawn set and 4 punches to throw; P2's started with no BanePawn and
    // 0 punches, so P2's first press was taken as the final punch and the beatdown ended at once. For P2+, the move is
    // given the Titan (the locked one, else the nearest) before and after it starts, and its punch count if still 0
    // (from a P1 beatdown seen earlier, else 4 as in the log).
    private static int s_lastPunches = 4;

    private static void SetBeatdownBane(MSpecialMoveInstance_BaneBeatdownMove m, int who, string when)
    {
        try
        {
            if (who == 0 && m.TotalPunchesToThrow > 0)
            {
                s_lastPunches = m.TotalPunchesToThrow;
            }
            if (who <= 0 || !On || !Opt("boss_titan_takedown_lock"))
            {
                return;
            }
            var note = "";
            if (m.BanePawn == null)
            {
                MPawnBossBaneTitan? titan = null;
                foreach (var b in s_bosses)
                {
                    if (b.Pawn is MPawnBossBaneTitan t && t.IsValid && (titan == null || TitanLocked(b)))
                    {
                        titan = t;
                    }
                }
                titan ??= Nearest<MPawnBossBaneTitanBase>(PawnOf(who), 3000f) as MPawnBossBaneTitan;
                if (titan != null)
                {
                    m.BanePawn = titan;
                    note += $"; BanePawn was empty, set to {titan.Name}";
                }
            }
            if (when.StartsWith("after") && m.TotalPunchesToThrow == 0)
            {
                m.TotalPunchesToThrow = s_lastPunches;
                note += $"; punches to throw was 0, set to {s_lastPunches}";
            }
            if (note != "")
            {
                BdLog(m, $"{when} for P{who + 1}{note}");
            }
        }
        catch (Exception e)
        {
            ModLog.Write($"BossFocus: TitanBeatdown: setting Bane on P{who + 1}'s beatdown failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // Diagnostics for the Titan beatdown (2026-12-11: P2's ended ~60 ms after it began and Bane attacked straight away).
    private static string BdState(MSpecialMoveInstance_BaneBeatdownMove m) =>
        $"player P{IndexOfPawn(m.Player) + 1}, pc P{IndexOfPc(m.PlayerController) + 1}, RPC P{IndexOfPc(m.RPC) + 1}, " +
        $"bane {(m.BanePawn == null ? "none" : "set")}, punches {m.PunchCount}/{m.TotalPunchesToThrow}, allowed {m.IsPunchAllowed()}, " +
        $"active {m.PunchCurrentlyActive}, {Environment.TickCount64 - s_titanBdSince} ms in";

    private static int s_bdLogs;

    private static void BdLog(MSpecialMoveInstance_BaneBeatdownMove m, string what)
    {
        if (s_bdLogs++ < ModLog.Cap(800))
        {
            ModLog.Write($"BossFocus: TitanBeatdown: {what} ({BdState(m)})");
        }
    }

    // Log only (2026-12-11: P2 couldn't finish the final showdown at 1 health without P1 pressing): the showdown's steps,
    // with who he's on and each player's controller state, to see whose input the showdown waits for.
    private static int s_showdownLogs;

    private static void ShowdownLog(MPawnBossBaneTitanBase t, string step)
    {
        if (s_showdownLogs++ < ModLog.Cap(200))
        {
            ModLog.Write($"BossFocus: TitanShowdown: {step} (target {TitanTarget(t)}, PC P{IndexOfPc(t.PC) + 1}, PlayerPawn P{IndexOfPawn(t.PlayerPawn) + 1}, hp {t.Health})");
        }
    }

    [Redirect(typeof(MPawnBossBaneTitan), nameof(MPawnBossBaneTitan.TriggerShowdownStart))]
    private static void ShowdownStart(MPawnBossBaneTitan self) { ShowdownLog(self, "TriggerShowdownStart"); self.TriggerShowdownStart(); }

    [Redirect(typeof(MPawnBossBaneTitan), nameof(MPawnBossBaneTitan.TriggerShowdownThrow))]
    private static void ShowdownThrow(MPawnBossBaneTitan self)
    {
        ShowdownLog(self, "TriggerShowdownThrow");
        s_forceThrowAt = 0;
        var e = EndScope();
        var outer = s_stageScope;
        if (e > 0) s_stageScope = e; // the throw itself runs as that player
        try
        {
            self.TriggerShowdownThrow();
        }
        finally
        {
            s_stageScope = outer;
            if (e > 0)
            {
                s_endScopeUntil = Environment.TickCount64 + 8000; // through the wall break that follows
            }
        }
    }

    // After P2+'s fake death (see BehShowdownFakeDeath). P1's own fake death led to the throw 11 s later; if 15 s pass
    // with none, the throw is started here. Options boss_titan_end_as_p2 and boss_titan_force_throw (default true).
    private const long ForceThrowMs = 15000;
    private static int s_endScope = -1;
    private static long s_endScopeUntil;
    private static long s_forceThrowAt;
    private static string s_forceThrowWhy = "";
    private static int s_endScopeLogs;

    // ---- The player's side of the ending (2026-12-11 logs) ----
    // After the fake death the PLAYER runs MSpecialMoveInstance_BaneTitanShowdown_Start (fake-death loop, then the final
    // throw; Batman's animations). P1's run: move starts at the fake death, the scripted throw comes 8.5 s in, the move
    // finishes 6.5 s after the throw and TriggerShowdownBreakWall follows in the same instant. P2's run: the move starts,
    // no throw comes by itself, and when the move finishes no wall break follows, so Bane drops back to normal fighting
    // (his ordinary attacks, wall damage). For P2+ the throw is now started 8.5 s into the move, and the wall break when
    // the move finishes. Options boss_titan_end_as_p2 + boss_titan_force_throw.
    private const long MoveThrowMs = 8500;
    private static bool s_breakWallSeen;
    private static int s_endPlayer; // whose ending is running: 0 = P1 (the game's own), else P2+

    [Redirect(typeof(MSpecialMoveInstance_BaneTitanShowdown_Start), nameof(MSpecialMoveInstance_BaneTitanShowdown_Start.TriggerSpecialMove))]
    private static void ShowdownMoveStart(MSpecialMoveInstance_BaneTitanShowdown_Start self, RPawnPlayer.FEnvironmentSpecialMoveLocator loc)
    {
        var who = IndexOfPawn(self.Player);
        s_breakWallSeen = false;
        ModLog.Write($"BossFocus: TitanShowdown: P{who + 1}'s showdown move starts");
        // 2026-12-17 (bytecode read in game): the move's start does BanePawn = MPawnBossBaneTitan(PlayerController.
        // CurrentBossPawn), and Bane's side of the ending (his fake-death pose, FakeDeath_Out, the final throw) is played
        // through BanePawn. P2+'s controller has no CurrentBossPawn, so BanePawn stayed empty: Bane never fell and the
        // throw never came by itself. For P2+ the controller is pointed at the Titan first, and BanePawn is filled after
        // the start if still empty. Option boss_titan_p2_bane_link (default true).
        MPawnBossBaneTitan? linkTitan = null;
        if (who > 0 && On && Opt("boss_titan_p2_bane_link"))
        {
            try
            {
                foreach (var b in s_bosses)
                {
                    if (b.Pawn is MPawnBossBaneTitan t && t.IsValid && (linkTitan == null || TitanLocked(b)))
                    {
                        linkTitan = t;
                    }
                }
                linkTitan ??= Nearest<MPawnBossBaneTitanBase>(PawnOf(who), 5000f) as MPawnBossBaneTitan;
                if (linkTitan != null && self.PlayerController is RPlayerController spc && !ReferenceEquals(spc.CurrentBossPawn, linkTitan))
                {
                    var was = spc.CurrentBossPawn;
                    spc.CurrentBossPawn = linkTitan;
                    ModLog.Write($"BossFocus: Titan end: P{who + 1}'s controller had boss {(was == null ? "none" : was.Name.ToString())}; pointed it at {linkTitan.Name} for the showdown move");
                }
            }
            catch (Exception e)
            {
                ModLog.Write($"BossFocus: Titan end: linking P{who + 1}'s controller to the Titan failed: {e.GetType().Name}: {e.Message}");
            }
        }
        self.TriggerSpecialMove(loc);
        if (who > 0 && linkTitan != null)
        {
            try
            {
                if (self.BanePawn == null)
                {
                    self.BanePawn = linkTitan;
                    ModLog.Write($"BossFocus: Titan end: P{who + 1}'s showdown move still had no BanePawn after its start; set to {linkTitan.Name}");
                }
                else
                {
                    ModLog.Write($"BossFocus: Titan end: P{who + 1}'s showdown move has BanePawn {self.BanePawn.Name} (as in P1's)");
                }
            }
            catch (Exception e)
            {
                ModLog.Write($"BossFocus: Titan end: filling P{who + 1}'s BanePawn failed: {e.GetType().Name}: {e.Message}");
            }
        }
        if (who > 0 && On && Opt("boss_titan_end_as_p2") && Opt("boss_titan_force_throw"))
        {
            // 2026-12-17 23:33 run: even with Bane linked (fall animates, user confirmed) the game's own throw still didn't
            // come for P2; the forced one is what throws, so it stays at P1's 8.5 s (a natural throw would cancel it)
            var ms = MoveThrowMs;
            s_forceThrowAt = Environment.TickCount64 + ms;
            s_forceThrowWhy = $"{ms / 1000f:0.0} s into their showdown move (P1's comes at 8.5 s by itself)";
            ModLog.Write($"BossFocus: Titan end: P{who + 1}'s throw will be started {ms / 1000f:0.0} s into the move if the game's own hasn't come");
        }
    }

    // ---- The showdown after the wall break (2026-12-11) ----
    // The game forces the player's remote claw (MDualClaw) out; the player fires it twice at two harpoon points, in slow
    // motion, to end the fight (MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw). It was made for Batman's claw.
    // Deathstroke carries the same gadget, so when the move runs on P2+ it is given that player's own claw if it has
    // none or someone else's; otherwise P2 would be stuck in the move (user: "so they do not get softlocked").
    private static MDualClawBase? ClawOf(RPawnPlayer? who)
    {
        if (who == null)
        {
            return null;
        }
        foreach (var c in Game.FindObjects<MDualClawBase>())
        {
            if (c.IsValid && !c.IsClassDefaultObject && (ReferenceEquals(c.Instigator, who) || ReferenceEquals(c.Owner, who)))
            {
                return c;
            }
        }
        return null;
    }

    private static void GiveOwnClaw(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw move, int who, string when)
    {
        var have = move.RemoteClawGadget;
        if (have != null && have.IsValid && (ReferenceEquals(have.Instigator, move.Player) || ReferenceEquals(have.Owner, move.Player)))
        {
            return;
        }
        if (ClawOf(move.Player) is { } own)
        {
            move.RemoteClawGadget = own;
            ModLog.Write($"BossFocus: Titan end: P{who + 1}'s showdown move had {(have == null ? "no remote claw" : $"{have.Name} (not theirs)")} {when}; gave it their own {own.Name}");
        }
        else
        {
            ModLog.Write($"BossFocus: Titan end: P{who + 1}'s showdown move has {(have == null ? "no remote claw" : have.Name.ToString())} {when}, and P{who + 1} carries none");
        }
    }

    [Redirect(typeof(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw), nameof(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw.TriggerSpecialMove))]
    private static void RemoteClawStart(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw self, RPawnPlayer.FEnvironmentSpecialMoveLocator loc)
    {
        var who = IndexOfPawn(self.Player);
        s_remoteClawStarted = true;
        if (who >= 0) s_showdownPlayer = who;
        ModLog.Write($"BossFocus: TitanShowdown: P{who + 1}'s remote claw showdown move starts (claw {self.RemoteClawGadget?.Name.ToString() ?? "none"}; ending is P{s_endPlayer + 1}'s)");
        ModLog.Write($"BossFocus: Titan end: showdown move before start: {BaneShow(self)}");
        if (who > 0 && On && Opt("boss_titan_end_as_p2"))
        {
            GiveOwnClaw(self, who, "as it started");
            GiveBoss(self, who);
        }
        self.TriggerSpecialMove(loc);
        ModLog.Write($"BossFocus: Titan end: showdown move after start: {BaneShow(self)}");
        if (who > 0 && On && Opt("boss_titan_end_as_p2"))
        {
            PlaceBane(self, who);
        }
        s_baneWatchMove = self;
        s_baneWatchUntil = Environment.TickCount64 + 25000;
        s_baneWatchNext = 0;
        if (who > 0 && On && Opt("boss_titan_end_as_p2"))
        {
            GiveOwnClaw(self, who, "after it started");
        }
    }

    // 2026-12-11: in P2's showdown Bane's model stopped and was not seen in the scripted scene (in P1's he is pulled
    // into the wall, paired with the player). The move animates him through BossPawn; if it has none for P2 it is given
    // the Titan. His state is logged once a second for 25 s to see what else differs.
    private static MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw? s_baneWatchMove;
    internal static bool ShowdownWatching => s_baneWatchMove != null;
    private static long s_baneWatchUntil, s_baneWatchNext;

    private static string BaneShow(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw m)
    {
        try
        {
            var b = m.BossPawn;
            var titan = s_bosses.Find(x => x.Pawn is MPawnBossBaneTitan)?.Pawn as MPawnBossBaneTitan;
            var s = $"move boss {(b == null ? "none" : b.Name.ToString())} (transition {m.BossTransition}, player transition {m.PlayerTransition}, place {m.ShowdownLocation})";
            var who = b ?? titan;
            if (who != null && who.IsValid)
            {
                s += $"; Bane {who.Name} at {who.Location} yaw {who.Rotation.Yaw}, hidden {who.bHidden}, mesh hidden {who.Mesh?.HiddenGame}, owner-no-see {who.Mesh?.bOwnerNoSee}, physics {who.Physics}";
                for (var i = 0; i < 4; i++)
                {
                    if (PawnOf(i) is { } p && p.IsValid) s += $", {System.Numerics.Vector3.Distance(p.Location, who.Location) / 100f:0.0} m from P{i + 1} (P{i + 1} at {p.Location})";
                }
            }
            return s;
        }
        catch (Exception e)
        {
            return $"? ({e.GetType().Name})";
        }
    }

    private static void GiveBoss(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw m, int who)
    {
        if (m.BossPawn != null && m.BossPawn.IsValid) return;
        if (s_bosses.Find(x => x.Pawn is MPawnBossBaneTitan) is { Pawn: MPawnBossBaneTitan titan } && titan.IsValid)
        {
            m.BossPawn = titan;
            ModLog.Write($"BossFocus: Titan end: P{who + 1}'s showdown move had no Bane; gave it {titan.Name}");
        }
    }

    // P1's run (19:52): starting the scene filled in its Bane and moved him to (8847.8, -14015.0, -6176), 18.7 m in front
    // of the player's spot (8831.4, -12144.3), facing it, then charged him in. P2's run (19:48): the scene got no Bane and he
    // stayed 42 m away, out of the shot. For P2+ he is now given to the scene and put where P1's scene puts him, at the
    // same offset from the player's spot. (His charge animation is the scene's own; whether it plays is still to be seen.)
    private static readonly System.Numerics.Vector3 BaneFromSpot = new(8847.8f - 8831.428f, -14014.979f + 12144.293f, -6176f + 6246f);

    private static void PlaceBane(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw m, int who)
    {
        try
        {
            if (m.BossPawn != null && m.BossPawn.IsValid)
            {
                return;
            }
            if (s_bosses.Find(x => x.Pawn is MPawnBossBaneTitan) is not { Pawn: MPawnBossBaneTitan titan } || !titan.IsValid)
            {
                ModLog.Write($"BossFocus: Titan end: P{who + 1}'s showdown scene has no Bane, and he is gone");
                return;
            }
            var spot = m.ShowdownLocation;
            if (spot == System.Numerics.Vector3.Zero && PawnOf(who) is { } pp) spot = pp.Location;
            var at = spot + BaneFromSpot;
            m.BossPawn = titan;
            titan.SetLocation(at);
            var r = titan.Rotation;
            var dir = spot - at;
            r.Yaw = (float)(Math.Atan2(dir.Y, dir.X) * 180.0 / Math.PI); // degrees (logged yaws run -180..180)
            titan.SetRotation(r);
            ModLog.Write($"BossFocus: Titan end: P{who + 1}'s showdown scene had no Bane; gave it {titan.Name} and put him at {at} facing P{who + 1} (where P1's scene puts him); scene boss now {m.BossPawn?.Name.ToString() ?? "none"}");
        }
        catch (Exception e)
        {
            ModLog.Write($"BossFocus: Titan end: putting Bane in P{who + 1}'s scene failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private static void WatchBane(long now)
    {
        if (s_baneWatchMove == null) return;
        if (now > s_baneWatchUntil) { s_baneWatchMove = null; return; }
        if (now < s_baneWatchNext) return;
        s_baneWatchNext = now + 1000;
        ModLog.Write($"BossFocus: Titan end: showdown watch: {BaneShow(s_baneWatchMove)}");
    }

    // 2026-12-11: with mod_log_extended, every 5 s during a boss fight: each boss's health, who he is on, and each
    // player's health and distance, so a 15-20 minute fight can be read back.
    private static long s_heartbeatNext;

    private static void BossHeartbeat(long now)
    {
        if (!ModLog.Extended || now < s_heartbeatNext || s_bosses.Count == 0)
        {
            return;
        }
        s_heartbeatNext = now + 5000;
        try
        {
            foreach (var b in s_bosses)
            {
                if (b.Pawn is not { } boss || !boss.IsValid)
                {
                    continue;
                }
                var sb = new System.Text.StringBuilder($"BossFocus: heartbeat: {boss.Name} hp {boss.Health}, on P{b.Focus + 1}");
                if (b.LockUntil > now) sb.Append($" (locked on P{b.LockPlayer + 1} {(b.LockUntil - now) / 1000} s more)");
                for (var i = 0; i < 4; i++)
                {
                    if (PawnOf(i) is { } p && p.IsValid)
                    {
                        sb.Append($" | P{i + 1} hp {p.Health}, {Vector3.Distance(p.Location, boss.Location) / 100f:0.0} m");
                    }
                }
                ModLog.Write(sb.ToString());
            }
        }
        catch (Exception e)
        {
            ModLog.Write($"BossFocus: heartbeat failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private static bool s_remoteClawStarted;
    private static long s_remoteClawCheckAt;

    // If P2+'s showdown began but no remote claw move started for anyone within 10 s, say so (the stuck case to fix).
    private static void CheckRemoteClaw(long now)
    {
        if (s_remoteClawCheckAt == 0 || now < s_remoteClawCheckAt)
        {
            return;
        }
        s_remoteClawCheckAt = 0;
        if (!s_remoteClawStarted)
        {
            ModLog.Write($"BossFocus: Titan end: P{s_endPlayer + 1}'s showdown began 10 s ago and no remote claw move has started");
        }
    }
    [Redirect(typeof(MSpecialMoveInstance_BaneTitanShowdown_Start), nameof(MSpecialMoveInstance_BaneTitanShowdown_Start.FinishSpecialMove))]
    private static void ShowdownMoveFinish(MSpecialMoveInstance_BaneTitanShowdown_Start self)
    {
        var who = IndexOfPawn(self.Player);
        ModLog.Write($"BossFocus: TitanShowdown: P{who + 1}'s showdown move finished (intro over {self.IntroIsOver})");
        self.FinishSpecialMove();
        if (who > 0 && !s_breakWallSeen && On && Opt("boss_titan_end_as_p2"))
        {
            try
            {
                if (s_bosses.Find(x => x.Pawn is MPawnBossBaneTitan) is { Pawn: MPawnBossBaneTitan titan } && titan.IsValid)
                {
                    ModLog.Write($"BossFocus: Titan end: no wall break after P{who + 1}'s showdown move (after P1's it comes at once); starting it");
                    titan.TriggerShowdownBreakWall(); // comes through ShowdownBreakWall below
                }
            }
            catch (Exception e)
            {
                ModLog.Write($"BossFocus: Titan end: starting the wall break failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private static int EndScope() => s_endScope > 0 && Environment.TickCount64 < s_endScopeUntil ? s_endScope : -1;

    private static void ForceThrow(long now)
    {
        if (s_forceThrowAt == 0 || now < s_forceThrowAt)
        {
            return;
        }
        s_forceThrowAt = 0;
        try
        {
            if (s_bosses.Find(x => x.Pawn is MPawnBossBaneTitan) is not { Pawn: MPawnBossBaneTitan titan } || !titan.IsValid)
            {
                ModLog.Write("BossFocus: Titan end: no throw yet, but he is gone; nothing started");
                return;
            }
            ModLog.Write($"BossFocus: Titan end: no throw for P{s_endScope + 1} {s_forceThrowWhy} (hp {titan.Health}); starting it");
            titan.TriggerShowdownThrow(); // comes through ShowdownThrow above
        }
        catch (Exception e)
        {
            ModLog.Write($"BossFocus: Titan end: starting the throw failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // 2026-12-11: after the wall break the fight's room unloads; P2, left elsewhere, was killed by the game
    // (DmgType_Suicided). 20 s after the wall break (user's timing: 5 s was too early) every P2+ is moved next to P1,
    // once. Option boss_titan_end_regroup (default true).
    // 2026-12-11 (2nd change): 20 s after the wall break landed 10 s into the showdown (P1's scripted finish, between
    // NotifyShowdownBegan and NotifyShowdownEnded) and the user saw it break P1's scripted animation. Players are now
    // moved 2 s after the showdown ends; RegroupDelayMs is only the fallback if the end is never reported.
    // 2026-12-11 (3rd change): the user pressed T to bring P2 over 19.3 s after NotifyShowdownBegan (about 1 s before the
    // showdown ended) and that is the spot they want: players are moved 19.3 s after the showdown begins, or right when
    // it ends if that comes first. The showdown is armed by NotifyShowdownBegan itself, so a checkpoint reload that
    // starts at the showdown (no wall break) works too.
    private const long RegroupDelayMs = 90000;
    // 2026-12-11 (4th change): the user's T press in a P2 ending came 8.6 s after the showdown began (just after the
    // wall notify, before the slow-motion aim), and the scripted move then played well: that is the time for both P1's
    // and P2's endings now. Whoever is in the showdown stays put; everyone else is sent to them.
    // 2026-12-11 (5th change): in a P1 ending the user pressed T 0.76 s after the showdown began (as the remote claw
    // scene starts) and wants that spot.
    private const long RegroupAfterBeganMs = 760;
    private static int s_showdownPlayer = -1; // the player the showdown's scripted move is running on
    private const long RegroupAfterEndMs = 0;
    private static long s_regroupAt;
    private static string s_regroupWhy = "";
    private static int s_regroupLogs;

    [Redirect(typeof(MPawnBossBaneTitan), nameof(MPawnBossBaneTitan.TriggerShowdownBreakWall))]
    private static void ShowdownBreakWall(MPawnBossBaneTitan self)
    {
        ShowdownLog(self, "TriggerShowdownBreakWall");
        s_breakWallSeen = true;
        s_showdownPlayer = -1;
        var ender = s_endPlayer > 0 && PawnOf(s_endPlayer) != null ? s_endPlayer : 0;
        if (ender > 0)
        {
            // P2+'s ending: they stay "the player" through the scenes and the showdown that follow
            s_endScope = ender;
            s_endScopeUntil = Environment.TickCount64 + RegroupDelayMs;
        }
        if (On && Opt("boss_titan_end_regroup") && s_bosses.Find(x => ReferenceEquals(x.Pawn, self)) is { } wb)
        {
            // 2026-12-11: P1's camera vanished near the end, and the behaviour's player had become P2 by
            // NotifyShowdownEnded. Keep him on the player whose ending this is until the fight's scenes are over.
            if (wb.Focus != ender) PointAt(wb, ender, $"the wall break plays out on P{ender + 1}");
            wb.LockPlayer = ender;
            wb.LockUntil = Environment.TickCount64 + EndLockMs;
            ModLog.Write($"BossFocus: Titan end: wall break; he stays on P{ender + 1} for {EndLockMs / 1000} s");
        }
        if (Opt("boss_titan_end_regroup"))
        {
            s_regroupAt = Environment.TickCount64 + RegroupDelayMs;
            s_regroupWhy = $"{RegroupDelayMs / 1000} s after the wall break (the showdown's end was never reported)";
            ModLog.Write($"BossFocus: Titan end: wall break; the other players go to P{ender + 1} during the showdown (at the latest {RegroupDelayMs / 1000} s from now)");
        }
        self.TriggerShowdownBreakWall();
    }

    // 2026-12-11: after a P2+ final beatdown (his fake death) the showdown never went on, whatever we scoped; after
    // P1's it does. So when P2+ brings him down, P1 is moved next to that player and the Titan is pointed at P1, for
    // P1 to do the last takedown. Option boss_titan_p1_finish (default true).
    private const long P1FinishDelayMs = 1500;
    private const long EndLockMs = 120000;
    private static long s_p1FinishAt;
    private static int s_p1FinishNear;

    private static void BringP1ToFinish(long now)
    {
        if (s_p1FinishAt == 0 || now < s_p1FinishAt)
        {
            return;
        }
        s_p1FinishAt = 0;
        try
        {
            if (PawnOf(0) is not { } p1 || !p1.IsValid || PawnOf(s_p1FinishNear) is not { } near || !near.IsValid)
            {
                ModLog.Write("BossFocus: Titan end: P1 or the finishing player has no pawn; nobody moved");
                return;
            }
            var d = Vector3.Distance(p1.Location, near.Location);
            p1.Location = near.Location + new Vector3(0f, 120f, 0f);
            p1.Rotation = near.Rotation;
            if (s_bosses.Find(x => x.Pawn is MPawnBossBaneTitanBase) is { } b)
            {
                b.LockPlayer = -1;
                b.LockUntil = 0;
                PointAt(b, 0, "P1 finishes the scene");
                b.LockPlayer = 0;
                b.LockUntil = now + 60000;
            }
            ModLog.Write($"BossFocus: Titan end: moved P1 next to P{s_p1FinishNear + 1} (was {d / 100f:0} m away) to do the last takedown");
        }
        catch (Exception e)
        {
            ModLog.Write($"BossFocus: Titan end: moving P1 failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // Whose ending it is: the players gather there (P1 unless P2+ brought him down and the ending ran as theirs).
    private static int RegroupAnchor()
    {
        if (s_showdownPlayer >= 0 && PawnOf(s_showdownPlayer) != null) return s_showdownPlayer;
        return s_endPlayer > 0 && PawnOf(s_endPlayer) != null ? s_endPlayer : 0;
    }

    // 2026-12-11: in P2's ending the move of P1 to P2 was logged but did not hold: P1 stayed at (8827, -10394, -6301),
    // where the wall-break scene parks Batman (17.5 m behind the showdown spot, below its floor; in P1's own ending the
    // showdown scene then moves him from there to the spot). Moving P2 to P1 always held. The move now goes through
    // SetLocation (the engine's move, not a field write), and is checked every 0.5 s up to 12 times and redone if the
    // player is more than 4 m away.
    private static readonly int[] s_regroupCheck = new int[4];
    private static long s_regroupCheckNext;

    private static string PawnState(Pawn p)
    {
        try
        {
            return $"at {p.Location}, physics {p.Physics}, hidden {p.bHidden}, base {(p.Base == null ? "none" : p.Base.Name.ToString())}";
        }
        catch (Exception e)
        {
            return $"? ({e.GetType().Name})";
        }
    }

    private static void MoveNextTo(Pawn p, Pawn to, int i)
    {
        var at = to.Location + new Vector3(80f * i, 0f, 0f);
        if (p.Physics == Actor.EPhysics.PHYS_None || p.Physics == Actor.EPhysics.PHYS_Interpolating)
        {
            p.SetPhysics(Actor.EPhysics.PHYS_Falling, false);
        }
        p.SetLocation(at);
        if (Vector3.Distance(p.Location, at) > 50f)
        {
            p.Location = at; // SetLocation refused (blocked); place it directly as before
        }
        p.SetRotation(to.Rotation);
    }

    private static void CheckRegroup(long now)
    {
        if (now < s_regroupCheckNext)
        {
            return;
        }
        s_regroupCheckNext = now + 500;
        var anchor = RegroupAnchor();
        for (var i = 0; i < 4; i++)
        {
            if (s_regroupCheck[i] <= 0)
            {
                continue;
            }
            s_regroupCheck[i]--;
            try
            {
                if (PawnOf(i) is not { } p || !p.IsValid || PawnOf(anchor) is not { } to || !to.IsValid || i == anchor)
                {
                    s_regroupCheck[i] = 0;
                    continue;
                }
                var d = Vector3.Distance(p.Location, to.Location);
                if (d <= 400f)
                {
                    ModLog.Write($"BossFocus: Titan end: P{i + 1} is next to P{anchor + 1} ({d / 100f:0.0} m)");
                    s_regroupCheck[i] = 0;
                    continue;
                }
                ModLog.Write($"BossFocus: Titan end: P{i + 1} is {d / 100f:0.0} m from P{anchor + 1} again ({PawnState(p)}); moving again");
                MoveNextTo(p, to, i);
            }
            catch (Exception e)
            {
                ModLog.Write($"BossFocus: Titan end: checking P{i + 1}'s move failed: {e.GetType().Name}: {e.Message}");
                s_regroupCheck[i] = 0;
            }
        }
    }

    private static void Regroup(long now)
    {
        CheckRegroup(now);
        if (s_regroupAt == 0 || now < s_regroupAt)
        {
            return;
        }
        s_regroupAt = 0;
        try
        {
            var anchor = RegroupAnchor();
            if (PawnOf(anchor) is not { } p1 || !p1.IsValid)
            {
                ModLog.Write($"BossFocus: Titan end: P{anchor + 1} has no pawn; nobody moved");
                return;
            }
            for (var i = 0; i < 4; i++)
            {
                if (i == anchor || PawnOf(i) is not { } p || !p.IsValid)
                {
                    continue;
                }
                var d = Vector3.Distance(p.Location, p1.Location);
                MoveNextTo(p, p1, i);
                if (s_regroupLogs++ < ModLog.Cap(40))
                {
                    ModLog.Write($"BossFocus: Titan end: moved P{i + 1} next to P{anchor + 1}, {s_regroupWhy} (was {d / 100f:0} m away; {PawnState(p)})");
                }
                s_regroupCheck[i] = 12; // 20:16 run: the scene pulled P1 back 4 times (about 2 s) before the move held
            }
        }
        catch (Exception e)
        {
            ModLog.Write($"BossFocus: Titan end: moving players failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // 2026-12-11: after P2's final beatdown he went into his fake death (NotifyShowdownFakeDeath for P2), then nothing
    // happened for a minute; after P1's, the showdown went on to TriggerShowdownThrow 12 s later. His behaviour's script
    // update probably looks for "the player" (player one). While it runs for a P2+ target, the game's player lookups
    // answer that player (logged as "asked during P2's takedown").
    [Redirect(typeof(MBMBehaviour_BossBaneTitanBase), nameof(MBMBehaviour_BossBaneTitanBase.UpdateOpScript), IncludeOverrides = true)]
    private static void TitanUpdateOpScript(MBMBehaviour_BossBaneTitanBase self, float dt)
    {
        var who = IndexOfPawn(self.PlayerPawn);
        if (who <= 0 || !On || !Opt("boss_titan_takedown_lock"))
        {
            self.UpdateOpScript(dt);
            return;
        }
        var outer = s_stageScope;
        s_stageScope = who;
        try
        {
            self.UpdateOpScript(dt);
        }
        finally
        {
            s_stageScope = outer;
        }
    }

    [Redirect(typeof(MPawnBossBaneTitan), nameof(MPawnBossBaneTitan.MaybeDoTransitionToShowdown))]
    private static void ShowdownMaybe(MPawnBossBaneTitan self) { ShowdownLog(self, "MaybeDoTransitionToShowdown"); self.MaybeDoTransitionToShowdown(); }

    [Redirect(typeof(MPawnBossBaneTitanBase), nameof(MPawnBossBaneTitanBase.TriggerShowdownFinally))]
    private static void ShowdownFinally(MPawnBossBaneTitanBase self) { ShowdownLog(self, "TriggerShowdownFinally"); self.TriggerShowdownFinally(); }

    [Redirect(typeof(MBMBehaviour_BossBaneTitan), nameof(MBMBehaviour_BossBaneTitan.NotifyShowdownBegan))]
    private static void BehShowdownBegan(MBMBehaviour_BossBaneTitan self)
    {
        if (s_showdownLogs++ < ModLog.Cap(200)) ModLog.Write($"BossFocus: TitanShowdown: behaviour NotifyShowdownBegan (PlayerPawn P{IndexOfPawn(self.PlayerPawn) + 1}, RPC P{IndexOfPc(self.RPC) + 1})");
        s_remoteClawStarted = false;
        s_showdownPlayer = IndexOfPawn(self.PlayerPawn);
        s_remoteClawCheckAt = s_endPlayer > 0 ? Environment.TickCount64 + 10000 : 0;
        self.NotifyShowdownBegan();
        if (Opt("boss_titan_end_regroup"))
        {
            s_regroupAt = Environment.TickCount64 + RegroupAfterBeganMs;
            s_regroupWhy = $"{RegroupAfterBeganMs / 1000f:0.0} s after the showdown began";
            ModLog.Write($"BossFocus: Titan end: showdown began; the other players go to P{RegroupAnchor() + 1} in {RegroupAfterBeganMs / 1000f:0.0} s (or when it ends, if sooner)");
        }
    }

    [Redirect(typeof(MBMBehaviour_BossBaneTitan), nameof(MBMBehaviour_BossBaneTitan.NotifyShowdownEnded))]
    private static void BehShowdownEnded(MBMBehaviour_BossBaneTitan self)
    {
        if (s_showdownLogs++ < ModLog.Cap(200)) ModLog.Write($"BossFocus: TitanShowdown: behaviour NotifyShowdownEnded (PlayerPawn P{IndexOfPawn(self.PlayerPawn) + 1}, RPC P{IndexOfPc(self.RPC) + 1})");
        self.NotifyShowdownEnded();
        Rendering.SplitScreenBossBarSpan.RequestCloseP1("Titan's showdown ended"); // whoever finished him
        if (s_regroupAt != 0)
        {
            s_regroupAt = Environment.TickCount64 + RegroupAfterEndMs;
            s_regroupWhy = "when the showdown ended";
        }
    }

    [Redirect(typeof(MBMBehaviour_BossBaneTitan), nameof(MBMBehaviour_BossBaneTitan.NotifyShowdownFakeDeath))]
    private static void BehShowdownFakeDeath(MBMBehaviour_BossBaneTitan self)
    {
        var who = IndexOfPawn(self.PlayerPawn);
        s_endPlayer = 0;
        if (s_showdownLogs++ < ModLog.Cap(200)) ModLog.Write($"BossFocus: TitanShowdown: behaviour NotifyShowdownFakeDeath (PlayerPawn P{who + 1}, RPC P{IndexOfPc(self.RPC) + 1})");
        self.NotifyShowdownFakeDeath();
        if (who > 0 && On && Opt("boss_titan_takedown_lock") && s_bosses.Find(x => x.Pawn is MPawnBossBaneTitanBase) is { } fb)
        {
            // 2026-12-11: after P2's fake death he got up and fought on; the last takedown (at his lowest health) was
            // only offered to P1. Keep him on the player who brought him down until the fight ends, and log the
            // final-phase takedown checks fresh (the diag budget had run out on camera lines).
            fb.LockPlayer = who;
            fb.LockUntil = Environment.TickCount64 + EndLockMs;
            s_titanDiagLogs = 0;
            s_titanDiag.Clear();
            ModLog.Write($"BossFocus: Titan end: P{who + 1} brought him down; he stays on P{who + 1} for {EndLockMs / 1000} s");
        }
        if (who > 0 && On && Opt("boss_titan_end_as_p2"))
        {
            // 2026-12-11: after P2's last takedown the scene never went on to the throw; P1 had to redo the takedown.
            // Something after the fake death waits on "the player" (P1). Until the throw (or 40 s), the game's
            // "who is the player" lookups answer this player instead (each logged as "Titan end: ... asked").
            s_endScope = who;
            s_endPlayer = who;
            s_endScopeUntil = Environment.TickCount64 + 40000;
            if (Opt("boss_titan_force_throw"))
            {
                s_forceThrowAt = Environment.TickCount64 + ForceThrowMs; // fallback; the showdown move sets the real time
                s_forceThrowWhy = $"{ForceThrowMs / 1000} s after their fake death";
            }
            ModLog.Write($"BossFocus: Titan end: until the throw, the game's player is P{who + 1}" +
                (s_forceThrowAt > 0 ? $"; if no throw in {ForceThrowMs / 1000} s it is started for them" : ""));
        }
        if (who > 0 && On && Opt("boss_titan_p1_finish", false))
        {
            s_p1FinishAt = Environment.TickCount64 + P1FinishDelayMs;
            s_p1FinishNear = who;
            ModLog.Write($"BossFocus: Titan end: P{who + 1} brought him down; P1 is brought over in {P1FinishDelayMs / 1000.0:0.#} s to finish the scene");
        }
    }

    [Redirect(typeof(MSpecialMoveInstance_BaneBeatdownMove), nameof(MSpecialMoveInstance_BaneBeatdownMove.FinishSpecialMove))]
    private static void BdFinish(MSpecialMoveInstance_BaneBeatdownMove self)
    {
        BdLog(self, "FinishSpecialMove");
        self.FinishSpecialMove();
    }

    [Redirect(typeof(MSpecialMoveInstance_BaneBeatdownMove), nameof(MSpecialMoveInstance_BaneBeatdownMove.AnimationStarted))]
    private static void BdAnimStarted(MSpecialMoveInstance_BaneBeatdownMove self)
    {
        self.AnimationStarted();
        BdLog(self, "AnimationStarted");
    }

    [Redirect(typeof(MSpecialMoveInstance_BaneBeatdownMove), nameof(MSpecialMoveInstance_BaneBeatdownMove.DoPunch))]
    private static void BdDoPunch(MSpecialMoveInstance_BaneBeatdownMove self)
    {
        self.DoPunch();
        BdLog(self, "DoPunch");
    }

    [Redirect(typeof(MSpecialMoveInstance_BaneBeatdownMove), nameof(MSpecialMoveInstance_BaneBeatdownMove.DoFinalPunch))]
    private static void BdDoFinalPunch(MSpecialMoveInstance_BaneBeatdownMove self)
    {
        self.DoFinalPunch();
        BdLog(self, "DoFinalPunch");
    }

    private static void FixBeatdownPc(MSpecialMoveInstance_BaneBeatdownMove m, string when)
    {
        if (!On || !Opt("boss_titan_takedown_lock"))
        {
            return;
        }
        var who = BeatdownPlayer(m);
        var had = IndexOfPc(m.RPC);
        var note = "";
        if (who >= 0 && had != who && Pc(who) is { } pc)
        {
            m.RPC = pc;
            note = $"; controller was P{had + 1}, set to P{who + 1}";
        }
        if ((note != "" || when == "TriggerSpecialMove") && s_stageLogs++ < ModLog.Cap(120))
        {
            ModLog.Write($"BossFocus: TitanStage: beatdown {when} (takedown player P{who + 1}, controller P{IndexOfPc(m.RPC) + 1}){note}");
        }
    }

    // 2026-12-10: he followed P2 but never attacked: his attack check ran on a combat behaviour the game had created after
    // the switch, still aimed at P1 ("behaviour target P1" while he hunted P2). So every Titan behaviour is aimed at his
    // current target right before his attack check, and every second during the fight (new ones keep being created).
    private static int s_titanAlignLogs;
    private static long s_nextTitanAlign;

    private static void AlignTitanBehaviour(MBMBehaviour_BossBaneTitanBase beh)
    {
        var b = s_bosses.Find(x => x.Pawn is MPawnBossBaneTitanBase && x.Pawn.IsValid);
        if (b == null || b.Focus < 0 || PawnOf(b.Focus) is not { } pawn || Pc(b.Focus) is not { } pc)
        {
            return;
        }
        var changed = new List<string>();
        if (!ReferenceEquals(beh.PlayerPawn, pawn) && (beh.PlayerPawn == null || IndexOfPawn(beh.PlayerPawn) >= 0))
        {
            beh.PlayerPawn = pawn;
            changed.Add("PlayerPawn");
        }
        if (!ReferenceEquals(beh.RPC, pc) && (beh.RPC == null || IndexOfPc(beh.RPC) >= 0))
        {
            beh.RPC = pc;
            changed.Add("RPC");
        }
        if (beh is MBMBehaviour_BossBaneTitanCombat combat && IndexOfPawn(combat.CurrentCameraTarget) >= 0
            && !ReferenceEquals(combat.CurrentCameraTarget, pawn))
        {
            combat.CurrentCameraTarget = pawn;
            changed.Add("CurrentCameraTarget");
        }
        if (changed.Count > 0 && s_titanAlignLogs++ < ModLog.Cap(60))
        {
            ModLog.Write($"BossFocus: Titan: {beh.GetType().Name} {beh.Name} was aimed at another player; set to P{b.Focus + 1} ({string.Join(", ", changed)})");
        }
    }

    private static void AlignTitanBehaviours(long now)
    {
        if (now < s_nextTitanAlign)
        {
            return;
        }
        s_nextTitanAlign = now + 1000;
        foreach (var beh in Game.FindObjects<MBMBehaviour_BossBaneTitanBase>())
        {
            if (beh != null && beh.IsValid && !beh.ToString().Contains("Default__"))
            {
                AlignTitanBehaviour(beh);
            }
        }
    }

    // A Titan behaviour starting up (new ones keep being created, aimed at P1): aimed at his target straight away.
    [Redirect(typeof(MBMBehaviour_BossBaneTitanBase), nameof(MBMBehaviour_BossBaneTitanBase.OnActivate), IncludeOverrides = true)]
    private static void TitanBehaviourOnActivate(MBMBehaviour_BossBaneTitanBase self)
    {
        self.OnActivate();
        try
        {
            var before = IndexOfPawn(self.PlayerPawn);
            if (On && Opt("boss_titan_sight"))
            {
                AlignTitanBehaviour(self);
            }
            TitanDiag($"OnActivate {self.GetType().Name}", $"player P{before + 1} -> P{IndexOfPawn(self.PlayerPawn) + 1}");
        }
        catch (Exception e)
        {
            if (s_titanAlignLogs++ < ModLog.Cap(60))
            {
                ModLog.Write($"BossFocus: Titan: aiming {self.GetType().Name} on activate failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    // His cameras go to "the player's" controller. 2026-12-10: during P2's takedown a boss camera (DynamicCameraActor) was on
    // P1's screen. Before a camera starts, his player references are put on his current target; each is logged.
    private static void TitanCameraTarget(MPawnBossBaneTitanBase self, string what)
    {
        var onPc = IndexOfPc(self.PC);
        var b = s_bosses.Find(x => ReferenceEquals(x.Pawn, self));
        var note = "";
        if (b != null && b.Focus >= 0 && onPc >= 0 && onPc != b.Focus && On && Opt("boss_titan_sight")
            && Pc(b.Focus) is { } pc && PawnOf(b.Focus) is { } pawn)
        {
            self.PC = pc;
            self.PlayerPawn = pawn;
            note = $" (was on P{onPc + 1}; moved to P{b.Focus + 1})";
        }
        if ((note.Length > 0 || s_titanCamLogs++ < ModLog.Cap(20)) && s_titanDiagLogs++ < ModLog.Cap(300))
        {
            ModLog.Write($"BossFocus: TitanDiag: {what} for P{IndexOfPc(self.PC) + 1}{note}");
        }
    }

    private static int s_titanCamLogs;

    [Redirect(typeof(MPawnBossBaneTitan), nameof(MPawnBossBaneTitan.PlayCamera), IncludeOverrides = true)]
    private static void TitanPlayCamera(MPawnBossBaneTitan self, FName name, Vector3 loc, Rotator rot, float a, float b, float c, float d, bool e)
    {
        TitanCameraTarget(self, $"PlayCamera({name})");
        self.PlayCamera(name, loc, rot, a, b, c, d, e);
    }

    [Redirect(typeof(MPawnBossBaneTitanBase), nameof(MPawnBossBaneTitanBase.ActivateChaseCam), IncludeOverrides = true)]
    private static void TitanActivateChaseCam(MPawnBossBaneTitanBase self)
    {
        TitanCameraTarget(self, "ActivateChaseCam");
        self.ActivateChaseCam();
    }

    [Redirect(typeof(MBMBehaviour_BossBaneTitanCombat), nameof(MBMBehaviour_BossBaneTitanCombat.AttackTargetPawn), IncludeOverrides = true)]
    private static bool TitanAttackTargetPawn(MBMBehaviour_BossBaneTitanCombat self)
    {
        try
        {
            if (On && Opt("boss_titan_sight"))
            {
                AlignTitanBehaviour(self);
            }
        }
        catch (Exception e)
        {
            if (s_titanAlignLogs++ < ModLog.Cap(60))
            {
                ModLog.Write($"BossFocus: Titan: aiming the attack behaviour failed: {e.GetType().Name}: {e.Message}");
            }
        }
        var r = self.AttackTargetPawn();
        var who = IndexOfPawn(self.PlayerPawn);
        var dist = self.PlayerPawn != null && self.BanePawn != null ? Vector3.Distance(self.PlayerPawn.Location, self.BanePawn.Location) : -1f;
        TitanDiag("AttackTargetPawn", $"{r} (behaviour target P{who + 1}, {(dist < 0 ? "?" : (dist / 100f).ToString("0") + " m")})");
        return r;
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.TryToStartBossTakeDown), IncludeOverrides = true)]
    private static bool PcTryToStartBossTakeDown(RPlayerController self, RPawnVillain boss, MStealthTakeDownStagePlayerConfig.EStealthTakeDownStages stage)
    {
        var r = self.TryToStartBossTakeDown(boss, stage);
        if (s_titanDiagLogs++ < ModLog.Cap(300))
        {
            ModLog.Write($"BossFocus: TitanDiag: P{IndexOfPc(self) + 1} TryToStartBossTakeDown({boss?.Name.ToString() ?? "null"}, {stage}) -> {r}" +
                (boss is MPawnBossBaneTitanBase t ? $" (target {TitanTarget(t)})" : ""));
        }
        return r;
    }

    // P1's Titan takedown reached BeginTakeDown without TryToStartBossTakeDown: it goes through the stealth takedown.
    [Redirect(typeof(RPlayerController), nameof(RPlayerController.TriggerStealthTakeDown), IncludeOverrides = true)]
    private static bool PcTriggerStealthTakeDown(RPlayerController self, RPawnVillain a, RPawnVillain b)
    {
        var titan = a as MPawnBossBaneTitanBase ?? b as MPawnBossBaneTitanBase;
        var me = IndexOfPc(self);
        var outerScope = s_stageScope;
        if (titan != null && me > 0 && On && Opt("boss_titan_takedown_lock"))
        {
            s_stageScope = me; // the takedown starts inside this call: player lookups answer this player
        }
        bool r;
        try
        {
            r = self.TriggerStealthTakeDown(a, b);
        }
        finally
        {
            s_stageScope = outerScope;
        }
        if (titan != null && s_titanDiagLogs++ < ModLog.Cap(300))
        {
            ModLog.Write($"BossFocus: TitanDiag: P{IndexOfPc(self) + 1} TriggerStealthTakeDown({a?.Name.ToString() ?? "null"}, {b?.Name.ToString() ?? "null"}) -> {r}");
        }
        var i = IndexOfPc(self);
        if (r && titan != null && i >= 0 && On && Opt("boss_titan_takedown_lock"))
        {
            var boss = Find(titan);
            if (boss.Focus != i)
            {
                PointAt(boss, i, $"P{i + 1} started a takedown on him");
            }
            boss.LockPlayer = i;
            boss.LockUntil = Environment.TickCount64 + TitanTakedownLockMs;
            ModLog.Write($"BossFocus: Titan: P{i + 1} started a takedown; he stays on P{i + 1} for {TitanTakedownLockMs / 1000} s");
        }
        return r;
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.TryToStartStealthTakeDown), IncludeOverrides = true)]
    private static bool PcTryToStartStealthTakeDown(RPlayerController self, RPlayerController.FPlayerTakedownInfo info, RPawnVillain a, RPawnVillain b, bool flag, FName name)
    {
        // 2026-12-15: a surrendered thug who still has to be interrogated can't be knocked out (see SplitScreenInterrogation)
        if (SplitScreenInterrogation.BlockTakedown(self, a, b))
        {
            return false;
        }
        var r = self.TryToStartStealthTakeDown(info, a, b, flag, name);
        if (s_bosses.Exists(x => x.Pawn is MPawnBossBaneTitanBase) && s_titanDiagLogs++ < ModLog.Cap(300))
        {
            ModLog.Write($"BossFocus: TitanDiag: P{IndexOfPc(self) + 1} TryToStartStealthTakeDown(type {info.Type}, {a?.Name.ToString() ?? "null"}, {b?.Name.ToString() ?? "null"}, {flag}, {name}) -> {r}");
        }
        return r;
    }

    [Redirect(typeof(RPawnPlayer), nameof(RPawnPlayer.SpawnTakedownAgainst), IncludeOverrides = true)]
    private static RStealthTakeDownStage PawnSpawnTakedownAgainst(RPawnPlayer self, RPlayerController pc, MStealthTakeDownStagePlayerConfig.EStealthTakeDownStages stage, RPawnVillain victim)
    {
        // 2026-12-10: during P2's Titan takedown P1's controller was asked about upgrades and P1 was teleported into the grab,
        // with the takedown camera on P1's screen. If P2's pawn is handed P1's controller here, it gets its own instead.
        var who = IndexOfPawn(self);
        var given = IndexOfPc(pc);
        var note = "";
        if (victim is MPawnBossBaneTitanBase && who > 0 && given >= 0 && given != who && Pc(who) is { } own && On
            && Opt("boss_titan_takedown_lock"))
        {
            note = $" (was given P{given + 1}'s controller; using P{who + 1}'s)";
            pc = own;
        }
        var r = self.SpawnTakedownAgainst(pc, stage, victim);
        if (victim is MPawnBossBaneTitanBase && s_titanDiagLogs++ < ModLog.Cap(300))
        {
            ModLog.Write($"BossFocus: TitanDiag: P{who + 1}'s pawn SpawnTakedownAgainst(P{given + 1}'s controller, {stage}) on Titan -> {(r == null ? "null" : r.GetType().Name)}{note}");
        }
        return r;
    }

    // 2026-12-11: with P2's takedown, controller, cameras and behaviours all on P2, P1 was still teleported into the grab and
    // P1's controller was asked about upgrades as it began. The Bane takedown stage keeps its own AttackerPawn and plays out
    // in Begin and its camera steps; it seems to take "the player" from the game (player one). While a stage step runs for a
    // player other than P1, its AttackerPawn and the game's player lookups (RGameInfo.GetPlayerPawn,
    // GetALocalPlayerController) give that player instead. Every change is logged.
    private static int s_stageScope = -1;
    private static int s_stageLogs;

    private static int StagePlayer(MBaneTakeDownStage s)
    {
        if (s.BanePawn is { } bane && s_bosses.Find(x => ReferenceEquals(x.Pawn, bane)) is { } b && TitanLocked(b))
        {
            return b.LockPlayer;
        }
        var o = IndexOfPc(s.Owner);
        return o >= 0 ? o : IndexOfPawn(s.Owner);
    }

    private static void StageStep(MBaneTakeDownStage s, string step, Action run)
    {
        if (!On || !Opt("boss_titan_takedown_lock"))
        {
            run();
            return;
        }
        var who = StagePlayer(s);
        var before = IndexOfPawn(s.AttackerPawn);
        var note = "";
        if (who > 0 && before != who && PawnOf(who) is { } mine)
        {
            s.AttackerPawn = mine;
            note = $"; attacker was P{before + 1}, set to P{who + 1}";
        }
        var outer = s_stageScope;
        s_stageScope = who;
        try
        {
            run();
        }
        finally
        {
            s_stageScope = outer;
        }
        var after = IndexOfPawn(s.AttackerPawn);
        if (who > 0 && after != who && PawnOf(who) is { } mine2)
        {
            s.AttackerPawn = mine2;
            note += $"; {step} set attacker to P{after + 1}, put back to P{who + 1}";
        }
        if (s_stageLogs++ < ModLog.Cap(120))
        {
            ModLog.Write($"BossFocus: TitanStage: {s.GetType().Name}.{step} for P{who + 1} (owner {s.Owner?.Name.ToString() ?? "none"}, attacker P{IndexOfPawn(s.AttackerPawn) + 1}){note}");
        }
    }

    [Redirect(typeof(MBaneTakeDownStage), nameof(MBaneTakeDownStage.Begin), IncludeOverrides = true)]
    private static void BaneStageBegin(MBaneTakeDownStage self) => StageStep(self, "Begin", self.Begin);

    [Redirect(typeof(MBaneTakeDownStage), nameof(MBaneTakeDownStage.StartCamera), IncludeOverrides = true)]
    private static void BaneStageStartCamera(MBaneTakeDownStage self) => StageStep(self, "StartCamera", self.StartCamera);

    [Redirect(typeof(MBaneTakeDownStage), nameof(MBaneTakeDownStage.BackToPlayerCamera), IncludeOverrides = true)]
    private static void BaneStageBackToPlayerCamera(MBaneTakeDownStage self) => StageStep(self, "BackToPlayerCamera", self.BackToPlayerCamera);

    [Redirect(typeof(MBaneTakeDownStage), nameof(MBaneTakeDownStage.HitImpact), IncludeOverrides = true)]
    private static void BaneStageHitImpact(MBaneTakeDownStage self) => StageStep(self, "HitImpact", () => self.HitImpact());

    [Redirect(typeof(MBaneTakeDownStage), nameof(MBaneTakeDownStage.FinishAttackAttacker), IncludeOverrides = true)]
    private static void BaneStageFinishAttackAttacker(MBaneTakeDownStage self) => StageStep(self, "FinishAttackAttacker", () => self.FinishAttackAttacker());

    [Redirect(typeof(RGameInfo), nameof(RGameInfo.GetPlayerPawn), IncludeOverrides = true)]
    private static RPawnPlayer GameGetPlayerPawn(RGameInfo self)
    {
        var r = self.GetPlayerPawn();
        if (s_stageScope > 0 && PawnOf(s_stageScope) is { } p && !ReferenceEquals(p, r))
        {
            if (s_stageLogs++ < ModLog.Cap(120))
            {
                ModLog.Write($"BossFocus: TitanStage: GetPlayerPawn asked during P{s_stageScope + 1}'s takedown: gave P{s_stageScope + 1} (game said P{IndexOfPawn(r) + 1})");
            }
            return p;
        }
        if (EndScope() is var e && e > 0 && PawnOf(e) is { } ep && !ReferenceEquals(ep, r))
        {
            if (s_endScopeLogs++ < ModLog.Cap(60))
            {
                ModLog.Write($"BossFocus: Titan end: GetPlayerPawn asked after P{e + 1}'s fake death: gave P{e + 1} (game said P{IndexOfPawn(r) + 1})");
            }
            return ep;
        }
        return r;
    }

    [Redirect(typeof(Actor), nameof(Actor.GetALocalPlayerController))]
    private static PlayerController ActorGetALocalPlayerController(Actor self)
    {
        var r = self.GetALocalPlayerController();
        if (s_stageScope > 0 && Pc(s_stageScope) is { } pc && !ReferenceEquals(pc, r))
        {
            if (s_stageLogs++ < ModLog.Cap(120))
            {
                ModLog.Write($"BossFocus: TitanStage: GetALocalPlayerController asked by {self.Name} during P{s_stageScope + 1}'s takedown: gave P{s_stageScope + 1} (game said P{IndexOfPc(r) + 1})");
            }
            return pc;
        }
        // After a P2+ fake death: answer that player, except to players' own controllers, HUDs and pawns (P1's
        // screen must stay P1's).
        if (EndScope() is var e && e > 0 && self is not PlayerController && self is not HUD && self is not RPawnPlayer
            && Pc(e) is { } epc && !ReferenceEquals(epc, r))
        {
            if (s_endScopeLogs++ < ModLog.Cap(60))
            {
                ModLog.Write($"BossFocus: Titan end: GetALocalPlayerController asked by {self.Class.Name} {self.Name} after P{e + 1}'s fake death: gave P{e + 1}");
            }
            return epc;
        }
        return r;
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.SpawnTakedownAgainst), IncludeOverrides = true)]
    private static RStealthTakeDownStage PcSpawnTakedownAgainst(RPlayerController self, MStealthTakeDownStagePlayerConfig.EStealthTakeDownStages stage, RPawnVillain victim)
    {
        var r = self.SpawnTakedownAgainst(stage, victim);
        if (victim is MPawnBossBaneTitanBase && s_titanDiagLogs++ < ModLog.Cap(300))
        {
            ModLog.Write($"BossFocus: TitanDiag: P{IndexOfPc(self) + 1}'s controller SpawnTakedownAgainst({stage}) on Titan -> {(r == null ? "null" : r.GetType().Name)} (controller's pawn P{IndexOfPawn(self.Pawn) + 1})");
        }
        return r;
    }

    [Redirect(typeof(MPawnBossBaneTitanBase), nameof(MPawnBossBaneTitanBase.GetBossTakedown), IncludeOverrides = true)]
    private static Class TitanGetBossTakedown(MPawnBossBaneTitanBase self, MStealthTakeDownStagePlayerConfig.EStealthTakeDownStages stage)
    {
        var r = self.GetBossTakedown(stage);
        TitanDiag($"GetBossTakedown({stage})", $"{(r == null ? "null" : r.Name.ToString())} (target {TitanTarget(self)})");
        return r;
    }

    [Redirect(typeof(RPlayerControllerCombat), nameof(RPlayerControllerCombat.TryToStartCombatTakeDown), IncludeOverrides = true)]
    private static bool PcTryToStartCombatTakeDown(RPlayerControllerCombat self)
    {
        var r = self.TryToStartCombatTakeDown();
        if (s_bosses.Exists(x => x.Pawn is MPawnBossBaneTitanBase))
        {
            TitanDiag($"P{IndexOfPc(self) + 1} TryToStartCombatTakeDown", r.ToString());
        }
        return r;
    }

    private static void BackToOther(Boss b)
    {
        var best = -1;
        var bestDist = float.MaxValue;
        var e = Game.GetEngine();
        for (var i = 0; i < e.GamePlayers.Count && i < 4; i++)
        {
            if (i == b.Focus || PawnOf(i) is not { Health: > 0 } p)
            {
                continue;
            }
            var d = Vector3.Distance(p.Location, b.Pawn.Location);
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        if (best >= 0)
        {
            PointAt(b, best, $"P{b.Focus + 1} is down or gone");
        }
    }

    // A player the boss isn't fighting, and who isn't hitting it, shouldn't be left looking through a boss camera.
    private static void GuardCameras(Boss b, long now)
    {
        var e = Game.GetEngine();
        for (var j = 0; j < e.GamePlayers.Count && j < 4; j++)
        {
            if (j == b.Focus || Pc(j) is not { } pc || pc.Pawn == null)
            {
                s_camStuckSince[j] = 0;
                continue;
            }
            var cam = pc.PlayerCamera;
            var anim = cam != null && cam.ActiveAnims != null && cam.ActiveAnims.Count > 0;
            var away = pc.ViewTarget != null && !ReferenceEquals(pc.ViewTarget, pc.Pawn);
            // Cutscenes (cinematic mode) are left alone, and so are this player's own moves (hitting the boss).
            var busy = now - b.LastStrike[j] < 2000 || pc.bCinematicMode || (Pc(b.Focus)?.bCinematicMode ?? false);
            if ((!anim && !away) || busy)
            {
                s_camStuckSince[j] = 0;
                continue;
            }
            if (s_camStuckSince[j] == 0)
            {
                s_camStuckSince[j] = now;
                continue;
            }
            if (now - s_camStuckSince[j] >= 3000)
            {
                s_camStuckSince[j] = 0;
                ResetView(pc, null, $"boss camera left on P{j + 1} while {b.Pawn.Name} fights P{b.Focus + 1} ({(anim ? "camera anim" : "")}{(anim && away ? ", " : "")}{(away ? "view on " + (pc.ViewTarget?.Name.ToString() ?? "?") : "")})");
            }
        }
    }
}
