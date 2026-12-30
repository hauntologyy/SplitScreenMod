using BmSDK;
using BmSDK.BmGame;

namespace Etkramer.SplitScreen.World;

// Door interactions assume there is only one player. Without these redirects,
// when P2 uses a door the engine plays the open-door animation on P1 (because
// the door's internals call WorldInfo.Game.GetPC() which always returns P1). The door
// also picks which way to send the player from P1's side of it, so with P1 already
// through, P2 was sent back into the room they were in. RLevelTransitionDoor (e.g.
// building entrances) takes every player through together based on P1, so an extra
// player opening one just makes P1 open it.
[Script]
public class SplitScreenDoors : Script
{
    /// <summary>
    /// Who opened each door that is still opening or waiting for the level behind it to load.
    /// </summary>
    private static readonly Dictionary<RLevelTransitionDoorBase, RPlayerController> s_openers = [];

    // Doors kept from the last world are freed with it
    public override void OnEnterGame() => s_openers.Clear();

    [Redirect(
        typeof(RLevelTransitionDoorBase),
        nameof(RLevelTransitionDoorBase.Interact),
        AllowSubtypes = true
    )]
    private static void InteractRedirect(RLevelTransitionDoorBase self, RPlayerController PC)
    {
        if (self is BmSDK.BmScript.RLevelTransitionDoor && GameState.P1 is { Pawn: not null } p1)
        {
            PC = p1;
        }

        GameState.RunAsP1(GameState.GetPlayerIndex(PC), () => self.Interact(PC));

        if (self.IsInState("WaitingForLoad") || self.IsInState("Entering"))
        {
            s_openers[self] = PC;
        }
    }

    // AO: the repo redirects BeginState and EndState of the door's "Entering" state (State = "Entering"). Origins'
    // BmSDK has no state redirects, so the door's state is watched from OnTick instead: once a door that was opened has
    // left "WaitingForLoad" and "Entering", the repo's EndState clean-up runs. The BeginState half (playing the open
    // animation on the opener when the level behind the door loaded late) is not ported; Interact already runs as the
    // opener.
    public override void OnTick()
    {
        base.OnTick();
        if (s_openers.Count == 0)
        {
            return;
        }

        foreach (var door in s_openers.Keys.ToList())
        {
            if (door.IsValid && (door.IsInState("WaitingForLoad") || door.IsInState("Entering")))
            {
                continue;
            }

            s_openers.Remove(door);

            // Clears the flags that opening a door sets on the player. The game clears them on P1 only,
            // and while bOpeningDoor is set, no enemy can attack the player.
            foreach (var player in GameState.GetOtherPlayers().Where(player => player.bOpeningDoor))
            {
                player.bOpeningDoor = false;
                player.SetInvisibleToHelicopters(false);
            }
        }
    }

    /// <summary>
    /// Brings everyone else along once a player has gone through a door or another transition,
    /// because the game unloads the room they came from.
    /// </summary>
    /// <remarks>
    /// The game always saves as P1 here, no matter who opened the door.
    /// </remarks>
    [Redirect(typeof(RLevelTransition), nameof(RLevelTransition.SaveGame))]
    private static void SaveGameRedirect(
        RLevelTransition self,
        RPlayerController PC,
        float distInFront,
        bool inFront,
        RPlayerStartInLevel saveHere
    )
    {
        self.SaveGame(PC, distInFront, inFront, saveHere);

        var opener = self is RLevelTransitionDoorBase door
            ? s_openers.GetValueOrDefault(door, PC)
            : PC;
        if (opener?.CombatPawn is { } openerPawn)
        {
            GameState.TeleportOthers(opener, openerPawn.Location, openerPawn.Rotation);
        }
    }
}
