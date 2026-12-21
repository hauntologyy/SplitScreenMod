// DEV-ONLY (2026-12-12): finds the "LEVEL UP" prompt. It is shown on both players' panes from load, near the top
// centre, by the main HUD movie (RGFxMovieHUD.ShowLevelUp), not the health bar module. Three times after a map loads
// (and after every ShowLevelUp call) each player's RGFxMovieHUD is searched under _root and the module holders for
// likely clip names; every path that exists is logged with visibility, place, size and text ("LevelUpProbe: ...").
// Leave out of releases.
using System;
using System.Collections.Generic;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.GFxUI;

namespace Etkramer.SplitScreen;

[Script]
public class LevelUpProbe : Script
{
    private static readonly string[] Prefixes =
    {
        "_root", "_root.HudBits", "_root.StoryModeHUD", "_root.StoryModeHUD.HUD", "_root.ModuleHealthBar", "_root.JammerTowerHUD",
        "_root.HUD", "_root.Hud", "_root.Main", "_root.Content", "_root.Root", "_root.HudBits.HUD", "_root.ModuleTargetsBM",
    };

    private static readonly string[] Names =
    {
        "LevelUp", "LevelUP", "levelUp", "Levelup", "LevelUpMC", "LevelUp_MC", "LevelUpMaster", "LevelUpHolder", "LevelUpPrompt",
        "LevelUpText", "LevelUpTrigger", "LevelUpReminder", "LevelUpIndicator", "LevelUpIcon", "LevelUpBanner", "LevelUpAnim",
        "LevelUpButton", "LevelUpNotify", "LevelUpNotification", "LevelUpHUD", "LevelUpHud", "ModuleLevelUp", "UpgradeAvailable",
        "Upgrade", "Upgrades", "UpgradePrompt", "UpgradeReminder", "WayneTech", "Prompt", "Prompts", "ButtonPrompt",
        "ButtonPrompts", "Trigger", "Reminder", "Notify", "Notification", "XP", "XPBar", "Level", "Title", "Label", "Icon",
        "HudBits", "StoryModeHUD", "ModuleHealthBar", "ModuleGadgetSelectBM", "ModuleTargetsBM", "JammerTowerHUD", "AlertHud",
    };

    private static int s_logs;
    private static int s_runsLeft;
    private static long s_next;
    private static string? s_map;

    [Redirect(typeof(RGFxMovieHUD), nameof(RGFxMovieHUD.ShowLevelUp))]
    private static void ShowLevelUpRedirect(RGFxMovieHUD self, bool show)
    {
        self.ShowLevelUp(show);
        Write($"ShowLevelUp({show}) on {self.Name}");
        s_runsLeft = Math.Max(s_runsLeft, 1);
        s_next = Math.Min(s_next, Environment.TickCount64 + 500);
    }

    [Redirect(typeof(RGFxMovieHUD), nameof(RGFxMovieHUD.ShowLevelUpTrigger))]
    private static void ShowLevelUpTriggerRedirect(RGFxMovieHUD self, bool show)
    {
        self.ShowLevelUpTrigger(show);
        Write($"ShowLevelUpTrigger({show}) on {self.Name}");
    }

    private static void Write(string s)
    {
        if (s_logs++ < 300)
        {
            ModLog.Write("LevelUpProbe: " + s);
        }
    }

    public override void OnTick()
    {
        try
        {
            if (Game.GetGameInfo().IsFrontend())
            {
                return;
            }
            var map = Game.GetWorldInfo()?.GetMapName(true).ToString();
            var now = Environment.TickCount64;
            if (map != s_map)
            {
                s_map = map;
                s_runsLeft = 3;
                s_next = now + 4000;
            }
            if (s_runsLeft <= 0 || now < s_next)
            {
                return;
            }
            s_runsLeft--;
            s_next = now + 4000;
            Probe();
        }
        catch (Exception e)
        {
            Write($"failed: {e.GetType().Name}: {e.Message}");
            s_runsLeft = 0;
        }
    }

    private static void Probe()
    {
        var i = 0;
        foreach (var hud in Game.FindObjects<GFxMoviePlayer>())
        {
            if (hud == null || !hud.IsValid || hud.GetType().Name.Contains("Default") || hud.Name.ToString().StartsWith("Default__"))
            {
                continue;
            }
            i++;
            var found = 0;
            var seen = new HashSet<string>();
            // 2026-12-12: "_root.X" paths found nothing; the extensions' own root paths (LocalRootStringPath) show the
            // format, so their parents and grandparents are searched too.
            var prefixes = new List<string>(Prefixes);
            foreach (var ext in Game.FindObjects<RHudExtension>())
            {
                try
                {
                    if (ext == null || !ext.IsValid || ext.HostMovie == null || ext.HostMovie.Ptr != hud.Ptr)
                    {
                        continue;
                    }
                    var p = ext.LocalRootStringPath.ToString();
                    Write($"movie #{i}: extension {ext.GetType().Name} '{ext.ExtensionName}' root path \"{p}\"");
                    for (var cut = p; cut.Contains('.'); )
                    {
                        cut = cut[..cut.LastIndexOf('.')];
                        if (!prefixes.Contains(cut))
                        {
                            prefixes.Insert(0, cut);
                        }
                    }
                    if (!prefixes.Contains(p))
                    {
                        prefixes.Insert(0, p);
                    }
                }
                catch
                {
                }
            }
            foreach (var pre in prefixes)
            {
                foreach (var n in Names)
                {
                    var path = $"{pre}.{n}";
                    if (!seen.Add(path))
                    {
                        continue;
                    }
                    GFxObject? o;
                    try
                    {
                        o = hud.GetVariableObject(new FString(path), null);
                    }
                    catch
                    {
                        o = null;
                    }
                    if (o == null)
                    {
                        continue;
                    }
                    found++;
                    Write($"movie #{i} {hud.GetType().Name} {hud.Name}: {path} visible {B(o, "_visible")} alpha {F(o, "_alpha")} at {F(o, "_x")},{F(o, "_y")}"
                        + $" size {F(o, "_width")}x{F(o, "_height")} scale {F(o, "_xscale")}, {Text(o)}");
                }
            }
            Write($"movie #{i} {hud.GetType().Name} {hud.Name}: {found} paths found");
            if (s_listMovie == 0 && prefixes.Exists(p => p.StartsWith("_root.GrandMaster")))
            {
                s_listMovie = i;
            }
            if (i == s_listMovie)
            {
                foreach (var pre in prefixes)
                {
                    if (pre.StartsWith("_root.GrandMaster"))
                    {
                        ListChildren(hud, pre, i);
                    }
                }
            }
        }
        if (i == 0)
        {
            Write("no Flash movie found");
        }
    }

    // Children of a clip, by asking Flash for the clip at each depth (getInstanceAtDepth). Authored clips sit at depths
    // from -16383 up, created ones from 0. What comes back (type and text) is logged once per clip path.
    private static int s_listMovie;
    private static readonly HashSet<string> s_listed = new();

    private static void ListChildren(GFxMoviePlayer hud, string path, int i)
    {
        if (!s_listed.Add(path))
        {
            return;
        }
        GFxObject? clip;
        try
        {
            clip = hud.GetVariableObject(new FString(path), null);
        }
        catch
        {
            clip = null;
        }
        if (clip == null)
        {
            Write($"list {path}: not found");
            return;
        }
        var got = new List<string>();
        var types = new Dictionary<string, int>();
        foreach (var (from, to) in new[] { (-16384, -16000), (-100, 300) })
        {
            for (var depth = from; depth < to; depth++)
            {
                try
                {
                    var args = new TArray<GFxMoviePlayer.FASValue>(1);
                    args.Add(new GFxMoviePlayer.FASValue { Type = GFxMoviePlayer.ASType.AS_Number, N = depth });
                    var r = clip.Invoke(new FString("getInstanceAtDepth"), args);
                    var ty = r.Type.ToString();
                    types[ty] = types.TryGetValue(ty, out var c) ? c + 1 : 1;
                    if (r.Type != GFxMoviePlayer.ASType.AS_Undefined && r.Type != GFxMoviePlayer.ASType.AS_Null)
                    {
                        got.Add($"{depth}:{ty}:{r.S}{(r.Type == GFxMoviePlayer.ASType.AS_Number ? r.N.ToString() : "")}");
                    }
                }
                catch (Exception e)
                {
                    Write($"list {path}: getInstanceAtDepth failed ({e.GetType().Name}: {e.Message})");
                    return;
                }
            }
        }
        Write($"list movie #{i} {path}: {got.Count} children [{string.Join(", ", got)}] (result types: {string.Join(", ", types)})");
    }

    private static string B(GFxObject o, string p)
    {
        try { return o.GetBool(new FString(p)).ToString(); } catch { return "?"; }
    }

    private static string F(GFxObject o, string p)
    {
        try { return o.GetFloat(new FString(p)).ToString("0.#"); } catch { return "?"; }
    }

    private static string Text(GFxObject g)
    {
        foreach (var path in new[] { "", "Title.Label", "Label", "Text", "Title", "txt" })
        {
            try
            {
                var o = g;
                foreach (var n in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
                {
                    o = o?.GetObject(new FString(n), null);
                }
                if (o == null)
                {
                    continue;
                }
                foreach (var prop in new[] { "text", "htmlText" })
                {
                    var s = o.GetString(new FString(prop)).ToString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        return $"{(path.Length > 0 ? path + "." : "")}{prop}=\"{(s.Length > 60 ? s[..60] : s)}\"";
                    }
                }
            }
            catch
            {
            }
        }
        return "no text";
    }
}
