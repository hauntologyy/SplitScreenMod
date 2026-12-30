// 2026-12-14 (user: "p2's hud stays on during cinematic cams"): the game hides only the HUD it built itself (P1's). The
// HUDs the mod builds for P2-P4 (SplitScreenHUD) never get told, so they stayed up over cutscenes.
// 2026-12-15 (user: "should only be hiding if p1's is also hidden, we want it to match"): the first version decided from
// each player's own camera, so P2's HUD went off in boss moments where P1's stayed on. Now P2-P4's HUD movie (its _root
// clip) is hidden exactly while the game has P1's hidden, and put back as it was once P1's is back.
// P1's HUD is left to the game. Option p2_hud_hide_in_cinematics (default true). Logged as "CineHud: ...".
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.Rendering;

[Script]
public sealed class SplitScreenCinematicHud : Script
{
    private const int MaxPlayers = 4;
    private static long s_next;
    private static int s_logs;

    // per player: the HUD movie we hid, and what its _root._visible was before
    private static readonly IntPtr[] s_hiddenMovie = new IntPtr[MaxPlayers];
    private static readonly bool[] s_wasVisible = new bool[MaxPlayers];

    private static void Log(string s)
    {
        if (s_logs++ < ModLog.Cap(200))
        {
            ModLog.Write("CineHud: " + s);
        }
    }

    private static bool Enabled
    {
        get
        {
            try
            {
                return !SplitScreen.Instance.Options.TryGetValue("p2_hud_hide_in_cinematics", out var v) || Convert.ToBoolean(v);
            }
            catch
            {
                return true;
            }
        }
    }

    private static RPlayerController? Player(int i)
    {
        try
        {
            var e = Game.GetEngine();
            var pc = i < e.GamePlayers.Count ? e.GamePlayers[i]?.Actor as RPlayerController : null;
            return pc != null && pc.IsValid ? pc : null;
        }
        catch
        {
            return null;
        }
    }

    // Whether the game has P1's HUD hidden right now (the last state it sent to P1's HUD movie). Null = no answer: P1's HUD
    // isn't up, or P1 is in a menu or the map, which hides P1's HUD for that menu only; the others then stay as they are.
    private static bool? P1Hidden()
    {
        var p1 = Player(0);
        if (p1 == null || p1.PauseMenuMovie != null || p1.BatComMovie != null)
        {
            return null;
        }
        var hud = p1.HudMovieNew;
        return MovieOk(hud) && hud!.bVisibleFirstSet ? !hud.bHUDVisibleLast : null;
    }
    private static bool MovieOk(BmSDK.GFxUI.GFxMoviePlayer? m) => m != null && m.IsValid && m.bMovieIsOpen && m.pMovie != 0;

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
            Tick();
        }
        catch (Exception e)
        {
            Log($"tick failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private static void Tick()
    {
        var settled = Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled;
        var p1Hidden = settled ? P1Hidden() : null;
        for (var i = 1; i < MaxPlayers; i++)
        {
            var pc = Player(i);
            var hud = pc?.HudMovieNew;
            if (!settled || pc == null || !MovieOk(hud))
            {
                // map change / player gone / movie closed: whatever we hid went with it
                if (s_hiddenMovie[i] != IntPtr.Zero && (hud == null || hud.Ptr != s_hiddenMovie[i] || !settled))
                {
                    s_hiddenMovie[i] = IntPtr.Zero;
                }
                continue;
            }

            // no answer = no change
            var why = !Enabled ? null : (p1Hidden ?? s_hiddenMovie[i] == hud!.Ptr) ? "P1's is hidden" : null;
            if (why != null)
            {
                if (s_hiddenMovie[i] != hud!.Ptr)
                {
                    s_wasVisible[i] = hud.GetVariableBool(GameText.Of("_root._visible"));
                    s_hiddenMovie[i] = hud.Ptr;
                    Log($"P{i + 1} HUD hidden ({why}; it was {(s_wasVisible[i] ? "shown" : "already hidden")})");
                }
                // kept hidden every tick in case the game shows it again meanwhile
                hud.SetVariableBool(GameText.Of("_root._visible"), false);
            }
            else if (s_hiddenMovie[i] == hud!.Ptr)
            {
                s_hiddenMovie[i] = IntPtr.Zero;
                hud.SetVariableBool(GameText.Of("_root._visible"), s_wasVisible[i]);
                Log($"P{i + 1} HUD back ({(s_wasVisible[i] ? "shown" : "left hidden as it was")})");
            }
        }
    }
}
