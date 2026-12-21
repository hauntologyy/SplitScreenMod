using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using Etkramer.SplitScreen.World;
using Ability = BmSDK.BmGame.MWayneTechUpgradeSystem.ECharacterAbility;

namespace Etkramer.SplitScreen.Characters;

// Batman's upgrades for P2, and the XP popup for both players.
//
// 1. Upgrades (option p2_batman_upgrades). Origins checks upgrades through HasUpgrade(ability) on the player's pawn and
//    controller; for P2 (e.g. Deathstroke) the answer is "no" for Batman's WayneTech upgrades. When P2 is asked about an
//    upgrade in the list and Batman (P1) has it, the answer becomes "yes". The default list is Batman's combat and
//    predator upgrades: armour, critical strikes, free-flow focus, special-combo boost (5x), double special combo,
//    special-combo takedowns, silent/quiet takedowns. Gadget upgrades are left out (P2 has its own gadgets); add names
//    from the ECharacterAbility list (or "all") to share more. "none" turns it off.
//    Every ability P2 is asked about is logged once as "Upgrades:", with the game's answer and what was returned, so the
//    log shows which upgrades the game checks for P2.
//
// 2. XP popup (option shared_xp_popup). The game tells only one player's pawn (P2's) that XP was awarded
//    (ExperienceAwarded): that pawn shows the XP counter and refills. The XP total is shared and is added before this
//    call, so passing the same call to the other player shows P1 the counter too without adding XP twice.
[Script]
public sealed class SplitScreenUpgradeShare : Script
{
    private const string DefaultUpgrades =
        "Batman_MeleeArmor1, Batman_MeleeArmor2, Batman_MeleeArmor3, Batman_MeleeArmor4, " +
        "Batman_BallisticArmor1, Batman_BallisticArmor2, Batman_BallisticArmor3, Batman_BallisticArmor4, " +
        "Batman_CriticalStrikes, Batman_CounterCriticalStrikes, Batman_FreeFlowFocus, " +
        "Batman_SpecialComboBoost, Batman_DoubleSpecialCombatMove, Batman_SpecialComboMultipleTakedown, " +
        "Batman_SpecialComboDisarmAndDestroy, Batman_SilentTakedown, Batman_SilentKnockoutSmash, Batman_MovementStealth";

    private static HashSet<Ability>? s_shared;
    private static bool s_sharedAll;
    private static int s_logs;
    private static bool s_asking;
    private static bool s_xpMirroring;
    private static readonly HashSet<string> s_logged = new();

    private static void Log(string msg)
    {
        if (s_logs++ < ModLog.Cap(400))
        {
            ModLog.Write($"Upgrades: {msg}");
        }
    }

    public override void OnEnterGame()
    {
        base.OnEnterGame();
        s_shared = null; // re-read the options
        s_free = null;
        s_logged.Clear();
    }

    private static HashSet<Ability> Shared()
    {
        if (s_shared != null)
        {
            return s_shared;
        }
        var set = new HashSet<Ability>();
        s_sharedAll = false;
        var text = DefaultUpgrades;
        try
        {
            if (SplitScreen.Instance.Options.TryGetValue("p2_batman_upgrades", out var v) && v != null)
            {
                text = v.ToString() ?? DefaultUpgrades;
            }
        }
        catch
        {
            // default list
        }
        var unknown = new List<string>();
        foreach (var raw in text.Split(',', ';', ' ', '\n', '\t'))
        {
            var name = raw.Trim().Trim('"', '[', ']');
            if (name.Length == 0)
            {
                continue;
            }
            if (name.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                s_sharedAll = true;
            }
            else if (name.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                set.Clear();
                s_sharedAll = false;
                break;
            }
            else if (System.Enum.TryParse<Ability>(name, true, out var a))
            {
                set.Add(a);
            }
            else
            {
                unknown.Add(name);
            }
        }
        s_shared = set;
        Log($"sharing with P2: {(s_sharedAll ? "all of Batman's upgrades" : set.Count + " upgrades (" + string.Join(", ", set) + ")")}" +
            (unknown.Count > 0 ? $"; unknown names ignored: {string.Join(", ", unknown)}" : ""));
        return set;
    }

    private static int IndexOfPc(RPlayerController pc)
    {
        var engine = Game.GetEngine();
        for (var i = 0; i < engine.GamePlayers.Count; i++)
        {
            if (ReferenceEquals(engine.GamePlayers[i]?.Actor, pc))
            {
                return i;
            }
        }
        return -1;
    }

    // Does Batman (P1) have it? Asked of P1's pawn, else the game's upgrade system.
    private static bool BatmanHas(Ability a)
    {
        if (SplitScreenHealthShare.Batman() is { } batman)
        {
            return batman.HasUpgrade(a);
        }
        return Game.GetGameInfo() is RGameInfo gi && gi.mWayneTechUpgrade is { } sys && sys.IsValid && sys.HasUpgrade(a);
    }

    // 3. Free upgrades in split screen (option splitscreen_free_upgrades, default critical strikes and counter critical
    //    strikes). While 2+ players are in the story, every player is told they have these upgrades even if the save
    //    hasn't unlocked them; the save is never changed, so solo play keeps the save's real upgrades. An upgrade the save
    //    already has (e.g. given early by the Vengeance Overhaul, or bought) is answered by the game as usual. "none" = off.
    private const string DefaultFree = "Batman_CriticalStrikes, Batman_CounterCriticalStrikes";
    private static HashSet<Ability>? s_free;

    private static HashSet<Ability> Free()
    {
        if (s_free != null)
        {
            return s_free;
        }
        var set = new HashSet<Ability>();
        var text = DefaultFree;
        try
        {
            if (SplitScreen.Instance.Options.TryGetValue("splitscreen_free_upgrades", out var v) && v != null)
            {
                text = v.ToString() ?? DefaultFree;
            }
        }
        catch
        {
            // default list
        }
        foreach (var raw in text.Split(',', ';', ' ', '\n', '\t'))
        {
            var name = raw.Trim().Trim('"', '[', ']');
            if (name.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                set.Clear();
                break;
            }
            if (name.Length > 0 && System.Enum.TryParse<Ability>(name, true, out var a))
            {
                set.Add(a);
            }
        }
        s_free = set;
        Log($"free in split screen for every player: {(set.Count == 0 ? "none" : string.Join(", ", set))}");
        return set;
    }

    private static bool Answer(int index, string kind, Ability a, bool own)
    {
        if (index < 0 || s_asking || !SplitScreenHealthShare.InStory())
        {
            return own;
        }
        if (!own && Game.GetEngine().GamePlayers.Count >= 2 && Free().Contains(a))
        {
            if (s_logged.Add($"free{index}{kind}{a}"))
            {
                Log($"P{index + 1}'s {kind} asked HasUpgrade({a}): game says False -> True (splitscreen_free_upgrades)");
            }
            return true;
        }
        if (index == 0)
        {
            return own;
        }
        s_asking = true;
        try
        {
            var set = Shared();
            var listed = s_sharedAll ? a.ToString().StartsWith("Batman_") : set.Contains(a);
            var batman = !own && listed && BatmanHas(a);
            var result = own || batman;
            var key = $"{index}{kind}{a}{own}{result}";
            if (s_logged.Add(key))
            {
                Log($"P{index + 1}'s {kind} asked HasUpgrade({a}): game says {own}" +
                    (own ? "" : listed ? (batman ? ", Batman has it -> True" : ", Batman doesn't have it either") : " (not in p2_batman_upgrades)"));
            }
            return result;
        }
        catch (Exception e)
        {
            Log($"HasUpgrade({a}) failed: {e.GetType().Name}: {e.Message}");
            return own;
        }
        finally
        {
            s_asking = false;
        }
    }

    [Redirect(typeof(RPawnPlayer), nameof(RPawnPlayer.HasUpgrade), IncludeOverrides = true)]
    private static bool PawnHasUpgrade(RPawnPlayer self, Ability a)
    {
        var own = self.HasUpgrade(a);
        return Answer(SplitScreenHealthShare.IndexOf(self), "pawn", a, own);
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.HasUpgrade), IncludeOverrides = true)]
    private static bool ControllerHasUpgrade(RPlayerController self, Ability a)
    {
        var own = self.HasUpgrade(a);
        return Answer(IndexOfPc(self), "controller", a, own);
    }

    // ------------------------------------------------------------------ XP popup for every player

    private static readonly Dictionary<IntPtr, (int Amount, long At)> s_xpShared = new();

    [Redirect(typeof(RPawnPlayer), nameof(RPawnPlayer.ExperienceAwarded), IncludeOverrides = true)]
    private static void ExperienceAwarded(RPawnPlayer self, int amount)
    {
        var who = SplitScreenHealthShare.IndexOf(self) is var i && i >= 0 ? $"P{i + 1}" : self.GetType().Name;
        XpHealthLog.NoteXp($"ExperienceAwarded({amount}) on {who}'s pawn ({self.GetType().Name}){(s_xpMirroring ? " (shared by the mod)" : "")}");
        // 3-4 players: if the game also tells this pawn about an award the mod just shared to it (same amount, within
        // 0.3 s), it's the same popup: shown once, not shared again.
        var now = Environment.TickCount64;
        if (!s_xpMirroring && s_xpShared.TryGetValue(self.Ptr, out var last) && last.Amount == amount && now - last.At < 300)
        {
            s_xpShared.Remove(self.Ptr);
            Log($"{who}: the game's own XP popup ({amount}) was already shared to it: shown once");
            return;
        }
        if (s_xpMirroring)
        {
            s_xpShared[self.Ptr] = (amount, now);
        }
        self.ExperienceAwarded(amount);
        if (s_xpMirroring || !SplitScreenHealthShare.Option("shared_xp_popup") || !SplitScreenHealthShare.InStory() || i < 0)
        {
            return;
        }
        s_xpMirroring = true;
        try
        {
            foreach (var other in SplitScreenHealthShare.OtherLive(self))
            {
                other.ExperienceAwarded(amount);
            }
        }
        catch (Exception e)
        {
            Log($"sharing the XP popup failed: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            s_xpMirroring = false;
        }
    }
}
