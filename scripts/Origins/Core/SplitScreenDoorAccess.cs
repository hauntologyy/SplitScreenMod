using BmSDK;
using BmSDK.BmGame;

namespace Etkramer.SplitScreen.World;

// Doors for every character (2026-12-13; user: P2 couldn't open certain doors inside an interior, the Cargo Ship).
// Doors that change area (RLevelTransitionDoorBase) carry one flag per character (bUsableByBatman, bUsableByNinjaBruce,
// bUsableByDeathStroke, ...) and the game asks IsDoorUsableBy(pawn) before offering or opening them. Story doors are
// made for Batman, so an extra player picked as another character (Ninja Bruce, Deathstroke...) is refused.
// Fix: when the game says no to an extra player (P2-P4) and the door is usable by Batman, the answer becomes yes.
// Locked doors stay locked: they're refused elsewhere (DoorLocked / IsActive), not by this check.
// Option door_any_character = true. Logged as "Doors:" once per door and player.
// Not confirmed in game yet that this is the check that refused P2 (the dev 'doors' debug command lists it).
[Script]
public sealed class SplitScreenDoorAccess : Script
{
    private static readonly HashSet<(nint, int)> s_logged = new();

    private static bool Enabled()
    {
        try
        {
            var o = SplitScreen.Instance?.Options;
            if (o != null && o.TryGetValue("door_any_character", out var v))
            {
                return Convert.ToBoolean(v);
            }
        }
        catch
        {
            // default
        }
        return true;
    }

    private static int PlayerIndex(RPawnPlayer? pawn)
    {
        if (pawn == null)
        {
            return -1;
        }
        var e = Game.GetEngine();
        for (var i = 0; i < e.GamePlayers.Count; i++)
        {
            if (ReferenceEquals(e.GamePlayers[i]?.Actor?.Pawn, pawn))
            {
                return i;
            }
        }
        return -1;
    }

    [Redirect(typeof(RLevelTransitionDoorBase), nameof(RLevelTransitionDoorBase.IsDoorUsableBy), IncludeOverrides = true)]
    private static bool IsDoorUsableBy(RLevelTransitionDoorBase self, RPawnPlayer pawn)
    {
        var usable = self.IsDoorUsableBy(pawn);
        if (usable || !Enabled())
        {
            return usable;
        }
        try
        {
            var i = PlayerIndex(pawn);
            if (i < 1 || !self.bUsableByBatman)
            {
                return usable;
            }
            if (s_logged.Add((self.Ptr, i)))
            {
                ModLog.Write($"Doors: {self.Name} is made for Batman and refused P{i + 1} ({pawn.Class.Name}): let them use it");
            }
            return true;
        }
        catch (Exception e)
        {
            ModLog.Write($"Doors: check failed: {e.GetType().Name}: {e.Message}");
            return usable;
        }
    }

    // Items for every character (2026-12-17; user: make items directly interactable for other players). Bytecode read
    // in game: every interactable item (RInteractableItem: wall panels, switches, vents, grates, posters...) asks
    // IsUsableBy(PC) from IsActive, which matches PC.CombatPawn.CharacterName against the same per-character flags as
    // doors (bUsableByBatman, ...). The rest of the item's use already runs on the player who pressed it (UsedBy(PC.Pawn),
    // the use move on PC.Pawn), so only this check kept P2-P4 out when they aren't Batman. Same rule as doors: an item
    // Batman may use is usable by P2-P4 whatever character they are. Option item_any_character = true. Logged "Items:".
    private static bool ItemsEnabled()
    {
        try
        {
            var o = SplitScreen.Instance?.Options;
            if (o != null && o.TryGetValue("item_any_character", out var v))
            {
                return Convert.ToBoolean(v);
            }
        }
        catch
        {
            // default
        }
        return true;
    }

    private static int PcIndex(RPlayerController? pc)
    {
        if (pc == null)
        {
            return -1;
        }
        var e = Game.GetEngine();
        for (var i = 0; i < e.GamePlayers.Count; i++)
        {
            if (ReferenceEquals(e.GamePlayers[i]?.Actor, pc))
            {
                return i;
            }
        }
        return -1;
    }

    [Redirect(typeof(RInteractableItem), nameof(RInteractableItem.IsUsableBy), IncludeOverrides = true)]
    private static bool IsItemUsableBy(RInteractableItem self, RPlayerController pc)
    {
        var usable = self.IsUsableBy(pc);
        if (usable || !ItemsEnabled())
        {
            return usable;
        }
        try
        {
            var i = PcIndex(pc);
            if (i < 1 || !self.bUsableByBatman)
            {
                return usable;
            }
            if (s_logged.Add((self.Ptr, i)))
            {
                ModLog.Write($"Items: {self.Name} ({self.Class.Name}) is made for Batman and refused P{i + 1} ({pc.Pawn?.Class.Name}): let them use it");
            }
            return true;
        }
        catch (Exception e)
        {
            ModLog.Write($"Items: check failed: {e.GetType().Name}: {e.Message}");
            return usable;
        }
    }
}
