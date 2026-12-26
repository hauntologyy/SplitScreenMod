using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen;

// Development aid: lets an external tool drive the game while testing. Each tick, if <mod>\Debug\cmd.txt exists, its lines
// are run and the results appended to <mod>\Debug\out.txt. Does nothing when the file isn't there.
//   shot                  game screenshot
//   console <cmd>         run a console command through P1
//   where                 each player's pawn, class, location and health
//   killp2 [suicide]      kill player 2's pawn (default: Pawn.Died; "suicide": Pawn.Suicide)
//   hurtp2 <amount>       TakeDamage on player 2's pawn
// Ported from the Asylum mod (2026-12-11):
//   xray <player>               press+release the detective-mode button for player index (0 = P1)
//   fxlist                      each player's post-process effects and whether they render in game
//   fx <index> <on|off>         set bShowInGame on effect <index> in every player's chain
//   mat <player> <index>        parent chain, parameters and textures of a material effect
//   input                       each player's input class and invert settings
//   hud                         each player's viewport rect and HUD movies
//   dumpswf                     write P1's HUD movie bytes to Debug\<name>.swf
//   gfx/gfxs <player> ...       read a HUD movie variable; gfxset <player> <path> <number> sets one
//   mvis <player> <movie> <path> [0|1]   read or set a movie clip's _visible
//   movies                      every live Flash movie and its owner
//   orphans                     close HUD movies no player owns
//   pawns                       every player pawn object (also leftover ones)
//   unfade <player>             clear a player's camera fade and show the HUD
//   cinecam <p> [finish|target] a player's in-game cinematic camera; finish it or put the view back on their pawn
//   add [controller] / remove / traceremove   add a player / remove the last one (Origins' SDK has no call tracer, so traceremove = remove)
//   closepause                  close P1's pause menu
//   bossspan noshift|shift      P2's boss bar copy unshifted in P2's pane (to see it draws) / lined up again
//   hud_layout [piece player x y scale]   report the placeable HUD pieces; with numbers, set one (saved in hud_layout.txt)
//   swap / flip / hidehint / anytime: Asylum-only (no pane swap, death-hint or grapple-icon code here); they say so
// Ported from the Asylum mod (2026-12-13). Commands now also run while a menu pauses the game (map, pause menu):
//   fxp <player> <idx> on|off   one player's post-process effect only
//   inv                         each player's inventory chain
//   kfind <regex> [max]         Kismet ops whose class, path or comment matches (to get a name for kchain / kfire)
//   kchain <path part> [depth]  a Kismet op and where its outputs lead: activated counts, active, variable values
//   kfire <path part> [input]   force one Kismet op's input (exactly one op must match)
//   kvol <path part>            "pawns in volume" checks: the volume, and which players are inside
//   bytecode <Pkg.Class.Func>   what a script function reads and calls (no decompiled source exists for Origins)
//   glass [range]               scene captures (reflections, render-to-texture) near the players
//   mats [range] [regex] / mfind <regex> / mparams <name> / mset <name> <param> <v> / msetv <name> r g b a <param>
//                               materials near P2, base materials, instance parameters, set a scalar / vector parameter
//   menustate                   each player's menu movies, timers, map/forensics locks, open times, state
//   back [p] / openmap [p]      press Back for that player (checks first; P2-P4 open it on P1's controller)
//   openpause <p> [screen]      OpenPauseMovie(screen) on a player
//   closemap [p] / closeall     close the pause menu (map) for that player / everyone (closeall: error boxes too)
//   unpause                     clear a stuck pause
// Asylum's other dev logs, also ported: World\SectionLog.cs (Kismet/variable/enemy trail per section, F7) and
// World\NpcTrace.cs (who a friendly-NPC interaction moves).
[Script]
public sealed class DebugChannel : Script
{
    // Simulated controllers: a small function that answers like XInputGetState from memory we write. code at 0, plugged in at +256, states at +512
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr VirtualAlloc(IntPtr at, nint size, uint type, uint protect);
    private static IntPtr s_simPads;
    private static IntPtr SimPads()
    {
        if (s_simPads != IntPtr.Zero) return s_simPads;
        var m = VirtualAlloc(IntPtr.Zero, 4096, 0x3000, 0x40);
        var code = new List<byte> { 0x8B, 0x44, 0x24, 0x04, 0x83, 0x3C, 0x85 }; // mov eax,[esp+4]; cmp dword [eax*4+plugged],0
        code.AddRange(BitConverter.GetBytes(m.ToInt32() + 256));
        code.AddRange(new byte[] { 0x00, 0x74, 0x1B, 0x56, 0x57, 0xC1, 0xE0, 0x04, 0x8D, 0xB0 }); // jz none; push esi; push edi; shl eax,4; lea esi,[eax+states]
        code.AddRange(BitConverter.GetBytes(m.ToInt32() + 512));
        code.AddRange(new byte[] { 0x8B, 0x7C, 0x24, 0x10, 0xFC, 0xA5, 0xA5, 0xA5, 0xA5, 0x5F, 0x5E, 0x33, 0xC0, 0xC2, 0x08, 0x00 }); // mov edi,[esp+16]; copy 16 bytes; pop; return 0
        var none = code.Count;
        code.AddRange(new byte[] { 0xB8, 0x8F, 0x04, 0x00, 0x00, 0xC2, 0x08, 0x00 }); // return 1167 (not connected)
        code[12] = 0x74;
        code[13] = (byte)(none - 14);
        System.Runtime.InteropServices.Marshal.Copy(code.ToArray(), 0, m, code.Count);
        return s_simPads = m;
    }

    private static string? s_dir;
    private static long s_next;

    private static bool s_hooked;

    private static readonly HashSet<int> s_hold = new();
    private static readonly HashSet<int> s_mash = new();
    private static long s_nextMash;
    private static readonly Dictionary<int, Actor> s_face = new();

    // hold / clawat, every frame
    private static void HoldAndFace()
    {
        if (s_hold.Count == 0 && s_face.Count == 0 && s_mash.Count == 0)
        {
            return;
        }
        var players = Game.GetEngine().GamePlayers;
        for (var p = 0; p < players.Count; p++)
        {
            if (players[p]?.Actor is not BmSDK.BmGame.RPlayerController pc)
            {
                continue;
            }
            if (s_hold.Contains(p) && pc.PlayerInput is BmSDK.BmGame.RPlayerInput input)
            {
                input.bReadyGadgetButton = 1;
            }
            if (s_mash.Contains(p) && Environment.TickCount64 >= s_nextMash)
            {
                s_nextMash = Environment.TickCount64 + 110;
                // what an A press runs. Through the console: a C# call skips the versions the player's state has of these
                pc.ConsoleCommand("StartRun | PressedContextSensitive");
            }
            if (s_face.TryGetValue(p, out var t) && t.IsValid && pc.PlayerCamera is { } cam)
            {
                var d = System.Numerics.Vector3.Normalize(t.Location - cam.CameraCache.POV.Location);
                pc.SetRotation(new Rotator { Pitch = MathF.Asin(d.Z) * 180f / MathF.PI, Yaw = MathF.Atan2(d.Y, d.X) * 180f / MathF.PI, Roll = 0f });
            }
        }
    }

    public override void OnTick()
    {
        HoldAndFace();
        // OnTick stops while a menu pauses the game; the menu-input viewport tick keeps polling then (as Asylum's map did).
        if (!s_hooked)
        {
            s_hooked = true;
            Gameplay.SplitScreenMenuInput.ViewportTicked += Poll;
        }
        Poll();
    }

    internal static void Poll()
    {
        var now = Environment.TickCount64;
        if (now < s_next)
        {
            return;
        }
        s_next = now + 250;

        try
        {
            s_dir ??= System.IO.Path.Combine(SplitScreen.Instance.Mod.DirectoryPath, "Debug");
            var cmdFile = System.IO.Path.Combine(s_dir, "cmd.txt");
            if (!System.IO.File.Exists(cmdFile))
            {
                return;
            }

            var lines = System.IO.File.ReadAllLines(cmdFile);
            System.IO.File.Delete(cmdFile);
            foreach (var line in lines.Where(l => l.Trim().Length > 0))
            {
                string result;
                try
                {
                    result = Run(line.Trim());
                }
                catch (Exception e)
                {
                    result = $"error: {e.GetType().Name}: {e.Message}";
                }
                ModLog.Write($"Debug> {line.Trim()} => {result.Replace("\r\n", " | ")}");
                System.IO.File.AppendAllText(System.IO.Path.Combine(s_dir, "out.txt"), $"[{DateTime.Now:HH:mm:ss.fff}] > {line}\r\n{result}\r\n");
            }
        }
        catch
        {
        }
    }

    private static string Run(string line)
    {
        var parts = line.Split(' ', 2);
        var arg = parts.Length > 1 ? parts[1] : "";
        var engine = Game.GetEngine();
        var p1 = engine.GamePlayers[0]?.Actor;

        switch (parts[0])
        {
            // 2026-12-24 busy-target guard tests: strike <player 1-4> runs that player's own strike (target picked by the game);
            // moves = every player's current combat move and its target.
            case "strike":
            {
                var si = (arg.Length > 0 ? int.Parse(arg) : 2) - 1;
                if (si < 0 || si >= engine.GamePlayers.Count || engine.GamePlayers[si]?.Actor is not RPlayerControllerCombat spc) return "no such player";
                var ok = spc.TryStrike(0f);
                var sm = (spc.Pawn as RPawnCombat)?.CombatMove;
                return $"P{si + 1} TryStrike -> {ok}; move {sm?.Class.Name ?? "none"} target {(sm as RCombatMove_BatmanAttack)?.Target?.Name ?? "none"}";
            }
            case "starts":
            {
                // starts [filter]: every player start in the loaded map (name, level package, location)
                var sbs = new System.Text.StringBuilder();
                foreach (var ps in Game.FindObjects<PlayerStart>())
                {
                    if (!ps.IsValid || ps.IsClassDefaultObject) continue;
                    var full = ps.GetPathName().ToString();
                    if (arg.Length > 0 && !full.Contains(arg, StringComparison.OrdinalIgnoreCase)) continue;
                    sbs.AppendLine($"{ps.Name} tag={ps.Tag} [{ps.Class.Name}] {full} at {ps.Location}");
                }
                return sbs.Length > 0 ? sbs.ToString() : "none";
            }
            case "foes":
            {
                // enemies within 1500 of P1: their combat move and who has them in TargettedByPawnList
                var sbf = new System.Text.StringBuilder();
                var c = engine.GamePlayers[0]?.Actor?.Pawn?.Location ?? default;
                foreach (var v in Game.FindObjects<RPawnVillain>())
                {
                    if (!v.IsValid || v.IsClassDefaultObject || v.bDeleteMe || v.Health <= 0) continue;
                    if (System.Numerics.Vector3.Distance(v.Location, c) > 1500f) continue;
                    var by = new List<string>();
                    var list = v.TargettedByPawnList;
                    for (var k = 0; k < list.Count; k++) by.Add(list[k]?.Name ?? "null");
                    sbf.AppendLine($"{v.Name} hp={v.Health} move={v.CombatMove?.Class.Name ?? "none"} targettedBy=[{string.Join(",", by)}] isTargetted={v.IsTargetted()}");
                }
                for (var mi = 0; mi < engine.GamePlayers.Count; mi++)
                {
                    var mm = (engine.GamePlayers[mi]?.Actor?.Pawn as RPawnCombat)?.CombatMove;
                    var cur = (mm as RCombatMove_BatmanStrike)?.GetCurrentTarget();
                    sbf.AppendLine($"P{mi + 1} move {mm?.Class.Name ?? "none"} Target={(mm as RCombatMove_BatmanAttack)?.Target?.Name ?? "none"} GetCurrentTarget={cur?.Name ?? "none"} PrevTarget={(mm as RCombatMove_BatmanStrike)?.PrevTarget?.Name ?? "none"}");
                }
                return sbf.ToString();
            }
            case "moves":
            {
                var sbm = new System.Text.StringBuilder();
                for (var mi = 0; mi < engine.GamePlayers.Count; mi++)
                {
                    var mp = engine.GamePlayers[mi]?.Actor?.Pawn as RPawnCombat;
                    var mm = mp?.CombatMove;
                    sbm.AppendLine($"P{mi + 1} {mp?.Class.Name}: move {mm?.Class.Name ?? "none"} target {(mm as RCombatMove_BatmanAttack)?.Target?.Name ?? "none"}");
                }
                return sbm.ToString();
            }
            case "shot":
                p1?.ConsoleCommand("shot");
                return "ok";
            case "console":
                return p1?.ConsoleCommand(arg).ToString() ?? "no P1";
            case "level":
                // level <name|start batentry?...|continue>: via the main menu (World\AutoStart.cs, OnEnterMenu)
                return AutoStart.Arm(arg);
            case "levels":
                // levels [filter]: names "level" accepts (BmGame.ini DebugLevelStarts)
                return AutoStart.List(arg.Trim());
            case "heal":
            {
                // heal: every player's pawn back to full health (keeps an unattended test fight going)
                var sbh = new System.Text.StringBuilder();
                for (var i = 0; i < engine.GamePlayers.Count; i++)
                {
                    if (engine.GamePlayers[i]?.Actor?.Pawn is { } hp)
                    {
                        hp.Health = hp.HealthMax;
                        sbh.Append($"P{i + 1} {hp.Health}/{hp.HealthMax} ");
                    }
                }
                return sbh.Length > 0 ? sbh.ToString() : "no pawns";
            }
            case "bossbar":
            {
                // bossbar <movie> [health 0-100] | bossbar hide | bossbar show | bossbar close (2026-12-21): the general boss
                // bar made the way the game's own Kismet action does it (RSeqAct_HudExtensionBoss: for the primary local
                // player, Init(RPC, "BossHud", movie)), then shown. E.g. "bossbar BM2HUD.Boss_Shiva 60".
                var rpc = p1 as RPlayerController;
                var host = rpc?.HudMovieNew;
                if (rpc == null || host == null) return "no P1 HUD";
                var words = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.Length == 0) return $"boss bar now: {host.BossHudMovie?.ExtensionPath.ToString() ?? "none"}";
                switch (words[0].ToLowerInvariant())
                {
                    case "hide": host.BossHudMovie?.Hide(); return "hidden";
                    case "show": host.BossHudMovie?.show(); return "shown";
                    case "close":
                        host.BossHudMovie?.Close();
                        host.BaneHudMovie?.Close();
                        host.DeathstrokeHudMovie?.Close();
                        host.FireflyHudMovie?.Close();
                        return "closed P1's boss bars";
                }
                // optional third word (2026-12-21): the class the game uses for that movie - bane, ds (Deathstroke) or
                // ff (Firefly); default the general boss bar. E.g. "bossbar BM2HUD.Boss_Bane 70 bane".
                var kind = words.Length > 2 ? words[2].ToLowerInvariant() : "";
                RHudExtension bar = kind switch
                {
                    "bane" => new MHudExtensionBane(rpc),
                    "ds" => new MHudExtensionDeathstroke(rpc),
                    "ff" => new MHudExtensionFirefly(rpc),
                    _ => new RHudExtensionBossHud(rpc),
                };
                bar.PlayerSideIndex = rpc.HudMovieSide;
                var extName = kind switch { "bane" => "BaneBossHUD", "ds" => "DeathstrokeHUD", "ff" => "FireFlyHUD", _ => "BossHud" };
                var ok = bar.Init(rpc, extName, words[0]);
                bar.show();
                if (words.Length > 1 && float.TryParse(words[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var hpv))
                {
                    switch (bar)
                    {
                        case RHudExtensionBossHud b: b.InitHealthBar(100); b.SetBossHealthNoShake(hpv); break;
                        case MHudExtensionBane b: b.InitHealthBar(100); b.SetBossHealthNoShake(hpv); break;
                        case MHudExtensionDeathstroke b: b.InitHealthBar(100); b.SetBossHealthNoShake(hpv); break;
                        case MHudExtensionFirefly b: b.InitHealthBar(100); b.SetBossHealthNoShake(hpv); break;
                    }
                }
                return $"Init {ok}: {bar.GetType().Name} {bar.ExtensionPath} on P1";
            }
            case "where":
            {
                var sb = new System.Text.StringBuilder();
                for (var i = 0; i < engine.GamePlayers.Count; i++)
                {
                    var pc = engine.GamePlayers[i]?.Actor;
                    var pawn = pc?.Pawn;
                    sb.AppendLine($"P{i + 1} ctrl={pc?.Name} id={engine.GamePlayers[i]?.ControllerId} pawn={pawn?.Name} class={pawn?.Class.Name} loc={pawn?.Location} phys={pawn?.Physics} hp={pawn?.Health}/{pawn?.HealthMax} cine={pc?.bCinematicMode}");
                }
                sb.AppendLine($"map={Game.GetGameInfo().WorldInfo?.GetMapName(false)}");
                return sb.ToString();
            }
            case "cam":
            {
                var sb = new System.Text.StringBuilder();
                var size = new System.Numerics.Vector2();
                Game.GetGameViewportClient().GetViewportSize(out size);
                sb.AppendLine($"viewport {size.X}x{size.Y}");
                for (var i = 0; i < engine.GamePlayers.Count; i++)
                {
                    var lp = engine.GamePlayers[i];
                    var cam = lp?.Actor?.PlayerCamera;
                    var tp = cam as R3rdPersonCamera;
                    sb.AppendLine($"P{i + 1} origin=({lp?.Origin.X},{lp?.Origin.Y}) size=({lp?.Size.X},{lp?.Size.Y}) cam={cam?.Name} class={cam?.Class.Name}");
                    if (cam != null)
                    {
                        sb.AppendLine($"   Default={cam.DefaultAspectRatio:0.###} Constrained={cam.ConstrainedAspectRatio:0.###} bConstrain={cam.bConstrainAspectRatio} ViewTarget={cam.ViewTarget.AspectRatio:0.###} Loaded={tp?.LoadedAspectRatio:0.###} FOV={cam.CameraCache.POV.FOV:0.##} target={cam.ViewTarget.Target?.Name}");
                        var pcf = lp?.Actor;
                        sb.AppendLine($"   fading={cam.bEnableFading} fade={cam.FadeAmount} showHUD={pcf?.myHUD?.bShowHUD} cine={pcf?.bCinematicMode}");
                    }
                }
                return sb.ToString();
            }
            case "killp2":
            {
                var pawn = engine.GamePlayers.Count > 1 ? engine.GamePlayers[1]?.Actor?.Pawn : null;
                if (pawn == null)
                {
                    return "no P2 pawn";
                }
                var before = pawn.Health;
                if (arg == "suicide")
                {
                    pawn.Suicide();
                }
                else
                {
                    pawn.Health = 0; // 2026-12-21: a real death (the death guard refuses kills of a player with health left)
                    pawn.Died(null!, pawn.Class, pawn.Location);
                }
                return $"P2 {pawn.Name} hp {before} -> {pawn.Health}";
            }
            case "tp":
            {
                // tp <player 0-3> <actor name part> [distance]: put that player's pawn near the first actor whose name matches
                var tw = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var who = engine.GamePlayers.Count > int.Parse(tw[0]) ? engine.GamePlayers[int.Parse(tw[0])]?.Actor?.Pawn : null;
                if (who == null) return "no such player pawn";
                var dist = tw.Length > 2 ? float.Parse(tw[2], System.Globalization.CultureInfo.InvariantCulture) : 250f;
                var target = Game.FindObjects<Actor>().FirstOrDefault(x => x.IsValid && !x.IsClassDefaultObject && !x.bDeleteMe
                    && x.Name.ToString().Contains(tw[1], StringComparison.OrdinalIgnoreCase));
                if (target == null) return $"no actor named like {tw[1]}";
                var to = target.Location + new System.Numerics.Vector3(dist, 0, 40);
                var ok = who.SetLocation(to);
                return $"{who.Name} -> {target.Name} at {target.Location}: SetLocation {ok}, now {who.Location}";
            }
            case "bosshp":
            {
                var bw = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return Rendering.SplitScreenBossBarSpan.DebugHealth(float.Parse(bw[0], System.Globalization.CultureInfo.InvariantCulture),
                    bw.Length > 1 ? int.Parse(bw[1]) : 0);
            }
            case "bossvar":
                return Rendering.SplitScreenBossBarSpan.DebugVar(arg);
            case "bossnamehold":
                Rendering.SplitScreenHudLayout.s_holdBossNames = arg.Trim() != "off";
                return $"boss name hold {(Rendering.SplitScreenHudLayout.s_holdBossNames ? "on" : "off")}";
            case "bossinst":
                return Rendering.SplitScreenBossBarSpan.DebugInstances(arg);
            case "dsfocus":
                return World.SplitScreenBossFocus.DebugFocus(int.Parse(arg.Trim()) - 1);
            case "dszip":
            {
                // dszip <amount> (2026-12-24): a zip-kick-type hit on Deathstroke from P2, to test deathstroke_fair_damage
                var amt = int.TryParse(arg.Trim(), out var za) ? za : 10;
                var p2 = engine.GamePlayers.Count > 1 ? engine.GamePlayers[1]?.Actor : null;
                var sbz = new System.Text.StringBuilder();
                foreach (var v in Game.FindObjects<BmSDK.BmScript.MPawnVillainDeathStroke>())
                {
                    if (!v.IsValid || v.IsClassDefaultObject || v.Health <= 0) continue;
                    var hb = v.Health;
                    v.TakeDamage(amt, p2!, v.Location, default, RDmgType_ZipKick.StaticClass(), default, p2?.Pawn!);
                    sbz.Append($"{v.Name} hp {hb} -> {v.Health}; ");
                }
                return sbz.Length > 0 ? sbz.ToString() : "no live Deathstroke";
            }
            case "hurtboss":
            {
                // hurtboss <amount> [class regex] (2026-12-21): damage from P1 to every live villain whose class matches
                // (default: boss-type villains), to watch a boss bar drop in a test fight without anyone playing
                var hw = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                if (hw.Length == 0 || !int.TryParse(hw[0], out var dmg)) return "usage: hurtboss <amount> [class regex]";
                var rx = new System.Text.RegularExpressions.Regex(hw.Length > 1 ? hw[1] : "Shiva|Deadshot|Anarky|Bird|BlackMask|Electrocutioner|Copperhead|Firefly|Bane|Croc|Deathstroke",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                var sbb = new System.Text.StringBuilder();
                foreach (var v in Game.FindObjects<RPawnVillain>())
                {
                    if (!v.IsValid || v.IsClassDefaultObject || v.Health <= 0 || !rx.IsMatch(v.Class.Name.ToString())) continue;
                    var hb = v.Health;
                    v.TakeDamage(dmg, p1?.Pawn?.Controller ?? p1!, v.Location, default, v.Class, default, p1?.Pawn!);
                    sbb.Append($"{v.Name} hp {hb} -> {v.Health}/{v.HealthMax}; ");
                }
                return sbb.Length > 0 ? sbb.ToString() : "no live villain matches";
            }
            case "showhealth":
            {
                // showhealth: ShowHealthBar(true) on every player's health HUD (to measure where the bars sit)
                var shown = 0;
                foreach (var h in Game.FindObjects<RHudExtensionHealth>())
                {
                    if (!h.IsValid || h.IsClassDefaultObject) continue;
                    h.ShowHealthBar(true);
                    shown++;
                }
                return $"ShowHealthBar(true) on {shown} health HUDs";
            }
            case "tpxyz":
            {
                // tpxyz <player 0-3> <x> <y> <z>: put that player's pawn at an exact spot
                // (Deadshot's fight: tpxyz 0 -11353 -5541 2099 is where the user stood when it started, 2026-12-21)
                var tz = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var tpw = engine.GamePlayers.Count > int.Parse(tz[0]) ? engine.GamePlayers[int.Parse(tz[0])]?.Actor?.Pawn : null;
                if (tpw == null) return "no such player pawn";
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                var ok = tpw.SetLocation(new System.Numerics.Vector3(float.Parse(tz[1], inv), float.Parse(tz[2], inv), float.Parse(tz[3], inv)));
                return $"{tpw.Name}: SetLocation {ok}, now {tpw.Location}";
            }
            case "hurt":
            {
                // hurt <player 0-3> <amount>: damage that player (shows their health bar for measuring)
                var hw2 = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var hp = engine.GamePlayers.Count > int.Parse(hw2[0]) ? engine.GamePlayers[int.Parse(hw2[0])]?.Actor?.Pawn : null;
                if (hp == null) return "no such player pawn";
                var hb2 = hp.Health;
                hp.TakeDamage(int.Parse(hw2[1]), null!, hp.Location, default, hp.Class, default, null!);
                return $"{hp.Name} hp {hb2} -> {hp.Health}";
            }
            case "hurtp2":
            {
                var pawn = engine.GamePlayers.Count > 1 ? engine.GamePlayers[1]?.Actor?.Pawn : null;
                if (pawn == null)
                {
                    return "no P2 pawn";
                }
                var before = pawn.Health;
                pawn.TakeDamage(int.Parse(arg), null!, pawn.Location, default, pawn.Class, default, null!);
                return $"P2 {pawn.Name} hp {before} -> {pawn.Health}";
            }
            case "xray":
            {
                var pc = engine.GamePlayers[int.Parse(arg)]?.Actor as RPlayerController;
                if (pc == null)
                {
                    return "no such player";
                }
                pc.SelectForensicModePressed();
                pc.SelectForensicModeReleased();
                return "toggled";
            }
            case "fxlist":
            {
                var sb = new System.Text.StringBuilder();
                for (var p = 0; p < engine.GamePlayers.Count; p++)
                {
                    var chain = engine.GamePlayers[p]?.PlayerPostProcess;
                    sb.AppendLine($"P{p + 1} chain={chain?.Name}");
                    if (chain == null)
                    {
                        continue;
                    }
                    for (var i = 0; i < chain.Effects.Count; i++)
                    {
                        var e = chain.Effects[i];
                        var mat = e is MaterialEffect me ? me.Material?.GetFullName() ?? "-" : "";
                        sb.AppendLine($"  [{i}] {e?.Class.Name} {e?.EffectName} game={e?.bShowInGame} {mat}");
                    }
                }
                return sb.ToString();
            }
            case "fx":
            {
                var a = arg.Split(' ');
                var idx = int.Parse(a[0]);
                var on = a[1] == "on";
                var n = 0;
                foreach (var lp in engine.GamePlayers)
                {
                    var chain = lp?.PlayerPostProcess;
                    if (chain != null && idx < chain.Effects.Count && chain.Effects[idx] != null)
                    {
                        chain.Effects[idx].bShowInGame = on;
                        n++;
                    }
                }
                return $"set {n} effects";
            }
            case "mat":
            {
                var a = arg.Split(' ');
                var chain = engine.GamePlayers[int.Parse(a[0])]?.PlayerPostProcess;
                var mi = (chain?.Effects[int.Parse(a[1])] as MaterialEffect)?.Material;
                var sb = new System.Text.StringBuilder();
                for (var m = mi; m != null; m = (m as MaterialInstance)?.Parent)
                {
                    sb.AppendLine($"{m.Class.Name} {m.GetFullName()}");
                    if (m is MaterialInstanceConstant mic)
                    {
                        foreach (var s in mic.ScalarParameterValues) sb.AppendLine($"   scalar {s.ParameterName} = {s.ParameterValue}");
                        foreach (var v in mic.VectorParameterValues) sb.AppendLine($"   vector {v.ParameterName} = ({v.ParameterValue.R}, {v.ParameterValue.G}, {v.ParameterValue.B}, {v.ParameterValue.A})");
                        foreach (var t in mic.TextureParameterValues) sb.AppendLine($"   texture {t.ParameterName} = {t.ParameterValue?.GetFullName()}");
                    }
                    if (m is Material mat)
                    {
                        sb.AppendLine($"   blend={mat.BlendMode} lighting={mat.LightingModel}");
                    }
                    if (m is MaterialInstance inst)
                    {
                        foreach (var t in inst.ReferencedTextures) sb.AppendLine($"   refs {t?.GetFullName()}");
                    }
                }
                return sb.ToString();
            }
            case "input":
            {
                var sb = new System.Text.StringBuilder();
                for (var p = 0; p < engine.GamePlayers.Count; p++)
                {
                    var pi = (engine.GamePlayers[p]?.Actor as PlayerController)?.PlayerInput;
                    sb.AppendLine($"P{p + 1} {pi?.Class.Name} invertMouse={pi?.bInvertMouse} invertTurn={pi?.bInvertTurn}");
                }
                return sb.ToString();
            }
            case "hud":
            {
                var sb = new System.Text.StringBuilder();
                for (var p = 0; p < engine.GamePlayers.Count; p++)
                {
                    var lp = engine.GamePlayers[p];
                    var pc = lp?.Actor as RPlayerController;
                    sb.AppendLine($"P{p + 1} origin=({lp?.Origin.X},{lp?.Origin.Y}) size=({lp?.Size.X},{lp?.Size.Y}) myHUD={pc?.myHUD?.Name}");
                    foreach (var m in HudMovies(pc))
                    {
                        sb.AppendLine($"   {m.Name} ptr={m.Ptr:X} pMovie={m.pMovie:X} owner={m.GetPC()?.Name} ownerIndex={m.LocalPlayerOwnerIndex} info={m.MovieInfo?.GetFullName()}");
                    }
                }
                return sb.ToString();
            }
            case "dumpswf":
            {
                var pc = p1 as RPlayerController;
                var sb = new System.Text.StringBuilder();
                foreach (var m in HudMovies(pc))
                {
                    var info = m.MovieInfo;
                    if (info == null) continue;
                    var bytes = new byte[info.RawData.Count];
                    for (var i = 0; i < bytes.Length; i++) bytes[i] = info.RawData[i];
                    var file = System.IO.Path.Combine(s_dir!, info.Name + ".swf");
                    System.IO.File.WriteAllBytes(file, bytes);
                    sb.AppendLine($"{info.GetFullName()} -> {file} ({bytes.Length} bytes) src={info.SourceFile}");
                }
                return sb.ToString();
            }
            case "gfx":
            case "gfxs":
            {
                // gfx <player> <path>: read from that player's first HUD movie; gfxs <player> <movie name part> <path>
                var a = arg.Split(' ', parts[0] == "gfx" ? 2 : 3);
                var pc = engine.GamePlayers[int.Parse(a[0])]?.Actor as RPlayerController;
                var m = parts[0] == "gfx" ? HudMovies(pc).FirstOrDefault() : PickMovie(pc, a[1]);
                return m == null ? "no movie" : $"{m.Name}: '{m.GetVariableString(a[^1])}'";
            }
            // gfxinv <player> <path.method> [args]: call an ActionScript function; gfxrect <player> <clip> x y w h: its scrollRect
            // texs <name>: loaded textures with that in their name
            case "gfxinv":
            {
                var a = arg.Split(' ');
                var m = HudMovies(engine.GamePlayers[int.Parse(a[0])]?.Actor as RPlayerController).First();
                var args = new TArray<BmSDK.GFxUI.GFxMoviePlayer.FASValue>();
                foreach (var s in a.Skip(2))
                {
                    var v = new BmSDK.GFxUI.GFxMoviePlayer.FASValue();
                    if (float.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var n)) { v.Type = BmSDK.GFxUI.GFxMoviePlayer.ASType.AS_Number; v.N = n; }
                    else { v.Type = BmSDK.GFxUI.GFxMoviePlayer.ASType.AS_String; v.S = new FString(s); }
                    args.Add(v);
                }
                return $"-> {m.Invoke(a[1], args)}";
            }
            // hold <player> [off]: keep the aim button held for that player, as the pad does (the gadget's own AimGadget only
            // flips a flag that the game resets every frame). fire <player>: the trigger. state <player>: what they are doing.
            case "hold":
            {
                var a = arg.Split(' ');
                var p = int.Parse(a[0]) - 1;
                var hpc = (BmSDK.BmGame.RPlayerController)engine.GamePlayers[p].Actor;
                if (a.Length > 1 && a[1] == "off")
                {
                    s_hold.Remove(p); s_face.Remove(p);
                    if (hpc.PlayerInput is BmSDK.BmGame.RPlayerInput off) off.bReadyGadgetButton = 0;
                    hpc.UnReadyGadget();
                    return "released";
                }
                s_hold.Add(p);
                hpc.ReadyGadget(true);
                return "held";
            }
            case "fire":
                ((BmSDK.BmGame.RPlayerController)engine.GamePlayers[int.Parse(arg.Trim()) - 1].Actor).SecondaryFireGadget(); // the pad's trigger
                return "fired";
            case "throw": // throw <player>: the button that throws the gadget being aimed
                ((BmSDK.BmGame.RPlayerController)engine.GamePlayers[int.Parse(arg.Trim()) - 1].Actor).ConsoleCommand("StealthOrGadgetPressed");
                return "thrown";
            case "mash": // mash <player> [off]: the A button, pressed and let go over and over
                if (arg.EndsWith("off")) s_mash.Clear(); else s_mash.Add(int.Parse(arg.Trim()) - 1);
                return "ok";
            case "state":
            {
                var spc = (BmSDK.BmGame.RPlayerController)engine.GamePlayers[int.Parse(arg.Trim()) - 1].Actor;
                var sg = spc.GetCurrentGadget();
                return $"player {spc.GetStateName()}, {sg?.Class.Name} {sg?.GetStateName()} aiming={sg?.bAiming} target={(sg as BmSDK.BmGame.RHarpoonGun)?.HarpoonTarget?.Name} at {spc.Pawn?.Location}";
            }
            // claws [name part]: objects a claw may pull. clawat <player> <name> [distance]: stand there, facing it
            case "claws":
                return string.Join("\n", Game.FindObjects<Actor>().Where(x => x.IsValid && !x.IsClassDefaultObject && !x.bDeleteMe
                    && (x is BmSDK.BmGame.RRemoveableGrate or BmSDK.BmGame.RBatclawPipeCoverBase or BmSDK.BmGame.RHarpoonTriggerBase or BmSDK.BmGame.RFloatingRaft
                        or BmSDK.BmGame.MPullAndBreakActorBase || x is BmSDK.BmGame.RPickupBase { bCanBeHarpooned: true })
                    && x.Name.ToString().Contains(arg.Trim(), StringComparison.OrdinalIgnoreCase)).Take(60)
                    .Select(x => $"{x.Name} at {x.Location} hidden={x.bHidden}"));
            // face <player> <name part>: keep that player's view on the nearest actor of that name ("hold <player> off" ends it)
            case "face":
            {
                var a = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var p = int.Parse(a[0]) - 1;
                var me = engine.GamePlayers[p].Actor.Pawn.Location;
                var t = Game.FindObjects<Actor>().Where(x => x.IsValid && !x.IsClassDefaultObject && !x.bDeleteMe && x.Name.ToString().Contains(a[1], StringComparison.OrdinalIgnoreCase))
                    .OrderBy(x => (x.Location - me).Length()).FirstOrDefault();
                if (t == null) return "no such object";
                s_face[p] = t;
                return $"facing {t.Name} at {t.Location}, {(t.Location - me).Length():0} away, rotation {t.Rotation}" + (t is BmSDK.BmGame.RRemoveableGrate g ? $", finished={g.bFinished} locked={g.Locked}" : "");
            }
            case "clawat":
            {
                var a = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var p = int.Parse(a[0]) - 1;
                var cp = engine.GamePlayers[p].Actor.Pawn;
                var t = Game.FindObjects<Actor>().FirstOrDefault(x => x.IsValid && x.Name.ToString().Equals(a[1], StringComparison.OrdinalIgnoreCase));
                if (t == null) return "no such object";
                var dist = a.Length > 2 ? float.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture) : 400f;
                for (var i = 0; i < 16; i++)
                {
                    var ang = i * MathF.PI / 8f;
                    var dir = new System.Numerics.Vector3(MathF.Cos(ang), MathF.Sin(ang), 0f);
                    var spot = t.Location + dir * dist;
                    if (!cp.FastTrace(t.Location + dir * 45f, spot, default, false) || cp.FastTrace(spot - new System.Numerics.Vector3(0, 0, 600), spot, default, false)
                        || !cp.SetLocation(spot))
                    {
                        continue;
                    }
                    s_face[p] = t;
                    return $"{cp.Name} at {cp.Location}, facing {t.Name} at {t.Location}";
                }
                return "no free spot with a clear line and a floor";
            }
            case "gfxcopy":
            {
                // gfxcopy <player> <from> <to> [raw]: one value to another place, as an object or as a raw value
                var a = arg.Split(' ');
                var m = HudMovies(engine.GamePlayers[int.Parse(a[0])]?.Actor as RPlayerController).First();
                var how = a.Length > 3 ? a[3] : "";
                var cut = a[1].LastIndexOf('.');
                if (how == "raw")
                {
                    var v = m.GetVariable(a[1]);
                    m.SetVariable(a[2], v);
                    return $"raw {v.Type}; now '{m.GetVariableString(a[2])}'";
                }
                var o = how == "member" ? m.GetVariableObject(a[1][..cut], BmSDK.GFxUI.GFxObject.StaticClass())?.GetObject(a[1][(cut + 1)..], BmSDK.GFxUI.GFxObject.StaticClass())
                    : m.GetVariableObject(a[1], BmSDK.GFxUI.GFxObject.StaticClass());
                if (o == null) return "null";
                m.SetVariableObject(a[2], o);
                return $"object {o.Name}; now '{m.GetVariableString(a[2])}'";
            }
            case "gfxrect":
            {
                var a = arg.Split(' ');
                var m = HudMovies(engine.GamePlayers[int.Parse(a[0])]?.Actor as RPlayerController).First();
                var r = m.CreateObject("flash.geom.Rectangle", BmSDK.GFxUI.GFxObject.StaticClass());
                if (r == null) return "no rectangle";
                var k = new[] { "x", "y", "width", "height" };
                for (var i = 0; i < 4; i++) r.SetFloat(k[i], float.Parse(a[2 + i]));
                m.SetVariableObject(a[1] + ".scrollRect", r);
                return "set";
            }
            case "texs":
                return string.Join("\n", Game.FindObjects<BmSDK.Engine.Texture2D>().Where(t => t.Name.ToString().Contains(arg)).Select(t => $"{t.GetPathName()} {t.SizeX}x{t.SizeY}").Take(40));
            case "gfxset":
            {
                var a = arg.Split(' ');
                var m = HudMovies(engine.GamePlayers[int.Parse(a[0])]?.Actor as RPlayerController).FirstOrDefault();
                m?.SetVariableNumber(a[1], float.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture));
                return m == null ? "no hud" : $"set on {m.Name}";
            }
            case "mvis":
            {
                // mvis <player> <movie name part> <path> [0|1]
                var a = arg.Split(' ');
                var m = PickMovie(engine.GamePlayers[int.Parse(a[0])]?.Actor as RPlayerController, a[1]);
                if (m == null) return "no movie";
                if (a.Length > 3) m.SetVariableBool(a[2] + "._visible", a[3] == "1");
                return $"{m.Name} {a[2]}._visible={m.GetVariableBool(a[2] + "._visible")}";
            }
            case "movies":
            {
                var sb = new System.Text.StringBuilder();
                foreach (var m in Game.FindObjects<BmSDK.GFxUI.GFxMoviePlayer>())
                {
                    if (!m.IsValid || m.IsClassDefaultObject || m.pMovie == 0) continue;
                    var owner = "-";
                    for (var p = 0; p < engine.GamePlayers.Count; p++)
                        if (m.GetPC() is { } mpc && engine.GamePlayers[p]?.Actor?.Ptr == mpc.Ptr) owner = $"P{p + 1}";
                    sb.AppendLine($"{m.Class.Name} {m.Name} info={m.MovieInfo?.Name} pc={m.GetPC()?.Name} owner={owner} outer={m.Outer?.Name}");
                }
                return sb.ToString();
            }
            case "orphans":
            {
                var owned = new HashSet<IntPtr>();
                foreach (var lp in engine.GamePlayers)
                {
                    foreach (var m in HudMovies(lp?.Actor as RPlayerController)) owned.Add(m.Ptr);
                }
                var closed = 0;
                foreach (var m in Game.FindObjects<BmSDK.GFxUI.GFxMoviePlayer>().ToList())
                {
                    if (!m.IsValid || m.IsClassDefaultObject || m.pMovie == 0 || owned.Contains(m.Ptr)) continue;
                    if (m.Class.Name.ToString().Contains("HUD", StringComparison.OrdinalIgnoreCase) && m.GetPC() == null)
                    {
                        m.Close(true);
                        closed++;
                    }
                }
                return $"closed {closed}";
            }
            case "pawns":
            {
                var sb = new System.Text.StringBuilder();
                foreach (var p in Game.FindObjects<RPawnPlayer>())
                {
                    if (!p.IsValid || p.IsClassDefaultObject) continue;
                    sb.AppendLine($"{p.Name} ctrl={p.Controller?.Name} hidden={p.bHidden} deleted={p.bDeleteMe} hp={p.Health} loc={p.Location}");
                }
                return sb.ToString();
            }
            case "unfade":
            {
                var pc = engine.GamePlayers[int.Parse(arg)]?.Actor;
                pc?.ClientSetCameraFade(false);
                if (pc?.PlayerCamera != null) { pc.PlayerCamera.bEnableFading = false; pc.PlayerCamera.FadeAmount = 0; }
                if (pc?.myHUD != null) pc.myHUD.bShowHUD = true;
                return "ok";
            }
            case "cinecam":
            {
                var a = arg.Split(' ');
                var pc = engine.GamePlayers[int.Parse(a[0])]?.Actor as RPlayerController;
                var cc = pc?.CinematicCamera;
                string State() => $"cc={cc?.Name} active={cc?.bActive} anim={cc?.AnimSequence} time={cc?.Time} owner={cc?.Owner?.Name} viewTarget={pc?.PlayerCamera?.ViewTarget.Target?.Name} pawn={pc?.Pawn?.Name}";
                var before = State();
                if (a.Length > 1 && a[1] == "finish") cc?.Finished();
                if (a.Length > 1 && a[1] == "target" && pc?.Pawn != null) pc.SetViewTarget(pc.Pawn);
                return a.Length > 1 ? $"before: {before}\r\nafter:  {State()}" : before;
            }
            case "add":
            {
                if (engine.GamePlayers.Count >= 4) return "already 4 players";
                var id = arg.Length > 0 ? int.Parse(arg) : 0;
                while (engine.GamePlayers.Any(p => p != null && p.ControllerId == id)) id++;
                var error = new FString();
                var np = Game.GetGameViewportClient().CreatePlayer(id, out error, true);
                global::Etkramer.SplitScreen.AutoStart.GatherAgain();
                return $"CreatePlayer({id}): {(np == null ? "null" : "ok")} error='{error}' players={engine.GamePlayers.Count}";
            }
            case "remove":
            case "traceremove":
            {
                if (engine.GamePlayers.Count < 2) return "only one player";
                var trace = parts[0] == "traceremove";
                try
                {
                    global::Etkramer.SplitScreen.Characters.PlayerRemoval.RemoveLast();
                }
                finally
                {
                    // Origins' BmSDK has no call tracer (Asylum's SdkDebug.TraceCalls); traceremove is a plain remove here
                }
                return $"players={engine.GamePlayers.Count}{(trace ? " (no call tracer in Origins' BmSDK: not traced)" : "")}";
            }
            case "bossspan":
                // bossspan noshift: P2's boss bar copy sits like P1's in P2's own pane; bossspan shift: lined up again
                Rendering.SplitScreenBossBarSpan.NoShift = arg == "noshift";
                return $"P2's boss bar copy is {(Rendering.SplitScreenBossBarSpan.NoShift ? "not shifted (same spot in P2's pane as P1's in P1's)" : "lined up with P1's across the middle")}";
            case "hud_layout":
                return Rendering.SplitScreenHudLayout.Command(arg);
            case "closepause":
            {
                var pc = p1 as RPlayerController;
                var had = pc?.PauseMenuMovie?.Name;
                pc?.ClosePauseMovie(false, false);
                return $"had={had} now={pc?.PauseMenuMovie?.Name}";
            }
            // ---- ported from the Asylum mod 2026-12-13 ----
            case "fxp":
            {
                // fxp <player> <idx> on|off: one player's post-process effect only
                var a = arg.Split(' ');
                var chain = engine.GamePlayers[int.Parse(a[0])]?.PlayerPostProcess;
                var e = chain?.Effects[int.Parse(a[1])];
                if (e == null) return "no effect";
                e.bShowInGame = a[2] == "on";
                return $"P{int.Parse(a[0]) + 1} [{a[1]}] {e.Class.Name} {e.EffectName} game={e.bShowInGame}";
            }
            // wheel: every player's wheel places, current gadget, quickfire buttons; dpad <player> <mask 1 up 2 down 4 left 8 right>
            case "wheel":
            {
                var sb = new System.Text.StringBuilder();
                for (var p = 0; p < engine.GamePlayers.Count; p++)
                {
                    if (engine.GamePlayers[p]?.Actor?.Pawn is not BmSDK.BmGame.RPawnPlayer { InvManager: BmSDK.BmGame.RInventoryManager inv } pw)
                        continue;
                    var w = inv.BM2SelectableGadgets;
                    sb.AppendLine($"P{p + 1} {pw.Class.Name} now={inv.CurrentGadget?.Class.Name} claw={pw.HarpoonGun?.Class.Name} drag={pw.HarpoonGun?.HarpoonDragTriggerMove != null}");
                    sb.AppendLine("  wheel: " + string.Join(", ", Enumerable.Range(0, w.Count).Where(i => w[i].ToString() != "None").Select(i => $"{i} {w[i]}{(inv.GetGadgetByName(w[i], false) == null ? "(not held)" : "")}")));
                    sb.AppendLine("  pc: " + string.Join(", ", Enumerable.Range(0, inv.PCSelectableGadgets.Count).Select(i => $"{i} {inv.PCSelectableGadgets[i]}")));
                    sb.AppendLine("  list: " + string.Join(", ", Enumerable.Range(0, pw.GadgetList.Count).Where(i => pw.GadgetList[i] != null).Select(i => $"{i} {pw.GadgetList[i].Class.Name}")));
                    sb.AppendLine("  quick: " + string.Join(", ", Enumerable.Range(0, pw.QuickGadgets.Count).Select(i => $"{i}={pw.QuickGadgets[i]}")));
                }
                return sb.ToString();
            }
            // press <player> <column 0-2> <row 0-2> [2]: the game's own wheel selection (1 1 = centre); 2 = pressed twice
            case "press":
            {
                var a = arg.Split(' ');
                var pc2 = (BmSDK.BmGame.RPlayerController)engine.GamePlayers[int.Parse(a[0]) - 1].Actor;
                var sel = pc2.GadgetSelect;
                if (pc2.PlayerInput is BmSDK.BmGame.RPlayerInput rin) rin.bUsingGamepad = true; // no pad in use = keyboard strip
                sel.FadeTime = 5f;
                sel.SelectedColumn = byte.Parse(a[1]);
                sel.SelectedRow = byte.Parse(a[2]);
                if (a.Length > 3) sel.DoubleGadget(sel.SelectedRow, sel.SelectedColumn);
                else sel.GadgetSelected(sel.SelectedRow, sel.SelectedColumn);
                return $"{pc2.GetCurrentGadget()?.Class.Name}";
            }
            // aim <player> [off] | aim <player> quick: the current gadget taken out, put away, quickfired
            case "aim":
            {
                var a = arg.Split(' ');
                var g = ((BmSDK.BmGame.RPlayerController)engine.GamePlayers[int.Parse(a[0]) - 1].Actor).GetCurrentGadget();
                if (a.Length > 1 && a[1] == "off") g.UnequipSelf();
                else if (a.Length > 1) g.QuickFire(false);
                else g.AimGadget();
                return $"{g.Class.Name} aiming={g.bAiming}";
            }
            case "dpad":
            {
                var a = arg.Split(' ');
                var who = int.Parse(a[0]) - 1;
                Characters.SplitScreenGadgets.SelectPlace(who, int.Parse(a[1]));
                return $"{(engine.GamePlayers[who].Actor.Pawn.InvManager as BmSDK.BmGame.RInventoryManager)?.CurrentGadget?.Class.Name}";
            }
            case "inv":
            {
                // inv: each player's inventory chain (class names)
                var sb = new System.Text.StringBuilder();
                for (var p = 0; p < engine.GamePlayers.Count; p++)
                {
                    var pw = engine.GamePlayers[p]?.Actor?.Pawn;
                    var items = new List<string>();
                    for (var it = pw?.InvManager?.InventoryChain; it != null && items.Count < 64; it = it._Inventory)
                        items.Add(it.Class.Name.ToString());
                    sb.AppendLine($"P{p + 1} {pw?.Name} ({items.Count}): {string.Join(", ", items)}");
                }
                return sb.ToString();
            }
            case "kchain":
            {
                // kchain <path part> [depth]: the Kismet op(s) whose path contains <path part>, then what their outputs
                // lead to, <depth> steps (default 4): class, comment, times activated, active, linked variable values.
                var a = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var depth = a.Length > 1 ? int.Parse(a[1]) : 4;
                var roots = Game.FindObjects<SequenceOp>().Where(o => o.IsValid && !o.IsClassDefaultObject
                    && o.GetPathName(null).Contains(a[0], StringComparison.OrdinalIgnoreCase)).Take(5).ToList();
                if (roots.Count == 0) return "no such op";
                var sb = new System.Text.StringBuilder();
                var seen = new HashSet<nint>();
                void Walk(SequenceOp op, int level, string via)
                {
                    var pad = new string(' ', level * 2);
                    var comment = "";
                    try { comment = op.ObjComment.ToString() ?? ""; } catch { }
                    sb.AppendLine($"{pad}{via}{op.Class.Name} {op.Name}{(comment.Length > 0 ? $" '{comment}'" : "")} activated={op.ActivateCount} active={op.bActive}{(level == 0 ? "  " + op.GetPathName(null) : "")}");
                    try
                    {
                        foreach (var vl in op.VariableLinks)
                        {
                            var vals = new List<string>();
                            foreach (var v in vl.LinkedVariables)
                            {
                                if (v == null) continue;
                                vals.Add(v switch
                                {
                                    SeqVar_Bool b => $"{v.Name}={(b.bValue != 0)}",
                                    SeqVar_Int i => $"{v.Name}={i.IntValue}",
                                    SeqVar_Float f => $"{v.Name}={f.FloatValue:0.##}",
                                    SeqVar_Object o => $"{v.Name}={Who(o.ObjValue)}",
                                    _ => $"{v.Class.Name} {v.Name}",
                                });
                            }
                            if (vals.Count > 0) sb.AppendLine($"{pad}    var[{vl.LinkDesc}] {string.Join(", ", vals)}");
                        }
                    }
                    catch { }
                    if (level >= depth || !seen.Add(op.Ptr)) return;
                    foreach (var ol in op.OutputLinks)
                    {
                        if (ol.bDisabled) { sb.AppendLine($"{pad}  ({ol.LinkDesc}: disabled)"); continue; }
                        foreach (var l in ol.Links)
                            if (l.LinkedOp != null) Walk(l.LinkedOp, level + 1, $"--{ol.LinkDesc}--> ");
                    }
                }
                foreach (var r in roots) Walk(r, 0, "");
                return sb.ToString();
            }
            case "kfind":
            {
                // kfind <regex> [max]: Kismet ops whose class, path or comment matches (to find a name for kchain/kfire)
                var a = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var re = new System.Text.RegularExpressions.Regex(a[0], System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                var max = a.Length > 1 ? int.Parse(a[1]) : 40;
                var sb = new System.Text.StringBuilder();
                var n = 0;
                foreach (var op in Game.FindObjects<SequenceOp>())
                {
                    if (!op.IsValid || op.IsClassDefaultObject) continue;
                    var comment = "";
                    try { comment = op.ObjComment.ToString() ?? ""; } catch { }
                    var path = op.GetPathName(null);
                    if (!re.IsMatch(path) && !re.IsMatch(op.Class.Name.ToString()) && !re.IsMatch(comment)) continue;
                    if (++n > max) { sb.AppendLine("..."); break; }
                    sb.AppendLine($"{op.Class.Name} activated={op.ActivateCount} active={op.bActive} {path}{(comment.Length > 0 ? $" '{comment}'" : "")}");
                }
                return sb.Length == 0 ? "none" : sb.ToString();
            }
            case "doors":
            {
                // doors [range]: world-change doors near any player (default 3000), with who may use them
                // (2026-12-13: P2 as Ninja Bruce couldn't open some doors in the Cargo Ship).
                var range = arg.Length > 0 ? float.Parse(arg) : 3000f;
                var sb = new System.Text.StringBuilder();
                var pawns = new List<(int i, RPawnPlayer p)>();
                for (var i = 0; i < engine.GamePlayers.Count; i++)
                {
                    if (engine.GamePlayers[i]?.Actor?.Pawn is RPawnPlayer rp && rp.IsValid) pawns.Add((i, rp));
                }
                foreach (var door in Game.FindObjects<RLevelTransitionDoorBase>())
                {
                    if (!door.IsValid || door.IsClassDefaultObject) continue;
                    var near = pawns.Select(x => (x.i, d: System.Numerics.Vector3.Distance(x.p.Location, door.Location))).ToList();
                    if (near.Count == 0 || near.Min(x => x.d) > range) continue;
                    var who = new List<string>();
                    if (door.bUsableByBatman) who.Add("Batman");
                    if (door.bUsableByNinjaBruce) who.Add("NinjaBruce");
                    if (door.bUsableByDeathStroke) who.Add("Deathstroke");
                    if (door.bUsableByBruceWayne) who.Add("BruceWayne");
                    if (door.bUsableByJoker) who.Add("Joker");
                    if (door.bUsableByBane) who.Add("Bane");
                    if (door.bUsableByCatwoman) who.Add("Catwoman");
                    if (door.bUsableByBmCash) who.Add("BmCash");
                    sb.AppendLine($"{door.Name} ({door.Class.Name}) locked={door.DoorLocked} noInteract={door.bDoNotInteractWith} usableBy=[{string.Join(",", who)}]");
                    foreach (var (i, p) in pawns)
                    {
                        var usable = Safe(() => door.IsDoorUsableBy(p).ToString());
                        sb.AppendLine($"   P{i + 1} {p.Class.Name} {near.First(x => x.i == i).d:0} away usable={usable}");
                    }
                }
                return sb.Length == 0 ? $"no doors within {range}" : sb.ToString();
            }
            case "kvol":
            {
                // kvol <path part>: for RSeqAct_GetNumPawnsInVolume ops matching: their volume, where it is, who is inside
                var sb = new System.Text.StringBuilder();
                foreach (var op in Game.FindObjects<RSeqAct_GetNumPawnsInVolume>())
                {
                    if (!op.IsValid || op.IsClassDefaultObject || !op.GetPathName(null).Contains(arg, StringComparison.OrdinalIgnoreCase)) continue;
                    var vol = op.CheckVolume;
                    sb.Append($"{op.GetPathName(null)} activated={op.ActivateCount} volume={vol?.Name}");
                    if (vol != null)
                    {
                        sb.Append($" at {vol.Location}");
                        for (var p = 0; p < engine.GamePlayers.Count; p++)
                        {
                            var pw = engine.GamePlayers[p]?.Actor?.Pawn;
                            if (pw != null) sb.Append($"  P{p + 1} inside={vol.Encompasses(pw)} dist={System.Numerics.Vector3.Distance(pw.Location, vol.Location):0}");
                        }
                    }
                    sb.AppendLine();
                }
                return sb.Length == 0 ? "none" : sb.ToString();
            }
            case "kfire":
            {
                // kfire <path part> [input]: ForceActivateInput on the single Kismet op whose path contains <path part>
                var a = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var ops = Game.FindObjects<SequenceOp>().Where(o => o.IsValid && !o.IsClassDefaultObject
                    && o.GetPathName(null).Contains(a[0], StringComparison.OrdinalIgnoreCase)).ToList();
                if (ops.Count != 1) return $"{ops.Count} ops match; need exactly 1: {string.Join(", ", ops.Take(5).Select(o => o.GetPathName(null)))}";
                var input = a.Length > 1 ? int.Parse(a[1]) : 0;
                var before = ops[0].ActivateCount;
                ops[0].ForceActivateInput(input);
                ModLog.Write($"Debug: kfire {ops[0].GetPathName(null)} input {input}");
                return $"ForceActivateInput({input}) on {ops[0].GetPathName(null)} (activated was {before}; it runs on the next Kismet update)";
            }
            case "bytecode":
                return Bytecode(arg);
            case "fnraw":
                return FnRaw(arg);
            case "fname":
            {
                // fname <hex index> ...: the names behind FName indexes read from bytecode (e.g. 1A459)
                var sbn = new System.Text.StringBuilder();
                foreach (var h in arg.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    var idx = int.Parse(h, System.Globalization.NumberStyles.HexNumber);
                    sbn.AppendLine($"  {h} = {new FName(idx)}");
                }
                return sbn.ToString();
            }
            case "callraw":
            {
                // callraw <class name part> <Pkg.Class.Func> [hex name index for a first FName parameter]: runs that exact
                // function on the first live object of that class through ProcessEvent and shows the parameter block
                // afterwards (read-only functions only: GetStateName, IsInState...)
                var a = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (a.Length < 2) return "callraw <class part> <Pkg.Class.Func> [hexNameIndex]";
                var obj = Game.FindObjects<GameObject>().FirstOrDefault(g => g.Class.Name.ToString().Contains(a[0], StringComparison.OrdinalIgnoreCase)
                    && !g.Name.ToString().StartsWith("Default__"));
                if (obj == null) return "no object";
                var f = GameObject.StaticFindObjectChecked<Function>(Function.StaticClass(), null, a[1], true);
                if (f == null) return "no function";
                var buf = System.Runtime.InteropServices.Marshal.AllocHGlobal(64);
                try
                {
                    for (var b = 0; b < 64; b++) System.Runtime.InteropServices.Marshal.WriteByte(buf + b, 0);
                    if (a.Length > 2) System.Runtime.InteropServices.Marshal.WriteInt32(buf, int.Parse(a[2], System.Globalization.NumberStyles.HexNumber));
                    var gfType = typeof(GameObject).Assembly.GetType("BmSDK.Framework.GameFunctions")!;
                    var pe = (Delegate)gfType.GetProperty("ProcessEvent", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
                    pe.DynamicInvoke(obj.Ptr, f.Ptr, buf, (nint)0);
                    var hex = string.Join(" ", Enumerable.Range(0, 24).Select(b => System.Runtime.InteropServices.Marshal.ReadByte(buf + b).ToString("X2")));
                    var n0 = System.Runtime.InteropServices.Marshal.ReadInt32(buf);
                    var sf = System.Runtime.InteropServices.Marshal.ReadIntPtr(obj.Ptr + 0x18);
                    return $"{obj.Name} {f.GetPathName(null)} flags={f.FunctionFlags} iNative={f.iNative}: {hex} (first word as name: {new FName(n0)}); word +0x18 = {sf:X}";
                }
                finally
                {
                    System.Runtime.InteropServices.Marshal.FreeHGlobal(buf);
                }
            }
            case "sframe":
            {
                // sframe <class part>: the object's state frame (Rocksteady's StateObject.StateFrame), its first words, and
                // any word that points at a known State/Function/Class (to find which word holds the current state)
                var obj = Game.FindObjects<GameObject>().FirstOrDefault(g => g.Class.Name.ToString().Contains(arg, StringComparison.OrdinalIgnoreCase)
                    && !g.Name.ToString().StartsWith("Default__"));
                if (obj == null) return "no object";
                var sbf = new System.Text.StringBuilder($"{obj.Name}: is StateObject {obj is StateObject}");
                nint frame = obj is StateObject so ? so.StateFrame : System.Runtime.InteropServices.Marshal.ReadIntPtr(obj.Ptr + 0x18);
                sbf.AppendLine($", StateFrame {frame:X}");
                if (frame == 0 || !Readable(frame, 0x60)) return sbf.Append("  frame unreadable").ToString();
                var known = new Dictionary<nint, string>();
                foreach (var f in Game.FindObjects<Field>()) known[f.Ptr] = $"{f.Class.Name}:{f.GetPathName(null)}";
                for (var off = 0; off < 0x60; off += 4)
                {
                    var w = System.Runtime.InteropServices.Marshal.ReadIntPtr(frame + off);
                    sbf.AppendLine($"  +{off:X2} {w:X8}{(known.TryGetValue(w, out var nm) ? "  = " + nm : w == obj.Ptr ? "  = the object itself" : "")}");
                }
                return sbf.ToString();
            }
            case "statename":
            {
                // statename <class name part>: GetStateName() of every live actor whose class name contains it (read only)
                var sbs = new System.Text.StringBuilder();
                foreach (var a in Game.FindObjects<Actor>().Where(a => a.Class.Name.ToString().Contains(arg, StringComparison.OrdinalIgnoreCase)).Take(20))
                {
                    sbs.AppendLine($"  {a.Name}: state {StateNameOf(a)}");
                }
                foreach (var g in Game.FindObjects<GameObject>().Where(g => g is not Actor && g.Class.Name.ToString().Contains(arg, StringComparison.OrdinalIgnoreCase)
                    && !g.Name.ToString().StartsWith("Default__")).Take(20))
                {
                    sbs.AppendLine($"  {g.Name}: state {StateNameOf(g)}");
                }
                return sbs.Length > 0 ? sbs.ToString() : "none";
            }
            case "bytecodeall":
            {
                // bytecodeall <Class> [Class...]: every script function of those loaded classes, with references and raw bytes,
                // into Debug\bytecode_<Class>.txt (for reading a boss's logic offline, e.g. Titan Bane's sight and fake death)
                var sba = new System.Text.StringBuilder();
                s_knownFields = new Dictionary<nint, string>();
                foreach (var kf in Game.FindObjects<Field>()) s_knownFields[kf.Ptr] = $"{kf.Class.Name}:{kf.Name}";
                var allFns = Game.FindObjects<Function>().ToList();
                foreach (var cls in arg.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    // the class's own functions, then those of its states (Outer = the state, whose Outer = the class)
                    var fns = allFns.Where(f => f.Outer?.Name.ToString() == cls || f.Outer?.Outer?.Name.ToString() == cls).ToList();
                    if (fns.Count == 0) { sba.AppendLine($"  {cls}: not loaded"); continue; }
                    var file = new System.Text.StringBuilder();
                    foreach (var f in fns)
                    {
                        var inState = f.Outer?.Name.ToString() != cls;
                        var label = inState ? $"{cls}.{f.Outer?.Name}.{f.Name}" : $"{cls}.{f.Name}";
                        file.AppendLine($"===== {label} flags={f.FunctionFlags} iNative={f.iNative}{(inState ? " (state function)" : "")}");
                        file.AppendLine(BytecodeOf(f, label));
                    }
                    var path = System.IO.Path.Combine(s_dir, $"bytecode_{cls}.txt");
                    System.IO.File.WriteAllText(path, file.ToString());
                    sba.AppendLine($"  {cls}: {fns.Count} functions -> {path}");
                }
                s_knownFields = null;
                return sba.ToString();
            }
            case "fnlist":
            {
                // fnlist <Class>: every script function a loaded class declares (to pick names for bytecode), and its size
                var sbl = new System.Text.StringBuilder();
                foreach (var f in Game.FindObjects<Function>().Where(f => f.Outer?.Name.ToString() == arg))
                {
                    var (_, n) = ScriptOf(f);
                    sbl.AppendLine($"  {f.Outer?.Outer?.Name}.{arg}.{f.Name}  {n} bytes  flags={f.FunctionFlags}");
                }
                return sbl.Length > 0 ? sbl.ToString() : $"{arg}: not loaded (no functions found)";
            }
            case "glass":
            {
                // glass [range]: scene captures (planar reflections, render-to-texture glass/mirrors) within range of a
                // player (default 4000): what they render, whether they're enabled, and how far each player is.
                var range = arg.Length > 0 ? float.Parse(arg, System.Globalization.CultureInfo.InvariantCulture) : 4000f;
                var pawns = new List<(int idx, System.Numerics.Vector3 loc)>();
                for (var p = 0; p < engine.GamePlayers.Count; p++)
                    if (engine.GamePlayers[p]?.Actor?.Pawn is { } pw) pawns.Add((p, pw.Location));
                var sb = new System.Text.StringBuilder();
                var n = 0;
                foreach (var c in Game.FindObjects<SceneCaptureComponent>())
                {
                    if (!c.IsValid || c.IsClassDefaultObject) continue;
                    var owner = c.Owner;
                    if (owner == null || !owner.IsValid) continue;
                    var dists = pawns.Select(x => (x.idx, d: System.Numerics.Vector3.Distance(x.loc, owner.Location))).ToList();
                    if (dists.Count == 0 || dists.Min(x => x.d) > range) continue;
                    n++;
                    sb.AppendLine($"{c.Class.Name} {owner.Name} pkg={owner.GetPathName(null).Split('.')[0]} enabled={c.bCaptureEnabled} rate={c.FrameRate:0.#} maxDist={c.MaxUpdateDist:0} skipOccluded={c.bSkipUpdateIfOwnerOccluded} hidden={owner.bHidden} {string.Join(" ", dists.Select(x => $"toP{x.idx + 1}={x.d:0}"))}");
                }
                return n == 0 ? $"no scene captures within {range:0} of a player" : $"{n} scene capture(s):\r\n{sb}";
            }
            case "mats":
            {
                // mats [range] [regex]: materials on meshes within range of P2 (default 1500) whose material path matches
                // regex (default glass|window|transl|refract|distort|frost). With regex "." every material is listed.
                var a = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                var range = a.Length > 0 ? float.Parse(a[0], System.Globalization.CultureInfo.InvariantCulture) : 1500f;
                var re = new System.Text.RegularExpressions.Regex(a.Length > 1 ? a[1] : "glass|window|transl|refract|distort|frost",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                var center = engine.GamePlayers.Count > 1 ? engine.GamePlayers[1]?.Actor?.Pawn?.Location : p1?.Pawn?.Location;
                if (center == null) return "no pawn";
                var sb = new System.Text.StringBuilder();
                var n = 0;
                foreach (var c in Game.FindObjects<MeshComponent>())
                {
                    if (!c.IsValid || c.IsClassDefaultObject) continue;
                    var b = c.Bounds;
                    var dist = System.Numerics.Vector3.Distance(b.Origin, center.Value) - b.SphereRadius;
                    if (dist > range) continue;
                    var count = 0;
                    try { count = c.GetNumElements(); } catch { }
                    for (var i = 0; i < count; i++)
                    {
                        MaterialInterface? m = null;
                        try { m = c.GetMaterial(i); } catch { }
                        if (m == null) continue;
                        var path = m.GetPathName(null);
                        var parents = new List<string>();
                        for (var mi = m as MaterialInstance; mi?.Parent != null && parents.Count < 4; mi = mi.Parent as MaterialInstance)
                            parents.Add(mi.Parent.GetPathName(null));
                        if (!re.IsMatch(path) && !parents.Any(re.IsMatch)) continue;
                        if (++n > 60) break;
                        var mesh = (c as StaticMeshComponent)?.StaticMesh?.Name.ToString() ?? c.Class.Name.ToString();
                        sb.AppendLine($"dist={dist:0} owner={c.Owner?.Name} mesh={mesh} [{i}] {m.Class.Name} {path}{(parents.Count > 0 ? "  <- " + string.Join(" <- ", parents) : "")}  hidden={c.HiddenGame}");
                    }
                }
                return n == 0 ? $"no matching materials within {range:0} of P2" : sb.ToString();
            }
            case "mfind":
            {
                // mfind <regex>: loaded base materials whose path matches, with blend mode and distortion flag
                var re = new System.Text.RegularExpressions.Regex(arg, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                var sb = new System.Text.StringBuilder();
                foreach (var m in Game.FindObjects<Material>())
                {
                    if (!m.IsValid || m.IsClassDefaultObject) continue;
                    var path = m.GetPathName(null);
                    if (!re.IsMatch(path)) continue;
                    sb.AppendLine($"{path}: blend={m.BlendMode} lighting={m.LightingModel} distortion={m.bUsesDistortion} twoSided={m.TwoSided}");
                }
                return sb.Length == 0 ? "none" : sb.ToString();
            }
            case "mparams":
            {
                // mparams <name part>: parameters of loaded material instances whose path contains <name part>,
                // plus the base material's blend mode and distortion flag
                var sb = new System.Text.StringBuilder();
                foreach (var mi in Game.FindObjects<MaterialInstanceConstant>())
                {
                    if (!mi.IsValid || mi.IsClassDefaultObject) continue;
                    var path = mi.GetPathName(null);
                    if (!path.Contains(arg, StringComparison.OrdinalIgnoreCase)) continue;
                    sb.AppendLine(path);
                    foreach (var s in mi.ScalarParameterValues) sb.AppendLine($"   scalar {s.ParameterName} = {s.ParameterValue}");
                    foreach (var v in mi.VectorParameterValues) sb.AppendLine($"   vector {v.ParameterName} = ({v.ParameterValue.R}, {v.ParameterValue.G}, {v.ParameterValue.B}, {v.ParameterValue.A})");
                    foreach (var t in mi.TextureParameterValues) sb.AppendLine($"   texture {t.ParameterName} = {t.ParameterValue?.Name}");
                    var basem = mi.Parent;
                    while (basem is MaterialInstance pmi) basem = pmi.Parent;
                    if (basem is Material m) sb.AppendLine($"   base {m.Name}: blend={m.BlendMode} lighting={m.LightingModel} usesDistortion={m.bUsesDistortion} oneLayer={m.bUseOneLayerDistortion} twoSided={m.TwoSided}");
                }
                return sb.Length == 0 ? "none" : sb.ToString();
            }
            case "mset":
            {
                // mset <instance name part> <scalar param> <value>: SetScalarParameterValue on every matching instance
                var a = arg.Split(' ');
                var val = float.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture);
                var done = new List<string>();
                foreach (var mi in Game.FindObjects<MaterialInstanceConstant>())
                {
                    if (!mi.IsValid || mi.IsClassDefaultObject || !mi.GetPathName(null).Contains(a[0], StringComparison.OrdinalIgnoreCase)) continue;
                    mi.SetScalarParameterValue(new FName(a[1]), val);
                    done.Add(mi.Name.ToString());
                }
                return $"set {a[1]}={val} on {done.Count}: {string.Join(", ", done.Take(10))}";
            }
            case "msetv":
            {
                // msetv <instance name part> <r> <g> <b> <a> <vector param, may contain spaces>
                var a = arg.Split(' ', 6);
                float F(string s) => float.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
                var col = new BmSDK.GameObject.FLinearColor { R = F(a[1]), G = F(a[2]), B = F(a[3]), A = F(a[4]) };
                var done = new List<string>();
                foreach (var mi in Game.FindObjects<MaterialInstanceConstant>())
                {
                    if (!mi.IsValid || mi.IsClassDefaultObject || !mi.GetPathName(null).Contains(a[0], StringComparison.OrdinalIgnoreCase)) continue;
                    mi.SetVectorParameterValue(new FName(a[5]), col);
                    done.Add(mi.Name.ToString());
                }
                return $"set '{a[5]}' on {done.Count}: {string.Join(", ", done.Take(10))}";
            }
            // ---- menus and map, rewritten for Origins (its map is a screen of the pause menu, PauseMenuMovie) ----
            case "menustate":
            {
                var wi = Game.GetWorldInfo();
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"time={wi?.TimeSeconds:0.##} pauser={wi?.Pauser?.Name} menuOpenBy={Gameplay.SplitScreenMenuInput.MenuOpenBy}");
                for (var p = 0; p < engine.GamePlayers.Count; p++)
                {
                    if (engine.GamePlayers[p]?.Actor is not RPlayerController pc) continue;
                    string Mv(BmSDK.GFxUI.GFxMoviePlayer? m) => m == null ? "-" : $"{m.Name}{(m.bMovieIsOpen ? "" : "(closed)")}";
                    sb.AppendLine($"P{p + 1} pause={Mv(pc.PauseMenuMovie)} error={Mv(pc.GenericErrorMovie)} minigame={Mv(pc.MinigameMovie)} batcom={Mv(pc.BatComMovie)} lobby={Mv(pc.LobbyMovie)} focus='{Safe(() => pc.GetActiveFocusMovie().ToString())}'");
                    var timers = new List<string>();
                    foreach (var tm in pc.Timers) timers.Add($"{tm.FuncName}({tm.Count:0.##}/{tm.Rate:0.##}{(tm.bLoop ? " loop" : "")})");
                    sb.AppendLine($"   timers=[{string.Join(", ", timers)}]");
                    sb.AppendLine($"   lockMap={pc.bLockMap} lockForensics={pc.bLockForensics} mapT={pc.MapOpenTime:0.##} upgT={pc.UpgradesOpenTime:0.##} riddlerT={pc.RiddlerOpenTime:0.##} bioT={pc.BioOpenTime:0.##} pauseDelayed={pc.bPauseDelayed} fullscreenMovie={Safe(() => pc.IsPlayingFullScreenMovie(false).ToString())} cine={pc.bCinematicMode} state={pc.GetStateName()}");
                }
                return sb.ToString();
            }
            case "strtest": // strtest keep|free <count>: makes that much game text, with or without giving it back
            {
                var sa = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var free = sa[0] == "free";
                var many = int.Parse(sa[1]);
                for (var si = 0; si < many; si++)
                {
                    var made = new FString("Memory test text, about forty letters long");
                    if (free) made.Dispose();
                    var world = Game.GetWorldInfo()!.GetMapName(true);
                    if (free) world.TakeText();
                }
                return $"{many} made, {(free ? "given back" : "kept")}; shared texts: {GameText.Kept}";
            }
            case "pads": // pads [real]: 4 simulated controllers (unplugged until "pad <n> in"), or the real ones again; tells the order
                if (arg == "sim") Gameplay.SplitScreenControllerOrder.UseSource(SimPads());
                if (arg == "real") Gameplay.SplitScreenControllerOrder.UseSource(IntPtr.Zero);
                return Gameplay.SplitScreenControllerOrder.Describe();
            case "pad": // pad <0-3> <hex buttons | off | in>: hold these buttons on a simulated controller (0 = let go), unplug it, plug it in
            {
                var pa = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var which = int.Parse(pa[0]);
                var sim = SimPads();
                if (pa[1] is "off" or "in") { System.Runtime.InteropServices.Marshal.WriteInt32(sim, 256 + which * 4, pa[1] == "in" ? 1 : 0); return $"pad {which} {pa[1]}"; }
                var held = Convert.ToUInt16(pa[1], 16);
                System.Runtime.InteropServices.Marshal.WriteInt16(sim, 512 + which * 16 + 4, unchecked((short)held));
                System.Runtime.InteropServices.Marshal.WriteInt32(sim, 512 + which * 16, System.Runtime.InteropServices.Marshal.ReadInt32(sim, 512 + which * 16) + 1);
                return $"pad {which} holds {held:X}";
            }
            case "stress":
            {
                var st = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return global::Etkramer.SplitScreen.World.MenuStress.Start(st.Length > 0 ? int.Parse(st[0]) : 60, st.Length > 1 ? int.Parse(st[1]) : 1);
            }
            case "newslot":
            {
                // newslot <1-4>: on the save slot screen, what the game does for an EMPTY slot (new blank game in memory, that slot
                // active, on to the main menu). The first autosave then writes that slot: back the saves up first.
                var screen = Game.FindObjects<BmSDK.BmScript.RGFxMovieUI_SaveSlotSelect>().FirstOrDefault(s => s.IsValid && !s.IsClassDefaultObject);
                if (screen == null || engine.GamePlayers[0]?.Actor is not RPlayerController owner) return "the save slot screen is not up";
                screen.CreateNewEmptyGame();
                owner.Live_SetActiveSave(int.Parse(arg));
                screen.TransitionForwards(new FString("FE_MainMenu"), true);
                return "ok";
            }
            case "menus":
            case "menuclick":
            case "menucall":
            {
                // 2026-12-17 (driving the front end without a pad): menus = every live menu movie (RGFxMovieUI_*);
                // menuclick <class> <id> = that menu's OnClicked(id), as a button press (the mod's own redirects run);
                // menucall <class> <method> [int|bool args...] = any method on it
                // Tested 2026-12-17: menuclick RGFxMovieUI_PressStart 0 works (goes to the save slot screen);
                // menuclick RGFxMovieUI_SaveSlotSelect 0 CRASHED the game (closed, nothing logged): don't call it.
                var types = typeof(RPlayerController).Assembly.GetTypes()
                    .Where(t => t.Name.StartsWith("RGFxMovieUI", StringComparison.Ordinal) || t.Name.StartsWith("GFxMovieUI", StringComparison.Ordinal)).ToList();
                var find = typeof(Game).GetMethods().First(m => m.Name == "FindObjects" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
                IEnumerable<object> Live(Type t)
                {
                    var r = find.MakeGenericMethod(t).Invoke(null, null) as System.Collections.IEnumerable;
                    if (r == null) yield break;
                    foreach (var o in r)
                    {
                        if (o != null && o.GetType() == t && (o.GetType().GetProperty("IsValid")?.GetValue(o) as bool? ?? true)) yield return o;
                    }
                }
                if (parts[0] == "menus")
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (var t in types)
                    {
                        try
                        {
                            var n = Live(t).Count();
                            if (n > 0) sb.AppendLine($"{t.Name} x{n}");
                        }
                        catch
                        {
                        }
                    }
                    return sb.Length == 0 ? "no menu movies" : sb.ToString();
                }
                var a = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (a.Length < 2) return "usage: menuclick <class> <id> | menucall <class> <method> [args]";
                var type = types.FirstOrDefault(t => t.Name.Equals(a[0], StringComparison.OrdinalIgnoreCase));
                if (type == null) return $"no type {a[0]}";
                var objs = Live(type).Where(o => o.GetType().GetProperty("bMovieIsOpen")?.GetValue(o) as bool? ?? true).ToList(); // closed ones linger until the next cleanup
                if (objs.Count == 0) return $"no live {type.Name}";
                var method = parts[0] == "menuclick" ? "OnClicked" : a[1];
                var raw = parts[0] == "menuclick" ? a.Skip(1).ToArray() : a.Skip(2).ToArray();
                var outp = new System.Text.StringBuilder();
                foreach (var o in objs)
                {
                    var m = o.GetType().GetMethods().FirstOrDefault(x => x.Name == method && x.GetParameters().Length == raw.Length);
                    if (m == null) { outp.AppendLine($"{type.Name} has no {method}/{raw.Length}"); continue; }
                    var args = m.GetParameters().Select((p, k) => p.ParameterType == typeof(bool) ? (object)bool.Parse(raw[k])
                        : p.ParameterType == typeof(int) ? int.Parse(raw[k])
                        : p.ParameterType == typeof(float) ? float.Parse(raw[k], System.Globalization.CultureInfo.InvariantCulture)
                        : p.ParameterType == typeof(FString) ? new FString(raw[k]) : (object)raw[k]).ToArray();
                    var res = m.Invoke(o, args);
                    outp.AppendLine($"{type.Name}.{method}({string.Join(",", raw)}) => {res}");
                }
                return outp.ToString();
            }
            case "back":
            case "openmap":
            {
                // back [p] / openmap [p]: what pressing Back does for that player (default P1): the checks, then
                // OpenLevelUpOrMap (P2-P4's goes through the mod's redirect, which opens it on P1's controller)
                var pc = engine.GamePlayers[arg.Length > 0 ? int.Parse(arg) : 0]?.Actor as RPlayerController;
                if (pc == null) return "no such player";
                var checks = $"lockMap={pc.bLockMap} combat={Safe(() => pc.IsInCombat(false).ToString())} loading={Safe(() => pc.IsCurrentlyLoadingLevels().ToString())} fullscreenMovie={Safe(() => pc.IsPlayingFullScreenMovie(false).ToString())} cine={pc.bCinematicMode} | ";
                pc.OpenLevelUpOrMap();
                var p1pc = p1 as RPlayerController;
                return checks + $"after: P1 pause={p1pc?.PauseMenuMovie?.Name} this pause={pc.PauseMenuMovie?.Name} pauser={Game.GetWorldInfo()?.Pauser?.Name}";
            }
            case "openpause":
            {
                // openpause <player> [screen]: OpenPauseMovie(screen) on that player (screen names: see "MenuInput:
                // OpenPauseMovie(...)" lines in the mod log)
                var a = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                var pc = engine.GamePlayers[a.Length > 0 ? int.Parse(a[0]) : 0]?.Actor as RPlayerController;
                if (pc == null) return "no such player";
                pc.OpenPauseMovie(new FString(a.Length > 1 ? a[1] : ""), false);
                return $"pause={pc.PauseMenuMovie?.Name} pauser={Game.GetWorldInfo()?.Pauser?.Name}";
            }
            case "closemap":
            case "closeall":
            {
                // closemap [player] / closeall: close the pause menu (map included) on that player, or every player
                // that has one, then the error box
                var sb = new System.Text.StringBuilder();
                for (var p = 0; p < engine.GamePlayers.Count; p++)
                {
                    if (arg.Length > 0 && p != int.Parse(arg)) continue;
                    if (engine.GamePlayers[p]?.Actor is not RPlayerController pc) continue;
                    var had = pc.PauseMenuMovie?.Name.ToString();
                    if (had != null)
                    {
                        pc.ClosePauseMovie(false, false);
                        sb.AppendLine($"P{p + 1} closed pause menu {had} (now {pc.PauseMenuMovie?.Name})");
                    }
                    if (parts[0] == "closeall" && pc.GenericErrorMovie is { } err && err.bMovieIsOpen)
                    {
                        err.Close(false);
                        sb.AppendLine($"P{p + 1} closed error box {err.Name}");
                    }
                }
                return sb.Length == 0 ? "nothing open" : sb.ToString();
            }
            case "unpause":
            {
                var wi = Game.GetWorldInfo();
                var steps = new List<string> { $"pauser={wi?.Pauser?.Name}" };
                if (wi?.Pauser == null) return "not paused";
                Game.GetGameInfo().ClearPause();
                steps.Add($"ClearPause -> {wi.Pauser?.Name}");
                for (var p = 0; p < engine.GamePlayers.Count && wi.Pauser != null; p++)
                {
                    engine.GamePlayers[p]?.Actor?.SetPause(false);
                    steps.Add($"P{p + 1}.SetPause(false) -> {wi.Pauser?.Name}");
                }
                if (wi.Pauser != null)
                {
                    wi.Pauser = null;
                    steps.Add("Pauser=null");
                }
                var result = string.Join("; ", steps);
                ModLog.Write($"Debug: unpause: {result}");
                return result;
            }
            case "realup":
                return "realup: Asylum-only (Origins has no separate upgrades screen call); use back or openpause";
            case "swap":
            case "flip":
            case "hidehint":
            case "anytime":
                return $"{parts[0]}: Asylum-only, not in the Origins mod";
        }
        return "unknown command";
    }

    private static string Safe(Func<string?> f)
    {
        try
        {
            return f() ?? "";
        }
        catch (Exception e)
        {
            return $"({e.GetType().Name})";
        }
    }

    // "P1".."P4" for a player's controller or pawn, else the object's name.
    private static string Who(GameObject? o)
    {
        if (o == null)
        {
            return "none";
        }
        var engine = Game.GetEngine();
        for (var i = 0; i < engine.GamePlayers.Count; i++)
        {
            var pc = engine.GamePlayers[i]?.Actor;
            if (pc != null && (pc.Ptr == o.Ptr || (pc.Pawn != null && pc.Pawn.Ptr == o.Ptr)))
            {
                return $"P{i + 1}";
            }
        }
        return o.Name.ToString();
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MemInfo
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public nint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern nint VirtualQuery(nint address, out MemInfo info, nint length);

    // Whether [p, p+len) is committed, readable memory (a bad read here would crash the game, not throw).
    private static bool Readable(nint p, int len)
    {
        if (p == 0 || len <= 0)
        {
            return false;
        }
        if (VirtualQuery(p, out var mi, System.Runtime.InteropServices.Marshal.SizeOf<MemInfo>()) == 0)
        {
            return false;
        }
        const uint Commit = 0x1000;
        const uint ReadMask = 0x02 | 0x04 | 0x08 | 0x20 | 0x40 | 0x80; // READONLY..EXECUTE_WRITECOPY
        return mi.State == Commit && (mi.Protect & ReadMask) != 0 && (mi.Protect & 0x100) == 0 // not PAGE_GUARD
               && (long)p + len <= (long)mi.BaseAddress + (long)mi.RegionSize;
    }

    private static int s_scriptOffset = -1;

    // Object.GetStateName() through the SDK's raw call (no parameters; the FName return value is the whole 8-byte block)
    internal static unsafe string StateNameOf(GameObject o)
    {
        var parms = stackalloc byte[32];
        for (var b = 0; b < 32; b++) parms[b] = 0;
        o.CallFunctionRaw("GetStateName", parms);
        return new FName(*(int*)parms).ToString() + (*(int*)(parms + 4) is var n && n > 0 ? $"_{n - 1}" : "");
    }

    // The script bytecode array of a function. Asylum's UFunction has it at +0x48; Origins' layout may differ, so the
    // offset is found once: the first TArray in the object (from +0x30) whose bytes end in EX_EndOfScript (0x53).
    private static (nint data, int num) ScriptOf(Function fn)
    {
        // Origins (found 2026-12-13 with fnraw + a memory read of ResetForensicPP): the script pointer is at +0x44, and
        // +0x48 holds two 16-bit sizes (0x02C302C3 = 707 bytes, twice), not a 32-bit count/max; the code doesn't end
        // in 0x53. So read that first.
        {
            var at = fn.Ptr + 0x44;
            if (Readable(at, 8))
            {
                var data = System.Runtime.InteropServices.Marshal.ReadIntPtr(at);
                var sizes = System.Runtime.InteropServices.Marshal.ReadInt32(at + IntPtr.Size);
                var num = sizes & 0xFFFF;
                var max = (sizes >> 16) & 0xFFFF;
                if (num > 0 && num <= max && Readable(data, num))
                {
                    s_scriptOffset = 0x44;
                    return (data, num);
                }
            }
        }
        int[] offsets = s_scriptOffset >= 0 ? new[] { s_scriptOffset } : Enumerable.Range(0, 40).Select(i => 0x30 + i * 4).ToArray();
        foreach (var off in offsets)
        {
            var at = fn.Ptr + off;
            if (!Readable(at, 12)) continue;
            var data = System.Runtime.InteropServices.Marshal.ReadIntPtr(at);
            var num = System.Runtime.InteropServices.Marshal.ReadInt32(at + IntPtr.Size);
            var max = System.Runtime.InteropServices.Marshal.ReadInt32(at + IntPtr.Size + 4);
            if (num <= 0 || num > max || max > 1 << 20 || !Readable(data, num)) continue;
            if (System.Runtime.InteropServices.Marshal.ReadByte(data + num - 1) != 0x53) continue;
            s_scriptOffset = off;
            return (data, num);
        }
        // fallback: the array right after PropertiesSize (+0x44 in Origins), whatever its last byte (not cached)
        {
            var at = fn.Ptr + 0x44;
            if (Readable(at, 12))
            {
                var data = System.Runtime.InteropServices.Marshal.ReadIntPtr(at);
                var num = System.Runtime.InteropServices.Marshal.ReadInt32(at + IntPtr.Size);
                var max = System.Runtime.InteropServices.Marshal.ReadInt32(at + IntPtr.Size + 4);
                if (num > 0 && num <= max && max <= 1 << 20 && Readable(data, num))
                {
                    if (s_scriptOffset < 0) s_scriptOffset = 0x44;
                    return (data, num);
                }
            }
        }
        return (0, 0);
    }

    // fnraw <Package.Class.Function>: the function object's words from +0x30 to +0x6C, and each place that looks like a
    // TArray (pointer, count, max) with its first/last bytes, to find where Origins keeps the script code.
    // 2026-12-13: bytecode found none on several functions. Origins' Struct: SuperStruct +0x38, Children +0x3C,
    // PropertiesSize +0x40, FunctionFlags +0x6C (Asylum: PropertiesSize +0x44, script +0x48), so +0x44 is expected.
    private static string FnRaw(string arg)
    {
        var fn = GameObject.StaticFindObjectChecked<Function>(Function.StaticClass(), null, arg, true);
        if (fn == null) return "no such function";
        var sb = new System.Text.StringBuilder($"{arg} at {fn.Ptr:X} flags={fn.FunctionFlags} iNative={fn.iNative}{Environment.NewLine}");
        for (var off = 0x30; off <= 0x6C; off += 4)
        {
            var at = fn.Ptr + off;
            if (!Readable(at, 12)) { sb.AppendLine($"  +{off:X2} unreadable"); continue; }
            var w = System.Runtime.InteropServices.Marshal.ReadInt32(at);
            var num = System.Runtime.InteropServices.Marshal.ReadInt32(at + 4);
            var max = System.Runtime.InteropServices.Marshal.ReadInt32(at + 8);
            var line = $"  +{off:X2} {w:X8}";
            if (w != 0 && num > 0 && num <= max && max < 1 << 20 && Readable((nint)w, num))
            {
                var first = System.Runtime.InteropServices.Marshal.ReadByte((nint)w);
                var last = System.Runtime.InteropServices.Marshal.ReadByte((nint)w + num - 1);
                line += $"  TArray? num={num} max={max} first={first:X2} last={last:X2}";
            }
            sb.AppendLine(line);
        }
        return sb.ToString();
    }

    // bytecode <Package.Class.Function>: rough listing of a script function's references, in order: objects it points
    // at (properties, final functions, classes) and names after 0x1B (virtual calls). There is no decompiled source for
    // Origins' scripts, so this is how to see what a function reads and calls (e.g. which controller a move listens to).
    private static Dictionary<nint, string>? s_knownFields; // reused by bytecodeall (building it takes seconds)

    private static string Bytecode(string arg)
    {
        // 2026-12-17: also accepts Class.Function (the SDK namespace, e.g. BmScript, is not always the package name)
        Function? fn = null;
        try { fn = GameObject.StaticFindObjectChecked<Function>(Function.StaticClass(), null, arg, true); } catch { }
        if (fn == null)
        {
            var parts = arg.Split('.');
            if (parts.Length >= 2)
            {
                var cls = parts[^2];
                var fname = parts[^1];
                fn = Game.FindObjects<Function>().FirstOrDefault(f => f.Name.ToString() == fname && f.Outer?.Name.ToString() == cls);
            }
        }
        if (fn == null) return "no such function (use Package.Class.Function or Class.Function, e.g. RPlayerController.OpenLevelUpOrMap)";
        return BytecodeOf(fn, $"{fn.Outer?.Outer?.Name}.{fn.Outer?.Name}.{fn.Name}");
    }

    private static string BytecodeOf(Function fn, string arg)
    {
        var (data, num) = ScriptOf(fn);
        if (data == 0) return $"{arg}: no script bytecode found (native function, or the layout wasn't recognised)";
        var known = s_knownFields;
        if (known == null)
        {
            known = new Dictionary<nint, string>();
            foreach (var f in Game.FindObjects<Field>()) known[f.Ptr] = $"{f.Class.Name}:{f.Name}";
        }
        var sb = new System.Text.StringBuilder($"{arg}: {num} bytes (script array at +0x{s_scriptOffset:X}){Environment.NewLine}");
        for (var i = 1; i + 4 <= num; i++)
        {
            var b = System.Runtime.InteropServices.Marshal.ReadByte(data + i);
            var v = (nint)System.Runtime.InteropServices.Marshal.ReadInt32(data + i);
            if (known.TryGetValue(v, out var nm)) { sb.AppendLine($"  @{i - 1:X3} op={System.Runtime.InteropServices.Marshal.ReadByte(data + i - 1):X2} {nm}"); i += 3; continue; }
            if (b == 0x1B && i + 5 <= num)
            {
                var idx = System.Runtime.InteropServices.Marshal.ReadInt32(data + i + 1);
                if (idx > 0 && idx < 300000) { sb.AppendLine($"  @{i:X3} call {new FName(idx)}"); i += 8; }
            }
        }
        // 2026-12-17: the raw bytes too (for decoding the logic offline, e.g. the Firefly ride's long/short choice)
        sb.AppendLine("  raw:");
        for (var r = 0; r < num; r += 16)
        {
            var hex = new System.Text.StringBuilder();
            for (var j = r; j < Math.Min(num, r + 16); j++) hex.Append($"{System.Runtime.InteropServices.Marshal.ReadByte(data + j):X2} ");
            sb.AppendLine($"  {r:X4}: {hex}");
        }
        return sb.ToString();
    }

    // Every HUD movie field on the controller that holds a live movie (found by type, so it works whatever Origins
    // names them).
    private static List<BmSDK.GFxUI.GFxMoviePlayer> HudMovies(RPlayerController? pc)
    {
        var list = new List<BmSDK.GFxUI.GFxMoviePlayer>();
        if (pc == null)
        {
            return list;
        }
        foreach (var prop in pc.GetType().GetProperties())
        {
            if (!typeof(BmSDK.GFxUI.GFxMoviePlayer).IsAssignableFrom(prop.PropertyType) || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }
            try
            {
                if (prop.GetValue(pc) is BmSDK.GFxUI.GFxMoviePlayer m && m.IsValid && m.pMovie != 0 && !list.Any(x => x.Ptr == m.Ptr))
                {
                    list.Add(m);
                }
            }
            catch
            {
            }
        }
        return list;
    }

    private static BmSDK.GFxUI.GFxMoviePlayer? PickMovie(RPlayerController? pc, string namePart) =>
        HudMovies(pc).FirstOrDefault(m => m.Name.ToString().Contains(namePart, StringComparison.OrdinalIgnoreCase)
            || m.Class.Name.ToString().Contains(namePart, StringComparison.OrdinalIgnoreCase));
}
