using System.Collections;
using System.Numerics;
using System.Reflection;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.GFxUI;

namespace Etkramer.SplitScreen.Rendering;

// Arkham Origins port of the Arkham City per-player Scaleform HUD.
//
// The game only builds a HUD for P1, so P2's pane had no health bar / gadget wheel / prompts. The Arkham City mod fixes
// that by building a second RGFxMovieHudExtendable for P2 and filling it with the same HUD extensions (General, health,
// gadgets, targets), then moving it into P2's pane. Arkham City hard-codes the movie and module names; Origins' are not
// known, so this version COPIES them from P1's working HUD: same movie (HudMovieNew.MovieInfo), same extension names and
// paths. Everything uncertain is read through reflection and logged ("SplitHUD: ..."), and any failure just leaves the
// old text fallback (SplitScreenGadgetHud) in charge.
//
// 2026-12-12 (user: HUDs for P3 and P4 in multiplayer): every player after P1 (P2-P4) gets their own HUD this way, each
// with their own character's modules and fitted into their own pane. In multiplayer (3+ players) the HUD pieces are left
// where the game puts them (see SplitScreenHudMode); the co-op changes only ever touch P1 and P2.
//
// [options] p2_scaleform_hud = true   (false = never build the other players' HUD movies; the text health strip is used instead)
//           hud_viewport_p1  = true   (P1's HUD movie is fitted into P1's pane like P2's, top-aligned; false = the game's full-screen HUD)
[Script]
public sealed class SplitScreenHUD : Script
{
    // True while P2 owns a fully built Scaleform HUD (SplitScreenGadgetHud then skips its text health strip).
    internal static bool P2HudActive;

    // True once the HUD movies are top-aligned inside their panes (the gadget wheel script needs it to place the wheel).
    internal static bool TopAligned;
    private static readonly HashSet<IntPtr> s_aligned = new();

    // One per player slot (index 0 = P1 is unused: the game builds P1's HUD).
    private sealed class Slot
    {
        public RPlayerController? Pc;
        public int Attempts;
        public long NextAttempt;
        public RHudExtensionGadgets? GadgetExt;
        public string? IconName;
        public int IconCalls;
        public long NextIcon;
    }

    private const int MaxPlayers = 4;
    private static readonly Slot[] s_slots = { new(), new(), new(), new() };
    private static bool s_creating;
    private static readonly Dictionary<int, (int, int, int, int, long)> s_lastViewport = new();

    private static bool Opt(string key, bool def)
    {
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            if (opts != null && opts.TryGetValue(key, out var v))
            {
                return Convert.ToBoolean(v);
            }
        }
        catch
        {
            // default below
        }

        return def;
    }

    private static void Log(string msg) => ModLog.Write("SplitHUD: " + msg);

    // ---- reflection helpers ------------------------------------------------------------------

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

    private static List<object> Items(object? holder, string prop)
    {
        var list = new List<object>();
        try
        {
            if (Get(holder, prop) is IEnumerable e && e is not string)
            {
                foreach (var item in e)
                {
                    if (item != null)
                    {
                        list.Add(item);
                    }
                }
            }
        }
        catch
        {
            // empty
        }

        return list;
    }

    private static string Describe(object? ext) =>
        ext == null ? "none" : $"{ext.GetType().Name} name='{Get(ext, "ExtensionName")}' path='{Get(ext, "ExtensionPath")}'";

    // ---- finding the players -----------------------------------------------------------------

    private static RPlayerController? P1()
    {
        var engine = Game.GetEngine();
        return engine.GamePlayers.Count > 0 ? engine.GamePlayers[0]?.Actor as RPlayerController : null;
    }

    private static RPlayerController? P2() => Player(1);

    // Whether player i's (P2-P4) own HUD is up (used by the gadget strip's fallback health readout).
    private static readonly bool[] s_hudActive = new bool[4];
    public static bool HudActive(int i) => i >= 0 && i < 4 && s_hudActive[i];

    private static RPlayerController? Player(int i)
    {
        var engine = Game.GetEngine();
        return engine.GamePlayers.Count > i ? engine.GamePlayers[i]?.Actor as RPlayerController : null;
    }

    // Which player (0-3) a controller is, or -1.
    private static int IndexOf(RPlayerController pc)
    {
        var engine = Game.GetEngine();
        for (var i = 0; i < engine.GamePlayers.Count && i < MaxPlayers; i++)
        {
            if (engine.GamePlayers[i]?.Actor is RPlayerController c && c.Ptr == pc.Ptr)
            {
                return i;
            }
        }
        return -1;
    }

    private static string? Acronym(RGameRI? gri, int index)
    {
        if (gri == null)
        {
            return null;
        }

        try
        {
            return index switch
            {
                0 => (gri.PlayerCharacters_0.CharacterData?.CharacterAcronym)?.ToString(),
                1 => (gri.PlayerCharacters_1.CharacterData?.CharacterAcronym)?.ToString(),
                2 => (gri.PlayerCharacters_2.CharacterData?.CharacterAcronym)?.ToString(),
                3 => (gri.PlayerCharacters_3.CharacterData?.CharacterAcronym)?.ToString(),
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }

    // ---- building the other players' HUDs ----------------------------------------------------

    private static bool P1Ready(out RPlayerController p1, out RGFxMovieHudExtendable p1hud)
    {
        p1 = null!;
        p1hud = null!;
        var c1 = P1();
        var hud = c1?.HudMovieNew;
        if (c1 == null || hud == null || !hud.bCommonElementsInitialised)
        {
            return false;
        }

        p1 = c1;
        p1hud = hud;
        return true;
    }

    private static void TryBuildHud(RPlayerController c2, int player, string why)
    {
        if (player < 1 || player >= MaxPlayers)
        {
            return;
        }
        if (s_creating || !Opt("p2_scaleform_hud", true) || c2.HudMovieNew != null)
        {
            return;
        }

        if (!P1Ready(out var c1, out var p1hud))
        {
            return;
        }

        s_creating = true;
        try
        {
            var localPlayer = c2.Player as LocalPlayer;
            if (localPlayer == null || !c2.IsSplitscreenPlayer(out var splitIndex))
            {
                return;
            }

            var gri = c2.GetGRI();
            var mpIndex = c2.GetMultiplayerIndex();
            var p1Acronym = p1hud.CharacterAcronyms[0].ToString();
            var ownAcronym = Acronym(gri, mpIndex);
            if (string.IsNullOrWhiteSpace(ownAcronym))
            {
                ownAcronym = !string.IsNullOrWhiteSpace(p1Acronym) ? p1Acronym : Acronym(gri, 0);
            }

            Log($"building P{player + 1} HUD ({why}, {SplitScreenHudMode.Name(Game.GetEngine().GamePlayers.Count)}): P1 movie '{p1hud.MovieInfo?.Name}', P1 acronym '{p1Acronym}', P{player + 1} acronym '{ownAcronym}', split={splitIndex}, mpIndex={mpIndex}");

            var movieInfo = p1hud.MovieInfo;
            if (movieInfo == null)
            {
                Log("P1's HUD has no MovieInfo - cannot clone it");
                return;
            }

            var hud = new RGFxMovieHudExtendable(c2) { MovieInfo = movieInfo };
            hud.Start(false);
            hud.Init(localPlayer);
            hud.RPC = c2;
            hud.iSplitscreenIndex = splitIndex;
            hud.Advance(0.0f);
            hud.SetFocus(false, false);
            hud.SetViewportSplitscreenIndex(mpIndex);

            c2.HudMovieNew = hud;
            c2.HudMovieSide = 0;

            if (!string.IsNullOrWhiteSpace(ownAcronym))
            {
                hud.CharacterAcronyms[0] = ownAcronym;
            }

            BuildExtensions(c2, player, hud, p1hud, p1Acronym, ownAcronym);
            hud.bCommonElementsInitialised = true;
            Log($"P{player + 1} HUD built");
        }
        catch (Exception e)
        {
            Log($"building P{player + 1} HUD failed: {(e.InnerException ?? e).GetType().Name}: {(e.InnerException ?? e).Message}");
        }
        finally
        {
            s_creating = false;
        }
    }

    // Create the same HUD extensions P1 has, with P1's own extension names/paths.
    private static void BuildExtensions(RPlayerController c2, int player, RGFxMovieHudExtendable hud, RGFxMovieHudExtendable p1hud, string p1Acronym, string? ownAcronym)
    {
        var side = c2.HudMovieSide;

        var generalSrc = Get(p1hud, "GeneralMovie");
        var healthSrc = Items(p1hud, "HealthBars").FirstOrDefault();
        var gadgetSrc = Items(p1hud, "GadgetSelects").FirstOrDefault();
        var targetSrc = Items(p1hud, "HudTargets").FirstOrDefault();
        Log($"P1 extensions: general [{Describe(generalSrc)}] health [{Describe(healthSrc)}] gadgets [{Describe(gadgetSrc)}] targets [{Describe(targetSrc)}]");

        string Name(object? src, string fallback) => Get(src, "ExtensionName")?.ToString() is { Length: > 0 } n ? n : fallback;
        string Path(object? src, string fallback) => Get(src, "ExtensionPath")?.ToString() is { Length: > 0 } p ? p : fallback;

        // The game names its per-character modules after the character acronym (ModuleGadgetSelectBM / ModuleTargetsBM for
        // Batman; Robin's pack ships ModuleGadgetSelectRB / ModuleTargetsRB with his own gadget icons), so P2 asks for its own.
        string CharPath(object? src, string fallback)
        {
            var path = Path(src, fallback);
            if (!string.IsNullOrWhiteSpace(p1Acronym) && !string.IsNullOrWhiteSpace(ownAcronym) && path.EndsWith(p1Acronym, StringComparison.Ordinal))
            {
                var own = path.Substring(0, path.Length - p1Acronym.Length) + ownAcronym;
                Log($"P{player + 1} module '{path}' -> '{own}'");
                return own;
            }
            return path;
        }

        if (generalSrc != null)
        {
            var general = new RHudExtensionGeneral(c2);
            general.Init(c2, Name(generalSrc, "General"), Path(generalSrc, "StoryModeHUD.HUD"));
        }

        if (healthSrc != null)
        {
            var health = new RHudExtensionHealth(c2) { PlayerSideIndex = side };
            health.Init(c2, Name(healthSrc, "HealthBar"), Path(healthSrc, "ModuleHealthBar"));
        }

        if (gadgetSrc != null)
        {
            var gadgets = new RHudExtensionGadgets(c2) { PlayerSideIndex = side };
            gadgets.Init(c2, Name(gadgetSrc, "GadgetSelect"), CharPath(gadgetSrc, ""));
            // The wheel movie attaches each slot's icon from the library named by its GadgetIconName, which defaults to
            // "Icons_BM" (Batman's). Robin's movie holds his icons in "Icons_RB", so P2 has to be told which set to use.
            if (!string.IsNullOrWhiteSpace(ownAcronym) && ownAcronym != p1Acronym)
            {
                var slot = s_slots[player];
                slot.GadgetExt = gadgets;
                slot.IconName = "Icons_" + ownAcronym;
                slot.IconCalls = 0;
                slot.NextIcon = 0;
            }
        }

        if (targetSrc != null)
        {
            var targets = new RHudExtensionTargets(c2) { PlayerSideIndex = side };
            targets.Init(c2, Name(targetSrc, "Targets"), CharPath(targetSrc, ""));
        }
    }


    // Anchor the 16:9 HUD stage to the top-centre of its pane (default is vertically centred, which floats the compass
    // halfway down a tall pane). The enum value is looked up by name because BmSDK does not list its members.
    private static void AlignTop(GFxMoviePlayer movie, int player)
    {
        // Off by default: the Arkham City mod leaves the stage centred, and the game's own marker maths (grapple RB icon, targets)
        // assumes that. Top-aligning shifts the stage and makes those markers land vertically off.
        if (!Opt("hud_align_top", false))
        {
            return;
        }
        try
        {
            var type = typeof(GFxMoviePlayer.GFxAlign);
            var names = System.Enum.GetNames(type);
            Log($"GFxAlign values: {string.Join(", ", names)}");
            var pick = names.FirstOrDefault(n => n.EndsWith("TopCenter", StringComparison.OrdinalIgnoreCase));
            if (pick == null)
            {
                return;
            }
            movie.SetAlignment((GFxMoviePlayer.GFxAlign)System.Enum.Parse(type, pick));
            TopAligned = true;
            Log($"P{player + 1} HUD aligned {pick}");
        }
        catch (Exception e)
        {
            Log($"top alignment failed: {(e.InnerException ?? e).GetType().Name}: {(e.InnerException ?? e).Message}");
        }
    }

    // Call a GFx method whose arguments are all FStrings (or none), through reflection; null if it does not exist.
    private static object? CallStr(object? o, string method, params string[] args)
    {
        if (o == null)
        {
            return null;
        }
        foreach (var m in o.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            var ps = m.GetParameters();
            if (m.Name != method || ps.Length != args.Length || ps.Any(p => p.ParameterType.Name != "FString"))
            {
                continue;
            }
            var conv = new object?[args.Length];
            for (var i = 0; i < args.Length; i++)
            {
                conv[i] = Activator.CreateInstance(ps[i].ParameterType, args[i]);
            }
            return m.Invoke(o, conv);
        }
        return null;
    }

    // ---- hooks -------------------------------------------------------------------------------

    // After the game builds its own HUD, give P2-P4 one too if they have none.
    [Redirect(typeof(RPlayerController), nameof(RPlayerController.CreateBaseHud))]
    private static void CreateBaseHudRedirect(RPlayerController self)
    {
        self.CreateBaseHud();

        try
        {
            var i = IndexOf(self);
            if (i >= 1)
            {
                TryBuildHud(self, i, "CreateBaseHud");
            }
        }
        catch (Exception e)
        {
            Log($"CreateBaseHud hook failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // The game's own InitStandardHUD would build P2's extensions from the wrong state; ours already did.
    [Redirect(typeof(RPlayerController), nameof(RPlayerController.InitStandardHUD))]
    private static void InitStandardHUDRedirect(RPlayerController self)
    {
        try
        {
            if (IndexOf(self) >= 1 && self.HudMovieNew != null && self.HudMovieNew.bCommonElementsInitialised && Opt("p2_scaleform_hud", true))
            {
                return;
            }
        }
        catch
        {
            // fall through to the game's own
        }

        self.InitStandardHUD();
    }


    // P1's level-up / XP banner (above the compass) belongs to P1 alone: the game calls these on the HUD movie that earned the
    // XP. If a cloned HUD (P2-P4) is ever the target, swallow the call so nothing is shown in that pane. P1's HUD is untouched.
    private static bool IsP2Hud(RGFxMovieHudExtendable self)
    {
        try
        {
            for (var i = 1; i < MaxPlayers; i++)
            {
                if (Player(i)?.HudMovieNew is { } h && h.Ptr == self.Ptr)
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    [Redirect(typeof(RGFxMovieHudExtendable), nameof(RGFxMovieHudExtendable.LevelUp))]
    private static void LevelUpRedirect(RGFxMovieHudExtendable self, int a, int b, int c)
    {
        if (!IsP2Hud(self))
        {
            self.LevelUp(a, b, c);
        }
    }

    [Redirect(typeof(RGFxMovieHudExtendable), nameof(RGFxMovieHudExtendable.CashInXP))]
    private static void CashInXPRedirect(RGFxMovieHudExtendable self, int a, int b, int c)
    {
        if (!IsP2Hud(self))
        {
            self.CashInXP(a, b, c);
        }
    }

    [Redirect(typeof(RGFxMovieHudExtendable), nameof(RGFxMovieHudExtendable.CashInXPDone))]
    private static void CashInXPDoneRedirect(RGFxMovieHudExtendable self, int a, int b)
    {
        if (!IsP2Hud(self))
        {
            self.CashInXPDone(a, b);
        }
    }

    [Redirect(typeof(RGFxMovieHudExtendable), nameof(RGFxMovieHudExtendable.SummaryXPDone))]
    private static void SummaryXPDoneRedirect(RGFxMovieHudExtendable self)
    {
        if (!IsP2Hud(self))
        {
            self.SummaryXPDone();
        }
    }

    public override void OnTick()
    {
        try
        {
            Tick();
        }
        catch (Exception e)
        {
            Log($"tick failed: {e.GetType().Name}: {e.Message}");
        }

        base.OnTick();
    }

    private static void Tick()
    {
        var engine = Game.GetEngine();
        if (engine.GamePlayers.Count < 2)
        {
            P2HudActive = false;
            return;
        }

        var now = Environment.TickCount64;
        for (var i = 1; i < engine.GamePlayers.Count && i < MaxPlayers; i++)
        {
            TickPlayer(i, now);
        }
        for (var i = engine.GamePlayers.Count; i < MaxPlayers; i++)
        {
            if (s_slots[i].Pc != null)
            {
                Forget(i); // that player left
            }
        }
        // keep each HUD movie inside its own pane
        var vp = new Vector2();
        Game.GetGameViewportClient().GetViewportSize(out vp);
        var pushP1 = Opt("hud_viewport_p1", true);
        for (var i = 0; i < engine.GamePlayers.Count && i < MaxPlayers; i++)
        {
            if ((i == 0 && !pushP1) || engine.GamePlayers[i] is not { } player || player.Actor is not RPlayerController pc || pc.HudMovieNew == null)
            {
                continue;
            }

            var origin = player.Origin * vp;
            var size = player.Size * vp;
            var x = (int)Math.Round(origin.X);
            var y = (int)Math.Round(origin.Y);
            var w = (int)Math.Round(size.X);
            var h = (int)Math.Round(size.Y);

            if (!s_lastViewport.TryGetValue(i, out var last) || last.Item1 != x || last.Item2 != y || last.Item3 != w || last.Item4 != h || now - last.Item5 > 500)
            {
                pc.HudMovieNew.SetViewport(x, y, w, h);
                s_lastViewport[i] = (x, y, w, h, now);
                if (s_aligned.Add(pc.HudMovieNew.Ptr))
                {
                    AlignTop(pc.HudMovieNew, i);
                }
            }
        }

        // The cryptographic sequencer is its own movie: keep it inside the player's pane and hide Batman's in-world hologram
        // (same approach as the Arkham City mod, which draws it flat over the player's viewport).
        for (var i = 0; i < engine.GamePlayers.Count && i < MaxPlayers; i++)
        {
            if (engine.GamePlayers[i] is not { } lp || lp.Actor is not RPlayerController mpc || mpc.MinigameMovie == null)
            {
                continue;
            }

            var o = lp.Origin * vp;
            var z = lp.Size * vp;
            mpc.MinigameMovie.SetViewport((int)Math.Round(o.X), (int)Math.Round(o.Y), (int)Math.Round(z.X), (int)Math.Round(z.Y));
            var tuner = (mpc.Pawn as RPawnPlayer)?.ResonatorTuner;
            tuner?.ScreenHologram?.SetHidden(true);
            tuner?.ScreenHologramMesh?.SetHidden(true);
        }
    }

    private static void Forget(int i)
    {
        var slot = s_slots[i];
        slot.Pc = null;
        slot.Attempts = 0;
        slot.NextAttempt = 0;
        // the old wheel extension belonged to the previous level's HUD movie and is freed natively; calling it crashed the game
        slot.GadgetExt = null;
        slot.IconCalls = 0;
        slot.NextIcon = 0;
        s_lastViewport.Remove(i);
    }

    // Build player i's HUD if it has none, and tell its wheel which icon library to use.
    private static void TickPlayer(int i, long now)
    {
        var slot = s_slots[i];
        var pc = Player(i);
        if (pc == null)
        {
            s_hudActive[i] = false;
            if (i == 1)
            {
                P2HudActive = false;
            }
            return;
        }

        // new controller (level change / respawn / player joined): start over
        if (!ReferenceEquals(pc, slot.Pc))
        {
            Forget(i);
            slot.Pc = pc;
            s_aligned.Clear();
        }

        var hud = pc.HudMovieNew;
        var active = hud != null && hud.bCommonElementsInitialised;
        s_hudActive[i] = active;
        if (i == 1)
        {
            P2HudActive = active;
        }

        // fallback: the game never called CreateBaseHud for this player (or P1's HUD was not ready yet)
        if (hud == null && pc.Pawn != null && slot.Attempts < 6 && now >= slot.NextAttempt && Opt("p2_scaleform_hud", true))
        {
            slot.NextAttempt = now + 2000;
            slot.Attempts++;
            TryBuildHud(pc, i, $"tick attempt {slot.Attempts}");
        }

        // tell the wheel movie which icon library to use (repeated a few times in case the movie was not ready the first time)
        if (slot.GadgetExt != null && hud != null && active && Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled
            && slot.IconName != null && slot.IconCalls < 6 && now >= slot.NextIcon)
        {
            slot.NextIcon = now + 1500;
            slot.IconCalls++;
            try
            {
                if (slot.GadgetExt.IsValid)
                {
                    slot.GadgetExt.SetGadgetIconName(slot.IconName);
                    // also write the property directly on the wheel movie's root and GrandMaster clip, then read both back
                    var root = Get(slot.GadgetExt, "LocalRootCached");
                    var grand = CallStr(slot.GadgetExt, "GetGrandMaster");
                    CallStr(root, "SetString", "GadgetIconName", slot.IconName);
                    CallStr(grand, "SetString", "GadgetIconName", slot.IconName);
                    // slots only pick up the new icon library when they are rebuilt, so make the game resend the gadget list
                    try
                    {
                        pc.GadgetsUpdated();
                    }
                    catch (Exception e2)
                    {
                        Log($"P{i + 1} GadgetsUpdated failed: {(e2.InnerException ?? e2).GetType().Name}: {(e2.InnerException ?? e2).Message}");
                    }
                    Log($"P{i + 1} wheel icon set '{slot.IconName}' (call {slot.IconCalls}); readback root='{CallStr(root, "GetString", "GadgetIconName")}' grandMaster='{CallStr(grand, "GetString", "GadgetIconName")}'");
                }
            }
            catch (Exception e)
            {
                Log($"P{i + 1} wheel icon set failed: {(e.InnerException ?? e).GetType().Name}: {(e.InnerException ?? e).Message}");
            }
        }
    }

    // Draw the sequencer as a flat overlay instead of onto the in-world hologram texture, which has the wrong size in a pane.
    [Redirect(typeof(RGFxMovieResonatorMinigame), nameof(RGFxMovieResonatorMinigame.Init))]
    private static void ResonatorMinigameInitRedirect(RGFxMovieResonatorMinigame self, LocalPlayer locPlay)
    {
        self.bWorldRendered = false;
        self.RenderTexture = null!;
        self.Init(locPlay);
    }
}
