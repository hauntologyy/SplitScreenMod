using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using BmSDK;

namespace Etkramer.SplitScreen.Gameplay;

// 2026-12-26 (user: "the controller order to follow whatever controller inputs first on the menu screen"): on the main menu
// the first pad that presses anything is P1's, the next one P2's, and so on, whatever order they were plugged in.
//
// The players' ControllerIds stay 0-3: the keyboard belongs to id 0, and the engine uses the id for more than pads. Instead,
// which real pad is behind each id is changed: the game's two XInput imports (get state, set rumble) go through a few bytes of
// code that look the pad up in a table. The mod's own pad reading goes through Read(), so it sees the same order.
// Leaving the multiplayer menus with Back, or coming back to the main menu from a game, lets the pads be claimed again.
// [options] controller_order = true   (false = plugged-in order, nothing is patched)
internal static class SplitScreenControllerOrder
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct PadState
    {
        public uint Packet;
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short LX;
        public short LY;
        public short RX;
        public short RY;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetStateFn(int pad, out PadState state);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("kernel32.dll")]
    private static extern IntPtr VirtualAlloc(IntPtr at, nint size, uint type, uint protect);

    [DllImport("kernel32.dll")]
    private static extern bool VirtualProtect(IntPtr at, nint size, uint protect, out uint old);

    private const int Pads = 4;

    private static bool s_tried;
    private static IntPtr s_block;        // table (4 ints) | real get state | real set rumble | code
    private static GetStateFn? s_read;
    private static readonly List<int> s_order = new(); // real pads in the order they claimed a player
    private static readonly bool[] s_was = new bool[Pads];
    private static readonly bool[] s_connected = new bool[Pads];
    private static readonly long[] s_nextTry = new long[Pads];
    private static bool s_frontend;
    private static long s_nextFrontend;

    internal static bool Active => s_read != null;

    // The real pads behind ids 0-3, and how many have been claimed (dev logs).
    internal static string Describe() =>
        !Active ? "off" : $"pads {string.Join(",", Enumerable.Range(0, Pads).Select(Real))}, claimed {string.Join(",", s_order)}";

    private static int Real(int id) => Marshal.ReadInt32(s_block, id * 4);

    // A player's pad by ControllerId, as the game sees it.
    internal static bool Read(int id, out PadState state)
    {
        state = default;
        return s_read != null && id >= 0 && id < Pads && s_read(Real(id), out state) == 0;
    }

    private static bool Enabled()
    {
        try
        {
            return !SplitScreen.Instance.Options.TryGetValue("controller_order", out var v) || Convert.ToBoolean(v);
        }
        catch
        {
            return true;
        }
    }

    // Every frame, from SplitScreenMenuInput (also while a menu pauses the game).
    internal static void Tick(long now)
    {
        if (!s_tried)
        {
            s_tried = true;
            if (Enabled())
            {
                Install();
            }
        }
        if (s_read == null)
        {
            return;
        }
        if (now >= s_nextFrontend)
        {
            s_nextFrontend = now + 250;
            var was = s_frontend;
            s_frontend = Game.GetGameInfo()?.IsFrontend() ?? false;
            if (s_frontend && !was)
            {
                ClaimAgain("main menu");
            }
        }
        if (!s_frontend || s_order.Count == Pads)
        {
            return;
        }
        for (var pad = 0; pad < Pads; pad++)
        {
            // asking for a pad that isn't there is slow: once a second
            if (!s_connected[pad] && now < s_nextTry[pad])
            {
                continue;
            }
            s_connected[pad] = s_read(pad, out var g) == 0;
            if (!s_connected[pad])
            {
                s_nextTry[pad] = now + 1000;
                s_was[pad] = false;
                continue;
            }
            var pressed = Pressed(g);
            if (pressed && !s_was[pad] && !s_order.Contains(pad))
            {
                s_order.Add(pad);
                Apply();
                ModLog.Write($"ControllerOrder: pad {pad} is P{s_order.Count}'s ({Describe()})");
            }
            s_was[pad] = pressed;
        }
    }

    private static bool Pressed(in PadState g)
    {
        const int Dead = 16000; // a worn stick that drifts must not claim a player
        return g.Buttons != 0 || g.LeftTrigger > 100 || g.RightTrigger > 100
               || Math.Abs((int)g.LX) > Dead || Math.Abs((int)g.LY) > Dead || Math.Abs((int)g.RX) > Dead || Math.Abs((int)g.RY) > Dead;
    }

    // Pads keep their players until someone presses again.
    internal static void ClaimAgain(string why)
    {
        if (s_read == null || s_order.Count == 0)
        {
            return;
        }
        s_order.Clear();
        ModLog.Write($"ControllerOrder: {why}: the next pad pressed is P1's");
    }

    // Claimed pads first, then the others as they were, connected ones before missing ones.
    private static void Apply()
    {
        var rest = Enumerable.Range(0, Pads).Select(Real).Where(p => !s_order.Contains(p)).OrderBy(p => s_connected[p] ? 0 : 1);
        var all = s_order.Concat(rest).ToArray();
        for (var id = 0; id < Pads; id++)
        {
            Marshal.WriteInt32(s_block, id * 4, all[id]);
        }
    }

    // DEV (DebugChannel's simulated pads): read from another function, or IntPtr.Zero for the real one again.
    private static IntPtr s_realGet;
    internal static void UseSource(IntPtr get)
    {
        if (s_read == null)
        {
            return;
        }
        if (s_realGet == IntPtr.Zero)
        {
            s_realGet = Marshal.ReadIntPtr(s_block, 16);
        }
        var use = get == IntPtr.Zero ? s_realGet : get;
        Marshal.WriteIntPtr(s_block, 16, use);
        s_read = Marshal.GetDelegateForFunctionPointer<GetStateFn>(use);
        Array.Clear(s_nextTry);
        Array.Clear(s_was);
    }

    private static void Install()
    {
        try
        {
            if (IntPtr.Size != 4)
            {
                return;
            }
            var getSlot = FindImport(2);
            var rumbleSlot = FindImport(3);
            if (getSlot == IntPtr.Zero || rumbleSlot == IntPtr.Zero)
            {
                ModLog.Write("ControllerOrder: the game's pad functions weren't found; pads keep the plugged-in order");
                return;
            }
            var get = Marshal.ReadIntPtr(getSlot);
            if (Marshal.ReadInt32(get) == 0x0424448B && Marshal.ReadInt32(get, 4) == 0x7304F883 && Marshal.ReadByte(get, 8) == 0x0B)
            {
                s_block = Marshal.ReadIntPtr(get, 12); // scripts were loaded again: our code is already in place
            }
            else
            {
                s_block = VirtualAlloc(IntPtr.Zero, 4096, 0x3000, 0x40);
                if (s_block == IntPtr.Zero)
                {
                    return;
                }
                for (var i = 0; i < Pads; i++)
                {
                    Marshal.WriteInt32(s_block, i * 4, i);
                }
                Marshal.WriteIntPtr(s_block, 16, get);
                Marshal.WriteIntPtr(s_block, 20, Marshal.ReadIntPtr(rumbleSlot));
                WriteCode(s_block + 64, s_block + 16);
                WriteCode(s_block + 128, s_block + 20);
                Point(getSlot, s_block + 64);
                Point(rumbleSlot, s_block + 128);
            }
            s_read = Marshal.GetDelegateForFunctionPointer<GetStateFn>(Marshal.ReadIntPtr(s_block, 16));
            ModLog.Write($"ControllerOrder: on ({Describe()})");
        }
        catch (Exception e)
        {
            s_read = null;
            ModLog.Write($"ControllerOrder: not available: {e.GetType().Name}: {e.Message}");
        }
    }

    // if (pad < 4) pad = table[pad]; jump to the real function
    private static void WriteCode(IntPtr at, IntPtr target)
    {
        var code = new List<byte> { 0x8B, 0x44, 0x24, 0x04, 0x83, 0xF8, 0x04, 0x73, 0x0B, 0x8B, 0x04, 0x85 };
        code.AddRange(BitConverter.GetBytes(s_block.ToInt32()));
        code.AddRange(new byte[] { 0x89, 0x44, 0x24, 0x04, 0xFF, 0x25 });
        code.AddRange(BitConverter.GetBytes(target.ToInt32()));
        Marshal.Copy(code.ToArray(), 0, at, code.Count);
    }

    private static void Point(IntPtr slot, IntPtr to)
    {
        if (VirtualProtect(slot, 4, 0x04, out var old))
        {
            Marshal.WriteIntPtr(slot, to);
            VirtualProtect(slot, 4, old, out _);
        }
    }

    // Where the game keeps the address of an XInput function it imports by number.
    private static IntPtr FindImport(int ordinal)
    {
        var exe = GetModuleHandleW(null);
        var pe = exe + Marshal.ReadInt32(exe, 0x3C);
        var table = Marshal.ReadInt32(pe, 24 + 96 + 8);
        for (var d = exe + table; table != 0 && Marshal.ReadInt32(d, 12) != 0; d += 20)
        {
            var name = Marshal.PtrToStringAnsi(exe + Marshal.ReadInt32(d, 12)) ?? "";
            var names = Marshal.ReadInt32(d, 0);
            if (names == 0 || !name.StartsWith("xinput", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            for (var i = 0; Marshal.ReadInt32(exe + names, i * 4) is var v && v != 0; i++)
            {
                if (v < 0 && (v & 0xFFFF) == ordinal)
                {
                    return exe + Marshal.ReadInt32(d, 16) + i * 4;
                }
            }
        }
        return IntPtr.Zero;
    }
}
