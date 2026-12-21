using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// EXPERIMENTAL (2026-12-19): the first 20 of the 234 game functions that always work on P1, made to work for the player
// who is really acting. The game keeps "the player" in one slot (RGameInfo.CachedPC) that RGameInfo.GetPC returns. For the
// length of one call the slot holds the acting player, then P1 is put back, also when the call fails.
//
// Two kinds:
//   As(...)     one player acts (a thrown object, a grate, a gadget): the call runs with that player in the slot
//   ForAll(...) a level switch that should count for everyone (no running, no takedowns): P1's call runs as always, then
//               once more for each other player
// Left on P1 on purpose: saving, loading, story, XP and combo awards, menus, HUD pieces, and everything that goes through
// CurrentBossPawn (Deadshot, Bane), because the game sets that on P1 only.
//
// Options: player_hooks (default true) turns all of it off; player_hooks_off is a comma list of names (the first argument
// of As/ForAll below) to turn single ones off. Logged as "PlayerHooks:", once per function and player.
// Backup from before this file: Release\Backups\SplitScreenMod-AO-2026-12-19-before-player-hooks
[Script]
public sealed class SplitScreenPlayerHooks : Script
{
    private static readonly HashSet<string> s_once = new();
    private static bool s_repeating;
    private static Pawn? s_grateUser;

    private static void LogOnce(string key, string msg)
    {
        if (s_once.Add(key))
        {
            ModLog.Write("PlayerHooks: " + msg);
        }
    }

    private static bool On(string name)
    {
        try
        {
            var o = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            if (o == null)
            {
                return true;
            }
            if (o.TryGetValue("player_hooks", out var v) && !Convert.ToBoolean(v))
            {
                return false;
            }
            return !o.TryGetValue("player_hooks_off", out var off) ||
                   !(off?.ToString() ?? "").Split(',').Any(x => x.Trim().Equals(name, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return true;
        }
    }

    private static int Count()
    {
        try
        {
            return Math.Min(Game.GetEngine().GamePlayers.Count, 4);
        }
        catch
        {
            return 0;
        }
    }

    private static RPlayerController? Player(int i)
    {
        var ps = Game.GetEngine().GamePlayers;
        return i < ps.Count && ps[i]?.Actor is RPlayerController { IsValid: true } pc ? pc : null;
    }

    // Which of P1-P4 has this pawn; -1 for enemies, nothing, or a player without a pawn
    private static int IndexOf(Actor? pawn)
    {
        if (pawn == null || !pawn.IsValid)
        {
            return -1;
        }
        for (var i = 0; i < Count(); i++)
        {
            if (Player(i)?.Pawn is { } p && p.Ptr == pawn.Ptr)
            {
                return i;
            }
        }
        return -1;
    }

    // Finding the player must never break the game's own call: any failure means "leave it on P1".
    private static int Who(string name, Func<int> find)
    {
        try
        {
            return Count() >= 2 && On(name) ? find() : -1;
        }
        catch (Exception e)
        {
            LogOnce(name + ":find", $"{name}: could not tell which player it is for ({e.GetType().Name}: {e.Message}); left on P1");
            return -1;
        }
    }

    private static T As<T>(string name, int player, Func<T> call)
    {
        RGameInfo? gi = null;
        RPlayerController? before = null;
        var changed = false;
        if (player > 0)
        {
            try
            {
                if (Player(player) is { Pawn: { IsValid: true } } pc && Game.GetGameInfo() is RGameInfo { CachedPC: { IsValid: true } cached } g)
                {
                    gi = g;
                    before = cached;
                    g.CachedPC = pc;
                    changed = true;
                    LogOnce($"{name}:{player}", $"{name} now works on P{player + 1} (the game would have used P1)");
                }
            }
            catch (Exception e)
            {
                LogOnce(name + ":swap", $"{name}: switching player failed ({e.GetType().Name}: {e.Message})");
            }
        }
        try
        {
            return call();
        }
        finally
        {
            if (changed)
            {
                gi!.CachedPC = before!;
            }
        }
    }

    private static void As(string name, int player, Action call) => As(name, player, () =>
    {
        call();
        return true;
    });

    private static void ForAll(string name, Action call)
    {
        call(); // P1, as always
        if (s_repeating || Count() < 2 || !On(name))
        {
            return;
        }
        s_repeating = true;
        try
        {
            for (var i = 1; i < Count(); i++)
            {
                if (Player(i)?.Pawn is RPawnPlayer { IsValid: true })
                {
                    As(name, i, call);
                }
            }
        }
        catch (Exception e)
        {
            LogOnce(name + ":all", $"{name}: repeating for the other players failed ({e.GetType().Name}: {e.Message})");
        }
        finally
        {
            s_repeating = false;
        }
    }

    // ---- 1-5: knockout cameras: only P1's camera was released from looking at the enemy, also when P2-P4 did the move ----
    private static void ReleaseLook(string name, RBMDeathCutscene? cutscene, Action call)
    {
        // read before the call: the cutscene can be gone after it
        var who = Who(name, () => IndexOf(cutscene?.CutsceneKiller));
        call();
        if (who <= 0)
        {
            return;
        }
        try
        {
            (Player(who)?.PlayerCamera as R3rdPersonCamera)?.StopLookAt();
            LogOnce($"{name}:{who}", $"{name}: P{who + 1}'s camera released too");
        }
        catch (Exception e)
        {
            LogOnce(name + ":look", $"{name}: releasing the camera failed ({e.GetType().Name}: {e.Message})");
        }
    }

    [Redirect(typeof(RBMDeathCutscene_FinalCounterCam), nameof(RBMDeathCutscene_FinalCounterCam.OnDeactivate))]
    private static void FinalCounter(RBMDeathCutscene_FinalCounterCam self) =>
        ReleaseLook("FinalCounterCam", self.Cutscene as RBMDeathCutscene, () => self.OnDeactivate());

    [Redirect(typeof(RBMDeathCutscene_FinalTakedownCam), nameof(RBMDeathCutscene_FinalTakedownCam.OnDeactivate))]
    private static void FinalTakedown(RBMDeathCutscene_FinalTakedownCam self) =>
        ReleaseLook("FinalTakedownCam", self.Cutscene as RBMDeathCutscene, () => self.OnDeactivate());

    [Redirect(typeof(RBMDeathCutscene_FloorTakedownCam), nameof(RBMDeathCutscene_FloorTakedownCam.OnDeactivate))]
    private static void FloorTakedown(RBMDeathCutscene_FloorTakedownCam self) =>
        ReleaseLook("FloorTakedownCam", self.Cutscene as RBMDeathCutscene, () => self.OnDeactivate());

    [Redirect(typeof(RBMVenomFinishMove_ShoulderCam), nameof(RBMVenomFinishMove_ShoulderCam.OnDeactivate))]
    private static void VenomFinish(RBMVenomFinishMove_ShoulderCam self) =>
        ReleaseLook("VenomFinishCam", self.Cutscene as RBMDeathCutscene, () => self.OnDeactivate());

    [Redirect(typeof(MBMFinishMove_FireflyStrikeCam), nameof(MBMFinishMove_FireflyStrikeCam.OnDeactivate))]
    private static void FireflyStrike(MBMFinishMove_FireflyStrikeCam self) =>
        ReleaseLook("FireflyStrikeCam", self.Cutscene as RBMDeathCutscene, () => self.OnDeactivate());

    // ---- 6: the knockout camera after a thrown object went to P1 with P1 as the attacker, whoever threw it ----
    [Redirect(typeof(RBMCombatThrownObject), nameof(RBMCombatThrownObject.CheckFinalCam))]
    private static void ThrownFinal(RBMCombatThrownObject self, RPawnCombat hitPawn) =>
        As("ThrownObjectCam", Who("ThrownObjectCam", () => IndexOf(self.ThrownBy)), () => self.CheckFinalCam(hitPawn));

    // ---- 7: the fight camera's "keep the enemy in view" asked whether P1 uses a controller ----
    [Redirect(typeof(RPawnPlayerCombat), nameof(RPawnPlayerCombat.UpdateKeepInViewTarget))]
    private static void KeepInView(RPawnPlayerCombat self, float maxYaw) =>
        As("KeepInView", Who("KeepInView", () => IndexOf(self)), () => self.UpdateKeepInViewTarget(maxYaw));

    // ---- 8: levels that forbid some gadgets looked the gadget up on P1; anyone else's was never found, so all were refused ----
    [Redirect(typeof(RSeqAct_StopPlayerUsingGadgets), nameof(RSeqAct_StopPlayerUsingGadgets.CannotUseGadget))]
    private static bool CannotUse(RSeqAct_StopPlayerUsingGadgets self, RInventoryGadget gadget) =>
        As("CannotUseGadget", Who("CannotUseGadget", () => IndexOf(gadget?.Owner)), () => self.CannotUseGadget(gadget));

    // ---- 9: mines only noticed P1 running. Now the player nearest to the mine ----
    [Redirect(typeof(RThugMineBase), nameof(RThugMineBase.PlayerIsRunning))]
    private static bool MineRunning(RThugMineBase self) =>
        As("MineRunning", Who("MineRunning", () => Nearest(self.Location)), () => self.PlayerIsRunning());

    private static int Nearest(Vector3 at)
    {
        var best = -1;
        var bestDist = float.MaxValue;
        for (var i = 0; i < Count(); i++)
        {
            if (Player(i)?.Pawn is { IsValid: true } p && Vector3.DistanceSquared(p.Location, at) is var d && d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        return best;
    }

    // ---- 10-11: evidence switched on by the level during a scan was handed to P1's scanner. Now the player in the case file ----
    private static int Investigating()
    {
        for (var i = 0; i < Count(); i++)
        {
            if ((Player(i)?.Pawn as RPawnPlayer)?.CurrentSpecialMove is { mIsCaseFileMove: true })
            {
                return i;
            }
        }
        return -1;
    }

    [Redirect(typeof(MEvidenceLinkBase), nameof(MEvidenceLinkBase.OnToggle))]
    private static void EvidenceLink(MEvidenceLinkBase self, SeqAct_Toggle action) =>
        As("EvidenceLink", Who("EvidenceLink", Investigating), () => self.OnToggle(action));

    [Redirect(typeof(RForensicDnaSplatStatic), nameof(RForensicDnaSplatStatic.OnToggle))]
    private static void EvidenceToggle(RForensicDnaSplatStatic self, SeqAct_Toggle action) =>
        As("EvidenceToggle", Who("EvidenceToggle", Investigating), () => self.OnToggle(action));

    // ---- 12-15: pulling a grate open used P1's character's move, whoever pulled ----
    // StartRemoveAttempt gets the right pawn and asks for the move inside; it is only watched here.
    [Redirect(typeof(RRemoveableGrate), nameof(RRemoveableGrate.StartRemoveAttempt))]
    private static void GrateStart(RRemoveableGrate self, Pawn user, Vector3 at)
    {
        var before = s_grateUser;
        s_grateUser = user;
        try
        {
            self.StartRemoveAttempt(user, at);
        }
        finally
        {
            s_grateUser = before;
        }
    }

    private static RSpecialMoveConfig GrateMove(Func<RSpecialMoveConfig> call) =>
        As("GrateMove", Who("GrateMove", () => IndexOf(s_grateUser)), call);

    [Redirect(typeof(RRemoveableGrate), nameof(RRemoveableGrate.GetOpenGrateInsideMove))]
    private static RSpecialMoveConfig GrateInside(RRemoveableGrate self) => GrateMove(() => self.GetOpenGrateInsideMove());

    [Redirect(typeof(RRemoveableGrate), nameof(RRemoveableGrate.GetOpenGrateOutsideMove))]
    private static RSpecialMoveConfig GrateOutside(RRemoveableGrate self) => GrateMove(() => self.GetOpenGrateOutsideMove());

    [Redirect(typeof(RRemoveableGrate), nameof(RRemoveableGrate.GetOpenTowerDoorOutsideMove))]
    private static RSpecialMoveConfig GrateTower(RRemoveableGrate self) => GrateMove(() => self.GetOpenTowerDoorOutsideMove());

    [Redirect(typeof(RRemoveableGrate), nameof(RRemoveableGrate.GetHarpoonOpenGrateMove))]
    private static RSpecialMoveConfig GrateHarpoon(RRemoveableGrate self) => GrateMove(() => self.GetHarpoonOpenGrateMove());

    // ---- 16-20: level switches that only reached P1, now every player ----
    [Redirect(typeof(RSeqAct_DisableTakedowns), nameof(RSeqAct_DisableTakedowns.Activated))]
    private static void Takedowns(RSeqAct_DisableTakedowns self) => ForAll("DisableTakedowns", () => self.Activated());

    [Redirect(typeof(RSeqAct_StopPlayerAction), nameof(RSeqAct_StopPlayerAction.Activated))]
    private static void StopAction(RSeqAct_StopPlayerAction self) => ForAll("StopPlayerAction", () => self.Activated());

    [Redirect(typeof(MSeqAct_SafeToInterrogate), nameof(MSeqAct_SafeToInterrogate.Activated))]
    private static void Interrogate(MSeqAct_SafeToInterrogate self) => ForAll("SafeToInterrogate", () => self.Activated());

    [Redirect(typeof(RSeqAct_DrainJammerGadget), nameof(RSeqAct_DrainJammerGadget.Activated))]
    private static void DrainJammer(RSeqAct_DrainJammerGadget self) => ForAll("DrainJammer", () => self.Activated());

    [Redirect(typeof(RSeqAct_MagneticBlastResetPlayer), nameof(RSeqAct_MagneticBlastResetPlayer.Activated))]
    private static void MagneticReset(RSeqAct_MagneticBlastResetPlayer self) => ForAll("MagneticReset", () => self.Activated());
}
