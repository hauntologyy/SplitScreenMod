// Menu log (dev aid, 2026-12-11), for a co-op story menu on the main menu (CO-OP -> Continue / New Game Plus /
// I Am The Night / Challenge Mode -> P2's character select, like the Arkham City mod). Logs ("Menu:") which screen each
// menu opens (TransitionForwards names) and the ids of the buttons pressed on the main menu and the story menu, so the
// co-op menu can open the game's own screens and press its own buttons. Not for release builds.
//
// 2026-12-12 (user: a MULTIPLAYER entry on the main menu with a section for 3 and 4 players; spare buttons such as
// Store or WBID could be moved next to / under CO-OP). Also logged ("Menu: ..."), for every menu screen:
// - each screen as it opens: class, movie name, and its button lists (ButtonIds, ButtonIconNames, ButtonIconPkgNames,
//   ButtonStringRefs, ButtonStates) as the game holds them;
// - 1.5 s later the Flash list's rows ("$Menus.<icon>" text per row), so row order can be matched to button ids;
// - RequestMenuData (the Flash asking for the menu's buttons), EndRow, the main menu's list-wrapper init,
//   HandleMultiplayer / HandleWBID / OpenMarketPlace (what the Online, WBID and Store buttons do);
// - OnFocus(id) as the cursor moves over rows, so the row -> id mapping shows.
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.GFxUI;

namespace Etkramer.SplitScreen.Characters;

[Script]
public sealed class MenuLog : Script
{
    private static int s_logs;

    private static void Log(string s)
    {
        if (s_logs++ < ModLog.Cap(200))
        {
            ModLog.Write("Menu: " + s);
        }
    }

    [Redirect(typeof(RGFxMovieUI_MainMenu), nameof(RGFxMovieUI_MainMenu.TransitionForwards))]
    private static void MainForward(RGFxMovieUI_MainMenu self, FString screen, bool b)
    {
        Log($"main menu opens screen '{screen}' ({b})");
        self.TransitionForwards(screen, b);
    }

    [Redirect(typeof(RGFxMovieUI_SinglePlayerMenu), nameof(RGFxMovieUI_SinglePlayerMenu.TransitionForwards))]
    private static void StoryForward(RGFxMovieUI_SinglePlayerMenu self, FString screen, bool b)
    {
        Log($"story menu opens screen '{screen}' ({b})");
        self.TransitionForwards(screen, b);
    }

    // The story menu's OnClicked is hooked (and logged) in SplitScreenCharacterSelect.

    // ---- menu structure (2026-12-12) ----
    private const string ListPath = "_root.ScreenRoot.TheScreen.MenuTween.Menu.sl";
    private static readonly Dictionary<IntPtr, long> s_rowsAt = new();
    private static readonly HashSet<IntPtr> s_seen = new();
    private static long s_nextScan;
    private static int s_focusLogs;

    private static string Join<T>(TArray<T>? a)
    {
        if (a == null)
        {
            return "null";
        }
        var parts = new List<string>();
        foreach (var x in a)
        {
            parts.Add(x?.ToString() ?? "null");
        }
        return $"[{a.Count}] " + string.Join(" | ", parts);
    }

    private static void DumpButtons(RGFxMovieUI m, string when)
    {
        try
        {
            Log($"{m.GetType().Name} '{m.MovieName}' buttons ({when}): rows {m.rowsUsed}, grid {m.ButtonsX}x{m.ButtonsY}, saved id {m.SavedButtonId}");
            Log($"  ids     {Join(m.ButtonIds)}");
            Log($"  icons   {Join(m.ButtonIconNames)}");
            Log($"  pkgs    {Join(m.ButtonIconPkgNames)}");
            Log($"  strrefs {Join(m.ButtonStringRefs)}");
            Log($"  states  {Join(m.ButtonStates)}");
            Log($"  icon set '{m.IconSetPackage}', name base '{m.NameBaseRef}'");
        }
        catch (Exception e)
        {
            Log($"{m.GetType().Name}: reading buttons failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private static void DumpRows(RGFxMovieUI m)
    {
        try
        {
            var sl = m.GetVariableObject(new FString(ListPath), null);
            var dp = sl?.GetObject(new FString("_dataProvider"), null);
            if (dp == null)
            {
                Log($"{m.GetType().Name}: no Flash list at {ListPath}");
                return;
            }
            var count = (int)dp.GetFloat(new FString("length"));
            var rows = new List<string>();
            for (var i = 0; i < count && i < 32; i++)
            {
                rows.Add($"{i}='{dp.GetElementString(i)}'");
            }
            Log($"{m.GetType().Name} Flash list rows [{count}]: {string.Join(", ", rows)}; selectedIndex {sl!.GetFloat(new FString("selectedIndex"))}");
        }
        catch (Exception e)
        {
            Log($"{m.GetType().Name}: reading Flash rows failed: {e.GetType().Name}: {e.Message}");
        }
    }

    public override void OnTick()
    {
        base.OnTick();
        var now = Environment.TickCount64;
        if (now < s_nextScan)
        {
            return;
        }
        s_nextScan = now + 500;
        try
        {
            if (!(Game.GetGameInfo()?.IsFrontend() ?? false))
            {
                s_seen.Clear();
                s_rowsAt.Clear();
                return;
            }
            foreach (var m in Game.FindObjects<RGFxMovieUI>())
            {
                if (!m.IsValid || m.IsClassDefaultObject)
                {
                    continue;
                }
                if (s_seen.Add(m.Ptr))
                {
                    Log($"screen up: {m.GetType().Name} '{m.MovieName}'");
                    DumpButtons(m, "on open");
                    s_rowsAt[m.Ptr] = now + 1500;
                }
                else if (s_rowsAt.TryGetValue(m.Ptr, out var at) && now >= at)
                {
                    s_rowsAt.Remove(m.Ptr);
                    DumpButtons(m, "1.5 s later");
                    DumpRows(m);
                }
            }
        }
        catch (Exception e)
        {
            Log($"screen scan failed: {e.GetType().Name}: {e.Message}");
            s_nextScan = now + 5000;
        }
    }

    [Redirect(typeof(RGFxMovieUI_MainMenu), nameof(RGFxMovieUI_MainMenu.Init))]
    private static void MainInit(RGFxMovieUI_MainMenu self, LocalPlayer lp)
    {
        Log("main menu Init");
        self.Init(lp);
        DumpButtons(self, "after Init");
    }

    [Redirect(typeof(RGFxMovieUI), nameof(RGFxMovieUI.RequestMenuData))]
    private static void RequestMenuData(RGFxMovieUI self, FString path)
    {
        Log($"{self.GetType().Name} RequestMenuData('{path}')");
        self.RequestMenuData(path);
        DumpButtons(self, "after RequestMenuData");
    }

    [Redirect(typeof(RGFxMovieUI), nameof(RGFxMovieUI.EndRow))]
    private static void EndRow(RGFxMovieUI self)
    {
        Log($"{self.GetType().Name} EndRow (buttons so far {self.ButtonIds?.Count})");
        self.EndRow();
    }

    [Redirect(typeof(RGFxMovieUI_MainMenu), nameof(RGFxMovieUI_MainMenu.OnListWrapperInited))]
    private static void ListWrapperInited(RGFxMovieUI_MainMenu self, GFxObject wrapper)
    {
        Log($"main menu list wrapper inited ({wrapper?.GetType().Name})");
        self.OnListWrapperInited(wrapper!);
        DumpRows(self);
    }

    [Redirect(typeof(RGFxMovieUI_MainMenu), nameof(RGFxMovieUI_MainMenu.HandleMultiplayer))]
    private static void HandleMultiplayer(RGFxMovieUI_MainMenu self)
    {
        Log("main menu HandleMultiplayer");
        self.HandleMultiplayer();
    }

    [Redirect(typeof(RGFxMovieUI_MainMenu), nameof(RGFxMovieUI_MainMenu.HandleWBID))]
    private static void HandleWbid(RGFxMovieUI_MainMenu self)
    {
        Log("main menu HandleWBID (WBID button)");
        self.HandleWBID();
    }

    [Redirect(typeof(RGFxMovieUI_MainMenu), nameof(RGFxMovieUI_MainMenu.OpenMarketPlace))]
    private static void OpenMarketPlace(RGFxMovieUI_MainMenu self)
    {
        Log("main menu OpenMarketPlace (Store button)");
        self.OpenMarketPlace();
    }

    [Redirect(typeof(RGFxMovieUI), nameof(RGFxMovieUI.OnFocus))]
    private static void Focus(RGFxMovieUI self, int id)
    {
        if (s_focusLogs++ < ModLog.Cap(120))
        {
            Log($"{self.GetType().Name} focus on id {id}");
        }
        self.OnFocus(id);
    }

    [Redirect(typeof(RGFxMovieUI_SinglePlayerMenu), nameof(RGFxMovieUI_SinglePlayerMenu.GotoRiddler))]
    private static void StoryRiddler(RGFxMovieUI_SinglePlayerMenu self)
    {
        Log("story menu goes to challenge mode (GotoRiddler)");
        self.GotoRiddler();
    }

    [Redirect(typeof(RGFxMovieUI_SinglePlayerMenu), nameof(RGFxMovieUI_SinglePlayerMenu.Init))]
    private static void StoryInit(RGFxMovieUI_SinglePlayerMenu self, LocalPlayer lp)
    {
        Log($"story menu screen opened ({self.Name})");
        self.Init(lp);
    }

    [Redirect(typeof(RGFxMovieUI_RiddlerModeSelect), nameof(RGFxMovieUI_RiddlerModeSelect.OnClicked))]
    private static void ModeClicked(RGFxMovieUI_RiddlerModeSelect self, int id)
    {
        Log($"challenge mode select button {id} pressed");
        self.OnClicked(id);
    }
}
