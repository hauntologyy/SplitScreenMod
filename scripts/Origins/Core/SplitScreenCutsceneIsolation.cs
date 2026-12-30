// 2026-12-20 (user: "i want the cutsceneisolation added"): story cutscenes belong to P1. While one plays, P1's view fills the
// screen, P2-P4 are hidden, locked and can't be hurt, and only P1's character is copied onto the cutscene's stand-in.
// The idea comes from BmSDK-AO's OriginsCutsceneIsolation (Copyright (c) 2026 Eli Kramer, MIT License: see the end of this
// file); written for this mod, with these differences:
//   - only the START of a cutscene node is kept from P2-P4, and only when P1 is one of its targets. Its end always goes
//     through, so nobody can be left in cutscene mode, and a cutscene meant for P2 alone still works;
//   - it waits while P2-P4 are in a scripted move (Firefly's ride, Bane's showdown), so the boss endings play as before;
//   - a node that only locks the controls doesn't count until P1's camera is really a cutscene camera;
//   - P2-P4 can still press skip: it is passed to P1.
// Option cutscene_isolation (default true). Logged as "CutsceneIsolation: ...".
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

[Script]
public sealed class SplitScreenCutsceneIsolation : Script
{
    private const int MaxPlayers = 4;
    private const int TickMs = 50;

    private sealed class Held
    {
        public IntPtr Controller; // controls locked on this controller
        public bool GodSet;       // we turned damage off
        public IntPtr HiddenPawn; // we hid this pawn (0 = not hidden by us)
    }

    private static readonly Held?[] s_held = new Held?[MaxPlayers];
    private static IntPtr s_p1;
    private static long s_next;
    private static long s_endAt;
    private static int s_blendMs;
    private static int s_logs;
    private static bool s_waitLogged;

    public static bool Active => s_p1 != IntPtr.Zero;

    private static void Log(string s)
    {
        if (s_logs++ < ModLog.Cap(200))
        {
            ModLog.Write("CutsceneIsolation: " + s);
        }
    }

    private static bool Enabled
    {
        get
        {
            try
            {
                return !SplitScreen.Instance.Options.TryGetValue("cutscene_isolation", out var v) || Convert.ToBoolean(v);
            }
            catch
            {
                return true;
            }
        }
    }

    private static RPlayerController? Pc(int i)
    {
        var players = Game.GetEngine().GamePlayers;
        return i < players.Count && players[i]?.Actor is RPlayerController pc && pc.IsValid ? pc : null;
    }

    private static int IndexOf(GameObject? controller)
    {
        if (controller == null)
        {
            return -1;
        }
        for (var i = 0; i < MaxPlayers; i++)
        {
            if (Pc(i) is { } pc && pc.Ptr == controller.Ptr)
            {
                return i;
            }
        }
        return -1;
    }

    private static bool CoopInGame => !SplitScreen.InFrontend && Game.GetEngine().GamePlayers.Count > 1;

    // Firefly's ride, Bane's showdown, interrogations...: an extra player is part of what is on screen.
    private static bool ExtraPlayerBusy()
    {
        if (SplitScreenBossFocus.ShowdownWatching)
        {
            return true;
        }
        for (var i = 1; i < MaxPlayers; i++)
        {
            if (SplitScreenFireflyEnd.RideBusy(i) || (Pc(i)?.Pawn as RPawnPlayer)?.CurrentSpecialMove != null)
            {
                return true;
            }
        }
        return false;
    }

    // A node with a camera of its own, or one that hides the player for a stand-in. Walk-and-talk nodes are neither.
    private static bool HasOwnPicture(RSeqAct_CinematicMode a) => a.Camera != null || a.bHidePlayer;

    private static bool P1InCutscene(RPlayerController p1) =>
        p1.bCinematicMode && p1.ActiveCinematicMode is { } a
        && (HasOwnPicture(a) || p1.PlayerCamera?.ViewTarget.Target is RCinematicCameraActor);

    private static bool TargetsP1(RSeqAct_CinematicMode a, RPlayerController p1)
    {
        if (p1.ActiveCinematicMode?.Ptr == a.Ptr)
        {
            return true;
        }
        foreach (var link in a.VariableLinks)
        {
            if (link.LinkDesc.ToString() != "Target")
            {
                continue;
            }
            foreach (var v in link.LinkedVariables)
            {
                if (v is SeqVar_Player p && (p.bAllPlayers || p.PlayerIdx == 0))
                {
                    return true;
                }
                if (v is SeqVar_Object o && o.ObjValue is { } value && (value.Ptr == p1.Ptr || value.Ptr == p1.Pawn?.Ptr))
                {
                    return true;
                }
            }
        }
        return false;
    }

    [Redirect(typeof(RPlayerControllerBase), nameof(RPlayerControllerBase.OnCinematicMode), AllowSubtypes = true)]
    private static void OnCinematicMode(RPlayerControllerBase self, RSeqAct_CinematicMode action)
    {
        var keepOut = false;
        try
        {
            if (Enabled && action != null && CoopInGame && action.InputLinks.Count > 0 && action.InputLinks[0].bHasImpulse)
            {
                var who = IndexOf(self);
                if (who > 0 && HasOwnPicture(action) && Pc(0) is { } p1 && TargetsP1(action, p1))
                {
                    if (ExtraPlayerBusy())
                    {
                        Log($"P{who + 1} goes into {action.Name} as before (a scripted move or boss ending is still running)");
                    }
                    else
                    {
                        keepOut = true;
                        Log($"P{who + 1} kept out of {action.Name}");
                    }
                }
            }
        }
        catch (Exception e)
        {
            keepOut = false;
            Log($"start check failed: {e.GetType().Name}: {e.Message}");
        }
        if (keepOut)
        {
            return;
        }
        self.OnCinematicMode(action!);
        // Straight away, so the split and P2 aren't seen in the first frames.
        s_next = 0;
        Guarded();
    }

    // The game copies every target's character onto the cutscene stand-in in turn, so the last player won.
    [Redirect(typeof(RPawnPlayerBmBase), nameof(RPawnPlayerBmBase.ReflectCinematicPlayableActor), AllowSubtypes = true)]
    private static void ReflectCinematicPlayableActor(RPawnPlayerBmBase self)
    {
        try
        {
            if (Enabled && CoopInGame && IndexOf(self.Controller) > 0)
            {
                Log("only P1's character goes on the cutscene stand-in");
                return;
            }
        }
        catch (Exception e)
        {
            Log($"stand-in check failed: {e.GetType().Name}: {e.Message}");
        }
        self.ReflectCinematicPlayableActor();
    }

    // P2-P4 aren't in the cutscene any more, so their skip press would do nothing.
    [Redirect(typeof(RPlayerController), nameof(RPlayerController.SkipCutscene), AllowSubtypes = true)]
    private static void SkipCutscene(RPlayerController self)
    {
        RPlayerController? p1 = null;
        try
        {
            if (Active && self.ActiveCinematicMode == null && IndexOf(self) > 0)
            {
                p1 = Pc(0);
            }
        }
        catch
        {
            p1 = null;
        }
        (p1 ?? self).SkipCutscene();
    }

    public override void OnTick()
    {
        var now = Environment.TickCount64;
        if (now >= s_next)
        {
            s_next = now + TickMs;
            Guarded();
        }
    }

    private static void Guarded()
    {
        try
        {
            Tick(Environment.TickCount64);
        }
        catch (Exception e)
        {
            Log($"failed, ending it: {e.GetType().Name}: {e.Message}");
            try
            {
                End("error");
            }
            catch
            {
                s_p1 = IntPtr.Zero;
                Array.Clear(s_held);
            }
        }
    }

    private static void Tick(long now)
    {
        if (!Active && !CoopInGame)
        {
            return;
        }
        var p1 = Pc(0);
        if (Active && (p1 == null || p1.Ptr != s_p1 || !Enabled || !CoopInGame))
        {
            End("P1's controller changed (map change or checkpoint)");
            return;
        }
        if (p1 == null || !Enabled)
        {
            return;
        }

        if (P1InCutscene(p1))
        {
            s_endAt = 0;
            if (!Active)
            {
                if (ExtraPlayerBusy())
                {
                    if (!s_waitLogged)
                    {
                        s_waitLogged = true;
                        Log("P1 is in a cutscene; waiting for an extra player's scripted move to end");
                    }
                    return;
                }
                s_p1 = p1.Ptr;
                s_blendMs = (int)(Math.Clamp(p1.ActiveCinematicMode!.CameraBlendOutTime, 0f, 2f) * 1000f);
                Hold();
                SplitScreen.SetCutsceneView(true, $"P1's cutscene {p1.ActiveCinematicMode.Name}");
                return;
            }
            Hold();
            return;
        }

        s_waitLogged = false;
        if (!Active)
        {
            return;
        }
        // Stay on P1's view while the camera blends back (and across a cut from one cutscene node to the next).
        if (s_endAt == 0)
        {
            s_endAt = now + Math.Max(s_blendMs, 150);
        }
        if (now >= s_endAt)
        {
            End("cutscene over");
            return;
        }
        Hold();
    }

    // Runs every tick of the cutscene: a player who respawns or changes pawn in the middle is held again.
    private static void Hold()
    {
        for (var i = 1; i < MaxPlayers; i++)
        {
            if (Pc(i) is not { } pc)
            {
                s_held[i] = null;
                continue;
            }
            var h = s_held[i];
            if (h == null || h.Controller != pc.Ptr)
            {
                h = new Held { Controller = pc.Ptr, GodSet = !pc.bGodMode };
                s_held[i] = h;
                pc.IgnoreMoveInput(true);
                pc.IgnoreLookInput(true);
                if (h.GodSet)
                {
                    pc.bGodMode = true;
                }
                Log($"P{i + 1} held for P1's cutscene");
            }
            if (pc.Pawn is { } pawn && pawn.IsValid && !pawn.bHidden)
            {
                pawn.SetHidden(true);
                h.HiddenPawn = pawn.Ptr;
            }
        }
    }

    private static void End(string why)
    {
        s_p1 = IntPtr.Zero;
        s_endAt = 0;
        for (var i = 1; i < MaxPlayers; i++)
        {
            var h = s_held[i];
            s_held[i] = null;
            // Only the same live controller and pawn are put back; after a map change both are gone.
            if (h == null || Pc(i) is not { } pc || pc.Ptr != h.Controller)
            {
                continue;
            }
            pc.IgnoreMoveInput(false);
            pc.IgnoreLookInput(false);
            if (h.GodSet)
            {
                pc.bGodMode = false;
            }
            if (pc.Pawn is { } pawn && pawn.IsValid && pawn.Ptr == h.HiddenPawn)
            {
                pawn.SetHidden(false);
            }
            Log($"P{i + 1} released");
        }
        SplitScreen.SetCutsceneView(false, why);
    }

    public override void OnUnload()
    {
        if (Active)
        {
            try
            {
                End("script reloaded");
            }
            catch
            {
                // the world is going away
            }
        }
        base.OnUnload();
    }
}

// BmSDK-AO's licence, for the idea and structure of this script:
// MIT License. Copyright (c) 2026 Eli Kramer
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation
// files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy,
// modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
// The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
// WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
// COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE,
// ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
