using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.Framework;

namespace Etkramer.SplitScreen.World;

// Crash fix (2026-12-06, CargoShip, Batman floor takedown on a thug):
//   access violation at BatmanOrigins.exe+0x9D530C reading 0x378, called from RBMAIController:EnterCombat.
//
// The native function at RVA 0x9D52D0 (thiscall, one pawn argument, ret 4) decides whether a combat point can be used by
// a pawn (this+0x1C4 = User, this+0x1C8 = Target, the same offsets as RBMCombatPoint). It:
//   1. returns 0 if the point is disabled (bit 0 of this+0x1CC clear),
//   2. returns 0 if the point already has a different User,
//   3. if the pawn's state byte (pawn+0x838) is 5, 0xB, 0xC, 0xD, 0x19 or 0x26 (the helper at RVA 0xAA8EB0), reads
//      pawn.AIController (+0x53C) -> .PawnVillain (+0x378) -> +0x80C and returns 0 unless that equals this+0x1C8.
// Step 3 never checks for an empty AIController / PawnVillain. A thug that is knocked out or mid-takedown can have
// lost its controller, and then the game crashes. The guard does exactly what step 3 does for a mismatch (returns 0,
// "this point is not for that pawn") when the controller or villain is missing, and otherwise calls the game's code.
// [options] combat_point_guard = true
[Script]
public sealed class CombatPointGuard : Script
{
    private const int Rva = 0x9D52D0;
    private const string Guard = "83ec08568bf1f686cc010000017509";

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate int CanUseFn(IntPtr self, IntPtr pawn);

    private static DetourUtil.NativeHook<CanUseFn>? s_hook;
    private static int s_hits;

    // A hot reload removes native hooks and then calls OnLoad, not Main (Main runs once at game start): hook again here.
    public override void OnLoad() => InstallHook();

    public override void Main()
    {
        InstallHook();
        base.Main();
    }

    private static void InstallHook()
    {
        try
        {
            var on = true;
            try
            {
                var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
                if (opts != null && opts.TryGetValue("combat_point_guard", out var v) && v is bool b)
                {
                    on = b;
                }
            }
            catch
            {
                // default on
            }
            if (!on)
            {
                ModLog.Write("CombatGuard: off (combat_point_guard = false)");
            }
            else if (!DetourUtil.BytesMatch(Rva, Guard))
            {
                ModLog.Write("CombatGuard: code guard failed (different game build?); not installed");
            }
            else
            {
                s_hook = DetourUtil.Hook<CanUseFn>(Rva, Detour);
                ModLog.Write($"CombatGuard: combat-point check hooked at RVA 0x{Rva:X}");
            }
        }
        catch (Exception e)
        {
            ModLog.Write($"CombatGuard: install failed: {e.GetType().Name}: {e.Message}");
        }

    }

    private static int Detour(IntPtr self, IntPtr pawn)
    {
        var hook = s_hook;
        try
        {
            if (self != IntPtr.Zero && pawn != IntPtr.Zero && (Marshal.ReadByte(self, 0x1CC) & 1) != 0)
            {
                var user = Marshal.ReadIntPtr(self, 0x1C4);
                if (user == IntPtr.Zero || user == pawn)
                {
                    var state = Marshal.ReadByte(pawn, 0x838);
                    if (state is 5 or 0xB or 0xC or 0xD or 0x19 or 0x26)
                    {
                        var ctrl = Marshal.ReadIntPtr(pawn, 0x53C);
                        var villain = ctrl == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(ctrl, 0x378);
                        if (villain == IntPtr.Zero)
                        {
                            if (s_hits++ < ModLog.Cap(20))
                            {
                                ModLog.Write($"CombatGuard: prevented a crash: pawn 0x{pawn.ToInt64():X} (state {state}) has no {(ctrl == IntPtr.Zero ? "AI controller" : "villain on its controller")}; combat point treated as not usable (#{s_hits})");
                            }
                            return 0;
                        }
                    }
                }
            }
        }
        catch
        {
            // fall through to the game's own code
        }
        return hook != null ? hook.Original(self, pawn) : 0;
    }
}
