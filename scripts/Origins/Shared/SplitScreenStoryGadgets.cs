using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using Etkramer.SplitScreen.World;

namespace Etkramer.SplitScreen.Characters;

// Story mode: everyone who isn't Batman carries the gadgets the story needs, on a wheel laid out like Batman's
// (user, 2026-12-24; ported from the City mod). Needed by every player: remote batarang, Batclaw, remote claw, explosive gel, glue
// grenade, smoke pellet, Disruptor. What a character already has a version of is not given twice:
//   Robin        remote batarang, gel, smoke, zip claw (SplitScreenZipClaw makes it work as a Batclaw)
//   Deathstroke  Batclaw (MHarpoonGunDk is a whole Batclaw with its own rope) next to his remote claw, smoke, and his sticky
//                bomb for gel; the remote batarang is Batman's
//   Ninja Bruce  Batclaw, smoke; the rest is Batman's
// Joker and Bruce Wayne are left out (other bodies / no gadgets).
//
// Wheel: 0-7 = one press (0 = up, clockwise), 8-15 = the same directions pressed twice. A gadget with an equivalent on
// Batman's wheel goes where his is; the character's own go in the free places around them. At most 13 (user), as Batman.
// The game refills InvManager.BM2SelectableGadgets from the character's data (RAddContentPlayerCharacter) whenever its
// gadget list changes, so the layout is written there; writing only the inventory's copy is undone by the next refill.
//
// Things that matter when giving a gadget:
//  - bDuringSetup = true, or the story's upgrade is unlocked in the save.
//  - it can change PersistentData.CurrentGadgetName: put back.
//  - GiveGadget writes GadgetList[gadget.GadgetListEnum], which may hold the character's own gadget: put back, and the new
//    one goes in a free place. Quickfire buttons are places in that list.
//  - aiming poses are looked up by name on the character and only Batman has these: see AddPoses.
//
// [options] story_gadgets = "story" (default: only what Batman has unlocked) | "off"
[Script]
public sealed class SplitScreenStoryGadgets : Script
{
    internal const int MaxOnWheel = 13;
    private const long IntervalMs = 2000;

    private sealed class Shared
    {
        public string Batman = "";                 // Batman's class
        public string[] Own = Array.Empty<string>(); // the characters' versions of it
        public bool Give;                          // needed by everyone
    }

    private static readonly Shared[] Gadgets =
    {
        new() { Batman = "RHarpoonGunBm", Own = new[] { "RRobinBatClaw", "MHarpoonGunDk", "MNinjaBruceBatClaw" } },
        new() { Batman = "MDualClaw", Give = true }, // user, 2026-12-24
        new() { Batman = "RBatarangBm", Own = new[] { "RBatarangRb", "MBatarangDK", "MShurikenNB" } },
        new() { Batman = "RBatarang_Controllable", Own = new[] { "RBatarangRb_Controllable" }, Give = true },
        new() { Batman = "RGooSprayBm", Own = new[] { "RGooSprayRb", "MDeathStrokeStickyBomb" }, Give = true },
        new() { Batman = "RSmokeBombBm", Own = new[] { "MSmokeBombDK", "MSmokeBombNB" }, Give = true },
        new() { Batman = "MGlueGrenadeBm", Give = true },
        new() { Batman = "MWeaponDisruptorBm", Give = true },
    };

    private static readonly string[] Characters = { "RPawnPlayerRobin", "MPawnPlayerDeathStroke", "MPawnPlayerNinjaBruce" };

    private static readonly string[] Skip = { "GDScramblerGadget" }; // Robin's, only does something online

    // The button that fires this keeps firing it: Robin's double RT shield is better in combat than Batman's gadget there (user).
    private static readonly string[] KeepButton = { "RRobinStaffShield" };

    // where the character's own gadgets go, best first. Two presses on a diagonal (9, 11, 13, 15) are drawn on top of the
    // one-press gadget there (seen in City), so those come last.
    private static readonly int[] FreePlaces = { 7, 1, 2, 6, 3, 5, 0, 4, 10, 14, 12, 8, 9, 11, 13, 15 };

    private static readonly Dictionary<IntPtr, long> s_firstSeen = new();
    private static readonly HashSet<string> s_failed = new();
    private static readonly HashSet<string> s_said = new();
    private static long s_next;
    private static long s_nextCheck;
    private static int s_gen = -1;

    internal static string Option(string key, string def)
    {
        try
        {
            return SplitScreen.Instance.Options.TryGetValue(key, out var v) ? Convert.ToString(v)?.Trim().ToLowerInvariant() ?? def : def;
        }
        catch
        {
            return def;
        }
    }

    private static void Say(string msg)
    {
        if (s_said.Count < 200 && s_said.Add(msg))
        {
            ModLog.Write($"StoryGadgets: {msg}");
        }
    }

    public override void OnTick()
    {
        base.OnTick();
        var now = Environment.TickCount64;
        if (!SplitScreenWorldGate.Settled)
        {
            return;
        }
        if (now >= s_nextCheck && Option("story_gadgets", "story") != "off")
        {
            s_nextCheck = now + 50;
            NotOffTheWheel();
        }
        if (now < s_next)
        {
            return;
        }
        s_next = now + IntervalMs;

        try
        {
            Sync(now);
        }
        catch (Exception e)
        {
            Say($"failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    internal static string ClassOf(GameObject g) => g.Class?.Name.ToString() ?? "";

    // GetGadgetByName also answers with a subclass of the one asked for.
    internal static RInventoryGadget? Held(RInventoryManager inv, string cls) =>
        cls.Length > 0 && cls != "None" && inv.GetGadgetByName(new FName(cls), false) is { } gadget && Same(ClassOf(gadget), cls) ? gadget : null;

    private static RInventoryGadget? HeldVersion(RInventoryManager inv, Shared g) =>
        g.Own.Append(g.Batman).Select(n => Held(inv, n)).FirstOrDefault(x => x != null);

    private static void Sync(long now)
    {
        var players = Game.GetEngine().GamePlayers;
        var info = Game.GetGameInfo();
        if (Option("story_gadgets", "story") == "off" || players.Count < 2 || info == null || info.IsFrontend() || !info.IsStoryMode())
        {
            return;
        }

        if (s_gen != SplitScreenWorldGate.Generation)
        {
            s_gen = SplitScreenWorldGate.Generation;
            s_firstSeen.Clear();
            s_failed.Clear();
            s_said.Clear();
        }

        var pawns = new List<(int Index, RPlayerController Pc, RPawnPlayer Pawn)>();
        for (var i = 0; i < players.Count; i++)
        {
            if (players[i]?.Actor is RPlayerController pc && pc.Pawn is RPawnPlayer pawn && pawn.IsValid && pawn.Health > 0
                && pawn.InvManager is RInventoryManager)
            {
                pawns.Add((i, pc, pawn));
            }
        }

        // Whoever plays Batman: his classes only exist while his package is loaded, and his belt says what is unlocked.
        var him = pawns.FirstOrDefault(p => p.Pawn is RPawnPlayerBm);
        if (him.Pawn is not RPawnPlayerBm batman || DataOf(him.Pc) is not { } batmanData)
        {
            return;
        }
        var batmanInv = (RInventoryManager)batman.InvManager;

        foreach (var (index, pc, pawn) in pawns)
        {
            var kind = ClassOf(pawn);
            if (!Characters.Any(c => Same(c, kind)))
            {
                continue;
            }

            // The game hands out the character's own gadgets just after the pawn appears; wait for that, and for cutscenes.
            if (!s_firstSeen.TryGetValue(pawn.Ptr, out var seen))
            {
                s_firstSeen[pawn.Ptr] = now;
                continue;
            }
            if (now - seen < IntervalMs || pc.bCinematicMode || pc.HudMovieNew == null)
            {
                continue;
            }

            var inv = (RInventoryManager)pawn.InvManager;
            var given = false;
            foreach (var g in Gadgets.Where(g => g.Give))
            {
                if (s_failed.Contains($"{pawn.Ptr}:{g.Batman}") || HeldVersion(inv, g) != null || Held(batmanInv, g.Batman) is not { } his)
                {
                    continue; // failed before, has one, or not unlocked yet
                }
                if (Give(pawn, inv, his))
                {
                    given = true;
                    Say($"P{index + 1} ({kind}) was given {g.Batman}");
                }
                else
                {
                    s_failed.Add($"{pawn.Ptr}:{g.Batman}");
                    Say($"P{index + 1} ({kind}) could not be given {g.Batman}");
                }
            }

            var moved = Arrange(pc, inv, batmanData, index);
            moved |= ArrangeKeys(pc, inv, batmanData, index);
            QuickFires(pawn, inv, batman, index);
            AddPoses(pawn, batman, index);
            LendPullMove(pawn, batman, index);
            if (given || moved)
            {
                pc.GadgetsUpdated();
            }
        }
    }

    private static RAddContentPlayerCharacter? DataOf(RPlayerController pc)
    {
        var slot = pc.GetMultiplayerIndex();
        return pc.GetGRI() is RGameRI gri && slot >= 0 && slot < gri.PlayerCharacters.Count ? gri.PlayerCharacters[slot].CharacterData : null;
    }

    private static bool Give(RPawnPlayer pawn, RInventoryManager inv, RInventoryGadget his)
    {
        var save = Game.GetPersistentData();
        var saved = save?.CurrentGadgetName ?? FName.None;
        var held = inv.CurrentGadget;
        var list = pawn.GadgetList;
        var place = his.GadgetListEnum;
        var own = place >= 0 && place < list.Count ? list[place] : null;
        var name = ClassOf(his);
        try
        {
            pawn.GiveGadget(his.Class, false, true);
            if (held != null && inv.CurrentGadget != held)
            {
                inv.SetCurrentGadget(held, false);
            }
        }
        finally
        {
            if (save != null)
            {
                save.CurrentGadgetName = saved;
            }
        }

        var given = Held(inv, name);
        if (given != null && own != null && own != given)
        {
            pawn.GadgetList[place] = own;
            ListPlace(pawn, given);
        }
        return given != null;
    }

    // ---- the wheel ----------------------------------------------------------------------------------------------------

    private static string At(RAddContentPlayerCharacter data, int place) =>
        (place < 8 ? data.GadgetsConsoleInner[place] : data.GadgetsConsoleOuter[place - 8]).ToString();

    private static bool Arrange(RPlayerController pc, RInventoryManager inv, RAddContentPlayerCharacter batman, int index)
    {
        var wheel = inv.BM2SelectableGadgets;
        if (wheel.Count < 16 || DataOf(pc) is not { } data || data.Ptr == batman.Ptr)
        {
            return false; // not filled yet, or the game is using Batman's data for this player
        }

        var plan = new string?[16];
        for (var i = 0; i < 16; i++)
        {
            var name = At(batman, i);
            var same = Gadgets.FirstOrDefault(g => Same(g.Batman, name));
            if (same == null)
            {
                continue;
            }
            // "" = kept free for what the story has not unlocked yet, so nothing moves later.
            plan[i] = HeldVersion(inv, same) is { } mine ? ClassOf(mine) : same.Give ? "" : null;
        }

        // A two-press gadget whose one-press place stays empty (the Disruptor, under Batman's Concussion Detonator, which only he
        // has) moves in, so there is no hole in the wheel (user).
        for (var i = 0; i < 8; i++)
        {
            if (plan[i] == null && plan[i + 8] != null)
            {
                (plan[i], plan[i + 8]) = (plan[i + 8], null);
            }
        }

        // the character's own, then anything given that Batman has no place for. Read in the order of FreePlaces, so a second pass
        // over the finished wheel gives the same wheel.
        var rest = FreePlaces.Select(i => At(data, i))
            .Concat(Enumerable.Range(0, 16).Select(i => wheel[i].ToString()))
            .Concat(Gadgets.Select(g => HeldVersion(inv, g)).OfType<RInventoryGadget>().Select(ClassOf))
            .Where(n => !Skip.Contains(n) && Held(inv, n) != null).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var name in rest)
        {
            if (plan.Any(p => p != null && Same(p, name)))
            {
                continue;
            }
            if (plan.Count(p => p != null) >= MaxOnWheel)
            {
                Say($"P{index + 1}: no room for {name}, the wheel already has {MaxOnWheel}");
                continue;
            }
            plan[FreePlaces.First(p => plan[p] == null)] = name;
        }

        var changed = false;
        for (var i = 0; i < 16; i++)
        {
            var name = string.IsNullOrEmpty(plan[i]) ? "None" : plan[i]!;
            if (!Same(At(data, i), name))
            {
                changed = true;
                if (i < 8)
                {
                    data.GadgetsConsoleInner[i] = new FName(name);
                }
                else
                {
                    data.GadgetsConsoleOuter[i - 8] = new FName(name);
                }
            }
            if (!Same(wheel[i].ToString(), name))
            {
                changed = true;
                wheel[i] = new FName(name);
            }
        }
        if (changed)
        {
            Say($"Batman's wheel: {string.Join(", ", Enumerable.Range(0, 16).Where(i => At(batman, i) != "None").Select(i => $"{i} {At(batman, i)}"))}");
            Say($"P{index + 1} wheel: {string.Join(", ", Enumerable.Range(0, 16).Where(i => !string.IsNullOrEmpty(plan[i])).Select(i => $"{i} {plan[i]}"))}");
        }
        return changed;
    }

    // The number keys. This list also decides what the game picks while it shows the keyboard strip, so it must hold the given
    // gadgets and not Robin's scrambler, which came out in place of the Disruptor (2026-12-24). Batman's keys, the rest in the gaps.
    private static bool ArrangeKeys(RPlayerController pc, RInventoryManager inv, RAddContentPlayerCharacter batman, int index)
    {
        var keys = inv.PCSelectableGadgets;
        if (keys.Count == 0 || DataOf(pc) is not { } data || data.Ptr == batman.Ptr)
        {
            return false;
        }
        var count = Math.Min(keys.Count, Math.Min(data.GadgetsPC.Count, batman.GadgetsPC.Count));
        var plan = new string?[count];
        for (var i = 0; i < count; i++)
        {
            if (Gadgets.FirstOrDefault(g => Same(g.Batman, batman.GadgetsPC[i].ToString())) is { } same)
            {
                plan[i] = HeldVersion(inv, same) is { } mine ? ClassOf(mine) : "";
            }
        }
        foreach (var name in Enumerable.Range(0, count).Select(i => keys[i].ToString())
                     .Concat(Enumerable.Range(0, inv.BM2SelectableGadgets.Count).Select(i => inv.BM2SelectableGadgets[i].ToString()))
                     .Where(n => !Skip.Contains(n) && Held(inv, n) != null).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
        {
            var free = Array.IndexOf(plan, null);
            if (free >= 0 && !plan.Any(p => p != null && Same(p, name)))
            {
                plan[free] = name;
            }
        }
        var changed = false;
        for (var i = 0; i < count; i++)
        {
            var name = string.IsNullOrEmpty(plan[i]) ? "None" : plan[i]!;
            if (!Same(keys[i].ToString(), name) || !Same(data.GadgetsPC[i].ToString(), name))
            {
                changed = true;
                keys[i] = new FName(name);
                data.GadgetsPC[i] = new FName(name);
            }
        }
        if (changed)
        {
            Say($"P{index + 1} keys: {string.Join(", ", plan.Select((n, i) => (n, i)).Where(x => !string.IsNullOrEmpty(x.n)).Select(x => $"{x.i + 1} {x.n}"))}");
        }
        return changed;
    }

    // Whatever picks it, a gadget that is off the wheel is swapped for the Disruptor, which looks and reads like Robin's scrambler.
    private static void NotOffTheWheel()
    {
        var players = Game.GetEngine().GamePlayers;
        for (var i = 0; i < players.Count; i++)
        {
            if (players[i]?.Actor?.Pawn is RPawnPlayer { InvManager: RInventoryManager inv } && inv.CurrentGadget is { } now && Skip.Contains(ClassOf(now))
                && Held(inv, "MWeaponDisruptorBm") is { } instead)
            {
                inv.SetCurrentGadget(instead, false);
                Say($"P{i + 1}: had {ClassOf(now)} out, given the Disruptor instead");
            }
        }
    }

    // QuickGadgets[button] is a place in the pawn's GadgetList. Each button Batman has a gadget on gets the character's gadget
    // for the same job; a button whose gadget they don't have keeps its own.
    private static void QuickFires(RPawnPlayer pawn, RInventoryManager inv, RPawnPlayerBm batman, int index)
    {
        for (var button = 0; button < batman.QuickGadgets.Count && button < pawn.QuickGadgets.Count; button++)
        {
            var at = batman.QuickGadgets[button];
            if (at < 0 || at >= batman.GadgetList.Count || batman.GadgetList[at] is not { } his)
            {
                continue;
            }
            if (Gadgets.FirstOrDefault(g => Same(g.Batman, ClassOf(his))) is not { } same || HeldVersion(inv, same) is not { } mine)
            {
                continue;
            }
            var place = ListPlace(pawn, mine);
            var was = pawn.QuickGadgets[button];
            if (place < 0 || place == was)
            {
                continue;
            }
            var old = was >= 0 && was < pawn.GadgetList.Count ? pawn.GadgetList[was] : null;
            if (old != null && KeepButton.Contains(ClassOf(old)))
            {
                continue;
            }
            if (old == mine)
            {
                continue; // Ninja Bruce's shuriken is in the list twice
            }
            pawn.QuickGadgets[button] = place;
            Say($"P{index + 1}: quickfire button {button} fires {ClassOf(mine)} instead of {(old == null ? "nothing" : ClassOf(old))}");
        }

        // a button on a gadget that is off the wheel (Robin's scrambler) gets the one whose button was kept, his glue grenade
        for (var button = 0; button < pawn.QuickGadgets.Count; button++)
        {
            var at = pawn.QuickGadgets[button];
            if (at < 0 || at >= pawn.GadgetList.Count || pawn.GadgetList[at] is not { } off || !Skip.Contains(ClassOf(off)))
            {
                continue;
            }
            var used = Enumerable.Range(0, pawn.QuickGadgets.Count).Select(b => pawn.QuickGadgets[b]).ToHashSet();
            var spare = Gadgets.Where(g => g.Give && Enumerable.Range(0, batman.QuickGadgets.Count).Any(b => batman.QuickGadgets[b] is var h && h >= 0
                    && h < batman.GadgetList.Count && batman.GadgetList[h] is { } theirs && Same(ClassOf(theirs), g.Batman)))
                .Select(g => HeldVersion(inv, g)).OfType<RInventoryGadget>().Select(g => ListPlace(pawn, g))
                .Where(i => i >= 0 && !used.Contains(i)).DefaultIfEmpty(-1).First();
            if (spare >= 0)
            {
                pawn.QuickGadgets[button] = spare;
                Say($"P{index + 1}: quickfire button {button} fires {ClassOf(pawn.GadgetList[spare])} instead of {ClassOf(off)}");
            }
        }
    }

    private static int ListPlace(RPawnPlayer pawn, RInventoryGadget gadget)
    {
        for (var i = 0; i < pawn.GadgetList.Count; i++)
        {
            if (pawn.GadgetList[i] == gadget)
            {
                return i;
            }
        }
        for (var i = pawn.GadgetList.Count - 1; i > 0; i--)
        {
            if (pawn.GadgetList[i] == null)
            {
                pawn.GadgetList[i] = gadget;
                return i;
            }
        }
        return -1;
    }

    // ---- poses --------------------------------------------------------------------------------------------------------

    // The game uses the same override slot itself and clears it afterwards, so it is refilled whenever it is empty and left
    // alone while the game has something in it. The character's own poses are found first.
    private static void AddPoses(RPawnPlayer pawn, RPawnPlayerBm batman, int index)
    {
        if (pawn.OverrideUnarmedWeaponConfig != null || s_failed.Contains($"{pawn.Ptr}:poses"))
        {
            return;
        }

        try
        {
            var config = GameObject.ConstructObject<RWeaponConfig>(pawn);
            config.PoseConfigs.Add(GameObject.ConstructObject<RPoseConfig>(config));
            // A pose finds its animations only in the sets of the config it came in, and some stand on a movement animation:
            // without the character's own sets City's Robin T-posed. His come first so he keeps his own way of standing.
            foreach (var set in batman.AnimationConfig.GadgetAnimSets.Concat(pawn.AnimationConfig.CharacterSpecificAnimSets)
                         .Concat(pawn.AnimationConfig.MovementAnimSets))
            {
                config.AnimSets.Add(set);
            }
            batman.AddMagneticBlastMovesToWeaponConfig(config); // the Disruptor is held in these
            // the glue grenade: an ordinary throw waits for the FreezeBlast poses and never leaves "Priming" without them
            batman.AddFreezeBlastMovesToWeaponConfig(config);
            batman.AddFreezeClusterMovesToWeaponConfig(config); // thrown as a cluster
            if (pawn is not MPawnPlayerDeathStroke) // has his own
            {
                batman.AddRemoteClawMovesToWeaponConfig(config);
            }
            if (pawn.GooSpray != null && Same(ClassOf(pawn.GooSpray), "RGooSprayBm"))
            {
                batman.AddExplosiveGelAndDetonatorMovesToWeaponConfig(config);
            }
            pawn.AddToUnarmedWeaponConfig(config);
            Say($"P{index + 1}: {config.PoseConfigs[0].Poses.Count} gadget poses added");
        }
        catch (Exception e)
        {
            s_failed.Add($"{pawn.Ptr}:poses");
            Say($"P{index + 1}: poses failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // Pull points need a move of their own, which a claw made for enemies doesn't have.
    private static void LendPullMove(RPawnPlayer pawn, RPawnPlayerBm batman, int index)
    {
        if (pawn.HarpoonGun is { HarpoonDragTriggerMove: null } claw && batman.HarpoonGun?.HarpoonDragTriggerMove is { } move)
        {
            claw.HarpoonDragTriggerMove = move;
            Say($"P{index + 1}: {ClassOf(claw)} has the Batclaw's move for pull points");
        }
    }
}
