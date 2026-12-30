using System.Collections.Generic;
using System.Linq;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// 2026-12-26 (user): no forced films in the main story, and nothing a film was covering for may be lost or cut short.
//
// The game does this itself for one film, Ep6_0770 after the rooftop Bane fight: it starts locked, the next part of the hotel
// loads, and when that part reports "level loaded" the level sends the film its "Enable Skip" input (2). The same is done here
// for the other locked story films. Each starts locked as always; Enable Skip is sent when everything on its list is done:
//   - at least 3 s played (teleport, 0.1 s fades and health changes that start together with the film)
//   - no level still streaming in and no other loading
//   - the map change its end will trigger is prepared AND ready (found by following the film's own "Finished" links)
//   - the character switch running behind it is done (EP7_0170: Batman; Ep6_0870_P2: Joker)
//   - all of that true for a full second
// If something never gets ready, the film simply plays to its end as it does without the mod.
// Left alone: loading screens, Batwing travel clips (they cover loads), DLC, Ep6_0770 (see above), in-engine scenes.
// [options] skip_forced_films = true
[Script]
public sealed class SplitScreenFilmSkip : Script
{
    private const int EnableSkipInput = 2;
    private const int ChangeMapInput = 1;
    private const long MinimumMs = 3000;
    private const long SettledMs = 1000;

    // Film -> the character that must be in place before it may be skipped ("" = no switch happens behind it)
    private static readonly Dictionary<string, string> s_films = new(StringComparer.OrdinalIgnoreCase)
    {
        ["EP1_0370"] = "",              // Croc beaten -> Batwing clip -> map change to the Batcave
        ["EP1_0380"] = "",              // -> map change to the tower
        ["Ep2_0270_P1"] = "",           // weapons deal
        ["EP2_0990"] = "",              // spying on Penguin
        ["Ep6_0870_P2"] = "Joker",      // -> map change to the Joker level
        ["Ep7_0100"] = "",              // end of the Joker level -> EP7_0170, whose preload starts together with this one
        ["EP7_0170"] = "Batman",        // -> waits for the switch to Batman -> map change to the Batcave
        ["Ep7_1040_Ep7_1040_Alt"] = "", // bridge, Firefly intro
        ["Ep7_1100"] = "",              // after Firefly -> map change to the open world
        ["Ep8_0180"] = "",              // -> map change to Blackgate
        ["EP8_0335"] = "",              // Bane inside Blackgate; the next part of the prison loads behind it
        ["Ep8_0709_Ep8_0710"] = "",     // Joker knocked out -> map change to the credits
        ["Ep8_0810"] = "",              // scene in the credits
    };

    private static RSeqAct_FullScreenPlayer? s_film;
    private static string s_name = "";
    private static string s_waitingFor = "";
    private static bool s_needsMap;
    private static bool s_unlocked;
    private static long s_start;
    private static long s_readySince;

    private static string Since() => $"{(Environment.TickCount64 - s_start) / 1000.0:0.0} s";

    private static bool On()
    {
        try
        {
            return !SplitScreen.Instance.Options.TryGetValue("skip_forced_films", out var v) || Convert.ToBoolean(v);
        }
        catch
        {
            return true;
        }
    }

    [Redirect(typeof(RSeqAct_FullScreenPlayer), nameof(RSeqAct_FullScreenPlayer.InputPlay))]
    private static void InputPlayRedirect(RSeqAct_FullScreenPlayer self)
    {
        self.InputPlay();
        try
        {
            var name = self.TheMovieName.ToString() ?? "";
            if (!self.bPlaying || self.bSkippable || !s_films.ContainsKey(name) || !On())
            {
                return;
            }
            s_film = self;
            s_name = name;
            s_start = Environment.TickCount64;
            s_readySince = 0;
            s_unlocked = false;
            s_waitingFor = "";
            s_needsMap = LeadsToMapChange(self, 4);
            ModLog.Write($"FilmSkip: {name} started, locked{(s_needsMap ? ", leads to a map change" : "")}");
        }
        catch (Exception e)
        {
            s_film = null;
            ModLog.Write($"FilmSkip: {e.GetType().Name}: {e.Message}");
        }
    }

    // Does the end of this film lead to a "Change Map"? Output 0 = Finished.
    private static bool LeadsToMapChange(SequenceOp op, int depth)
    {
        if (depth == 0 || op.OutputLinks.Count == 0)
        {
            return false;
        }
        foreach (var link in op.OutputLinks[0].Links)
        {
            if (link.LinkedOp is not { } next)
            {
                continue;
            }
            if (next is RSeqAct_ModifyStreaming)
            {
                if (link.InputLinkIdx == ChangeMapInput)
                {
                    return true;
                }
                continue;
            }
            // A film that is only preloaded (input 4) comes later
            if (next is RSeqAct_FullScreenPlayer && link.InputLinkIdx != 0)
            {
                continue;
            }
            if (LeadsToMapChange(next, depth - 1))
            {
                return true;
            }
        }
        return false;
    }

    // What the film is still covering for, or "" when nothing is left
    private static string WaitingFor(RSeqAct_FullScreenPlayer film)
    {
        if (Environment.TickCount64 - s_start < MinimumMs)
        {
            return "its first seconds";
        }
        var world = Game.GetWorldInfo();
        if (world == null)
        {
            return "the world";
        }
        if (s_needsMap && !world.IsPreparingMapChange())
        {
            return "the map change to be prepared";
        }
        if (world.IsPreparingMapChange() && !world.IsMapChangeReady())
        {
            return "the next map to load";
        }
        if ((world.GRI as RGameRI)?.IsAsyncLoading() ?? false)
        {
            return "loading";
        }
        foreach (var level in world.StreamingLevels)
        {
            if (level != null && level.bShouldBeLoaded && (level.LoadedLevel == null || (level.bShouldBeVisible && !level.bIsVisible)))
            {
                return $"level {level.PackageName}";
            }
        }
        // "Wait for all inputs" node after the film (EP7_0170): input 1 is the film, input 2 the character switch
        foreach (var link in film.OutputLinks[0].Links)
        {
            if (link.LinkedOp is RSeqAct_WaitForAllInputs wait && (wait.InputsActivated.Count <= 2 || !wait.InputsActivated[2]))
            {
                return "the character switch to report done";
            }
        }
        var character = s_films[s_name];
        if (character != "")
        {
            var pawn = Game.GetEngine().GamePlayers[0]?.Actor?.Pawn as RPawnPlayer;
            if (pawn == null || !pawn.CharacterName.ToString().Contains(character, StringComparison.OrdinalIgnoreCase))
            {
                return $"the switch to {character}";
            }
        }
        return "";
    }

    public override void OnTick()
    {
        base.OnTick();
        if (s_film is not { } film)
        {
            return;
        }
        try
        {
            if (!film.IsValid || !film.bPlaying)
            {
                var skipped = film.IsValid && film.WasSkipped();
                ModLog.Write($"FilmSkip: {s_name} {(skipped ? "skipped" : "ended")} at {Since()}{(s_unlocked ? "" : $", never unlocked, waiting for {s_waitingFor}")}");
                s_film = null;
                return;
            }
            if (s_unlocked)
            {
                return;
            }
            var waiting = WaitingFor(film);
            if (waiting != s_waitingFor)
            {
                ModLog.Write($"FilmSkip: {s_name} at {Since()}: {(waiting == "" ? "everything is ready" : $"waiting for {waiting}")}");
                s_waitingFor = waiting;
            }
            if (waiting != "")
            {
                s_readySince = 0;
                return;
            }
            var now = Environment.TickCount64;
            if (s_readySince == 0)
            {
                s_readySince = now;
            }
            if (now - s_readySince >= SettledMs)
            {
                s_unlocked = true;
                film.ForceActivateInput(EnableSkipInput);
                ModLog.Write($"FilmSkip: {s_name} can be skipped from {Since()}");
            }
        }
        catch (Exception e)
        {
            ModLog.Write($"FilmSkip: left locked: {e.GetType().Name}: {e.Message}");
            s_film = null;
        }
    }
}
