using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.Rendering;

// HUD show / hide for every player (P1-P4), copied from whichever player's HUD the game actually called. Ported
// 2026-12-17 from the Arkham City mod's SplitScreenHudMirror (user: set the P4 HUD up to show and hide in tandem with P1,
// as City now does).
//
// The game shows and hides HUD pieces through "the player", mostly WorldInfo.Game.GetPC() (always P1): Kismet's HUD
// visibility actions, the extra HUD, LEVEL UP suppression. Sometimes it goes through the controller a script holds, such
// as a player's own conversation. Either way only one player's HUD changed and the others kept a HUD that should be
// hidden, or stayed blank.
// So no player is the fixed source: a call the game makes on ANY player's HUD is made on every other player's HUD too.
//  - Whole HUD: RGFxMovieHudExtendable.ManuallySetHudVisibility and SetSelectiveVisibilityModule.
//  - One piece: RHudExtension.show / Hide, copied to the same piece (class and extension name) on the other HUDs.
//    show() is hooked through SplitScreenBossBarSpan.ExtShow, which already redirects it.
//    Left alone here, because each player has their own content: gadgets, scanner (RHudExtensionInvestigate).
//    Health bars (2026-12-17) show and fade together through HealthVisible below; boss bars (2026-12-17) are mirrored
//    both ways by SplitScreenBossBarSpan.GameBossVisibility (it knows P2's joined copy).
//  - The health bar held on screen (ShowCharacterNameAndHoldOnscreen) and LEVEL UP suppression are copied. LEVEL UP is
//    re-applied once a second to bars that appear later, until the next map.
// The mod's own calls are not copied again. Nothing is copied during a cutscene: there, HUD movies were freed under the
// boss bar and touching them crashed the game.
// Option hud_mirror = true. Logged as "HudMirror:".
[Script]
public sealed class SplitScreenHudMirror : Script
{
    private static bool s_mirroring;
    private static int s_depth;
    private static int s_logs;
    private static readonly HashSet<string> s_missingLogged = new();

    private static void Log(string msg)
    {
        if (s_logs++ < ModLog.Cap(300))
        {
            ModLog.Write($"HudMirror: {msg}");
        }
    }

    internal static bool MirrorOn => Enabled;

    // ---- Health bars shown / hidden together (2026-12-17; user: remove the always-on health, "both mirror each other at
    // all times"). The game shows or fades each bar through RHudExtensionHealth.SetVisibilityPrivate (a player hit, full
    // health again, boss HUD start...). Each player's last request is kept, and every bar is set to "shown if ANY player's
    // bar is wanted", so a bar coming up on one pane brings it up on all, and they fade together once none wants it. (A
    // plain "last call wins" would make two bars fight every time both players' bars are updated in one frame.)
    // Called from SplitScreenHealthHud's redirect; returns what the calling bar should be set to.
    private static readonly bool[] s_healthWant = new bool[4];
    private static bool s_healthPushing;
    private static string s_healthWorld = "";

    internal static bool HealthVisible(RHudExtensionHealth self, bool visible)
    {
        if (s_healthPushing)
        {
            return visible;
        }
        try
        {
            var count = Math.Min(Game.GetEngine().GamePlayers.Count, 4);
            if (count < 2 || !Enabled || AnyCutscene() || !Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled)
            {
                return visible;
            }
            var world = CurrentWorld();
            if (world != s_healthWorld)
            {
                s_healthWorld = world;
                Array.Clear(s_healthWant);
            }
            var who = -1;
            for (var i = 0; i < count; i++)
            {
                if (self.RPC != null && Game.GetEngine().GamePlayers[i]?.Actor is { } a && a.Ptr == self.RPC.Ptr)
                {
                    who = i;
                }
            }
            if (who < 0)
            {
                return visible;
            }
            var before = false;
            for (var i = 0; i < count; i++)
            {
                before |= s_healthWant[i];
            }
            s_healthWant[who] = visible;
            var any = false;
            for (var i = 0; i < count; i++)
            {
                any |= s_healthWant[i];
            }
            if (any != before)
            {
                var done = "";
                for (var i = 0; i < count; i++)
                {
                    if (i == who || BarOf(i) is not { } bar)
                    {
                        continue;
                    }
                    s_healthPushing = true;
                    try
                    {
                        bar.SetVisibilityPrivate(any);
                        done += $" P{i + 1};";
                    }
                    catch (Exception e)
                    {
                        done += $" P{i + 1} failed {e.GetType().Name};";
                    }
                    finally
                    {
                        s_healthPushing = false;
                    }
                }
                Log($"health bars {(any ? "shown" : "hidden")} together (P{who + 1}'s bar {(visible ? "shown" : "hidden")} by the game) ->{done}");
            }
            return any;
        }
        catch (Exception e)
        {
            Log($"health bar mirror failed: {e.GetType().Name}: {e.Message}");
            return visible;
        }
    }

    private static bool Enabled
    {
        get
        {
            try
            {
                return !SplitScreen.Instance.Options.TryGetValue("hud_mirror", out var v) || Convert.ToBoolean(v);
            }
            catch
            {
                return true;
            }
        }
    }

    // hooks for a redirect another script owns (show() lives in SplitScreenBossBarSpan)
    internal static void Enter() => s_depth++;
    internal static void Exit() => s_depth--;

    private static bool IsBossBar(RHudExtension e) =>
        e is RHudExtensionBossHud || e is MHudExtensionBane || e is MHudExtensionDeathstroke || e is MHudExtensionFirefly;

    // pieces each player has their own of, or that another script looks after
    private static bool LeftAlone(RHudExtension piece) =>
        piece is RHudExtensionHealth || piece is RHudExtensionGadgets || piece is RHudExtensionInvestigate || IsBossBar(piece);

    private static bool Same(GameObject? a, GameObject? b)
    {
        if (a == null || b == null)
        {
            return false;
        }
        if (ReferenceEquals(a, b) || a.Ptr == b.Ptr)
        {
            return true;
        }
        return false;
    }

    private static RGFxMovieHudExtendable? HudOf(int player)
    {
        try
        {
            var hud = (Game.GetEngine().GamePlayers[player]?.Actor as RPlayerController)?.HudMovieNew;
            return hud != null && hud.IsValid && hud.bMovieIsOpen && hud.pMovie != 0 ? hud : null;
        }
        catch
        {
            return null;
        }
    }

    private static int OwnerOf(RGFxMovieHudExtendable? movie)
    {
        if (movie == null)
        {
            return -1;
        }
        var count = Game.GetEngine().GamePlayers.Count;
        for (var i = 0; i < count; i++)
        {
            if (Same(HudOf(i), movie))
            {
                return i;
            }
        }
        return -1;
    }

    private static bool AnyCutscene()
    {
        try
        {
            foreach (var lp in Game.GetEngine().GamePlayers)
            {
                if (lp?.Actor is PlayerController { bCinematicMode: true })
                {
                    return true;
                }
            }
        }
        catch
        {
            return true;
        }
        return false;
    }

    private static bool ShouldCopy() => !s_mirroring && s_depth == 1 && Game.GetEngine().GamePlayers.Count > 1 && Enabled
                                        && Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled;

    // Runs action on every other player's HUD with the mod's own calls marked.
    private static string ToOthers(int source, Func<int, RGFxMovieHudExtendable, string?> action)
    {
        var done = "";
        var count = Game.GetEngine().GamePlayers.Count;
        for (var i = 0; i < count; i++)
        {
            if (i == source)
            {
                continue;
            }
            var hud = HudOf(i);
            if (hud == null)
            {
                done += $" P{i + 1} no HUD;";
                continue;
            }
            s_mirroring = true;
            try
            {
                done += $" P{i + 1} {action(i, hud) ?? "ok"};";
            }
            catch (Exception e)
            {
                done += $" P{i + 1} failed {e.GetType().Name};";
            }
            finally
            {
                s_mirroring = false;
            }
        }
        return done.Trim();
    }

    [Redirect(typeof(RGFxMovieHudExtendable), nameof(RGFxMovieHudExtendable.ManuallySetHudVisibility))]
    private static void ManuallySetHudVisibilityRedirect(RGFxMovieHudExtendable self, bool bVisible)
    {
        s_depth++;
        try
        {
            self.ManuallySetHudVisibility(bVisible);
            if (!ShouldCopy() || AnyCutscene())
            {
                return;
            }
            var source = OwnerOf(self);
            if (source < 0)
            {
                return;
            }
            var done = ToOthers(source, (_, hud) =>
            {
                hud.ManuallySetHudVisibility(bVisible);
                return null;
            });
            Log($"P{source + 1}'s HUD set {(bVisible ? "visible" : "hidden")} by the game -> {done}");
        }
        catch (Exception e)
        {
            Log($"visibility copy failed: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            s_depth--;
        }
    }

    [Redirect(typeof(RGFxMovieHudExtendable), nameof(RGFxMovieHudExtendable.SetSelectiveVisibilityModule))]
    private static void SetSelectiveVisibilityModuleRedirect(RGFxMovieHudExtendable self, FString module_name)
    {
        // copied as text first: the argument points at the caller's temporary memory
        var name = module_name.ToString() ?? "";
        s_depth++;
        try
        {
            self.SetSelectiveVisibilityModule(module_name);
            if (!ShouldCopy() || AnyCutscene())
            {
                return;
            }
            var source = OwnerOf(self);
            if (source < 0)
            {
                return;
            }
            var done = ToOthers(source, (_, hud) =>
            {
                hud.SetSelectiveVisibilityModule(new FString(name));
                return null;
            });
            Log($"P{source + 1}'s HUD shows only '{name}' (game) -> {done}");
        }
        catch (Exception e)
        {
            Log($"selective visibility copy failed: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            s_depth--;
        }
    }

    [Redirect(typeof(RHudExtension), nameof(RHudExtension.Hide), AllowSubtypes = true)]
    private static void HideRedirect(RHudExtension self)
    {
        s_depth++;
        try
        {
            self.Hide();
            CopyPiece(self, false);
            if (IsBossBar(self))
            {
                SplitScreenBossBarSpan.GameBossVisibility(self, false, true);
            }
        }
        finally
        {
            s_depth--;
        }
    }

    // ---- health bar held on screen (boss HUD start etc.): copied so every bar comes up; each hides on its own timer
    [Redirect(typeof(RPlayerController), nameof(RPlayerController.ShowCharacterNameAndHoldOnscreen))]
    private static void ShowCharacterNameAndHoldOnscreenRedirect(RPlayerController self, float fHoldDuration)
    {
        s_depth++;
        try
        {
            self.ShowCharacterNameAndHoldOnscreen(fHoldDuration);
            if (!ShouldCopy() || AnyCutscene())
            {
                return;
            }
            var source = PlayerIndexOf(self);
            if (source < 0)
            {
                return;
            }
            var done = ToOthers(source, (i, _) =>
            {
                if (Game.GetEngine().GamePlayers[i]?.Actor is not RPlayerController pc)
                {
                    return "no controller";
                }
                pc.ShowCharacterNameAndHoldOnscreen(fHoldDuration);
                return null;
            });
            Log($"P{source + 1}'s health bar held on screen {fHoldDuration:0.#} s by the game -> {done}");
        }
        catch (Exception e)
        {
            Log($"health bar hold copy failed: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            s_depth--;
        }
    }

    // ---- LEVEL UP suppression
    private static bool? s_levelUpSuppressed;
    private static string s_levelUpWorld = "";
    private static long s_nextLevelUpCheck;

    private static string CurrentWorld()
    {
        try
        {
            return Game.GetGameInfo()?.GetPathName(null).ToString() ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static int PlayerIndexOf(RPlayerController pc)
    {
        var players = Game.GetEngine().GamePlayers;
        for (var i = 0; i < players.Count; i++)
        {
            if (Same(players[i]?.Actor, pc))
            {
                return i;
            }
        }
        return -1;
    }

    private static RHudExtensionHealth? BarOf(int player)
    {
        try
        {
            if (Game.GetEngine().GamePlayers[player]?.Actor is not RPlayerController pc || HudOf(player) is not { } hud)
            {
                return null;
            }
            var bars = hud.HealthBars;
            var side = pc.HudMovieSide;
            if (bars == null || side < 0 || side >= bars.Count)
            {
                return null;
            }
            var bar = bars[side];
            return bar != null && bar.IsValid ? bar : null;
        }
        catch
        {
            return null;
        }
    }

    private static int OwnerOfBar(RHudExtensionHealth bar)
    {
        var count = Game.GetEngine().GamePlayers.Count;
        for (var i = 0; i < count; i++)
        {
            if (Same(BarOf(i), bar))
            {
                return i;
            }
        }
        return -1;
    }

    [Redirect(typeof(RHudExtensionHealth), nameof(RHudExtensionHealth.SetLevelUpDisplaySuppressed))]
    private static void SetLevelUpDisplaySuppressedRedirect(RHudExtensionHealth self, bool suppressed)
    {
        s_depth++;
        try
        {
            self.SetLevelUpDisplaySuppressed(suppressed);
            if (!ShouldCopy() || AnyCutscene())
            {
                return;
            }
            var source = OwnerOfBar(self);
            if (source < 0)
            {
                return;
            }
            s_levelUpSuppressed = suppressed;
            s_levelUpWorld = CurrentWorld();
            var done = ToOthers(source, (i, _) =>
            {
                var bar = BarOf(i);
                if (bar == null)
                {
                    return "no health bar yet (applied when it appears)";
                }
                bar.SetLevelUpDisplaySuppressed(suppressed);
                return null;
            });
            Log($"P{source + 1}'s LEVEL UP {(suppressed ? "hidden" : "allowed")} by the game -> {done}");
        }
        catch (Exception e)
        {
            Log($"level up copy failed: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            s_depth--;
        }
    }

    public override void OnTick()
    {
        base.OnTick();
        var now = Environment.TickCount64;
        if (now < s_nextLevelUpCheck || s_levelUpSuppressed is not bool want)
        {
            return;
        }
        s_nextLevelUpCheck = now + 1000;
        try
        {
            if (CurrentWorld() != s_levelUpWorld)
            {
                s_levelUpSuppressed = null; // new map: the game sets it again if it wants to
                return;
            }
            if (!Enabled || AnyCutscene() || !Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled)
            {
                return;
            }
            var count = Game.GetEngine().GamePlayers.Count;
            for (var i = 0; i < count; i++)
            {
                var bar = BarOf(i);
                if (bar == null || bar.bLevelUpSuppressed == want)
                {
                    continue;
                }
                s_mirroring = true;
                try
                {
                    bar.SetLevelUpDisplaySuppressed(want);
                }
                finally
                {
                    s_mirroring = false;
                }
                Log($"P{i + 1}'s new health bar: LEVEL UP {(want ? "hidden" : "allowed")} like the game set it");
            }
        }
        catch (Exception e)
        {
            Log($"level up re-apply failed: {e.GetType().Name}: {e.Message}");
        }
    }

    internal static void CopyPiece(RHudExtension self, bool show)
    {
        try
        {
            if (!ShouldCopy() || LeftAlone(self))
            {
                return;
            }
            var kind = self.GetType();
            var name = self.ExtensionName.ToString() ?? "";
            if (AnyCutscene())
            {
                Log($"{kind.Name} '{name}' {(show ? "shown" : "hidden")} during a cutscene: not copied");
                return;
            }
            var source = OwnerOf(self.HostMovie);
            if (source < 0)
            {
                return;
            }
            var pieces = Game.FindObjects<RHudExtension>().Where(p => p != null && p.IsValid && p.GetType() == kind).ToList();
            var done = ToOthers(source, (i, hud) =>
            {
                var twin = pieces.FirstOrDefault(p => Same(p.HostMovie, hud) && (p.ExtensionName.ToString() ?? "") == name);
                if (twin == null)
                {
                    return s_missingLogged.Add($"{i}:{kind.Name}:{name}") ? $"has no {kind.Name}" : "missing";
                }
                if (show)
                {
                    twin.show();
                }
                else
                {
                    twin.Hide();
                }
                return null;
            });
            Log($"P{source + 1}'s {kind.Name} '{name}' {(show ? "shown" : "hidden")} by the game -> {done}");
        }
        catch (Exception e)
        {
            Log($"piece copy failed: {e.GetType().Name}: {e.Message}");
        }
    }
}
