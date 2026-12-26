using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.Characters;

// Chooses which character each extra player uses, from [options] players in mod.toml.
//
// players = []                                   every extra player is a second Batman with all of P1's gadgets
// players = [["Playable_Robin_SF", "Std"]]       P2 is Robin (one row per extra player; the last row repeats if there are more players)
//
// Each row is [package name, mesh suffix]. The package name is the character's "Playable_X" package; a trailing "_SF"
// is accepted and ignored, so "Playable_Robin_SF" and "Playable_Robin" mean the same thing. The mesh is
// "<character>_<suffix>", e.g. Playable_Robin_Std.
[Script]
public class SplitScreenCharacter : Script
{
    private static bool s_loaded;
    private static readonly List<(string Character, string Mesh)> s_rows = new();

    private static string Normalize(string name)
    {
        name = name.Trim();
        if (name.EndsWith(".upk", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }
        if (name.EndsWith("_SF", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^3];
        }
        return name;
    }

    private static void Load()
    {
        if (s_loaded)
        {
            return;
        }
        s_loaded = true;

        try
        {
            var options = SplitScreen.Instance.Options;
            if (!options.TryGetValue("players", out var v) || v is not TomlArray rows)
            {
                return;
            }

            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i] is not TomlArray row || row.Count < 1)
                {
                    continue;
                }
                var character = Normalize(Convert.ToString(row[0]) ?? "");
                if (character.Length == 0)
                {
                    continue;
                }
                var suffix = row.Count > 1 ? (Convert.ToString(row[1]) ?? "").Trim() : "Std";
                if (suffix.Length == 0)
                {
                    suffix = "Std";
                }
                s_rows.Add((character, $"{character}_{suffix}"));
                ModLog.Write($"Characters: players row {i}: CharacterName='{character}' MeshName='{character}_{suffix}'");
            }
        }
        catch (Exception e)
        {
            ModLog.Write($"Characters: could not read 'players' ({e.GetType().Name}: {e.Message}); extra players stay Batman");
            s_rows.Clear();
        }
    }

    // TEST (user 2026-12-12: "set p3/4 to deathstroke for testing"): option p3_p4_test_character names the character
    // P3 and P4 use (e.g. "Playable_DeathStroke_SF", standard skin), ahead of the players rows. "" = off.
    private static (string Character, string Mesh)? TestRow()
    {
        try
        {
            if (SplitScreen.Instance.Options.TryGetValue("p3_p4_test_character", out var v) && Normalize(Convert.ToString(v) ?? "") is { Length: > 0 } c)
            {
                return (c, $"{c}_Std");
            }
        }
        catch
        {
        }
        return null;
    }

    // True when mod.toml names at least one character for the extra players, or one was picked in the menu.
    internal static bool CustomCharacterOn()
    {
        Load();
        return s_rows.Count > 0 || TestRow() != null || SplitScreenCharacterSelect.TryGetCharacter(1, out _, out _)
            || SplitScreenCharacterSelect.TryGetCharacter(2, out _, out _) || SplitScreenCharacterSelect.TryGetCharacter(3, out _, out _);
    }

    // Row for extra player k (1-based slot). Each of P2-P4 uses their own menu pick (p2/p3/p4_character.txt) when there is
    // one, then (P3, P4) the test character, else mod.toml.
    private static (string Character, string Mesh) RowFor(int slot)
    {
        if (slot >= 1 && slot <= 3 && SplitScreenCharacterSelect.TryGetCharacter(slot, out var c, out var m))
        {
            return (c, m);
        }
        if (slot >= 2 && TestRow() is { } test)
        {
            return test; // P3, P4 (test)
        }
        if (s_rows.Count == 0)
        {
            // only a menu pick exists: extra players past P2 use it too
            SplitScreenCharacterSelect.TryGetP2Character(out c, out m);
            return (c, m);
        }
        return s_rows[Math.Min(slot - 1, s_rows.Count - 1)];
    }

    internal static void LogSlots(RGameRI gri, string where)
    {
        for (var i = 0; i < 8; i++)
        {
            try
            {
                var slot = gri.PlayerCharacters[i];
                ModLog.Write($"Characters[{where}] slot {i}: CharacterName='{slot.CharacterName}' MeshName='{slot.MeshName}'");
            }
            catch (Exception e)
            {
                ModLog.Write($"Characters[{where}] slot {i}: unreadable ({e.GetType().Name})");
            }
        }
    }

    [ScriptComponent(AutoAttach = true)]
    class GameRIComponent : ScriptComponent<RGameRI>
    {
        [ComponentRedirect(nameof(RGameRI.PreBeginPlay))]
        public void PreBeginPlay()
        {
            Owner.PreBeginPlay();

            if (CustomCharacterOn())
            {
                SplitScreenCharacterSelect.LoadP2Packages();

                // Slot 0 is P1. Extra player k (slot k) uses row k-1; players past the last row reuse the last row.
                for (var i = 1; i < 8; i++)
                {
                    var (character, mesh) = RowFor(i);
                    Owner.PlayerCharacters[i] = new RGameRI.FLoadedPlayerCharacter()
                    {
                        CharacterName = character,
                        MeshName = mesh,
                    };
                }
            }

            LogSlots(Owner, "PreBeginPlay");
            s_gameRI = Owner;
            s_skinFailures = 0;
        }
    }

    // Ported from the Arkham City mod. The game can load a different skin into P2's slot than the MeshName we wrote (for a
    // Batman pick it loads P1's story suit: all Batman slots share it). Once the game has loaded the slot, swap the slot's skin
    // data for the picked one. Only while P2 has no pawn: the pawn builds its mesh from the slot when it spawns, and swapping
    // under a live pawn crashed City.
    private static RGameRI? s_gameRI;
    // Per extra player (index 1 = P2, 2 = P3, 3 = P4): the picked skin, held so it is not garbage collected.
    private static readonly RAddContentPlayerCharacterMesh?[] s_skinData = new RAddContentPlayerCharacterMesh?[4];
    private static readonly string?[] s_skinMeshName = new string?[4];
    private static int s_skinFailures;
    private static readonly HashSet<int> s_loggedLivePawnSkip = new();

    private static RAddContentPlayerCharacterMesh? SkinFor(int player, string mesh)
    {
        if (s_skinData[player] == null || !s_skinData[player]!.IsValid
            || !string.Equals(s_skinMeshName[player], mesh, StringComparison.OrdinalIgnoreCase))
        {
            Game.LoadPackage($"{mesh}_SF");
            s_skinData[player] = Game.FindObject<RAddContentPlayerCharacterMesh>($"{mesh}.{mesh}");
            s_skinMeshName[player] = mesh;
        }
        return s_skinData[player];
    }

    private static void ApplyP2Skin()
    {
        if (s_gameRI == null || s_skinFailures >= 3 || !s_gameRI.IsValid)
        {
            return;
        }
        var players = Math.Min(Game.GetEngine().GamePlayers.Count, 4);
        for (var player = 1; player < players; player++)
        {
            ApplySkin(player);
        }
    }

    private static void ApplySkin(int player)
    {
        try
        {
            if (!SplitScreenCharacterSelect.TryGetCharacter(player, out var pickedName, out var pickedMesh))
            {
                return;
            }

            var slot = s_gameRI!.PlayerCharacters[player];
            if (!string.Equals(slot.CharacterName.ToString(), pickedName, StringComparison.OrdinalIgnoreCase)
                || slot.MeshData == null) // the game has not loaded the slot yet
            {
                return;
            }

            var skin = SkinFor(player, pickedMesh);
            if (skin == null)
            {
                s_skinFailures++;
                ModLog.Write($"Character: P{player + 1} skin {pickedMesh} not found after loading {pickedMesh}_SF");
                return;
            }
            if (ReferenceEquals(slot.MeshData, skin))
            {
                return; // already the pick
            }

            if (Game.GetPlayerPawn(player) != null)
            {
                if (s_loggedLivePawnSkip.Add(player))
                {
                    ModLog.Write($"Character: P{player + 1} slot skin differs while P{player + 1} is spawned; not swapping to {pickedMesh} until the next load");
                }
                return;
            }
            s_loggedLivePawnSkip.Remove(player);

            slot.MeshName = pickedMesh;
            slot.MeshData = skin;
            s_gameRI.PlayerCharacters[player] = slot;
            ModLog.Write($"Character: P{player + 1} skin set to {pickedMesh}");
        }
        catch (Exception e)
        {
            s_skinFailures++;
            ModLog.Write($"Character: P{player + 1} skin swap failed: {e.GetType().Name}: {e.Message}");
        }
    }
    public override void OnTick()
    {
        base.OnTick();
        ApplyP2Skin();
        SwapHiddenStandInMeshes();
    }

    // Cutscenes play the player with a stand-in (RCinematicBatman, an RCinematicPlayerCharacter), not the player's pawn. In
    // split-screen the game gives the stand-in P2's skin in native code (Deathstroke's head and body under Batman's cape:
    // the "morphed" body, 2026-12-08). Fixed by setting the stand-in's head/body meshes back to P1's with SetSkeletalMesh,
    // matched by name suffix (DeathStroke_Body -> Batman_Body):
    //  - every frame, on stand-ins that are hidden (not on screen yet); the game re-applies P2's skin, so it is re-checked;
    //  - right before the stand-in's BeginAnimControl (it can get P2's skin and appear in the same instant).
    // User confirmed 2026-12-08 "looks right". What did NOT work: hiding P2's pawn (it was never the overlap), redirecting
    // SetCharacterMeshData / AttachPlayerMesh (never called from script), answering P1's slot for P2's lookups (the stand-in
    // doesn't ask), holding P2's slot at P1's skin during BeginAnimControl (already applied by then), and calling
    // SetCharacterMeshData on the stand-in (crashed the game).
    private static readonly List<RCinematicPlayerCharacter> s_knownStandIns = new();
    private static long s_lastKnownScan;
    private static int s_swapLogs;

    private static string MeshSuffix(string meshName)
    {
        var dot = meshName.LastIndexOf('.');
        var leaf = dot >= 0 ? meshName[(dot + 1)..] : meshName;
        var us = leaf.LastIndexOf('_');
        return (us >= 0 ? leaf[(us + 1)..] : leaf).ToLowerInvariant();
    }

    // 2026-12-26 (speed): the per-frame check compared every mesh name of every player for each stand-in. A stand-in whose
    // meshes and visibility, and the players' characters, are the same as at its last check is skipped; it is still checked
    // in full every 2 s, and at once when anything changes.
    private static readonly Dictionary<IntPtr, (long Sig, long Until)> s_standInChecked = new();

    private static long StandInSignature(RCinematicPlayerCharacter s)
    {
        var h = new HashCode();
        h.Add(s.bHidden);
        foreach (var comp in s.AllComponents)
        {
            if (comp is SkeletalMeshComponent smc)
            {
                h.Add(smc.SkeletalMesh?.Ptr ?? IntPtr.Zero);
            }
        }
        var engine = Game.GetEngine();
        for (var i = 0; i < engine.GamePlayers.Count && i < 4; i++)
        {
            h.Add(engine.GamePlayers[i]?.Actor?.Pawn?.Ptr ?? IntPtr.Zero);
        }
        return h.ToHashCode();
    }

    private static bool StandInChecked(RCinematicPlayerCharacter s, long now)
    {
        if (!s.IsValid || !Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled)
        {
            return false;
        }
        var sig = StandInSignature(s);
        if (s_standInChecked.TryGetValue(s.Ptr, out var last) && last.Sig == sig && now < last.Until)
        {
            return true;
        }
        s_standInChecked[s.Ptr] = (sig, now + 2000); // a swap changes the meshes, so the next frame checks it again
        return false;
    }

    private static void SwapHiddenStandInMeshes()
    {
        try
        {
            var engine = Game.GetEngine();
            var anyExtra = false;
            for (var i = 1; i < engine.GamePlayers.Count && i < 4; i++)
            {
                anyExtra |= engine.GamePlayers[i]?.Actor?.Pawn != null;
            }
            if (!anyExtra)
            {
                return;
            }

            // FindObjects scans every object, so find the stand-ins every 2 s; the per-frame check only reads their meshes.
            var now = Environment.TickCount64;
            if (now - s_lastKnownScan >= 2000)
            {
                s_lastKnownScan = now;
                s_knownStandIns.Clear();
                if (s_standInChecked.Count > 64)
                {
                    s_standInChecked.Clear();
                }
                foreach (var s in Game.FindObjects<RCinematicPlayerCharacter>())
                {
                    if (s != null && s.IsValid && !s.ToString().Contains("Default__"))
                    {
                        s_knownStandIns.Add(s);
                    }
                }
            }
            foreach (var s in s_knownStandIns)
            {
                if (StandInChecked(s, now))
                {
                    continue;
                }
                SwapStandIn(s, false);
            }
            // 2026-12-26 (speed): only during a cutscene and 5 s after. Every cutscene Batman this ever found is a stand-in
            // (RCinematicBatman), which the check above already covers before the cutscene starts.
            for (var i = 0; i < engine.GamePlayers.Count && i < 4; i++)
            {
                if (engine.GamePlayers[i]?.Actor is { bCinematicMode: true })
                {
                    s_wearerScanUntil = now + 5000;
                }
            }
            if (now < s_wearerScanUntil && now - s_lastWearerScan >= 2000)
            {
                s_lastWearerScan = now;
                ScanP2MeshWearers();
            }
        }
        catch (Exception e)
        {
            if (s_swapLogs++ < ModLog.Cap(20))
            {
                ModLog.Write($"Character: stand-in mesh swap failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    // 2026-12-10: real-time cutscenes still showed Deathstroke's maskless model, unrigged, with no stand-in swap logged. So
    // every 2 s, every model in the world wearing one of P2's meshes that isn't P2's own pawn is logged once (owner class,
    // hidden, meshes), and a cinematic one (class name has "Cinematic") gets P1's mesh by suffix, as the stand-in does;
    // visible ones too, since a P2 mesh on a cinematic actor is already the broken look.
    // The meshes only P2 wears (P2's model), and P1's meshes by suffix. Gear both players carry (the zip line once P1 has it)
    // is left out: before 2026-12-10 one shared mesh made the swap decide "P2 wears P1's model, nothing to fix", so from the
    // Regent Hotel on the cutscene Batman kept Deathstroke's head and body (maskless, on Batman's animations). False when P2
    // has no model of their own (same skin as P1).
    internal static bool P2OwnMeshes(Pawn p1Pawn, Pawn p2Pawn, out HashSet<string> p2Only, out Dictionary<string, SkeletalMesh> p1BySuffix, out List<string> p1Names)
    {
        var p1All = new HashSet<string>();
        p1BySuffix = new Dictionary<string, SkeletalMesh>();
        p1Names = new List<string>();
        foreach (var comp in p1Pawn.AllComponents)
        {
            if (comp is SkeletalMeshComponent smc && smc.SkeletalMesh != null)
            {
                var name = smc.SkeletalMesh.ToString()!;
                p1All.Add(name);
                p1Names.Add(name);
                p1BySuffix.TryAdd(MeshSuffix(name), smc.SkeletalMesh);
            }
        }
        p2Only = new HashSet<string>();
        foreach (var comp in p2Pawn.AllComponents)
        {
            if (comp is SkeletalMeshComponent smc && smc.SkeletalMesh != null && !p1All.Contains(smc.SkeletalMesh.ToString()!))
            {
                p2Only.Add(smc.SkeletalMesh.ToString()!);
            }
        }
        return p2Only.Count > 0;
    }

    // 2026-12-12 (user: generalise P2-only features): the meshes only the extra players (P2-P4) wear, together, and
    // P1's by suffix. False when none of them has a model of their own. extraPawns = their pawns.
    internal static bool ExtraOwnMeshes(out Pawn? p1Pawn, out HashSet<string> others, out Dictionary<string, SkeletalMesh> p1BySuffix,
        out List<string> p1Names, out List<Pawn> extraPawns)
    {
        var engine = Game.GetEngine();
        p1Pawn = engine.GamePlayers.Count > 0 ? engine.GamePlayers[0]?.Actor?.Pawn : null;
        others = new HashSet<string>();
        p1BySuffix = new Dictionary<string, SkeletalMesh>();
        p1Names = new List<string>();
        extraPawns = new List<Pawn>();
        if (p1Pawn == null)
        {
            return false;
        }
        for (var i = 1; i < engine.GamePlayers.Count && i < 4; i++)
        {
            var p = engine.GamePlayers[i]?.Actor?.Pawn;
            if (p == null)
            {
                continue;
            }
            extraPawns.Add(p);
            if (P2OwnMeshes(p1Pawn, p, out var own, out var bySuffix, out var names))
            {
                others.UnionWith(own);
            }
            p1BySuffix = bySuffix;
            p1Names = names;
        }
        return others.Count > 0;
    }

    private static long s_lastWearerScan;
    private static long s_wearerScanUntil;
    private static readonly HashSet<string> s_wearerLogged = new();

    private static void ScanP2MeshWearers()
    {
        if (!ExtraOwnMeshes(out var p1Pawn, out var p2Meshes, out var p1BySuffix, out var p1Names, out var extraPawns) || p1Pawn == null)
        {
            return; // same model: nothing to fix
        }
        foreach (var smc in Game.FindObjects<SkeletalMeshComponent>())
        {
            if (smc == null || !smc.IsValid || smc.SkeletalMesh == null)
            {
                continue;
            }
            var name = smc.SkeletalMesh.ToString()!;
            if (!p2Meshes.Contains(name) || smc.ToString()!.Contains("Default__"))
            {
                continue;
            }
            var owner = smc.Owner;
            if (owner == null || extraPawns.Any(p => ReferenceEquals(owner, p)))
            {
                continue;
            }
            var cls = owner.GetType().Name;
            var cinematic = cls.Contains("Cinematic", StringComparison.OrdinalIgnoreCase);
            var fixedTo = "";
            // Only while hidden: swapping a stand-in that is on screen and animating broke Batman's meshes (2026-12-10),
            // the same rule the stand-in swap has had since 2026-12-08.
            if (cinematic && owner.bHidden && p1BySuffix.TryGetValue(MeshSuffix(name), out var p1Mesh))
            {
                CompleteSwap(owner, smc, p1Mesh, p1Pawn);
                fixedTo = $"; set to P1's {p1Mesh}";
            }
            var key = $"{owner}|{name}|{fixedTo.Length > 0}";
            if (s_wearerLogged.Add(key) && s_wearerLogged.Count < 60)
            {
                ModLog.Write($"Character: {owner} ({cls}, hidden {owner.bHidden}) wears P2's {name}{(cinematic ? "" : " (not a cinematic actor, left alone)")}{fixedTo}; P1 wears {string.Join(", ", p1Names)}");
            }
        }
    }

    // 2026-12-10 Regent Hotel log: the mod's swap ran at BeginAnimControl, then ~0.5 s into the shot (when P2's controller
    // went into cinematic mode) the game put P2's head and body back on the visible stand-in. The stand-in has a
    // NoDynamicMeshSwap flag; with P2 on a model of their own it is set on every stand-in, so the game keeps the stand-in's
    // own Batman meshes. Option cutscene_no_dynamic_swap = true. Logged once per stand-in.
    private static void StopDynamicSwap(RCinematicPlayerCharacter s)
    {
        try
        {
            if (s.NoDynamicMeshSwap)
            {
                return;
            }
            var opts = SplitScreen.Instance?.Options;
            if (opts != null && opts.TryGetValue("cutscene_no_dynamic_swap", out var v) && !Convert.ToBoolean(v))
            {
                return;
            }
            if (!ExtraOwnMeshes(out _, out _, out _, out _, out _))
            {
                return;
            }
            // Not while a level is still loading (2026-12-10: the first version, which also called the native GetSkinName here,
            // crashed every save load right after RestartGameFromCheckpoint). Logged before the write, so a crash shows here.
            if (!Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled)
            {
                return;
            }
            if (s_swapLogs++ < ModLog.Cap(40))
            {
                ModLog.Write($"Character: cutscene stand-in {s}: setting NoDynamicMeshSwap (IsDynamicMesh {s.IsDynamicMesh})");
            }
            s.NoDynamicMeshSwap = true;
        }
        catch (Exception e)
        {
            if (s_swapLogs++ < ModLog.Cap(40))
            {
                ModLog.Write($"Character: NoDynamicMeshSwap on {s} failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    // Plain mesh swap. 2026-12-10: also swapping the physics asset and rebuilding the parent bone maps crashed the game
    // as the Regent Hotel real-time cutscene began; do not put that back.
    private static void CompleteSwap(Actor owner, SkeletalMeshComponent smc, SkeletalMesh p1Mesh, Pawn p1Pawn)
    {
        smc.SetSkeletalMesh(p1Mesh, false);
    }

    // The game puts the player's skin on a cutscene stand-in through SetCharacterMeshData. With P2 on a model of their
    // own, P2's skin data (its main or body mesh is one only P2 wears) is refused, so the stand-in keeps P1's Batman and
    // nothing has to be swapped back mid-shot. Option cutscene_block_p2_skin (default true). Every call is logged (capped).
    private static int s_meshDataLogs;

    [Redirect(typeof(RCinematicPlayerCharacter), nameof(RCinematicPlayerCharacter.SetCharacterMeshData), AllowSubtypes = true)]
    private static void StandInSetCharacterMeshData(RCinematicPlayerCharacter self, RAddContentPlayerCharacterMesh data)
    {
        var block = false;
        var main = "?";
        var body = "?";
        try
        {
            main = data?.MainMesh?.ToString() ?? "none";
            body = data?.BodyMesh?.ToString() ?? "none";
            var opts = SplitScreen.Instance?.Options;
            var on = !(opts != null && opts.TryGetValue("cutscene_block_p2_skin", out var v) && !Convert.ToBoolean(v));
            if (on && data != null && ExtraOwnMeshes(out _, out var p2Only, out _, out _, out _))
            {
                block = p2Only.Contains(main) || p2Only.Contains(body);
            }
        }
        catch (Exception e)
        {
            if (s_meshDataLogs++ < ModLog.Cap(40))
            {
                ModLog.Write($"Character: SetCharacterMeshData check on {self} failed: {e.GetType().Name}: {e.Message}");
            }
        }
        if (s_meshDataLogs++ < ModLog.Cap(40))
        {
            ModLog.Write($"Character: cutscene stand-in {self} SetCharacterMeshData(main {main}, body {body}) -> {(block ? "refused (P2's skin)" : "allowed")}");
        }
        if (!block)
        {
            self.SetCharacterMeshData(data!);
        }
    }

    [Redirect(typeof(RCinematicPlayerCharacter), nameof(RCinematicPlayerCharacter.AttachPlayerMesh), AllowSubtypes = true)]
    private static void StandInAttachPlayerMesh(RCinematicPlayerCharacter self)
    {
        if (s_meshDataLogs++ < ModLog.Cap(40))
        {
            ModLog.Write($"Character: cutscene stand-in {self} AttachPlayerMesh: before {CutsceneMeshLog.Snapshot(self)}");
        }
        self.AttachPlayerMesh();
        if (s_meshDataLogs++ < ModLog.Cap(40))
        {
            ModLog.Write($"Character: cutscene stand-in {self} AttachPlayerMesh: after {CutsceneMeshLog.Snapshot(self)}");
        }
    }

    // Sets one stand-in's P2 meshes to P1's. allowVisible only from the BeginAnimControl hook, right before it animates;
    // otherwise only while the stand-in is hidden (never swap one that is on screen and animating).
    private static void SwapStandIn(RCinematicPlayerCharacter? s, bool allowVisible)
    {
        try
        {
            if (s == null || !s.IsValid)
            {
                return;
            }
            StopDynamicSwap(s);
            if (!allowVisible && !s.bHidden)
            {
                return;
            }
            // The extra players' own meshes (gear everyone wears, like the zip line, doesn't count), and P1's by suffix.
            if (!ExtraOwnMeshes(out var p1Pawn, out var p2Meshes, out var p1BySuffix, out _, out _) || p1Pawn == null)
            {
                return; // everyone wears P1's model: nothing to fix
            }

            foreach (var comp in s.AllComponents)
            {
                if (comp is not SkeletalMeshComponent smc || smc.SkeletalMesh == null)
                {
                    continue;
                }
                var name = smc.SkeletalMesh.ToString()!;
                if (!p2Meshes.Contains(name) || !p1BySuffix.TryGetValue(MeshSuffix(name), out var p1Mesh))
                {
                    continue;
                }
                CompleteSwap(s, smc, p1Mesh, p1Pawn);
                if (s_swapLogs++ < ModLog.Cap(20))
                {
                    ModLog.Write($"Character: cutscene stand-in {s} wore an extra player's {name}; set to P1's {p1Mesh}");
                }
            }
        }
        catch (Exception e)
        {
            if (s_swapLogs++ < ModLog.Cap(20))
            {
                ModLog.Write($"Character: stand-in mesh swap failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    [Redirect(typeof(RCinematicPlayerCharacter), nameof(RCinematicPlayerCharacter.BeginAnimControl), AllowSubtypes = true)]
    private static void StandInBeginAnimControl(RCinematicPlayerCharacter self, InterpGroup group)
    {
        var before = CutsceneMeshLog.Snapshot(self);
        SwapStandIn(self, true);
        var swapped = CutsceneMeshLog.Snapshot(self);
        self.BeginAnimControl(group);
        CutsceneMeshLog.Log($"stand-in {self} BeginAnimControl: {before} -> after swap {swapped} -> after game {CutsceneMeshLog.Snapshot(self)}");
    }

    // Ported from the Arkham City mod (confirmed working there 2026-12-08). Story Batman doesn't take its look from the slot:
    // with a Batman skin picked for P2, P2's pawn still comes out in P1's suit. So when P2's pawn sets up its mesh, apply the
    // pick with the game's own ApplyMeshData, right after the game's setup (the pawn is still being created; never on a
    // moving pawn). The pawn isn't linked to its controller yet at that point; the game asks GetPlayerCharacterIndex for the
    // pawn's controller right before, so the player comes from that most recent call.
    private static int? s_lastIndexPlayer;
    private static long s_lastIndexAt;

    private static void RememberIndexPlayer(Controller c)
    {
        int? player = null;
        try
        {
            var engine = Game.GetEngine();
            for (var i = 0; i < engine.GamePlayers.Count; i++)
            {
                if (ReferenceEquals(engine.GamePlayers[i]?.Actor, c))
                {
                    player = i + 1;
                }
            }
        }
        catch
        {
        }
        s_lastIndexPlayer = player;
        s_lastIndexAt = Environment.TickCount64;
    }

    // 2026-12-13 (user: log which Robin spawns). Two different Robins share the file name Playable_Robin_Std_SF.upk:
    // - The RobinMod DLC in DLC\257070, which the game uses. Its meshes are DarkSheep_Robin_OZ.Mesh.* and its cape has 78 bones.
    // - A port of the multiplayer Robin, from an abandoned build. Its meshes are CHAR_Robin_OZ.Meshes.* and its cape has 49 bones.
    //   The mod's copy of it (packages folder) was removed on 2026-12-13.
    // The mesh paths tell the two apart. The line is logged once per pawn whenever a pawn wearing a Robin mesh sets up its meshes.
    private static readonly HashSet<string> s_robinLogged = new();

    private static void LogRobinSource(RPawnPlayer self, int? player)
    {
        try
        {
            var meshes = new List<string>();
            foreach (var comp in self.AllComponents)
            {
                if (comp is SkeletalMeshComponent smc && smc.SkeletalMesh != null)
                {
                    meshes.Add(smc.SkeletalMesh.ToString()!);
                }
            }
            if (!meshes.Exists(m => m.Contains("Robin", StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }
            var key = self.ToString() + "|" + string.Join(",", meshes);
            if (!s_robinLogged.Add(key))
            {
                return;
            }
            string source;
            if (meshes.Exists(m => m.Contains("CHAR_Robin_OZ", StringComparison.OrdinalIgnoreCase)))
            {
                source = "a port of the multiplayer Robin (CHAR_Robin_OZ meshes)";
            }
            else if (meshes.Exists(m => m.Contains("DarkSheep_Robin_OZ", StringComparison.OrdinalIgnoreCase)))
            {
                source = "the RobinMod DLC Robin (DLC\\257070\\RobinMod)";
            }
            else
            {
                source = "an unrecognised Robin";
            }
            ModLog.Write($"Character: P{player?.ToString() ?? "?"} Robin is {source}; meshes: {string.Join(", ", meshes)}");
        }
        catch (Exception e)
        {
            ModLog.Write($"Character: Robin source check failed: {e.GetType().Name}: {e.Message}");
        }
    }

    [Redirect(typeof(RPawnPlayer), nameof(RPawnPlayer.SetupPlayerMesh), AllowSubtypes = true)]
    private static void SetupPlayerMeshRedirect(RPawnPlayer self, bool b)
    {
        self.SetupPlayerMesh(b);
        try
        {
            int? player = null;
            var engine = Game.GetEngine();
            for (var i = 0; i < engine.GamePlayers.Count; i++)
            {
                var c = engine.GamePlayers[i]?.Actor;
                if (c != null && (ReferenceEquals(c, self.Controller) || ReferenceEquals(c.Pawn, self)))
                {
                    player = i + 1;
                }
            }
            if (player == null && s_lastIndexPlayer != null && Environment.TickCount64 - s_lastIndexAt < 2000)
            {
                player = s_lastIndexPlayer;
            }
            LogRobinSource(self, player);
            // P2-P4 (player is 1-based here), each with their own pick; only a Batman pick needs this
            if (player is not { } pn || pn < 2 || pn > 4
                || !SplitScreenCharacterSelect.TryGetCharacter(pn - 1, out var pickedName, out var pickedMesh)
                || !string.Equals(pickedName, "Playable_Batman", StringComparison.OrdinalIgnoreCase))
            {
                return; // other characters already work through the slot
            }

            var skin = SkinFor(pn - 1, pickedMesh);
            if (skin == null)
            {
                ModLog.Write($"Character: P{pn} skin {pickedMesh} not found; P{pn} keeps the game's suit");
                return;
            }

            var before = self.Mesh?.SkeletalMesh?.ToString() ?? "null";
            self.ApplyMeshData(skin, b);
            ModLog.Write($"Character: applied {pickedMesh} to P{pn}'s pawn during mesh setup (mesh {before} -> {self.Mesh?.SkeletalMesh?.ToString() ?? "null"})");
        }
        catch (Exception e)
        {
            ModLog.Write($"Character: SetupPlayerMesh hook failed: {e.GetType().Name}: {e.Message}");
        }
    }

    [ScriptComponent(AutoAttach = true)]
    class GameInfoComponent : ScriptComponent<RGameInfo>
    {
        [ComponentRedirect(nameof(RGameInfo.GetPlayerCharacterIndex))]
        public int GetPlayerCharacterIndex(Controller C)
        {
            RememberIndexPlayer(C);
            var splitIndex = 0;
            if (C is RPlayerController rpc && rpc.IsSplitscreenPlayer(out splitIndex))
            {
                if (CustomCharacterOn())
                {
                    return rpc.GetMultiplayerIndex();
                }

                // No characters configured: everyone uses whatever character slot P1 uses.
                var engine = Game.GetEngine();
                if (engine.GamePlayers.Count > 0 && engine.GamePlayers[0]?.Actor is Controller p1)
                {
                    return Owner.GetPlayerCharacterIndex(p1);
                }
            }

            return Owner.GetPlayerCharacterIndex(C);
        }
    }
}
