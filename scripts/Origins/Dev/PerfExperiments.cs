// DEV-ONLY (2026-12-26, user: "find out what can be done with regent"). Used by PerfMenuTest with
// perf_menu_test_mode = "experiments": in each level, with every player in, one thing is switched off at a time and the frame
// time measured, with the untouched picture measured first, in the middle and last. Results: Perf.csv, kind "test: ...".
// Also the pause trap: Perf-trap.txt gets every change of the window in front, Escape / Enter / P / F10 / Start presses, and
// the moment a menu opens that the test didn't open (2026-12-26: one was open twice and nobody knew why). Leave out of releases.
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

internal static class PerfExperiments
{
    internal readonly record struct Experiment(string Name, Action On, Action Off);

    private static RPlayerController? P1 => Game.GetEngine().GamePlayers.Count > 0 ? Game.GetEngine().GamePlayers[0]?.Actor as RPlayerController : null;

    private static string Scale(string setting, string value)
    {
        var said = P1?.ConsoleCommand($"scale set {setting} {value}").ToString() ?? "no P1";
        PerfLog.Append("Perf-test.txt", $"    scale set {setting} {value} -> '{said.Trim()}'{Environment.NewLine}");
        return said;
    }

    private static Experiment Set(string setting, string off, string normal, string? name = null) =>
        new(name ?? $"{setting} {off}", () => Scale(setting, off), () => Scale(setting, normal));

    private static readonly List<PostProcessEffect> s_fx = [];

    private static void FxOff()
    {
        s_fx.Clear();
        foreach (var lp in Game.GetEngine().GamePlayers)
        {
            if (lp?.PlayerPostProcess is not { IsValid: true } chain) continue;
            foreach (var e in chain.Effects)
            {
                if (e is { IsValid: true } && e.bShowInGame)
                {
                    e.bShowInGame = false;
                    s_fx.Add(e);
                }
            }
        }
    }

    private static void FxOn()
    {
        foreach (var e in s_fx)
        {
            if (e.IsValid) e.bShowInGame = true;
        }
        s_fx.Clear();
    }

    private static void Nothing() { }

    // perf_experiment_list = "Reflections=False/True; Reflections=False/True + DetailMode=0/2; untouched": own list, setting=test/normal
    internal static List<Experiment> Chosen(string list)
    {
        if (list.Length == 0) return All();
        var chosen = new List<Experiment>();
        foreach (var item in list.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var sets = item.Split('+', StringSplitOptions.TrimEntries).Select(s => s.Split('=', '/')).Where(s => s.Length == 3).ToList();
            chosen.Add(new(item, () => sets.ForEach(s => Scale(s[0], s[1])), () => sets.ForEach(s => Scale(s[0], s[2]))));
        }
        return chosen;
    }

    // The normal values are the ones in BmEngine.ini [SystemSettings] on this PC.
    internal static List<Experiment> All() =>
    [
        new("untouched 1", Nothing, Nothing),
        new("all post effects off", FxOff, FxOn),
        Set("DynamicShadows", "False", "True"),
        Set("DynamicLights", "False", "True"),
        Set("LightEnvironmentShadows", "False", "True"),
        Set("MaxShadowResolution", "512", "2048"),
        Set("AmbientOcclusion", "False", "True"),
        new("untouched 2", Nothing, Nothing),
        Set("Distortion", "False", "True"),
        Set("DepthOfField", "False", "True"),
        Set("Bloom", "False", "True"),
        Set("bAllowLightShafts", "False", "True"),
        Set("FogVolumes", "False", "True"),
        Set("Reflections", "False", "True"),
        Set("DetailMode", "0", "2"),
        Set("ScreenPercentage", "50", "100"),
        new("untouched 3", Nothing, Nothing),
    ];

    // ------------------------------------------------------------------ pause trap

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr w, StringBuilder s, int n);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr w, out uint pid);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("xinput1_4.dll")] private static extern uint XInputGetState(uint pad, out PadState state);

    [StructLayout(LayoutKind.Sequential)]
    private struct PadState
    {
        public uint Packet;
        public ushort Buttons;
        public byte Lt, Rt;
        public short Lx, Ly, Rx, Ry;
    }

    private static readonly (int Key, string Name)[] s_keys = [(0x1B, "Escape"), (0x0D, "Enter"), (0x50, "P"), (0x79, "F10"), (0x09, "Tab"), (0x12, "Alt"), (0x5B, "Win"), (0x01, "left click")];
    private static readonly bool[] s_down = new bool[8];
    private static readonly int[] s_pad = [-2, -2, -2, -2]; // -1 not connected, else button bits
    private static IntPtr s_front;
    private static bool s_gameInFront;
    private static bool s_menuWas;
    private static long s_nextPadScan;

    private static void Trap(string s) => PerfLog.Append("Perf-trap.txt", $"[{DateTime.Now:HH:mm:ss.fff}] {s}{Environment.NewLine}");

    internal static void Watch(bool menuOpen, bool byTest)
    {
        var w = GetForegroundWindow();
        if (w != s_front)
        {
            s_front = w;
            GetWindowThreadProcessId(w, out var pid);
            // only whether it is the game: other windows' titles can be private
            s_gameInFront = pid == Environment.ProcessId;
            Trap($"window in front: {(s_gameInFront ? "the game" : "another program")}");
        }
        for (var i = 0; i < s_keys.Length; i++)
        {
            // only while the game is in front: keys typed into other programs are nobody's business here
            var down = s_gameInFront && (GetAsyncKeyState(s_keys[i].Key) & 0x8000) != 0;
            if (down && !s_down[i] && s_front != IntPtr.Zero) Trap($"key down: {s_keys[i].Name}");
            s_down[i] = down;
        }
        var now = Environment.TickCount64;
        var scan = now >= s_nextPadScan; // asking for a pad that isn't there is slow: every 2 s only
        if (scan) s_nextPadScan = now + 2000;
        for (uint p = 0; p < 4; p++)
        {
            if (!scan && s_pad[p] < 0) continue;
            var state = XInputGetState(p, out var st) == 0 ? st.Buttons : -1;
            if (state != s_pad[p]) Trap($"pad {p + 1}: {(state < 0 ? "not connected" : state == 0 ? "connected, nothing pressed" : $"buttons 0x{state:X4}")}");
            s_pad[p] = state;
        }
        if (menuOpen != s_menuWas)
        {
            s_menuWas = menuOpen;
            Trap($"menu {(menuOpen ? "opened" : "closed")} {(byTest ? "by the test" : "NOT by the test")}; players {Game.GetEngine().GamePlayers.Count}, opened by player {Gameplay.SplitScreenMenuInput.MenuOpenBy + 1}, P1 pause delayed {P1?.bPauseDelayed}, pads lost {P1?.ControllerWasDisconnectedCount}");
        }
    }
}
