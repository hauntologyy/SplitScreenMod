using System.Reflection;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.Characters;

// Arkham Origins port: player 2 (and 3/4) only had one gadget.
//
// The game hands out the gadgets only to the primary local player (the mod makes P2 a "non-primary" player so
// that level/challenge logic works), so P2's pawn starts with next to nothing. This script copies P1's gadget
// classes to every extra player, once the pawn exists and again every couple of seconds in case P1 unlocks
// something new.
//
// [options] p2_gadgets = "mirror" (default) | "all" | "off"
//   mirror: give P2 the same gadget classes P1 has
//   all:    RPawnPlayer.DebugGiveAllGadgets() on P2 (every gadget in the game, unlocked or not)
//   off:    do nothing
[Script]
public sealed class SplitScreenGadgets : Script
{
    private const long IntervalMs = 2000;
    private const int MaxSlots = 40;
    private const int MaxLogs = 60;

    private static long s_nextCheck;
    private static int s_logs;
    private static readonly HashSet<IntPtr> s_allGiven = new();

    private static string Mode()
    {
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            if (opts != null && opts.TryGetValue("p2_gadgets", out var v))
            {
                return (Convert.ToString(v) ?? "mirror").Trim().ToLowerInvariant();
            }
        }
        catch
        {
            // fall back to the default
        }
        return "mirror";
    }

    // True when [options] players names a character for P2: P2 then keeps the
    // character's own gadgets and animations, nothing is copied from P1.
    private static bool NativeP2()
    {
        try
        {
            return SplitScreenCharacter.CustomCharacterOn()
                && !string.Equals(Mode(), "all", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void Log(string msg)
    {
        if (s_logs < MaxLogs)
        {
            s_logs++;
            ModLog.Write(msg);
        }
    }

    public override void OnEnterGame()
    {
        s_allGiven.Clear();
        s_dirDumped.Clear();
        s_nextCheck = 0;
        base.OnEnterGame();
    }

    public override void OnTick()
    {
        var now = Environment.TickCount64;

        // While a map change is loading the pawns and their inventories are being torn down and rebuilt; touching them then is
        // the prime suspect for the fast-travel crash (it only happens with a custom P2 character, whose gadgets this script manages).
        if (!Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled)
        {
            s_nextCheck = 0;
            base.OnTick();
            return;
        }

        if (now >= s_nextCheck)
        {
            s_nextCheck = now + IntervalMs;
            try
            {
                Sync();
            }
            catch (Exception e)
            {
                Log($"Gadgets: sync failed: {e.GetType().Name}: {e.Message}");
            }
        }

        try
        {
            // 2026-12-12 (user: generalise P2-only features): every extra player selects gadgets on their own D-pad
            var players = Math.Min(Game.GetEngine().GamePlayers.Count, 4);
            for (var p = 1; p < players; p++)
            {
                PollPad(p);
            }
            FollowDisplayed();
            UpdateHudText();
            DumpDirectionsOnce();
        }
        catch (Exception e)
        {
            Log($"Gadgets: FollowDisplayed failed: {e.GetType().Name}: {e.Message}");
        }

        base.OnTick();
    }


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
    private static readonly ushort[] s_prevButtons = new ushort[4];
    private static int s_padLogs;

    private static bool ReadPad(uint index, out XInputState st)
    {
        if (Gameplay.SplitScreenControllerOrder.Active)
        {
            var ok = Gameplay.SplitScreenControllerOrder.Read((int)index, out var q);
            st = new XInputState { PacketNumber = q.Packet, Gamepad = new XInputGamepad { Buttons = q.Buttons, LeftTrigger = q.LeftTrigger, RightTrigger = q.RightTrigger, ThumbLX = q.LX, ThumbLY = q.LY, ThumbRX = q.RX, ThumbRY = q.RY } };
            return ok;
        }
        try
        {
            if (!s_use14)
            {
                return XInputGetState13(index, out st) == 0;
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
            return XInputGetState14(index, out st) == 0;
        }
        catch
        {
            st = default;
            return false;
        }
    }

    // The game never routes an extra player's D-pad into gadget selection, so read their pad directly (edge-detected)
    // and select ourselves. p = player index (1 = P2, 2 = P3, 3 = P4), each with their own state.
    private static void PollPad(int p)
    {
        var engine = Game.GetEngine();
        if (engine.GamePlayers.Count <= p)
        {
            return;
        }

        var idObj = Get(engine.GamePlayers[p], "ControllerId");
        var id = idObj is int n && n >= 0 ? (uint)n : (uint)p;
        if (!ReadPad(id, out var st))
        {
            return;
        }

        var buttons = st.Gamepad.Buttons;
        var pressed = (ushort)(buttons & ~s_prevButtons[p]);
        s_prevButtons[p] = buttons;
        NoteOwnSelection(p);
        var now = Environment.TickCount64;

        // XInput: UP=0x1 DOWN=0x2 LEFT=0x4 RIGHT=0x8
        if (DirectMode())
        {
            // Diagonals (Down+Left, Down+Right) are two buttons: wait a few ms after the first press so the second can join.
            var held = (ushort)(buttons & 0xF);
            if (s_chordAt[p] == 0 && (pressed & 0xF) != 0)
            {
                s_chordAt[p] = now + ChordWindowMs;
                s_chordMask[p] = 0;
            }

            if (s_chordAt[p] != 0)
            {
                s_chordMask[p] |= (ushort)(held | (pressed & 0xF));
                if (now >= s_chordAt[p])
                {
                    var m = s_chordMask[p];
                    s_chordAt[p] = 0;
                    s_chordMask[p] = 0;
                    var down = (m & 0x2) != 0;
                    var group = (m & 0x1) != 0 ? GroupUp
                        : down && (m & 0x4) != 0 ? GroupDownLeft
                        : down && (m & 0x8) != 0 ? GroupDownRight
                        : (m & 0x4) != 0 ? GroupLeft
                        : down ? GroupDown
                        : GroupRight;
                    if (!GameSelects(p) && !SelectPlace(p, m))
                    {
                        SelectGroup(p, group);
                    }
                }
            }
            return;
        }

        var dir = 0;
        if ((pressed & 0x5) != 0)
        {
            dir = -1;
        }
        else if ((pressed & 0xA) != 0)
        {
            dir = 1;
        }

        if (dir != 0)
        {
            s_holdDir[p] = dir;
            s_nextRepeat[p] = now + HoldDelayMs;
        }
        else if ((buttons & 0xF) == 0)
        {
            s_holdDir[p] = 0;
        }
        else if (s_holdDir[p] != 0 && now >= s_nextRepeat[p])
        {
            // button held: keep cycling quickly
            dir = s_holdDir[p];
            s_nextRepeat[p] = now + HoldRepeatMs;
        }

        if (dir == 0)
        {
            return;
        }

        Cycle(p, dir);
        if (s_padLogs++ < ModLog.Cap(6))
        {
            ModLog.Write($"Gadgets: reading P{p + 1} pad on XInput index {id} (ControllerId={idObj})");
        }
    }

    // p2_gadget_dpad = "direct" (default): the D-pad mirrors the game's gadget wheel as seen on P1's screen.
    //   Up    = Batclaw, Remote Claw
    //   Left  = Explosive Gel, Smoke Pellet
    //   Down  = Batarang, Sonic Batarang (press Down twice)
    //   Down+Left  = Cryptographic Sequencer
    //   Down+Right = Remote Controlled Batarang
    //   Right = Concussion Detonator, Disruptor (anything else unlocked later goes after them)
    // Each group is listed from the gadget closest to the wheel's centre outwards. Pressing a direction always starts at the
    // closest one (the game does not remember the last gadget used in a group); pressing it again steps outwards, and after the
    // furthest one it goes back to the closest one (no wrapping to the far end).
    // "cycle": left/up = previous, right/down = next through all gadgets, hold to scroll.
    private const int GroupUp = 0, GroupLeft = 1, GroupDown = 2, GroupDownLeft = 3, GroupDownRight = 4, GroupRight = 5;
    private const int ChordWindowMs = 60;
    private static readonly long[] s_chordAt = new long[4];
    private static readonly ushort[] s_chordMask = new ushort[4];
    private static readonly string[][] FixedGroups =
    {
        new[] { "RHarpoonGunBm", "MDualClaw" },
        new[] { "RGooSprayBm", "RSmokeBombBm" },
        new[] { "RBatarangBm", "~Sonic" },
        new[] { "RResonatorTunerBm" },
        new[] { "RBatarang_Controllable" },
        new[] { "~Concussion", "~Disrupt" },
    };

    private static bool DirectMode()
    {
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            if (opts != null && opts.TryGetValue("p2_gadget_dpad", out var v))
            {
                return !string.Equals(Convert.ToString(v), "cycle", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch
        {
            // default below
        }
        return true;
    }

    // A name starting with "~" matches any class name containing the rest (for gadgets whose exact class is not known yet).
    private static bool NameMatches(string className, string pattern) =>
        pattern.StartsWith("~") ? className.IndexOf(pattern.Substring(1), StringComparison.OrdinalIgnoreCase) >= 0 : className == pattern;

    // Order in which gadgets that have no fixed place are dealt out to empty D-pad directions
    // (a character with fewer gadgets than Batman, such as Deathstroke, still gets every gadget on the D-pad).
    private static readonly int[] FillOrder = { GroupUp, GroupLeft, GroupDown, GroupRight, GroupDownLeft, GroupDownRight };

    private static List<GameObject>[] BuildGroups(List<GameObject> items)
    {
        var groups = new List<GameObject>[FixedGroups.Length];
        var placed = new HashSet<GameObject>();
        for (var gi = 0; gi < FixedGroups.Length; gi++)
        {
            groups[gi] = new List<GameObject>();
            foreach (var name in FixedGroups[gi])
            {
                var g = items.FirstOrDefault(x => NameMatches(ClassName(x), name));
                if (g != null && !groups[gi].Contains(g))
                {
                    groups[gi].Add(g);
                    placed.Add(g);
                }
            }
        }

        var leftovers = items.Where(x => !placed.Contains(x) && !IsNotSelectable(ClassName(x))).ToList();
        var next = 0;
        var native = NativeP2();
        foreach (var g in leftovers)
        {
            var empty = FillOrder.FirstOrDefault(gi => groups[gi].Count == 0);
            if (native && groups[empty].Count == 0 && next < FillOrder.Length)
            {
                groups[empty].Add(g);
                next++;
            }
            else
            {
                groups[GroupRight].Add(g);
            }
        }
        return groups;
    }

    private static bool IsNotSelectable(string cls) =>
        cls.IndexOf("Grapple", StringComparison.OrdinalIgnoreCase) >= 0 || cls.IndexOf("Staff", StringComparison.OrdinalIgnoreCase) >= 0
        || cls.IndexOf("Sword", StringComparison.OrdinalIgnoreCase) >= 0 || cls.IndexOf("Weapon", StringComparison.OrdinalIgnoreCase) >= 0;

    private static List<GameObject> GroupMembers(List<GameObject> items, int group) => BuildGroups(items)[group];

    // 2026-12-24: once a player's wheel is filled the game may select on their D-pad itself (seen on P2 with the shared gadgets);
    // selecting here as well then skips a gadget. A change that wasn't made here, within a press, means the game does it.
    private static readonly IntPtr[] s_lastCurrent = new IntPtr[4];
    private static readonly long[] s_gameChangedAt = new long[4];
    private static readonly bool[] s_gameSelects = new bool[4];
    private static int s_selectGen = -1;

    private static IntPtr CurrentPtr(int p) =>
        Game.GetEngine().GamePlayers[p]?.Actor?.Pawn is RPawnPlayer { InvManager: RInventoryManager inv } ? inv.CurrentGadget?.Ptr ?? IntPtr.Zero : IntPtr.Zero;

    private static void NoteOwnSelection(int p)
    {
        if (s_selectGen != World.SplitScreenWorldGate.Generation)
        {
            s_selectGen = World.SplitScreenWorldGate.Generation;
            Array.Clear(s_gameSelects);
            Array.Clear(s_lastCurrent);
            Array.Clear(s_gameChangedAt);
        }
        var cur = CurrentPtr(p);
        if (cur != s_lastCurrent[p] && s_lastCurrent[p] != IntPtr.Zero)
        {
            s_gameChangedAt[p] = Environment.TickCount64;
        }
        s_lastCurrent[p] = cur;
    }

    private static bool GameSelects(int p)
    {
        if (!s_gameSelects[p] && s_gameChangedAt[p] != 0 && Environment.TickCount64 - s_gameChangedAt[p] <= ChordWindowMs + 60)
        {
            s_gameSelects[p] = true;
            ModLog.Write($"Gadgets: the game selects on P{p + 1}'s D-pad itself; the mod leaves it alone");
        }
        return s_gameSelects[p];
    }

    // 2026-12-24: the D-pad follows the wheel that is drawn (InvManager.BM2SelectableGadgets, laid out by the game for Batman and
    // by SplitScreenStoryGadgets for the others): place 0-7 = the direction clockwise from up, 8-15 = the same pressed again.
    // False = the wheel is not filled yet, the fixed groups are used.
    internal static bool SelectPlace(int p, int mask)
    {
        if (Game.GetEngine().GamePlayers[p]?.Actor?.Pawn is not RPawnPlayer { InvManager: RInventoryManager inv } || inv.BM2SelectableGadgets.Count < 16)
        {
            return false;
        }

        bool up = (mask & 0x1) != 0, down = (mask & 0x2) != 0, left = (mask & 0x4) != 0, right = (mask & 0x8) != 0;
        var place = up ? (right ? 1 : left ? 7 : 0) : down ? (right ? 3 : left ? 5 : 4) : right ? 2 : 6;
        var there = new[] { place, place + 8 }
            .Select(i => SplitScreenStoryGadgets.Held(inv, inv.BM2SelectableGadgets[i].ToString())).OfType<RInventoryGadget>().ToList();
        if (there.Count == 0)
        {
            return true;
        }
        // like the game: the first press of a direction is always its inner gadget, the next press of the same one steps outwards
        var again = s_lastPlace[p] == place;
        s_lastPlace[p] = place;
        var target = again ? there[(there.FindIndex(g => g == inv.CurrentGadget) + 1) % there.Count] : there[0];
        inv.SetCurrentGadget(target, false);
        s_lastCurrent[p] = CurrentPtr(p); // ours, not the game's
        if (s_slotLogs++ < ModLog.Cap(30))
        {
            ModLog.Write($"Gadgets: P{p + 1} wheel place {place} -> {ClassName(target)}");
        }
        return true;
    }

    private static readonly int[] s_lastPlace = { -1, -1, -1, -1 };
    private static int s_slotLogs;
    private static int s_nativeLogs;

    private static void SelectGroup(int p, int group)
    {
        try
        {
            var engine = Game.GetEngine();
            if (engine.GamePlayers.Count <= p || engine.GamePlayers[p]?.Actor?.Pawn is not RPawnPlayer pawn || !pawn.IsValid)
            {
                return;
            }

            var inv = Get(pawn, "InvManager");
            if (inv == null)
            {
                return;
            }

            var members = GroupMembers(GadgetObjects(pawn), group);
            if (members.Count == 0)
            {
                if (s_slotLogs++ < ModLog.Cap(6))
                {
                    ModLog.Write($"Gadgets: P{p + 1} group {group} has no gadgets yet");
                }
                return;
            }

            var cur = Get(inv, "CurrentGadget") as GameObject;
            var at = cur == null ? -1 : members.FindIndex(g => g.Ptr == cur.Ptr);
            var target = members[(at + 1) % members.Count]; // not in the group yet -> first member; already in it -> next

            var m = inv.GetType().GetMethod("SetCurrentGadget", BindingFlags.Public | BindingFlags.Instance);
            if (m != null && m.GetParameters().Length == 2)
            {
                m.Invoke(inv, new object[] { target, false });
            }
            else
            {
                inv.GetType().GetProperty("CurrentGadget")?.SetValue(inv, target);
            }

            if (s_slotLogs++ < ModLog.Cap(30))
            {
                ModLog.Write($"Gadgets: P{p + 1} group {group} -> {ClassName(target)}");
            }
        }
        catch (Exception e)
        {
            ModLog.Write($"Gadgets: P{p + 1} group select failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // Logs which gadget names the game puts in each D-pad direction slot (InvManager.AvailableGadgets_0..3.SelectableGadgets).
    private static readonly HashSet<int> s_dirDumped = new();

    private static void DumpDirections(int playerIndex, RPawnPlayer pawn)
    {
        try
        {
            var inv = Get(pawn, "InvManager");
            if (inv == null)
            {
                return;
            }

            for (var d = 0; d < 4; d++)
            {
                var dir = Get(inv, $"AvailableGadgets_{d}");
                var list = Get(dir, "SelectableGadgets");
                var names = new List<string>();
                if (list is System.Collections.IEnumerable en)
                {
                    foreach (var o in en)
                    {
                        names.Add(Convert.ToString(o) ?? "?");
                    }
                }
                else if (list != null)
                {
                    names.Add($"<{list.GetType().Name}: {list}>");
                }
                ModLog.Write($"Gadgets: P{playerIndex + 1} direction slot {d} = [{string.Join(", ", names)}]");
            }
        }
        catch (Exception e)
        {
            ModLog.Write($"Gadgets: DumpDirections failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private static void DumpDirectionsOnce()
    {
        var engine = Game.GetEngine();
        for (var i = 0; i < engine.GamePlayers.Count && i < 4; i++)
        {
            if (!s_dirDumped.Contains(i) && engine.GamePlayers[i]?.Actor?.Pawn is RPawnPlayer pawn && pawn.IsValid && Get(pawn, "InvManager") != null)
            {
                s_dirDumped.Add(i);
                DumpDirections(i, pawn);
            }
        }
    }

    private const long HoldDelayMs = 320;
    private const long HoldRepeatMs = 90;
    private static readonly int[] s_holdDir = new int[4];
    private static readonly long[] s_nextRepeat = new long[4];

    // ---- extra players' gadget HUD text (drawn by SplitScreenGadgetHud), index = player (1 = P2 ...) ---------------
    private static readonly string[] s_hudText = { "", "", "", "" };
    public static string HudText(int player) => player >= 0 && player < 4 ? s_hudText[player] : "";
    public static string P2HudText => s_hudText[1];
    private static long s_nextHudText;

    private static string Friendly(string cls) => cls switch
    {
        "RBatarangBm" => "Batarang",
        "MDualClaw" => "Remote Claw",
        "RHarpoonGunBm" => "Batclaw",
        "RGooSprayBm" => "Explosive Gel",
        "RBatarang_Controllable" => "Remote Controlled Batarang",
        "RResonatorTunerBm" => "Cryptographic Sequencer",
        "RSmokeBombBm" or "MSmokeBombDK" or "MSmokeBombNB" => "Smoke Pellet",
        "MGlueGrenadeBm" => "Glue Grenade",
        "MStunGrenadeBm" => "Concussion Detonator",
        "RBatDistract" => "Sonic Batarang",
        "RBatarangRb" => "Shuriken",
        "RBatarangRb_Controllable" => "Remote Shuriken",
        "RGooSprayRb" => "Explosive Gel",
        "RRobinBatClaw" => "Zip Kick",
        "RRobinStaffShield" => "Bullet Shield",
        "MHarpoonGunDk" or "MHarpoonGunDK" or "MNinjaBruceBatClaw" => "Batclaw",
        _ when cls.IndexOf("StickyBomb", StringComparison.OrdinalIgnoreCase) >= 0 => "Sticky Bomb",
        _ when cls.IndexOf("DeathStrokeBomb", StringComparison.OrdinalIgnoreCase) >= 0 => "Proximity Bomb",
        _ when cls.IndexOf("Forensic", StringComparison.OrdinalIgnoreCase) >= 0 => "Forensics Device",
        _ when cls.IndexOf("Sonic", StringComparison.OrdinalIgnoreCase) >= 0 => "Sonic Batarang",
        _ when cls.IndexOf("Concussion", StringComparison.OrdinalIgnoreCase) >= 0 => "Concussion Detonator",
        _ when cls.IndexOf("Disrupt", StringComparison.OrdinalIgnoreCase) >= 0 => "Disruptor",
        _ => (cls.StartsWith("R") || cls.StartsWith("M")) && cls.Length > 3 ? cls.Substring(1).Replace("Bm", "") : cls,
    };

    private static void UpdateHudText()
    {
        var now = Environment.TickCount64;
        if (now < s_nextHudText)
        {
            return;
        }
        s_nextHudText = now + 120;

        var engine = Game.GetEngine();
        for (var p = 1; p < 4; p++)
        {
            if (engine.GamePlayers.Count <= p || engine.GamePlayers[p]?.Actor?.Pawn is not RPawnPlayer pawn || !pawn.IsValid)
            {
                s_hudText[p] = "";
                continue;
            }

            var inv = Get(pawn, "InvManager");
            var items = GadgetObjects(pawn);
            if (inv == null || items.Count == 0)
            {
                s_hudText[p] = "";
                continue;
            }

            var cur = Get(inv, "CurrentGadget") as GameObject;
            // Only the selected gadget's name is shown (the D-pad layout is the same as P1's wheel).
            s_hudText[p] = cur != null ? Friendly(ClassName(cur)) : "";
        }
    }

    private static void Cycle(int p, int step)
    {
        try
        {
            var engine = Game.GetEngine();
            if (engine.GamePlayers.Count <= p || engine.GamePlayers[p]?.Actor?.Pawn is not RPawnPlayer pawn || !pawn.IsValid)
            {
                return;
            }

            var inv = Get(pawn, "InvManager");
            if (inv == null)
            {
                return;
            }

            var items = GadgetObjects(pawn);
            if (items.Count == 0)
            {
                return;
            }

            var cur = Get(inv, "CurrentGadget") as GameObject;
            var idx = cur == null ? -1 : items.FindIndex(g => g.Ptr == cur.Ptr);
            var next = items[((idx < 0 ? (step > 0 ? -1 : 0) : idx) + step + items.Count) % items.Count];

            var m = inv.GetType().GetMethod("SetCurrentGadget", BindingFlags.Public | BindingFlags.Instance);
            if (m != null && m.GetParameters().Length == 2)
            {
                m.Invoke(inv, new object[] { next, false });
            }
            else
            {
                inv.GetType().GetProperty("CurrentGadget")?.SetValue(inv, next);
            }

            ModLog.Write($"Gadgets: P{p + 1} cycle {(step > 0 ? "next" : "prev")} -> {ClassName(next)}");
        }
        catch (Exception e)
        {
            ModLog.Write($"Gadgets: P{p + 1} cycle failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private static int s_followLogs;

    // P1's InvManager.DisplayedGadget follows CurrentGadget (via the HUD gadget-select flow); P2's never does, so the
    // pawn keeps drawing the default Remote Claw and the HUD stays empty. Make P2's displayed gadget follow its current one.
    private static void FollowDisplayed()
    {
        var engine = Game.GetEngine();
        for (var i = 1; i < engine.GamePlayers.Count; i++)
        {
            if (engine.GamePlayers[i]?.Actor?.Pawn is not RPawnPlayer pawn || !pawn.IsValid)
            {
                continue;
            }

            var inv = Get(pawn, "InvManager");
            if (inv == null)
            {
                continue;
            }

            var cur = Get(inv, "CurrentGadget") as GameObject;
            var shown = Get(inv, "DisplayedGadget") as GameObject;
            if (cur == null || !cur.IsValid || (shown != null && shown.IsValid && shown.Ptr == cur.Ptr))
            {
                continue;
            }

            var pi = inv.GetType().GetProperty("DisplayedGadget", BindingFlags.Public | BindingFlags.Instance);
            if (pi == null || !pi.CanWrite)
            {
                if (s_followLogs++ < ModLog.Cap(5))
                {
                    ModLog.Write("Gadgets: DisplayedGadget is not writable");
                }
                continue;
            }

            pi.SetValue(inv, cur);
            if (s_followLogs++ < ModLog.Cap(20))
            {
                ModLog.Write($"Gadgets: P{i + 1} DisplayedGadget {(shown == null ? "none" : ClassName(shown))} -> {ClassName(cur)}");
            }
        }
    }

    // Gadget objects in a pawn's GadgetList_0..N slots (the SDK exposes the static array as separate properties)
    private static List<GameObject> GadgetObjects(RPawnPlayer pawn)
    {
        var result = new List<GameObject>();
        var type = typeof(RPawnPlayer);
        for (var i = 0; i < MaxSlots; i++)
        {
            PropertyInfo? pi = type.GetProperty($"GadgetList_{i}", BindingFlags.Public | BindingFlags.Instance);
            if (pi == null)
            {
                continue;
            }

            try
            {
                if (pi.GetValue(pawn) is GameObject g && g.IsValid)
                {
                    result.Add(g);
                }
            }
            catch
            {
                // unreadable slot: skip
            }
        }
        return result;
    }

    private static readonly System.Text.RegularExpressions.Regex SelectorName =
        new(@"^(UpGadgets|DownGadgets|DoubleUpGadgets|QuickGadgets)(_\d+)?$");
    // NOTE: GadgetList is deliberately NOT synced. Each pawn must keep its own gadget objects (owner = that pawn);
    // copying P1's onto P2 made P2 fire P1's gadgets.
    private static readonly System.Text.RegularExpressions.Regex ListName = new(@"^GadgetList(_\d+)?$");

    private static int s_selLogs;

    // The D-pad / quick-select slots (UpGadgets_N, DownGadgets_N, ...). P2's gadgets exist but these stay empty,
    // so nothing can be selected. Copy whatever P1 has in them onto P2 (same property, same type).
    private static void SyncSelectors(RPawnPlayer from, RPawnPlayer to, int index)
    {
        foreach (var pi in typeof(RPawnPlayer).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!SelectorName.IsMatch(pi.Name) || !pi.CanRead || !pi.CanWrite || pi.GetIndexParameters().Length > 0)
            {
                continue;
            }

            try
            {
                var src = pi.GetValue(from);
                var dst = pi.GetValue(to);
                var a = Convert.ToString(src) ?? "";
                var b = Convert.ToString(dst) ?? "";
                if (a == b)
                {
                    continue;
                }

                pi.SetValue(to, src);
                if (s_selLogs++ < ModLog.Cap(30))
                {
                    ModLog.Write($"Gadgets: P{index + 1}.{pi.Name} '{b}' -> '{a}' ({pi.PropertyType.Name})");
                }
            }
            catch (Exception e)
            {
                if (s_selLogs++ < ModLog.Cap(30))
                {
                    ModLog.Write($"Gadgets: P{index + 1}.{pi.Name} copy failed: {e.GetType().Name}: {e.Message}");
                }
            }
        }
    }

    private static readonly Dictionary<int, string> s_lastSel = new();
    private static int s_selChangeLogs;

    // Reads named public properties by reflection ("name=value ..."); missing ones are skipped.
    private static string Props(object? o, params string[] names)
    {
        if (o == null)
        {
            return "<null>";
        }

        var sb = new System.Text.StringBuilder();
        foreach (var n in names)
        {
            try
            {
                var pi = o.GetType().GetProperty(n, BindingFlags.Public | BindingFlags.Instance);
                if (pi != null && pi.GetIndexParameters().Length == 0)
                {
                    sb.Append(n).Append('=').Append(Convert.ToString(pi.GetValue(o))).Append(' ');
                }
            }
            catch
            {
            }
        }
        return sb.ToString().Trim();
    }

    private static object? Get(object? o, string name)
    {
        try
        {
            return o?.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(o);
        }
        catch
        {
            return null;
        }
    }

    private static readonly string[] InvProps =
    {
        "CurrentGadget", "CurrentGadgetIndex", "DisplayedGadget", "PrevGadget", "SelectableGadgetCount", "DeviceRequestedIndex",
        "AvailableGadgets_0", "AvailableGadgets_1", "AvailableGadgets_2", "AvailableGadgets_3"
    };

    private static readonly string[] CtrlProps =
    {
        "bDisableGadgetSelect", "bDisableGadgets", "bBlockCycleGadgets", "bHideHudGadgets", "KeyboardQuickGadget", "QuickGadgetTrigger", "UsedQuickGadget"
    };

    // Logs whenever a player's selected gadget state changes: the pawn's LastGadget plus the inventory manager's CurrentGadget.
    private static void LogSelection(RPawnPlayer pawn, int index)
    {
        try
        {
            var inv = Get(pawn, "InvManager");
            var ctrl = Get(pawn, "Controller");
            var v = $"Last={pawn.LastGadget} | Inv[{Props(inv, InvProps)}] | Ctrl[{Props(ctrl, CtrlProps)}]";
            if (!s_lastSel.TryGetValue(index, out var old) || old != v)
            {
                s_lastSel[index] = v;
                if (s_selChangeLogs++ < ModLog.Cap(80))
                {
                    ModLog.Write($"Gadgets: P{index + 1} state -> {v}");
                }
            }
        }
        catch
        {
        }
    }

    private static string ClassName(GameObject g) => Convert.ToString(g.Class?.Name) ?? "?";

    private static void Sync()
    {
        var mode = Mode();
        if (mode == "off")
        {
            return;
        }

        var engine = Game.GetEngine();
        if (engine.GamePlayers.Count < 2)
        {
            return;
        }

        var p1 = engine.GamePlayers[0]?.Actor?.Pawn as RPawnPlayer;
        if (p1 == null || !p1.IsValid)
        {
            return;
        }

        List<GameObject>? p1Gadgets = null;

        for (var i = 1; i < engine.GamePlayers.Count; i++)
        {
            var pawn = engine.GamePlayers[i]?.Actor?.Pawn as RPawnPlayer;
            if (pawn == null || !pawn.IsValid)
            {
                continue;
            }

            if (mode == "all")
            {
                if (s_allGiven.Add(pawn.Ptr))
                {
                    pawn.DebugGiveAllGadgets();
                    Log($"Gadgets: P{i + 1} given every gadget (DebugGiveAllGadgets)");
                }
                continue;
            }

            LogSelection(p1, 0);
            LogSelection(pawn, i);
            if (NativeP2())
            {
                if (s_nativeLogs++ < ModLog.Cap(3))
                {
                    Log($"Gadgets: P{i + 1} keeps its own character's gadgets: {string.Join(", ", GadgetObjects(pawn).Select(ClassName))}");
                }
                continue;
            }
            SyncSelectors(p1, pawn, i);

            p1Gadgets ??= GadgetObjects(p1);
            var have = new HashSet<string>();
            foreach (var g in GadgetObjects(pawn))
            {
                have.Add(ClassName(g));
            }

            foreach (var g in p1Gadgets)
            {
                var name = ClassName(g);
                if (have.Contains(name) || g.Class == null)
                {
                    continue;
                }

                try
                {
                    pawn.GiveGadget(g.Class, false, true);
                    have.Add(name);
                    Log($"Gadgets: P{i + 1} given {name}");
                }
                catch (Exception e)
                {
                    Log($"Gadgets: P{i + 1} could not be given {name}: {e.GetType().Name}: {e.Message}");
                }
            }
        }
    }

    // Debug: NumPad8 logs the gadget classes each player holds
    public override void OnKeyDown(Keys key)
    {
        // Manual gadget cycling for P2 (keyboard fallback): NumPad4 = previous, NumPad6 = next.
        if (key == Keys.NumPad4 || key == Keys.NumPad6)
        {
            Cycle(1, key == Keys.NumPad6 ? 1 : -1); // one keyboard: stays on P2
        }

        if (key == Keys.NumPad8)
        {
            try
            {
                var engine = Game.GetEngine();
                for (var i = 0; i < engine.GamePlayers.Count; i++)
                {
                    if (engine.GamePlayers[i]?.Actor?.Pawn is RPawnPlayer pawn)
                    {
                        var names = GadgetObjects(pawn).Select(ClassName);
                        DumpDirections(i, pawn);
                        ModLog.Write($"Gadgets: P{i + 1} holds [{string.Join(", ", names)}]");
                        foreach (var g in GadgetObjects(pawn))
                        {
                            try
                            {
                                var ow = g.GetType().GetProperty("Owner")?.GetValue(g);
                                ModLog.Write($"Gadgets: P{i + 1} {ClassName(g)} Owner={ow} ({(ow is RPawnPlayer rp && rp.Ptr == pawn.Ptr ? "self" : "OTHER")})");
                            }
                            catch { }
                        }
                        foreach (var pi in typeof(RPawnPlayer).GetProperties(BindingFlags.Public | BindingFlags.Instance))
                        {
                            var n = pi.Name;
                            if (pi.GetIndexParameters().Length > 0 || ListName.IsMatch(n))
                            {
                                continue;
                            }
                            if (SelectorName.IsMatch(n) || (n.Contains("Gadget") && !n.StartsWith("GadgetList")))
                            {
                                ModLog.Write($"Gadgets: P{i + 1}.{pi.Name} = '{Convert.ToString(pi.GetValue(pawn))}' ({pi.PropertyType.Name})");
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                ModLog.Write($"Gadgets: dump failed: {e.GetType().Name}: {e.Message}");
            }
        }

        base.OnKeyDown(key);
    }
}
