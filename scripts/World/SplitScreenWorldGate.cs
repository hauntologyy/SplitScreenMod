using BmSDK;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// Level loads (fast travel into the Batcave, story transitions) tear down and rebuild the HUD movies and the world. The scripts that
// call into Scaleform / post-process volumes from OnTick can touch half-destroyed objects mid-load, which kills the game with no
// exception (the same failure the Arkham City mod hit around its stage transitions). This gate notices a map change and reports
// "not settled" until the new map has had `world_settle_ms` (default 6000) to build its pawns; the HUD scripts skip their work and
// drop their cached extension lists while it is closed.
// [options] world_settle_ms = 6000
[Script]
public sealed class SplitScreenWorldGate : Script
{
    private static string s_map = "";
    private static long s_settleAt;
    private static long s_nextPoll;
    private static int s_logs;

    public static int Generation { get; private set; }

    public static bool Settled => Environment.TickCount64 >= s_settleAt;

    // The city itself. Interiors (Batcave, Regent Hotel, cargo ship, prison, bridge...) are maps of their own.
    // 2026-12-12 (user: make sure the tether etc. work for P3 too): players moved to P1 by the mod (tether, its stuck fix,
    // fall rescue, follow) get their own spot so P2, P3 and P4 don't land inside each other: P2 as before, P3 110 units to
    // one side, P4 110 to the other.
    public static System.Numerics.Vector3 Spread(int player) => player switch
    {
        2 => new System.Numerics.Vector3(0f, 110f, 0f),
        3 => new System.Numerics.Vector3(0f, -110f, 0f),
        _ => default,
    };

    public static bool InOpenWorld => string.Equals(s_map, "OpenWorld", StringComparison.OrdinalIgnoreCase);

    private static string MapName()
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

    private static float SettleMs()
    {
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            if (opts != null && opts.TryGetValue("world_settle_ms", out var v))
            {
                return Convert.ToSingle(v, System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        catch
        {
            // default
        }
        return 6000f;
    }

    public override void OnTick()
    {
        var now = Environment.TickCount64;
        if (now >= s_nextPoll)
        {
            s_nextPoll = now + 250;
            var map = MapName();
            if (!string.Equals(map, s_map, StringComparison.Ordinal))
            {
                s_map = map;
                Generation++;
                s_settleAt = now + (long)SettleMs();
                if (s_logs++ < ModLog.Cap(40))
                {
                    ModLog.Write($"WorldGate: map '{map}' (generation {Generation}); HUD scripts paused for {SettleMs() / 1000f:0.#}s");
                }
            }
        }

        base.OnTick();
    }
}
