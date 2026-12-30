using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.Engine;
using BmSDK.Framework;

namespace Etkramer.SplitScreen.World;

// Both players hear the game (2026-12-15, user: "audio seems to prioritise where p2s location is ... p1s combat or dialogue
// being unheard when p2 is further away").
//
// Cause: while drawing, the game tells its sound device where "the player" (slot 0) and "the camera" (slot 1) are, once for
// every player, always in the same slots (slot 2 is made from those two). P2 is drawn last, so P2 overwrote P1 every frame and
// the whole game was heard from P2's position.
//
// Fix: the slots keep P1's position. P2 gets their own set of Wwise listeners (the game uses ids 0-2, P2 gets 3-5; Wwise has 8),
// and every sound source is heard by the player nearest to it. The source's own update (distance volume, muffling behind walls)
// runs with that player's position in the slots. One player = one set per source, so nothing is played twice.
// Sounds without a place in the world (music, menus) stay with P1's set. Nothing changes with one player.
// [options] split_audio = true. Logged as "SplitAudio:".
[Script]
public sealed unsafe class SplitAudio : Script
{
    // Arkham Origins. Addresses are relative to the exe; each one is checked before anything is changed.
    private const int RvaSetListener = 0x851790;    // sound device: SetListener(slot, location, front, up)
    private const string GuardSetListener = "83ec3ca1";
    private const int RvaSourceTick = 0x785E80;     // AkComponent update
    private const string GuardSourceTick = "6aff68";
    private const int RvaSetActive = 0xD76E30;      // AK::SoundEngine::SetActiveListeners
    private const string GuardSetActive = "558bec83ec388b4d088b550cb80e000000668945ca894dd0";
    private const int RvaPipeline = 0xD76F30;       // AK::SoundEngine::SetListenerPipeline
    private const string GuardPipeline = "558bec83ec388b4d088a550cb81b0000";
    private const int RvaSpatialization = 0xD76EC0; // AK::SoundEngine::SetListenerSpatialization
    private const int SlotId = 0x254;               // sound device: slot 0's listener id, its location 4 bytes later
    private const int SourceId = 0x140;             // AkComponent: its two Wwise source ids
    private const int SourceLocation = 0x11C;
    private const int Stride = 0x38;              // one slot: mask, id, location, front, up, time, flag
    private const int SpanInts = (2 * Stride + 0x30) / 4; // from slot 0's id to slot 2's time
    private const int IdShift = 3;                // P2's listener ids = P1's + 3

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate void SetListenerFn(IntPtr self, int slot, IntPtr location, IntPtr front, IntPtr up);

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate void SourceTickFn(IntPtr self, int deltaTimeBits, int arg);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetActiveListenersFn(uint source, uint mask);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetListenerPipelineFn(uint listener, int audio, int feedback);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetListenerSpatializationFn(uint listener, int spatialized, IntPtr volumes);

    private static SetListenerFn? s_setListener;
    private static SourceTickFn? s_sourceTick;
    private static SetActiveListenersFn? s_setActive;
    private static SetListenerFn? s_setListenerDetour;   // kept so the garbage collector never takes them
    private static SourceTickFn? s_sourceTickDetour;
    private static SetActiveListenersFn? s_setActiveDetour;
    private static SetListenerPipelineFn? s_pipeline;
    private static SetListenerSpatializationFn? s_spatialization;

    private sealed class Source
    {
        public uint Base;      // the listeners the game chose for it
        public uint Sent;      // what Wwise was told last
        public bool NearP2;
        public long Seen;
    }

    private static readonly object s_lock = new();
    private static readonly Dictionary<uint, Source> s_sources = [];
    private static readonly int[] s_ear2 = new int[SpanInts];
    private static IntPtr s_device;
    private static long s_ear2At;
    private static bool s_haveEar2, s_prepared, s_failed, s_wasOn;
    private static int s_players, s_drawn, s_thread, s_toP2, s_toP1;
    private static int s_drawing = -1;
    private static bool s_nested, s_swapped;
    private static long s_nextReport;

    private static bool Ready => !s_failed && s_setListener != null && s_sourceTick != null && s_setActive != null;

    // P2 has an ear while P2's view is being drawn (not in single-view cutscenes or boss cameras: then P1's view is everyone's)
    private static bool On => Ready && s_haveEar2 && s_players >= 2 && Environment.TickCount64 - s_ear2At < 500;

    private static bool Matches(int rva, string hex)
    {
        var at = MemUtil.GetPointer<byte>((IntPtr)rva);
        for (var i = 0; i < hex.Length / 2; i++)
        {
            if (at[i] != Convert.ToByte(hex.Substring(i * 2, 2), 16))
            {
                return false;
            }
        }
        return true;
    }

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
                if (global::Etkramer.SplitScreen.SplitScreen.Instance?.Options is { } o && o.TryGetValue("split_audio", out var v) && v is bool b)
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
                ModLog.Write("SplitAudio: off (split_audio = false)");
            }
            else if (!Matches(RvaSetListener, GuardSetListener) || !Matches(RvaSourceTick, GuardSourceTick) || !Matches(RvaSetActive, GuardSetActive)
                     || !Matches(RvaPipeline, GuardPipeline))
            {
                ModLog.Write("SplitAudio: code guard failed (different game build?); not installed, sound follows the last player drawn as before");
            }
            else
            {
                s_pipeline = Marshal.GetDelegateForFunctionPointer<SetListenerPipelineFn>((IntPtr)MemUtil.GetPointer<byte>((IntPtr)RvaPipeline));
                s_spatialization = Marshal.GetDelegateForFunctionPointer<SetListenerSpatializationFn>((IntPtr)MemUtil.GetPointer<byte>((IntPtr)RvaSpatialization));
                s_setActiveDetour = SetActiveDetour;
                s_sourceTickDetour = SourceTickDetour;
                s_setListenerDetour = SetListenerDetour;
                s_setActive = DetourUtil.Hook<SetActiveListenersFn>((IntPtr)RvaSetActive, s_setActiveDetour).Original;
                s_sourceTick = DetourUtil.Hook<SourceTickFn>((IntPtr)RvaSourceTick, s_sourceTickDetour).Original;
                s_setListener = DetourUtil.Hook<SetListenerFn>((IntPtr)RvaSetListener, s_setListenerDetour).Original;
                ModLog.Write("SplitAudio: installed (every sound is heard by the nearest player)");
            }
        }
        catch (Exception e)
        {
            s_failed = true;
            ModLog.Write($"SplitAudio: install failed: {e.GetType().Name}: {e.Message}");
        }
    }

    public override void OnTick()
    {
        s_thread = Environment.CurrentManagedThreadId;
        s_drawn = 0;
        if (!Ready)
        {
            return;
        }
        try
        {
            s_players = Game.GetEngine().GamePlayers.Count;
        }
        catch
        {
            s_players = 0;
        }
        var now = Environment.TickCount64;
        var on = On;
        if (on != s_wasOn)
        {
            s_wasOn = on;
            ModLog.Write(on ? "SplitAudio: on, P2 has their own ear" : "SplitAudio: P2's ear is off, everything is heard by P1");
            if (!on)
            {
                GiveAllBack();
            }
        }
        if (now < s_nextReport)
        {
            return;
        }
        s_nextReport = now + 30000;
        lock (s_lock)
        {
            if (s_sources.Count > 8192)
            {
                foreach (var id in s_sources.Where(k => !k.Value.NearP2 && now - k.Value.Seen > 60000).Select(k => k.Key).ToArray())
                {
                    s_sources.Remove(id);
                }
            }
            if (on)
            {
                ModLog.Write($"SplitAudio: {s_sources.Count} sources known, {s_sources.Values.Count(x => x.NearP2 && now - x.Seen < 1000)} now heard by P2; changed hands {s_toP2} to P2, {s_toP1} to P1");
            }
        }
    }

    private static void GiveAllBack()
    {
        lock (s_lock)
        {
            foreach (var (id, x) in s_sources)
            {
                x.NearP2 = false;
                if (x.Sent != x.Base)
                {
                    x.Sent = x.Base;
                    s_setActive!(id, x.Base);
                }
            }
        }
    }

    // ---- where the players are ---------------------------------------------------------------

    private static void SetListenerDetour(IntPtr self, int slot, IntPtr location, IntPtr front, IntPtr up)
    {
        var original = s_setListener;
        if (original == null)
        {
            return; // only while the hook is being placed
        }
        if (s_nested || s_players < 2 || slot is not (0 or 1) || self == IntPtr.Zero || s_swapped || s_failed)
        {
            original(self, slot, location, front, up);
            return;
        }
        s_device = self;
        if (slot == 0)
        {
            s_drawing = s_drawn++ % s_players; // the game goes through the players in order, slot 0 then slot 1
        }
        if (s_drawing <= 0)
        {
            s_nested = true; // slot 2 is set from inside
            original(self, slot, location, front, up);
            s_nested = false;
            return;
        }
        if (s_drawing > 1)
        {
            return; // P3 and P4 have no ear of their own (not enough listeners): they hear what is near P1 and P2
        }

        var slots = (int*)(self + SlotId);
        var keep = stackalloc int[SpanInts];
        Copy(slots, keep);
        if (!s_haveEar2)
        {
            fixed (int* e = s_ear2)
            {
                Copy(slots, e);
            }
        }
        LoadEar2(slots);
        Prepare(slots);
        s_nested = true;
        original(self, slot, location, front, up); // sends P2's position to P2's listeners: the ids in the slots are theirs now
        s_nested = false;
        fixed (int* e = s_ear2)
        {
            Copy(slots, e);
        }
        Copy(keep, slots);
        if (slot == 1)
        {
            s_haveEar2 = true;
            s_ear2At = Environment.TickCount64;
        }
    }

    private static void Copy(int* from, int* to)
    {
        for (var i = 0; i < SpanInts; i++)
        {
            to[i] = from[i];
        }
    }

    // P2's positions into the slots, with P2's listener ids (from P1's current ids; -1 = slot without a listener)
    private static void LoadEar2(int* slots)
    {
        var id0 = slots[0];
        var id1 = slots[Stride / 4];
        var id2 = slots[2 * Stride / 4];
        fixed (int* e = s_ear2)
        {
            Copy(e, slots);
        }
        slots[0] = id0 < 0 ? id0 : id0 + IdShift;
        slots[Stride / 4] = id1 < 0 ? id1 : id1 + IdShift;
        slots[2 * Stride / 4] = id2 < 0 ? id2 : id2 + IdShift;
    }

    // The same settings the game gives its own listeners
    private static void Prepare(int* slots)
    {
        if (s_prepared)
        {
            return;
        }
        s_prepared = true;
        var ids = "";
        for (var i = 0; i < 3; i++)
        {
            var id = slots[i * Stride / 4];
            if (id is >= IdShift and < 8)
            {
                s_pipeline!((uint)id, 1, 0);
                s_spatialization!((uint)id, 1, IntPtr.Zero);
                ids += $" {id}";
            }
        }
        ModLog.Write($"SplitAudio: P2's listeners:{ids}");
    }

    // ---- which player hears a sound -----------------------------------------------------------

    private static int SetActiveDetour(uint source, uint mask)
    {
        var original = s_setActive;
        if (original == null)
        {
            return 1;
        }
        lock (s_lock)
        {
            if (!s_sources.TryGetValue(source, out var x))
            {
                s_sources[source] = x = new Source();
            }
            x.Base = s_swapped ? mask >> IdShift : mask;
            x.Sent = mask;
            x.Seen = Environment.TickCount64;
        }
        return original(source, mask);
    }

    private static void SourceTickDetour(IntPtr self, int deltaTimeBits, int arg)
    {
        var original = s_sourceTick;
        if (original == null)
        {
            return;
        }
        if (s_swapped || s_device == IntPtr.Zero || self == IntPtr.Zero || Environment.CurrentManagedThreadId != s_thread || !On)
        {
            original(self, deltaTimeBits, arg);
            return;
        }
        var near2 = NearP2(self);
        if (!near2)
        {
            original(self, deltaTimeBits, arg);
            return;
        }
        var slots = (int*)(s_device + SlotId);
        var keep = stackalloc int[SpanInts];
        Copy(slots, keep);
        LoadEar2(slots);
        s_swapped = true;
        try
        {
            original(self, deltaTimeBits, arg);
        }
        finally
        {
            s_swapped = false;
            Copy(keep, slots);
        }
    }

    private static bool NearP2(IntPtr self)
    {
        var id1 = *(uint*)(self + SourceId);
        var id2 = *(uint*)(self + SourceId + 4);
        if (id1 == 0 && id2 == 0)
        {
            return false;
        }
        var at = (float*)(self + SourceLocation);
        var d1 = DistanceSq(at, (float*)(s_device + SlotId + 4));
        float d2;
        fixed (int* e = s_ear2)
        {
            d2 = DistanceSq(at, (float*)(e + 1));
        }
        lock (s_lock)
        {
            var x = s_sources.GetValueOrDefault(id1) ?? s_sources.GetValueOrDefault(id2);
            if (x == null)
            {
                return false; // made before this script was running: stays with P1
            }
            // stays with the player who has it until the other one is clearly nearer, so it doesn't flip back and forth
            var near2 = x.NearP2 ? d2 < d1 * 1.2f : d2 < d1 * 0.8f;
            if (near2 != x.NearP2)
            {
                if (near2) { s_toP2++; } else { s_toP1++; }
            }
            Give(id1, near2);
            Give(id2, near2);
            return near2;
        }
    }

    private static void Give(uint id, bool toP2)
    {
        if (id == 0 || !s_sources.TryGetValue(id, out var x))
        {
            return;
        }
        x.NearP2 = toP2;
        x.Seen = Environment.TickCount64;
        var mask = toP2 ? (x.Base << IdShift) & 0xFF : x.Base;
        if (mask != x.Sent)
        {
            x.Sent = mask;
            s_setActive!(id, mask);
        }
    }

    private static float DistanceSq(float* a, float* b)
    {
        var x = a[0] - b[0];
        var y = a[1] - b[1];
        var z = a[2] - b[2];
        return x * x + y * y + z * z;
    }
}