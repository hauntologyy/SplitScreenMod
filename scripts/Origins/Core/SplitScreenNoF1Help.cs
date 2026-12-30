using System.Runtime.InteropServices;
using BmSDK;

namespace Etkramer.SplitScreen.Gameplay;

// No Windows help on F1 (user 2026-12-13). Pressing F1 in the game opened "Get help" in Edge: the game passes the F1
// key-down on to Windows' default window handling, which sends WM_HELP, and Windows answers an unhandled WM_HELP by
// starting HelpPane.exe (seen at 12:11:58, then msedge). The mod now sits in front of the game window's message
// handler and answers WM_HELP itself, so nothing opens. Every other message, F1's key-down included, goes to the game
// as before (F1's own bindings in BmInput.ini still work).
// Option no_f1_help = true. Logged as "NoF1Help:".
[Script]
public sealed class SplitScreenNoF1Help : Script
{
    private const int GWL_WNDPROC = -4;
    private const uint WM_HELP = 0x0053;

    private delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern IntPtr SetWindowLong(IntPtr hWnd, int index, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    private static extern IntPtr CallWindowProc(IntPtr prev, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumProc cb, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);

    // kept in a static so the garbage collector never frees the handler Windows calls
    private static readonly WndProc s_proc = Proc;
    private static IntPtr s_prev;
    private static IntPtr s_hwnd;
    private static long s_nextTry;
    private static int s_blocked;

    private static IntPtr Proc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_HELP)
        {
            if (s_blocked++ < 5)
            {
                ModLog.Write("NoF1Help: F1 help request stopped (Windows help not opened)");
            }
            return (IntPtr)1;
        }
        return CallWindowProc(s_prev, hWnd, msg, wParam, lParam);
    }

    private static bool Enabled()
    {
        try
        {
            var o = SplitScreen.Instance?.Options;
            if (o != null && o.TryGetValue("no_f1_help", out var v))
            {
                return Convert.ToBoolean(v);
            }
        }
        catch
        {
            // default
        }
        return true;
    }

    // the game's main window: a visible top-level window of this process with no owner
    private static IntPtr FindGameWindow()
    {
        var me = (uint)Environment.ProcessId;
        var found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (pid == me && IsWindowVisible(h) && GetWindow(h, 4 /* GW_OWNER */) == IntPtr.Zero)
            {
                found = h;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public override void OnTick()
    {
        base.OnTick();
        if (s_prev != IntPtr.Zero)
        {
            return;
        }
        var now = Environment.TickCount64;
        if (now < s_nextTry)
        {
            return;
        }
        s_nextTry = now + 2000;
        try
        {
            if (!Enabled())
            {
                s_nextTry = long.MaxValue;
                return;
            }
            var h = FindGameWindow();
            if (h == IntPtr.Zero)
            {
                return;
            }
            var prev = SetWindowLong(h, GWL_WNDPROC, Marshal.GetFunctionPointerForDelegate(s_proc));
            if (prev == IntPtr.Zero)
            {
                ModLog.Write($"NoF1Help: couldn't attach to the game window (error {Marshal.GetLastWin32Error()})");
                s_nextTry = long.MaxValue;
                return;
            }
            s_prev = prev;
            s_hwnd = h;
            ModLog.Write($"NoF1Help: attached to the game window {h:X}; F1 won't open Windows help");
        }
        catch (Exception e)
        {
            ModLog.Write($"NoF1Help: failed: {e.GetType().Name}: {e.Message}");
            s_nextTry = long.MaxValue;
        }
    }
}
