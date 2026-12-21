// DEV ONLY diagnostic (2026-12-11), not for release. After P2's last takedown on Titan Bane the game logs his fake
// death (NotifyShowdownFakeDeath), but on screen he never falls: he goes straight into his "spotted someone, about
// to charge" state. After P1's he plays the fake death. This logs ("TitanState: ...") every change of his fight
// state, about 10 times a second, and each call of the functions that move him in and out of it, with who each one
// points at, so a P1 run and a P2 run can be compared line by line.
using System;
using System.Collections.Generic;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

[Script]
public class SplitScreenTitanStateLog : Script
{
    private static readonly Dictionary<IntPtr, string> s_last = new();
    private static long s_next;
    private static int s_logs;

    private static void Log(string s)
    {
        if (s_logs++ < ModLog.Cap(2000))
        {
            ModLog.Write("TitanState: " + s);
        }
    }

    private static string Who(Pawn? p)
    {
        if (p == null)
        {
            return "none";
        }
        try
        {
            var engine = Game.GetEngine();
            for (var i = 0; i < engine.GamePlayers.Count; i++)
            {
                if (engine.GamePlayers[i]?.Actor?.Pawn?.Ptr == p.Ptr)
                {
                    return $"P{i + 1}";
                }
            }
        }
        catch
        {
        }
        return p.Name.ToString();
    }

    private static string Pawn(MPawnBossBaneTitanBase t)
    {
        var s = $"hp {t.Health}, showdown step {t.CurrentShowdownStep}, ended {t.bShowdownEnded}, player {Who(t.PlayerPawn)}";
        if (t is MPawnBossBaneTitan b)
        {
            s += $", health state {b.CurrentHealthState} (was {b.PreviousHealthState}), showdown started {b.bShowDownStarted}";
        }
        return s;
    }

    public override void OnTick()
    {
        var now = Environment.TickCount64;
        if (now < s_next)
        {
            return;
        }
        s_next = now + 100;
        try
        {
            if (!SplitScreenWorldGate.Settled || Game.GetEngine().GamePlayers.Count < 2)
            {
                return;
            }
            foreach (var t in Game.FindObjects<MPawnBossBaneTitanBase>())
            {
                if (!t.IsValid || t.IsClassDefaultObject)
                {
                    continue;
                }
                var state = Pawn(t);
                if (!s_last.TryGetValue(t.Ptr, out var was) || was != state)
                {
                    s_last[t.Ptr] = state;
                    Log($"{t.Name}: {state}");
                }
            }
            foreach (var b in Game.FindObjects<MBMBehaviour_BossBaneTitan>())
            {
                if (!b.IsValid || b.IsClassDefaultObject)
                {
                    continue;
                }
                var state = $"state {b.APS_State} (previous {b.PreviousState}), player {Who(b.PlayerPawn)}";
                if (!s_last.TryGetValue(b.Ptr, out var was) || was != state)
                {
                    s_last[b.Ptr] = state;
                    Log($"{b.Name}: {state}");
                }
            }
        }
        catch (Exception e)
        {
            Log($"failed: {e.GetType().Name}: {e.Message}");
            s_next = now + 5000;
        }
    }

    [Redirect(typeof(MPawnBossBaneTitan), nameof(MPawnBossBaneTitan.CutToFakeDeath))]
    private static void CutToFakeDeath(MPawnBossBaneTitan self)
    {
        Log($"CutToFakeDeath ({Pawn(self)})");
        self.CutToFakeDeath();
        Log($"CutToFakeDeath done ({Pawn(self)})");
    }

    [Redirect(typeof(MPawnBossBaneTitan), nameof(MPawnBossBaneTitan.NotifyFakeDeathBark))]
    private static void FakeDeathBark(MPawnBossBaneTitan self)
    {
        Log($"NotifyFakeDeathBark ({Pawn(self)})");
        self.NotifyFakeDeathBark();
    }

    [Redirect(typeof(MBMBehaviour_BossBaneTitan), nameof(MBMBehaviour_BossBaneTitan.ChangeToVulnerableState))]
    private static void Vulnerable(MBMBehaviour_BossBaneTitan self)
    {
        Log($"ChangeToVulnerableState (state {self.APS_State}, player {Who(self.PlayerPawn)})");
        self.ChangeToVulnerableState();
    }

    [Redirect(typeof(MBMBehaviour_BossBaneTitan), nameof(MBMBehaviour_BossBaneTitan.GotoCombatState))]
    private static void Combat(MBMBehaviour_BossBaneTitan self)
    {
        Log($"GotoCombatState (state {self.APS_State}, previous {self.PreviousState}, player {Who(self.PlayerPawn)})");
        self.GotoCombatState();
    }

    // ---- The player's side of the showdown (2026-12-11): after the fake death the PLAYER runs the special move
    // MSpecialMoveInstance_BaneTitanShowdown_Start (fake-death loop, then the final throw; its animations come from
    // ShowdownPlayerAnimSet, made for Batman). In P1's run its TriggerShowdownThrow started the scripted throw on its own
    // about 12 s after the fake death; in P2's run nothing came, so this logs how far P2's special move gets.
    private static string Mover(RSpecialMoveInstance s)
    {
        try
        {
            return $"{Who(s.Player)}, intro over {(s as MSpecialMoveInstance_BaneTitanShowdown_Start)?.IntroIsOver}";
        }
        catch
        {
            return "?";
        }
    }

    [Redirect(typeof(MSpecialMoveInstance_BaneTitanShowdown_Start), nameof(MSpecialMoveInstance_BaneTitanShowdown_Start.TriggerShowdownThrow))]
    private static void SmThrow(MSpecialMoveInstance_BaneTitanShowdown_Start self)
    {
        Log($"showdown special move: TriggerShowdownThrow ({Mover(self)})");
        self.TriggerShowdownThrow();
    }

    [Redirect(typeof(MSpecialMoveInstance_BaneTitanShowdown_Start), nameof(MSpecialMoveInstance_BaneTitanShowdown_Start.HitImpact))]
    private static void SmImpact(MSpecialMoveInstance_BaneTitanShowdown_Start self)
    {
        Log($"showdown special move: HitImpact ({Mover(self)})");
        self.HitImpact();
    }

    [Redirect(typeof(MSpecialMoveInstance_BaneTitanShowdown_Start), nameof(MSpecialMoveInstance_BaneTitanShowdown_Start.SlowMoStart))]
    private static void SmSlow(MSpecialMoveInstance_BaneTitanShowdown_Start self)
    {
        Log($"showdown special move: SlowMoStart ({Mover(self)})");
        self.SlowMoStart();
    }

    [Redirect(typeof(MSpecialMoveInstance_BaneTitanShowdown_Start), nameof(MSpecialMoveInstance_BaneTitanShowdown_Start.CancelSpecialMove))]
    private static void SmCancel(MSpecialMoveInstance_BaneTitanShowdown_Start self, RSpecialMoveConfig next)
    {
        Log($"showdown special move cancelled for {next?.Name.ToString() ?? "none"} ({Mover(self)})");
        self.CancelSpecialMove(next);
    }

    [Redirect(typeof(MBMBehaviour_BossBaneTitan), nameof(MBMBehaviour_BossBaneTitan.NotifyShowdownBreakWall))]
    private static void BehBreakWall(MBMBehaviour_BossBaneTitan self)
    {
        Log($"behaviour NotifyShowdownBreakWall (player {Who(self.PlayerPawn)})");
        self.NotifyShowdownBreakWall();
    }

    [Redirect(typeof(MBMBehaviour_BossBaneTitan), nameof(MBMBehaviour_BossBaneTitan.NotifyShowdownWallNotify))]
    private static void BehWallNotify(MBMBehaviour_BossBaneTitan self)
    {
        Log($"behaviour NotifyShowdownWallNotify (player {Who(self.PlayerPawn)})");
        self.NotifyShowdownWallNotify();
    }

    // ---- The showdown after the wall break (2026-12-11): P1 aims the remote claw (MDualClaw) in slow motion at two
    // harpoon points and pulls the wall down on Bane: special move MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw plus
    // MDualClawBase's showdown aiming. P1's current gadget became MDualClaw 2 s into it. Deathstroke (P2) also carries an
    // MDualClaw. This logs each step so P2's showdown can be compared with P1's.
    private static string Claw(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw s)
    {
        try
        {
            return $"{Who(s.Player)}, claw {s.RemoteClawGadget?.Name.ToString() ?? "none"}, triggered {s.RemoteClawTriggered}";
        }
        catch
        {
            return "?";
        }
    }


    [Redirect(typeof(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw), nameof(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw.HandleAction))]
    private static void RcAction(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw self, FName action)
    {
        Log($"remote claw showdown: action {action} ({Claw(self)})");
        self.HandleAction(action);
    }

    [Redirect(typeof(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw), nameof(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw.StartSloMo))]
    private static void RcSlow(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw self) { Log($"remote claw showdown: StartSloMo ({Claw(self)})"); self.StartSloMo(); }

    [Redirect(typeof(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw), nameof(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw.StopSloMo))]
    private static void RcSlowEnd(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw self) { Log($"remote claw showdown: StopSloMo ({Claw(self)})"); self.StopSloMo(); }

    [Redirect(typeof(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw), nameof(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw.CutRope))]
    private static void RcCut(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw self) { Log($"remote claw showdown: CutRope ({Claw(self)})"); self.CutRope(); }

    [Redirect(typeof(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw), nameof(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw.WallNotify))]
    private static void RcWall(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw self) { Log($"remote claw showdown: WallNotify ({Claw(self)})"); self.WallNotify(); }

    [Redirect(typeof(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw), nameof(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw.FinishSpecialMove))]
    private static void RcFinish(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw self) { Log($"remote claw showdown move finished ({Claw(self)})"); self.FinishSpecialMove(); }

    [Redirect(typeof(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw), nameof(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw.CancelSpecialMove))]
    private static void RcCancel(MSpecialMoveInstance_BaneTitanShowdown_RemoteClaw self, RSpecialMoveConfig next)
    {
        Log($"remote claw showdown move cancelled for {next?.Name.ToString() ?? "none"} ({Claw(self)})");
        self.CancelSpecialMove(next);
    }

    [Redirect(typeof(MDualClawBase), nameof(MDualClawBase.ForceShowdownAimingTarget), IncludeOverrides = true)]
    private static void ClawAim(MDualClawBase self, bool on)
    {
        Log($"remote claw {self.Name} (owner {Who(self.Instigator)}): ForceShowdownAimingTarget({on})");
        self.ForceShowdownAimingTarget(on);
    }

    [Redirect(typeof(MDualClawBase), nameof(MDualClawBase.ClearShowdownAimingTarget), IncludeOverrides = true)]
    private static void ClawClear(MDualClawBase self)
    {
        Log($"remote claw {self.Name} (owner {Who(self.Instigator)}): ClearShowdownAimingTarget");
        self.ClearShowdownAimingTarget();
    }

    [Redirect(typeof(MDualClawBase), nameof(MDualClawBase.FindShowdownHarpoons), IncludeOverrides = true)]
    private static void ClawFind(MDualClawBase self, System.Numerics.Vector3 from)
    {
        self.FindShowdownHarpoons(from);
        Log($"remote claw {self.Name} (owner {Who(self.Instigator)}): FindShowdownHarpoons -> first {self.ShowdownFirstHarpoon?.Name.ToString() ?? "none"}, second {self.ShowdownSecondHarpoon?.Name.ToString() ?? "none"}");
    }

    // ---- Cameras during the showdown scene (2026-12-11: P2's scene camera never came on). Logged only while the
    // showdown is watched, so P1's and P2's runs can be compared.
    private static int s_camLogs;

    private static string CamOwner(Camera c)
    {
        for (var i = 0; i < 4; i++)
        {
            try
            {
                if (Game.GetPlayerController(i) is { } pc && ReferenceEquals(pc.PlayerCamera, c)) return $"P{i + 1}";
            }
            catch
            {
            }
        }
        return c.Name.ToString();
    }

    [Redirect(typeof(Camera), nameof(Camera.PlayCameraAnim))]
    private static CameraAnimInst CamAnim(Camera self, CameraAnim anim, float rate, float scale, float blendIn, float blendOut, bool loop, bool random, float duration, bool singleInstance)
    {
        var r = self.PlayCameraAnim(anim, rate, scale, blendIn, blendOut, loop, random, duration, singleInstance);
        if (SplitScreenBossFocus.ShowdownWatching && s_camLogs++ < ModLog.Cap(60)) Log($"camera anim {anim?.Name.ToString() ?? "none"} on {CamOwner(self)}'s camera ({self.CameraStyle})");
        return r;
    }

    [Redirect(typeof(RSpecialMoveInstance), nameof(RSpecialMoveInstance.PlayCameraAnim), IncludeOverrides = true)]
    private static void MoveCamAnim(RSpecialMoveInstance self, FName name, bool b)
    {
        if (SplitScreenBossFocus.ShowdownWatching && s_camLogs++ < ModLog.Cap(60)) Log($"special move {self.Name} PlayCameraAnim({name}) ({Who(self.Player)}, PC {self.PlayerController?.Name.ToString() ?? "none"})");
        self.PlayCameraAnim(name, b);
    }

    [Redirect(typeof(RSpecialMoveInstance), nameof(RSpecialMoveInstance.PlaySpecialCameraAnim), IncludeOverrides = true)]
    private static void MoveSpecialCamAnim(RSpecialMoveInstance self, FName name, bool a, bool b, float c, bool d, float e, AnimSet set, float f)
    {
        if (SplitScreenBossFocus.ShowdownWatching && s_camLogs++ < ModLog.Cap(60)) Log($"special move {self.Name} PlaySpecialCameraAnim({name}, set {set?.Name.ToString() ?? "none"}) ({Who(self.Player)}, PC {self.PlayerController?.Name.ToString() ?? "none"})");
        self.PlaySpecialCameraAnim(name, a, b, c, d, e, set, f);
    }
}