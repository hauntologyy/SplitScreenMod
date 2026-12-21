using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// DEV (2026-12-12, user: "log every fast travel teleport so we can specify where players will spawn from each individual
// entry"). Logs each Batwing fast travel from the request to the landing, then where every player is afterwards, so a spawn
// spot per player can later be set for each destination.
//   "FastTravel: request"  - P1 picked a destination on the map (transition name + destination id)
//   "FastTravel: travel"   - the game started the trip (from which Batwing point)
//   "FastTravel: handler"  - the Batwing handler's destination level, location and rotation
//   "FastTravel: arrive"   - the destination point that places the players (MovePlayerHere): its name, spot, spawn/glide height
//   "FastTravel: +Ns"      - every player's spot, physics and distance to P1 at 0.5, 2, 5 and 10 s after arriving, and when
//                            P1 first lands
// Each arrival also adds one line to fast_travel_log.txt beside mod.toml:
//   <time> <map> <destination key> dest=<x,y,z> yaw=<deg> P1land=<x,y,z> P2=<x,y,z> P3=... (landing spots)
// The destination key (the point's TransitionName) is what a per-destination spawn table will use.
// [options] fast_travel_log = true
[Script]
public sealed class FastTravelLog : Script
{
    private static readonly float[] s_samples = { 0.5f, 2f, 5f, 10f };
    private static long s_arriveAt;
    private static int s_nextSample;
    private static bool s_landedLogged;
    private static string s_key = "";
    private static Vector3 s_dest;
    private static float s_yaw;
    private static int s_logs;

    private static bool On
    {
        get
        {
            try
            {
                var opts = SplitScreen.Instance?.Options;
                return opts == null || !opts.TryGetValue("fast_travel_log", out var v) || Convert.ToBoolean(v);
            }
            catch
            {
                return true;
            }
        }
    }

    private static void Log(string msg)
    {
        if (s_logs++ < ModLog.Cap(400))
        {
            ModLog.Write("FastTravel: " + msg);
        }
    }

    private static string V(Vector3 v) => $"{v.X:0},{v.Y:0},{v.Z:0}";

    private static float Yaw(Rotator r) => r.Yaw * 360f / 65536f;

    private static string Map()
    {
        try
        {
            return Convert.ToString(Game.GetWorldInfo()?.GetMapName(false)) ?? "";
        }
        catch
        {
            return "";
        }
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.TriggerBatwing))]
    private static void TriggerBatwing(RPlayerController self, FString aTransitionName, int DestinationTransitionId)
    {
        try
        {
            if (On)
            {
                Log($"request '{aTransitionName}' id {DestinationTransitionId} by {self} (map {Map()}, P1 at {V(PawnAt(0))})");
            }
        }
        catch
        {
            // logging only
        }
        self.TriggerBatwing(aTransitionName, DestinationTransitionId);
    }

    [Redirect(typeof(MLevelTransitionBatwingBase), nameof(MLevelTransitionBatwingBase.TravelToDestinationId))]
    private static void TravelToId(MLevelTransitionBatwingBase self, int DestinationTransitionId)
    {
        try
        {
            if (On)
            {
                Log($"travel to id {DestinationTransitionId} from {self} '{self.TransitionName}' at {V(self.Location)}");
            }
        }
        catch
        {
            // logging only
        }
        self.TravelToDestinationId(DestinationTransitionId);
    }

    [Redirect(typeof(MLevelTransitionBatwingBase), nameof(MLevelTransitionBatwingBase.TravelToDestination))]
    private static void TravelTo(MLevelTransitionBatwingBase self, FString Destination, bool bStartBatwingTransition)
    {
        try
        {
            if (On)
            {
                Log($"travel to '{Destination}' (start transition {bStartBatwingTransition}) from {self} '{self.TransitionName}'");
            }
        }
        catch
        {
            // logging only
        }
        self.TravelToDestination(Destination, bStartBatwingTransition);
    }

    [Redirect(typeof(MBatwingTransitionHandler), nameof(MBatwingTransitionHandler.EnterNewBatwingLocation))]
    private static void EnterNew(MBatwingTransitionHandler self)
    {
        try
        {
            if (On)
            {
                Log($"handler '{self.TransitionName}' level {self.DestinationLevel} -> {V(self.DestinationLocation)} yaw {Yaw(self.DestinationRotation):0} " +
                    $"(batwing point {self.BatwingTransition})");
            }
        }
        catch
        {
            // logging only
        }
        self.EnterNewBatwingLocation();
    }

    // The arrival hook (MovePlayerHere) lives in SplitScreenFollow, which brings everyone along; this reads it.
    private static long s_seenArrival;

    private static void MoveHere(MLevelTransitionBatwingBase self)
    {
        try
        {
            if (!On)
            {
                return;
            }
            s_key = Convert.ToString(self.TransitionName) ?? self.ToString() ?? "?";
            s_dest = self.Location;
            s_yaw = Yaw(self.Rotation);
            Log($"arrive at '{s_key}' ({self}) map {Map()} point {V(s_dest)} yaw {s_yaw:0} spawnHeight {self.SpawnHeight:0} " +
                $"glideHeight {self.GlideHeight:0} batEntry {self.NeedUseOfBatEntry}; {Players()}");
            s_arriveAt = Environment.TickCount64;
            s_nextSample = 0;
            s_landedLogged = false;
        }
        catch (Exception e)
        {
            Log($"arrive log failed: {e.GetType().Name}: {e.Message}");
        }
    }

    public override void OnTick()
    {
        if (SplitScreenFollow.LastArrivalAt != s_seenArrival)
        {
            s_seenArrival = SplitScreenFollow.LastArrivalAt;
            if (SplitScreenFollow.LastArrival is { } a && a.IsValid)
            {
                MoveHere(a);
            }
        }
        if (s_arriveAt == 0)
        {
            return;
        }
        try
        {
            var t = (Environment.TickCount64 - s_arriveAt) / 1000f;
            if (!s_landedLogged && Phys(0) is "PHYS_Walking" && t > 0.2f)
            {
                s_landedLogged = true;
                Log($"+{t:0.0}s P1 landed at '{s_key}': {Players()}");
                Save();
            }
            if (s_nextSample < s_samples.Length && t >= s_samples[s_nextSample])
            {
                Log($"+{s_samples[s_nextSample]:0.#}s at '{s_key}': {Players()}");
                s_nextSample++;
            }
            if (s_nextSample >= s_samples.Length && (s_landedLogged || t > 30f))
            {
                if (!s_landedLogged)
                {
                    Log($"P1 never landed within 30 s at '{s_key}': {Players()}");
                    Save();
                }
                s_arriveAt = 0;
            }
        }
        catch (Exception e)
        {
            Log($"sample failed: {e.GetType().Name}: {e.Message}");
            s_arriveAt = 0;
        }
    }

    private static Pawn? PawnOf(int i)
    {
        var engine = Game.GetEngine();
        if (i >= engine.GamePlayers.Count || engine.GamePlayers[i]?.Actor?.Pawn == null)
        {
            return null;
        }
        var p = Game.GetPlayerPawn(i);
        return p != null && p.IsValid ? p : null;
    }

    private static Vector3 PawnAt(int i) => PawnOf(i)?.Location ?? default;

    private static string Phys(int i) => PawnOf(i)?.Physics.ToString() ?? "";

    private static string Players()
    {
        var engine = Game.GetEngine();
        var p1 = PawnAt(0);
        var parts = new List<string>();
        for (var i = 0; i < engine.GamePlayers.Count && i < 4; i++)
        {
            var p = PawnOf(i);
            if (p == null)
            {
                parts.Add($"P{i + 1} no pawn");
                continue;
            }
            var d = i == 0 ? "" : $" {Vector3.Distance(p.Location, p1):0} from P1,";
            parts.Add($"P{i + 1} {V(p.Location)}{d} {p.Physics.ToString()?.Replace("PHYS_", "")}");
        }
        return string.Join(" | ", parts);
    }

    private static void Save()
    {
        try
        {
            var engine = Game.GetEngine();
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {Map()} {s_key} dest={V(s_dest)} yaw={s_yaw:0} P1land={V(PawnAt(0))}";
            for (var i = 1; i < engine.GamePlayers.Count && i < 4; i++)
            {
                line += $" P{i + 1}={V(PawnAt(i))}";
            }
            var file = System.IO.Path.Combine(SplitScreen.Instance.Mod.DirectoryPath, "fast_travel_log.txt");
            System.IO.File.AppendAllText(file, line + Environment.NewLine);
        }
        catch (Exception e)
        {
            Log($"save failed: {e.GetType().Name}: {e.Message}");
        }
    }
}
