// DEV-ONLY diagnostic (2026-12-12, user: keyboard no longer moves Batman). While W, A, S or D is held in game, logs each
// player's movement input twice a second: which controller id the player has, whether move input is ignored, the
// PlayerInput forward/strafe values, the controller's state and the pawn's physics. Lines start "MoveInput:".
// Leave out of releases.
using System;
using BmSDK;
using BmSDK.Engine;

namespace Etkramer.SplitScreen;

[Script]
public class MoveInputLog : Script
{
    private long _next;
    private int _logs;

    public override void OnTick()
    {
        try
        {
            if (_logs >= 80)
            {
                return;
            }
            var held = BmSDK.Framework.Keyboard.IsDown(Keys.W) || BmSDK.Framework.Keyboard.IsDown(Keys.A) || BmSDK.Framework.Keyboard.IsDown(Keys.S) || BmSDK.Framework.Keyboard.IsDown(Keys.D);
            var now = Environment.TickCount64;
            if (!held || now < _next || Game.GetGameInfo().IsFrontend())
            {
                return;
            }
            _next = now + 500;
            _logs++;
            var players = Game.GetEngine().GamePlayers;
            var line = "MoveInput: WASD held;";
            for (var i = 0; i < players.Count; i++)
            {
                var lp = players[i];
                var pc = lp?.Actor as PlayerController;
                if (pc == null)
                {
                    line += $" P{i + 1} no controller;";
                    continue;
                }
                var pi = pc.PlayerInput;
                string state;
                try
                {
                    state = pc.GetStateName().ToString();
                }
                catch
                {
                    state = "?";
                }
                line += $" P{i + 1} id {lp!.ControllerId} {pc.GetType().Name} state {state} ignoreMove {pc.bIgnoreMoveInput}/{pc.IsMoveInputIgnored()}"
                    + $" fwd {(pi == null ? "no input" : pi.aForward.ToString("0.##"))} strafe {(pi == null ? "" : pi.aStrafe.ToString("0.##"))}"
                    + $" pawn {(pc.Pawn == null ? "none" : $"{pc.Pawn.GetType().Name} physics {pc.Pawn.Physics} collide {pc.Pawn.bCollideWorld}")};";
            }
            ModLog.Write(line);
        }
        catch (Exception e)
        {
            _logs++;
            ModLog.Write($"MoveInput: failed: {e.GetType().Name}: {e.Message}");
        }
    }
}
