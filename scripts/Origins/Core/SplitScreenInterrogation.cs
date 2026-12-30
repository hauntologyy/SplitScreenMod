// 2026-12-15 (user: when the last thug surrenders, P1's counter prompt changes to interrogate but the other players' don't,
// and their press knocks him out instead, which softlocks the story).
// From the game's script: a surrendered thug (MPawnVillainInterrogatableThug, bInMercy) ignores all damage but can be
// "taken down". The counter button (RPlayerControllerCombat.ReadyGadgetOrCounterPressed) and the prompt
// (RPlayerController.GetTakedownPrompt) choose interrogation only if THAT player's pawn has bCanInterrogate; otherwise the
// button does an ordinary takedown. The rest of the interrogation is tied to the player who pressed, not to P1.
//   1. P2-P4's pawns get bCanInterrogate whenever P1's pawn has it, so they get the prompt and can interrogate.
//      Option others_can_interrogate (default true).
//   2. No player can do an ordinary takedown on such a thug while he still has to be interrogated (BlockTakedown, called
//      from SplitScreenBossFocus' TryToStartStealthTakeDown hook: one hook per game function).
//      Option protect_interrogation_thug (default true).
// Split screen only. Logged as "Interrogation: ...".
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;

namespace Etkramer.SplitScreen.World;

[Script]
public sealed class SplitScreenInterrogation : Script
{
    private const int MaxPlayers = 4;
    private static long s_next;
    private static int s_logs;
    private static readonly IntPtr[] s_given = new IntPtr[MaxPlayers];
    private static readonly string[] s_state = new string[MaxPlayers];

    private static void Log(string s)
    {
        if (s_logs++ < ModLog.Cap(200))
        {
            ModLog.Write("Interrogation: " + s);
        }
    }

    private static bool Opt(string key)
    {
        try
        {
            return !SplitScreen.Instance.Options.TryGetValue(key, out var v) || Convert.ToBoolean(v);
        }
        catch
        {
            return true;
        }
    }

    private static int Players()
    {
        try
        {
            return Math.Min(Game.GetEngine().GamePlayers.Count, MaxPlayers);
        }
        catch
        {
            return 0;
        }
    }

    private static RPlayerController? Pc(int i)
    {
        var e = Game.GetEngine();
        var pc = i < e.GamePlayers.Count ? e.GamePlayers[i]?.Actor as RPlayerController : null;
        return pc != null && pc.IsValid ? pc : null;
    }

    // True = refuse this ordinary takedown: the thug has surrendered and still has to be interrogated.
    internal static bool BlockTakedown(RPlayerController who, RPawnVillain? a, RPawnVillain? b)
    {
        try
        {
            var thug = a as MPawnVillainInterrogatableThug ?? b as MPawnVillainInterrogatableThug;
            if (thug == null || Players() < 2 || !Opt("protect_interrogation_thug")
                || !thug.bInMercy || thug.bBeingInterrogated || !thug.IsInterrogatable())
            {
                return false;
            }
            var n = -1;
            for (var i = 0; i < MaxPlayers; i++)
            {
                if (Pc(i) is { } pc && pc.Ptr == who.Ptr)
                {
                    n = i;
                }
            }
            Log($"P{n + 1}'s takedown on {thug.Name} refused: he still has to be interrogated");
            return true;
        }
        catch (Exception e)
        {
            Log($"takedown check failed: {e.GetType().Name}: {e.Message}");
            return false;
        }
    }

    public override void OnTick()
    {
        var now = Environment.TickCount64;
        if (now < s_next)
        {
            return;
        }
        s_next = now + 250;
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
        var n = Players();
        if (n < 2 || Pc(0)?.Pawn is not RPawnPlayer p1 || !p1.IsValid)
        {
            return;
        }
        for (var i = 0; i < n; i++)
        {
            if (Pc(i) is not { } pc || pc.Pawn is not RPawnPlayer pawn || !pawn.IsValid)
            {
                continue;
            }
            if (i > 0 && p1.bCanInterrogate && !pawn.bCanInterrogate && Opt("others_can_interrogate"))
            {
                pawn.bCanInterrogate = true;
                if (s_given[i] != pawn.Ptr)
                {
                    s_given[i] = pawn.Ptr;
                    Log($"P{i + 1} ({pawn.GetType().Name}) can now interrogate like P1");
                }
            }

            // for the log: who faces a surrendered thug, and who is interrogating
            var state = "";
            if (pc.IsInterrogating())
            {
                state = "is interrogating";
            }
            else if (pc.CurrentTakedownTarget is MPawnVillainInterrogatableThug t && t.IsValid && t.bInMercy)
            {
                state = $"faces surrendered {t.Name}: interrogation offered {pc.CanTriggerTakedownTargetInterrogation(true)}";
            }
            if (state != (s_state[i] ?? ""))
            {
                Log($"P{i + 1} {(state == "" ? "no longer " + s_state[i].Split(':')[0] : state)}");
                s_state[i] = state;
            }
        }
    }
}
