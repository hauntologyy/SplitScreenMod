using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

// DIAGNOSTIC: why can't P2 damage bosses? Needs mod_log = true. Every line starts with "BossDmg:".
//
//  fight:    once per boss (and again when a player's pawn changes): the boss's IsBoss, health, DamageMultiplier and
//            BossDDAReduction, and each player's pawn class and DamageMultiplier. A P2 multiplier of 0 would explain it.
//  hit:      every new entry in the boss's own damage-received history (attacker, damage type, amount, BatmanDamageScale).
//            This is what the game actually applied, read from memory each tick, so no damage function is hooked.
//  given:    every new entry in each player's damage-given history whose victim is a boss. A P2 "given" line with no
//            matching boss "hit" line means P2's hit was worked out but never reached the boss.
//  health:   the boss's health whenever it changes, with the attacker of the newest history entry.
//  strike:   the game's verdict on each player strike that hits a boss (ProcessDamageResult) and the damage it was worth
//            (GetDamageAmount); and the combat manager's QuickStrikeHit / HeavyStrikeHit / BatmanHit calls.
//  checks:   the hit checks IsVulnerableToPawn, CanBlockAttack, CanBlockDamageType, PrepareToBlockAttack, BlockAttack,
//            CheckBossCounter, with which player is involved and what the game answered.
// Hooks only take objects, enums and numbers (hooks with damage-struct arguments broke things in Origins before) and run
// the game's function unchanged. Each kind of line is capped per session so the log can't flood.
[Script]
public sealed class BossDamageLog : Script
{
    private static readonly string[] BossWords =
    {
        "Boss", "DeathStroke", "Copperhead", "KillerCroc", "Croc", "Firefly", "Deadshot", "Bane", "Electrocutioner",
        "Joker", "Shiva", "Penguin", "Lieutenant", "Anarky", "Mad", "Bird",
    };

    private static readonly Dictionary<string, int> s_counts = new();
    private const int CapChecks = 150;   // each hit-check kind, per attacker
    private const int CapEvents = 3000;  // hits, given, health, strikes

    // ------------------------------------------------------------------ helpers

    // The hit-check hooks run for every pawn pair, so the answer is cached per object (cleared when a new map loads).
    private static readonly Dictionary<string, bool> s_bossCache = new();

    public override void OnEnterGame()
    {
        s_bossCache.Clear();
        s_bosses.Clear();
        base.OnEnterGame();
    }

    private static bool IsBoss(GameObject? o)
    {
        if (o == null || !o.IsValid)
        {
            return false;
        }
        var key = o.ToString() ?? "";
        if (s_bossCache.TryGetValue(key, out var cached))
        {
            return cached;
        }
        var r = IsBossUncached(o);
        s_bossCache[key] = r;
        return r;
    }

    private static bool IsBossUncached(GameObject o)
    {
        if (o is RPawnVillain v)
        {
            try
            {
                if (v.IsBoss())
                {
                    return true;
                }
            }
            catch
            {
                // fall back to the name
            }
        }
        var name = o.Class?.ToString() ?? o.ToString() ?? "";
        if (name.Contains("PawnPlayer"))
        {
            return false;
        }
        foreach (var w in BossWords)
        {
            if (name.Contains(w, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    // "P1(...)"/"P2(...)" for the players' pawns, else the object's short name.
    private static string Who(GameObject? o)
    {
        if (o == null)
        {
            return "null";
        }
        try
        {
            var engine = Game.GetEngine();
            for (var i = 0; i < engine.GamePlayers.Count; i++)
            {
                if (ReferenceEquals(engine.GamePlayers[i]?.Actor?.Pawn, o))
                {
                    return $"P{i + 1}({Short(o)})";
                }
            }
        }
        catch
        {
            // fall through
        }
        return Short(o);
    }

    private static string Short(GameObject o)
    {
        var s = o.ToString() ?? "?";
        var colon = s.LastIndexOf(':');
        return colon >= 0 ? s[(colon + 1)..] : s;
    }

    private static string TypeName(GameObject? c)
    {
        var s = c?.ToString() ?? "none";
        var dot = s.LastIndexOf('.');
        return dot >= 0 ? s[(dot + 1)..] : s;
    }

    private static bool IsPlayer(GameObject? o) => o != null && Who(o).StartsWith("P");

    private static void Log(string kind, int cap, string line)
    {
        s_counts.TryGetValue(kind, out var n);
        if (n >= cap)
        {
            return;
        }
        s_counts[kind] = n + 1;
        ModLog.Write($"BossDmg: {line}{(n + 1 == cap ? $" (last '{kind}' line this session)" : "")}");
    }

    private static bool Relevant(GameObject? self, GameObject? other) =>
        (IsBoss(self) && IsPlayer(other)) || (IsBoss(other) && IsPlayer(self));

    // ------------------------------------------------------------------ the game's hit checks

    [Redirect(typeof(RPawnCombat), nameof(RPawnCombat.IsVulnerableToPawn), AllowSubtypes = true)]
    private static bool IsVulnerableToPawn(RPawnCombat self, RPawnCombat attacker)
    {
        var r = self.IsVulnerableToPawn(attacker);
        try
        {
            if (Relevant(self, attacker))
            {
                Log($"vuln-{Who(self)}-{Who(attacker)}", CapChecks, $"check IsVulnerableToPawn: {Who(self)} vulnerable to {Who(attacker)}? {r}");
            }
        }
        catch
        {
            // logging only
        }
        return r;
    }

    [Redirect(typeof(RPawnCombat), nameof(RPawnCombat.CanBlockAttack), AllowSubtypes = true)]
    private static bool CanBlockAttack(RPawnCombat self, RPawnCombat attacker, Class damageType)
    {
        var r = self.CanBlockAttack(attacker, damageType);
        try
        {
            if (Relevant(self, attacker))
            {
                Log($"canblock-{Who(attacker)}", CapChecks, $"check CanBlockAttack: {Who(self)} can block {Who(attacker)} ({TypeName(damageType)})? {r}");
            }
        }
        catch
        {
            // logging only
        }
        return r;
    }

    [Redirect(typeof(RPawnVillain), nameof(RPawnVillain.CanBlockDamageType), AllowSubtypes = true)]
    private static bool CanBlockDamageType(RPawnVillain self, RPawnCombat attacker, Class damageType)
    {
        var r = self.CanBlockDamageType(attacker, damageType);
        try
        {
            if (Relevant(self, attacker))
            {
                Log($"blocktype-{Who(attacker)}", CapChecks, $"check CanBlockDamageType: {Who(self)} blocks {TypeName(damageType)} from {Who(attacker)}? {r}");
            }
        }
        catch
        {
            // logging only
        }
        return r;
    }

    [Redirect(typeof(RPawnVillain), nameof(RPawnVillain.PrepareToBlockAttack), AllowSubtypes = true)]
    private static void PrepareToBlockAttack(RPawnVillain self, RPawnCombat attacker)
    {
        try
        {
            if (Relevant(self, attacker))
            {
                Log($"prepblock-{Who(attacker)}", CapChecks, $"check PrepareToBlockAttack: {Who(self)} gets ready to block {Who(attacker)}");
            }
        }
        catch
        {
            // logging only
        }
        self.PrepareToBlockAttack(attacker);
    }

    [Redirect(typeof(RPawnVillain), nameof(RPawnVillain.BlockAttack), AllowSubtypes = true)]
    private static void BlockAttack(RPawnVillain self, RPawnCombat attacker, Class damageType)
    {
        try
        {
            if (Relevant(self, attacker))
            {
                Log($"block-{Who(attacker)}", CapChecks, $"check BlockAttack: {Who(self)} BLOCKED {Who(attacker)} ({TypeName(damageType)})");
            }
        }
        catch
        {
            // logging only
        }
        self.BlockAttack(attacker, damageType);
    }

    [Redirect(typeof(RPawnCombat), nameof(RPawnCombat.CheckBossCounter), AllowSubtypes = true)]
    private static void CheckBossCounter(RPawnCombat self, RPawnVillain boss)
    {
        try
        {
            if (Relevant(self, boss))
            {
                Log($"bosscounter-{Who(self)}", CapChecks, $"check CheckBossCounter: {Who(self)} vs {Who(boss)}");
            }
        }
        catch
        {
            // logging only
        }
        self.CheckBossCounter(boss);
    }

    // ------------------------------------------------------------------ player strikes

    // The game's verdict on a strike that connected (covers quick, heavy and running strikes through IncludeOverrides).
    [Redirect(typeof(RCombatMove_BatmanStrike), nameof(RCombatMove_BatmanStrike.ProcessDamageResult), IncludeOverrides = true)]
    private static void ProcessDamageResult(RCombatMove_BatmanStrike self, RPawnCombat.DamageResult result, RPawnCombat target)
    {
        try
        {
            var attacker = self.Owner;
            if (Relevant(target, attacker))
            {
                Log("strike", CapEvents, $"strike result: {Who(attacker)} -> {Who(target)}: {result} (move {TypeName(self.Class)}, boss hp {target.Health})");
            }
        }
        catch
        {
            // logging only
        }
        self.ProcessDamageResult(result, target);
    }

    // The damage a strike is worth before the boss applies it. GetDamageAmount is hooked by SplitScreenBossFocus (which
    // needs it in release builds too); it passes each strike on through its StrikeAmount event.
    static BossDamageLog()
    {
        SplitScreenBossFocus.StrikeAmount += GetDamageAmount;
    }

    private static void GetDamageAmount(RCombatMove_BatmanStrike self, RPawnCombat target, float r)
    {
        try
        {
            var attacker = self.Owner;
            if (Relevant(target, attacker))
            {
                Log("amount", CapEvents, $"strike amount: {Who(attacker)} -> {Who(target)}: {r} (move {TypeName(self.Class)})");
            }
        }
        catch
        {
            // logging only
        }
    }

    [Redirect(typeof(RBMCombatManager), nameof(RBMCombatManager.QuickStrikeHit), AllowSubtypes = true)]
    private static void QuickStrikeHit(RBMCombatManager self, RPawnPlayerCombat player, RPawnCombat target)
    {
        try
        {
            if (Relevant(target, player))
            {
                Log("mgr", CapEvents, $"strike QuickStrikeHit: {Who(player)} -> {Who(target)}");
            }
        }
        catch
        {
            // logging only
        }
        self.QuickStrikeHit(player, target);
    }

    [Redirect(typeof(RBMCombatManager), nameof(RBMCombatManager.HeavyStrikeHit), AllowSubtypes = true)]
    private static void HeavyStrikeHit(RBMCombatManager self, RPawnPlayerCombat player, RPawnCombat target)
    {
        try
        {
            if (Relevant(target, player))
            {
                Log("mgr", CapEvents, $"strike HeavyStrikeHit: {Who(player)} -> {Who(target)}");
            }
        }
        catch
        {
            // logging only
        }
        self.HeavyStrikeHit(player, target);
    }

    [Redirect(typeof(RBMCombatManager), nameof(RBMCombatManager.BatmanHit), AllowSubtypes = true)]
    private static void BatmanHit(RBMCombatManager self, RPawnPlayerCombat player, RPawnCombat target)
    {
        try
        {
            if (Relevant(target, player))
            {
                Log("mgr", CapEvents, $"strike BatmanHit: {Who(player)} -> {Who(target)}");
            }
        }
        catch
        {
            // logging only
        }
        self.BatmanHit(player, target);
    }

    // ------------------------------------------------------------------ boss state, read each tick

    private static readonly Dictionary<string, int> s_lastHealth = new();
    private static readonly Dictionary<string, float> s_lastHitTime = new();   // per boss, newest damage-received entry
    private static readonly Dictionary<string, float> s_lastGivenTime = new(); // per player pawn, newest damage-given entry
    private static readonly HashSet<string> s_fightLogged = new();
    private static readonly List<RPawnVillain> s_bosses = new();
    private static long s_lastScan;
    private static long s_lastSnap;

    public override void OnTick()
    {
        base.OnTick();
        if (!ModLog.Enabled)
        {
            return;
        }
        try
        {
            var now = Environment.TickCount64;
            if (now - s_lastScan >= 3000)
            {
                s_lastScan = now;
                s_bosses.Clear();
                foreach (var v in Game.FindObjects<RPawnVillain>())
                {
                    if (v != null && v.IsValid && !v.ToString().Contains("Default__") && IsBoss(v) && !s_bosses.Contains(v))
                    {
                        s_bosses.Add(v);
                    }
                }
            }
            if (now - s_lastSnap < 250 || s_bosses.Count == 0)
            {
                return;
            }
            s_lastSnap = now;

            foreach (var b in s_bosses)
            {
                if (b == null || !b.IsValid)
                {
                    continue;
                }
                var key = b.ToString() ?? "";
                LogFight(b, key);
                LogNewHits(b, key);
                LogHealth(b, key);
            }
            LogPlayersGiven();
        }
        catch (Exception e)
        {
            Log("snapfail", 20, $"snapshot failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // Once per boss and player line-up: the numbers that scale damage.
    private static void LogFight(RPawnVillain b, string key)
    {
        var players = new List<string>();
        var engine = Game.GetEngine();
        for (var i = 0; i < engine.GamePlayers.Count; i++)
        {
            var pawn = engine.GamePlayers[i]?.Actor?.Pawn;
            if (pawn is RPawnCombat pc && pc.IsValid)
            {
                players.Add($"P{i + 1}={TypeName(pc.Class)} DamageMultiplier={pc.DamageMultiplier} BossDDAReduction={pc.BossDDAReduction} hp={pc.Health}");
            }
            else
            {
                players.Add($"P{i + 1}={(pawn == null ? "no pawn" : TypeName(pawn.Class) + " (not RPawnCombat)")}");
            }
        }
        var lineUp = key + "|" + string.Join("|", players.Select(p => p.Split(' ')[0]));
        if (!s_fightLogged.Add(lineUp))
        {
            return;
        }
        bool isBoss;
        try
        {
            isBoss = b.IsBoss();
        }
        catch
        {
            isBoss = false;
        }
        Log("fight", 100,
            $"fight: boss {Short(b)} ({TypeName(b.Class)}) IsBoss={isBoss} hp={b.Health} DamageMultiplier={b.DamageMultiplier} " +
            $"BossDDAReduction={b.BossDDAReduction} historyInTakeDamage={b.mAddHistoryInTakeDamage} | {string.Join(" | ", players)}");
    }

    // New entries in the boss's damage-received history: what was actually applied to it, and by whom.
    private static void LogNewHits(RPawnVillain b, string key)
    {
        var history = b.mDamageReceievedHistory;
        if (history == null)
        {
            return;
        }
        s_lastHitTime.TryGetValue(key, out var last);
        var newest = last;
        for (var i = 0; i < history.Count; i++)
        {
            var h = history[i];
            if (h.TimeStamp <= last)
            {
                continue;
            }
            newest = Math.Max(newest, h.TimeStamp);
            Log("hit", CapEvents,
                $"hit: {Who(h.Attacker)} -> {Short(b)}  type={TypeName(h.DamageType)} amount={h.DamageAmount} " +
                $"batmanScale={h.BatmanDamageScale} stun={h.StunTime} combo={h.ComboSize} final={h.IsFinalBlow} t={h.TimeStamp:0.00}");
        }
        s_lastHitTime[key] = newest;
    }

    private static void LogHealth(RPawnVillain b, string key)
    {
        var hp = b.Health;
        var known = s_lastHealth.TryGetValue(key, out var old);
        if (known && old == hp)
        {
            return;
        }
        s_lastHealth[key] = hp;

        var by = "";
        try
        {
            var history = b.mDamageReceievedHistory;
            if (history != null && history.Count > 0)
            {
                var newest = history[0];
                for (var i = 1; i < history.Count; i++)
                {
                    if (history[i].TimeStamp > newest.TimeStamp)
                    {
                        newest = history[i];
                    }
                }
                by = $" (newest hit in history: {Who(newest.Attacker)} {TypeName(newest.DamageType)} {newest.DamageAmount} at t={newest.TimeStamp:0.00})";
            }
        }
        catch
        {
            // health line without attribution
        }
        Log("health", CapEvents, $"health {Short(b)}: {(known ? $"{old} -> " : "")}{hp}{by}");
    }

    // New entries in each player's damage-given history against a boss: what the game worked out for that player's hit.
    private static void LogPlayersGiven()
    {
        var engine = Game.GetEngine();
        for (var p = 0; p < engine.GamePlayers.Count; p++)
        {
            if (engine.GamePlayers[p]?.Actor?.Pawn is not RPawnCombat pawn || !pawn.IsValid)
            {
                continue;
            }
            var history = pawn.mDamageGivenHistory;
            if (history == null)
            {
                continue;
            }
            var key = pawn.ToString() ?? "";
            s_lastGivenTime.TryGetValue(key, out var last);
            var newest = last;
            for (var i = 0; i < history.Count; i++)
            {
                var h = history[i];
                if (h.TimeStamp <= last)
                {
                    continue;
                }
                newest = Math.Max(newest, h.TimeStamp);
                if (!IsBoss(h.Victim))
                {
                    continue;
                }
                Log("given", CapEvents,
                    $"given: P{p + 1}({Short(pawn)}) -> {Who(h.Victim)}  type={TypeName(h.DamageType)} amount={h.DamageAmount} " +
                    $"batmanScale={h.BatmanDamageScale} final={h.IsFinalBlow} t={h.TimeStamp:0.00}");
            }
            s_lastGivenTime[key] = newest;
        }
    }
}
