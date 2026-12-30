using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;

namespace Etkramer.SplitScreen.Characters;

// The gadget wheel draws every slot from one icon library, the character's own (Icons_RB, Icons_DK...; see
// SplitScreenHUD), so Batman's gadgets on another character's wheel (SplitScreenStoryGadgets) came out as "?". The wheel movie
// carries all the libraries: right after the game rebuilds a wheel, each slot that ended up on the "?" frame (frame 1) gets
// its picture from Batman's library instead.
//
// Ported from the City mod. GFxObject.AttachMovie crashes the game (seen in City, inside the native call), so the wheel's own script does the work:
// the whole wheel is rebuilt with Batman's library, the slots that needed it are renamed for a moment so that the second
// rebuild with the character's own library can't find them, and then get their names back. If renaming doesn't work, the
// second rebuild simply leaves the "?" as before.
[Script]
public sealed class SplitScreenGadgetIcons : Script
{
    private const string Library = "Icons_BM";
    private static bool s_busy;
    private static readonly HashSet<string> s_said = new();

    private static void Say(string msg)
    {
        if (s_said.Count < 60 && s_said.Add(msg))
        {
            ModLog.Write($"GadgetIcons: {msg}");
        }
    }

    [Redirect(typeof(RHudExtensionGadgets), nameof(RHudExtensionGadgets.Refresh))]
    public static void Refresh(RHudExtensionGadgets self)
    {
        self.Refresh();
        Fix(self, false);
    }

    [Redirect(typeof(RHudExtensionGadgets), nameof(RHudExtensionGadgets.RefreshPC))]
    public static void RefreshPC(RHudExtensionGadgets self)
    {
        self.RefreshPC();
        Fix(self, true);
    }

    private static void Rebuild(RHudExtensionGadgets ext, bool keyboard)
    {
        if (keyboard)
        {
            ext.RefreshPC();
        }
        else
        {
            ext.Refresh();
        }
    }

    private static void Fix(RHudExtensionGadgets ext, bool keyboard)
    {
        if (s_busy)
        {
            return;
        }

        s_busy = true;
        try
        {
            Sheets(ext, keyboard);
            if (ext.RPC?.Pawn is not RPawnPlayer pawn || pawn is RPawnPlayerBm || pawn.InvManager is not RInventoryManager inv
                || ext.HostMovie is not { } movie)
            {
                return;
            }

            var master = $"{ext.LocalRootStringPath}.GrandMaster";
            var own = movie.GetVariableString(GameText.Of($"{master}.GadgetIconName")).TakeText();
            if (string.IsNullOrEmpty(own) || own == Library)
            {
                return;
            }

            // the slots showing "?"
            var slots = new List<(string Set, string Clip, string Name)>();
            var names = keyboard ? inv.PCSelectableGadgets : inv.BM2SelectableGadgets;
            for (var i = 0; i < names.Count && i < 16; i++)
            {
                var name = names[i].ToString();
                var set = $"{master}.SetMaster." + (keyboard ? "GadgetSetPC" : $"GadgetSet{(i / 8) + 1}");
                var clip = $"Gadget_{(keyboard ? i : i % 8) + 1}";
                if (name != "None" && inv.GetGadgetByName(names[i], false) != null && movie.GetVariableNumber(GameText.Of($"{set}.{clip}.Gadget.IconMovie._currentframe")) == 1f)
                {
                    slots.Add((set, clip, name));
                }
            }
            if (slots.Count == 0)
            {
                return;
            }

            var renamed = new List<(string Set, string Clip, string Name)>();
            try
            {
                ext.SetGadgetIconName(Library);
                Rebuild(ext, keyboard);
                foreach (var s in slots)
                {
                    if (movie.GetVariableNumber(GameText.Of($"{s.Set}.{s.Clip}.Gadget.IconMovie._currentframe")) > 1f)
                    {
                        movie.SetVariableString(GameText.Of($"{s.Set}.{s.Clip}._name"), s.Clip + "_kept");
                        renamed.Add(s);
                    }
                }
            }
            finally
            {
                ext.SetGadgetIconName(own);
                Rebuild(ext, keyboard);
                foreach (var s in renamed)
                {
                    movie.SetVariableString(GameText.Of($"{s.Set}.{s.Clip}_kept._name"), s.Clip);
                }
            }

            Sheets(ext, keyboard);
            foreach (var s in slots)
            {
                Say($"{pawn.GetType().Name}: {s.Name} ({s.Clip}{(keyboard ? ", keyboard" : "")}) is on icon frame "
                    + $"{movie.GetVariableNumber(GameText.Of($"{s.Set}.{s.Clip}.Gadget.IconMovie._currentframe"))} (1 = still \"?\")");
            }
        }
        catch (Exception e)
        {
            Say($"failed: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            s_busy = false;
        }
    }

    // ---- pictures missing from a character's own wheel movie ----------------------------------------------------------------
    // 2026-12-24: Robin's wheel movie (ModuleGadgetSelectRB) has its own short Icons_BM whose pictures were left out of his
    // package, so Batman's gadgets are blank tiles there; Batman's movie in turn lacks Robin's pictures. Batman's are parts of one
    // sheet, so the sheet is loaded into the blank icon and masked to the part. setMask needs a clip, which cannot be passed from
    // here: a MovieClipLoader calls its listeners' onLoadInit with the loaded clip, so the sheet listens with setMask as its
    // onLoadInit while the mask (any opaque picture) loads.
    private const int BlankSetFrames = 26; // Icons_BM has 248 frames in the other wheel movies
    private const string Sheet = "img://ModuleGadgetSelectBM.Image_I2B", MaskPicture = "img://ModuleGadgetSelectBM.Image_I14F"; // 512x512, 32x32

    // left and top of the 64x64 picture on the sheet
    private static readonly Dictionary<string, (int X, int Y)> OnSheet = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MGlueGrenadeBm"] = (66, 130),
        ["MWeaponDisruptorBm"] = (198, 130),
        ["MDualClaw"] = (446, 0),
    };

    private static readonly List<(BmSDK.GFxUI.GFxMoviePlayer Movie, string Clip, long At)> s_show = new();

    public override void OnTick()
    {
        base.OnTick();
        for (var i = s_show.Count - 1; i >= 0; i--)
        {
            var (movie, clip, at) = s_show[i];
            if (Environment.TickCount64 < at)
            {
                continue;
            }
            s_show.RemoveAt(i);
            if (movie.IsValid && World.SplitScreenWorldGate.Settled)
            {
                movie.SetVariableBool(GameText.Of($"{clip}._visible"), true); // hidden until the mask is on
            }
        }
    }

    private static TArray<BmSDK.GFxUI.GFxMoviePlayer.FASValue> Args(params object[] values)
    {
        var args = new TArray<BmSDK.GFxUI.GFxMoviePlayer.FASValue>(values.Length);
        foreach (var v in values)
        {
            args.Add(v is string s
                ? new BmSDK.GFxUI.GFxMoviePlayer.FASValue { Type = BmSDK.GFxUI.GFxMoviePlayer.ASType.AS_String, S = new FString(s) }
                : new BmSDK.GFxUI.GFxMoviePlayer.FASValue { Type = BmSDK.GFxUI.GFxMoviePlayer.ASType.AS_Number, N = Convert.ToSingle(v) });
        }
        return args;
    }

    private static void Sheets(RHudExtensionGadgets ext, bool keyboard)
    {
        if (ext.RPC?.Pawn is not RPawnPlayer pawn || pawn is RPawnPlayerBm || pawn.InvManager is not RInventoryManager inv || ext.HostMovie is not { } movie)
        {
            return;
        }
        var names = keyboard ? inv.PCSelectableGadgets : inv.BM2SelectableGadgets;
        for (var i = 0; i < names.Count && i < 16; i++)
        {
            if (!OnSheet.TryGetValue(names[i].ToString(), out var part))
            {
                continue;
            }
            var icon = $"{ext.LocalRootStringPath}.GrandMaster.SetMaster." + (keyboard ? $"GadgetSetPC.Gadget_{i + 1}" : $"GadgetSet{(i / 8) + 1}.Gadget_{(i % 8) + 1}")
                + ".Gadget.IconMovie";
            var clip = $"{icon}.Sheet";
            if (movie.GetVariableNumber(GameText.Of($"{icon}._totalframes")) != BlankSetFrames || movie.GetVariableNumber(GameText.Of($"{clip}._xscale")) > 0f)
            {
                continue; // has its picture
            }

            movie.Invoke(GameText.Of($"{icon}.createEmptyMovieClip"), Args("Sheet", 77));
            movie.SetVariableBool(GameText.Of($"{clip}._visible"), false);
            movie.SetVariableNumber(GameText.Of($"{clip}._xscale"), 50f);
            movie.SetVariableNumber(GameText.Of($"{clip}._yscale"), 50f);
            movie.Invoke(GameText.Of($"{clip}.createEmptyMovieClip"), Args("Picture", 1));
            movie.Invoke(GameText.Of($"{clip}.createEmptyMovieClip"), Args("Mask", 2));
            movie.Invoke(GameText.Of($"{clip}.Picture.createEmptyMovieClip"), Args("Image", 1)); // loading into Picture itself would wipe its onLoadInit
            movie.SetVariableNumber(GameText.Of($"{clip}.Picture._x"), -part.X);
            movie.SetVariableNumber(GameText.Of($"{clip}.Picture._y"), -part.Y);
            movie.SetVariableNumber(GameText.Of($"{clip}.Mask._xscale"), 200f);
            movie.SetVariableNumber(GameText.Of($"{clip}.Mask._yscale"), 200f);

            var type = BmSDK.GFxUI.GFxObject.StaticClass();
            var picture = movie.GetVariableObject(GameText.Of($"{clip}.Picture"), type);
            var loader = movie.CreateObject("MovieClipLoader", type);
            var listeners = movie.CreateArray();
            if (picture == null || loader == null || listeners == null)
            {
                Say($"{names[i]}: no sheet picture (clip {picture != null}, loader {loader != null}, list {listeners != null})");
                return;
            }
            picture.SetObject(GameText.Of("onLoadInit"), picture.GetObject(GameText.Of("setMask"), type));
            listeners.SetElementObject(0, picture);
            loader.SetObject(GameText.Of("_listeners"), listeners);
            movie.SetVariableObject(GameText.Of($"{clip}.Loader"), loader); // kept alive with the clip
            movie.Invoke(GameText.Of($"{clip}.Picture.Image.loadMovie"), Args(Sheet));
            loader.Invoke(GameText.Of("loadClip"), Args(MaskPicture, $"{clip}.Mask"));
            s_show.Add((movie, clip, Environment.TickCount64 + 500));
            Say($"{pawn.GetType().Name}: {names[i]} takes its picture from Batman's sheet");
        }
    }
}
