// DEV-ONLY (2026-12-21, user: "test that frontend thing out that sends you to a save from startup", "it needs its own script",
// "the script needs an OnEnterMenu()"). When the game reaches its main menu after starting, it goes straight on to a chosen
// start without anyone pressing a button. mod.toml [options]:
//   auto_start = ""          off. "continue" = load the save in auto_start_slot (the menu's Continue).
//                            A name from BmGame.ini's DebugLevelStarts, e.g. "Deadshot - Mini Boss", "Shiva - Mini Boss",
//                            "FireFly", "Bane 1", "Killer Croc" (first match, case ignored).
//                            Or a whole command starting "start batentry?...".
//   auto_start_slot = 3      save slot used (0-3). The developers' own level select used slot 3, keeping story slots 0-2 clear.
//   auto_start_delay = 3     seconds to wait on the menu first, so the front end has finished setting up.
// Runs once per game launch: going back to the menu later doesn't start it again.
// Level-start commands are cleaned first: "?CreateSave" is dropped (it would write a new save) and repeated "?Flags="
// keys are joined into one (the "Deadshot - Mini Boss" row has two). Log lines start "AutoStart:".
// Leave out of releases.
using System;
using System.Linq;
using System.Text.RegularExpressions;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Framework;

namespace Etkramer.SplitScreen;

[Script]
public class AutoStart : Script
{
    private static bool s_done;
    private static long s_fireAt;
    private static long s_menuAt;
    private static string s_target = "";

    private static string OptS(string key, string def)
    {
        try
        {
            return SplitScreen.Instance.Options.TryGetValue(key, out var v) ? (Convert.ToString(v) ?? def).Trim() : def;
        }
        catch
        {
            return def;
        }
    }

    private static int OptI(string key, int def)
    {
        try
        {
            return SplitScreen.Instance.Options.TryGetValue(key, out var v) ? Convert.ToInt32(v) : def;
        }
        catch
        {
            return def;
        }
    }

    private static void Log(string msg) => ModLog.Write($"AutoStart: {msg}");

    // An empty FString in DebugLevelStarts throws on ToString (seen in game: 'levels' failed); read it as "".
    private static string S(FString f)
    {
        try { return f.ToString() ?? ""; } catch { return ""; }
    }

    public override void OnEnterMenu()
    {
        try
        {
            base.OnEnterMenu();
            if (s_done || s_fireAt != 0)
            {
                return;
            }
            s_target = OptS("auto_start", "");
            if (s_target.Length == 0)
            {
                return;
            }
            s_menuAt = Environment.TickCount64;
            s_fireAt = s_menuAt + Math.Clamp(OptI("auto_start_delay", 3), 0, 60) * 1000L;
            Log($"main menu reached; '{s_target}' in {(s_fireAt - s_menuAt) / 1000} s (slot {OptI("auto_start_slot", 3)})");
        }
        catch (Exception e)
        {
            Log($"OnEnterMenu failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // Debug channel "level <name|start ...|continue>" (2026-12-21, user: "use debug commands to use onentermenu to load any
    // level for testing"): arms the start again and, when in game, goes back to the main menu the way the pause menu's
    // exit does (RGameInfo.Game_ExitToFrontend), so OnEnterMenu sees the menu and the level loads from a clean start.
    internal static string Arm(string target)
    {
        target = target.Trim();
        if (target.Length == 0)
        {
            return "usage: level <name from 'levels'> | level start batentry?... | level continue";
        }
        var info = Game.GetGameInfo() as RGameInfo;
        if (info != null && !target.StartsWith("start ", StringComparison.OrdinalIgnoreCase)
            && !target.Equals("continue", StringComparison.OrdinalIgnoreCase) && Lookup(info, target) == null)
        {
            return $"no level start named '{target}' (see 'levels')";
        }
        s_target = target;
        s_done = false;
        s_menuAt = Environment.TickCount64;
        s_fireAt = s_menuAt + Math.Clamp(OptI("auto_start_delay", 3), 0, 60) * 1000L;
        s_frontSince = 0;
        if (info != null && !info.IsFrontend())
        {
            Log($"'{target}' armed by the debug channel; going back to the main menu first");
            info.Game_ExitToFrontend();
            return $"going to the main menu, then '{target}'";
        }
        Log($"'{target}' armed by the debug channel on the menu");
        return $"on the menu: '{target}' starts in a few seconds";
    }

    // Debug channel "levels [filter]": the names auto_start / "level" accept.
    internal static string List(string filter)
    {
        if (Game.GetGameInfo() is not RGameInfo info)
        {
            return "no game info";
        }
        var sb = new System.Text.StringBuilder();
        var rows = info.DebugLevelStarts;
        for (var i = 0; i < rows.Count; i++)
        {
            var name = S(rows[i].Name).Trim();
            var cmd = S(rows[i].LevelNames).Trim();
            if (cmd.Length == 0 || (filter.Length > 0 && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0))
            {
                continue;
            }
            var area = Regex.Match(cmd, @"Area=([^?,]+)", RegexOptions.IgnoreCase);
            sb.AppendLine($"{name}{(area.Success ? $"  (map {area.Groups[1].Value.Trim()})" : "")}");
        }
        return sb.Length > 0 ? sb.ToString().TrimEnd() : "none match";
    }

    // for PerfMenuTest: the last armed level has been reached
    internal static bool Arrived => s_done && s_menuAt == 0;

    private static long s_frontSince;

    // 2026-12-21 (user: "you are also loading into singleplayer ensure you check that split screen is active whenever you load
    // this and add godmode so you don't die"):
    //   auto_start_players = 3   after an auto start (or a debug "level") reaches the game, players are added until there are
    //                            this many (1 = leave it single player). Checked again until it holds, logged "AutoStart: players".
    //   dev_godmode = true       every player's health is kept full all the time (dev testing only; logged once when on).
    private static long s_playersFrom;
    private static long s_playersCheck;
    private static long s_godNext;
    private static bool s_godLogged;

    private static bool OptB(string key, bool def)
    {
        try
        {
            return SplitScreen.Instance.Options.TryGetValue(key, out var v) ? Convert.ToBoolean(v) : def;
        }
        catch
        {
            return def;
        }
    }

    private static void GodAndPlayers()
    {
        var now = Environment.TickCount64;
        var engine = Game.GetEngine();
        if (now >= s_godNext && OptB("dev_godmode", false))
        {
            s_godNext = now + 100;
            for (var i = 0; i < engine.GamePlayers.Count; i++)
            {
                if (engine.GamePlayers[i]?.Actor?.Pawn is { } pawn && pawn.IsValid && pawn.Health > 0 && pawn.Health < pawn.HealthMax)
                {
                    pawn.Health = pawn.HealthMax;
                }
            }
            if (!s_godLogged)
            {
                s_godLogged = true;
                Log("god mode on (dev_godmode): every player's health is kept full");
            }
        }
        if (s_playersFrom == 0 || now < s_playersFrom || now < s_playersCheck)
        {
            return;
        }
        s_playersCheck = now + 3000;
        if (Game.GetGameInfo() is not RGameInfo info || info.IsFrontend())
        {
            return;
        }
        var want = Math.Clamp(OptI("auto_start_players", 3), 1, 4);
        if (engine.GamePlayers.Count >= want)
        {
            Log($"players: {engine.GamePlayers.Count} in game (wanted {want}): split screen is on");
            s_playersFrom = 0;
            if (want > 1 && OptB("auto_start_gather", true))
            {
                s_gatherUntil = now + 15000;
                s_gatherNext = now;
                s_gatherOk = 0;
            }
            return;
        }
        var id = 0;
        while (engine.GamePlayers.Any(p => p != null && p.ControllerId == id)) id++;
        var np = Game.GetGameViewportClient().CreatePlayer(id, out var error, true);
        Log($"players: added controller {id}: {(np == null ? $"failed '{error}'" : "ok")}; now {engine.GamePlayers.Count} of {want}");
        if (now - s_playersFrom > 60000)
        {
            Log("players: gave up after 60 s");
            s_playersFrom = 0;
        }
    }

    // 2026-12-21 (user: "fix the debug start so they spawn next to p1", "only for dev versions"; this script is dev-only):
    // players added by the debug start spawned at the level's player start, which in some level starts (Bane 1, Killer Croc)
    // is outside the map, so they fell through the sky. For 15 s after the last one is added, any player more than 600
    // units from P1 is put beside P1 (side by side along P1's right, 150 units apart), until all are near P1 twice running.
    // Option auto_start_gather (default on).
    private static long s_gatherUntil;
    private static long s_gatherNext;
    private static int s_gatherOk;

    // 2026-12-26 (user: "p3 has no pawn"): players added after the first gathering was over were missed. Whoever adds players
    // later (PerfMenuTest, the debug channel) asks for another 15 s of it.
    internal static void GatherAgain()
    {
        s_gatherUntil = Environment.TickCount64 + 15000;
        s_gatherNext = Environment.TickCount64 + 500;
        s_gatherOk = 0;
    }

    private static void Gather()
    {
        var now = Environment.TickCount64;
        if (s_gatherUntil == 0 || now < s_gatherNext)
        {
            return;
        }
        s_gatherNext = now + 500;
        if (now > s_gatherUntil)
        {
            Log("players: stopped placing players beside P1 (15 s up)");
            s_gatherUntil = 0;
            return;
        }
        var engine = Game.GetEngine();
        if (engine.GamePlayers.Count < 2 || engine.GamePlayers[0]?.Actor?.Pawn is not { } p1 || !p1.IsValid || p1.Health <= 0)
        {
            return;
        }
        var yaw = p1.Rotation.Yaw * MathF.PI / 180f; // BmSDK rotators are in degrees
        var right = new System.Numerics.Vector3(-MathF.Sin(yaw), MathF.Cos(yaw), 0f);
        var moved = 0;
        for (var i = 1; i < engine.GamePlayers.Count; i++)
        {
            if (engine.GamePlayers[i]?.Actor?.Pawn is not { } pawn || !pawn.IsValid)
            {
                moved++; // no pawn yet: not settled
                Log($"players: P{i + 1} has no pawn (controller {engine.GamePlayers[i]?.Actor?.Name})");
                continue;
            }
            if (System.Numerics.Vector3.Distance(pawn.Location, p1.Location) <= 600f)
            {
                continue;
            }
            var side = i == 1 ? 1f : i == 2 ? -1f : 2f; // P2 right of P1, P3 left, P4 further right
            var to = p1.Location + right * (150f * side);
            var from = pawn.Location;
            var ok = pawn.SetLocation(to);
            if (!ok)
            {
                to = p1.Location; // blocked spot (a wall): on P1's own spot, where players who start together stand too
                pawn.Location = to;
            }
            pawn.Rotation = p1.Rotation;
            try { pawn.Velocity = default; } catch { }
            moved++;
            Log($"players: P{i + 1} was {System.Numerics.Vector3.Distance(from, p1.Location):0} units from P1 (at {from}); put beside P1 at {to} (SetLocation {ok})");
        }
        s_gatherOk = moved == 0 ? s_gatherOk + 1 : 0;
        if (s_gatherOk >= 2)
        {
            Log("players: everyone is beside P1");
            s_gatherUntil = 0;
        }
    }

    // 2026-12-24: the game finds its DLC after "press start", which an auto start skips; a DLC character (Robin, Ninja Bruce)
    // then crashes the load. Ask for the same scan once and wait for it (10 s at most).
    private static long s_dlcAskedAt;
    private static bool s_dlcDone;

    private static bool DlcReady(long now)
    {
        if (s_dlcDone)
        {
            return true;
        }
        if (BmSDK.Engine.GameEngine.GetDLCManager() is not RDownloadableContentManager dlc)
        {
            return s_dlcDone = true;
        }
        if (s_dlcAskedAt == 0)
        {
            s_dlcAskedAt = now;
            dlc.RefreshDLC();
            return false;
        }
        if (now - s_dlcAskedAt < 1500 || (dlc.IsScanInProgress() && now - s_dlcAskedAt < 10000))
        {
            return false;
        }
        s_dlcDone = true;
        Log($"DLC scan done after {now - s_dlcAskedAt} ms (still scanning: {dlc.IsScanInProgress()})");
        return true;
    }

    public override void OnTick()
    {
        try
        {
            GodAndPlayers();
            Gather();
        }
        catch (Exception e)
        {
            s_playersFrom = 0;
            Log($"players/god mode failed: {e.GetType().Name}: {e.Message}");
        }
        if (s_done || s_fireAt == 0)
        {
            return;
        }
        try
        {
            var info = Game.GetGameInfo() as RGameInfo;
            if (info == null || !info.IsFrontend())
            {
                s_frontSince = 0;
                return; // not on the menu (yet): wait
            }
            var now = Environment.TickCount64;
            if (s_frontSince == 0)
            {
                s_frontSince = now;
            }
            // wait the delay on the menu itself (after a debug "level" from in game, the menu loads later than arming)
            if (now < s_fireAt || now - s_frontSince < Math.Clamp(OptI("auto_start_delay", 3), 0, 60) * 1000L)
            {
                return;
            }
            if (!DlcReady(now))
            {
                return;
            }
            var pc = Game.GetEngine().GamePlayers.Count > 0 ? Game.GetEngine().GamePlayers[0]?.Actor as RPlayerController : null;
            if (pc == null)
            {
                if (Environment.TickCount64 - s_menuAt > 60000)
                {
                    s_done = true;
                    Log("gave up: no player controller on the menu after 60 s");
                }
                return;
            }
            s_done = true;
            var slot = Math.Clamp(OptI("auto_start_slot", 3), 0, 3);
            pc.Live_SetActiveSave(slot);
            if (s_target.Equals("continue", StringComparison.OrdinalIgnoreCase))
            {
                // First try (2026-12-21): FE_Continue alone did nothing on the Press Start screen; no storage was open yet.
                // Same steps as the developers' level select: open storage, read the slots, pick one, then "LoadGame".
                var opened = pc.Live_BeginStorageSelect(true, false, false);
                var read = pc.Live_RequestSaveInfo();
                pc.Live_SetActiveSave(slot);
                Log($"loading the save in slot {slot}: storage opened {opened}, slots read {read}, active slot now {pc.Live_GetActiveSaveID()}");
                pc.ConsoleCommand("LoadGame");
                return;
            }
            var cmd = s_target.StartsWith("start ", StringComparison.OrdinalIgnoreCase) ? s_target : Lookup(info, s_target);
            if (cmd == null)
            {
                Log($"no DebugLevelStarts row named '{s_target}' (BmGame.ini); nothing started");
                return;
            }
            cmd = Clean(cmd);
            Log($"slot {slot}; running: {cmd}");
            pc.ConsoleCommand(cmd);
        }
        catch (Exception e)
        {
            s_done = true;
            Log($"failed: {e.GetType().Name}: {e.Message}");
        }
    }

    public override void OnEnterGame()
    {
        base.OnEnterGame();
        if (s_done && s_target.Length > 0 && s_menuAt != 0)
        {
            try
            {
                var map = Game.GetGameInfo()?.WorldInfo?.GetMapName(false).TakeText() ?? "?";
                Log($"in game {(Environment.TickCount64 - s_menuAt) / 1000.0:0.0} s after the menu: map {map}");
                s_playersFrom = Environment.TickCount64 + 6000; // add players once the map has settled
            }
            catch (Exception e)
            {
                Log($"in game (map name unreadable: {e.GetType().Name})");
            }
            s_menuAt = 0;
        }
    }

    private static string? Lookup(RGameInfo info, string name)
    {
        var rows = info.DebugLevelStarts;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (S(row.Name).Trim().Equals(name, StringComparison.OrdinalIgnoreCase) && S(row.LevelNames).Trim().Length > 0)
            {
                return S(row.LevelNames).Trim();
            }
        }
        return null;
    }

    // Drops ?CreateSave and joins repeated ?Flags= keys into one.
    internal static string Clean(string cmd)
    {
        cmd = Regex.Replace(cmd, @"\?CreateSave(?=\?|$)", "", RegexOptions.IgnoreCase);
        var parts = cmd.Split('?');
        var flags = parts.Skip(1).Where(p => p.StartsWith("flags=", StringComparison.OrdinalIgnoreCase))
            .SelectMany(p => p.Substring(6).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
        if (flags.Count == 0)
        {
            return cmd;
        }
        var rest = parts.Skip(1).Where(p => !p.StartsWith("flags=", StringComparison.OrdinalIgnoreCase));
        return string.Join("?", new[] { parts[0] }.Concat(rest).Append("Flags=" + string.Join(",", flags)));
    }
}
