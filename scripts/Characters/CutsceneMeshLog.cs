using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.Characters;

// Diagnostics for the cutscene model (P2's Deathstroke model on the cutscene Batman, maskless and unrigged), at the level
// used to find the stand-in bug on 2026-12-09. Log only, changes nothing. Lines start "Cutscene:".
//  - start/end: when a player's controller enters or leaves cinematic mode: both players' characters, meshes, hidden.
//  - parts:     while any player is in a cutscene (and 5 s after), every 250 ms, each part (skeletal mesh component) of each
//               cutscene stand-in (RCinematicPlayerCharacter) and of any other actor wearing one of P2's meshes: mesh,
//               part hidden, actor hidden. Logged only when a part changes, so a mesh the game puts back after the mod's
//               swap shows as a new line.
//  - WARNING:   a visible actor (not P2's own character) wearing P2's mesh during a cutscene.
// The before/after meshes at BeginAnimControl are logged by SplitScreenCharacter's hook through Snapshot().
// Option cutscene_log = true. Capped at 600 lines per session.
[Script]
public sealed class CutsceneMeshLog : Script
{
    private static int s_lines;
    private static readonly bool[] s_wasCine = new bool[4];
    private static long s_activeUntil;
    private static long s_next;
    private static long s_nextFind;
    private static readonly List<Actor> s_watch = new();
    private static readonly Dictionary<string, string> s_lastState = new();
    private static readonly HashSet<string> s_warned = new();

    internal static void Log(string msg)
    {
        if (s_lines++ < ModLog.Cap(600))
        {
            ModLog.Write("Cutscene: " + msg);
        }
    }

    private static bool On()
    {
        try
        {
            return !SplitScreen.Instance.Options.TryGetValue("cutscene_log", out var v) || Convert.ToBoolean(v);
        }
        catch
        {
            return true;
        }
    }

    private static string Leaf(object? o)
    {
        var s = o?.ToString() ?? "null";
        var dot = s.LastIndexOf('.');
        return dot >= 0 ? s[(dot + 1)..] : s;
    }

    // All skeletal meshes on an actor: "Head=Batman_Head(hidden)".
    internal static string Snapshot(Actor? a)
    {
        if (a == null)
        {
            return "none";
        }
        var parts = new List<string>();
        try
        {
            foreach (var comp in a.AllComponents)
            {
                if (comp is SkeletalMeshComponent smc)
                {
                    parts.Add(Leaf(smc.SkeletalMesh) + (smc.HiddenGame ? "(hidden)" : ""));
                }
            }
        }
        catch (Exception e)
        {
            parts.Add($"read failed {e.GetType().Name}");
        }
        return $"[{string.Join(", ", parts)}]{(a.bHidden ? " actorHidden" : "")}";
    }

    private static HashSet<string> P2Meshes()
    {
        // P2's own model only: gear both players wear (the zip line) isn't "P2's".
        var e = Game.GetEngine();
        var p1 = e.GamePlayers[0]?.Actor?.Pawn;
        var p2 = e.GamePlayers.Count > 1 ? e.GamePlayers[1]?.Actor?.Pawn : null;
        if (p1 == null || p2 == null || !SplitScreenCharacter.P2OwnMeshes(p1, p2, out var set, out _, out _))
        {
            return new HashSet<string>();
        }
        return set;
    }

    public override void OnEnterGame()
    {
        base.OnEnterGame();
        s_watch.Clear();
        s_lastState.Clear();
        Array.Clear(s_wasCine);
    }

    public override void OnTick()
    {
        base.OnTick();
        var now = Environment.TickCount64;
        if (now < s_next || !ModLog.Enabled || !On() || s_lines >= 600)
        {
            return;
        }
        s_next = now + 250;
        try
        {
            var e = Game.GetEngine();
            var any = false;
            for (var i = 0; i < e.GamePlayers.Count && i < 4; i++)
            {
                var pc = e.GamePlayers[i]?.Actor;
                var cine = pc != null && pc.IsValid && pc.bCinematicMode;
                any |= cine;
                if (cine != s_wasCine[i])
                {
                    s_wasCine[i] = cine;
                    var who = new List<string>();
                    for (var j = 0; j < e.GamePlayers.Count && j < 4; j++)
                    {
                        var pawn = e.GamePlayers[j]?.Actor?.Pawn;
                        who.Add($"P{j + 1} {pawn?.GetType().Name ?? "no pawn"} {Snapshot(pawn)}");
                    }
                    Log($"P{i + 1} cinematic {(cine ? "started" : "ended")} | {string.Join(" | ", who)}");
                }
            }
            if (any)
            {
                s_activeUntil = now + 5000;
            }
            if (now > s_activeUntil)
            {
                return;
            }

            var p2Meshes = P2Meshes();
            var p2Pawn = e.GamePlayers.Count > 1 ? e.GamePlayers[1]?.Actor?.Pawn : null;
            if (now >= s_nextFind)
            {
                s_nextFind = now + 2000;
                s_watch.Clear();
                foreach (var s in Game.FindObjects<RCinematicPlayerCharacter>())
                {
                    if (s != null && s.IsValid && !s.ToString()!.Contains("Default__"))
                    {
                        s_watch.Add(s);
                    }
                }
                if (p2Meshes.Count > 0)
                {
                    foreach (var smc in Game.FindObjects<SkeletalMeshComponent>())
                    {
                        if (smc == null || !smc.IsValid || smc.SkeletalMesh == null || smc.ToString()!.Contains("Default__") ||
                            !p2Meshes.Contains(smc.SkeletalMesh.ToString()!))
                        {
                            continue;
                        }
                        var owner = smc.Owner;
                        if (owner != null && !ReferenceEquals(owner, p2Pawn) && !s_watch.Contains(owner))
                        {
                            s_watch.Add(owner);
                        }
                    }
                }
            }

            foreach (var a in s_watch)
            {
                if (a == null || !a.IsValid)
                {
                    continue;
                }
                foreach (var comp in a.AllComponents)
                {
                    if (comp is not SkeletalMeshComponent smc)
                    {
                        continue;
                    }
                    var mesh = smc.SkeletalMesh?.ToString() ?? "null";
                    var isP2 = p2Meshes.Contains(mesh);
                    var state = $"mesh={Leaf(smc.SkeletalMesh)}{(isP2 ? " (P2's)" : "")} hidden={smc.HiddenGame} actorHidden={a.bHidden}";
                    var key = smc.ToString()!;
                    if (!s_lastState.TryGetValue(key, out var old) || old != state)
                    {
                        s_lastState[key] = state;
                        Log($"part {a.GetType().Name} {Leaf(a)} {comp.GetType().Name}: {state}{(old != null ? $" (was {old})" : "")}");
                    }
                    if (isP2 && !a.bHidden && !smc.HiddenGame && s_warned.Add($"{a}|{mesh}"))
                    {
                        Log($"WARNING {a.GetType().Name} {Leaf(a)} is ON SCREEN wearing P2's {Leaf(smc.SkeletalMesh)}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log($"tick failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
