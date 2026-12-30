using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using Etkramer.SplitScreen.World;

namespace Etkramer.SplitScreen.Characters;

// Ported from the Arkham City split-screen mod (SplitScreenCatwomanArmour + SplitScreenHealthRefill), for Origins:
//
// 1. P2's health like Batman's (option p2_health_like_batman, default on). Every 2 s in the story, and straight after the
//    game recomputes P2's maxima (UpdateMaximumHealthAndArmour), P2's maximum health (HealthMax and MaxHealth) and armour
//    maxima (CurrentArmourMaxima, melee and ballistic) are raised to Batman's: P1's pawn when P1 is Batman. So P2 gets the
//    health and armour from every upgrade Batman has bought. Only ever raised, never lowered (a character with more
//    health of its own keeps it); when a maximum grows, the current value grows by the same amount.
//
// 2. Shared refills (option shared_health_refill, default on). In Origins the game refills only one player after a
//    fight (P2), so this works both ways: when either player is refilled, every other living player is too.
//      - RestoreHealthAndArmour (instant refill)
//      - bReplenishHealth (the gradual refill after a fight) switching on
//      - health jumping up to full in one step (any other refill)
//    A downed player (health 0) is never touched.
//
// 3. Armour (part of p2_health_like_batman). In Origins every character has 100 health; Batman's armour upgrades are what
//    protect him. Deathstroke's own GetUnlockedMelee/BallisticArmourLevel says "no armour" (his armour is -1), so P2's
//    answer is raised to Batman's armour tier, and P2's armour is switched on (filled to its maximum) when Batman has
//    armour and P2 has none.
// Changes are logged as "HealthShare:".
[Script]
public sealed class SplitScreenHealthShare : Script
{
    private static int s_logs;
    private static bool s_applying;
    private static bool s_mirroring;
    private static long s_nextSync;

    private static void Log(string msg)
    {
        if (s_logs++ < ModLog.Cap(300))
        {
            ModLog.Write($"HealthShare: {msg}");
        }
    }

    internal static bool Option(string key)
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

    private static bool MirrorMaxOn => Option("p2_health_like_batman");
    private static bool RefillOn => Option("shared_health_refill");

    internal static bool InStory()
    {
        var info = Game.GetGameInfo();
        return info != null && !info.IsFrontend() && Game.GetEngine().GamePlayers.Count > 1;
    }

    internal static RPawnPlayer? PawnOf(int index)
    {
        var engine = Game.GetEngine();
        if (engine.GamePlayers.Count <= index)
        {
            return null;
        }
        var p = engine.GamePlayers[index]?.Actor?.Pawn as RPawnPlayer;
        return p != null && p.IsValid ? p : null;
    }

    internal static int IndexOf(RPawnPlayer pawn)
    {
        var engine = Game.GetEngine();
        for (var i = 0; i < engine.GamePlayers.Count; i++)
        {
            if (ReferenceEquals(engine.GamePlayers[i]?.Actor?.Pawn, pawn))
            {
                return i;
            }
        }
        return -1;
    }

    internal static string Name(RPawnPlayer p)
    {
        var i = IndexOf(p);
        return i >= 0 ? $"P{i + 1}" : p.GetType().Name;
    }

    public static string Describe(RPawnPlayer p)
    {
        try
        {
            return $"{p.Health}/{p.HealthMax} (MaxHealth {p.MaxHealth}) armour {Ints(p.CurrentArmourLevels)} of {Ints(p.CurrentArmourMaxima)} replenishing={p.bReplenishHealth}";
        }
        catch (Exception e)
        {
            return $"? ({e.GetType().Name})";
        }
    }

    private static string Ints(TArray<int>? a)
    {
        if (a == null)
        {
            return "[]";
        }
        var parts = new List<string>();
        for (var i = 0; i < a.Count; i++)
        {
            parts.Add(a[i].ToString());
        }
        return "[" + string.Join(",", parts) + "]";
    }

    // ------------------------------------------------------------------ 1. P2's maximum health and armour like Batman's

    // Batman's pawn: P1's, when P1 is Batman.
    internal static RPawnPlayer? Batman()
    {
        var p1 = PawnOf(0);
        return p1 is RPawnPlayerBm ? p1 : null;
    }

    private static readonly HashSet<(IntPtr, int)> s_armourSwitchedOn = new();

    // ------------------------------------------------------------------ 4. no regenerating health for P2
    // Deathstroke (and other non-Batman characters) regenerate health on their own all the time (bReplenishHealth is
    // always on). With option p2_no_regen (default on) P2 heals like Batman instead: only from refills (end of a fight,
    // XP awards), which the shared refill above also gives P2. Blocked in three places: the per-tick regen
    // (UpdateReplenishingHealth), the controller's permission (CanReplenishHealth, see XpHealthLog) and Deathstroke's
    // SetRegen. Logged as "HealthShare: regen".
    private static bool NoRegenOn => Option("p2_no_regen");
    private static int s_regenLogs;

    // True when this pawn is P2+ and not Batman, so its own regeneration should be stopped.
    internal static bool BlockRegen(RPawnPlayer? p)
    {
        try
        {
            return p != null && NoRegenOn && InStory() && p is not RPawnPlayerBm && IndexOf(p) > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void RegenLog(string msg)
    {
        if (s_regenLogs++ < ModLog.Cap(20))
        {
            Log("regen " + msg);
        }
    }

    [Redirect(typeof(RPawnPlayer), nameof(RPawnPlayer.UpdateReplenishingHealth), IncludeOverrides = true)]
    private static void UpdateReplenishingHealth(RPawnPlayer self, float delta)
    {
        if (BlockRegen(self))
        {
            if (self.bReplenishHealth)
            {
                self.bReplenishHealth = false;
                RegenLog($"stopped for {Name(self)} ({self.GetType().Name}) at {self.Health}/{self.HealthMax}");
            }
            return;
        }
        self.UpdateReplenishingHealth(delta);
    }

    [Redirect(typeof(MPawnPlayerDeathStroke), nameof(MPawnPlayerDeathStroke.SetRegen), IncludeOverrides = true)]
    private static void SetRegen(MPawnPlayerDeathStroke self, float a, float b)
    {
        if (BlockRegen(self))
        {
            RegenLog($"Deathstroke SetRegen({a}, {b}) on {Name(self)} skipped");
            return;
        }
        self.SetRegen(a, b);
    }

    internal static IEnumerable<RPawnPlayer> OtherLive(RPawnPlayer self) => OtherLivePlayers(self);

    // P2's armour tier: raised to Batman's (Deathstroke's own override says "none").
    private static readonly Dictionary<string, int> s_tierLogged = new();

    [Redirect(typeof(RPawnPlayer), nameof(RPawnPlayer.GetUnlockedMeleeArmourLevel), IncludeOverrides = true)]
    private static int MeleeTier(RPawnPlayer self) => Tier(self, self.GetUnlockedMeleeArmourLevel(), true);

    [Redirect(typeof(RPawnPlayer), nameof(RPawnPlayer.GetUnlockedBallisticArmourLevel), IncludeOverrides = true)]
    private static int BallisticTier(RPawnPlayer self) => Tier(self, self.GetUnlockedBallisticArmourLevel(), false);

    private static int Tier(RPawnPlayer self, int own, bool melee)
    {
        try
        {
            if (!MirrorMaxOn || !InStory() || IndexOf(self) <= 0 || Batman() is not { } batman)
            {
                return own;
            }
            var b = melee ? batman.GetUnlockedMeleeArmourLevel() : batman.GetUnlockedBallisticArmourLevel();
            if (b <= own)
            {
                return own;
            }
            var key = $"{Name(self)} {(melee ? "melee" : "ballistic")}";
            if (!s_tierLogged.TryGetValue(key, out var last) || last != b)
            {
                s_tierLogged[key] = b;
                Log($"{key} armour tier {own} -> Batman's {b}");
            }
            return b;
        }
        catch (Exception e)
        {
            Log($"armour tier failed: {e.GetType().Name}: {e.Message}");
            return own;
        }
    }

    private static IntPtr s_noBatmanLogged = (IntPtr)(-1);

    public override void OnTick()
    {
        base.OnTick();
        try
        {
            var now = Environment.TickCount64;
            if (now >= s_nextSync)
            {
                s_nextSync = now + 2000;
                SyncMaxima();
            }
            WatchRefills();
        }
        catch (Exception e)
        {
            Log($"tick failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private static void SyncMaxima()
    {
        if (!MirrorMaxOn || !InStory())
        {
            return;
        }
        var batman = Batman();
        if (batman == null)
        {
            var p1 = PawnOf(0);
            var ptr = p1?.Ptr ?? IntPtr.Zero;
            if (ptr != s_noBatmanLogged)
            {
                s_noBatmanLogged = ptr;
                Log($"P1 is not Batman ({p1?.GetType().Name ?? "no pawn"}): P2-P4's maximum health is left as it is");
            }
            return;
        }
        var engine = Game.GetEngine();
        for (var i = 1; i < engine.GamePlayers.Count; i++)
        {
            if (PawnOf(i) is { } other)
            {
                RaiseTo(other, batman);
            }
        }
    }

    // Raises other's maxima to batman's (never lowers); current values grow by what the maximum grew.
    private static void RaiseTo(RPawnPlayer other, RPawnPlayer batman)
    {
        if (ReferenceEquals(other, batman) || other.Health <= 0 || s_applying)
        {
            return;
        }
        s_applying = true;
        try
        {
            var before = Describe(other);
            var changed = false;

            // Health.
            var targetMax = Math.Max(batman.HealthMax, batman.MaxHealth);
            if (targetMax > 0)
            {
                var oldMax = Math.Max(other.HealthMax, other.MaxHealth);
                if (oldMax < targetMax)
                {
                    var grow = targetMax - Math.Max(oldMax, 0);
                    other.HealthMax = targetMax;
                    other.MaxHealth = targetMax;
                    other.Health = Math.Clamp(other.Health + grow, 1, targetMax);
                    changed = true;
                }
                else
                {
                    // keep the two fields in step if only one of them is short
                    if (other.HealthMax < targetMax)
                    {
                        other.HealthMax = targetMax;
                        changed = true;
                    }
                    if (other.MaxHealth < targetMax)
                    {
                        other.MaxHealth = targetMax;
                        changed = true;
                    }
                }
            }

            // Armour, per kind (0 melee, 1 ballistic).
            var bMax = batman.CurrentArmourMaxima;
            var bLvl = batman.CurrentArmourLevels;
            var oMax = other.CurrentArmourMaxima;
            var oLvl = other.CurrentArmourLevels;
            if (bMax != null && bLvl != null && oMax != null && oLvl != null)
            {
                var kinds = Math.Min(Math.Min(bMax.Count, bLvl.Count), Math.Min(oMax.Count, oLvl.Count));
                for (var k = 0; k < kinds; k++)
                {
                    var target = bMax[k];
                    var old = oMax[k];
                    if (target <= 0)
                    {
                        continue;
                    }
                    if (oLvl[k] < 0 && bLvl[k] >= 0)
                    {
                        // P2 has no armour of this kind (-1) but Batman has: switch it on, full. Once per pawn (and again
                        // after a refill), so if the game keeps knocking it back to -1 it cannot become endless armour.
                        if (!s_armourSwitchedOn.Add((other.Ptr, k)))
                        {
                            continue;
                        }
                        var max = Math.Max(old, target);
                        var on = (RPawnPlayer.EArmourType)k;
                        if (old < target)
                        {
                            other.SetArmourMaximum(on, target);
                        }
                        other.SetArmourCurrent(on, max);
                        changed = true;
                        continue;
                    }
                    if (old >= target)
                    {
                        continue;
                    }
                    var cur = Math.Clamp(Math.Max(oLvl[k], 0) + (target - Math.Max(old, 0)), 0, target);
                    var type = (RPawnPlayer.EArmourType)k;
                    other.SetArmourMaximum(type, target);
                    other.SetArmourCurrent(type, cur);
                    changed = true;
                }
            }

            if (changed)
            {
                Log($"{Name(other)} raised to Batman's maxima: {before}  ->  {Describe(other)}  (Batman {Describe(batman)})");
            }
        }
        finally
        {
            s_applying = false;
        }
    }

    // The game recomputes a pawn's maxima from that character's own upgrades: raise P2's again straight after.
    [Redirect(typeof(RPawnPlayer), nameof(RPawnPlayer.UpdateMaximumHealthAndArmour), AllowSubtypes = true)]
    private static void UpdateMaxRedirect(RPawnPlayer self, bool a, bool b)
    {
        self.UpdateMaximumHealthAndArmour(a, b);
        if (s_applying)
        {
            return;
        }
        try
        {
            XpHealthLog.Note($"UpdateMaximumHealthAndArmour({a},{b}) on {Name(self)}: now {Describe(self)}");
            if (MirrorMaxOn && InStory() && IndexOf(self) > 0 && Batman() is { } batman)
            {
                RaiseTo(self, batman);
            }
        }
        catch (Exception e)
        {
            Log($"re-raising after a recompute failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // ------------------------------------------------------------------ 2. shared refills, both ways

    private static IEnumerable<RPawnPlayer> OtherLivePlayers(RPawnPlayer self)
    {
        var engine = Game.GetEngine();
        for (var i = 0; i < engine.GamePlayers.Count; i++)
        {
            var p = PawnOf(i);
            if (p != null && !ReferenceEquals(p, self) && p.Health > 0)
            {
                yield return p;
            }
        }
    }

    [Redirect(typeof(RPawnPlayer), nameof(RPawnPlayer.RestoreHealthAndArmour), AllowSubtypes = true)]
    private static void RestoreHealthAndArmourRedirect(RPawnPlayer self, int amount)
    {
        string before = "";
        try
        {
            before = Describe(self);
        }
        catch
        {
            // logging only
        }
        self.RestoreHealthAndArmour(amount);
        try
        {
            // a refill may switch P2's armour on again
            s_armourSwitchedOn.RemoveWhere(e => e.Item1 == self.Ptr);
            XpHealthLog.Note($"RestoreHealthAndArmour({amount}) on {Name(self)}{(s_mirroring ? " (shared by the mod)" : "")}: {before} -> {Describe(self)}");
            if (s_mirroring || !RefillOn || !InStory() || IndexOf(self) < 0)
            {
                return;
            }
            s_mirroring = true;
            try
            {
                foreach (var other in OtherLivePlayers(self))
                {
                    other.RestoreHealthAndArmour(amount);
                    Log($"{Name(self)} restored health and armour ({amount}): {Name(other)} too, now {Describe(other)}");
                }
            }
            finally
            {
                s_mirroring = false;
            }
        }
        catch (Exception e)
        {
            Log($"sharing a restore failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private sealed class Watch
    {
        public IntPtr Pawn;
        public int Health;
        public bool Replenishing;
    }

    private static readonly Watch[] s_watch = { new(), new(), new(), new() };

    // 2026-12-12 (user: P3 and P4 always match P1 and P2): a refill shared to a player is recorded as already seen for that
    // player, so with 3-4 players it isn't shared on again (P1 refills -> P2, P3 topped up -> P2 "refilled" -> P1, P3 ...).
    private static void Seen(RPawnPlayer p)
    {
        var i = IndexOf(p);
        if (i >= 0 && i < s_watch.Length && s_watch[i].Pawn == p.Ptr)
        {
            s_watch[i].Health = p.Health;
            s_watch[i].Replenishing = p.bReplenishHealth;
        }
    }

    private static void WatchRefills()
    {
        if (!RefillOn || !InStory())
        {
            return;
        }
        var engine = Game.GetEngine();
        for (var i = 0; i < engine.GamePlayers.Count && i < s_watch.Length; i++)
        {
            var w = s_watch[i];
            var p = PawnOf(i);
            if (p == null)
            {
                w.Pawn = IntPtr.Zero;
                continue;
            }
            var health = p.Health;
            var replenishing = p.bReplenishHealth;
            if (w.Pawn != p.Ptr)
            {
                // New pawn (map load, respawn): start watching from here.
                w.Pawn = p.Ptr;
                w.Health = health;
                w.Replenishing = replenishing;
                continue;
            }

            if (replenishing && !w.Replenishing)
            {
                foreach (var other in OtherLivePlayers(p))
                {
                    if (!other.bReplenishHealth && other.Health < other.HealthMax)
                    {
                        other.bReplenishHealth = true;
                        Log($"P{i + 1}'s health started refilling (end of fight): {Name(other)}'s too ({Name(other)} {Describe(other)})");
                    }
                    Seen(other); // 3-4 players: a shared refill is not passed on again by the player who received it
                }
            }
            else if (!replenishing && health > w.Health && health >= p.HealthMax && w.Health > 0)
            {
                foreach (var other in OtherLivePlayers(p))
                {
                    if (other.Health < other.HealthMax)
                    {
                        Log($"P{i + 1}'s health refilled {w.Health} -> {health}: {Name(other)} {other.Health} -> {other.HealthMax}");
                        other.Health = other.HealthMax;
                    }
                    Seen(other);
                }
            }
            w.Health = health;
            w.Replenishing = replenishing;
        }
    }
}
