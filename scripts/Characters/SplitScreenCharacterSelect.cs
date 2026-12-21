using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.Characters;

// Main menu "Multiplayer" button (online multiplayer is gone) -> adds P2 (like pressing G) and opens the challenge-map character
// select in "pick for P2" mode. Picking a character/skin there stores it as P2's character (used by SplitScreenCharacter at the
// next map load) and goes back to the main menu. The pick is remembered in p2_character.txt (mod.toml is never touched).
// Ported from the Arkham City mod (where it replaces Credits).
[Script]
public class SplitScreenCharacterSelect : Script
{
    private const int MultiplayerButtonId = 2; // RGFxMovieUI_MainMenu.MainMenuItems.MMI_MultiPlayer

    // Which player the character select is picking for: 0 = nobody (the game's own pick), 1 = P2, 2 = P3, 3 = P4.
    // 2026-12-12 (user): with 3-4 players the story options pick for P2, then P3, then P4 on one screen.
    private static int s_pickingFor;
    public static bool P2IsPicking => s_pickingFor > 0;   // Gameplay\SplitScreenMenuInput lets the picker's pad drive the select
    public static int PickingFor => s_pickingFor;

    // Each extra player's chosen character: base and skin names as the challenge list spells them ("" skin = standard).
    // Null = nothing picked yet; fall back to mod.toml. Index = player (1 = P2, 2 = P3, 3 = P4).
    private static readonly string?[] s_base = new string?[4];
    private static readonly string?[] s_skin = new string?[4];
    public static string? P2Base => s_base[1];
    public static string? P2Skin => s_skin[1];

    private static bool s_loaded;

    // p2_character.txt, p3_character.txt, p4_character.txt beside mod.toml
    private static string? StatePath(int player)
    {
        try { return System.IO.Path.Combine(SplitScreen.Instance.Mod.DirectoryPath, $"p{player + 1}_character.txt"); }
        catch { return null; }
    }

    // Returns player's (CharacterName, MeshName) from the menu pick, or false when no pick has been made for them.
    public static bool TryGetCharacter(int player, out string characterName, out string meshName)
    {
        LoadOnce();
        characterName = meshName = "";
        if (player < 1 || player > 3 || string.IsNullOrEmpty(s_base[player]))
        {
            return false;
        }

        characterName = $"Playable_{s_base[player]}";
        meshName = $"{characterName}_{(string.IsNullOrEmpty(s_skin[player]) ? "Std" : s_skin[player])}";
        return true;
    }

    public static bool TryGetP2Character(out string characterName, out string meshName) => TryGetCharacter(1, out characterName, out meshName);

    // Loads every picked character's packages (character + skin) so the slots can use them. Safe to call repeatedly.
    public static void LoadP2Packages()
    {
        for (var player = 1; player <= 3; player++)
        {
            if (!TryGetCharacter(player, out var characterName, out var meshName))
            {
                continue;
            }
            foreach (var pkg in new[] { $"{characterName}_SF", $"{meshName}_SF" })
            {
                try
                {
                    Game.LoadPackage(pkg);
                }
                catch (Exception e)
                {
                    ModLog.Write($"CharacterSelect: LoadPackage('{pkg}') failed: {e.GetType().Name}: {e.Message}");
                }
            }
        }
    }

    private static void LoadOnce()
    {
        if (s_loaded)
        {
            return;
        }
        s_loaded = true;
        for (var player = 1; player <= 3; player++)
        {
            try
            {
                var path = StatePath(player);
                if (path == null || !System.IO.File.Exists(path))
                {
                    continue;
                }
                var parts = System.IO.File.ReadAllText(path).Trim().Split('|');
                if (parts.Length >= 1 && parts[0].Length > 0)
                {
                    s_base[player] = parts[0];
                    s_skin[player] = parts.Length >= 2 ? parts[1] : "";
                }
            }
            catch (Exception e)
            {
                ModLog.Write($"CharacterSelect: could not read p{player + 1}_character.txt: {e.Message}");
            }
        }
    }

    private static void Save(int player)
    {
        try
        {
            var path = StatePath(player);
            if (path != null)
            {
                System.IO.File.WriteAllText(path, $"{s_base[player]}|{s_skin[player]}");
            }
        }
        catch (Exception e)
        {
            ModLog.Write($"CharacterSelect: could not write p{player + 1}_character.txt: {e.Message}");
        }
    }

    private static void EnsureP2()
    {
        try
        {
            var engine = Game.GetEngine();
            if (engine.GamePlayers.Count >= 2)
            {
                return;
            }
            var error = new FString();
            var newPlayer = Game.GetGameViewportClient().CreatePlayer(engine.GamePlayers.Count, out error, true);
            ModLog.Write(
                $"CharacterSelect: added P2 from the menu: {(newPlayer == null ? "failed" : "ok")} error='{error}' players={engine.GamePlayers.Count}"
            );
        }
        catch (Exception e)
        {
            ModLog.Write($"CharacterSelect: adding P2 failed: {e.Message}");
        }
    }

    // Relabel the Multiplayer button if the main menu builds it with AddGridItem (4th argument = label override).
    // Every main-menu AddGridItem call is logged once so the ids/labels can be checked.
    private const string ButtonLabel = "MULTIPLAYER"; // 2026-12-12 (user: co-op IS multiplayer; 2-4 players)
    private static int s_gridLogs;

    [Redirect(typeof(RGFxMovieUI), nameof(RGFxMovieUI.AddGridItem))]
    private static void AddGridItemRedirect(RGFxMovieUI self, int id, FString icon, FString iconPackage, FString label, bool b1, bool b2, bool b3)
    {
        try
        {
            if (self is RGFxMovieUI_MainMenu mm)
            {
                s_mainMenu = mm; // for the live row rename
                if (s_gridLogs++ < ModLog.Cap(40))
                {
                    ModLog.Write($"CharacterSelect: main menu AddGridItem id={id} icon='{icon}' label='{label}'");
                }
                if (id == MultiplayerButtonId)
                {
                    label = new FString(ButtonLabel);
                }
            }
            else if (self is RGFxMovieUI_SinglePlayerMenu && s_countMenu)
            {
                // player-count menu: the story menu's first three buttons become 2 / 3 / 4 PLAYERS (renamed in OnTick),
                // the rest are left out; locked/new marks are cleared so every count can be picked
                if (!s_countIds.Contains(id))
                {
                    if (s_countIds.Count >= CountChoices)
                    {
                        ModLog.Write($"CharacterSelect: player-count menu leaves out story button id={id} icon='{icon}'");
                        return;
                    }
                    s_countIds.Add(id);
                }
                ModLog.Write($"CharacterSelect: player-count menu row {s_countIds.IndexOf(id)} = story button id={id} icon='{icon}' -> '{s_countIds.IndexOf(id) + 2} PLAYERS'");
                b2 = false;
                b3 = false;
            }
            else if (s_gridLogs++ < ModLog.Cap(120))
            {
                // 2026-12-12 dev: every other screen's buttons too (multiplayer menu work)
                ModLog.Write($"CharacterSelect: {self.GetType().Name} AddGridItem id={id} icon='{icon}' pkg='{iconPackage}' label='{label}' platform={b1} locked={b2} new={b3}");
            }
        }
        catch
        {
        }
        self.AddGridItem(id, icon, iconPackage, label, b1, b2, b3);
    }

    // ---- Live rename of the Multiplayer row (no game files touched) ----------------------------------------------------
    // Origins ignores AddGridItem's label for the list rows. The menu's Flash (WBMtl.as.frontend.ListWrapper, BmGame.upk) builds
    // each row's text as "$Menus." + icon into an array and hands it to its CLIK ScrollingList "sl" as the dataProvider; the row
    // text field then translates "$Menus.1Player_MultiPlayer" -> "Online" (GFXUI.INT). So while the main menu is up, swap that
    // array entry for "CO-OP" and ask the list to redraw (CLIK invalidateData).
    private const string TitleKey = "$Menus.1Player_MultiPlayer";
    private const string ListPath = "_root.ScreenRoot.TheScreen.MenuTween.Menu.sl";
    private static RGFxMovieUI_MainMenu? s_mainMenu;
    private static long s_nextRename;
    private static int s_renameLogs;

    public override void OnTick()
    {
        base.OnTick();
        ReplayHeldOption();
        TickCut();
        if (s_countMenu)
        {
            try
            {
                RenameCountRows();
            }
            catch (Exception e)
            {
                if (s_countRenameLogs++ < ModLog.Cap(10))
                {
                    ModLog.Write($"CharacterSelect: player-count rename failed: {e.GetType().Name}: {e.Message}");
                }
            }
        }

        var menu = s_mainMenu;
        if (menu == null)
        {
            return;
        }
        var now = Environment.TickCount64;
        if (now < s_nextRename)
        {
            return;
        }
        s_nextRename = now + 250;

        try
        {
            if (!menu.IsValid || !(Game.GetGameInfo()?.IsFrontend() ?? false))
            {
                s_mainMenu = null;
                return;
            }
            RenameRow(menu);
        }
        catch (Exception e)
        {
            if (s_renameLogs++ < ModLog.Cap(10))
            {
                ModLog.Write($"CharacterSelect: row rename failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private static void RenameRow(RGFxMovieUI_MainMenu menu)
    {
        var sl = menu.GetVariableObject(new FString(ListPath), null);
        if (sl == null)
        {
            return; // list not built yet (or the menu is mid-transition)
        }
        var dp = sl.GetObject(new FString("_dataProvider"), null);
        if (dp == null)
        {
            return;
        }

        var count = (int)dp.GetFloat(new FString("length"));
        var changed = false;
        for (var i = 0; i < count && i < 32; i++)
        {
            var text = dp.GetElementString(i).ToString() ?? "";
            if (text.Equals(TitleKey, StringComparison.OrdinalIgnoreCase))
            {
                dp.SetElementString(i, new FString(ButtonLabel));
                changed = true;
                if (s_renameLogs++ < ModLog.Cap(10))
                {
                    ModLog.Write($"CharacterSelect: main menu row {i} '{text}' -> '{ButtonLabel}'");
                }
            }
        }

        if (changed)
        {
            sl.Invoke(new FString("invalidateData"), new TArray<BmSDK.GFxUI.GFxMoviePlayer.FASValue>(0));
        }
        FixRenderers(sl);
    }

    // Each row's text "decrypt" effect (WBMtl.as.fx.DecryptingText, renderer.Decrypter) keeps its own copy of the text it is
    // revealing (_orgText) and writes those letters into the field on a timer. Changing the field from code doesn't tell it,
    // so it keeps writing "ONLINE" letters over "CO-OP" (-> "CNLINE"). For the CO-OP row: stop that effect, point it at
    // "CO-OP" and set the text. A later reveal (on selection) then animates "CO-OP".
    private static void FixRenderers(BmSDK.GFxUI.GFxObject sl)
    {
        var renderers = sl.GetObject(new FString("renderers"), null);
        if (renderers == null)
        {
            return;
        }
        var count = (int)renderers.GetFloat(new FString("length"));
        for (var i = 0; i < count && i < 32; i++)
        {
            var r = renderers.GetElementObject(i, null);
            if (r == null)
            {
                continue;
            }
            var data = r.GetString(new FString("data")).ToString() ?? "";
            if (!IsOurLabel(data))
            {
                continue;
            }
            var tf = r.GetObject(new FString("textField"), null);
            if (tf == null)
            {
                continue;
            }
            var dec = r.GetObject(new FString("Decrypter"), null);
            var orgText = dec?.GetString(new FString("_orgText")).ToString() ?? "";
            var shown = tf.GetString(new FString("text")).ToString() ?? "";
            if (shown == data && (dec == null || orgText == data))
            {
                continue; // already right
            }
            if (dec != null)
            {
                dec.Invoke(new FString("RestoreTextField"), new TArray<BmSDK.GFxUI.GFxMoviePlayer.FASValue>(0));
                dec.SetString(new FString("_orgText"), new FString(data), null);
                dec.SetBool(new FString("_animDone"), true);
            }
            tf.SetString(new FString("text"), new FString(data), null);
            if (s_renameLogs++ < ModLog.Cap(20))
            {
                ModLog.Write($"CharacterSelect: fixed row renderer {i} text '{shown}' (decrypt '{orgText}') -> '{data}'");
            }
        }
    }

    // The description line under the button comes from GetGridButtonContext (as in the City mod). Replaced for the Multiplayer
    // id, or any text that mentions multiplayer/online. Each id's original text is logged once.
    private const string ButtonDescription = "2 TO 4 PLAYERS 1 STORY";
    private static readonly HashSet<int> s_contextLogged = new();

    [Redirect(typeof(RGFxMovieUI_MainMenu), nameof(RGFxMovieUI_MainMenu.GetGridButtonContext))]
    private static FString GetGridButtonContextRedirect(RGFxMovieUI_MainMenu self, int id)
    {
        var original = self.GetGridButtonContext(id);
        try
        {
            var text = original.ToString() ?? "";
            if (s_contextLogged.Add(id))
            {
                ModLog.Write($"CharacterSelect: main menu context id={id} '{text}'");
            }
            if (id == MultiplayerButtonId
                || text.IndexOf("multiplayer", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("online", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return new FString(ButtonDescription);
            }
        }
        catch
        {
        }
        return original;
    }

    [Redirect(typeof(RGFxMovieUI_MainMenu), nameof(RGFxMovieUI_MainMenu.OnClicked))]
    private static void MainMenuOnClickedRedirect(RGFxMovieUI_MainMenu self, int id)
    {
        ModLog.Write($"CharacterSelect: main menu clicked id={id}");
        if (id != MultiplayerButtonId)
        {
            // Any other button (the normal story menu, challenge maps etc.) works as in single player.
            s_pickingFor = 0;
            s_coopMenu = false;
            s_coopRiddler = false;
            s_heldOption = -1;
            self.OnClicked(id);
            return;
        }

        // MULTIPLAYER (2026-12-12, user: "co op IS multiplayer and leads to a changed submenu asking for 2 to 4 players
        // then enter the actual story submenu"): opens the game's story menu as a player-count menu (2 / 3 / 4 PLAYERS).
        // Picking a count adds (or removes) players to that count and opens the real story menu in co-op mode
        // (Continue, New Game Plus, I Am The Night, Challenge Mode...): the option picked there is held while P2 picks a
        // character, then carried out (see StoryMenuOnClickedRedirect). Option multiplayer_count_menu = false skips the
        // count menu (two players, as before).
        try
        {
            s_heldOption = -1;
            s_pickingFor = 0;
            if (!CountMenuOn())
            {
                EnsurePlayers(2);
                s_coopMenu = true;
                ModLog.Write("CharacterSelect: MULTIPLAYER -> story menu (co-op, 2 players)");
                self.TransitionForwards(new FString("FE_StoryMenu"), true);
                return;
            }
            s_countMenu = true;
            s_countIds.Clear();
            s_coopMenu = false;
            ModLog.Write("CharacterSelect: MULTIPLAYER -> player-count menu");
            self.TransitionForwards(new FString("FE_StoryMenu"), true);
        }
        catch (Exception e)
        {
            s_coopMenu = false;
            s_countMenu = false;
            ModLog.Write($"CharacterSelect: opening the multiplayer menu failed ({e.Message})");
        }
    }

    // ---- player-count menu (2026-12-12) --------------------------------------------------------------------------------
    private const int CountChoices = 3; // 2, 3, 4 players
    private static bool s_countMenu;     // the story menu is showing as the player-count menu
    private static readonly List<int> s_countIds = new(); // story button ids used for 2, 3, 4 players (in row order)
    private static int s_countRenameLogs;

    private static bool CountMenuOn()
    {
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            return opts == null || !opts.TryGetValue("multiplayer_count_menu", out var v) || Convert.ToBoolean(v);
        }
        catch
        {
            return true;
        }
    }

    // Add players (next free pad) or remove the last ones until there are exactly n.
    private static void EnsurePlayers(int n)
    {
        try
        {
            var engine = Game.GetEngine();
            var vc = Game.GetGameViewportClient();
            for (var guard = 0; engine.GamePlayers.Count < n && guard < 4; guard++)
            {
                var error = new FString();
                var added = vc.CreatePlayer(engine.GamePlayers.Count, out error, true);
                ModLog.Write($"CharacterSelect: added P{engine.GamePlayers.Count} from the menu: {(added == null ? "failed" : "ok")} error='{error}'");
                if (added == null)
                {
                    break;
                }
            }
            for (var guard = 0; engine.GamePlayers.Count > n && engine.GamePlayers.Count > 1 && guard < 4; guard++)
            {
                var last = engine.GamePlayers[engine.GamePlayers.Count - 1] as LocalPlayer;
                if (last == null || !vc.RemovePlayer(last))
                {
                    ModLog.Write($"CharacterSelect: removing P{engine.GamePlayers.Count} failed");
                    break;
                }
                ModLog.Write($"CharacterSelect: removed P{engine.GamePlayers.Count + 1} from the menu");
            }
            ModLog.Write($"CharacterSelect: {engine.GamePlayers.Count} players ({Rendering.SplitScreenHudMode.Name(engine.GamePlayers.Count)})");
        }
        catch (Exception e)
        {
            ModLog.Write($"CharacterSelect: setting {n} players failed: {e.Message}");
        }
    }

    // The story menu's open instance, if any.
    private static RGFxMovieUI_SinglePlayerMenu? OpenStoryMenu()
    {
        foreach (var m in Game.FindObjects<RGFxMovieUI_SinglePlayerMenu>())
        {
            if (m.IsValid && !m.IsClassDefaultObject)
            {
                return m;
            }
        }
        return null;
    }

    // Rows 0-2 of the count menu read "2 PLAYERS", "3 PLAYERS", "4 PLAYERS".
    private static void RenameCountRows()
    {
        var menu = OpenStoryMenu();
        if (menu == null || s_countIds.Count == 0)
        {
            return;
        }
        var sl = menu.GetVariableObject(new FString(ListPath), null);
        var dp = sl?.GetObject(new FString("_dataProvider"), null);
        if (sl == null || dp == null)
        {
            if (s_countRenameLogs++ < ModLog.Cap(3))
            {
                ModLog.Write($"CharacterSelect: player-count menu: no Flash list at {ListPath} yet");
            }
            return;
        }
        var count = (int)dp.GetFloat(new FString("length"));
        var changed = false;
        for (var i = 0; i < count && i < s_countIds.Count; i++)
        {
            var want = CountLabel(i);
            var text = dp.GetElementString(i).ToString() ?? "";
            if (text != want)
            {
                dp.SetElementString(i, new FString(want));
                changed = true;
                if (s_countRenameLogs++ < ModLog.Cap(10))
                {
                    ModLog.Write($"CharacterSelect: player-count row {i} '{text}' -> '{want}'");
                }
            }
        }
        if (changed)
        {
            sl.Invoke(new FString("invalidateData"), new TArray<BmSDK.GFxUI.GFxMoviePlayer.FASValue>(0));
        }
        FixRenderers(sl);
    }

    private static string CountLabel(int row) => $"{row + 2} PLAYERS";

    private static bool IsOurLabel(string s) => s == ButtonLabel || (s.EndsWith(" PLAYERS", StringComparison.Ordinal) && s.Length == 9 && s[0] >= '2' && s[0] <= '4');

    [Redirect(typeof(RGFxMovieUI_SinglePlayerMenu), nameof(RGFxMovieUI_SinglePlayerMenu.GetGridButtonContext))]
    private static FString StoryContextRedirect(RGFxMovieUI_SinglePlayerMenu self, int id)
    {
        if (s_countMenu)
        {
            var row = s_countIds.IndexOf(id);
            if (row >= 0)
            {
                return new FString(row == 0 ? "CO-OP: 2 PLAYERS 1 STORY" : $"MULTIPLAYER: {row + 2} PLAYERS 1 STORY");
            }
        }
        return self.GetGridButtonContext(id);
    }

    // ---- co-op story menu
    private static bool s_coopMenu;             // the story menu was opened from CO-OP
    private static int s_heldOption = -1;       // the story menu button pressed, waiting for P2's pick
    private static RGFxMovieUI_SinglePlayerMenu? s_heldMenu;
    private static long s_replayAt;
    private static bool s_replaying;

    private const int ChallengeButtonId = 10;

    // ---- Challenge Mode: P1's pick, then P2's, on one character select (as in the Arkham City mod)
    private static bool s_coopRiddler;
    private static int s_p1ChallengePick = -1;

    // P1 -> P2 on the same character select: a short blank (the screen fully transparent) and the menu's select sound,
    // so the players see P1's pick went in and it is now P2's turn.
    private static RGFxMovieUI_RiddlerCharacterSelect? s_cutScreen;
    private static long s_cutUntil;
    private const long CutMs = 250;

    private static void StartCut(RGFxMovieUI_RiddlerCharacterSelect screen)
    {
        try
        {
            screen.SetVariableNumber(new FString("_root._alpha"), 0);
            s_cutScreen = screen;
            s_cutUntil = Environment.TickCount64 + CutMs;
        }
        catch (Exception e)
        {
            ModLog.Write($"CharacterSelect: screen cut failed: {e.GetType().Name}: {e.Message}");
        }
        PlaySelectSound(screen);
    }

    private static void TickCut()
    {
        var screen = s_cutScreen;
        if (screen == null || Environment.TickCount64 < s_cutUntil)
        {
            return;
        }
        s_cutScreen = null;
        try
        {
            if (screen.IsValid)
            {
                screen.SetVariableNumber(new FString("_root._alpha"), 100);
            }
        }
        catch { }
    }

    // ---- the menu's select sound: menu sounds are logged ("CharacterSelect: menu sound"), and the last one whose name
    // reads like a select/accept is replayed on the cut. Option p2_select_sound in mod.toml names one outright.
    private static string? s_selectSound;   // "kind:name", kind = flash / play / start
    private static readonly HashSet<string> s_soundsLogged = new();
    private static bool s_ownSound;

    private static void NoteSound(string kind, FString name)
    {
        if (s_ownSound)
        {
            return;
        }
        var n = name.ToString() ?? "";
        if (s_soundsLogged.Add(kind + ":" + n) && s_soundsLogged.Count < 80)
        {
            ModLog.Write($"CharacterSelect: menu sound {kind} '{n}'");
        }
        if (System.Text.RegularExpressions.Regex.IsMatch(n, "(?i)select|accept|confirm|forward|ok\\b|click"))
        {
            s_selectSound = kind + ":" + n;
        }
    }

    [Redirect(typeof(RGFxMovie), nameof(RGFxMovie.StartFlashAudioEventUI))]
    private static int FlashSoundRedirect(RGFxMovie self, FString name)
    {
        NoteSound("flash", name);
        return self.StartFlashAudioEventUI(name);
    }

    [Redirect(typeof(RGFxMovie), nameof(RGFxMovie.PlaySound))]
    private static void PlaySoundRedirect(RGFxMovie self, FString name)
    {
        NoteSound("play", name);
        self.PlaySound(name);
    }

    [Redirect(typeof(RGFxMovie), nameof(RGFxMovie.StartSound))]
    private static void StartSoundRedirect(RGFxMovie self, FString name)
    {
        NoteSound("start", name);
        self.StartSound(name);
    }

    // Menu sounds are Wwise events posted by the menus themselves (not the Flash sound calls above, which stay unused):
    // each one posted on the frontend is logged ("menu sound ak"), and the last one posted during a challenge character
    // select click is the select sound (user 2026-12-11: "use the last noise played when selecting character for
    // challenge map"). Option p2_select_sound names an AkEvent outright.
    private static string? s_selectAk;          // last event posted while the character select handled a click
    private static bool s_inSelectClick;
    private static string? s_lastAk;

    private static void NoteAk(string via, AkEvent? ev)
    {
        if (s_ownSound || ev == null)
        {
            return;
        }
        bool frontend;
        try { frontend = Game.GetGameInfo()?.IsFrontend() ?? false; } catch { frontend = false; }
        if (!frontend)
        {
            return;
        }
        var n = ev.Name.ToString() ?? "";
        s_lastAk = n;
        if (s_inSelectClick)
        {
            s_selectAk = n;
        }
        ModLog.Write($"CharacterSelect: menu sound ak {via} '{n}'{(s_inSelectClick ? " (character select click)" : "")}");
    }

    [Redirect(typeof(AkWwise), nameof(AkWwise.PostUIAkEvent))]
    private static void PostUiRedirect(AkWwise self, AkEvent ev, int i)
    {
        NoteAk("ui", ev);
        self.PostUIAkEvent(ev, i);
    }

    [Redirect(typeof(MGFxMovieController), nameof(MGFxMovieController.PostUIAudioEvent))]
    private static void ControllerUiRedirect(MGFxMovieController self, AkEvent ev)
    {
        NoteAk("controller", ev);
        self.PostUIAudioEvent(ev);
    }

    private static AkEvent? FindAk(string name)
    {
        foreach (var e in Game.FindObjects<AkEvent>())
        {
            if (e != null && e.IsValid && string.Equals(e.Name.ToString(), name, StringComparison.OrdinalIgnoreCase))
            {
                return e;
            }
        }
        return null;
    }

    private static bool s_akListed;

    // Once, when the character select opens: the loaded sound events that look like menu sounds.
    private static void ListMenuAkEvents()
    {
        if (s_akListed)
        {
            return;
        }
        s_akListed = true;
        try
        {
            var names = new List<string>();
            foreach (var e in Game.FindObjects<AkEvent>())
            {
                var n = e?.Name.ToString() ?? "";
                if (System.Text.RegularExpressions.Regex.IsMatch(n, "(?i)ui|menu|front|select|accept|confirm|riddler|challenge|navig|click"))
                {
                    names.Add(n);
                }
            }
            names.Sort(StringComparer.OrdinalIgnoreCase);
            ModLog.Write($"CharacterSelect: {names.Count} menu-like sound events loaded: {string.Join(", ", names.Take(120))}");
        }
        catch (Exception e)
        {
            ModLog.Write($"CharacterSelect: listing sound events failed ({e.GetType().Name}: {e.Message})");
        }
    }

    private static void PlaySelectSound(RGFxMovie screen)
    {
        var name = s_selectAk;
        try
        {
            if (SplitScreen.Instance.Options.TryGetValue("p2_select_sound", out var v) && v?.ToString() is { Length: > 0 } fixedName)
            {
                name = fixedName;
            }
        }
        catch { }
        if (string.IsNullOrEmpty(name))
        {
            ModLog.Write($"CharacterSelect: no select sound seen yet for the P1 -> P2 cut (last menu sound '{s_lastAk}')");
            return;
        }
        s_ownSound = true;
        try
        {
            var ev = FindAk(name);
            var dev = Game.FindObjects<AkWwise>().FirstOrDefault(w => w != null && w.IsValid && !w.ToString().Contains("Default__"));
            if (ev == null || dev == null)
            {
                ModLog.Write($"CharacterSelect: select sound '{name}' not playable (event {(ev == null ? "not loaded" : "ok")}, Wwise {(dev == null ? "missing" : "ok")})");
                return;
            }
            dev.PostUIAkEvent(ev, 0);
            ModLog.Write($"CharacterSelect: P1 -> P2 cut, played '{name}'");
        }
        catch (Exception e)
        {
            ModLog.Write($"CharacterSelect: playing '{name}' failed ({e.GetType().Name}: {e.Message})");
        }
        finally
        {
            s_ownSound = false;
        }
    }
    [Redirect(typeof(RGFxMovieUI_RiddlerCharacterSelect), nameof(RGFxMovieUI_RiddlerCharacterSelect.Init))]
    private static void CharacterSelectInitRedirect(RGFxMovieUI_RiddlerCharacterSelect self, LocalPlayer player)
    {
        self.Init(player);
        ListMenuAkEvents();
        if (s_coopRiddler)
        {
            // P1 picks first (also when coming back from the mode select).
            s_pickingFor = 0;
            s_p1ChallengePick = -1;
        }
    }

    [Redirect(typeof(RGFxMovieUI), nameof(RGFxMovieUI.TransitionBack))]
    private static void TransitionBackRedirect(RGFxMovieUI self, FString screen, bool b)
    {
        if (s_coopRiddler && self is RGFxMovieUI_RiddlerCharacterSelect select)
        {
            if (s_pickingFor > 0 && s_p1ChallengePick >= 0)
            {
                // Back during P2's pick: back to P1's pick, on the same screen.
                s_pickingFor = 0;
                s_p1ChallengePick = -1;
                ModLog.Write("CharacterSelect: back from P2's pick -> P1 picks again");
                StartCut(select);
                return;
            }
            // Back from P1's pick: to the co-op story menu.
            s_coopRiddler = false;
        }
        else if (s_heldOption >= 0 && self is RGFxMovieUI_RiddlerCharacterSelect storySelect && s_pickingFor >= 2)
        {
            // Back during P3's / P4's story pick: to the previous player's pick, on the same screen.
            s_pickingFor--;
            ModLog.Write($"CharacterSelect: back -> P{s_pickingFor + 1} picks again");
            StartCut(storySelect);
            return;
        }
        else if (s_heldOption >= 0 && self is RGFxMovieUI_RiddlerCharacterSelect && s_pickingFor == 1)
        {
            // Back during P2's story pick: to the story menu, nothing held.
            s_pickingFor = 0;
            s_heldOption = -1;
            ModLog.Write("CharacterSelect: back from P2's pick -> story menu");
        }
        self.TransitionBack(screen, b);
    }

    // Story menu buttons seen 2026-12-11: 2 Continue, 4 Continue New Game Plus, 6 Continue I Am The Night, 10 Challenge
    // Mode (goes on to the challenge character select for P1). Every button is held the same way.
    [Redirect(typeof(RGFxMovieUI_SinglePlayerMenu), nameof(RGFxMovieUI_SinglePlayerMenu.OnClicked))]
    private static void StoryMenuOnClickedRedirect(RGFxMovieUI_SinglePlayerMenu self, int id)
    {
        string ctx;
        try
        {
            ctx = self.GetGridButtonContext(id).ToString() ?? "";
        }
        catch
        {
            ctx = "?";
        }
        ModLog.Write($"CharacterSelect: story menu button {id} pressed ('{ctx}'){(s_countMenu ? " (player-count menu)" : s_coopMenu && !s_replaying ? " (co-op)" : "")}");
        if (s_countMenu)
        {
            var row = s_countIds.IndexOf(id);
            if (row < 0)
            {
                return; // not one of the count rows
            }
            var players = row + 2;
            s_countMenu = false;
            s_countIds.Clear();
            EnsurePlayers(players);
            s_coopMenu = true;
            s_heldOption = -1;
            s_pickingFor = 0;
            try
            {
                ModLog.Write($"CharacterSelect: {players} players picked -> story menu");
                self.TransitionForwards(new FString("FE_StoryMenu"), true);
            }
            catch (Exception e)
            {
                s_coopMenu = false;
                ModLog.Write($"CharacterSelect: opening the story menu after the player count failed ({e.Message})");
            }
            return;
        }
        if (!s_coopMenu || s_replaying)
        {
            self.OnClicked(id);
            return;
        }
        if (id == ChallengeButtonId || ctx.IndexOf("Riddler", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            // Challenge Mode: on to the game's own challenge character select, where P1 picks, then P2 (see CharacterSelectOnClickedRedirect).
            s_coopRiddler = true;
            s_p1ChallengePick = -1;
            s_pickingFor = 0;
            ModLog.Write("CharacterSelect: co-op Challenge Mode -> P1 picks, then P2");
            self.OnClicked(id);
            return;
        }
        try
        {
            s_heldOption = id;
            s_heldMenu = self;
            s_pickingFor = 1;
            self.TransitionForwards(new FString("FE_RiddlerCharacterSelect"), true);
        }
        catch (Exception e)
        {
            ModLog.Write($"CharacterSelect: opening P2's select failed ({e.Message}); carrying out the option now");
            s_heldOption = -1;
            s_pickingFor = 0;
            s_coopMenu = false;
            self.OnClicked(id);
        }
    }

    [Redirect(typeof(RGFxMovieUI_SinglePlayerMenu), nameof(RGFxMovieUI_SinglePlayerMenu.OnBack))]
    private static void StoryMenuOnBackRedirect(RGFxMovieUI_SinglePlayerMenu self)
    {
        if (s_countMenu)
        {
            ModLog.Write("CharacterSelect: left the player-count menu");
            s_countMenu = false;
            s_countIds.Clear();
        }
        if (s_coopMenu && s_pickingFor == 0)
        {
            ModLog.Write("CharacterSelect: left the co-op story menu");
            s_coopMenu = false;
            s_coopRiddler = false;
            s_heldOption = -1;
        }
        self.OnBack();
    }

    // After P2's pick: back to the story menu, then (0.4 s later, once it is showing again) press the held button for real.
    private static long s_replayStarted;
    private static RGFxMovieUI_SinglePlayerMenu? s_menuSeen;
    private static long s_menuSeenAt;

    // The newest live story menu (the one on screen), skipping the one P2's pick was started from if it is gone.
    private static RGFxMovieUI_SinglePlayerMenu? CurrentStoryMenu()
    {
        RGFxMovieUI_SinglePlayerMenu? best = null;
        foreach (var m in Game.FindObjects<RGFxMovieUI_SinglePlayerMenu>())
        {
            if (m == null || !m.IsValid || m.IsClassDefaultObject)
            {
                continue;
            }
            best = m; // later objects are newer
        }
        return best;
    }

    private static void ReplayHeldOption()
    {
        var now = Environment.TickCount64;
        if (s_replayAt == 0 || now < s_replayAt)
        {
            return;
        }
        // Going back from the character select makes a new story menu (about 0.8 s later, 2026-12-11), so wait for the
        // current one to appear (up to 6 s) and give it 0.4 s to set up before pressing the held button on it.
        var current = CurrentStoryMenu();
        if (current == null)
        {
            if (now - s_replayStarted < 6000)
            {
                return;
            }
        }
        else if (s_menuSeenAt == 0 || !ReferenceEquals(s_menuSeen, current))
        {
            s_menuSeen = current;
            s_menuSeenAt = now;
            return;
        }
        else if (now - s_menuSeenAt < 400)
        {
            return;
        }
        s_replayAt = 0;
        s_menuSeen = null;
        s_menuSeenAt = 0;
        var id = s_heldOption;
        var menu = current;
        s_heldOption = -1;
        s_heldMenu = null;
        s_coopMenu = false;
        if (id < 0 || menu == null || !menu.IsValid)
        {
            ModLog.Write("CharacterSelect: no story menu to carry out the held option on");
            return;
        }
        s_replaying = true;
        try
        {
            ModLog.Write($"CharacterSelect: picks done -> story menu button {id}");
            menu.OnClicked(id);
        }
        catch (Exception e)
        {
            ModLog.Write($"CharacterSelect: carrying out story menu button {id} failed ({e.GetType().Name}: {e.Message})");
        }
        finally
        {
            s_replaying = false;
        }
    }

    // After the pick: load the story save straight away (the story menu's "Continue"), as P1. Falls back to the main menu.
    private static void ContinueStory(RGFxMovieUI_RiddlerCharacterSelect self)
    {
        try
        {
            if (Game.GetEngine().GamePlayers[0]?.Actor is RPlayerController pc)
            {
                ModLog.Write("CharacterSelect: P2 picked -> continuing the story save");
                pc.FE_Continue();
                return;
            }
            ModLog.Write("CharacterSelect: no P1 controller to continue with; back to the main menu");
        }
        catch (Exception e)
        {
            ModLog.Write($"CharacterSelect: continue failed ({e.GetType().Name}: {e.Message}); back to the main menu");
        }
        self.TransitionBack(new FString("BackFromRiddlerCharacterSelect"), false);
    }

    [Redirect(typeof(RGFxMovieUI_RiddlerCharacterSelect), nameof(RGFxMovieUI_RiddlerCharacterSelect.OnClicked))]
    private static void CharacterSelectOnClickedRedirect(RGFxMovieUI_RiddlerCharacterSelect self, int id)
    {
        if (s_coopRiddler && s_pickingFor == 0)
        {
            // P1's pick is held; the same screen then picks for P2.
            s_p1ChallengePick = id;
            s_pickingFor = 1;
            ModLog.Write($"CharacterSelect: P1 picked character {id} for the challenge; now P2 picks");
            StartCut(self);
            return;
        }
        if (s_pickingFor == 0)
        {
            s_inSelectClick = true;
            try
            {
                self.OnClicked(id);
            }
            finally
            {
                s_inSelectClick = false;
            }
            return;
        }

        try
        {
            var list = self.TheLobbyCharactersV3;
            if (id < 0 || id >= list.Count)
            {
                ModLog.Write($"CharacterSelect: P{s_pickingFor + 1} pick id {id} out of range (count {list.Count}), ignored");
                return;
            }

            var pick = list[id];
            LoadOnce();
            var who = s_coopRiddler ? 1 : Math.Clamp(s_pickingFor, 1, 3);
            s_base[who] = pick.BaseName.ToString();
            s_skin[who] = pick.SkinName.ToString();
            Save(who);
            TryGetCharacter(who, out var characterName, out var meshName);
            ModLog.Write($"CharacterSelect: P{who + 1} = '{pick.FullName}' -> {characterName} / {meshName}");
            LoadP2Packages();

            // Story options with 3-4 players: the next player picks on the same screen, after the challenge mode's cut
            // (a short blank and the select sound) so everyone sees the pick went in.
            if (!s_coopRiddler && s_heldOption >= 0 && who + 1 < Math.Min(Game.GetEngine().GamePlayers.Count, 4))
            {
                s_pickingFor = who + 1;
                ModLog.Write($"CharacterSelect: now P{s_pickingFor + 1} picks");
                StartCut(self);
                return;
            }

            s_pickingFor = 0;
            if (s_coopRiddler && s_p1ChallengePick >= 0)
            {
                // Now P1's held pick goes through the game's own way (on to the mode select).
                var p1 = s_p1ChallengePick;
                s_p1ChallengePick = -1;
                self.OnClicked(p1);
                return;
            }
            if (s_heldOption >= 0)
            {
                self.TransitionBack(new FString("BackFromRiddlerCharacterSelect"), false);
                s_replayAt = Environment.TickCount64 + 400;
                s_replayStarted = Environment.TickCount64;
                s_menuSeen = null;
                s_menuSeenAt = 0;
                return;
            }
            ContinueStory(self);
        }
        catch (Exception e)
        {
            ModLog.Write($"CharacterSelect: P{s_pickingFor + 1} pick failed: {e.Message}");
        }
    }
}
