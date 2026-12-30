using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using Etkramer.SplitScreen.Characters;

namespace Etkramer.SplitScreen.Gameplay;

// Lets P2's pad drive menus that only listen to P1: the in-game menus (pause, map, upgrades...) and the co-op character
// select while it picks for P2 (P2's pad has it as soon as P2's pick starts; P1's pad takes it back when pressed).
// Not the other frontend menus.
// Also: P2's Start / Back open P1's pause menu / map, and the pause backdrop effect (P1's view only) is skipped with
// two players. Ported from the Arkham City mod (Gameplay\SplitScreenMenuInput.cs), 2026-12-12.
//
// Found in Arkham City 2026-12-09:
// - Menu pad routing is native: the menu movies were already open to all pads and no button press reached script. So the
//   pads are swapped instead: both are read through XInput, and the menu's owner is given whichever pad was pressed last
//   (LocalPlayer.SetControllerId). When the menu closes, P1 and P2 get their own pads back.
// - In-game menus pause the game, which stops script OnTick (and controller input processing); GameViewportClient.Tick
//   keeps running, so it drives this. They are tracked by OpenPauseMovie / OpenLevelUpOrMap .. ClosePauseMovie; neither
//   PauseMenuMovie, WorldInfo.Pauser nor bMovieIsOpen showed them.
// mod.toml [options] menu_shared_input = false turns the pad sharing off; pause_pp = true keeps the pause effect.
[Script]
public sealed class SplitScreenMenuInput : Script
{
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

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern int XInputGetState14(int userIndex, out XInputState state);

    [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
    private static extern int XInputGetState910(int userIndex, out XInputState state);

    private static int s_xinput; // 0 = untried, 1 = 1_4, 2 = 9_1_0, -1 = none

    // A pad's buttons (XInput mask: A 0x1000, B 0x2000, X 0x4000, Y 0x8000, LB 0x100, RB 0x200, Back 0x20, Start 0x10);
    // false when the pad isn't connected. Also used by SplitScreenTether (P2's button to drop out of the pull).
    public static bool PadButtons(int pad, out ushort buttons)
    {
        buttons = 0;
        if (!ReadPad(pad, out var g))
        {
            return false;
        }
        buttons = g.Buttons;
        return true;
    }

    // A pad's left stick (-1..1, dead zone removed) and triggers (0..1); false when the pad isn't connected.
    // Used by the V ghost (dev) to fly P1.
    public static bool PadSticks(int pad, out float lx, out float ly, out float lt, out float rt)
    {
        lx = ly = lt = rt = 0f;
        if (!ReadPad(pad, out var g))
        {
            return false;
        }
        static float Axis(short v) => Math.Abs((int)v) < 8000 ? 0f : Math.Clamp(v / 32767f, -1f, 1f);
        lx = Axis(g.ThumbLX);
        ly = Axis(g.ThumbLY);
        lt = g.LeftTrigger > 30 ? g.LeftTrigger / 255f : 0f;
        rt = g.RightTrigger > 30 ? g.RightTrigger / 255f : 0f;
        return true;
    }

    // Whether a pad has any button, trigger or stick held.
    private static bool PadActive(int pad)
    {
        if (!ReadPad(pad, out var g))
        {
            return false;
        }
        const int Dead = 12000;
        return g.Buttons != 0 || g.LeftTrigger > 40 || g.RightTrigger > 40
               || Math.Abs((int)g.ThumbLX) > Dead || Math.Abs((int)g.ThumbLY) > Dead
               || Math.Abs((int)g.ThumbRX) > Dead || Math.Abs((int)g.ThumbRY) > Dead;
    }

    private static bool ReadPad(int pad, out XInputGamepad g)
    {
        g = default;
        if (pad < 0 || pad > 3)
        {
            return false;
        }
        if (SplitScreenControllerOrder.Active)
        {
            var ok = SplitScreenControllerOrder.Read(pad, out var q);
            g = new XInputGamepad { Buttons = q.Buttons, LeftTrigger = q.LeftTrigger, RightTrigger = q.RightTrigger, ThumbLX = q.LX, ThumbLY = q.LY, ThumbRX = q.RX, ThumbRY = q.RY };
            return ok;
        }
        if (s_xinput < 0)
        {
            return false;
        }
        XInputState st;
        int r;
        try
        {
            if (s_xinput != 2)
            {
                try
                {
                    r = XInputGetState14(pad, out st);
                    s_xinput = 1;
                }
                catch (DllNotFoundException)
                {
                    s_xinput = 2;
                    r = XInputGetState910(pad, out st);
                }
            }
            else
            {
                r = XInputGetState910(pad, out st);
            }
        }
        catch (Exception e)
        {
            s_xinput = -1;
            ModLog.Write($"MenuInput: XInput unavailable, P2 can't use P1's menus: {e.GetType().Name}: {e.Message}");
            return false;
        }
        if (r != 0)
        {
            return false; // not connected
        }
        g = st.Gamepad;
        return true;
    }

    private static int s_errors;
    private static void LogError(string msg)
    {
        if (s_errors++ < 20)
        {
            ModLog.Write($"MenuInput: {msg}");
        }
    }

    private static bool Option(string key, bool def)
    {
        try
        {
            return SplitScreen.Instance.Options.TryGetValue(key, out var v) ? Convert.ToBoolean(v) : def;
        }
        catch
        {
            return def; // options not loaded yet
        }
    }

    private static bool? s_enabled;
    private static bool Enabled => s_enabled ??= Option("menu_shared_input", true);

    private static int PlayerIndex(RPlayerController pc)
    {
        var engine = Game.GetEngine();
        for (var i = 0; i < engine.GamePlayers.Count; i++)
        {
            if (ReferenceEquals(engine.GamePlayers[i]?.Actor, pc))
            {
                return i;
            }
        }
        return -1;
    }

    // ---- In-game menus: tracked from the controller calls that open and close them ----

    private static int s_menuOpenBy = -1; // player (0/1) whose controller opened the menu; -1 = none
    private static long s_menuOpenedAt;
    private static bool s_p2Opened;       // a player's Start / Back opened it: their pad drives it from the start
    private static int s_menuPartner = 1; // 2026-12-12: which of P2-P4 opened the in-game menu (their pad shares it with P1's)

    private static void MenuOpened(int who)
    {
        s_menuOpenBy = who;
        s_menuOpenedAt = Environment.TickCount64;
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.OpenPauseMovie))]
    private static void OpenPauseMovieRedirect(RPlayerController self, FString screen, bool b)
    {
        self.OpenPauseMovie(screen, b);
        var who = PlayerIndex(self);
        ModLog.Write($"MenuInput: OpenPauseMovie({screen}) by P{who + 1}");
        if (who >= 0)
        {
            MenuOpened(who);
        }
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.ClosePauseMovie))]
    private static void ClosePauseMovieRedirect(RPlayerController self, bool a, bool b)
    {
        self.ClosePauseMovie(a, b);
        s_menuOpenBy = -1;
    }

    // P2-P4's Back (map / upgrades): the game opens it for P1 only, so it is opened on P1's controller, for that player's pad.
    [Redirect(typeof(RPlayerController), nameof(RPlayerController.OpenLevelUpOrMap), IncludeOverrides = true)]
    private static void OpenLevelUpOrMapRedirect(RPlayerController self)
    {
        var who = PlayerIndex(self);
        ModLog.Write($"MenuInput: OpenLevelUpOrMap by P{who + 1}");
        try
        {
            if (Enabled && who >= 1 && who <= 3 && Game.GetEngine().GamePlayers[0]?.Actor is RPlayerController p1)
            {
                s_p2Opened = true;
                s_menuPartner = who;
                p1.OpenLevelUpOrMap();
                MenuOpened(0);
                return;
            }
        }
        catch (Exception e)
        {
            LogError($"opening the map for P{who + 1} failed: {e.GetType().Name}: {e.Message}");
        }
        self.OpenLevelUpOrMap();
        if (who >= 0)
        {
            MenuOpened(who);
        }
    }

    // P2-P4's Start: the game only pauses for P1, so their pause opens P1's pause menu, for their own pad.
    [Redirect(typeof(RPlayerController), nameof(RPlayerController.UserPause))]
    private static void UserPauseRedirect(RPlayerController self)
    {
        var who = -1;
        try
        {
            var engine = Game.GetEngine();
            who = PlayerIndex(self);
            if (Enabled && who >= 1 && who <= 3 && engine.GamePlayers[0]?.Actor is RPlayerController p1
                && !(Game.GetGameInfo()?.IsFrontend() ?? true))
            {
                s_p2Opened = true;
                s_menuPartner = who;
                p1.UserPause();
                return;
            }
        }
        catch (Exception e)
        {
            LogError($"pausing for P{who + 1} failed: {e.GetType().Name}: {e.Message}");
        }
        self.UserPause();
    }

    // ---- Pause backdrop effect: the game only puts it on P1's view ----

    private static bool SkipPausePP => !Option("pause_pp", false) && Game.GetEngine().GamePlayers.Count >= 2;

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.StartPausePP))]
    private static void StartPausePPRedirect(RPlayerController self)
    {
        if (!SkipPausePP)
        {
            self.StartPausePP();
        }
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.TurnOnMenuPP))]
    private static void TurnOnMenuPPRedirect(RPlayerController self)
    {
        if (!SkipPausePP)
        {
            self.TurnOnMenuPP();
        }
    }

    // ---- The pad swap ----

    private static int s_p1Pad = -1;  // P1's and P2's own pads (their ControllerIds when not swapped)
    private static int s_p2Pad = -1;
    private static bool s_swapped;    // the menu's owner holds the other player's pad
    private static bool s_active;
    private static int s_owner;       // which player (0/1) the open menu belongs to
    private static bool s_p1WasActive;
    private static bool s_p2WasActive;
    private static bool s_menuOpen;
    private static long s_nextScan;
    private static long s_lastTickAt = -1;

    private static void Assign(LocalPlayer p1, LocalPlayer p2, int p1Pad, int p2Pad)
    {
        // Through a free id so the two players never hold the same pad at once.
        p2.SetControllerId(7);
        p1.SetControllerId(p1Pad);
        p2.SetControllerId(p2Pad);
    }

    private static bool MenuOpen(bool frontend)
    {
        s_owner = 0;
        if (frontend)
        {
            s_menuOpenBy = -1; // a pause menu left open by a quit to the frontend
            // The co-op character select while it picks for P2 (story Continue / New Game, and Challenge after P1's pick).
            if (!SplitScreenCharacterSelect.P2IsPicking)
            {
                return false;
            }
            foreach (var m in Game.FindObjects<RGFxMovieUI_RiddlerCharacterSelect>())
            {
                if (m != null && m.IsValid && m.bMovieIsOpen && !(m.ToString() ?? "").Contains("Default__"))
                {
                    s_p2Opened = true; // P2's pad drives it from the start (used when the sharing starts)
                    return true;
                }
            }
            return false;
        }
        if (s_menuOpenBy < 0)
        {
            return false;
        }
        s_owner = s_menuOpenBy;
        return true;
    }

    public override void OnTick()
    {
        base.OnTick();
        // OnTick only runs while the game isn't paused: a menu marked open for a while with the game running again has
        // closed without ClosePauseMovie (or never opened, e.g. a locked map), so pads must not swap in play.
        if (s_menuOpenBy >= 0 && Environment.TickCount64 - s_menuOpenedAt > 1500)
        {
            s_menuOpenBy = -1;
        }
        SafeTick();
    }

    // The viewport ticks every frame, also while a menu pauses the game.
    [Redirect(typeof(GameViewportClient), nameof(GameViewportClient.Tick), AllowSubtypes = true)]
    private static void ViewportTickRedirect(GameViewportClient self, float deltaTime)
    {
        self.Tick(deltaTime);
        var from = System.Diagnostics.Stopwatch.GetTimestamp();
        SafeTick();
        ViewportTicks += System.Diagnostics.Stopwatch.GetTimestamp() - from;
        try
        {
            ViewportTicked?.Invoke();
        }
        catch
        {
            // a dev listener must never break the viewport tick
        }
    }

    // Runs every viewport tick, paused or not (dev tools such as DebugChannel listen; nothing in the release does).
    public static event Action? ViewportTicked;

    // time spent in SafeTick from the viewport tick; read and set back to 0 by the dev-only PerfLog
    internal static long ViewportTicks;

    // Which player opened the in-game menu now open (-1: none known).
    public static int MenuOpenBy => s_menuOpenBy;

    private static void SafeTick()
    {
        // Called from OnTick and the viewport tick: once per frame.
        var now = Environment.TickCount64;
        if (now - s_lastTickAt < 4)
        {
            return;
        }
        s_lastTickAt = now;
        try
        {
            Tick(now);
        }
        catch (Exception e)
        {
            LogError($"failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // The player whose pad shares the menu with P1's: P2, or on the character select whoever is picking (2026-12-12:
    // P3 and P4 pick their own characters for the story, each with their own pad).
    private static int s_partner = 1;

    private static void Tick(long now)
    {
        SplitScreenControllerOrder.Tick(now);
        var engine = Game.GetEngine();
        // in game: the player who opened the menu (Start / Back rerouted to P1's menu, or their own menu)
        var mp = s_menuOpenBy >= 1 ? s_menuOpenBy : s_menuPartner;
        var partner = SplitScreenCharacterSelect.PickingFor is var k && k >= 1 && k < engine.GamePlayers.Count ? k
            : mp >= 1 && mp < engine.GamePlayers.Count && mp <= 3 ? mp : 1;
        if (partner != s_partner && engine.GamePlayers.Count > s_partner)
        {
            // the pick moved on to the next player: give the last one their own pad back, then share with the new one
            if (s_swapped && engine.GamePlayers[0] is LocalPlayer q1 && engine.GamePlayers[s_partner] is LocalPlayer q2)
            {
                Assign(q1, q2, s_p1Pad, s_p2Pad);
            }
            s_swapped = false;
            s_active = false;
            s_p2Opened = partner > 1; // the next picker's pad drives it from the start
            ModLog.Write($"MenuInput: menu pad now shared with P{partner + 1}");
        }
        s_partner = partner;
        if (engine.GamePlayers.Count < 2 || engine.GamePlayers[0] is not LocalPlayer p1 || engine.GamePlayers[partner] is not LocalPlayer p2)
        {
            s_swapped = false;
            s_active = false;
            s_p1Pad = s_p2Pad = -1;
            return;
        }

        if (!s_swapped)
        {
            s_p1Pad = p1.ControllerId;
            s_p2Pad = p2.ControllerId;
        }

        bool frontend;
        try { frontend = Game.GetGameInfo()?.IsFrontend() ?? false; }
        catch { frontend = false; }

        // The frontend check walks objects, so it runs 4 times a second; the pads are read every frame.
        if (!frontend || now >= s_nextScan)
        {
            s_nextScan = now + 250;
            s_menuOpen = Enabled && MenuOpen(frontend);
        }

        if (!s_menuOpen)
        {
            if (s_swapped)
            {
                Assign(p1, p2, s_p1Pad, s_p2Pad);
                s_swapped = false;
            }
            s_active = false;
            return;
        }

        if (!s_active)
        {
            s_active = true;
            ModLog.Write($"MenuInput: sharing pads ({(frontend ? $"character select, P{partner + 1}'s pick" : $"P{s_owner + 1}'s menu")}){(s_p2Opened ? $", P{partner + 1}'s pad first" : "")}");
            s_p1WasActive = PadActive(s_p1Pad);
            s_p2WasActive = PadActive(s_p2Pad);
            if (s_p2Opened && s_owner == 0 && !s_swapped)
            {
                Assign(p1, p2, s_p2Pad, s_p1Pad);
                s_swapped = true;
            }
            s_p2Opened = false;
        }

        // A pad that starts being pressed takes over the menu (held input on the other pad doesn't take it back).
        var a1 = PadActive(s_p1Pad);
        var a2 = PadActive(s_p2Pad);
        var ownerPressed = s_owner == 0 ? a1 && !s_p1WasActive : a2 && !s_p2WasActive;
        var otherPressed = s_owner == 0 ? a2 && !s_p2WasActive : a1 && !s_p1WasActive;
        if (otherPressed && !s_swapped)
        {
            Assign(p1, p2, s_p2Pad, s_p1Pad);
            s_swapped = true;
        }
        else if (ownerPressed && s_swapped)
        {
            Assign(p1, p2, s_p1Pad, s_p2Pad);
            s_swapped = false;
        }
        s_p1WasActive = a1;
        s_p2WasActive = a2;
    }
}
