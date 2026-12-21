using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// DIAGNOSTIC: XP and health recovery for both players. In split-screen only P2 gets the XP screen and the health refill
// after a fight; these lines show which player each step of the game's XP and refill code runs for. Needs mod_log = true.
//
//  "XP:"     - the shared experience system (RGameInfo.MExperienceSystem): XP awarded (AwardXP, AwardMiscXP, banked,
//              immediate), with the XP total before and after, and which player the XP screen is spawned for
//              (SpawnXPSequence); ExperienceAwarded on a player's pawn; on a player's controller: OnAwardXP (Kismet),
//              LevelUpImminent, DelayedLevelUp, LevelUp, OpenLevelUpOrMap, SaveAfterXPAward.
//  "Health:" - for each player: refills (health going up, with the amount), the gradual refill (bReplenishHealth) switching
//              on/off, maximum health and armour changing, a player going down; RestoreHealthAndArmour and
//              UpdateMaximumHealthAndArmour calls (from SplitScreenHealthShare); CanReplenishHealth answers per player
//              (logged when the answer changes); and a summary of both players' health a few seconds after a fight's
//              refill starts.
// Every hook runs the game's function unchanged.
[Script]
public sealed class XpHealthLog : Script
{
    private static readonly Dictionary<string, int> s_counts = new();

    private static void Log(string kind, int cap, string line)
    {
        s_counts.TryGetValue(kind, out var n);
        if (n >= cap)
        {
            return;
        }
        s_counts[kind] = n + 1;
        ModLog.Write(line + (n + 1 == cap ? $" (last '{kind}' line this session)" : ""));
    }

    // Lines from other scripts (SplitScreenHealthShare's hooks).
    public static void Note(string msg) => Log("note", 1500, "Health: " + msg);

    private static string Who(GameObject? o)
    {
        if (o == null)
        {
            return "null";
        }
        try
        {
            var engine = Game.GetEngine();
            for (var i = 0; i < engine.GamePlayers.Count; i++)
            {
                var pc = engine.GamePlayers[i]?.Actor;
                if (ReferenceEquals(pc, o) || (pc != null && ReferenceEquals(pc.Pawn, o)))
                {
                    return $"P{i + 1}";
                }
            }
            return o.Name.ToString();
        }
        catch
        {
            return "?";
        }
    }

    // XP total and what the next level needs, from the shared experience system.
    private static string XpState(MExperienceSystem? xp)
    {
        try
        {
            xp ??= Game.GetGameInfo() is RGameInfo gi ? gi.MExperienceSystem : null;
            if (xp == null || !xp.IsValid)
            {
                return "xp=?";
            }
            var earned = Game.GetGameRI() is { } gri ? gri.XPEarned.ToString() : "?";
            return $"xp={xp.GetCurrentXP()} needed={xp.GetNeededXP()} levelNeeds={xp.LevelNeededXP()} griXPEarned={earned}";
        }
        catch (Exception e)
        {
            return $"xp=? ({e.GetType().Name})";
        }
    }

    private static string Players()
    {
        var parts = new List<string>();
        try
        {
            var engine = Game.GetEngine();
            for (var i = 0; i < engine.GamePlayers.Count; i++)
            {
                var p = engine.GamePlayers[i]?.Actor?.Pawn as RPawnPlayer;
                parts.Add($"P{i + 1} {(p != null && p.IsValid ? $"{p.GetType().Name} {Characters.SplitScreenHealthShare.Describe(p)}" : "no pawn")}");
            }
        }
        catch (Exception e)
        {
            parts.Add($"? ({e.GetType().Name})");
        }
        return string.Join(" | ", parts);
    }

    // ------------------------------------------------------------------ the experience system

    private static void XpHook(MExperienceSystem self, string what, Action original)
    {
        var before = XpState(self);
        original();
        try
        {
            Log("xp", 1500, $"XP: {what}: {before} -> {XpState(self)}");
        }
        catch
        {
            // logging only
        }
    }

    [Redirect(typeof(MExperienceSystem), nameof(MExperienceSystem.AwardXP), IncludeOverrides = true)]
    private static void AwardXP(MExperienceSystem self, MExperienceSystem.XPType type) =>
        XpHook(self, $"AwardXP({type})", () => self.AwardXP(type));

    [Redirect(typeof(MExperienceSystem), nameof(MExperienceSystem.AwardMiscXP), IncludeOverrides = true)]
    private static void AwardMiscXP(MExperienceSystem self, int amount, FString name, bool b) =>
        XpHook(self, $"AwardMiscXP({amount}, '{name}', {b})", () => self.AwardMiscXP(amount, name, b));

    [Redirect(typeof(MExperienceSystem), nameof(MExperienceSystem.AwardBankedXP), IncludeOverrides = true)]
    private static void AwardBankedXP(MExperienceSystem self) =>
        XpHook(self, "AwardBankedXP", () => self.AwardBankedXP());

    [Redirect(typeof(MExperienceSystem), nameof(MExperienceSystem.AwardXPImmediately), IncludeOverrides = true)]
    private static void AwardXPImmediately(MExperienceSystem self) =>
        XpHook(self, "AwardXPImmediately", () => self.AwardXPImmediately());

    // The XP screen / counter: which player it is shown for.
    [Redirect(typeof(MExperienceSystem), nameof(MExperienceSystem.SpawnXPSequence), IncludeOverrides = true)]
    private static void SpawnXPSequence(MExperienceSystem self, int amount, Actor forActor, RGameInfo.EGameAction action, float delay)
    {
        try
        {
            Log("xpscreen", 1500, $"XP: SpawnXPSequence({amount}, {action}, delay {delay}) for {Who(forActor)} ({forActor?.GetType().Name ?? "null"}); {XpState(self)}");
        }
        catch
        {
            // logging only
        }
        self.SpawnXPSequence(amount, forActor, action, delay);
    }

    // ------------------------------------------------------------------ per player

    // ExperienceAwarded is hooked in SplitScreenUpgradeShare (which passes it on to the other player); it logs through here.
    public static void NoteXp(string msg)
    {
        try
        {
            Log("xp", 1500, $"XP: {msg}; {XpState(null)}");
        }
        catch
        {
            // logging only
        }
    }

    private static void PcHook(RPlayerController self, string what, Action original)
    {
        try
        {
            Log("xppc", 1500, $"XP: {what} on {Who(self)}'s controller; {XpState(null)}");
        }
        catch
        {
            // logging only
        }
        original();
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.OnAwardXP), IncludeOverrides = true)]
    private static void OnAwardXP(RPlayerController self, RSeqAct_AwardXP action) =>
        PcHook(self, $"OnAwardXP ({action?.Name.ToString() ?? "null"})", () => self.OnAwardXP(action));

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.LevelUpImminent), IncludeOverrides = true)]
    private static void LevelUpImminent(RPlayerController self) =>
        PcHook(self, "LevelUpImminent", () => self.LevelUpImminent());

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.DelayedLevelUp), IncludeOverrides = true)]
    private static void DelayedLevelUp(RPlayerController self, int level) =>
        PcHook(self, $"DelayedLevelUp({level})", () => self.DelayedLevelUp(level));

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.LevelUp), IncludeOverrides = true)]
    private static void LevelUp(RPlayerController self) =>
        PcHook(self, "LevelUp", () => self.LevelUp());

    // OpenLevelUpOrMap is redirected in Gameplay\SplitScreenMenuInput.cs (P2's Back opens P1's map), so not logged here.

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.SaveAfterXPAward), IncludeOverrides = true)]
    private static void SaveAfterXPAward(RPlayerController self) =>
        PcHook(self, "SaveAfterXPAward", () => self.SaveAfterXPAward());

    // Whether the game lets a player's health refill; logged only when a player's answer changes (it is asked often).
    private static readonly Dictionary<string, bool> s_canReplenish = new();

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.CanReplenishHealth), IncludeOverrides = true)]
    private static bool CanReplenishHealth(RPlayerController self)
    {
        var r = self.CanReplenishHealth();
        if (r && Characters.SplitScreenHealthShare.BlockRegen(self.Pawn as RPawnPlayer))
        {
            r = false; // P2 doesn't regenerate (p2_no_regen)
        }
        try
        {
            var who = Who(self);
            if (!s_canReplenish.TryGetValue(who, out var old) || old != r)
            {
                s_canReplenish[who] = r;
                Log("canrep", 400, $"Health: CanReplenishHealth for {who}: {r}");
            }
        }
        catch
        {
            // logging only
        }
        return r;
    }

    // ------------------------------------------------------------------ health watcher

    private sealed class State
    {
        public IntPtr Pawn;
        public int Health;
        public int Max;
        public bool Replenishing;
        public string Armour = "";
        public string ArmourMax = "";
        public int RiseStart = -1; // health when the current rise began
        public long RiseLast;
    }

    private static readonly State[] s_state = { new(), new(), new(), new() };
    private static long s_next;
    private static long s_summaryAt;

    public override void OnTick()
    {
        base.OnTick();
        if (!ModLog.Enabled)
        {
            return;
        }
        try
        {
            var now = Environment.TickCount64;
            if (now < s_next)
            {
                return;
            }
            s_next = now + 200;
            var info = Game.GetGameInfo();
            if (info == null || info.IsFrontend())
            {
                return;
            }

            var engine = Game.GetEngine();
            for (var i = 0; i < engine.GamePlayers.Count && i < s_state.Length; i++)
            {
                WatchPlayer(i, engine.GamePlayers[i]?.Actor?.Pawn as RPawnPlayer, s_state[i], now);
            }

            if (s_summaryAt != 0 && now >= s_summaryAt)
            {
                s_summaryAt = 0;
                Log("summary", 400, $"Health: 6 s after a refill started: {Players()}; {XpState(null)}");
            }
        }
        catch (Exception e)
        {
            Log("fail", 10, $"Health: watcher failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private static void WatchPlayer(int i, RPawnPlayer? p, State s, long now)
    {
        var who = $"P{i + 1}";
        if (p == null || !p.IsValid)
        {
            if (s.Pawn != IntPtr.Zero)
            {
                s.Pawn = IntPtr.Zero;
                Log("pawn", 400, $"Health: {who} has no pawn now");
            }
            return;
        }

        var health = p.Health;
        var max = p.HealthMax;
        var replenishing = p.bReplenishHealth;
        string armour, armourMax;
        try
        {
            armour = Join(p.CurrentArmourLevels);
            armourMax = Join(p.CurrentArmourMaxima);
        }
        catch
        {
            armour = armourMax = "?";
        }

        if (s.Pawn != p.Ptr)
        {
            s.Pawn = p.Ptr;
            s.Health = health;
            s.Max = max;
            s.Replenishing = replenishing;
            s.Armour = armour;
            s.ArmourMax = armourMax;
            s.RiseStart = -1;
            Log("pawn", 400, $"Health: {who} pawn {p.GetType().Name}: {Characters.SplitScreenHealthShare.Describe(p)}");
            return;
        }

        if (replenishing != s.Replenishing)
        {
            Log("replenish", 1500, $"Health: {who} gradual refill {(replenishing ? "STARTED" : "stopped")} at {health}/{max}");
            if (replenishing)
            {
                s_summaryAt = now + 6000;
            }
        }

        if (max != s.Max || armourMax != s.ArmourMax)
        {
            Log("max", 1500, $"Health: {who} maximum changed: health {s.Max} -> {max}, armour max {s.ArmourMax} -> {armourMax}");
        }

        // A rise in health is reported once it has stopped rising for a second, as one line with the total.
        if (health < s.Health && s.RiseStart >= 0)
        {
            s.RiseStart = -1; // hit during a refill: start counting again
        }
        if (health > s.Health)
        {
            if (s.RiseStart < 0)
            {
                s.RiseStart = s.Health;
            }
            s.RiseLast = now;
        }
        else if (s.RiseStart >= 0 && now - s.RiseLast > 1000)
        {
            Log("rise", 1500, $"Health: {who} recovered {s.RiseStart} -> {health}/{max} (+{health - s.RiseStart}){(replenishing ? " (refilling)" : "")}");
            s.RiseStart = -1;
        }

        if (health <= 0 && s.Health > 0)
        {
            Log("down", 400, $"Health: {who} is down (health 0)");
        }

        if (armour != s.Armour && armour != "?" && s.Armour != "?")
        {
            Log("armour", 1500, $"Health: {who} armour {s.Armour} -> {armour} (max {armourMax})");
        }

        s.Health = health;
        s.Max = max;
        s.Replenishing = replenishing;
        s.Armour = armour;
        s.ArmourMax = armourMax;
    }

    private static string Join(TArray<int>? a)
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
}
