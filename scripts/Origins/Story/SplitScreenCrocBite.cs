using System.Reflection;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;

namespace Etkramer.SplitScreen.World;

// Killer Croc's bite (MCombatMove_KillerCrocBite): he grabs the player he fights and the player mashes A
// (ButtonMashed counts up to MinButtonMashToExitGrab) to break free.
// 2026-12-13 (user): when Croc bites P2, P2's HUD shows no mash prompt and P2's A presses don't complete it.
// The move keeps its own BatmanRPC (the controller whose presses and HUD it uses), separate from Croc's BatmanRPC,
// which boss focus points at P2; it is most likely still P1's.
//   1. boss_croc_bite: when the bite starts on an extra player, the move's BatmanRPC is pointed at that player.
//      If the game still doesn't count their presses (3 of their A presses with no count from the game), their pad
//      is read directly and each A press adds one to ButtonMashed.
//   2. boss_croc_bite_hud: while an extra player is bitten, Croc's HudPlayerController (the HUD his prompts are drawn
//      on) is that player's, and is put back on P1 when the bite ends.
//   3. Log ("CrocBite:"): each step of the move with the counters, the presses, and which players' HUDs asked for a
//      help prompt during the bite.
// Every extra player (P2-P4) is covered.
[Script]
public sealed class SplitScreenCrocBite : Script
{
    private static void Log(string m) => ModLog.Write("CrocBite: " + m);

    private static bool Opt(string name, bool def = true)
    {
        try
        {
            var o = SplitScreen.Instance?.Options;
            if (o != null && o.TryGetValue(name, out var v))
            {
                return Convert.ToBoolean(v);
            }
        }
        catch
        {
            // default
        }
        return def;
    }

    private static RPlayerController? Pc(int i)
    {
        try
        {
            var e = Game.GetEngine();
            return e.GamePlayers.Count > i ? e.GamePlayers[i]?.Actor as RPlayerController : null;
        }
        catch
        {
            return null;
        }
    }

    private static int IndexOfPc(GameObject? o)
    {
        if (o == null)
        {
            return -1;
        }
        var e = Game.GetEngine();
        for (var i = 0; i < e.GamePlayers.Count; i++)
        {
            if (ReferenceEquals(e.GamePlayers[i]?.Actor, o))
            {
                return i;
            }
        }
        return -1;
    }

    private static MCombatMove_KillerCrocBite? s_move;
    private static int s_victim = -1;      // player index the current bite is on
    private static int s_lastMash;
    private static int s_ourPresses;       // the victim's A presses seen on their pad
    private static int s_gameCounts;       // ButtonMashed rises the mod didn't make
    private static bool s_manual;
    private static bool s_hudMoved;
    private static ushort s_prevButtons;
    private static readonly int[] s_promptAsks = new int[4];
    private static int s_logs;

    private static string State(MCombatMove_KillerCrocBite m)
    {
        var croc = m.KillerCroc;
        return $"move PC P{IndexOfPc(m.BatmanRPC) + 1}, Croc PC P{IndexOfPc(croc?.BatmanRPC) + 1}, Croc HUD P{IndexOfPc(croc?.HudPlayerController) + 1}, " +
               $"grabbed {m.bGrapped}, mashed {m.ButtonMashed}/{m.MinButtonMashToExitGrab_0:0}/{m.MinButtonMashToExitGrab_1:0}/{m.MinButtonMashToExitGrab_2:0}, " +
               $"timer {m.BiteTimer:0.0}, hammer {croc?.bShouldHammerButton}, Croc bites {croc?.BiteAttackCount}";
    }

    // The bite is on the player Croc fights (boss focus points Croc's BatmanRPC at them).
    private static void Retarget(MCombatMove_KillerCrocBite m, string when)
    {
        if (Opt("boss_croc_bite"))
        {
            var croc = m.KillerCroc;
            var who = IndexOfPc(croc?.BatmanRPC);
            if (who > 0 && croc!.BatmanRPC is { } pc && !ReferenceEquals(m.BatmanRPC, pc))
            {
                var was = IndexOfPc(m.BatmanRPC);
                m.BatmanRPC = pc;
                Log($"{when}: move's controller P{was + 1} -> P{who + 1} (the player Croc fights)");
            }
        }
    }

    private static void Begin(MCombatMove_KillerCrocBite m)
    {
        var who = IndexOfPc(m.BatmanRPC);
        if (s_move == null || s_move.Ptr != m.Ptr || s_victim != who)
        {
            s_move = m;
            s_victim = who;
            s_lastMash = m.ButtonMashed;
            s_ourPresses = 0;
            s_gameCounts = 0;
            s_manual = false;
            s_prevButtons = ReadButtons(who);
            Array.Clear(s_promptAsks);
        }
        if (who > 0 && Opt("boss_croc_bite_hud") && m.KillerCroc is { } croc && Pc(who) is { } pc && !ReferenceEquals(croc.HudPlayerController, pc))
        {
            croc.HudPlayerController = pc;
            s_hudMoved = true;
            Log($"Croc's HUD (prompts) -> P{who + 1} for the bite");
        }
    }

    private static void End(MCombatMove_KillerCrocBite m, string why)
    {
        if (s_move == null || s_move.Ptr != m.Ptr)
        {
            return;
        }
        Log($"{why}: P{s_victim + 1} pressed A {s_ourPresses} times, the game counted {s_gameCounts}{(s_manual ? ", the mod counted the rest" : "")}; " +
            $"help prompt asks during the bite: P1 {s_promptAsks[0]}, P2 {s_promptAsks[1]}, P3 {s_promptAsks[2]}, P4 {s_promptAsks[3]}");
        if (s_hudMoved && m.KillerCroc is { } croc && Pc(0) is { } p1)
        {
            croc.HudPlayerController = p1;
            Log("Croc's HUD back to P1");
        }
        s_hudMoved = false;
        s_move = null;
        s_victim = -1;
    }

    [Redirect(typeof(MCombatMove_KillerCrocBite), nameof(MCombatMove_KillerCrocBite.Initialise))]
    private static void Initialise(MCombatMove_KillerCrocBite self)
    {
        Retarget(self, "start");
        self.Initialise();
        Retarget(self, "after start");
        Log($"start: {State(self)}");
    }

    [Redirect(typeof(MCombatMove_KillerCrocBite), nameof(MCombatMove_KillerCrocBite.InternalGrabPlayer))]
    private static void Grab(MCombatMove_KillerCrocBite self)
    {
        Retarget(self, "grab");
        self.InternalGrabPlayer();
        Retarget(self, "after grab");
        Begin(self);
        Log($"grab: {State(self)}");
    }

    [Redirect(typeof(MCombatMove_KillerCrocBite), nameof(MCombatMove_KillerCrocBite.DoBiteWinDamage))]
    private static void Win(MCombatMove_KillerCrocBite self)
    {
        Log($"DoBiteWinDamage (player broke free): {State(self)}");
        self.DoBiteWinDamage();
    }

    [Redirect(typeof(MCombatMove_KillerCrocBite), nameof(MCombatMove_KillerCrocBite.DoBiteLoseDamage))]
    private static void Lose(MCombatMove_KillerCrocBite self)
    {
        Log($"DoBiteLoseDamage (player didn't break free): {State(self)}");
        self.DoBiteLoseDamage();
    }

    [Redirect(typeof(MCombatMove_KillerCrocBite), nameof(MCombatMove_KillerCrocBite.ExitPlayer))]
    private static void ExitPlayer(MCombatMove_KillerCrocBite self)
    {
        Log($"ExitPlayer: {State(self)}");
        self.ExitPlayer();
        End(self, "bite over (ExitPlayer)");
    }

    [Redirect(typeof(MCombatMove_KillerCrocBite), nameof(MCombatMove_KillerCrocBite.ExitMove))]
    private static void ExitMove(MCombatMove_KillerCrocBite self)
    {
        Log($"ExitMove: {State(self)}");
        self.ExitMove();
        End(self, "bite over (ExitMove)");
    }

    // Which players' HUDs ask for a help prompt while a bite is on (counted, logged when it ends).
    [Redirect(typeof(RPlayerController), nameof(RPlayerController.GetHelpPrompt), AllowSubtypes = true)]
    private static void HelpPrompt(RPlayerController self, RHUDPrompt prompt, bool b)
    {
        if (s_move != null)
        {
            var i = IndexOfPc(self);
            if (i >= 0 && i < 4)
            {
                s_promptAsks[i]++;
            }
        }
        self.GetHelpPrompt(prompt, b);
    }

    public override void OnTick()
    {
        var m = s_move;
        if (m == null)
        {
            return;
        }
        try
        {
            if (!m.IsValid)
            {
                s_move = null;
                s_victim = -1;
                return;
            }
            var mash = m.ButtonMashed;
            if (mash > s_lastMash)
            {
                s_gameCounts += mash - s_lastMash;
                if (s_logs++ < ModLog.Cap(40)) Log($"game count {s_lastMash} -> {mash} (P{s_victim + 1})");
                s_lastMash = mash;
            }
            if (s_victim <= 0 || !m.bGrapped)
            {
                return;
            }
            var buttons = ReadButtons(s_victim);
            var pressed = (ushort)(buttons & ~s_prevButtons);
            s_prevButtons = buttons;
            if ((pressed & 0x1000) == 0) // XInput A
            {
                return;
            }
            s_ourPresses++;
            if (!s_manual && s_ourPresses >= 3 && s_gameCounts == 0 && Opt("boss_croc_bite"))
            {
                s_manual = true;
                Log($"the game counted none of P{s_victim + 1}'s {s_ourPresses} A presses; the mod counts them now");
            }
            if (s_manual)
            {
                m.ButtonMashed = mash + 1;
                s_lastMash = mash + 1;
                if (s_logs++ < ModLog.Cap(40)) Log($"P{s_victim + 1} A press: mashed {mash + 1}");
            }
        }
        catch (Exception e)
        {
            Log($"tick failed: {e.GetType().Name}: {e.Message}");
            s_move = null;
            s_victim = -1;
        }
    }

    // ---- the player's own pad ----

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepad
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX;
        public short ThumbLY;
        public short ThumbRX;
        public short ThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint PacketNumber;
        public XInputGamepad Gamepad;
    }

    [DllImport("xinput1_3.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState13(uint index, out XInputState state);

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState14(uint index, out XInputState state);

    private static bool s_use14;

    private static ushort ReadButtons(int p)
    {
        if (p < 0)
        {
            return 0;
        }
        uint id = (uint)p;
        try
        {
            var lp = Game.GetEngine().GamePlayers[p];
            if (lp?.GetType().GetProperty("ControllerId", BindingFlags.Public | BindingFlags.Instance)?.GetValue(lp) is int n && n >= 0)
            {
                id = (uint)n;
            }
        }
        catch
        {
            // player index as pad index
        }
        if (Gameplay.SplitScreenControllerOrder.Active)
        {
            return Gameplay.SplitScreenControllerOrder.Read((int)id, out var q) ? q.Buttons : (ushort)0;
        }
        XInputState st;
        try
        {
            if (!s_use14)
            {
                return XInputGetState13(id, out st) == 0 ? st.Gamepad.Buttons : (ushort)0;
            }
        }
        catch (DllNotFoundException)
        {
            s_use14 = true;
        }
        catch (EntryPointNotFoundException)
        {
            s_use14 = true;
        }
        try
        {
            return XInputGetState14(id, out st) == 0 ? st.Gamepad.Buttons : (ushort)0;
        }
        catch
        {
            return 0;
        }
    }
}
