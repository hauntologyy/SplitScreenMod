using BmSDK;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.Rendering;

// Toggles the game's post-processing for every player. One press switches off (bShowInGame = false) every effect in each
// player's post-process chains; the next press switches back on exactly the effects it switched off. It does not touch
// show flags (in this build the "post-process" show-flag bit hides level geometry) or any .ini setting.
// Key: F8 by default; set [options] postfx_toggle_key = "F7" (any BmSDK Keys name) in mod.toml to change it.
// Every press is logged; the first one also lists each effect it found.
[Script]
public sealed class PostFxToggle : Script
{
    private static bool s_off;
    private static int s_presses;
    private static Keys? s_key;
    private static readonly List<PostProcessEffect> s_disabled = new();

    private static Keys ToggleKey()
    {
        if (s_key is { } k)
        {
            return k;
        }
        var key = Keys.F8;
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            if (opts != null && opts.TryGetValue("postfx_toggle_key", out var v)
                && System.Enum.TryParse<Keys>(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture), true, out var parsed))
            {
                key = parsed;
            }
        }
        catch
        {
            // keep F8
        }
        s_key = key;
        ModLog.Write($"PostFx: toggle key is {key}");
        return key;
    }

    public override void OnKeyDown(Keys key)
    {
        if (key == ToggleKey())
        {
            try
            {
                s_presses++;
                if (s_off)
                {
                    TurnOn();
                }
                else
                {
                    TurnOff();
                }
            }
            catch (Exception e)
            {
                ModLog.Write($"PostFx: press #{s_presses} failed: {e.GetType().Name}: {e.Message}");
            }
        }

        base.OnKeyDown(key);
    }

    private static IEnumerable<(int player, PostProcessChain chain)> Chains()
    {
        var engine = Game.GetEngine();
        for (var p = 0; p < engine.GamePlayers.Count; p++)
        {
            var lp = engine.GamePlayers[p];
            if (lp == null || !lp.IsValid)
            {
                continue;
            }
            if (lp.PlayerPostProcess is { IsValid: true } main)
            {
                yield return (p, main);
            }
            var extra = lp.PlayerPostProcessChains;
            if (extra != null)
            {
                for (var i = 0; i < extra.Count; i++)
                {
                    if (extra[i] is { IsValid: true } c)
                    {
                        yield return (p, c);
                    }
                }
            }
        }
    }

    private static void TurnOff()
    {
        s_disabled.Clear();
        var seen = new HashSet<string>(); // object addresses, so an effect shared by both players is counted once
        var names = new List<string>();
        foreach (var (p, chain) in Chains())
        {
            var effects = chain.Effects;
            for (var i = 0; i < effects.Count; i++)
            {
                var e = effects[i];
                if (e == null || !e.IsValid || !seen.Add(e.Ptr.ToString()))
                {
                    continue;
                }
                names.Add($"P{p + 1} {e.Class.Name} '{e.EffectName}' on={e.bShowInGame}");
                if (e.bShowInGame)
                {
                    e.bShowInGame = false;
                    s_disabled.Add(e);
                }
            }
        }

        s_off = true;
        if (s_presses == 1 || names.Count == 0)
        {
            ModLog.Write($"PostFx: effects found ({names.Count}): " + (names.Count > 0 ? string.Join(" | ", names) : "none"));
        }
        ModLog.Write($"PostFx: press #{s_presses}: post-processing OFF ({s_disabled.Count} effects switched off)");
    }

    private static void TurnOn()
    {
        var restored = 0;
        foreach (var e in s_disabled)
        {
            try
            {
                if (e != null && e.IsValid)
                {
                    e.bShowInGame = true;
                    restored++;
                }
            }
            catch
            {
                // the chain was rebuilt by a map load; the new one is already on
            }
        }
        var lost = s_disabled.Count - restored;
        s_disabled.Clear();
        s_off = false;
        ModLog.Write($"PostFx: press #{s_presses}: post-processing ON ({restored} effects switched back on{(lost > 0 ? $", {lost} no longer exist" : "")})");
    }
}
