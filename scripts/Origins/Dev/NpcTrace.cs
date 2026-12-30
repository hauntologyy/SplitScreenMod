using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// Ported from the Asylum mod 2026-12-13 (dev only, not in the release). Tracer (Asylum 2026-12-12, user: check for P2 interacting with NPCs and forcing P1 into it). When any player uses a friendly
// NPC (RPawnFriendly.Interact), log who pressed it, then for 4 s log every change in either player's position (> 60
// units), cinematic mode and physics, so the log shows which Batman the game actually moves into the scene.
// Lines start with "NpcTrace:". Logging only; nothing is changed.
[Script]
public sealed class NpcTrace : Script
{
    private static long s_watchUntil;
    private static long s_nextSample;
    private static readonly Vector3[] s_pos = new Vector3[2];
    private static readonly string[] s_state = { "", "" };

    private static PlayerController? Pc(int i)
    {
        var gp = Game.GetEngine().GamePlayers;
        return i < gp.Count ? gp[i]?.Actor : null;
    }

    private static string Who(Controller? c)
    {
        for (var i = 0; i < 4; i++)
        {
            if (c != null && Pc(i)?.Ptr == c.Ptr)
            {
                return $"P{i + 1}";
            }
        }
        return c?.Name.ToString() ?? "none";
    }

    private static string State(int i)
    {
        var pc = Pc(i) as RPlayerController;
        var p = pc?.Pawn;
        if (pc == null || p == null)
        {
            return "no pawn";
        }
        return $"cine={pc.bCinematicMode} phys={p.Physics} state={pc.GetStateName()} pawn={p.Name}";
    }

    [Redirect(typeof(RPawnFriendly), nameof(RPawnFriendly.Interact), AllowSubtypes = true)]
    private static void Interact(RPawnFriendly self, RPlayerController PC)
    {
        try
        {
            ModLog.Write($"NpcTrace: {Who(PC)} used NPC {self.Name} ({self.Class.Name}) at {self.Location}; P1 at {Pc(0)?.Pawn?.Location} [{State(0)}], P2 at {Pc(1)?.Pawn?.Location} [{State(1)}]");
            for (var i = 0; i < 2; i++)
            {
                s_pos[i] = Pc(i)?.Pawn?.Location ?? default;
                s_state[i] = State(i);
            }
            s_watchUntil = Environment.TickCount64 + 4000;
        }
        catch (Exception e)
        {
            ModLog.Write($"NpcTrace: logging failed: {e.GetType().Name}: {e.Message}");
        }
        self.Interact(PC);
        try
        {
            ModLog.Write($"NpcTrace: after Interact: P1 [{State(0)}], P2 [{State(1)}]");
        }
        catch
        {
        }
    }

    public override void OnTick()
    {
        var now = Environment.TickCount64;
        if (now > s_watchUntil || now < s_nextSample)
        {
            return;
        }
        s_nextSample = now + 100;
        try
        {
            for (var i = 0; i < 2; i++)
            {
                var p = Pc(i)?.Pawn;
                var st = State(i);
                var loc = p?.Location ?? default;
                var moved = p != null && Vector3.Distance(loc, s_pos[i]) > 60f;
                if (moved || st != s_state[i])
                {
                    ModLog.Write($"NpcTrace: P{i + 1} {(moved ? $"moved {Vector3.Distance(loc, s_pos[i]):0} to {loc} " : "")}[{st}]");
                    s_pos[i] = loc;
                    s_state[i] = st;
                }
            }
        }
        catch
        {
        }
    }
}
