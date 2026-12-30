// 2026-12-11: in co-op every enemy death played Deathstroke's 3D death effect instead of Batman's. The user wants that
// effect muted whenever two or more players are in, whoever they play, without touching the game's
// "player is Deathstroke" flag (RGameRI.bIsDeathStrokePlayer).
//
// 2026-12-26 (speed): the whole-world searches (every particle, emitter and actor, on each death and for 5 s after) were only
// there to find the effect's name. They now run only with coop_death_fx_log = true (and mod_log), or, for particles and
// emitters, when coop_death_fx_mute_names names something to look for. The three muted effects are always checked.
//
// What is known: enemies (RPawnVillain, a subclass of RBMPawnAI) carry DeadParticleFX, mTransitionParticle and a
// spawned EmitterVFXInstance (from mEmitterVFX). Which of them is "the 3D effect" is not known yet, so for 5 s after
// each enemy dies in co-op this:
//   - mutes DeadParticleFX, mTransitionParticle and EmitterVFXInstance (option coop_death_fx_mute, default true),
//   - also mutes any particle on the body, or any new emitter within 5 m, whose template name contains one of the
//     comma-separated words in coop_death_fx_mute_names,
//   - logs every particle it sees there ("DeathFx: ..."), muted or not, and each RGameInfo.IsPlayerDeathstroke() call
//     near a death, so the log names the effect even if the guesses above miss it.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

[Script]
public class SplitScreenDeathFx : Script
{
    private const long WatchMs = 5000;
    private const float NearCm = 500f;

    private sealed class Watch
    {
        public RPawnVillain Pawn = null!;
        public Vector3 Where;
        public long Until;
        public bool Log;    // log everything seen (coop_death_fx_log)
        public bool Search; // look through every particle and emitter
        public readonly HashSet<IntPtr> Seen = new();
        public string Mats = "";
        public readonly string[] Pp = new string[4];
    }

    private static readonly List<Watch> s_watch = new();
    private static HashSet<IntPtr> s_emittersBefore = new();
    private static HashSet<IntPtr> s_pscBefore = new();
    private static HashSet<IntPtr> s_actorsBefore = new();

    private static string Mats(RPawnVillain p)
    {
        try
        {
            var m = p.Mesh;
            if (m == null) return "no mesh";
            var n = m.GetNumElements();
            return string.Join(" | ", Enumerable.Range(0, n).Select(i => m.GetMaterial(i)?.GetFullName() ?? "none"));
        }
        catch (Exception e)
        {
            return $"? {e.GetType().Name}";
        }
    }
    private static long s_next;
    private static long s_lastDeath;
    private static int s_logs;
    private static int s_dsLogs;

    private static void Log(string s)
    {
        if (s_logs++ < ModLog.Cap(600))
        {
            ModLog.Write("DeathFx: " + s);
        }
    }

    private static string OptS(string key, string def)
    {
        try
        {
            return SplitScreen.Instance.Options.TryGetValue(key, out var v) ? Convert.ToString(v) ?? def : def;
        }
        catch
        {
            return def;
        }
    }

    private static bool Mute => !bool.TryParse(OptS("coop_death_fx_mute", "true"), out var b) || b;

    private static bool Diag => ModLog.Enabled && bool.TryParse(OptS("coop_death_fx_log", "false"), out var b) && b;

    private static string[] MuteNames => OptS("coop_death_fx_mute_names", "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool CoOp()
    {
        try
        {
            return Game.GetEngine().GamePlayers.Count >= 2;
        }
        catch
        {
            return false;
        }
    }

    private static string Name(ParticleSystem? t) => t == null ? "none" : t.GetFullName();

    private static bool NameMatches(ParticleSystem? t)
    {
        if (t == null)
        {
            return false;
        }
        var n = t.GetFullName();
        return MuteNames.Any(w => n.Contains(w, StringComparison.OrdinalIgnoreCase));
    }

    private static void Silence(ParticleSystemComponent? c, string what, string who)
    {
        if (c == null || !c.IsValid)
        {
            return;
        }
        var active = c.bIsActive;
        c.DeactivateSystem();
        c.KillParticlesForced();
        Log($"{who}: muted {what} {Name(c.Template)} (was active {active})");
    }

    [Redirect(typeof(RPawnVillain), nameof(RPawnVillain.Died), IncludeOverrides = true)]
    private static bool VillainDied(RPawnVillain self, Controller killer, Class damageType, Vector3 hitLocation)
    {
        var coop = CoOp();
        var diag = coop && Diag;
        var search = diag || (coop && MuteNames.Length > 0);
        if (search)
        {
            try
            {
                if (!s_watch.Any(w => w.Pawn.Ptr == self.Ptr))
                {
                    s_emittersBefore = Game.FindObjects<Emitter>().Select(e => e.Ptr).ToHashSet();
                    s_pscBefore = Game.FindObjects<ParticleSystemComponent>().Select(e => e.Ptr).ToHashSet();
                    s_actorsBefore = diag ? Game.FindObjects<Actor>().Select(e => e.Ptr).ToHashSet() : new();
                }
            }
            catch
            {
                s_emittersBefore = new();
            }
        }
        var r = self.Died(killer, damageType, hitLocation);
        if (!coop || s_watch.Any(w => w.Pawn.Ptr == self.Ptr))
        {
            return r; // the subclass and base Died both come through here: handle each death once
        }
        try
        {
            var now = Environment.TickCount64;
            s_lastDeath = now;
            if (diag)
            {
                Log($"{self.Name} died (killer {killer?.Name}, {damageType?.Name}) -> {r}; DeadParticleFX={Name(self.DeadParticleFX?.Template)} transition={Name(self.mTransitionParticle?.Template)} mEmitterVFX={Name(self.mEmitterVFX)} instance={self.EmitterVFXInstance?.Name} override={Name(self.mOverrideParticle)} particlesOn={self.mIsParticleEnabled} deathMats={self.DeathMat.Count}");
            }
            s_watch.Add(new Watch { Pawn = self, Where = self.Location, Until = now + WatchMs, Log = diag, Search = search, Mats = diag ? Mats(self) : "" });
            if (diag)
            {
                Log($"{self.Name}: mesh materials at death: {s_watch[^1].Mats}");
            }
            for (var p = 0; diag && p < Game.GetEngine().GamePlayers.Count; p++)
            {
                var chain = Game.GetEngine().GamePlayers[p]?.PlayerPostProcess;
                s_watch[^1].Pp[p] = chain == null ? "" : string.Join(",", Enumerable.Range(0, chain.Effects.Count).Where(i => chain.Effects[i]?.bShowInGame == true).Select(i => $"{i}:{chain.Effects[i].EffectName}"));
            }
            Check(s_watch[^1]);
        }
        catch (Exception e)
        {
            Log($"after {self.Name}'s death: {e.GetType().Name}: {e.Message}");
        }
        return r;
    }

    // Log only: when the game asks "is the player Deathstroke?" right around an enemy's death, that is most likely
    // the death effect choosing its version.
    [Redirect(typeof(RGameInfo), nameof(RGameInfo.IsPlayerDeathstroke), IncludeOverrides = true)]
    private static bool IsPlayerDeathstroke(RGameInfo self)
    {
        var r = self.IsPlayerDeathstroke();
        if (s_dsLogs < 200 && Environment.TickCount64 - s_lastDeath < WatchMs && Diag && CoOp())
        {
            s_dsLogs++;
            Log($"IsPlayerDeathstroke() -> {r}, {Environment.TickCount64 - s_lastDeath} ms after the last enemy death");
        }
        return r;
    }

    private static void Check(Watch w)
    {
        var p = w.Pawn;
        var who = p.IsValid ? p.Name.ToString() : "(gone)";
        var mute = Mute;
        if (p.IsValid)
        {
            if (mute)
            {
                if (p.DeadParticleFX is { } d && w.Seen.Add(d.Ptr)) Silence(d, "DeadParticleFX", who);
                if (p.mTransitionParticle is { } t && w.Seen.Add(t.Ptr)) Silence(t, "mTransitionParticle", who);
                if (p.EmitterVFXInstance is { } e && w.Seen.Add(e.Ptr)) Silence(e.ParticleSystemComponent, "EmitterVFXInstance", who);
            }
            foreach (var c in w.Search ? p.AllComponents.ToList() : [])
            {
                if (c is not ParticleSystemComponent psc || !psc.IsValid || !w.Seen.Add(psc.Ptr))
                {
                    continue;
                }
                if (mute && NameMatches(psc.Template))
                {
                    Silence(psc, "body particle (name match)", who);
                }
                else
                {
                    Log($"{who}: body particle {psc.Name} {Name(psc.Template)} active={psc.bIsActive}");
                }
            }
        }
        if (w.Log && p.IsValid)
        {
            var mats = Mats(p);
            if (mats != w.Mats)
            {
                Log($"{who}: mesh materials changed to: {mats}");
                w.Mats = mats;
            }
        }
        if (!w.Search)
        {
            return;
        }
        foreach (var c in Game.FindObjects<ParticleSystemComponent>())
        {
            if (!c.IsValid || c.IsClassDefaultObject || s_pscBefore.Contains(c.Ptr) || !w.Seen.Add(c.Ptr))
            {
                continue;
            }
            if (Mute && NameMatches(c.Template))
            {
                Silence(c, $"new particle {c.Name} (name match, owner {c.Owner?.Name})", who);
            }
            else
            {
                Log($"{who}: new particle {c.Name} {Name(c.Template)} owner={c.Owner?.Name} active={c.bIsActive}");
            }
        }
        foreach (var a in w.Log ? Game.FindObjects<Actor>() : [])
        {
            if (!a.IsValid || a.IsClassDefaultObject || s_actorsBefore.Contains(a.Ptr) || !w.Seen.Add(a.Ptr) || a is Emitter)
            {
                continue;
            }
            var dist = Vector3.Distance(a.Location, w.Where);
            Log($"{who}: new actor {a.Class.Name} {a.Name} {dist / 100f:0.0} m away (owner {a.Owner?.Name}, hidden {a.bHidden})");
        }
        for (var pi = 0; w.Log && pi < Game.GetEngine().GamePlayers.Count && pi < 4; pi++)
        {
            var chain = Game.GetEngine().GamePlayers[pi]?.PlayerPostProcess;
            var now = chain == null ? "" : string.Join(",", Enumerable.Range(0, chain.Effects.Count).Where(i => chain.Effects[i]?.bShowInGame == true).Select(i => $"{i}:{chain.Effects[i].EffectName}"));
            if (w.Pp[pi] != null && now != w.Pp[pi])
            {
                Log($"{who}: P{pi + 1} post-process effects shown changed: [{w.Pp[pi]}] -> [{now}]");
                w.Pp[pi] = now;
            }
        }
        foreach (var em in Game.FindObjects<Emitter>())
        {
            if (!em.IsValid || em.IsClassDefaultObject || s_emittersBefore.Contains(em.Ptr) || !w.Seen.Add(em.Ptr))
            {
                continue;
            }
            var dist = Vector3.Distance(em.Location, w.Where);
            if (dist > NearCm)
            {
                continue;
            }
            var psc = em.ParticleSystemComponent;
            if (mute && NameMatches(psc?.Template))
            {
                Silence(psc, $"new emitter {em.Name} (name match)", who);
            }
            else
            {
                Log($"{who}: new emitter {em.Name} {dist / 100f:0.0} m away: {Name(psc?.Template)} active={psc?.bIsActive}");
            }
        }
    }

    public override void OnTick()
    {
        if (s_watch.Count == 0)
        {
            return;
        }
        var now = Environment.TickCount64;
        if (now < s_next)
        {
            return;
        }
        s_next = now + 400; // whole-world scans: keep them light
        for (var i = s_watch.Count - 1; i >= 0; i--)
        {
            var w = s_watch[i];
            try
            {
                Check(w);
            }
            catch (Exception e)
            {
                Log($"watch failed: {e.GetType().Name}: {e.Message}");
            }
            if (now >= w.Until)
            {
                s_watch.RemoveAt(i);
            }
        }
    }
}
